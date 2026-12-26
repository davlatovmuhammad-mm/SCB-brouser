namespace RestrictedBrowser.Services;

/// <summary>
/// Встроенный блокировщик рекламы: сетевая фильтрация рекламных и трекинговых доменов
/// + косметический CSS-скрипт для скрытия пустых рекламных контейнеров.
/// </summary>
public static class AdBlockService
{
    private static readonly HashSet<string> BlockedDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        // Google Ads / DoubleClick / AdSense
        "doubleclick.net",
        "googlesyndication.com",
        "googleadservices.com",
        "googletagservices.com",
        "adservice.google.com",
        "adservice.google.ru",
        "pagead2.googlesyndication.com",
        "tpc.googlesyndication.com",
        "fundingchoicesmessages.google.com",

        // Яндекс / Mail.ru / VK реклама
        "an.yandex.ru",
        "yandexadexchange.net",
        "adfox.ru",
        "ads.adfox.ru",
        "banners.adfox.ru",
        "ad.mail.ru",
        "target.my.com",
        "r.my.com",

        // Крупные международные рекламные сети и спортивные баннерные сети
        "lsapp.tech",
        "ads.fs.lsapp.tech",
        "criteo.com",
        "criteo.net",
        "taboola.com",
        "outbrain.com",
        "adnxs.com",
        "pubmatic.com",
        "rubiconproject.com",
        "openx.net",
        "casalemedia.com",
        "amazon-adsystem.com",
        "adroll.com",
        "mgid.com",
        "propellerads.com",
        "popads.net",
        "popcash.net",
        "exoclick.com",
        "trafficjunky.net",
        "revcontent.com",
        "bidswitch.net",
        "smartadserver.com",
        "moatads.com",
        "adsrvr.org",
        "adform.net",
        "adcolony.com",
        "unityads.unity3d.com",
        "mediavine.com",
        "adthrive.com",
        "sharethrough.com",
        "33across.com",
        "indexww.com",
        "lijit.com",
        "teads.tv",
        "yieldmo.com",
        "zemanta.com",
        "quantserve.com",
        "scorecardresearch.com",
        "hotjar.com",
        "clarity.ms",
    };

    private static readonly string[] BlockedHostPrefixes =
    [
        "ads.",
        "ad.",
        "adservice.",
        "adserver.",
        "banner.",
        "banners.",
        "doubleclick.",
    ];

    private static readonly string[] BlockedPathFragments =
    [
        "/pagead/",
        "/adservice/",
        "/ads/delivery/",
        "/delivery/ck.php",
        "/delivery/ajs.php",
        "/gampad/ads",
    ];

    /// <summary>
    /// Косметический скрипт: скрывает типовые рекламные слоты и баннеры,
    /// чтобы после сетевой блокировки не оставалось пустых прямоугольников.
    /// </summary>
    public const string CosmeticFilterScript = """
        (() => {
            if (window.__scbAdBlockApplied) return;
            window.__scbAdBlockApplied = true;

            const style = document.createElement('style');
            style.id = '__scb_adblock_style';
            style.textContent = `
                ins.adsbygoogle,
                iframe[src*="doubleclick.net"],
                iframe[src*="googlesyndication.com"],
                iframe[src*="googleadservices.com"],
                iframe[src*="lsapp.tech"],
                iframe[src*="adfox.ru"],
                iframe[src*="yandexadexchange"],
                iframe[src*="criteo."],
                iframe[src*="taboola."],
                iframe[src*="outbrain."],
                [id^="google_ads_iframe"],
                [id^="div-gpt-ad"],
                [id^="yandex_rtb_"],
                [data-ad-slot],
                [data-ad-client],
                [data-google-query-id],
                .adsbygoogle,
                .ad-banner,
                .ad-container,
                .ad-wrapper,
                .ad-slot,
                .ads-banner,
                .ads-container,
                .ads__container,
                .banner-ad,
                .sticky-ad,
                .top-ad-banner {
                    display: none !important;
                    visibility: hidden !important;
                    height: 0 !important;
                    min-height: 0 !important;
                    max-height: 0 !important;
                    overflow: hidden !important;
                    pointer-events: none !important;
                }
            `;
            (document.head || document.documentElement).appendChild(style);
        })();
        """;

    /// <summary>
    /// Возвращает <c>true</c>, если сетевой запрос относится к рекламе или трекерам.
    /// </summary>
    public static bool ShouldBlockRequest(string? requestUrl)
    {
        if (string.IsNullOrWhiteSpace(requestUrl) ||
            !Uri.TryCreate(requestUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0)
        {
            return false;
        }

        if (IsHostBlocked(host))
        {
            return true;
        }

        var path = uri.AbsolutePath;
        foreach (var fragment in BlockedPathFragments)
        {
            if (path.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHostBlocked(string host)
    {
        if (BlockedDomains.Contains(host))
        {
            return true;
        }

        // Проверяем родительские домены (например, sub.doubleclick.net → doubleclick.net).
        var dotIndex = host.IndexOf('.');
        while (dotIndex > 0 && dotIndex < host.Length - 1)
        {
            var parent = host[(dotIndex + 1)..];
            if (BlockedDomains.Contains(parent))
            {
                return true;
            }

            dotIndex = host.IndexOf('.', dotIndex + 1);
        }

        foreach (var prefix in BlockedHostPrefixes)
        {
            if (host.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
