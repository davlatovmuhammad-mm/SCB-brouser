namespace RestrictedBrowser.Services;

/// <summary>
/// Защита от перебора пароля администратора: после 5 неверных попыток подряд
/// ввод пароля блокируется на 1 минуту.
/// </summary>
public sealed class PasswordLockoutService
{
    public const int MaxFailedAttempts = 5;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(1);

    private int _failedAttempts;
    private DateTimeOffset _lockedUntilUtc = DateTimeOffset.MinValue;

    /// <summary>
    /// Возвращает <c>true</c>, если ввод сейчас заблокирован, и оставшееся время в секундах.
    /// </summary>
    public bool IsLockedOut(out int remainingSeconds)
    {
        var remaining = _lockedUntilUtc - DateTimeOffset.UtcNow;
        if (remaining > TimeSpan.Zero)
        {
            remainingSeconds = (int)Math.Ceiling(remaining.TotalSeconds);
            return true;
        }

        if (_lockedUntilUtc != DateTimeOffset.MinValue)
        {
            _lockedUntilUtc = DateTimeOffset.MinValue;
            _failedAttempts = 0;
        }

        remainingSeconds = 0;
        return false;
    }

    /// <summary>Сбрасывает счётчик после успешного ввода пароля.</summary>
    public void RecordSuccess()
    {
        _failedAttempts = 0;
        _lockedUntilUtc = DateTimeOffset.MinValue;
    }

    /// <summary>
    /// Регистрирует неверную попытку. Возвращает <c>true</c>, если достигнут лимит и включена блокировка.
    /// </summary>
    public bool RecordFailure(out int attemptsRemaining, out int lockoutSeconds)
    {
        _failedAttempts++;
        if (_failedAttempts >= MaxFailedAttempts)
        {
            _lockedUntilUtc = DateTimeOffset.UtcNow.Add(LockoutDuration);
            attemptsRemaining = 0;
            lockoutSeconds = (int)LockoutDuration.TotalSeconds;
            return true;
        }

        attemptsRemaining = MaxFailedAttempts - _failedAttempts;
        lockoutSeconds = 0;
        return false;
    }
}
