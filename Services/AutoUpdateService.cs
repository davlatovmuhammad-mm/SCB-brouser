using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Threading;
using RestrictedBrowser.Models;

namespace RestrictedBrowser.Services;

/// <summary>
/// Манифест обновления (<c>update.json</c>) на сервере обновлений.
/// </summary>
public sealed class UpdateManifest
{
    public string Version { get; set; } = string.Empty;

    public string DownloadUrl { get; set; } = string.Empty;

    public string Sha256 { get; set; } = string.Empty;
}

/// <summary>
/// Результат проверки обновлений (для отображения в интерфейсе настроек).
/// </summary>
public sealed record UpdateCheckResult(bool UpdateStarted, bool IsError, string Message);

/// <summary>
/// Автоматически проверяет <c>update.json</c> по HTTPS, скачивает новый установщик Inno Setup,
/// проверяет SHA-256 (если указан) и запускает тихое обновление с перезапуском SCB.
/// </summary>
public sealed class AutoUpdateService : IDisposable
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(3),
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly DispatcherTimer _timer;
    private readonly Action _beforeInstallerLaunch;
    private string _manifestUrl = string.Empty;
    private bool _checkInProgress;
    private bool _disposed;

    static AutoUpdateService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd($"SCB/{CurrentVersionString}");
    }

    public AutoUpdateService(Action beforeInstallerLaunch)
    {
        _beforeInstallerLaunch = beforeInstallerLaunch;
        _timer = new DispatcherTimer();
        _timer.Tick += async (_, _) => await CheckAndApplyAsync();
    }

    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);

    public static string CurrentVersionString
    {
        get
        {
            var v = CurrentVersion;
            return v.Build >= 0 ? $"{v.Major}.{v.Minor}.{v.Build}" : $"{v.Major}.{v.Minor}";
        }
    }

    public void Configure(BrowserConfig config)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _timer.Stop();
        _manifestUrl = config.AutoUpdateUrl;

        if (string.IsNullOrWhiteSpace(_manifestUrl) || config.AutoUpdateIntervalMinutes <= 0)
        {
            return;
        }

        _timer.Interval = TimeSpan.FromMinutes(Math.Max(5, config.AutoUpdateIntervalMinutes));
        _timer.Start();
    }

    /// <summary>
    /// Проверяет наличие новой версии и при обнаружении скачивает (с отчётом о прогрессе 0–100%)
    /// и запускает тихую установку.
    /// </summary>
    public async Task<UpdateCheckResult> CheckAndApplyAsync(string? urlOverride = null, IProgress<int>? downloadProgress = null)
    {
        var url = ConfigLoader.NormalizeRemoteSourceUrl(string.IsNullOrWhiteSpace(urlOverride) ? _manifestUrl : urlOverride);
        if (string.IsNullOrWhiteSpace(url))
        {
            return new UpdateCheckResult(false, true, "Ссылка на update.json не задана.");
        }

        if (!ConfigLoader.IsValidUpdateSource(url))
        {
            return new UpdateCheckResult(false, true, "Источник обновлений должен быть https:// или сетевой папкой (\\\\SERVER\\SCB\\update.json).");
        }

        if (_checkInProgress)
        {
            return new UpdateCheckResult(false, false, "Проверка обновлений уже выполняется…");
        }

        _checkInProgress = true;
        try
        {
            string json;
            if (ConfigLoader.IsNetworkOrLocalPath(url))
            {
                if (!File.Exists(url))
                {
                    var msg = $"Файл update.json не найден по пути: {url}";
                    EventLogService.Warn("AutoUpdate", msg);
                    return new UpdateCheckResult(false, true, msg);
                }

                json = await File.ReadAllTextAsync(url);
            }
            else
            {
                using var response = await Http.GetAsync(url);
                if (!response.IsSuccessStatusCode)
                {
                    var msg = $"Сервер обновлений вернул код {(int)response.StatusCode}.";
                    EventLogService.Warn("AutoUpdate", msg);
                    return new UpdateCheckResult(false, true, msg);
                }

                json = await response.Content.ReadAsStringAsync();
            }

            var manifest = JsonSerializer.Deserialize<UpdateManifest>(json, JsonOptions);
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.Version) || string.IsNullOrWhiteSpace(manifest.DownloadUrl))
            {
                const string msg = "Некорректный формат update.json (нужны поля Version и DownloadUrl).";
                EventLogService.Warn("AutoUpdate", msg);
                return new UpdateCheckResult(false, true, msg);
            }

            if (!Version.TryParse(manifest.Version.Trim(), out var remoteVersion))
            {
                var msg = $"Неверный формат версии в update.json: \"{manifest.Version}\".";
                EventLogService.Warn("AutoUpdate", msg);
                return new UpdateCheckResult(false, true, msg);
            }

            if (NormalizeVersion(remoteVersion) <= NormalizeVersion(CurrentVersion))
            {
                return new UpdateCheckResult(false, false, $"Установлена актуальная версия SCB {CurrentVersionString}.");
            }

            var downloadSource = ConfigLoader.NormalizeRemoteSourceUrl(manifest.DownloadUrl);
            if (!ConfigLoader.IsValidUpdateSource(downloadSource))
            {
                const string msg = "Поле DownloadUrl в update.json должно быть https:// или сетевым путём (\\\\SERVER\\...).";
                EventLogService.Warn("AutoUpdate", msg);
                return new UpdateCheckResult(false, true, msg);
            }

            EventLogService.Info("AutoUpdate", $"Найдена новая версия {remoteVersion} (текущая {CurrentVersionString}). Загрузка…");

            var installerPath = Path.Combine(Path.GetTempPath(), $"SCB-Update-{remoteVersion}.exe");
            if (ConfigLoader.IsNetworkOrLocalPath(downloadSource))
            {
                if (!File.Exists(downloadSource))
                {
                    var msg = $"Файл установщика не найден: {downloadSource}";
                    EventLogService.Warn("AutoUpdate", msg);
                    return new UpdateCheckResult(false, true, msg);
                }

                downloadProgress?.Report(50);
                await Task.Run(() => File.Copy(downloadSource, installerPath, overwrite: true));
                downloadProgress?.Report(100);
            }
            else
            {
                await DownloadFileAsync(new Uri(downloadSource), installerPath, downloadProgress);
            }

            if (!string.IsNullOrWhiteSpace(manifest.Sha256))
            {
                var actualHash = await ComputeSha256Async(installerPath);
                if (!string.Equals(actualHash, manifest.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(installerPath);
                    const string msg = "Ошибка проверки SHA-256 скачанного установщика. Обновление отменено.";
                    EventLogService.Error("AutoUpdate", msg);
                    return new UpdateCheckResult(false, true, msg);
                }
            }

            EventLogService.Info("AutoUpdate", $"Запуск тихого обновления до версии {remoteVersion}…");
            _beforeInstallerLaunch();

            var startInfo = new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = "/VERYSILENT /NORESTART /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS",
                UseShellExecute = true,
            };
            Process.Start(startInfo);

            return new UpdateCheckResult(true, false, $"Запущено обновление до версии {remoteVersion}…");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            var msg = $"Не удалось получить обновление: {ex.Message}";
            EventLogService.Warn("AutoUpdate", msg);
            return new UpdateCheckResult(false, true, msg);
        }
        catch (Exception ex)
        {
            EventLogService.Error("AutoUpdate", "Ошибка автообновления", ex);
            return new UpdateCheckResult(false, true, $"Ошибка обновления: {ex.Message}");
        }
        finally
        {
            _checkInProgress = false;
        }
    }

    private static async Task DownloadFileAsync(Uri uri, string destinationPath, IProgress<int>? progress)
    {
        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();

        var totalBytes = response.Content.Headers.ContentLength;
        await using var source = await response.Content.ReadAsStreamAsync();
        await using var dest = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        long totalRead = 0;
        var lastPercent = -1;

        while (true)
        {
            var read = await source.ReadAsync(buffer);
            if (read == 0)
            {
                break;
            }

            await dest.WriteAsync(buffer.AsMemory(0, read));
            totalRead += read;

            if (totalBytes is > 0 && progress is not null)
            {
                var percent = (int)Math.Clamp(totalRead * 100 / totalBytes.Value, 0, 100);
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    progress.Report(percent);
                }
            }
        }

        progress?.Report(100);
    }

    private static async Task<string> ComputeSha256Async(string filePath)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(stream);
        return Convert.ToHexString(hash);
    }

    private static Version NormalizeVersion(Version v) =>
        new(v.Major, v.Minor, v.Build < 0 ? 0 : v.Build, v.Revision < 0 ? 0 : v.Revision);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Не критично.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
    }
}
