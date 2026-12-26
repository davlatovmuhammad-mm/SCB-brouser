using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Threading;
using RestrictedBrowser.Models;

namespace RestrictedBrowser.Services;

/// <summary>
/// Периодически загружает <c>config.json</c> по HTTPS-ссылке, проверяет корректность
/// и уведомляет приложение о новой конфигурации.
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

    public async Task CheckNowAsync()
    {
        if (_disposed || _checkInProgress || string.IsNullOrWhiteSpace(_remoteUrl))
        {
            return;
        }

        if (!ConfigLoader.IsValidUpdateSource(_remoteUrl))
        {
            EventLogService.Warn("RemoteConfig", $"Отклонён небезопасный источник: {_remoteUrl}");
            return;
        }

        _checkInProgress = true;
        try
        {
            string json;
            if (ConfigLoader.IsNetworkOrLocalPath(_remoteUrl))
            {
                if (!File.Exists(_remoteUrl))
                {
                    EventLogService.Warn("RemoteConfig", $"Файл конфигурации не найден: {_remoteUrl}");
                    return;
                }

                json = await File.ReadAllTextAsync(_remoteUrl);
            }
            else
            {
                using var response = await Http.GetAsync(_remoteUrl);
                if (!response.IsSuccessStatusCode)
                {
                    EventLogService.Warn("RemoteConfig", $"Сервер вернул код {(int)response.StatusCode} для {_remoteUrl}");
                    return;
                }

                json = await response.Content.ReadAsStringAsync();
            }

            var remoteConfig = ConfigLoader.ParseAndValidate(json);
            var guard = ConfigLoader.CreateGuard(remoteConfig);

            var signature = ComputeSignature(remoteConfig);
            if (string.Equals(signature, _lastAppliedSignature, StringComparison.Ordinal))
            {
                return;
            }

            ConfigLoader.Save(remoteConfig, _localConfigPath);
            _lastAppliedSignature = signature;
            EventLogService.Info("RemoteConfig", $"Загружена и применена новая конфигурация из {_remoteUrl}");

            if (ConfigUpdated is not null)
            {
                await ConfigUpdated.Invoke(remoteConfig, guard);
            }
        }
        catch (ConfigurationException ex)
        {
            EventLogService.Warn("RemoteConfig", $"Удалённый config.json отклонён валидацией: {ex.Message}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            EventLogService.Warn("RemoteConfig", $"Не удалось загрузить конфигурацию из {_remoteUrl}: {ex.Message}");
        }
        catch (Exception ex)
        {
            EventLogService.Error("RemoteConfig", "Ошибка при обновлении удалённой конфигурации", ex);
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
