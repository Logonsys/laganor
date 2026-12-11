namespace Laganor.Core.Platform;

public interface IUserCredentialStore
{
    string Location { get; }

    void Save(string name, ReadOnlySpan<byte> value);

    byte[]? Load(string name);

    bool Delete(string name);
}

public static class UserCredentialNames
{
    public static bool IsValid(string? name)
        => name is { Length: > 0 and <= 64 } && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');
}
