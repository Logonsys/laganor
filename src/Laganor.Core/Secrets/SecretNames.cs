using Laganor.Core.Configuration;

namespace Laganor.Core.Secrets;

public static class SecretNames
{
    public const int MaxLength = 128;

    public static bool IsValid(string? name)
        => name is not null && name.Length <= MaxLength && ServerProfile.IsValidId(name);

    public static void Validate(string? name)
    {
        if (!IsValid(name))
        {
            throw new ArgumentException(
                $"A secret name is 1 to {MaxLength} characters of a-z, 0-9 and '-', and does not start or end with '-'.",
                nameof(name));
        }
    }
}
