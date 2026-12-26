using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Threading;
using RestrictedBrowser.Models;

namespace RestrictedBrowser.Services;

/// <summary>Результат ручной проверки удалённой конфигурации.</summary>
public sealed record RemoteConfigCheckResult(bool Updated, bool IsError, string Message, BrowserConfig? Config = null);

/// <summary>
/// Периодически загружает <c>config.json</c> по HTTPS-ссылке или из сетевой папки,
/// проверяет корректность и уведомляет приложение о новой конфигурации.
/// </summary>
public sealed class RemoteConfigService : IDisposable
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    private static readonly JsonSerializerOptions CompareOptions = new()
    {
        WriteIndented = false,
    };

    private readonly DispatcherTimer _timer;
    private readonly string _localConfigPath;
    private string _remoteUrl = string.Empty;
    private string _lastAppliedSignature = string.Empty;
    private bool _checkInProgress;
    private bool _disposed;

    static RemoteConfigService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("RestrictedBrowser/1.1");
    }

    public RemoteConfigService(string localConfigPath)
    {
        _localConfigPath = localConfigPath;
        _timer = new DispatcherTimer();
        _timer.Tick += async (_, _) => await CheckNowAsync();
    }

    public event Func<BrowserConfig, UrlGuardService, Task>? ConfigUpdated;

    /// <summary>Настраивает URL и интервал проверки (в минутах; 0 или пустой URL — отключено).</summary>
    public void Configure(BrowserConfig currentConfig)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _timer.Stop();
        _remoteUrl = currentConfig.RemoteConfigUrl;
        _lastAppliedSignature = ComputeSignature(currentConfig);

        if (string.IsNullOrWhiteSpace(_remoteUrl) || currentConfig.RemoteConfigIntervalMinutes <= 0)
        {
            return;
        }

        var interval = TimeSpan.FromMinutes(Math.Max(1, currentConfig.RemoteConfigIntervalMinutes));
        _timer.Interval = interval;
        _timer.Start();
    }

    public Task CheckNowAsync() => CheckNowWithResultAsync(urlOverride: null);

    public async Task<RemoteConfigCheckResult> CheckNowWithResultAsync(string? urlOverride = null)
    {
        if (_disposed)
        {
            return new RemoteConfigCheckResult(false, true, "Сервис остановлен.");
        }

        var source = ConfigLoader.NormalizeRemoteSourceUrl(string.IsNullOrWhiteSpace(urlOverride) ? _remoteUrl : urlOverride);
        if (string.IsNullOrWhiteSpace(source))
        {
            return new RemoteConfigCheckResult(false, true, "Ссылка на удалённый config.json не задана.");
        }

        if (!ConfigLoader.IsValidUpdateSource(source))
        {
            EventLogService.Warn("RemoteConfig", $"Отклонён небезопасный источник: {source}");
            return new RemoteConfigCheckResult(false, true, "Источник должен быть https:// или сетевой папкой (\\\\SERVER\\SCB\\config.json).");
        }

        if (_checkInProgress)
        {
            return new RemoteConfigCheckResult(false, false, "Проверка конфигурации уже выполняется…");
        }

        _checkInProgress = true;
        try
        {
            string json;
            if (ConfigLoader.IsNetworkOrLocalPath(source))
            {
                if (!File.Exists(source))
                {
                    var msg = $"Файл конфигурации не найден: {source}";
                    EventLogService.Warn("RemoteConfig", msg);
                    return new RemoteConfigCheckResult(false, true, msg);
                }

                json = await File.ReadAllTextAsync(source);
            }
            else
            {
                using var response = await Http.GetAsync(source);
                if (!response.IsSuccessStatusCode)
                {
                    var msg = $"Сервер вернул код {(int)response.StatusCode}.";
                    EventLogService.Warn("RemoteConfig", $"{msg} ({source})");
                    return new RemoteConfigCheckResult(false, true, msg);
                }

                json = await response.Content.ReadAsStringAsync();
            }

            var remoteConfig = ConfigLoader.ParseAndValidate(json);
            var guard = ConfigLoader.CreateGuard(remoteConfig);

            var signature = ComputeSignature(remoteConfig);
            if (string.Equals(signature, _lastAppliedSignature, StringComparison.Ordinal))
            {
                return new RemoteConfigCheckResult(false, false, "Локальная конфигурация уже актуальна.");
            }

            ConfigLoader.Save(remoteConfig, _localConfigPath);
            _lastAppliedSignature = signature;
            EventLogService.Info("RemoteConfig", $"Загружена и применена новая конфигурация из {source}");

            if (ConfigUpdated is not null)
            {
                await ConfigUpdated.Invoke(remoteConfig, guard);
            }

            return new RemoteConfigCheckResult(true, false, "Конфигурация обновлена и применена.", remoteConfig);
        }
        catch (ConfigurationException ex)
        {
            EventLogService.Warn("RemoteConfig", $"Удалённый config.json отклонён валидацией: {ex.Message}");
            return new RemoteConfigCheckResult(false, true, $"Ошибка в удалённом config.json: {ex.Message}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            var msg = $"Не удалось загрузить конфигурацию: {ex.Message}";
            EventLogService.Warn("RemoteConfig", $"{msg} ({source})");
            return new RemoteConfigCheckResult(false, true, msg);
        }
        catch (Exception ex)
        {
            EventLogService.Error("RemoteConfig", "Ошибка при обновлении удалённой конфигурации", ex);
            return new RemoteConfigCheckResult(false, true, $"Ошибка обновления: {ex.Message}");
        }
        finally
        {
            _checkInProgress = false;
        }
    }

    private static string ComputeSignature(BrowserConfig config) =>
        JsonSerializer.Serialize(config, CompareOptions);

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
