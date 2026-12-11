using System.Text;
using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Core.Secrets.External;
using Microsoft.Extensions.Options;

namespace Laganor.Secrets.Tests;

internal static class Containers
{
    public const string Label = "laganor.tests";

    public static string Name(string kind) => "laganor-it-" + kind + "-" + Guid.NewGuid().ToString("N")[..8];

    public static string Http(string host, int port) => "http:" + "/" + "/" + host + ":" + port;

    public static string Https(string host, int port) => "https:" + "/" + "/" + host + ":" + port;
}

internal sealed class TestFolder : IDisposable
{
    public TestFolder()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "laganor-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
        Paths = new AppPaths(Path);
    }

    public string Path { get; }

    public AppPaths Paths { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal sealed class OpenHardening : IDataDirectoryHardening
{
    public void CreateRoot(string directory) => Directory.CreateDirectory(directory);

    public void Apply(string directory, IReadOnlyCollection<string>? additionalPrincipals = null) => Directory.CreateDirectory(directory);

    public HardeningReport Check(string directory, IReadOnlyCollection<string>? additionalPrincipals = null) => HardeningReport.Hardened(directory);

    public HardeningReport CheckPrivateFile(string path, IReadOnlyCollection<string>? additionalPrincipals = null) => HardeningReport.Hardened(path);

    public FileStream CreatePrivateFile(string path, FileMode mode, FileAccess access, FileShare share) => new(path, mode, access, share);
}

internal sealed class ShiftedClock : TimeProvider
{
    private TimeSpan _offset;

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _offset;

    public void Advance(TimeSpan delta) => _offset += delta;
}

internal static class VaultOptions
{
    public static IOptions<SecretVaultOptions> WithCache(int minutes) => Options.Create(new SecretVaultOptions { KeyCacheMinutes = minutes });
}

internal sealed class GivenCredentials(Dictionary<string, string> values) : ISecretSourceCredentials
{
    public string? GetString(string name) => values.GetValueOrDefault(name);
}

internal static class Text
{
    public static string Of(FetchedSecret secret) => Encoding.UTF8.GetString(secret.Value);
}

internal sealed class MemorySecrets : ISecretStore
{
    private readonly Dictionary<string, byte[]> _values = new(StringComparer.Ordinal);

    public byte[]? GetBytes(string name) => _values.TryGetValue(name, out var value) ? (byte[])value.Clone() : null;

    public void SetBytes(string name, byte[] value) => _values[name] = (byte[])value.Clone();

    public string? GetString(string name) => GetBytes(name) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;

    public void SetString(string name, string value) => _values[name] = Encoding.UTF8.GetBytes(value);

    public bool Exists(string name) => _values.ContainsKey(name);

    public void Delete(string name) => _values.Remove(name);

    public void Update(string name, SecretTransform transform)
    {
        var result = transform(GetBytes(name));
        if (result is null)
        {
            _values.Remove(name);
        }
        else
        {
            _values[name] = result;
        }
    }

    public void Move(string sourceName, string targetName)
    {
        if (_values.Remove(sourceName, out var value))
        {
            _values[targetName] = value;
        }
    }

    public IReadOnlyList<string> Names() => [.. _values.Keys];
}

internal sealed class OneSource(SecretSource source) : IExternalSecretDirectory
{
    private readonly Dictionary<string, ExternalSecretReference> _references = new(StringComparer.Ordinal);

    public ExternalSecretReference? FindReference(string secretName) => _references.GetValueOrDefault(secretName);

    public SecretSource? FindSource(string sourceId) => string.Equals(sourceId, source.Id, StringComparison.Ordinal) ? source.Clone() : null;

    public IReadOnlyList<ExternalSecretReference> References() => [.. _references.Values];

    public void SetReference(ExternalSecretReference reference) => _references[reference.SecretName] = reference;

    public bool RemoveReference(string secretName) => _references.Remove(secretName);

    public bool MoveReference(string fromSecretName, string toSecretName)
    {
        if (!_references.Remove(fromSecretName, out var reference))
        {
            return false;
        }

        _references[toSecretName] = reference with { SecretName = toSecretName };
        return true;
    }
}
