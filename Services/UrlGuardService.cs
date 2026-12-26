using System.Globalization;
using RestrictedBrowser.Models;

namespace RestrictedBrowser.Services;

/// <summary>
/// Проверяет URL по жёсткому белому списку: только http/https, разрешённые домены
/// (точное совпадение или поддомен) и, опционально, разрешённые префиксы пути.
/// </summary>
public sealed class UrlGuardService
{
    private static readonly IdnMapping Idn = new();

    private readonly string[] _domains;
    private readonly string[] _pathPrefixes;

    public UrlGuardService(IEnumerable<string> allowedDomains, IEnumerable<string>? allowedPathPrefixes = null)
    {
        ArgumentNullException.ThrowIfNull(allowedDomains);

        _domains = allowedDomains
            .Select(NormalizeDomain)
            .Where(d => d.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (_domains.Length == 0)
        {
            throw new ArgumentException("Список разрешённых доменов (AllowedDomains) пуст.", nameof(allowedDomains));
        }

        _pathPrefixes = (allowedPathPrefixes ?? [])
            .Select(NormalizePathPrefix)
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    public UrlGuardService(BrowserConfig config)
        : this(config.AllowedDomains, config.AllowedPathPrefixes)
    {
    }

    public IReadOnlyList<string> AllowedDomains => _domains;

    public IReadOnlyList<string> AllowedPathPrefixes => _pathPrefixes;

    /// <summary>
    /// Возвращает <c>true</c>, если адрес разрешён для навигации в основном окне.
    /// </summary>
    public bool IsUrlAllowed(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        return IsUriAllowed(uri);
    }

    /// <summary>
    /// Проверка для навигации внутри iframe. Дополнительно разрешает служебные
    /// пустые документы (<c>about:blank</c>, <c>about:srcdoc</c>), которые не могут загрузить сторонний контент.
    /// </summary>
    public bool IsFrameUrlAllowed(string? url)
    {
        if (string.Equals(url, "about:blank", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(url, "about:srcdoc", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IsUrlAllowed(url);
    }

    public bool IsUriAllowed(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);

        if (!uri.IsAbsoluteUri)
        {
            return false;
        }

        // 1. Только http и https.
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        // 2. Адреса вида https://user:pass@host часто используются для фишинга — запрещаем.
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        // 3. Хост: точное совпадение или поддомен разрешённого домена.
        if (!IsHostAllowed(uri))
        {
            return false;
        }

        // 4. Необязательный фильтр по пути.
        return IsPathAllowed(uri.AbsolutePath);
    }

    private bool IsHostAllowed(Uri uri)
    {
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0)
        {
            return false;
        }

        var subdomainsPossible = uri.HostNameType == UriHostNameType.Dns;

        foreach (var domain in _domains)
        {
            if (string.Equals(host, domain, StringComparison.Ordinal))
            {
                return true;
            }

            if (subdomainsPossible &&
                host.Length > domain.Length + 1 &&
                host.EndsWith(domain, StringComparison.Ordinal) &&
                host[host.Length - domain.Length - 1] == '.')
            {
                return true;
            }
        }

        return false;
    }

    private bool IsPathAllowed(string path)
    {
        if (_pathPrefixes.Length == 0)
        {
            return true;
        }

        if (string.IsNullOrEmpty(path))
        {
            path = "/";
        }

        foreach (var prefix in _pathPrefixes)
        {
            if (prefix == "/")
            {
                return true;
            }

            if (!path.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            // Граница сегмента: "/docs" разрешает "/docs" и "/docs/...", но не "/docs-evil".
            if (prefix.EndsWith('/') || path.Length == prefix.Length || path[prefix.Length] == '/')
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeDomain(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var domain = value.Trim();

        // Допускаем, что в конфиге указали полный URL вместо домена.
        if (domain.Contains("://", StringComparison.Ordinal) &&
            Uri.TryCreate(domain, UriKind.Absolute, out var asUri))
        {
            domain = asUri.Host;
        }

        if (domain.StartsWith("*.", StringComparison.Ordinal))
        {
            domain = domain[2..];
        }

        domain = domain.Trim('.').ToLowerInvariant();
        if (domain.Length == 0)
        {
            return string.Empty;
        }

        // Интернационализированные домены сравниваем в punycode, как Uri.IdnHost.
        try
        {
            domain = Idn.GetAscii(domain).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            // IP-адрес или нестандартное имя — оставляем как есть.
        }

        return domain;
    }

    private static string NormalizePathPrefix(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var prefix = value.Trim();
        return prefix.StartsWith('/') ? prefix : "/" + prefix;
    }
}

