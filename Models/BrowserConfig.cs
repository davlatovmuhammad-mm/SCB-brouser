namespace RestrictedBrowser.Models;

/// <summary>
/// Корневая модель конфигурации браузера (файл <c>config.json</c>).
/// </summary>
public sealed class BrowserConfig
{
    /// <summary>Адрес, открываемый при запуске. Должен проходить белый список.</summary>
    public string StartUrl { get; set; } = string.Empty;

    /// <summary>Полноэкранный киоск-режим поверх панели задач.</summary>
    public bool Fullscreen { get; set; }

    /// <summary>Минуты бездействия до очистки сессии и возврата на стартовую страницу (0 — отключено).</summary>
    public int IdleResetMinutes { get; set; }

    /// <summary>Автоматически очищать cookies, кэш и историю при закрытии браузера.</summary>
    public bool ClearDataOnExit { get; set; } = true;

    /// <summary>Автоматически перезапускать приложение при критическом сбое браузера.</summary>
    public bool AutoRestartOnCrash { get; set; } = true;

    /// <summary>Масштаб страниц в процентах (80–200, по умолчанию 100).</summary>
    public int ZoomPercent { get; set; } = 100;

    /// <summary>Тема оформления интерфейса: <c>Light</c> (Chrome Refresh Light) или <c>Dark</c>.</summary>
    public string Theme { get; set; } = "Light";

    /// <summary>Язык интерфейса: <c>ru</c>, <c>en</c>, <c>zh</c>, <c>de</c>, <c>es</c>, <c>tg</c>.</summary>
    public string Language { get; set; } = "ru";

    /// <summary>Разрешить скачивание файлов.</summary>
    public bool AllowDownloads { get; set; }

    /// <summary>Проверять по белому списку также навигацию внутри iframe.</summary>
    public bool StrictFrameCheck { get; set; }

    /// <summary>Запретить печать страниц, копирование и выделение текста (вне полей ввода).</summary>
    public bool BlockPrintAndCopy { get; set; }

    /// <summary>Блокировать рекламу, баннеры и трекеры (сеть + скрытие рекламных блоков).</summary>
    public bool BlockAds { get; set; } = true;

    /// <summary>Дополнительные пользовательские рекламные домены для блокировки.</summary>
    public List<string> CustomBlockedAdDomains { get; set; } = [];

    /// <summary>Разрешить открытие нескольких вкладок (кнопка +, Ctrl+T, новые окна).</summary>
    public bool AllowMultipleTabs { get; set; } = true;

    /// <summary>Максимальное число одновременно открытых вкладок (0 — без ограничений).</summary>
    public int MaxOpenTabs { get; set; }

    /// <summary>Показывать кнопку переключения ночного режима (луна/солнце) на панели.</summary>
    public bool ShowThemeToggle { get; set; } = true;

    /// <summary>Разрешить пользователю масштабировать страницы (панель масштаба, Ctrl+колёсико, жесты).</summary>
    public bool AllowZoom { get; set; } = true;

    /// <summary>Включить контекстное меню вкладки по правому клику (ПКМ).</summary>
    public bool EnableTabContextMenu { get; set; } = true;

    /// <summary>Разрешить сайтам доступ к камере и микрофону.</summary>
    public bool AllowCameraAndMic { get; set; }

    /// <summary>Разрешить сайтам доступ к геолокации.</summary>
    public bool AllowGeolocation { get; set; }

    /// <summary>Разрешить сайтам показывать системные уведомления.</summary>
    public bool AllowNotifications { get; set; }

    /// <summary>Включить расписание работы (ночной режим вне рабочих часов).</summary>
    public bool ScheduleEnabled { get; set; }

    /// <summary>Начало рабочего времени в формате <c>HH:mm</c> (например, <c>08:00</c>).</summary>
    public string WorkStartTime { get; set; } = "08:00";

    /// <summary>Конец рабочего времени в формате <c>HH:mm</c> (например, <c>20:00</c>).</summary>
    public string WorkEndTime { get; set; } = "20:00";

    /// <summary>Текст заставки в ночном режиме.</summary>
    public string ScheduleMessage { get; set; } = "Киоск временно не работает.";

    /// <summary>HTTPS-ссылка для периодической загрузки удалённого <c>config.json</c> (пусто — отключено).</summary>
    public string RemoteConfigUrl { get; set; } = string.Empty;

    /// <summary>Интервал проверки удалённой конфигурации в минутах (0 — отключено).</summary>
    public int RemoteConfigIntervalMinutes { get; set; }

    /// <summary>HTTPS-ссылка на манифест обновлений <c>update.json</c> (пусто — отключено).</summary>
    public string AutoUpdateUrl { get; set; } = string.Empty;

    /// <summary>Интервал проверки обновлений программы в минутах (0 — отключено).</summary>
    public int AutoUpdateIntervalMinutes { get; set; } = 60;

    /// <summary>Пароль для выхода по Ctrl+Shift+Q. Пустая строка отключает выход по горячей клавише.</summary>
    public string AdminExitPassword { get; set; } = string.Empty;

    /// <summary>Пароль входа в меню настроек (Ctrl+Alt+P). По умолчанию «0000».</summary>
    public string SettingsPassword { get; set; } = DefaultSettingsPassword;

    public const string DefaultSettingsPassword = "0000";

    /// <summary>Разрешённые домены (точное совпадение или любой поддомен).</summary>
    public List<string> AllowedDomains { get; set; } = [];

    /// <summary>Необязательные разрешённые префиксы пути (например, <c>/portal/</c>). Пустой список — любые пути.</summary>
    public List<string> AllowedPathPrefixes { get; set; } = [];

    /// <summary>Кнопки быстрого перехода на верхней панели.</summary>
    public List<AllowedSite> QuickSites { get; set; } = [];
}

/// <summary>
/// Сайт для кнопки быстрого перехода.
/// </summary>
public sealed class AllowedSite
{
    public string Title { get; set; } = string.Empty;

    public string Url { get; set; } = string.Empty;
}

