using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace RestrictedBrowser.Services;

/// <summary>
/// Отслеживает системное время бездействия (клавиатура, мышь, сенсорный экран —
/// включая ввод внутри WebView2) и уведомляет, когда пора сбросить сессию киоска.
/// </summary>
public sealed class IdleMonitorService : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    private readonly DispatcherTimer _timer;
    private TimeSpan _timeout;
    private bool _paused;
    private uint? _lastResetInputTick;
    private bool _disposed;

    public IdleMonitorService()
    {
        _timer = new DispatcherTimer { Interval = PollInterval };
        _timer.Tick += OnTick;
    }

    /// <summary>Срабатывает один раз после каждого периода бездействия.</summary>
    public event EventHandler? IdleTimeoutReached;

    /// <summary>
    /// Задаёт таймаут в минутах (0 или меньше — мониторинг отключён).
    /// </summary>
    public void Configure(int timeoutMinutes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _timer.Stop();

        if (timeoutMinutes <= 0)
        {
            _timeout = TimeSpan.Zero;
            return;
        }

        _timeout = TimeSpan.FromMinutes(timeoutMinutes);
        // Запоминаем текущий тик ввода, чтобы свежезапущенный киоск не сбрасывался
        // сразу после включения ПК до первого взаимодействия.
        _lastResetInputTick = TryGetLastInputTick(out var tick) ? tick : null;
        _timer.Start();
    }

    /// <summary>Приостанавливает срабатывание сброса (например, пока открыто окно настроек).</summary>
    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (!paused && TryGetLastInputTick(out var tick))
        {
            // После закрытия настроек считаем текущее состояние точкой отсчёта.
            _lastResetInputTick = tick;
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_paused || _timeout <= TimeSpan.Zero)
        {
            return;
        }

        if (!TryGetLastInputTick(out var lastInputTick))
        {
            return;
        }

        // Уже сбрасывали для этого состояния бездействия — ждём нового ввода пользователя.
        if (_lastResetInputTick == lastInputTick)
        {
            return;
        }

        var idleMilliseconds = unchecked((uint)Environment.TickCount - lastInputTick);
        if (idleMilliseconds >= _timeout.TotalMilliseconds)
        {
            _lastResetInputTick = lastInputTick;
            IdleTimeoutReached?.Invoke(this, EventArgs.Empty);
        }
    }

    private static bool TryGetLastInputTick(out uint tick)
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (GetLastInputInfo(ref info))
        {
            tick = info.dwTime;
            return true;
        }

        tick = 0;
        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
}

