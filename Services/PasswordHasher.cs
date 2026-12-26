using System.Security.Cryptography;
using System.Text;

namespace RestrictedBrowser.Services;

/// <summary>
/// Безопасное хэширование паролей администратора по алгоритму PBKDF2-SHA256.
/// Поддерживает обратную совместимость с незахэшированными паролями из старых <c>config.json</c>.
/// </summary>
public static class PasswordHasher
{
    private const string Prefix = "pbkdf2$";
    private const int Iterations = 100_000;
    private const int SaltSize = 16;
    private const int KeySize = 32;

    public static bool IsHashed(string? value) =>
        !string.IsNullOrEmpty(value) && value.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>Возвращает PBKDF2-хэш вида <c>pbkdf2$100000$&lt;salt&gt;$&lt;hash&gt;</c>.</summary>
    public static string Hash(string plainPassword)
    {
        ArgumentNullException.ThrowIfNull(plainPassword);

        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(plainPassword),
            salt,
            Iterations,
            HashAlgorithmName.SHA256,
            KeySize);

        return $"{Prefix}{Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(key)}";
    }

    /// <summary>Хэширует пароль, если он ещё не захэширован (пустую строку оставляет пустой).</summary>
    public static string EnsureHashed(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return IsHashed(value) ? value : Hash(value);
    }

    /// <summary>
    /// Проверяет введённый пароль против сохранённого (поддерживает и PBKDF2-хэш, и старый открытый текст).
    /// </summary>
    public static bool Verify(string entered, string stored)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return false;
        }

        if (!IsHashed(stored))
        {
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(entered),
                Encoding.UTF8.GetBytes(stored));
        }

        var parts = stored.Split('$');
        if (parts.Length != 4 ||
            !int.TryParse(parts[1], out var iterations) ||
            iterations < 10_000)
        {
            return false;
        }

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expectedKey = Convert.FromBase64String(parts[3]);
            var actualKey = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(entered),
                salt,
                iterations,
                HashAlgorithmName.SHA256,
                expectedKey.Length);

            return CryptographicOperations.FixedTimeEquals(actualKey, expectedKey);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
