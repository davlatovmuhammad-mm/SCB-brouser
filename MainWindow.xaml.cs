using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using RestrictedBrowser.Models;
using RestrictedBrowser.Services;
using RestrictedBrowser.Views;

namespace RestrictedBrowser;

public partial class MainWindow : Window
{
    private static readonly TimeSpan NotificationDuration = TimeSpan.FromSeconds(3);
    private const int AutoRetrySeconds = 10;
    private const int MinZoomPercent = 50;
    private const int MaxZoomPercent = 200;
    private const int ZoomStepPercent = 10;

    private const string BlockPrintAndCopyScript = """
        (() => {
            if (window.__rbPrintCopyBlocked) return;
            window.__rbPrintCopyBlocked = true;

            window.print = () => {};

            const style = document.createElement('style');
            style.id = '__rb_block_print_copy_style';
            style.textContent = `
                @media print { html, body { display: none !important; visibility: hidden !important; } }
                html, body, body * { -webkit-user-select: none !important; user-select: none !important; }
                input, textarea, [contenteditable="true"], [contenteditable=""] {
                    -webkit-user-select: text !important;
                    user-select: text !important;
                }
            `;
            (document.head || document.documentElement).appendChild(style);

            const isEditable = (el) => {
                if (!el || !el.closest) return false;
                return Boolean(el.closest('input, textarea, [contenteditable="true"], [contenteditable=""]'));
            };

            const block = (e) => {
                if (!isEditable(e.target)) {
                    e.preventDefault();
                    e.stopPropagation();
                }
            };

            document.addEventListener('copy', block, true);
            document.addEventListener('cut', block, true);
            document.addEventListener('selectstart', block, true);
            window.addEventListener('beforeprint', (e) => { e.preventDefault(); }, true);
        })();
        """;

    private readonly DispatcherTimer _notificationTimer;
    private readonly DispatcherTimer _errorRetryTimer;
    private readonly DispatcherTimer _scheduleTimer;
    private readonly IdleMonitorService _idleMonitor;
    private readonly PasswordLockoutService _passwordLockout = new();
    private readonly RemoteConfigService _remoteConfig;
    private readonly AutoUpdateService _autoUpdate;
    private readonly CancellationTokenSource _lifetimeCts = new();

    private readonly ObservableCollection<BrowserTab> _openTabs = [];

    private BrowserConfig _config;
    private UrlGuardService _guard;
    private CoreWebView2Environment? _webViewEnvironment;

    private List<QuickSiteBookmark> _bookmarks = [];
    private BrowserTab? _activeTab;

    private bool _exitAuthorized;
    private bool _exitCleanupInProgress;
    private bool _exitCleanupCompleted;
    private bool _adminDialogOpen;
    private bool _idleResetInProgress;
    private bool _isNightModeActive;

    public MainWindow(BrowserConfig config, UrlGuardService guard)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));

        InitializeComponent();

        OpenTabsPanel.ItemsSource = _openTabs;

        _notificationTimer = new DispatcherTimer { Interval = NotificationDuration };
        _notificationTimer.Tick += (_, _) => HideNotification();

        _errorRetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _errorRetryTimer.Tick += ErrorRetryTimer_Tick;

        _scheduleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _scheduleTimer.Tick += (_, _) => UpdateScheduleState();
        _scheduleTimer.Start();

        _idleMonitor = new IdleMonitorService();
        _idleMonitor.IdleTimeoutReached += IdleMonitor_TimeoutReached;
        _idleMonitor.Configure(_config.IdleResetMinutes);

        _remoteConfig = new RemoteConfigService(ConfigLoader.DefaultPath);
        _remoteConfig.ConfigUpdated += async (newConfig, newGuard) =>
        {
            await ApplyConfigAsync(newConfig, newGuard);
            ShowNotification(LocalizationService.Get("MsgRemoteConfigUpdated"), isError: false);
        };
        _remoteConfig.Configure(_config);

        _autoUpdate = new AutoUpdateService(() =>
        {
            App.ReleaseSingleInstanceForUpdate();
            Dispatcher.BeginInvoke(ForceClose);
        });
        _autoUpdate.Configure(_config);

        RebuildBookmarks();
        ApplyWindowMode();
        ApplyUiRestrictions();
        UpdateThemeToggleButton();
        UpdateScheduleState();
        UpdateNavigationButtons();

        Loaded += MainWindow_Loaded;
    }

    private static string ProfileFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RestrictedBrowser",
        "WebView2Profile");

    private CoreWebView2? ActiveCore => _activeTab?.WebView?.CoreWebView2;

    #region Инициализация и управление вкладками

    private void RebuildBookmarks()
    {
        var existingFavicons = _bookmarks
            .Where(b => b.Favicon is not null)
            .GroupBy(b => b.Url, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Favicon, StringComparer.OrdinalIgnoreCase);

        _bookmarks = _config.QuickSites
            .Where(s => _guard.IsUrlAllowed(s.Url))
            .Select(s =>
            {
                var bookmark = new QuickSiteBookmark(s.Title, s.Url);
                if (existingFavicons.TryGetValue(s.Url, out var favicon))
                {
                    bookmark.Favicon = favicon;
                }
                else
                {
                    // Мгновенно подгружаем сохранённую иконку с диска.
                    bookmark.Favicon = FaviconCacheService.TryLoadFromCache(s.Url);
                }

                return bookmark;
            })
            .ToList();

        QuickSitesPanel.ItemsSource = _bookmarks;
        UpdateActiveBookmarkHighlight();
        _ = PrefetchBookmarkFaviconsAsync();
    }

    private async Task PrefetchBookmarkFaviconsAsync()
    {
        var token = _lifetimeCts.Token;
        var missing = _bookmarks.Where(b => b.Favicon is null).ToList();
        if (missing.Count == 0)
        {
            return;
        }

        var tasks = missing.Select(async bookmark =>
        {
            var icon = await FaviconCacheService.PrefetchAsync(bookmark.Url, token);
            if (icon is null || token.IsCancellationRequested)
            {
                return;
            }

            await Dispatcher.InvokeAsync(() =>
            {
                if (bookmark.Favicon is null)
                {
                    bookmark.Favicon = icon;
                }

                foreach (var tab in _openTabs)
                {
                    if (tab.Favicon is null &&
                        (string.Equals(tab.BookmarkUrl, bookmark.Url, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(tab.HomeUrl, bookmark.Url, StringComparison.OrdinalIgnoreCase)))
                    {
                        tab.Favicon = icon;
                    }
                }
            });
        });

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
            // Окно закрыто.
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_Loaded;

        try
        {
            Directory.CreateDirectory(ProfileFolder);
            _webViewEnvironment = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: ProfileFolder);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            App.ShowWebView2RuntimeMissing(this);
            ForceClose();
            return;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            App.ShowError($"Не удалось инициализировать браузерный движок WebView2.\n\n{ex.Message}", this);
            ForceClose();
            return;
        }

        await OpenStartupTabAsync();

        // Фоновая проверка удалённой конфигурации при запуске, если задан HTTPS-адрес.
        if (!string.IsNullOrWhiteSpace(_config.RemoteConfigUrl) && _config.RemoteConfigIntervalMinutes > 0)
        {
            _ = _remoteConfig.CheckNowAsync();
        }

        // Фоновая проверка обновлений SCB при запуске, если задана ссылка на update.json.
        if (!string.IsNullOrWhiteSpace(_config.AutoUpdateUrl) && _config.AutoUpdateIntervalMinutes > 0)
        {
            _ = _autoUpdate.CheckAndApplyAsync();
        }
    }

    private Task OpenStartupTabAsync()
    {
        var matchingBookmark = FindMatchingBookmark(_config.StartUrl);
        var title = matchingBookmark?.Title ?? DescribeUrl(_config.StartUrl);
        var bookmarkUrl = matchingBookmark?.Url;
        return OpenNewTabAsync(title, _config.StartUrl, bookmarkUrl);
    }

    /// <summary>Открывает новую вкладку в верхней полосе и делает её активной.</summary>
    private async Task OpenNewTabAsync(string title, string url, string? bookmarkUrl = null)
    {
        if (_openTabs.Count >= 1)
        {
            if (!_config.AllowMultipleTabs)
            {
                if (_activeTab is not null)
                {
                    NavigateTabIfAllowed(_activeTab, url);
                }

                return;
            }

            if (_config.MaxOpenTabs > 0 && _openTabs.Count >= _config.MaxOpenTabs)
            {
                ShowNotification(LocalizationService.Get("MsgTabLimitReached", _config.MaxOpenTabs));
                return;
            }
        }

        var tab = new BrowserTab(title, url, bookmarkUrl)
        {
            // Сразу показываем кэшированную иконку, не дожидаясь полной загрузки сайта.
            Favicon = FaviconCacheService.TryLoadFromCache(url)
                ?? (bookmarkUrl is not null ? FaviconCacheService.TryLoadFromCache(bookmarkUrl) : null),
        };
        _openTabs.Add(tab);
        UpdateTabsCloseState();
        await ActivateTabAsync(tab);

        // Прокручиваем полосу вкладок к новой вкладке.
        OpenTabsScrollViewer.ScrollToRightEnd();
    }

    /// <summary>
    /// Переключает активную вкладку без перезагрузки, если она уже была открыта ранее.
    /// </summary>
    private async Task ActivateTabAsync(BrowserTab tab)
    {
        if (ReferenceEquals(_activeTab, tab) && tab.WebView is not null)
        {
            if (!tab.HasError)
            {
                tab.WebView.Focus();
            }

            return;
        }

        if (_activeTab is not null)
        {
            _activeTab.IsActive = false;
            if (_activeTab.WebView is not null)
            {
                _activeTab.WebView.Visibility = Visibility.Collapsed;
            }
        }

        _activeTab = tab;
        tab.IsActive = true;
        UpdateActiveBookmarkHighlight();

        if (tab.WebView is not null)
        {
            UpdateActiveTabView();
            LoadingIndicator.Visibility = tab.IsLoading ? Visibility.Visible : Visibility.Hidden;
            UpdateNavigationButtons();
            if (!tab.HasError)
            {
                tab.WebView.Focus();
            }

            return;
        }

        if (_webViewEnvironment is null)
        {
            return;
        }

        var webView = new WebView2
        {
            AllowExternalDrop = false,
            Visibility = Visibility.Visible,
        };
        tab.WebView = webView;
        tab.IsDisposed = false;
        tab.HasError = false;
        ErrorOverlay.Visibility = Visibility.Collapsed;
        _errorRetryTimer.Stop();
        WebViewHost.Children.Add(webView);
        UpdateNavigationButtons();

        try
        {
            await webView.EnsureCoreWebView2Async(_webViewEnvironment);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            CloseTabInternal(tab);
            App.ShowWebView2RuntimeMissing(this);
            ForceClose();
            return;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            CloseTabInternal(tab);
            ShowNotification($"Не удалось открыть вкладку «{tab.Title}»: {ex.Message}");
            return;
        }

        if (tab.IsDisposed)
        {
            webView.Dispose();
            return;
        }

        ApplyZoom(webView);
        webView.ZoomFactorChanged += (_, _) =>
        {
            if (ReferenceEquals(_activeTab, tab))
            {
                UpdateZoomDisplay();
            }
        };

        var core = webView.CoreWebView2;
        ConfigureSettings(core.Settings, _config.AllowZoom);
        ApplyWebViewColorScheme(core);
        await ApplyPrintCopyPolicyAsync(tab, core);
        await ApplyAdBlockPolicyAsync(tab, core);
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        SubscribeToEvents(tab, core);

        var isStillActive = ReferenceEquals(_activeTab, tab);
        webView.Visibility = isStillActive && !tab.HasError ? Visibility.Visible : Visibility.Collapsed;

        NavigateTabIfAllowed(tab, tab.HomeUrl);

        if (isStillActive)
        {
            UpdateNavigationButtons();
            webView.Focus();
        }
    }

    private async Task CloseTabAsync(BrowserTab tab)
    {
        if (_openTabs.Count <= 1)
        {
            return;
        }

        var index = _openTabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        var wasActive = ReferenceEquals(_activeTab, tab);
        CloseTabInternal(tab);

        if (wasActive && _openTabs.Count > 0)
        {
            var nextIndex = Math.Min(index, _openTabs.Count - 1);
            await ActivateTabAsync(_openTabs[nextIndex]);
        }
    }

    private void CloseTabInternal(BrowserTab tab)
    {
        DisposeTabWebView(tab);
        _openTabs.Remove(tab);
        if (ReferenceEquals(_activeTab, tab))
        {
            _activeTab = null;
        }

        UpdateTabsCloseState();
        UpdateActiveBookmarkHighlight();
    }

    private void UpdateTabsCloseState()
    {
        var canClose = _openTabs.Count > 1;
        foreach (var tab in _openTabs)
        {
            tab.CanClose = canClose;
        }
    }

    private void DisposeTabWebView(BrowserTab tab)
    {
        tab.IsDisposed = true;
        tab.IsLoading = false;

        if (tab.WebView is not { } webView)
        {
            return;
        }

        tab.WebView = null;
        WebViewHost.Children.Remove(webView);
        webView.Dispose();
    }

    private void ApplyWindowMode()
    {
        if (_config.Fullscreen)
        {
            WindowControlsPanel.Visibility = Visibility.Collapsed;
            RootFrame.Padding = new Thickness(0);

            if (WindowStyle == WindowStyle.None && WindowState == WindowState.Maximized && Topmost)
            {
                return;
            }

            // Порядок важен: сначала убираем рамку, затем разворачиваем — так окно перекрывает панель задач.
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowControlsPanel.Visibility = Visibility.Visible;
            Topmost = false;
            ResizeMode = ResizeMode.CanResize;
            if (WindowStyle == WindowStyle.None)
            {
                WindowStyle = WindowStyle.SingleBorderWindow;
                WindowState = WindowState.Normal;
            }

            UpdateWindowChromeVisuals();
        }
    }

    private void Window_StateChanged(object? sender, EventArgs e) => UpdateWindowChromeVisuals();

    private void UpdateWindowChromeVisuals()
    {
        var isMaximizedNormal = WindowState == WindowState.Maximized && !_config.Fullscreen;
        RootFrame.Padding = isMaximizedNormal ? new Thickness(7) : new Thickness(0);
        MaximizeWindowButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        MaximizeWindowButton.ToolTip = WindowState == WindowState.Maximized
            ? LocalizationService.Get("TipRestore")
            : LocalizationService.Get("TipMaximize");
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeWindow_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private void ApplyZoom(WebView2 webView)
    {
        webView.ZoomFactor = Math.Clamp(_config.ZoomPercent, MinZoomPercent, MaxZoomPercent) / 100.0;
    }

    private async Task ApplyPrintCopyPolicyAsync(BrowserTab tab, CoreWebView2 core)
    {
        if (_config.BlockPrintAndCopy)
        {
            if (tab.PrintCopyScriptId is null)
            {
                tab.PrintCopyScriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(BlockPrintAndCopyScript);
            }
        }
        else if (tab.PrintCopyScriptId is { } scriptId)
        {
            core.RemoveScriptToExecuteOnDocumentCreated(scriptId);
            tab.PrintCopyScriptId = null;
        }
    }

    private async Task ApplyAdBlockPolicyAsync(BrowserTab tab, CoreWebView2 core)
    {
        if (_config.BlockAds)
        {
            if (tab.AdBlockScriptId is null)
            {
                tab.AdBlockScriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(AdBlockService.CosmeticFilterScript);
            }
        }
        else if (tab.AdBlockScriptId is { } scriptId)
        {
            core.RemoveScriptToExecuteOnDocumentCreated(scriptId);
            tab.AdBlockScriptId = null;
        }
    }

    private void Core_WebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (!_config.BlockAds || _webViewEnvironment is null)
        {
            return;
        }

        // Основной документ защищён белым списком — режем только фоновые рекламные ресурсы/фреймы/скрипты.
        if (e.ResourceContext == CoreWebView2WebResourceContext.Document)
        {
            return;
        }

        if (AdBlockService.ShouldBlockRequest(e.Request.Uri, _config.CustomBlockedAdDomains))
        {
            e.Response = _webViewEnvironment.CreateWebResourceResponse(null, 403, "Blocked", string.Empty);
        }
    }

    private void Core_PermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e)
    {
        var allowed = e.PermissionKind switch
        {
            CoreWebView2PermissionKind.Camera or CoreWebView2PermissionKind.Microphone => _config.AllowCameraAndMic,
            CoreWebView2PermissionKind.Geolocation => _config.AllowGeolocation,
            CoreWebView2PermissionKind.Notifications => _config.AllowNotifications,
            _ => false,
        };

        e.State = allowed ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
        e.Handled = true;

        if (!allowed)
        {
            EventLogService.Warn("Permissions", $"Заблокирован запрос разрешения {e.PermissionKind} для {e.Uri}");
        }
    }

    private void UpdateScheduleState()
    {
        var now = DateTime.Now;
        var shouldBeNightMode = !ConfigLoader.IsWithinWorkHours(_config, TimeOnly.FromDateTime(now));

        if (shouldBeNightMode)
        {
            ScheduleClockText.Text = now.ToString("HH:mm");
            ScheduleMessageText.Text = _config.ScheduleMessage;
            ScheduleHoursText.Text = LocalizationService.Get("ScheduleHours", _config.WorkStartTime, _config.WorkEndTime);
        }

        if (shouldBeNightMode == _isNightModeActive)
        {
            return;
        }

        _isNightModeActive = shouldBeNightMode;
        if (_isNightModeActive)
        {
            WebViewHost.Visibility = Visibility.Collapsed;
            ScheduleOverlay.Visibility = Visibility.Visible;
            EventLogService.Info("Schedule", $"Включён ночной режим (рабочие часы {_config.WorkStartTime}–{_config.WorkEndTime})");
        }
        else
        {
            ScheduleOverlay.Visibility = Visibility.Collapsed;
            WebViewHost.Visibility = Visibility.Visible;
            EventLogService.Info("Schedule", "Выход из ночного режима — начало рабочего времени");
        }
    }

    private void ApplyUiRestrictions()
    {
        NewTabButton.Visibility = _config.AllowMultipleTabs ? Visibility.Visible : Visibility.Collapsed;
        ThemeToggleButton.Visibility = _config.ShowThemeToggle ? Visibility.Visible : Visibility.Collapsed;
        ZoomControlsBorder.Visibility = _config.AllowZoom ? Visibility.Visible : Visibility.Collapsed;

        foreach (var tab in _openTabs)
        {
            if (tab.WebView?.CoreWebView2 is { Settings: { } settings })
            {
                settings.IsZoomControlEnabled = _config.AllowZoom;
                settings.IsPinchZoomEnabled = _config.AllowZoom;
            }
        }
    }

    private static void ConfigureSettings(CoreWebView2Settings settings, bool allowZoom)
    {
        // Требуемые ограничения.
        settings.AreDefaultContextMenusEnabled = false;    // правый клик
        settings.AreDevToolsEnabled = false;               // F12 / инспектор
        settings.AreBrowserAcceleratorKeysEnabled = false; // Ctrl+L, Ctrl+O, Ctrl+N, Ctrl+P, Ctrl+S, F5 ...
        settings.IsStatusBarEnabled = false;

        // Масштабирование (включается/отключается из настроек).
        settings.IsZoomControlEnabled = allowZoom;
        settings.IsPinchZoomEnabled = allowZoom;

        // Дополнительное ужесточение.
        settings.IsBuiltInErrorPageEnabled = false;
        settings.IsSwipeNavigationEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.IsWebMessageEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
    }

    private void SubscribeToEvents(BrowserTab tab, CoreWebView2 core)
    {
        core.NavigationStarting += (_, e) => OnTabNavigationStarting(tab, e);
        core.NavigationCompleted += (_, e) => OnTabNavigationCompleted(tab, e);
        core.SourceChanged += (_, _) =>
        {
            if (ReferenceEquals(_activeTab, tab))
            {
                UpdateActiveBookmarkHighlight();
            }
        };
        core.DocumentTitleChanged += (_, _) =>
        {
            if (!tab.IsDisposed && !string.IsNullOrWhiteSpace(core.DocumentTitle))
            {
                tab.Title = core.DocumentTitle.Trim();
            }
        };
        core.FaviconChanged += (_, _) => _ = LoadFaviconAsync(tab, core);
        core.IsDocumentPlayingAudioChanged += (_, _) =>
        {
            if (!tab.IsDisposed)
            {
                tab.IsAudible = core.IsDocumentPlayingAudio;
            }
        };
        core.IsMutedChanged += (_, _) =>
        {
            if (!tab.IsDisposed)
            {
                tab.IsMuted = core.IsMuted;
            }
        };
        core.WebResourceRequested += Core_WebResourceRequested;
        core.PermissionRequested += Core_PermissionRequested;
        core.FrameNavigationStarting += Core_FrameNavigationStarting;
        core.NewWindowRequested += (_, e) => OnTabNewWindowRequested(tab, e);
        core.DownloadStarting += Core_DownloadStarting;
        core.LaunchingExternalUriScheme += Core_LaunchingExternalUriScheme;
        core.HistoryChanged += (_, _) =>
        {
            if (ReferenceEquals(_activeTab, tab))
            {
                UpdateNavigationButtons();
            }
        };
        core.ProcessFailed += (_, e) => OnTabProcessFailed(tab, e);
    }

    private async Task LoadFaviconAsync(BrowserTab tab, CoreWebView2 core)
    {
        try
        {
            using var stream = await core.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
            if (stream is null || tab.IsDisposed)
            {
                return;
            }

            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory);
            if (memory.Length == 0 || tab.IsDisposed)
            {
                return;
            }

            var pngBytes = memory.ToArray();
            memory.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = memory;
            bitmap.EndInit();
            bitmap.Freeze();

            tab.Favicon = bitmap;

            // Сохраняем PNG в дисковый кэш, чтобы при следующем запуске иконка появлялась мгновенно.
            FaviconCacheService.SavePngToCache(core.Source ?? tab.HomeUrl, pngBytes);
            if (tab.BookmarkUrl is not null)
            {
                FaviconCacheService.SavePngToCache(tab.BookmarkUrl, pngBytes);
                var bookmark = _bookmarks.FirstOrDefault(
                    b => string.Equals(b.Url, tab.BookmarkUrl, StringComparison.OrdinalIgnoreCase));
                if (bookmark is not null)
                {
                    bookmark.Favicon = bitmap;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    #endregion

    #region Перехват навигации

    private void OnTabNavigationStarting(BrowserTab tab, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!_guard.IsUrlAllowed(e.Uri))
        {
            e.Cancel = true;
            EventLogService.Warn("Navigation", $"Заблокирован переход: {e.Uri}");
            if (ReferenceEquals(_activeTab, tab))
            {
                ShowNotification(LocalizationService.Get("MsgBlockedNav", DescribeUrl(e.Uri)));
            }

            return;
        }

        tab.LastAttemptedUrl = e.Uri;
        tab.HasError = false;
        tab.IsLoading = true;
        if (ReferenceEquals(_activeTab, tab))
        {
            UpdateActiveTabView();
            UpdateActiveBookmarkHighlight();
            LoadingIndicator.Visibility = Visibility.Visible;
        }
    }

    private void OnTabNavigationCompleted(BrowserTab tab, CoreWebView2NavigationCompletedEventArgs e)
    {
        tab.IsLoading = false;

        if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
        {
            var (title, details) = DescribeWebError(e.WebErrorStatus);
            tab.HasError = true;
            tab.ErrorTitle = title;
            tab.ErrorDetails = details;
            tab.ErrorUrl = tab.LastAttemptedUrl ?? tab.HomeUrl;
            tab.RetrySecondsLeft = AutoRetrySeconds;
        }
        else if (e.IsSuccess)
        {
            tab.HasError = false;
            if (tab.WebView?.CoreWebView2 is { } core)
            {
                if (!string.IsNullOrWhiteSpace(core.DocumentTitle))
                {
                    tab.Title = core.DocumentTitle.Trim();
                }

                if (tab.Favicon is null)
                {
                    _ = LoadFaviconAsync(tab, core);
                }
            }
        }

        if (ReferenceEquals(_activeTab, tab))
        {
            LoadingIndicator.Visibility = Visibility.Hidden;
            UpdateActiveTabView();
            UpdateActiveBookmarkHighlight();
            UpdateNavigationButtons();
        }
    }

    private void Core_FrameNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (_config.StrictFrameCheck && !_guard.IsFrameUrlAllowed(e.Uri))
        {
            e.Cancel = true;
            Debug.WriteLine($"Blocked frame navigation: {e.Uri}");
        }
    }

    private async void OnTabNewWindowRequested(BrowserTab tab, CoreWebView2NewWindowRequestedEventArgs e)
    {
        // Никаких всплывающих окон: разрешённые ссылки открываем новой вкладкой (или в текущей, если вкладки ограничены).
        e.Handled = true;

        if (_guard.IsUrlAllowed(e.Uri))
        {
            if (!_config.AllowMultipleTabs)
            {
                NavigateTabIfAllowed(tab, e.Uri);
                return;
            }

            var matching = FindMatchingBookmark(e.Uri);
            await OpenNewTabAsync(DescribeUrl(e.Uri), e.Uri, matching?.Url);
        }
        else if (ReferenceEquals(_activeTab, tab))
        {
            EventLogService.Warn("Navigation", $"Заблокировано новое окно: {e.Uri}");
            ShowNotification(LocalizationService.Get("MsgBlockedPopup", DescribeUrl(e.Uri)));
        }
    }

    private void Core_DownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        if (_config.AllowDownloads)
        {
            return;
        }

        e.Cancel = true;
        EventLogService.Warn("Download", $"Заблокировано скачивание: {e.DownloadOperation?.Uri}");
        ShowNotification(LocalizationService.Get("MsgBlockedDownload"));
    }

    private void Core_LaunchingExternalUriScheme(object? sender, CoreWebView2LaunchingExternalUriSchemeEventArgs e)
    {
        // mailto:, tel:, ms-settings: и прочие внешние протоколы запрещены.
        e.Cancel = true;
        EventLogService.Warn("Security", $"Заблокирован внешний протокол: {e.Uri}");
        ShowNotification(LocalizationService.Get("MsgBlockedExternal", DescribeUrl(e.Uri)));
    }

    private void OnTabProcessFailed(BrowserTab tab, CoreWebView2ProcessFailedEventArgs e)
    {
        switch (e.ProcessFailedKind)
        {
            case CoreWebView2ProcessFailedKind.RenderProcessExited:
            case CoreWebView2ProcessFailedKind.RenderProcessUnresponsive:
                if (ReferenceEquals(_activeTab, tab))
                {
                    ShowNotification(LocalizationService.Get("MsgPageReloaded"));
                }

                tab.WebView?.CoreWebView2?.Reload();
                break;

            case CoreWebView2ProcessFailedKind.BrowserProcessExited:
                EventLogService.Error("WebView2", "Процесс браузера аварийно завершился");
                Dispatcher.BeginInvoke(() =>
                {
                    if (_config.AutoRestartOnCrash && App.TryRestartApplication())
                    {
                        EventLogService.Warn("App", "Запущен автоперезапуск после сбоя WebView2");
                        ForceClose();
                        return;
                    }

                    App.ShowError("Процесс браузера неожиданно завершился. Приложение будет закрыто.", this);
                    ForceClose();
                });
                break;
        }
    }

    #endregion

    #region Панель навигации, открытые вкладки и ошибки

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveCore is { CanGoBack: true } core)
        {
            core.GoBack();
        }
    }

    private void ForwardButton_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveCore is { CanGoForward: true } core)
        {
            core.GoForward();
        }
    }

    private void ReloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab is { HasError: true })
        {
            RetryActiveTab();
            return;
        }

        ActiveCore?.Reload();
    }

    private void HomeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab is not { } tab)
        {
            return;
        }

        tab.HasError = false;
        UpdateActiveTabView();
        NavigateTabIfAllowed(tab, tab.HomeUrl);
    }

    private async void NewTabButton_Click(object sender, RoutedEventArgs e)
    {
        if (_config.AllowMultipleTabs)
        {
            await OpenStartupTabAsync();
        }
    }

    private void OpenTab_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_config.EnableTabContextMenu || sender is not FrameworkElement { Tag: BrowserTab tab } element)
        {
            return;
        }

        e.Handled = true;

        var menu = new ContextMenu();

        var reloadItem = new MenuItem { Header = LocalizationService.Get("CtxTabReload") };
        reloadItem.Click += (_, _) =>
        {
            if (tab.HasError)
            {
                tab.HasError = false;
                if (ReferenceEquals(_activeTab, tab))
                {
                    UpdateActiveTabView();
                }

                NavigateTabIfAllowed(tab, tab.ErrorUrl ?? tab.HomeUrl);
            }
            else
            {
                tab.WebView?.CoreWebView2?.Reload();
            }
        };
        menu.Items.Add(reloadItem);

        if (_config.AllowMultipleTabs)
        {
            var duplicateItem = new MenuItem { Header = LocalizationService.Get("CtxTabDuplicate") };
            duplicateItem.Click += async (_, _) =>
            {
                var url = tab.WebView?.CoreWebView2?.Source;
                if (string.IsNullOrWhiteSpace(url) || !_guard.IsUrlAllowed(url))
                {
                    url = tab.HomeUrl;
                }

                await OpenNewTabAsync(tab.Title, url, tab.BookmarkUrl);
            };
            menu.Items.Add(duplicateItem);
        }

        var pinItem = new MenuItem
        {
            Header = tab.IsPinned ? LocalizationService.Get("CtxTabUnpin") : LocalizationService.Get("CtxTabPin"),
        };
        pinItem.Click += (_, _) => TogglePinTab(tab);
        menu.Items.Add(pinItem);

        if (tab.WebView?.CoreWebView2 is { } core)
        {
            var muteItem = new MenuItem
            {
                Header = tab.IsMuted ? LocalizationService.Get("CtxTabUnmute") : LocalizationService.Get("CtxTabMute"),
            };
            muteItem.Click += (_, _) =>
            {
                core.IsMuted = !core.IsMuted;
                tab.IsMuted = core.IsMuted;
            };
            menu.Items.Add(muteItem);
        }

        var otherClosable = _openTabs.Where(t => !ReferenceEquals(t, tab) && !t.IsPinned).ToList();
        if (tab.ShowCloseButton || otherClosable.Count > 0)
        {
            menu.Items.Add(new Separator());
        }

        if (tab.ShowCloseButton)
        {
            var closeItem = new MenuItem { Header = LocalizationService.Get("CtxTabClose") };
            closeItem.Click += async (_, _) => await CloseTabAsync(tab);
            menu.Items.Add(closeItem);
        }

        if (otherClosable.Count > 0)
        {
            var closeOthersItem = new MenuItem { Header = LocalizationService.Get("CtxTabCloseOthers") };
            closeOthersItem.Click += async (_, _) =>
            {
                foreach (var other in otherClosable)
                {
                    CloseTabInternal(other);
                }

                if (!ReferenceEquals(_activeTab, tab))
                {
                    await ActivateTabAsync(tab);
                }
            };
            menu.Items.Add(closeOthersItem);
        }

        menu.PlacementTarget = element;
        menu.IsOpen = true;
    }

    private async void OpenTab_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: BrowserTab tab })
        {
            return;
        }

        // Двойной клик закрепляет / открепляет вкладку (как в Chrome Refresh).
        if (e.ClickCount == 2)
        {
            e.Handled = true;
            TogglePinTab(tab);
            return;
        }

        await ActivateTabAsync(tab);
    }

    private void TogglePinTab(BrowserTab tab)
    {
        tab.IsPinned = !tab.IsPinned;

        // Закреплённые вкладки всегда идут в начале полосы.
        var currentIndex = _openTabs.IndexOf(tab);
        if (currentIndex >= 0)
        {
            var pinnedCount = _openTabs.Count(t => t.IsPinned && !ReferenceEquals(t, tab));
            var targetIndex = tab.IsPinned ? pinnedCount : Math.Max(pinnedCount, currentIndex);
            if (targetIndex != currentIndex)
            {
                _openTabs.Move(currentIndex, targetIndex);
            }
        }
    }

    private async void QuickSiteButton_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Средний клик по закладке открывает её в новой вкладке (если разрешены вкладки).
        if (_config.AllowMultipleTabs &&
            e.ChangedButton == MouseButton.Middle &&
            sender is Button { Tag: QuickSiteBookmark bookmark })
        {
            e.Handled = true;
            await OpenNewTabAsync(bookmark.Title, bookmark.Url, bookmark.Url);
        }
    }

    private async void OpenTab_MouseDown(object sender, MouseButtonEventArgs e)
    {
        // Закрытие вкладки средней кнопкой мыши (как в Chrome).
        if (e.ChangedButton == MouseButton.Middle && sender is FrameworkElement { Tag: BrowserTab tab })
        {
            e.Handled = true;
            await CloseTabAsync(tab);
        }
    }

    private async void CloseTabButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: BrowserTab tab })
        {
            await CloseTabAsync(tab);
        }
    }

    private void ToggleTabMute_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: BrowserTab { WebView.CoreWebView2: { } core } tab })
        {
            core.IsMuted = !core.IsMuted;
            tab.IsMuted = core.IsMuted;
        }
    }

    private async Task SwitchRelativeTabAsync(int offset)
    {
        if (_openTabs.Count <= 1 || _activeTab is null)
        {
            return;
        }

        var index = _openTabs.IndexOf(_activeTab);
        if (index < 0)
        {
            return;
        }

        var nextIndex = (index + offset + _openTabs.Count) % _openTabs.Count;
        await ActivateTabAsync(_openTabs[nextIndex]);
    }

    private async void QuickSiteButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: QuickSiteBookmark bookmark })
        {
            return;
        }

        // Если вкладка для этого сайта уже открыта — просто переключаемся на неё без перезагрузки.
        var existingTab = _openTabs.FirstOrDefault(t =>
            string.Equals(t.BookmarkUrl, bookmark.Url, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(t.HomeUrl, bookmark.Url, StringComparison.OrdinalIgnoreCase));

        if (existingTab is not null)
        {
            await ActivateTabAsync(existingTab);
        }
        else if (!_config.AllowMultipleTabs && _activeTab is not null)
        {
            NavigateTabIfAllowed(_activeTab, bookmark.Url);
        }
        else
        {
            await OpenNewTabAsync(bookmark.Title, bookmark.Url, bookmark.Url);
        }
    }

    private void RetryErrorButton_Click(object sender, RoutedEventArgs e) => RetryActiveTab();

    private void RetryActiveTab()
    {
        if (_activeTab is not { } tab)
        {
            return;
        }

        _errorRetryTimer.Stop();
        tab.HasError = false;
        UpdateActiveTabView();
        NavigateTabIfAllowed(tab, tab.ErrorUrl ?? tab.HomeUrl);
    }

    private void ErrorRetryTimer_Tick(object? sender, EventArgs e)
    {
        if (_adminDialogOpen || _activeTab is not { HasError: true } tab)
        {
            return;
        }

        tab.RetrySecondsLeft--;
        if (tab.RetrySecondsLeft <= 0)
        {
            RetryActiveTab();
            return;
        }

        ErrorRetryCountdownText.Text = LocalizationService.Get("ErrorRetryCountdown", tab.RetrySecondsLeft);
    }

    private void UpdateActiveTabView()
    {
        if (_activeTab is { HasError: true } tab)
        {
            if (tab.WebView is not null)
            {
                tab.WebView.Visibility = Visibility.Collapsed;
            }

            ErrorTitleText.Text = tab.ErrorTitle;
            ErrorDetailsText.Text = tab.ErrorDetails;
            ErrorUrlText.Text = tab.ErrorUrl;
            if (tab.RetrySecondsLeft <= 0)
            {
                tab.RetrySecondsLeft = AutoRetrySeconds;
            }

            ErrorRetryCountdownText.Text = LocalizationService.Get("ErrorRetryCountdown", tab.RetrySecondsLeft);
            ErrorOverlay.Visibility = Visibility.Visible;
            _errorRetryTimer.Start();
        }
        else
        {
            _errorRetryTimer.Stop();
            ErrorOverlay.Visibility = Visibility.Collapsed;
            if (_activeTab?.WebView is { } webView)
            {
                webView.Visibility = Visibility.Visible;
            }
        }
    }

    private static (string Title, string Details) DescribeWebError(CoreWebView2WebErrorStatus status) => status switch
    {
        CoreWebView2WebErrorStatus.Disconnected => (
            LocalizationService.Get("ErrDisconnectedTitle"),
            LocalizationService.Get("ErrDisconnectedDetails")),
        CoreWebView2WebErrorStatus.HostNameNotResolved => (
            LocalizationService.Get("ErrHostNotFoundTitle"),
            LocalizationService.Get("ErrHostNotFoundDetails")),
        CoreWebView2WebErrorStatus.Timeout => (
            LocalizationService.Get("ErrTimeoutTitle"),
            LocalizationService.Get("ErrTimeoutDetails")),
        CoreWebView2WebErrorStatus.CannotConnect or CoreWebView2WebErrorStatus.ServerUnreachable => (
            LocalizationService.Get("ErrUnreachableTitle"),
            LocalizationService.Get("ErrUnreachableDetails")),
        CoreWebView2WebErrorStatus.ConnectionReset or CoreWebView2WebErrorStatus.ConnectionAborted => (
            LocalizationService.Get("ErrResetTitle"),
            LocalizationService.Get("ErrResetDetails")),
        CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect or
        CoreWebView2WebErrorStatus.CertificateExpired or
        CoreWebView2WebErrorStatus.CertificateIsInvalid or
        CoreWebView2WebErrorStatus.CertificateRevoked => (
            LocalizationService.Get("ErrCertTitle"),
            LocalizationService.Get("ErrCertDetails")),
        _ => (
            LocalizationService.Get("ErrGenericTitle"),
            LocalizationService.Get("ErrGenericDetails", status)),
    };

    private void OpenTabsScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (OpenTabsScrollViewer.ScrollableWidth <= 0)
        {
            return;
        }

        OpenTabsScrollViewer.ScrollToHorizontalOffset(OpenTabsScrollViewer.HorizontalOffset - e.Delta * 0.6);
        e.Handled = true;
    }

    private void OpenTabsScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e) =>
        UpdateScrollButtons(OpenTabsScrollViewer, ScrollOpenTabsLeftButton, ScrollOpenTabsRightButton);

    private void ScrollOpenTabsLeft_Click(object sender, RoutedEventArgs e) =>
        OpenTabsScrollViewer.ScrollToHorizontalOffset(OpenTabsScrollViewer.HorizontalOffset - 180);

    private void ScrollOpenTabsRight_Click(object sender, RoutedEventArgs e) =>
        OpenTabsScrollViewer.ScrollToHorizontalOffset(OpenTabsScrollViewer.HorizontalOffset + 180);

    private void TabsScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (TabsScrollViewer.ScrollableWidth <= 0)
        {
            return;
        }

        TabsScrollViewer.ScrollToHorizontalOffset(TabsScrollViewer.HorizontalOffset - e.Delta * 0.6);
        e.Handled = true;
    }

    private void TabsScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e) =>
        UpdateScrollButtons(TabsScrollViewer, ScrollTabsLeftButton, ScrollTabsRightButton);

    private void ScrollTabsLeft_Click(object sender, RoutedEventArgs e) =>
        TabsScrollViewer.ScrollToHorizontalOffset(TabsScrollViewer.HorizontalOffset - 160);

    private void ScrollTabsRight_Click(object sender, RoutedEventArgs e) =>
        TabsScrollViewer.ScrollToHorizontalOffset(TabsScrollViewer.HorizontalOffset + 160);

    private static void UpdateScrollButtons(ScrollViewer viewer, Button leftButton, Button rightButton)
    {
        var hasOverflow = viewer.ScrollableWidth > 1;
        leftButton.Visibility = hasOverflow ? Visibility.Visible : Visibility.Collapsed;
        rightButton.Visibility = hasOverflow ? Visibility.Visible : Visibility.Collapsed;
        leftButton.IsEnabled = viewer.HorizontalOffset > 0.5;
        rightButton.IsEnabled = viewer.HorizontalOffset < viewer.ScrollableWidth - 0.5;
    }

    private void NavigateTabIfAllowed(BrowserTab tab, string url)
    {
        if (tab.WebView?.CoreWebView2 is not { } core)
        {
            return;
        }

        if (!_guard.IsUrlAllowed(url))
        {
            if (ReferenceEquals(_activeTab, tab))
            {
                ShowNotification($"Переход заблокирован: {DescribeUrl(url)}");
            }

            return;
        }

        try
        {
            core.Navigate(url);
        }
        catch (ArgumentException ex)
        {
            ShowNotification($"Некорректный адрес: {ex.Message}");
        }
    }

    private void ThemeToggleButton_Click(object sender, RoutedEventArgs e)
    {
        var isCurrentlyDark = string.Equals(_config.Theme, "Dark", StringComparison.OrdinalIgnoreCase);
        _config.Theme = isCurrentlyDark ? "Light" : "Dark";

        App.ApplyTheme(_config.Theme);
        UpdateThemeToggleButton();
        ApplyWebViewColorSchemeToAllTabs();

        try
        {
            ConfigLoader.Save(_config);
        }
        catch (ConfigurationException ex)
        {
            Debug.WriteLine(ex);
        }
    }

    private void UpdateThemeToggleButton()
    {
        var isDark = string.Equals(_config.Theme, "Dark", StringComparison.OrdinalIgnoreCase);
        ThemeToggleButton.Content = isDark ? "\uE706" : "\uE708";
        ThemeToggleButton.ToolTip = isDark
            ? LocalizationService.Get("TipThemeLight")
            : LocalizationService.Get("TipThemeDark");
    }

    private void ApplyWebViewColorScheme(CoreWebView2 core)
    {
        var isDark = string.Equals(_config.Theme, "Dark", StringComparison.OrdinalIgnoreCase);
        core.Profile.PreferredColorScheme = isDark
            ? CoreWebView2PreferredColorScheme.Dark
            : CoreWebView2PreferredColorScheme.Light;
    }

    private void ApplyWebViewColorSchemeToAllTabs()
    {
        var anyCore = _openTabs
            .Select(t => t.WebView?.CoreWebView2)
            .FirstOrDefault(c => c is not null);
        if (anyCore is not null)
        {
            ApplyWebViewColorScheme(anyCore);
        }
    }

    private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => AdjustActiveZoom(-ZoomStepPercent);

    private void ZoomInButton_Click(object sender, RoutedEventArgs e) => AdjustActiveZoom(ZoomStepPercent);

    private void ZoomResetButton_Click(object sender, RoutedEventArgs e) => SetActiveZoom(_config.ZoomPercent);

    private void AdjustActiveZoom(int deltaPercent)
    {
        if (_activeTab?.WebView is not { CoreWebView2: not null } webView)
        {
            return;
        }

        var currentPercent = (int)Math.Round(webView.ZoomFactor * 100);
        var snapped = ((currentPercent + deltaPercent) / ZoomStepPercent) * ZoomStepPercent;
        SetActiveZoom(snapped);
    }

    private void SetActiveZoom(int percent)
    {
        if (_activeTab?.WebView is not { CoreWebView2: not null } webView)
        {
            return;
        }

        var clamped = Math.Clamp(percent, MinZoomPercent, MaxZoomPercent);
        webView.ZoomFactor = clamped / 100.0;
        UpdateZoomDisplay();
    }

    private void UpdateZoomDisplay()
    {
        var webView = _activeTab?.WebView;
        var hasCore = webView?.CoreWebView2 is not null;
        var percent = hasCore ? (int)Math.Round(webView!.ZoomFactor * 100) : _config.ZoomPercent;

        ZoomResetButton.Content = $"{percent}%";
        ZoomOutButton.IsEnabled = hasCore && percent > MinZoomPercent;
        ZoomInButton.IsEnabled = hasCore && percent < MaxZoomPercent;
        ZoomResetButton.IsEnabled = hasCore;
    }

    private void UpdateNavigationButtons()
    {
        var core = ActiveCore;
        BackButton.IsEnabled = core?.CanGoBack == true;
        ForwardButton.IsEnabled = core?.CanGoForward == true;
        ReloadButton.IsEnabled = core is not null;
        HomeButton.IsEnabled = core is not null;
        UpdateZoomDisplay();
    }

    private void UpdateActiveBookmarkHighlight()
    {
        QuickSiteBookmark? activeBookmark = null;
        if (_activeTab is not null)
        {
            if (_activeTab.BookmarkUrl is not null)
            {
                activeBookmark = _bookmarks.FirstOrDefault(
                    b => string.Equals(b.Url, _activeTab.BookmarkUrl, StringComparison.OrdinalIgnoreCase));
            }

            activeBookmark ??= FindMatchingBookmark(ActiveCore?.Source ?? _activeTab.HomeUrl);
        }

        foreach (var bookmark in _bookmarks)
        {
            bookmark.IsActive = ReferenceEquals(bookmark, activeBookmark);
        }
    }

    private QuickSiteBookmark? FindMatchingBookmark(string? currentUrl)
    {
        if (string.IsNullOrWhiteSpace(currentUrl) ||
            !Uri.TryCreate(currentUrl, UriKind.Absolute, out var currentUri))
        {
            return null;
        }

        var currentHost = currentUri.IdnHost.TrimEnd('.').ToLowerInvariant();
        var currentPath = string.IsNullOrEmpty(currentUri.AbsolutePath) ? "/" : currentUri.AbsolutePath;
        QuickSiteBookmark? bestMatch = null;
        var bestScore = -1;

        foreach (var bookmark in _bookmarks)
        {
            if (bookmark.Uri is not { } bookmarkUri)
            {
                continue;
            }

            var tabHost = bookmarkUri.IdnHost.TrimEnd('.').ToLowerInvariant();
            var tabPath = string.IsNullOrEmpty(bookmarkUri.AbsolutePath) ? "/" : bookmarkUri.AbsolutePath;

            var exactHost = string.Equals(currentHost, tabHost, StringComparison.Ordinal);
            var subdomainMatch = !exactHost &&
                currentUri.HostNameType == UriHostNameType.Dns &&
                currentHost.Length > tabHost.Length + 1 &&
                currentHost.EndsWith(tabHost, StringComparison.Ordinal) &&
                currentHost[currentHost.Length - tabHost.Length - 1] == '.';

            if (!exactHost && !subdomainMatch)
            {
                continue;
            }

            if (!PathMatchesTab(currentPath, tabPath))
            {
                continue;
            }

            var score = (exactHost ? 10_000 : 0) + tabPath.Length;
            if (score > bestScore)
            {
                bestScore = score;
                bestMatch = bookmark;
            }
        }

        return bestMatch;
    }

    private static bool PathMatchesTab(string currentPath, string tabPath)
    {
        if (tabPath == "/")
        {
            return true;
        }

        var trimmedTab = tabPath.TrimEnd('/');
        if (!currentPath.StartsWith(trimmedTab, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return currentPath.Length == trimmedTab.Length || currentPath[trimmedTab.Length] == '/';
    }

    #endregion

    #region Уведомления

    private void ShowNotification(string message, bool isError = true)
    {
        NotificationText.Text = message;
        NotificationBanner.Background = (Brush)FindResource(isError ? "DangerBrush" : "SuccessBrush");
        NotificationBanner.Visibility = Visibility.Visible;

        // Перезапуск таймера: баннер всегда виден 3 секунды после последнего события.
        _notificationTimer.Stop();
        _notificationTimer.Start();
    }

    private void HideNotification()
    {
        _notificationTimer.Stop();
        NotificationBanner.Visibility = Visibility.Collapsed;
    }

    private static string DescribeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return "пустой адрес";
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return string.IsNullOrEmpty(uri.Host) ? $"{uri.Scheme}:" : uri.Host;
        }

        return url.Length > 80 ? url[..80] + "…" : url;
    }

    #endregion

    #region Скрытые функции администратора (настройки и выход)

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // WebView2 пересылает сочетания с Ctrl/Alt в WPF как обычные KeyDown, поэтому
        // комбинации работают даже когда фокус находится внутри страницы.
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;

        if (modifiers == ModifierKeys.Control)
        {
            if (_config.BlockPrintAndCopy && key == Key.P)
            {
                e.Handled = true;
                ShowNotification(LocalizationService.Get("MsgBlockedPrint"));
                return;
            }

            if (key == Key.T)
            {
                e.Handled = true;
                if (_config.AllowMultipleTabs)
                {
                    _ = OpenStartupTabAsync();
                }

                return;
            }

            if (key == Key.W)
            {
                e.Handled = true;
                if (_activeTab is { IsPinned: false } active && _openTabs.Count > 1)
                {
                    _ = CloseTabAsync(active);
                }

                return;
            }

            if (key == Key.Tab)
            {
                e.Handled = true;
                _ = SwitchRelativeTabAsync(1);
                return;
            }

            if (key == Key.R)
            {
                e.Handled = true;
                ReloadButton_Click(this, new RoutedEventArgs());
                return;
            }

            if (_config.AllowZoom && key is Key.OemPlus or Key.Add)
            {
                e.Handled = true;
                AdjustActiveZoom(ZoomStepPercent);
                return;
            }

            if (_config.AllowZoom && key is Key.OemMinus or Key.Subtract)
            {
                e.Handled = true;
                AdjustActiveZoom(-ZoomStepPercent);
                return;
            }

            if (_config.AllowZoom && key is Key.D0 or Key.NumPad0)
            {
                e.Handled = true;
                SetActiveZoom(_config.ZoomPercent);
                return;
            }
        }
        else if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.Tab)
        {
            e.Handled = true;
            _ = SwitchRelativeTabAsync(-1);
            return;
        }

        Action? action = null;
        if (key == Key.P && modifiers == (ModifierKeys.Control | ModifierKeys.Alt))
        {
            action = RequestSettings;
        }
        else if (key == Key.Q && modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            action = RequestAdminExit;
        }

        if (action is not null)
        {
            e.Handled = true;

            // Откладываем показ модального окна, чтобы не блокировать обработчик клавиш WebView2.
            Dispatcher.BeginInvoke(action);
        }
    }

    /// <summary>Ctrl+Alt+P: пароль → меню настроек.</summary>
    private async void RequestSettings()
    {
        if (_adminDialogOpen)
        {
            return;
        }

        _adminDialogOpen = true;
        _idleMonitor.SetPaused(true);
        try
        {
            if (!PromptPassword(
                    _config.SettingsPassword,
                    LocalizationService.Get("AuthSettingsTitle"),
                    LocalizationService.Get("AuthSettingsMsg"),
                    LocalizationService.Get("AuthSettingsBtn")))
            {
                return;
            }

            var settings = new SettingsWindow(
                _config,
                ConfigLoader.DefaultPath,
                ClearBrowsingDataAsync,
                (url, progress) => _autoUpdate.CheckAndApplyAsync(url, progress),
                url => _remoteConfig.CheckNowWithResultAsync(url))
            {
                Owner = this,
                Topmost = Topmost,
            };

            if (settings.ShowDialog() != true)
            {
                // Если пользователь менял язык для предпросмотра и нажал «Отмена» — возвращаем прежний.
                LocalizationService.ApplyLanguage(_config.Language);
                UpdateThemeToggleButton();
                return;
            }

            if (settings.ExitRequested)
            {
                ForceClose();
                return;
            }

            if (settings is { SavedConfig: { } config, SavedGuard: { } guard })
            {
                await ApplyConfigAsync(config, guard);
                ShowNotification(LocalizationService.Get("MsgSettingsSaved"), isError: false);
            }
        }
        finally
        {
            _adminDialogOpen = false;
            _idleMonitor.SetPaused(false);
            if (_activeTab is { HasError: false, WebView: { } wv })
            {
                wv.Focus();
            }
        }
    }

    /// <summary>Ctrl+Shift+Q: пароль → выход из приложения.</summary>
    private void RequestAdminExit()
    {
        if (_adminDialogOpen)
        {
            return;
        }

        if (string.IsNullOrEmpty(_config.AdminExitPassword))
        {
            ShowNotification(LocalizationService.Get("MsgQuickExitDisabled"));
            return;
        }

        _adminDialogOpen = true;
        _idleMonitor.SetPaused(true);
        try
        {
            if (PromptPassword(
                    _config.AdminExitPassword,
                    LocalizationService.Get("AuthExitTitle"),
                    LocalizationService.Get("AuthExitMsg"),
                    LocalizationService.Get("AuthExitBtn")))
            {
                ForceClose();
            }
        }
        finally
        {
            _adminDialogOpen = false;
            _idleMonitor.SetPaused(false);
        }
    }

    private bool PromptPassword(string expected, string title, string message, string confirmText)
    {
        if (_passwordLockout.IsLockedOut(out var remainingSeconds))
        {
            EventLogService.Warn("Auth", $"Попытка входа во время блокировки ({title}), осталось {remainingSeconds} с");
            ShowNotification(LocalizationService.Get("MsgLockoutActive", remainingSeconds));
            return false;
        }

        var dialog = new AdminPasswordDialog(title, message, confirmText)
        {
            Owner = this,
            Topmost = Topmost,
        };

        if (dialog.ShowDialog() != true)
        {
            return false;
        }

        if (PasswordMatches(dialog.Password, expected))
        {
            _passwordLockout.RecordSuccess();
            EventLogService.Info("Auth", $"Успешная авторизация: {title}");
            return true;
        }

        if (_passwordLockout.RecordFailure(out var attemptsLeft, out var lockoutSeconds))
        {
            EventLogService.Warn("Auth", $"5 неверных попыток подряд ({title}) — блокировка на {lockoutSeconds} с");
            ShowNotification(LocalizationService.Get("MsgLockoutTriggered", lockoutSeconds));
        }
        else
        {
            EventLogService.Warn("Auth", $"Неверный пароль ({title}), осталось попыток: {attemptsLeft}");
            ShowNotification(LocalizationService.Get("MsgWrongPassword", attemptsLeft));
        }

        return false;
    }

    /// <summary>Применяет новую конфигурацию без перезапуска, сохраняя открытые вкладки.</summary>
    private async Task ApplyConfigAsync(BrowserConfig config, UrlGuardService guard)
    {
        var printCopyChanged = _config.BlockPrintAndCopy != config.BlockPrintAndCopy;
        var adBlockChanged = _config.BlockAds != config.BlockAds;

        _config = config;
        _guard = guard;
        App.AutoRestartOnCrash = config.AutoRestartOnCrash;
        App.ApplyTheme(config.Theme);
        LocalizationService.ApplyLanguage(config.Language);
        UpdateThemeToggleButton();
        UpdateWindowChromeVisuals();
        ApplyWebViewColorSchemeToAllTabs();

        _idleMonitor.Configure(config.IdleResetMinutes);
        _remoteConfig.Configure(config);
        _autoUpdate.Configure(config);
        RebuildBookmarks();
        ApplyWindowMode();
        ApplyUiRestrictions();
        UpdateScheduleState();

        // Применяем новый масштаб, политику печати/копирования/рекламы и проверяем белый список.
        foreach (var tab in _openTabs.ToList())
        {
            if (tab.WebView is { } webView)
            {
                ApplyZoom(webView);
            }

            if (tab.WebView?.CoreWebView2 is { } core)
            {
                var needsReload = false;
                if (printCopyChanged)
                {
                    await ApplyPrintCopyPolicyAsync(tab, core);
                    needsReload = true;
                }

                if (adBlockChanged)
                {
                    await ApplyAdBlockPolicyAsync(tab, core);
                    needsReload = true;
                }

                if (needsReload)
                {
                    core.Reload();
                }

                if (!_guard.IsUrlAllowed(core.Source))
                {
                    var fallback = _guard.IsUrlAllowed(tab.HomeUrl) ? tab.HomeUrl : _config.StartUrl;
                    NavigateTabIfAllowed(tab, fallback);
                }
            }
        }

        if (_openTabs.Count == 0)
        {
            await OpenStartupTabAsync();
        }
    }

    private async Task ClearBrowsingDataAsync()
    {
        var anyCore = _openTabs
            .Select(t => t.WebView?.CoreWebView2)
            .FirstOrDefault(c => c is not null);

        if (anyCore is null)
        {
            return;
        }

        await anyCore.Profile.ClearBrowsingDataAsync();

        // Закрываем все фоновые вкладки, чтобы не осталась старая сессия, а активную перезагружаем.
        foreach (var tab in _openTabs.ToList())
        {
            if (!ReferenceEquals(tab, _activeTab))
            {
                CloseTabInternal(tab);
            }
        }

        ActiveCore?.Reload();
    }

    private async void IdleMonitor_TimeoutReached(object? sender, EventArgs e)
    {
        if (_idleResetInProgress || _adminDialogOpen)
        {
            return;
        }

        var anyCore = _openTabs
            .Select(t => t.WebView?.CoreWebView2)
            .FirstOrDefault(c => c is not null);

        if (anyCore is null)
        {
            return;
        }

        _idleResetInProgress = true;
        try
        {
            await anyCore.Profile.ClearBrowsingDataAsync();

            foreach (var tab in _openTabs.ToList())
            {
                CloseTabInternal(tab);
            }

            await OpenStartupTabAsync();
            EventLogService.Info("IdleReset", "Сессия автоматически сброшена из-за бездействия");
            ShowNotification(LocalizationService.Get("MsgIdleReset"), isError: false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
        finally
        {
            _idleResetInProgress = false;
        }
    }

    /// <summary>Выводит окно на передний план при попытке повторного запуска приложения.</summary>
    internal void BringToForeground()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = _config.Fullscreen ? WindowState.Maximized : WindowState.Normal;
        }

        Activate();
    }

    private static bool PasswordMatches(string entered, string expected) =>
        PasswordHasher.Verify(entered, expected);

    private void ForceClose()
    {
        _exitAuthorized = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // В киоск-режиме Alt+F4 и прочие попытки закрыть окно игнорируются — только через пароль.
        if (_config.Fullscreen && !_exitAuthorized)
        {
            e.Cancel = true;
            return;
        }

        // Автоочистка cookies, кэша и истории перед закрытием браузера.
        if (_config.ClearDataOnExit && !_exitCleanupCompleted)
        {
            var anyCore = _openTabs
                .Select(t => t.WebView?.CoreWebView2)
                .FirstOrDefault(c => c is not null);

            if (anyCore is not null)
            {
                e.Cancel = true;
                if (!_exitCleanupInProgress)
                {
                    _ = CleanupBeforeExitAsync(anyCore);
                }

                return;
            }
        }

        base.OnClosing(e);
    }

    private async Task CleanupBeforeExitAsync(CoreWebView2 core)
    {
        _exitCleanupInProgress = true;
        try
        {
            // Ограничиваем ожидание 4 секундами, чтобы браузер гарантированно закрылся.
            var clearTask = core.Profile.ClearBrowsingDataAsync();
            await Task.WhenAny(clearTask, Task.Delay(TimeSpan.FromSeconds(4)));
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
        finally
        {
            _exitCleanupCompleted = true;
            _exitCleanupInProgress = false;
            Close();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
        _notificationTimer.Stop();
        _errorRetryTimer.Stop();
        _scheduleTimer.Stop();
        _idleMonitor.Dispose();
        _remoteConfig.Dispose();
        _autoUpdate.Dispose();

        foreach (var tab in _openTabs.ToList())
        {
            DisposeTabWebView(tab);
        }

        _openTabs.Clear();
        base.OnClosed(e);
    }

    #endregion
}

/// <summary>
/// Открытая вкладка в верхней полосе (в стиле Chrome) со своим <see cref="WebView2"/>.
/// </summary>
public sealed class BrowserTab : INotifyPropertyChanged
{
    private string _title;
    private bool _isActive;
    private bool _canClose;
    private bool _isPinned;
    private bool _isAudible;
    private bool _isMuted;
    private ImageSource? _favicon;

    public BrowserTab(string title, string homeUrl, string? bookmarkUrl)
    {
        _title = string.IsNullOrWhiteSpace(title) ? homeUrl : title;
        HomeUrl = homeUrl;
        BookmarkUrl = bookmarkUrl;
    }

    public string Title
    {
        get => _title;
        set
        {
            if (_title == value)
            {
                return;
            }

            _title = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
        }
    }

    public ImageSource? Favicon
    {
        get => _favicon;
        set
        {
            if (ReferenceEquals(_favicon, value))
            {
                return;
            }

            _favicon = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Favicon)));
        }
    }

    public string HomeUrl { get; }

    public string? BookmarkUrl { get; }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value)
            {
                return;
            }

            _isActive = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
        }
    }

    public bool CanClose
    {
        get => _canClose;
        set
        {
            if (_canClose == value)
            {
                return;
            }

            _canClose = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanClose)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowCloseButton)));
        }
    }

    public bool IsPinned
    {
        get => _isPinned;
        set
        {
            if (_isPinned == value)
            {
                return;
            }

            _isPinned = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPinned)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowCloseButton)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowAudioButton)));
        }
    }

    public bool IsAudible
    {
        get => _isAudible;
        set
        {
            if (_isAudible == value)
            {
                return;
            }

            _isAudible = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsAudible)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowAudioButton)));
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (_isMuted == value)
            {
                return;
            }

            _isMuted = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsMuted)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowAudioButton)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AudioIcon)));
        }
    }

    public bool ShowCloseButton => _canClose && !_isPinned;

    public bool ShowAudioButton => (_isAudible || _isMuted) && !_isPinned;

    public string AudioIcon => _isMuted ? "\uE74F" : "\uE767";

    internal WebView2? WebView { get; set; }

    internal bool IsLoading { get; set; }

    internal bool IsDisposed { get; set; }

    internal string? LastAttemptedUrl { get; set; }

    internal bool HasError { get; set; }

    internal string ErrorTitle { get; set; } = string.Empty;

    internal string ErrorDetails { get; set; } = string.Empty;

    internal string? ErrorUrl { get; set; }

    internal int RetrySecondsLeft { get; set; }

    internal string? PrintCopyScriptId { get; set; }

    internal string? AdBlockScriptId { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// Кнопка быстрого перехода (закладка) на панели навигации.
/// </summary>
public sealed class QuickSiteBookmark : INotifyPropertyChanged
{
    private bool _isActive;
    private ImageSource? _favicon;

    public QuickSiteBookmark(string title, string url)
    {
        Title = title;
        Url = url;
        Uri.TryCreate(url, UriKind.Absolute, out var parsed);
        Uri = parsed;
    }

    public string Title { get; }

    public string Url { get; }

    public Uri? Uri { get; }

    public ImageSource? Favicon
    {
        get => _favicon;
        set
        {
            if (ReferenceEquals(_favicon, value))
            {
                return;
            }

            _favicon = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Favicon)));
        }
    }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value)
            {
                return;
            }

            _isActive = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
