using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using RestrictedBrowser.Models;
using RestrictedBrowser.Services;

namespace RestrictedBrowser;

public partial class App : Application
{
    private const string AppTitle = "SCB";
    private const string WebView2RuntimeDownloadUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

    private static SingleInstanceService? _singleInstance;
    internal static bool AutoRestartOnCrash { get; set; } = true;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Пока главное окно не создано, приложение не должно завершаться само (например, после MessageBox).
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // Защита от повторного запуска.
        var singleInstance = new SingleInstanceService();
        if (!singleInstance.TryAcquire(waitForPrevious: RestartService.IsRestartedInstance))
        {
            singleInstance.Dispose();
            SingleInstanceService.SignalExistingInstance();
            Shutdown(0);
            return;
        }

        _singleInstance = singleInstance;

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        if (!TryLoadConfiguration(out var config, out var guard))
        {
            Shutdown(1);
            return;
        }

        AutoRestartOnCrash = config.AutoRestartOnCrash;
        ApplyTheme(config.Theme);
        LocalizationService.ApplyLanguage(config.Language);
        EventLogService.Info("App", $"Запуск приложения (Fullscreen={config.Fullscreen}, Theme={config.Theme}, Lang={config.Language})");

        if (!IsWebView2RuntimeInstalled())
        {
            ShowWebView2RuntimeMissing(owner: null);
            Shutdown(2);
            return;
        }

        var window = new MainWindow(config, guard);
        MainWindow = window;
        ShutdownMode = ShutdownMode.OnMainWindowClose;

        _singleInstance.StartListeningForActivation(() =>
            Dispatcher.BeginInvoke(() => window.BringToForeground()));

        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ReleaseSingleInstance();
        base.OnExit(e);
    }

    /// <summary>
    /// Переключает палитру между Chrome Refresh Light и Chrome Refresh Dark без перезапуска.
    /// </summary>
    internal static void ApplyTheme(string? theme)
    {
        if (Current is not { Resources: { } res })
        {
            return;
        }

        var isDark = string.Equals(theme, "Dark", StringComparison.OrdinalIgnoreCase);
        if (isDark)
        {
            SetBrush(res, "WindowBackgroundBrush", "#FF131314");
            SetBrush(res, "TabStripBackgroundBrush", "#FF1E1F20");
            SetBrush(res, "ToolbarBackgroundBrush", "#FF2B2D30");
            SetBrush(res, "ToolbarBorderBrush", "#17FFFFFF");
            SetBrush(res, "TabDividerBrush", "#33FFFFFF");
            SetBrush(res, "TabHoverBrush", "#14FFFFFF");
            SetBrush(res, "HoverBrush", "#14FFFFFF");
            SetBrush(res, "PressedBrush", "#24FFFFFF");
            SetBrush(res, "ForegroundBrush", "#FFE3E3E3");
            SetBrush(res, "SecondaryForegroundBrush", "#FFC4C7C5");
            SetBrush(res, "MutedForegroundBrush", "#FF8E918F");
            SetBrush(res, "AccentBrush", "#FFA8C7FA");
            SetBrush(res, "AccentHoverBrush", "#FFBED5FC");
            SetBrush(res, "AccentSoftBrush", "#24A8C7FA");
            SetBrush(res, "InputBackgroundBrush", "#FF1E1F20");
        }
        else
        {
            SetBrush(res, "WindowBackgroundBrush", "#FFF8FAFD");
            SetBrush(res, "TabStripBackgroundBrush", "#FFDFE3E8");
            SetBrush(res, "ToolbarBackgroundBrush", "#FFFFFFFF");
            SetBrush(res, "ToolbarBorderBrush", "#141F1F1F");
            SetBrush(res, "TabDividerBrush", "#381F1F1F");
            SetBrush(res, "TabHoverBrush", "#0F1F1F1F");
            SetBrush(res, "HoverBrush", "#121F1F1F");
            SetBrush(res, "PressedBrush", "#1F1F1F1F");
            SetBrush(res, "ForegroundBrush", "#FF1F1F1F");
            SetBrush(res, "SecondaryForegroundBrush", "#FF444746");
            SetBrush(res, "MutedForegroundBrush", "#FF747775");
            SetBrush(res, "AccentBrush", "#FF0B57D0");
            SetBrush(res, "AccentHoverBrush", "#FF1A66E0");
            SetBrush(res, "AccentSoftBrush", "#1F0B57D0");
            SetBrush(res, "InputBackgroundBrush", "#FFF1F3F4");
        }
    }

    private static void SetBrush(ResourceDictionary resources, string key, string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        resources[key] = brush;
    }

    /// <summary>
    /// Перезапускает приложение (с защитой от бесконечного цикла сбоев).
    /// Возвращает <c>true</c>, если новый процесс запущен.
    /// </summary>
    internal static bool TryRestartApplication() =>
        RestartService.TryRestart(beforeLaunch: ReleaseSingleInstance);

    /// <summary>Освобождает мьютекс единственного экземпляра перед запуском установщика обновления.</summary>
    internal static void ReleaseSingleInstanceForUpdate() => ReleaseSingleInstance();

    private static void ReleaseSingleInstance()
    {
        var instance = Interlocked.Exchange(ref _singleInstance, null);
        instance?.Dispose();
    }

    private static bool TryLoadConfiguration(
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BrowserConfig? config,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out UrlGuardService? guard)
    {
        config = null;
        guard = null;

        try
        {
            config = ConfigLoader.Load();
            guard = ConfigLoader.CreateGuard(config);
            return true;
        }
        catch (ConfigurationException ex)
        {
            ShowError(
                $"Не удалось загрузить конфигурацию.\n\n{ex.Message}\n\nИсправьте файл {ConfigLoader.FileName} и перезапустите приложение.",
                owner: null);
            return false;
        }
    }

    private static bool IsWebView2RuntimeInstalled()
    {
        try
        {
            return !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString());
        }
        catch (WebView2RuntimeNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Понятное сообщение об отсутствии WebView2 Runtime с предложением открыть страницу загрузки.
    /// </summary>
    internal static void ShowWebView2RuntimeMissing(Window? owner)
    {
        const string message =
            "На этом компьютере не установлен Microsoft Edge WebView2 Runtime, необходимый для работы браузера.\n\n" +
            "Установите WebView2 Runtime (Evergreen) с сайта Microsoft и запустите приложение снова.\n\n" +
            "Открыть страницу загрузки сейчас?";

        var result = owner is null
            ? MessageBox.Show(message, AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Error)
            : MessageBox.Show(owner, message, AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Error);

        if (result != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(WebView2RuntimeDownloadUrl) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowError($"Не удалось открыть ссылку. Скачайте WebView2 Runtime вручную:\n{WebView2RuntimeDownloadUrl}", owner);
        }
    }

    internal static void ShowError(string message, Window? owner)
    {
        if (owner is null)
        {
            MessageBox.Show(message, AppTitle, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        else
        {
            MessageBox.Show(owner, message, AppTitle, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Debug.WriteLine(e.Exception);
        EventLogService.Error("App", "Необработанное исключение UI-потока", e.Exception);
        e.Handled = true;

        if (AutoRestartOnCrash && TryRestartApplication())
        {
            EventLogService.Warn("App", "Автоматический перезапуск после сбоя");
            Environment.Exit(1);
            return;
        }

        ShowError($"Произошла непредвиденная ошибка:\n\n{e.Exception.Message}", MainWindow);
        if (MainWindow is null)
        {
            Shutdown(3);
        }
    }

    private static void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        Debug.WriteLine(e.ExceptionObject);
        EventLogService.Error("App", $"Критическая ошибка домена: {e.ExceptionObject}");

        if (e.IsTerminating && AutoRestartOnCrash)
        {
            TryRestartApplication();
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Debug.WriteLine(e.Exception);
        e.SetObserved();
    }
}
