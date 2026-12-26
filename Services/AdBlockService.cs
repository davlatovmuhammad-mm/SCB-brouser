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
    /// Косметический скрипт: скрывает типовые рекламные слоты, баннеры, заглушки [AD]
    /// и подписи «Реклама» (включая динамически подгружаемые блоки через MutationObserver).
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
                [id*="lsadvert"],
                [class*="lsadvert"],
                [class*="adsenvelope"],
                [class*="boxOverContent"],
                [class*="banner--"],
                [data-ad-slot],
                [data-ad-client],
                [data-google-query-id],
                [data-testid*="ad-slot"],
                [data-testid*="banner"],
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
                .top-ad-banner,
                .ytd-ad-slot-renderer,
                .ytd-banner-promo-renderer,
                #player-ads,
                #masthead-ad {
                    display: none !important;
                    visibility: hidden !important;
                    height: 0 !important;
                    min-height: 0 !important;
                    max-height: 0 !important;
                    margin: 0 !important;
                    padding: 0 !important;
                    overflow: hidden !important;
                    pointer-events: none !important;
                }
            `;
            (document.head || document.documentElement).appendChild(style);

            const AD_LABELS = new Set(['ad', 'ads', 'реклама', 'advertisement', 'sponsored']);

            const hideAdPlaceholders = (root) => {
                if (!root || !root.querySelectorAll) return;
                const candidates = root.querySelectorAll('div, section, aside, span, a');
                for (const el of candidates) {
                    if (el.dataset && el.dataset.scbChecked) continue;
                    const text = (el.textContent || '').trim().toLowerCase();
                    if (text.length > 0 && text.length <= 16 && AD_LABELS.has(text)) {
                        // Не скрываем крупные контейнеры со всей страницей, только локальные блоки-заглушки.
                        const rect = el.getBoundingClientRect();
                        if (rect.height > 0 && rect.height <= 360 && rect.width <= 1200) {
                            const target = (el.parentElement && (el.parentElement.textContent || '').trim().toLowerCase() === text)
                                ? el.parentElement
                                : el;
                            target.style.setProperty('display', 'none', 'important');
                        }
                    }
                    if (el.dataset) el.dataset.scbChecked = '1';
                }
            };

            const scheduleSweep = () => {
                if (window.__scbAdSweepScheduled) return;
                window.__scbAdSweepScheduled = true;
                requestAnimationFrame(() => {
                    window.__scbAdSweepScheduled = false;
                    hideAdPlaceholders(document.body);
                });
            };

            if (document.readyState === 'loading') {
                document.addEventListener('DOMContentLoaded', scheduleSweep, { once: true });
            } else {
                scheduleSweep();
            }

            const observer = new MutationObserver(scheduleSweep);
            const startObserver = () => {
                if (document.body) {
                    observer.observe(document.body, { childList: true, subtree: true });
                }
            };
            if (document.body) startObserver();
            else document.addEventListener('DOMContentLoaded', startObserver, { once: true });
        })();
        """;

    /// <summary>
    /// Возвращает <c>true</c>, если сетевой запрос относится к рекламе или трекерам.
    /// </summary>
    public static bool ShouldBlockRequest(string? requestUrl, IReadOnlyList<string>? customBlockedDomains = null)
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

        if (IsHostBlocked(host, customBlockedDomains))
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

    private static bool IsHostBlocked(string host, IReadOnlyList<string>? customBlockedDomains)
    {
        if (BlockedDomains.Contains(host))
        {
            return true;
        }

        if (customBlockedDomains is { Count: > 0 })
        {
            foreach (var raw in customBlockedDomains)
            {
                var custom = raw.Trim().TrimStart('*', '.').ToLowerInvariant();
                if (custom.Length == 0)
                {
                    continue;
                }

                if (string.Equals(host, custom, StringComparison.Ordinal) ||
                    (host.Length > custom.Length + 1 &&
                     host.EndsWith(custom, StringComparison.Ordinal) &&
                     host[host.Length - custom.Length - 1] == '.'))
                {
                    return true;
                }
            }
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
