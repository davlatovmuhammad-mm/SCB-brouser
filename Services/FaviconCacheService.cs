using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RestrictedBrowser.Services;

/// <summary>
/// Кэширует иконки сайтов (favicon) на диске в <c>%LocalAppData%\RestrictedBrowser\FaviconCache</c>
/// для мгновенного отображения при запуске и подгружает отсутствующие иконки в фоне.
/// </summary>
public static class FaviconCacheService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(4),
    };

    static FaviconCacheService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 RestrictedBrowser");
    }

    private static string CacheFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RestrictedBrowser",
        "FaviconCache");

    /// <summary>Мгновенно загружает сохранённую иконку с диска, если она есть в кэше.</summary>
    public static ImageSource? TryLoadFromCache(string? url)
    {
        var path = GetCachePath(url);
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var bytes = File.ReadAllBytes(path);
            return DecodeImage(bytes);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            return null;
        }
    }

    /// <summary>Сохраняет PNG-иконку (полученную от WebView2) в кэш на диск.</summary>
    public static void SavePngToCache(string? url, byte[] pngBytes)
    {
        if (pngBytes.Length == 0)
        {
            return;
        }

        var path = GetCachePath(url);
        if (path is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(CacheFolder);
            File.WriteAllBytes(path, pngBytes);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    /// <summary>
    /// В фоне пытается быстро скачать иконку сайта при старте (если её ещё нет на диске),
    /// сохраняет её в кэш и возвращает готовый <see cref="ImageSource"/>.
    /// </summary>
    public static async Task<ImageSource?> PrefetchAsync(string? url, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var cached = TryLoadFromCache(url);
        if (cached is not null)
        {
            return cached;
        }

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0)
        {
            return null;
        }

        // 1. Сначала пробуем напрямую /favicon.ico (работает и для локальных/корпоративных сайтов).
        var directUrl = $"{uri.Scheme}://{uri.Authority}/favicon.ico";
        var image = await TryDownloadAndCacheAsync(url, directUrl, cancellationToken);
        if (image is not null)
        {
            return image;
        }

        // 2. Резервный вариант через сервис фавиконок Google (для публичных доменов).
        if (uri.HostNameType == UriHostNameType.Dns && host.Contains('.'))
        {
            var fallbackUrl = $"https://www.google.com/s2/favicons?sz=32&domain={Uri.EscapeDataString(host)}";
            return await TryDownloadAndCacheAsync(url, fallbackUrl, cancellationToken);
        }

        return null;
    }

    private static async Task<ImageSource?> TryDownloadAndCacheAsync(
        string siteUrl,
        string iconUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await Http.GetAsync(iconUrl, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            if (bytes.Length == 0 || bytes.Length > 512 * 1024)
            {
                return null;
            }

            var bitmap = DecodeImage(bytes);
            if (bitmap is null)
            {
                return null;
            }

            SaveBitmapAsPng(siteUrl, bitmap);
            return bitmap;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            return null;
        }
    }

    private static BitmapImage? DecodeImage(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(bytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 32;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private static void SaveBitmapAsPng(string siteUrl, BitmapSource bitmap)
    {
        var path = GetCachePath(siteUrl);
        if (path is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(CacheFolder);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            File.WriteAllBytes(path, ms.ToArray());
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    private static string? GetCachePath(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0)
        {
            return null;
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        var safeHost = new string(host.Select(c => invalidChars.Contains(c) ? '_' : c).ToArray());
        return Path.Combine(CacheFolder, $"{safeHost}.png");
    }
}

