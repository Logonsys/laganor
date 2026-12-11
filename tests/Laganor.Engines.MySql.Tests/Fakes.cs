using System.Text;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Microsoft.Extensions.Options;

namespace Laganor.Engines.MySql.Tests;

internal sealed class InMemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, byte[]> _values = new(StringComparer.Ordinal);

    public byte[]? GetBytes(string name) => _values.TryGetValue(name, out var value) ? [.. value] : null;

    public void SetBytes(string name, byte[] value) => _values[name] = [.. value];

    public string? GetString(string name) => GetBytes(name) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;

    public void SetString(string name, string value) => SetBytes(name, Encoding.UTF8.GetBytes(value));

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
            _values[name] = [.. result];
        }
    }

    public void Move(string sourceName, string targetName)
    {
        if (GetBytes(sourceName) is { } value)
        {
            SetBytes(targetName, value);
            Delete(sourceName);
        }
    }

    public IReadOnlyList<string> Names() => [.. _values.Keys];
}

internal sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue { get; } = value;

    public T Get(string? name) => CurrentValue;

    public IDisposable? OnChange(Action<T, string?> listener) => null;
}

internal sealed class RecordingHardening : IDataDirectoryHardening
{
    public List<string> Applied { get; } = [];

    public List<string> PrivateFiles { get; } = [];

    public void CreateRoot(string directory) => Directory.CreateDirectory(directory);

    public void Apply(string directory, IReadOnlyCollection<string>? additionalPrincipals = null)
    {
        Applied.Add(directory);
        Directory.CreateDirectory(directory);
    }

    public HardeningReport Check(string directory, IReadOnlyCollection<string>? additionalPrincipals = null) => HardeningReport.Hardened(directory);

    public HardeningReport CheckPrivateFile(string path, IReadOnlyCollection<string>? additionalPrincipals = null) => HardeningReport.Hardened(path);

    public FileStream CreatePrivateFile(string path, FileMode mode, FileAccess access, FileShare share)
    {
        PrivateFiles.Add(path);
        return new FileStream(path, mode, access, share);
    }
}

internal sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "laganor-mysql-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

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

internal static class SqlText
{
    public static readonly string Open = "/" + "*";

    public static string Lines(params string[] lines) => string.Join("\n", lines).Replace("{C}", Open, StringComparison.Ordinal) + "\n";
}
