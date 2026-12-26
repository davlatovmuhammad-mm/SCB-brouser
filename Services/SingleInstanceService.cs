using System.Diagnostics;

namespace RestrictedBrowser.Services;

/// <summary>
/// Гарантирует запуск только одной копии приложения в сессии Windows.
/// При повторном запуске подаёт сигнал уже работающему окну, чтобы вывести его на передний план.
/// </summary>
public sealed class SingleInstanceService : IDisposable
{
    private const string MutexName = @"Local\RestrictedBrowser_SingleInstance_Mutex";
    private const string ActivateEventName = @"Local\RestrictedBrowser_Activate_Event";

    private Mutex? _mutex;
    private bool _ownsMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _registeredWait;
    private bool _disposed;

    /// <summary>
    /// Пытается захватить право быть единственным экземпляром.
    /// При перезапуске (<paramref name="waitForPrevious"/> = <c>true</c>) ждёт освобождения
    /// предыдущего процесса до 3 секунд.
    /// </summary>
    public bool TryAcquire(bool waitForPrevious = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _mutex = new Mutex(initiallyOwned: false, name: MutexName);
        var timeout = waitForPrevious ? TimeSpan.FromSeconds(3) : TimeSpan.Zero;

        try
        {
            _ownsMutex = _mutex.WaitOne(timeout, exitContext: false);
        }
        catch (AbandonedMutexException)
        {
            // Предыдущий процесс аварийно завершился, не освободив мьютекс — владение переходит к нам.
            _ownsMutex = true;
        }

        if (!_ownsMutex)
        {
            _mutex.Dispose();
            _mutex = null;
        }

        return _ownsMutex;
    }

    /// <summary>Просит уже запущенный экземпляр активировать своё окно.</summary>
    public static void SignalExistingInstance()
    {
        try
        {
            using var handle = EventWaitHandle.OpenExisting(ActivateEventName);
            handle.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            // Основной экземпляр ещё инициализируется или уже закрывается.
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    /// <summary>Подписывается на сигналы от повторных запусков приложения.</summary>
    public void StartListeningForActivation(Action onActivate)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(onActivate);

        _activateEvent = new EventWaitHandle(
            initialState: false,
            mode: EventResetMode.AutoReset,
            name: ActivateEventName);

        _registeredWait = ThreadPool.RegisterWaitForSingleObject(
            _activateEvent,
            (_, _) => onActivate(),
            state: null,
            millisecondsTimeOutInterval: Timeout.Infinite,
            executeOnlyOnce: false);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        _registeredWait?.Unregister(waitObject: null);
        _registeredWait = null;

        _activateEvent?.Dispose();
        _activateEvent = null;

        if (_mutex is not null)
        {
            if (_ownsMutex)
            {
                try
                {
                    _mutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // Освобождение из другого потока при аварийном выходе — игнорируем.
                }

                _ownsMutex = false;
            }

            _mutex.Dispose();
            _mutex = null;
        }
    }
}

