# SCB — Smart Custom Browser

Специализированный ограниченный Windows-браузер (Kiosk / Whitelist Browser) на базе **Chromium (`WebView2`)**, **.NET 10** и **WPF** — создан для интернет-кафе, информационных киосков, терминалов и рабочих станций.

> **EN:** A lightweight Windows Kiosk / Whitelist browser built with C# (.NET 10, WPF) and Chromium (`Microsoft.Web.WebView2`) with a Chrome Refresh UI, strict domain allowlist, built-in ad blocker, idle auto-reset, remote config sync, and silent auto-updates.

---

## Скриншоты

### Главное окно (Chrome Refresh UI)
![Главное окно SCB](docs/screenshots/browser-main.jpg)

### Скрытое меню настроек (`Ctrl + Alt + P`) — Вкладки и белый список
![Настройки SCB — Вкладки и сайты](docs/screenshots/settings-sites.jpg)

### Киоск-режим и блокировка рекламы
![Настройки SCB — Киоск и защита](docs/screenshots/settings-kiosk.jpg)

### Локальный конфиг, удалённые настройки и автообновление
![Настройки SCB — Обновления и сеть](docs/screenshots/settings-updates.jpg)

---

## Возможности

### Безопасность и киоск-режим
- **Строгий белый список сайтов** — открываются только разрешённые домены (и их поддомены); нет адресной строки, контекстного меню, DevTools (`F12`) и браузерных горячих клавиш.
- **Полноэкранный киоск-режим** — запуск поверх панели задач с блокировкой `Alt + F4` (выход только по паролю администратора).
- **Защита от перебора пароля** — блокировка ввода на 60 секунд после 5 неверных попыток подряд.
- **Автоочистка данных** — удаление cookies, кэша и истории при закрытии браузера и/или при простое (5 / 10 / 15 / 20 минут) с возвратом на стартовую страницу.
- **Запрет печати, копирования и выделения текста** (опционально) и блокировка скачивания файлов.
- **Защита от повторного запуска** и **автоперезапуск после сбоя**.
- **Расписание работы** — экран-заставка с часами вне рабочих часов.

### Интерфейс и удобство
- **Дизайн Chrome Refresh (Light / Dark)** — современные вкладки с «юбками», закрепление вкладок двойным кликом, панель закладок, переключатель ночного режима прямо на панели.
- **Независимые вкладки без перезагрузки** — переключение между открытыми вкладками сохраняет состояние страниц; кэширование иконок сайтов (`favicon`) на диск для мгновенного запуска.
- **Масштабирование страниц (50–200%)** — кнопки на панели, `Ctrl + колёсико`, жесты на сенсорном экране.
- **Встроенный блокировщик рекламы** — сетевая фильтрация рекламных сетей + скрытие пустых баннеров.
- **6 языков интерфейса** — Русский, English, 中文 (简体), Deutsch, Español, Тоҷикӣ (переключение без перезапуска).
- **Свой экран ошибки сети** с автоматическим повтором каждые 10 секунд.

### Администрирование
- **Скрытое меню настроек** (`Ctrl + Alt + P`) с боковой навигацией, импортом/экспортом `config.json` с ПК и просмотром логов.
- **Удалённое обновление конфигурации** — периодическая подгрузка `config.json` по HTTPS (GitHub Raw, Google Диск, свой сервер).
- **Автообновление клиентов** — проверка `update.json` по HTTPS, сверка `SHA-256` и тихая установка новой версии с автоперезапуском.
- **Журнал событий** с ежедневной ротацией (хранится 14 дней в `%LocalAppData%\RestrictedBrowser\Logs`).

---

## Установка

1. Скачай последний установщик **`SCB-Setup-*.exe`** из раздела [**Releases**](https://github.com/davlatovmuhammad-mm/SCB-brouser/releases).
2. Запусти установщик (можно устанавливать без прав администратора или для всех пользователей).
3. Убедись, что в системе установлен **Microsoft Edge WebView2 Runtime** (уже встроен в Windows 10/11; если его нет — SCB сам предложит скачать).

> Установщик автономный (`self-contained`) — отдельно устанавливать .NET 10 Runtime не нужно.

---

## Горячие клавиши

| Сочетание | Действие |
|---|---|
| `Ctrl + Alt + P` | Открыть скрытое меню настроек (пароль по умолчанию: **`0000`**) |
| `Ctrl + Shift + Q` | Быстрый выход из приложения (пароль по умолчанию: **`1234`**) |
| `Ctrl + +` / `Ctrl + -` / `Ctrl + 0` | Увеличить / уменьшить / сбросить масштаб |
| Двойной клик по вкладке | Закрепить / открепить вкладку |
| Средняя кнопка мыши по вкладке | Закрыть вкладку |
| Средняя кнопка мыши по закладке | Открыть закладку в новой вкладке |

> **Совет:** сразу после установки смени пароли `0000` и `1234` в меню настроек (`Ctrl + Alt + P` → **Пароли и система**).

---

## Настройка (`config.json`)

Настройки можно менять визуально через `Ctrl + Alt + P`, импортировать/экспортировать файлом или загружать централизованно по HTTPS.

Пример `config.json`:
```json
{
  "StartUrl": "https://example.com",
  "Fullscreen": false,
  "IdleResetMinutes": 10,
  "ClearDataOnExit": true,
  "AutoRestartOnCrash": true,
  "ZoomPercent": 100,
  "Theme": "Light",
  "Language": "ru",
  "AllowDownloads": false,
  "StrictFrameCheck": false,
  "BlockPrintAndCopy": false,
  "BlockAds": true,
  "ScheduleEnabled": false,
  "WorkStartTime": "08:00",
  "WorkEndTime": "20:00",
  "ScheduleMessage": "Киоск временно не работает.",
  "RemoteConfigUrl": "https://raw.githubusercontent.com/davlatovmuhammad-mm/SCB-brouser/main/config.json",
  "RemoteConfigIntervalMinutes": 10,
  "AutoUpdateUrl": "https://raw.githubusercontent.com/davlatovmuhammad-mm/SCB-brouser/main/update.json",
  "AutoUpdateIntervalMinutes": 60,
  "AdminExitPassword": "1234",
  "SettingsPassword": "0000",
  "AllowedDomains": ["example.com"],
  "AllowedPathPrefixes": [],
  "QuickSites": [
    { "Title": "Главная", "Url": "https://example.com" }
  ]
}
```

### Формат `update.json` (автообновление клиентов)
```json
{
  "Version": "1.0.3",
  "DownloadUrl": "https://github.com/davlatovmuhammad-mm/SCB-brouser/releases/download/v1.0.3/SCB-Setup-1.0.3.exe",
  "Sha256": "SHA256_ХЭШ_УСТАНОВЩИКА"
}
```

---

## Сборка из исходников

Требования: **Windows 10/11**, **.NET 10 SDK**, **Inno Setup 6** (только для сборки установщика).

```powershell
# Сборка и запуск
dotnet build
dotnet run

# Публикация автономной Release-сборки (win-x64)
dotnet publish -c Release -r win-x64 --self-contained true -o .\publish\win-x64

# Сборка установщика Inno Setup (результат в dist\)
& 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe' .\installer\RestrictedBrowser.iss
```

---

## Структура проекта

```text
├── Assets/                  # Иконка приложения (app.ico)
├── Models/                  # BrowserConfig, AllowedSite
├── Services/
│   ├── AdBlockService.cs        # Блокировка рекламы (сеть + CSS)
│   ├── AutoStartService.cs      # Автозапуск Windows
│   ├── AutoUpdateService.cs     # Тихое автообновление через update.json
│   ├── ConfigLoader.cs          # Загрузка, нормализация и валидация config.json
│   ├── EventLogService.cs       # Журнал событий с ротацией
│   ├── FaviconCacheService.cs   # Дисковый кэш и предзагрузка иконок сайтов
│   ├── IdleMonitorService.cs    # Отслеживание простоя и автосброс сессии
│   ├── LocalizationService.cs   # Локализация (ru, en, zh, de, es, tg)
│   ├── PasswordLockoutService.cs# Защита от перебора пароля
│   ├── RemoteConfigService.cs   # Удалённое обновление config.json по HTTPS
│   ├── RestartService.cs        # Перезапуск после сбоя с защитой от цикла
│   ├── SingleInstanceService.cs # Защита от повторного запуска
│   └── UrlGuardService.cs       # Проверка URL по белому списку
├── Views/
│   ├── AdminPasswordDialog.xaml # Диалог ввода пароля администратора
│   └── SettingsWindow.xaml      # Современное меню настроек
├── installer/
│   └── RestrictedBrowser.iss    # Скрипт установщика Inno Setup 6
├── MainWindow.xaml(.cs)         # Главное окно с вкладками и WebView2
└── App.xaml(.cs)                # Темы Chrome Refresh и точка входа
```
