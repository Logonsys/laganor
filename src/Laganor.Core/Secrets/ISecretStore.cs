namespace Laganor.Core.Secrets;

public delegate byte[]? SecretTransform(byte[]? current);

public interface ISecretStore
{
    byte[]? GetBytes(string name);

    void SetBytes(string name, byte[] value);

    string? GetString(string name);

    void SetString(string name, string value);

    bool Exists(string name);

    void Delete(string name);

    void Update(string name, SecretTransform transform);

    void Move(string sourceName, string targetName);

    IReadOnlyList<string> Names();
}
