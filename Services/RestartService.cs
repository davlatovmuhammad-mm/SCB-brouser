using System.Diagnostics;

namespace RestrictedBrowser.Services;

/// <summary>
/// Управляет автоматическим перезапуском приложения после сбоя с защитой от бесконечного цикла.
/// </summary>
public static class RestartService
{
    private const string RestartFlag = "--restarted";
    private const string CountArgPrefix = "--restart-count=";
    private const string SinceArgPrefix = "--restart-since=";

    private const int MaxRestartsInWindow = 3;
    private static readonly TimeSpan RestartWindow = TimeSpan.FromSeconds(60);

    private static int _restartInitiated;

    /// <summary><c>true</c>, если текущий процесс был запущен автоматически после сбоя.</summary>
    public static bool IsRestartedInstance =>
        Environment.GetCommandLineArgs().Contains(RestartFlag, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Проверяет, не превышен ли лимит автоматических перезапусков за последние 60 секунд.
    /// </summary>
    public static bool CanAutoRestart()
    {
        var (count, since) = ReadRestartState();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        if (since == 0 || now - since > (long)RestartWindow.TotalSeconds)
        {
            return true;
        }

        return count < MaxRestartsInWindow;
    }

    /// <summary>
    /// Запускает новый экземпляр приложения. Перед запуском вызывает <paramref name="beforeLaunch"/>
    /// (для освобождения мьютекса единственного экземпляра).
    /// </summary>
    public static bool TryRestart(Action? beforeLaunch = null)
    {
        if (Interlocked.Exchange(ref _restartInitiated, 1) != 0)
        {
            return true;
        }

        if (!CanAutoRestart())
        {
            return false;
        }

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return false;
        }

        var (count, since) = ReadRestartState();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (since == 0 || now - since > (long)RestartWindow.TotalSeconds)
        {
            count = 1;
            since = now;
        }
        else
        {
            count++;
        }

        try
        {
            beforeLaunch?.Invoke();

            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
            };
            startInfo.ArgumentList.Add(RestartFlag);
            startInfo.ArgumentList.Add($"{CountArgPrefix}{count}");
            startInfo.ArgumentList.Add($"{SinceArgPrefix}{since}");

            return Process.Start(startInfo) is not null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            return false;
        }
    }

    private static (int Count, long Since) ReadRestartState()
    {
        var count = 0;
        var since = 0L;

        foreach (var arg in Environment.GetCommandLineArgs())
        {
            if (arg.StartsWith(CountArgPrefix, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(arg[CountArgPrefix.Length..], out var parsedCount))
            {
                count = parsedCount;
            }
            else if (arg.StartsWith(SinceArgPrefix, StringComparison.OrdinalIgnoreCase) &&
                     long.TryParse(arg[SinceArgPrefix.Length..], out var parsedSince))
            {
                since = parsedSince;
            }
        }

        return (count, since);
    }
}

