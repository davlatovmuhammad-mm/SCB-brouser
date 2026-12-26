using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using RestrictedBrowser.Models;

namespace RestrictedBrowser.Services;

/// <summary>
/// Ошибка чтения или проверки файла конфигурации. Сообщение предназначено для пользователя.
/// </summary>
public sealed class ConfigurationException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>
/// Загружает, валидирует и сохраняет <c>config.json</c> в каталоге приложения.
/// </summary>
public static class ConfigLoader
{
    public const string FileName = "config.json";

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        RespectNullableAnnotations = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        // Кириллица в названиях кнопок сохраняется читаемой, без \uXXXX.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, FileName);

    public static BrowserConfig Load(string? path = null)
    {
        path ??= DefaultPath;

        if (!File.Exists(path))
        {
            throw new ConfigurationException($"Файл конфигурации не найден:\n{path}");
        }

        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ConfigurationException($"Не удалось прочитать файл конфигурации:\n{path}\n\n{ex.Message}", ex);
        }

        BrowserConfig? config;
        try
        {
            config = JsonSerializer.Deserialize<BrowserConfig>(json, ReadOptions);
        }
        catch (JsonException ex)
        {
            var position = ex.LineNumber is { } line
                ? $" (строка {line + 1}, позиция {ex.BytePositionInLine + 1})"
                : string.Empty;
            throw new ConfigurationException($"Ошибка формата {FileName}{position}:\n{ex.Message}", ex);
        }

        if (config is null)
        {
            throw new ConfigurationException($"Файл {FileName} пуст или содержит null.");
        }

        Prepare(config);
        return config;
    }

    /// <summary>
    /// Нормализует (обрезка пробелов, удаление пустых строк) и проверяет конфигурацию.
    /// </summary>
    public static void Prepare(BrowserConfig config)
    {
        Normalize(config);
        Validate(config);
    }

    /// <summary>
    /// Создаёт сервис белого списка и убеждается, что стартовый адрес разрешён.
    /// </summary>
    public static UrlGuardService CreateGuard(BrowserConfig config)
    {
        UrlGuardService guard;
        try
        {
            guard = new UrlGuardService(config);
        }
        catch (ArgumentException ex)
        {
            throw new ConfigurationException(ex.Message, ex);
        }

        if (!guard.IsUrlAllowed(config.StartUrl))
        {
            throw new ConfigurationException(
                $"Стартовый адрес \"{config.StartUrl}\" не входит в белый список (AllowedDomains / AllowedPathPrefixes).");
        }

        return guard;
    }

    /// <summary>
    /// Атомарно сохраняет конфигурацию (через временный файл).
    /// </summary>
    public static void Save(BrowserConfig config, string? path = null)
    {
        path ??= DefaultPath;
        var tempPath = path + ".tmp";

        // При сохранении пароли всегда записываются в виде PBKDF2-хэша, никогда открытым текстом.
        config.SettingsPassword = PasswordHasher.EnsureHashed(
            string.IsNullOrEmpty(config.SettingsPassword) ? BrowserConfig.DefaultSettingsPassword : config.SettingsPassword);
        config.AdminExitPassword = PasswordHasher.EnsureHashed(config.AdminExitPassword);

        try
        {
            var json = JsonSerializer.Serialize(config, WriteOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(tempPath);
            throw new ConfigurationException(
                $"Не удалось сохранить файл конфигурации:\n{path}\n\n{ex.Message}\n\n" +
                "Если приложение установлено в Program Files, запустите его с правами администратора или перенесите в доступную для записи папку.",
                ex);
        }
    }

    /// <summary>
    /// Автоматически преобразует обычные ссылки «Поделиться» Google Диска, Dropbox и GitHub
    /// в прямые HTTPS-ссылки для скачивания файла. Сетевые UNC-пути оставляет без изменений.
    /// </summary>
    public static string NormalizeRemoteSourceUrl(string? raw)
    {
        var value = (raw ?? string.Empty).Trim();
        if (value.Length == 0 || IsNetworkOrLocalPath(value))
        {
            return value;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return value;
        }

        var host = uri.IdnHost.ToLowerInvariant();

        // Google Drive: https://drive.google.com/file/d/<ID>/view... → https://drive.google.com/uc?export=download&id=<ID>
        if (host == "drive.google.com")
        {
            const string marker = "/file/d/";
            var idx = uri.AbsolutePath.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var rest = uri.AbsolutePath[(idx + marker.Length)..];
                var slash = rest.IndexOf('/');
                var fileId = slash > 0 ? rest[..slash] : rest;
                if (!string.IsNullOrWhiteSpace(fileId))
                {
                    return $"https://drive.google.com/uc?export=download&id={Uri.EscapeDataString(fileId)}";
                }
            }
        }

        // GitHub blob: https://github.com/user/repo/blob/branch/path → https://raw.githubusercontent.com/user/repo/branch/path
        if (host is "github.com" or "www.github.com")
        {
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 5 && string.Equals(segments[2], "blob", StringComparison.OrdinalIgnoreCase))
            {
                var tail = string.Join('/', segments.Skip(3));
                return $"https://raw.githubusercontent.com/{segments[0]}/{segments[1]}/{tail}";
            }
        }

        // Dropbox: dl=0 → dl=1
        if (host is "dropbox.com" or "www.dropbox.com")
        {
            if (value.Contains("dl=0", StringComparison.OrdinalIgnoreCase))
            {
                return value.Replace("dl=0", "dl=1", StringComparison.OrdinalIgnoreCase);
            }

            if (!value.Contains("dl=1", StringComparison.OrdinalIgnoreCase))
            {
                return value.Contains('?') ? value + "&dl=1" : value + "?dl=1";
            }
        }

        return value;
    }

    /// <summary>Возвращает <c>true</c>, если строка — сетевой UNC-путь (<c>\\SERVER\...</c>) или локальный путь к файлу.</summary>
    public static bool IsNetworkOrLocalPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return trimmed.Length > 4 && trimmed.IndexOf('\\', 2) > 2;
        }

        return Path.IsPathRooted(trimmed) && !trimmed.Contains("://", StringComparison.Ordinal);
    }

    /// <summary>Проверяет, что источник обновлений — <c>https://</c>, UNC-путь (<c>\\SERVER\...</c>) или локальный путь.</summary>
    public static bool IsValidUpdateSource(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (IsNetworkOrLocalPath(value))
        {
            return true;
        }

        return Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
    }

    /// <summary>Разбирает время в формате <c>HH:mm</c>.</summary>
    public static bool TryParseTime(string? value, out TimeOnly time) =>
        TimeOnly.TryParseExact(
            value?.Trim(),
            ["HH:mm", "H:mm"],
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None,
            out time);

    /// <summary>Проверяет, входит ли текущее время в рабочие часы (поддерживает переход через полночь).</summary>
    public static bool IsWithinWorkHours(BrowserConfig config, TimeOnly now)
    {
        if (!config.ScheduleEnabled)
        {
            return true;
        }

        if (!TryParseTime(config.WorkStartTime, out var start) ||
            !TryParseTime(config.WorkEndTime, out var end))
        {
            return true;
        }

        if (start == end)
        {
            return true;
        }

        return start < end
            ? now >= start && now < end
            : now >= start || now < end;
    }

    /// <summary>Десериализует, нормализует и валидирует JSON-строку конфигурации.</summary>
    public static BrowserConfig ParseAndValidate(string json)
    {
        BrowserConfig? config;
        try
        {
            config = JsonSerializer.Deserialize<BrowserConfig>(json, ReadOptions);
        }
        catch (JsonException ex)
        {
            var position = ex.LineNumber is { } line
                ? $" (строка {line + 1}, позиция {ex.BytePositionInLine + 1})"
                : string.Empty;
            throw new ConfigurationException($"Ошибка формата {FileName}{position}:\n{ex.Message}", ex);
        }

        if (config is null)
        {
            throw new ConfigurationException($"Файл {FileName} пуст или содержит null.");
        }

        Prepare(config);
        return config;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Не критично.
        }
    }

    private static void Normalize(BrowserConfig config)
    {
        config.StartUrl = NormalizeUrl(config.StartUrl);
        config.AdminExitPassword ??= string.Empty;
        if (string.IsNullOrEmpty(config.SettingsPassword))
        {
            // Без пароля в настройки было бы не попасть — возвращаем значение по умолчанию.
            config.SettingsPassword = BrowserConfig.DefaultSettingsPassword;
        }

        if (config.ZoomPercent == 0)
        {
            config.ZoomPercent = 100;
        }

        config.Theme = string.Equals(config.Theme?.Trim(), "Dark", StringComparison.OrdinalIgnoreCase)
            ? "Dark"
            : "Light";
        config.Language = LocalizationService.NormalizeLanguage(config.Language);

        config.WorkStartTime = string.IsNullOrWhiteSpace(config.WorkStartTime) ? "08:00" : config.WorkStartTime.Trim();
        config.WorkEndTime = string.IsNullOrWhiteSpace(config.WorkEndTime) ? "20:00" : config.WorkEndTime.Trim();
        config.ScheduleMessage = string.IsNullOrWhiteSpace(config.ScheduleMessage)
            ? "Киоск временно не работает."
            : config.ScheduleMessage.Trim();
        config.RemoteConfigUrl = NormalizeRemoteSourceUrl(config.RemoteConfigUrl);
        config.AutoUpdateUrl = NormalizeRemoteSourceUrl(config.AutoUpdateUrl);

        config.AllowedDomains = CleanList(config.AllowedDomains ?? [])
            .Where(d => !string.Equals(d, "http", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(d, "https", StringComparison.OrdinalIgnoreCase))
            .ToList();
        config.AllowedPathPrefixes = CleanList(config.AllowedPathPrefixes ?? []);
        config.CustomBlockedAdDomains = CleanList(config.CustomBlockedAdDomains ?? []);
        config.QuickSites = (config.QuickSites ?? [])
            .Where(s => s is not null && !string.IsNullOrWhiteSpace(s.Title) && !string.IsNullOrWhiteSpace(s.Url))
            .Select(s => new AllowedSite { Title = s.Title.Trim(), Url = NormalizeUrl(s.Url) })
            .ToList();

        SyncQuickSiteDomains(config);
    }

    /// <summary>
    /// Исправляет частые опечатки при вставке URL (например, <c>https://https://site.com</c>
    /// или адрес без протокола <c>site.com</c>).
    /// </summary>
    public static string NormalizeUrl(string? raw)
    {
        var url = (raw ?? string.Empty).Trim();
        if (url.Length == 0)
        {
            return string.Empty;
        }

        // Убираем случайное дублирование протокола при вставке поверх "https://".
        while (true)
        {
            if (url.StartsWith("https://https://", StringComparison.OrdinalIgnoreCase))
            {
                url = "https://" + url["https://https://".Length..];
            }
            else if (url.StartsWith("https://http://", StringComparison.OrdinalIgnoreCase))
            {
                url = "http://" + url["https://http://".Length..];
            }
            else if (url.StartsWith("http://https://", StringComparison.OrdinalIgnoreCase))
            {
                url = "https://" + url["http://https://".Length..];
            }
            else if (url.StartsWith("http://http://", StringComparison.OrdinalIgnoreCase))
            {
                url = "http://" + url["http://http://".Length..];
            }
            else
            {
                break;
            }
        }

        if (!url.Contains("://", StringComparison.Ordinal))
        {
            url = "https://" + url;
        }

        return url;
    }

    /// <summary>
    /// Извлекает базовый домен из URL (убирая ведущий <c>www.</c>, чтобы разрешить и корень, и поддомены).
    /// </summary>
    public static string? ExtractDomainForWhitelist(string? url)
    {
        var normalized = NormalizeUrl(url);
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0 || host is "http" or "https")
        {
            return null;
        }

        if (host.StartsWith("www.", StringComparison.Ordinal) && host.IndexOf('.', 4) > 0)
        {
            host = host[4..];
        }

        return host;
    }

    private static void SyncQuickSiteDomains(BrowserConfig config)
    {
        // Сайты из вкладок быстрого перехода автоматически добавляются в белый список,
        // если их домен ещё не покрыт существующим правилом (точным совпадением или родительским доменом).
        foreach (var site in config.QuickSites)
        {
            var host = ExtractDomainForWhitelist(site.Url);
            if (host is null)
            {
                continue;
            }

            Uri.TryCreate(site.Url, UriKind.Absolute, out var uri);
            var allowSubdomain = uri?.HostNameType == UriHostNameType.Dns;
            if (IsHostAlreadyCovered(config.AllowedDomains, host, allowSubdomain))
            {
                continue;
            }

            config.AllowedDomains.Add(host);
        }
    }

    private static bool IsHostAlreadyCovered(IEnumerable<string> allowedDomains, string host, bool allowSubdomain)
    {
        foreach (var raw in allowedDomains)
        {
            var domain = raw.Trim();
            if (domain.Contains("://", StringComparison.Ordinal) &&
                Uri.TryCreate(domain, UriKind.Absolute, out var asUri))
            {
                domain = asUri.IdnHost;
            }

            if (domain.StartsWith("*.", StringComparison.Ordinal))
            {
                domain = domain[2..];
            }

            domain = domain.Trim('.').ToLowerInvariant();
            if (domain.Length == 0)
            {
                continue;
            }

            if (string.Equals(host, domain, StringComparison.Ordinal))
            {
                return true;
            }

            if (allowSubdomain &&
                host.Length > domain.Length + 1 &&
                host.EndsWith(domain, StringComparison.Ordinal) &&
                host[host.Length - domain.Length - 1] == '.')
            {
                return true;
            }
        }

        return false;
    }

    private static List<string> CleanList(IEnumerable<string?> source) =>
        source.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).ToList();

    private static void Validate(BrowserConfig config)
    {
        if (config.IdleResetMinutes < 0)
        {
            throw new ConfigurationException("Таймаут сброса по бездействию (IdleResetMinutes) не может быть отрицательным.");
        }

        if (config.MaxOpenTabs < 0)
        {
            throw new ConfigurationException("Лимит открытых вкладок (MaxOpenTabs) не может быть отрицательным.");
        }

        if (config.ZoomPercent is < 80 or > 200)
        {
            throw new ConfigurationException("Масштаб страницы (ZoomPercent) должен быть в диапазоне от 80 до 200%.");
        }

        if (config.ScheduleEnabled)
        {
            if (!TryParseTime(config.WorkStartTime, out _) || !TryParseTime(config.WorkEndTime, out _))
            {
                throw new ConfigurationException("Время работы (WorkStartTime / WorkEndTime) должно быть в формате ЧЧ:ММ, например 08:00 и 20:00.");
            }
        }

        if (config.RemoteConfigIntervalMinutes < 0)
        {
            throw new ConfigurationException("Интервал удалённого обновления (RemoteConfigIntervalMinutes) не может быть отрицательным.");
        }

        if (!string.IsNullOrEmpty(config.RemoteConfigUrl) && !IsValidUpdateSource(config.RemoteConfigUrl))
        {
            throw new ConfigurationException(
                "Путь удалённой конфигурации (RemoteConfigUrl) должен быть HTTPS-ссылкой (https://...) или сетевой/локальной папкой (\\\\SERVER\\SCB\\config.json).");
        }

        if (config.AutoUpdateIntervalMinutes < 0)
        {
            throw new ConfigurationException("Интервал проверки обновлений (AutoUpdateIntervalMinutes) не может быть отрицательным.");
        }

        if (!string.IsNullOrEmpty(config.AutoUpdateUrl) && !IsValidUpdateSource(config.AutoUpdateUrl))
        {
            throw new ConfigurationException(
                "Путь автообновления (AutoUpdateUrl) должен быть HTTPS-ссылкой (https://...) или сетевой/локальной папкой (\\\\SERVER\\SCB\\update.json).");
        }

        if (config.AllowedDomains.Count == 0)
        {
            throw new ConfigurationException("Не задан ни один разрешённый домен (AllowedDomains).");
        }

        if (!Uri.TryCreate(config.StartUrl, UriKind.Absolute, out var start) ||
            (start.Scheme != Uri.UriSchemeHttp && start.Scheme != Uri.UriSchemeHttps))
        {
            throw new ConfigurationException(
                $"Стартовая страница (StartUrl) должна быть абсолютным адресом http:// или https://.\nТекущее значение: \"{config.StartUrl}\"");
        }

        foreach (var site in config.QuickSites)
        {
            if (!Uri.TryCreate(site.Url, UriKind.Absolute, out var siteUri) ||
                (siteUri.Scheme != Uri.UriSchemeHttp && siteUri.Scheme != Uri.UriSchemeHttps))
            {
                throw new ConfigurationException(
                    $"Адрес вкладки \"{site.Title}\" должен начинаться с http:// или https://.\nТекущее значение: \"{site.Url}\"");
            }
        }
    }
}
