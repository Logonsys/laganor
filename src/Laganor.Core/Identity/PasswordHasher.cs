using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Laganor.Core.Identity;

public enum PasswordVerification
{
    Failed,
    Succeeded,
    SucceededRehashNeeded,
}

public interface IPasswordHasher
{
    string Hash(string password);

    PasswordVerification Verify(string password, string storedHash);

    void VerifyAgainstDummy(string password);
}

public sealed class Pbkdf2PasswordHasher : IPasswordHasher
{
    public const string SchemeId = "pbkdf2-sha512";
    public const int FormatVersion = 1;
    public const int DefaultIterations = 210_000;
    public const int SaltSize = 16;
    public const int HashSize = 32;
    public const int MaxIterations = 10_000_000;

    private const char Separator = '$';

    private readonly string _dummyHash;

    public Pbkdf2PasswordHasher()
        : this(DefaultIterations)
    {
    }

    internal Pbkdf2PasswordHasher(int iterations)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(iterations, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(iterations, MaxIterations);
        Iterations = iterations;
        _dummyHash = Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)));
    }

    public int Iterations { get; }

    public string Hash(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var derived = Derive(password, salt, Iterations);
        try
        {
            return string.Join(
                Separator,
                SchemeId,
                FormatVersion.ToString(CultureInfo.InvariantCulture),
                Iterations.ToString(CultureInfo.InvariantCulture),
                Convert.ToBase64String(salt),
                Convert.ToBase64String(derived));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
        }
    }

    public PasswordVerification Verify(string password, string storedHash)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(storedHash);

        if (!TryParse(storedHash, out var iterations, out var salt, out var expected))
        {
            Derive(password, RandomNumberGenerator.GetBytes(SaltSize), Iterations);
            return PasswordVerification.Failed;
        }

        var actual = Derive(password, salt, iterations);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(actual, expected))
            {
                return PasswordVerification.Failed;
            }

            return iterations < Iterations ? PasswordVerification.SucceededRehashNeeded : PasswordVerification.Succeeded;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(actual);
        }
    }

    public void VerifyAgainstDummy(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        Verify(password, _dummyHash);
    }

    public static bool TryParse(string storedHash, out int iterations, out byte[] salt, out byte[] hash)
    {
        ArgumentNullException.ThrowIfNull(storedHash);
        iterations = 0;
        salt = [];
        hash = [];

        var parts = storedHash.Split(Separator);
        if (parts.Length != 5
            || !parts[0].Equals(SchemeId, StringComparison.Ordinal)
            || parts[1] != FormatVersion.ToString(CultureInfo.InvariantCulture)
            || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out iterations)
            || iterations < 1
            || iterations > MaxIterations)
        {
            return false;
        }

        try
        {
            salt = Convert.FromBase64String(parts[3]);
            hash = Convert.FromBase64String(parts[4]);
        }
        catch (FormatException)
        {
            return false;
        }

        return salt.Length >= SaltSize && hash.Length == HashSize;
    }

    private static byte[] Derive(string password, byte[] salt, int iterations)
    {
        var normalized = PasswordPolicy.Normalize(password) ?? password;
        var bytes = Encoding.UTF8.GetBytes(normalized);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(bytes, salt, iterations, HashAlgorithmName.SHA512, HashSize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
