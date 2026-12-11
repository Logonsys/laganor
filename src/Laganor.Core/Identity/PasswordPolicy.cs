using System.Text;

namespace Laganor.Core.Identity;

public static class IdentityCodes
{
    public const string PasswordRequired = "identity.password-required";
    public const string PasswordTooShort = "identity.password-too-short";
    public const string PasswordTooLong = "identity.password-too-long";
    public const string PasswordMatchesUserName = "identity.password-matches-user-name";
    public const string PasswordInvalidCharacters = "identity.password-invalid-characters";
    public const string PasswordCompromised = "identity.password-compromised";
    public const string SecondFactorCodeInvalid = "identity.second-factor-code-invalid";
    public const string UserNameInvalid = "identity.user-name-invalid";
    public const string DisplayNameInvalid = "identity.display-name-invalid";
}

public static class PasswordPolicy
{
    public const int MinLength = 12;
    public const int MaxLength = 256;

    public static string? Normalize(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        try
        {
            return password.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public static string? Check(string? password, string? userName) => Check(password, userName, MinLength);

    public static int EffectiveMinimum(int minimum) => Math.Clamp(minimum, MinLength, MaxLength);

    public static string? Check(string? password, string? userName, int minimum)
    {
        if (string.IsNullOrEmpty(password))
        {
            return IdentityCodes.PasswordRequired;
        }

        if (password.Length > MaxLength * 2)
        {
            return IdentityCodes.PasswordTooLong;
        }

        var normalized = Normalize(password);
        if (normalized is null || normalized.Any(char.IsControl))
        {
            return IdentityCodes.PasswordInvalidCharacters;
        }

        var length = normalized.EnumerateRunes().Count();
        if (length < EffectiveMinimum(minimum))
        {
            return IdentityCodes.PasswordTooShort;
        }

        if (length > MaxLength)
        {
            return IdentityCodes.PasswordTooLong;
        }

        if (!string.IsNullOrWhiteSpace(userName)
            && UserNames.Normalize(normalized) == UserNames.Normalize(userName))
        {
            return IdentityCodes.PasswordMatchesUserName;
        }

        if (LeakedPasswords.Bundled.Contains(normalized))
        {
            return IdentityCodes.PasswordCompromised;
        }

        return null;
    }

    public static PasswordEvaluation Evaluate(string? password, string? userName) => Evaluate(password, userName, MinLength);

    public static PasswordEvaluation Evaluate(string? password, string? userName, int minimum)
    {
        var code = Check(password, userName, minimum);
        var normalized = string.IsNullOrEmpty(password) ? null : Normalize(password);
        var length = normalized?.EnumerateRunes().Count() ?? 0;
        var compromised = code == IdentityCodes.PasswordCompromised
                          || (normalized is not null && LeakedPasswords.Bundled.Contains(normalized));
        return new PasswordEvaluation(length, EffectiveMinimum(minimum), code, compromised);
    }
}

public sealed record PasswordEvaluation(int Length, int MinLength, string? Code, bool Compromised);

public static class UserNames
{
    public const int MaxLength = 64;
    public const int MaxDisplayNameLength = 128;

    public static string Normalize(string userName)
    {
        ArgumentNullException.ThrowIfNull(userName);
        string normalized;
        try
        {
            normalized = userName.Trim().Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            normalized = userName.Trim();
        }

        return normalized.ToUpperInvariant();
    }

    public static bool IsValid(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName) || userName != userName.Trim() || userName.Length > MaxLength)
        {
            return false;
        }

        foreach (var rune in userName.EnumerateRunes())
        {
            if (!Rune.IsLetterOrDigit(rune) && rune.Value is not ('.' or '_' or '-' or '@'))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsValidDisplayName(string? displayName)
        => displayName is null
           || (displayName.Length <= MaxDisplayNameLength && !displayName.Any(char.IsControl));
}
