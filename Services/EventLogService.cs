using System.Diagnostics;
using System.IO;
using System.Text;

namespace RestrictedBrowser.Services;

/// <summary>
/// Журнал событий приложения с ежедневной ротацией и автоматической очисткой старых файлов.
/// Логи хранятся в <c>%LocalAppData%\RestrictedBrowser\Logs</c>.
/// </summary>
public static class EventLogService
{
    private const int RetentionDays = 14;
    private static readonly Lock SyncLock = new();
    private static bool _prunedToday;

    public static string LogsFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RestrictedBrowser",
        "Logs");

    public static void Info(string category, string message) => Write("INFO", category, message);

    public static void Warn(string category, string message) => Write("WARN", category, message);

    public static void Error(string category, string message, Exception? ex = null)
    {
        var full = ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
        Write("ERROR", category, full);
    }

    /// <summary>Открывает папку с логами в Проводнике Windows.</summary>
    public static void OpenLogsFolder()
    {
        Directory.CreateDirectory(LogsFolder);
        Process.Start(new ProcessStartInfo
        {
            FileName = LogsFolder,
            UseShellExecute = true,
        });
    }

    private static void Write(string level, string category, string message)
    {
        try
        {
            var now = DateTime.Now;
            var filePath = Path.Combine(LogsFolder, $"browser-{now:yyyy-MM-dd}.log");
            var safeMessage = message.Replace('\r', ' ').Replace('\n', ' ');
            var line = $"{now:yyyy-MM-dd HH:mm:ss} [{level,-5}] [{category}] {safeMessage}{Environment.NewLine}";

            lock (SyncLock)
            {
                Directory.CreateDirectory(LogsFolder);
                File.AppendAllText(filePath, line, Encoding.UTF8);

                if (!_prunedToday)
                {
                    _prunedToday = true;
                    PruneOldLogs(now);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"EventLogService write failed: {ex.Message}");
        }
    }

    private static void PruneOldLogs(DateTime now)
    {
        try
        {
            var cutoff = now.AddDays(-RetentionDays);
            foreach (var file in Directory.EnumerateFiles(LogsFolder, "browser-*.log"))
            {
                if (File.GetLastWriteTime(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"EventLogService prune failed: {ex.Message}");
        }
    }
}
