using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using RestrictedBrowser.Models;
using RestrictedBrowser.Services;

namespace RestrictedBrowser.Views;

/// <summary>
/// Строка редактора кнопок быстрого перехода.
/// </summary>
public sealed class QuickSiteRow
{
    public string Title { get; set; } = string.Empty;

    public string Url { get; set; } = string.Empty;
}

/// <summary>
/// Вариант выбора таймаута простоя в настройках.
/// </summary>
public sealed record IdleTimeoutOption(int Minutes, string Label);

/// <summary>
/// Современное меню настроек SCB с боковой навигацией и карточками.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly Func<Task>? _clearBrowsingData;
    private readonly Func<string?, IProgress<int>?, Task<UpdateCheckResult>>? _checkUpdatesAsync;
    private readonly Func<string?, Task<RemoteConfigCheckResult>>? _checkRemoteConfigAsync;
    private readonly string _configPath;
    private readonly ObservableCollection<QuickSiteRow> _quickSites = [];
    private string _existingSettingsPassword = BrowserConfig.DefaultSettingsPassword;
    private string _existingAdminExitPassword = string.Empty;
    private bool _isInitializing = true;

    public SettingsWindow(
        BrowserConfig current,
        string configPath,
        Func<Task>? clearBrowsingData,
        Func<string?, IProgress<int>?, Task<UpdateCheckResult>>? checkUpdatesAsync = null,
        Func<string?, Task<RemoteConfigCheckResult>>? checkRemoteConfigAsync = null)
    {
        ArgumentNullException.ThrowIfNull(current);

        _configPath = configPath;
        _clearBrowsingData = clearBrowsingData;
        _checkUpdatesAsync = checkUpdatesAsync;
        _checkRemoteConfigAsync = checkRemoteConfigAsync;

        InitializeComponent();

        QuickSitesList.ItemsSource = _quickSites;
        VersionBadgeText.Text = $"v{AutoUpdateService.CurrentVersionString}";
        ClearDataButton.IsEnabled = clearBrowsingData is not null;
        CheckUpdateNowButton.IsEnabled = checkUpdatesAsync is not null;
        CheckConfigNowButton.IsEnabled = checkRemoteConfigAsync is not null;

        LanguageCombo.ItemsSource = LocalizationService.SupportedLanguages;

        LoadFrom(current);
        _isInitializing = false;
        Loaded += (_, _) => StartUrlBox.Focus();
    }

    /// <summary>Сохранённая конфигурация (если пользователь нажал «Сохранить»).</summary>
    public BrowserConfig? SavedConfig { get; private set; }

    /// <summary>Белый список, построенный по сохранённой конфигурации.</summary>
    public UrlGuardService? SavedGuard { get; private set; }

    /// <summary>Пользователь выбрал «Выйти из приложения».</summary>
    public bool ExitRequested { get; private set; }

    private void NavSection_Checked(object sender, RoutedEventArgs e)
    {
        if (PageSites is null)
        {
            return;
        }

        PageSites.Visibility = NavSites.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageAppearance.Visibility = NavAppearance.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageKiosk.Visibility = NavKiosk.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSchedule.Visibility = NavSchedule.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageUpdates.Visibility = NavUpdates.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSecurity.Visibility = NavSecurity.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        ContentScrollViewer?.ScrollToTop();
    }

    private void LoadFrom(BrowserConfig config)
    {
        StartUrlBox.Text = config.StartUrl;
        FullscreenBox.IsChecked = config.Fullscreen;
        AutoStartBox.IsChecked = AutoStartService.IsEnabled();
        AutoRestartBox.IsChecked = config.AutoRestartOnCrash;
        ClearDataOnExitBox.IsChecked = config.ClearDataOnExit;

        PopulateIdleOptions(config.IdleResetMinutes);
        LanguageCombo.SelectedValue = LocalizationService.NormalizeLanguage(config.Language);
        ConfigPathText.Text = LocalizationService.Get("LblConfigPath", _configPath);

        ZoomSlider.Value = Math.Clamp(config.ZoomPercent, 80, 200);
        ZoomValueText.Text = $"{(int)ZoomSlider.Value}%";
        BlockAdsBox.IsChecked = config.BlockAds;
        AllowMultipleTabsBox.IsChecked = config.AllowMultipleTabs;
        MaxOpenTabsBox.Text = config.MaxOpenTabs.ToString();
        ShowThemeToggleBox.IsChecked = config.ShowThemeToggle;
        AllowZoomBox.IsChecked = config.AllowZoom;
        EnableTabContextMenuBox.IsChecked = config.EnableTabContextMenu;
        AllowCameraAndMicBox.IsChecked = config.AllowCameraAndMic;
        AllowGeolocationBox.IsChecked = config.AllowGeolocation;
        AllowNotificationsBox.IsChecked = config.AllowNotifications;
        AllowDownloadsBox.IsChecked = config.AllowDownloads;
        StrictFrameCheckBox.IsChecked = config.StrictFrameCheck;
        BlockPrintAndCopyBox.IsChecked = config.BlockPrintAndCopy;
        CustomAdDomainsBox.Text = string.Join(Environment.NewLine, config.CustomBlockedAdDomains);
        DarkThemeBox.IsChecked = string.Equals(config.Theme, "Dark", StringComparison.OrdinalIgnoreCase);

        ScheduleEnabledBox.IsChecked = config.ScheduleEnabled;
        WorkStartTimeBox.Text = config.WorkStartTime;
        WorkEndTimeBox.Text = config.WorkEndTime;
        ScheduleMessageBox.Text = config.ScheduleMessage;

        RemoteConfigUrlBox.Text = config.RemoteConfigUrl;
        RemoteConfigIntervalBox.Text = config.RemoteConfigIntervalMinutes.ToString();
        AutoUpdateUrlBox.Text = config.AutoUpdateUrl;
        AutoUpdateIntervalBox.Text = config.AutoUpdateIntervalMinutes.ToString();

        AllowedDomainsBox.Text = string.Join(Environment.NewLine, config.AllowedDomains);
        AllowedPathPrefixesBox.Text = string.Join(Environment.NewLine, config.AllowedPathPrefixes);

        _existingSettingsPassword = string.IsNullOrEmpty(config.SettingsPassword)
            ? BrowserConfig.DefaultSettingsPassword
            : config.SettingsPassword;
        _existingAdminExitPassword = config.AdminExitPassword;
        SettingsPasswordBox.Clear();
        AdminExitPasswordBox.Clear();
        DisableQuickExitBox.IsChecked = string.IsNullOrEmpty(_existingAdminExitPassword);

        _quickSites.Clear();
        foreach (var site in config.QuickSites)
        {
            _quickSites.Add(new QuickSiteRow { Title = site.Title, Url = site.Url });
        }
    }

    private BrowserConfig BuildConfig(int idleResetMinutes, int remoteIntervalMinutes, int autoUpdateIntervalMinutes, int maxOpenTabs) => new()
    {
        StartUrl = StartUrlBox.Text,
        Fullscreen = FullscreenBox.IsChecked == true,
        IdleResetMinutes = idleResetMinutes,
        ClearDataOnExit = ClearDataOnExitBox.IsChecked == true,
        AutoRestartOnCrash = AutoRestartBox.IsChecked == true,
        ZoomPercent = (int)Math.Round(ZoomSlider.Value),
        Theme = DarkThemeBox.IsChecked == true ? "Dark" : "Light",
        Language = LanguageCombo.SelectedValue as string ?? LocalizationService.DefaultLanguage,
        BlockAds = BlockAdsBox.IsChecked == true,
        CustomBlockedAdDomains = SplitLines(CustomAdDomainsBox.Text),
        AllowMultipleTabs = AllowMultipleTabsBox.IsChecked == true,
        MaxOpenTabs = maxOpenTabs,
        ShowThemeToggle = ShowThemeToggleBox.IsChecked == true,
        AllowZoom = AllowZoomBox.IsChecked == true,
        EnableTabContextMenu = EnableTabContextMenuBox.IsChecked == true,
        AllowCameraAndMic = AllowCameraAndMicBox.IsChecked == true,
        AllowGeolocation = AllowGeolocationBox.IsChecked == true,
        AllowNotifications = AllowNotificationsBox.IsChecked == true,
        AllowDownloads = AllowDownloadsBox.IsChecked == true,
        StrictFrameCheck = StrictFrameCheckBox.IsChecked == true,
        BlockPrintAndCopy = BlockPrintAndCopyBox.IsChecked == true,
        ScheduleEnabled = ScheduleEnabledBox.IsChecked == true,
        WorkStartTime = WorkStartTimeBox.Text,
        WorkEndTime = WorkEndTimeBox.Text,
        ScheduleMessage = ScheduleMessageBox.Text,
        RemoteConfigUrl = RemoteConfigUrlBox.Text,
        RemoteConfigIntervalMinutes = remoteIntervalMinutes,
        AutoUpdateUrl = AutoUpdateUrlBox.Text,
        AutoUpdateIntervalMinutes = autoUpdateIntervalMinutes,
        AdminExitPassword = DisableQuickExitBox.IsChecked == true
            ? string.Empty
            : (!string.IsNullOrEmpty(AdminExitPasswordBox.Password)
                ? PasswordHasher.Hash(AdminExitPasswordBox.Password)
                : PasswordHasher.EnsureHashed(_existingAdminExitPassword)),
        SettingsPassword = !string.IsNullOrEmpty(SettingsPasswordBox.Password)
            ? PasswordHasher.Hash(SettingsPasswordBox.Password)
            : PasswordHasher.EnsureHashed(_existingSettingsPassword),
        AllowedDomains = SplitLines(AllowedDomainsBox.Text),
        AllowedPathPrefixes = SplitLines(AllowedPathPrefixesBox.Text),
        QuickSites = _quickSites
            .Where(r => !string.IsNullOrWhiteSpace(r.Title) || !string.IsNullOrWhiteSpace(r.Url))
            .Select(r => new AllowedSite { Title = r.Title, Url = r.Url })
            .ToList(),
    };

    private static List<string> SplitLines(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var idleResetMinutes = IdleResetMinutesCombo.SelectedValue is int selectedMinutes
            ? selectedMinutes
            : 0;

        if (!int.TryParse(RemoteConfigIntervalBox.Text.Trim(), out var remoteIntervalMinutes) || remoteIntervalMinutes < 0)
        {
            NavUpdates.IsChecked = true;
            ShowMessage("Интервал удалённого обновления конфигурации должен быть целым числом (0 или больше).", isError: true);
            RemoteConfigIntervalBox.Focus();
            return;
        }

        if (!int.TryParse(AutoUpdateIntervalBox.Text.Trim(), out var autoUpdateIntervalMinutes) || autoUpdateIntervalMinutes < 0)
        {
            NavUpdates.IsChecked = true;
            ShowMessage("Интервал проверки обновлений программы должен быть целым числом (0 или больше).", isError: true);
            AutoUpdateIntervalBox.Focus();
            return;
        }

        if (!int.TryParse(MaxOpenTabsBox.Text.Trim(), out var maxOpenTabs) || maxOpenTabs < 0)
        {
            NavKiosk.IsChecked = true;
            ShowMessage("Лимит открытых вкладок должен быть целым числом (0 — без ограничений).", isError: true);
            MaxOpenTabsBox.Focus();
            return;
        }

        var config = BuildConfig(idleResetMinutes, remoteIntervalMinutes, autoUpdateIntervalMinutes, maxOpenTabs);

        var incomplete = config.QuickSites.FirstOrDefault(s => string.IsNullOrWhiteSpace(s.Title) || string.IsNullOrWhiteSpace(s.Url));
        if (incomplete is not null)
        {
            NavSites.IsChecked = true;
            ShowMessage("У каждой кнопки быстрого перехода должны быть заполнены и название, и адрес.", isError: true);
            return;
        }

        try
        {
            ConfigLoader.Prepare(config);
            var guard = ConfigLoader.CreateGuard(config);

            var blocked = config.QuickSites.Where(s => !guard.IsUrlAllowed(s.Url)).Select(s => s.Title).ToList();
            if (blocked.Count > 0)
            {
                throw new ConfigurationException(
                    $"Адреса кнопок не входят в белый список: {string.Join(", ", blocked)}.");
            }

            ConfigLoader.Save(config, _configPath);
            AutoStartService.SetEnabled(AutoStartBox.IsChecked == true);
            EventLogService.Info("Settings", "Настройки сохранены администратором");

            SavedConfig = config;
            SavedGuard = guard;
            DialogResult = true;
        }
        catch (ConfigurationException ex)
        {
            ShowMessage(ex.Message, isError: true);
        }
    }

    private void PopulateIdleOptions(int selectedMinutes)
    {
        var idleOptions = new List<IdleTimeoutOption>
        {
            new(0, LocalizationService.Get("IdleDisabled")),
            new(5, LocalizationService.Get("IdleMinutes", 5)),
            new(10, LocalizationService.Get("IdleMinutes", 10)),
            new(15, LocalizationService.Get("IdleMinutes", 15)),
            new(20, LocalizationService.Get("IdleMinutes", 20)),
        };

        if (selectedMinutes > 0 && idleOptions.All(o => o.Minutes != selectedMinutes))
        {
            idleOptions.Add(new(selectedMinutes, LocalizationService.Get("IdleMinutes", selectedMinutes)));
            idleOptions = idleOptions.OrderBy(o => o.Minutes).ToList();
        }

        IdleResetMinutesCombo.ItemsSource = idleOptions;
        IdleResetMinutesCombo.SelectedValue = selectedMinutes;
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || LanguageCombo.SelectedValue is not string lang)
        {
            return;
        }

        var selectedIdle = IdleResetMinutesCombo.SelectedValue is int m ? m : 0;
        LocalizationService.ApplyLanguage(lang);
        PopulateIdleOptions(selectedIdle);
        ConfigPathText.Text = LocalizationService.Get("LblConfigPath", _configPath);
    }

    private void ZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ZoomValueText is not null)
        {
            ZoomValueText.Text = $"{(int)Math.Round(e.NewValue)}%";
        }
    }

    private void AddQuickSite_Click(object sender, RoutedEventArgs e)
    {
        SyncAllQuickSitesToAllowedDomainsBox();
        _quickSites.Add(new QuickSiteRow());
    }

    private void QuickSiteUrl_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box)
        {
            var normalized = ConfigLoader.NormalizeUrl(box.Text);
            if (!string.Equals(box.Text, normalized, StringComparison.Ordinal))
            {
                box.Text = normalized;
            }

            SyncUrlToAllowedDomainsBox(normalized);
        }
    }

    private void QuickSiteUrl_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox box)
        {
            var normalized = ConfigLoader.NormalizeUrl(box.Text);
            if (!string.Equals(box.Text, normalized, StringComparison.Ordinal))
            {
                box.Text = normalized;
            }

            SyncUrlToAllowedDomainsBox(normalized);
        }
    }

    private void SyncAllQuickSitesToAllowedDomainsBox()
    {
        foreach (var row in _quickSites)
        {
            row.Url = ConfigLoader.NormalizeUrl(row.Url);
            SyncUrlToAllowedDomainsBox(row.Url);
        }
    }

    private void SyncUrlToAllowedDomainsBox(string? url)
    {
        var host = ConfigLoader.ExtractDomainForWhitelist(url);
        if (host is null)
        {
            return;
        }

        Uri.TryCreate(ConfigLoader.NormalizeUrl(url), UriKind.Absolute, out var uri);
        var existing = SplitLines(AllowedDomainsBox.Text);
        var allowSubdomain = uri?.HostNameType == UriHostNameType.Dns;

        foreach (var raw in existing)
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
                return;
            }

            if (allowSubdomain &&
                host.Length > domain.Length + 1 &&
                host.EndsWith(domain, StringComparison.Ordinal) &&
                host[host.Length - domain.Length - 1] == '.')
            {
                return;
            }
        }

        existing.Add(host);
        AllowedDomainsBox.Text = string.Join(Environment.NewLine, existing);
    }

    private void RemoveQuickSite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: QuickSiteRow row })
        {
            _quickSites.Remove(row);
        }
    }

    private void ImportConfig_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = LocalizationService.Get("BtnImportConfig"),
            Filter = "JSON (*.json)|*.json|All files (*.*)|*.*",
            DefaultExt = ".json",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var imported = ConfigLoader.Load(dialog.FileName);
            _ = ConfigLoader.CreateGuard(imported);

            _isInitializing = true;
            try
            {
                LoadFrom(imported);
                LocalizationService.ApplyLanguage(imported.Language);
                PopulateIdleOptions(imported.IdleResetMinutes);
                ConfigPathText.Text = LocalizationService.Get("LblConfigPath", _configPath);
            }
            finally
            {
                _isInitializing = false;
            }

            EventLogService.Info("Settings", $"Импортирован файл конфигурации: {dialog.FileName}");
            ShowMessage(LocalizationService.Get("MsgConfigImported"), isError: false);
        }
        catch (ConfigurationException ex)
        {
            ShowMessage(ex.Message, isError: true);
        }
    }

    private void ExportConfig_Click(object sender, RoutedEventArgs e)
    {
        var idleResetMinutes = IdleResetMinutesCombo.SelectedValue is int selectedMinutes ? selectedMinutes : 0;
        if (!int.TryParse(RemoteConfigIntervalBox.Text.Trim(), out var remoteIntervalMinutes) || remoteIntervalMinutes < 0)
        {
            remoteIntervalMinutes = 0;
        }

        if (!int.TryParse(AutoUpdateIntervalBox.Text.Trim(), out var autoUpdateIntervalMinutes) || autoUpdateIntervalMinutes < 0)
        {
            autoUpdateIntervalMinutes = 60;
        }

        if (!int.TryParse(MaxOpenTabsBox.Text.Trim(), out var maxOpenTabs) || maxOpenTabs < 0)
        {
            maxOpenTabs = 0;
        }

        try
        {
            var config = BuildConfig(idleResetMinutes, remoteIntervalMinutes, autoUpdateIntervalMinutes, maxOpenTabs);
            ConfigLoader.Prepare(config);
            _ = ConfigLoader.CreateGuard(config);

            var dialog = new SaveFileDialog
            {
                Title = LocalizationService.Get("BtnExportConfig"),
                FileName = ConfigLoader.FileName,
                Filter = "JSON (*.json)|*.json|All files (*.*)|*.*",
                DefaultExt = ".json",
                OverwritePrompt = true,
            };

            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            ConfigLoader.Save(config, dialog.FileName);
            EventLogService.Info("Settings", $"Экспортирован файл конфигурации: {dialog.FileName}");
            ShowMessage(LocalizationService.Get("MsgConfigExported", dialog.FileName), isError: false);
        }
        catch (ConfigurationException ex)
        {
            ShowMessage(ex.Message, isError: true);
        }
    }

    private async void CheckConfigNow_Click(object sender, RoutedEventArgs e)
    {
        if (_checkRemoteConfigAsync is null)
        {
            return;
        }

        CheckConfigNowButton.IsEnabled = false;
        ShowMessage(LocalizationService.Get("MsgCheckingConfig"), isError: false);
        try
        {
            var normalized = ConfigLoader.NormalizeRemoteSourceUrl(RemoteConfigUrlBox.Text);
            if (!string.Equals(RemoteConfigUrlBox.Text, normalized, StringComparison.Ordinal))
            {
                RemoteConfigUrlBox.Text = normalized;
            }

            var result = await _checkRemoteConfigAsync(normalized);
            if (result.Updated && result.Config is { } updatedConfig)
            {
                _isInitializing = true;
                try
                {
                    LoadFrom(updatedConfig);
                    LocalizationService.ApplyLanguage(updatedConfig.Language);
                    PopulateIdleOptions(updatedConfig.IdleResetMinutes);
                    ConfigPathText.Text = LocalizationService.Get("LblConfigPath", _configPath);
                }
                finally
                {
                    _isInitializing = false;
                }
            }

            ShowMessage(result.Message, isError: result.IsError);
        }
        finally
        {
            CheckConfigNowButton.IsEnabled = true;
        }
    }

    private async void CheckUpdateNow_Click(object sender, RoutedEventArgs e)
    {
        if (_checkUpdatesAsync is null)
        {
            return;
        }

        CheckUpdateNowButton.IsEnabled = false;
        ShowMessage(LocalizationService.Get("MsgCheckingUpdates"), isError: false);
        var progress = new Progress<int>(percent =>
            ShowMessage(LocalizationService.Get("MsgDownloadingUpdate", percent), isError: false));
        try
        {
            var result = await _checkUpdatesAsync(AutoUpdateUrlBox.Text, progress);
            ShowMessage(result.Message, isError: result.IsError);
            if (result.UpdateStarted)
            {
                DialogResult = false;
            }
        }
        finally
        {
            CheckUpdateNowButton.IsEnabled = true;
        }
    }

    private async void ClearData_Click(object sender, RoutedEventArgs e)
    {
        if (_clearBrowsingData is null)
        {
            return;
        }

        ClearDataButton.IsEnabled = false;
        try
        {
            await _clearBrowsingData();
            ShowMessage(LocalizationService.Get("MsgDataCleared"), isError: false);
        }
        catch (Exception ex)
        {
            ShowMessage($"Не удалось очистить данные браузера: {ex.Message}", isError: true);
        }
        finally
        {
            ClearDataButton.IsEnabled = true;
        }
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            EventLogService.OpenLogsFolder();
        }
        catch (Exception ex)
        {
            ShowMessage($"Не удалось открыть папку логов: {ex.Message}", isError: true);
        }
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        ExitRequested = true;
        DialogResult = true;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void ShowMessage(string message, bool isError)
    {
        MessageBannerText.Text = message;
        MessageBanner.Background = (Brush)FindResource(isError ? "DangerBrush" : "SuccessBrush");
        MessageBanner.Visibility = Visibility.Visible;
    }
}
