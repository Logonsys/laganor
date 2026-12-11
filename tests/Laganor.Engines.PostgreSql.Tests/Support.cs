using System.Text;
using Laganor.Core.Configuration;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Engines.PostgreSql.Tools;
using Microsoft.Extensions.Options;

namespace Laganor.Engines.PostgreSql.Tests;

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

internal sealed class RecordingHardening : IDataDirectoryHardening
{
    public List<string> PrivateFiles { get; } = [];

    public void CreateRoot(string directory) => Directory.CreateDirectory(directory);

    public void Apply(string directory, IReadOnlyCollection<string>? additionalPrincipals = null) => Directory.CreateDirectory(directory);

    public HardeningReport Check(string directory, IReadOnlyCollection<string>? additionalPrincipals = null) => HardeningReport.Hardened(directory);

    public HardeningReport CheckPrivateFile(string path, IReadOnlyCollection<string>? additionalPrincipals = null) => HardeningReport.Hardened(path);

    public FileStream CreatePrivateFile(string path, FileMode mode, FileAccess access, FileShare share)
    {
        PrivateFiles.Add(path);
        return new FileStream(path, mode, access, share);
    }
}

internal sealed class FixedEnvironment(Dictionary<string, string> values) : IEnvironmentVariables
{
    public string? GetVariable(string name) => values.GetValueOrDefault(name);
}

internal sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue { get; } = value;

    public T Get(string? name) => CurrentValue;

    public IDisposable? OnChange(Action<T, string?> listener) => null;
}

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "laganor-pg-tests-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        for (var attempt = 0; attempt < 10 && Directory.Exists(Path); attempt++)
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
                Thread.Sleep(200);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(200);
            }
        }
    }
}

internal static class FakeTools
{
    public const string ModeVariable = "LAGANOR_FAKE_MODE";
    public const string AssemblyName = "Laganor.Engines.PostgreSql.FakeTool";

    public static string Install(string directory, string version, params ClientTool[] tools)
    {
        Directory.CreateDirectory(directory);
        var source = AppContext.BaseDirectory;
        foreach (var file in Directory.EnumerateFiles(source, AssemblyName + ".*"))
        {
            var name = System.IO.Path.GetFileName(file);
            if (name.EndsWith(".dll", StringComparison.Ordinal) || name.EndsWith(".json", StringComparison.Ordinal))
            {
                File.Copy(file, System.IO.Path.Combine(directory, name), overwrite: true);
            }
        }

        var host = AppHost();
        foreach (var tool in tools.Length == 0 ? ClientToolSet.RequiredTools : tools)
        {
            var target = System.IO.Path.Combine(directory, ClientToolSet.ExecutableName(tool) + (host.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? ".exe" : ""));
            File.Copy(host, target, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(target, File.GetUnixFileMode(host));
            }
        }

        File.WriteAllText(System.IO.Path.Combine(directory, "fake-version.txt"), version);
        return directory;
    }

    public static string AppHost()
    {
        var windows = System.IO.Path.Combine(AppContext.BaseDirectory, AssemblyName + ".exe");
        var unix = System.IO.Path.Combine(AppContext.BaseDirectory, AssemblyName);
        return File.Exists(windows) ? windows : unix;
    }

    public static string PathOf(string directory, ClientTool tool)
        => ClientToolLocator.FindTools(directory)![tool];
}

internal static class Profiles
{
    public const string SecretName = "pg-secret";

    public static ServerProfile Server(Action<PostgreSqlSettings>? configure = null)
    {
        var profile = new ServerProfile
        {
            Id = "pg",
            Name = "pg",
            Connection = new ConnectionOptions { Host = "db.example", Port = 5433, UserName = "backup", PasswordSecretName = SecretName },
        };
        var settings = new PostgreSqlSettings();
        configure?.Invoke(settings);
        settings.ApplyTo(profile);
        return profile;
    }
}
