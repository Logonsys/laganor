using System.Diagnostics;
using Laganor.Core.Platform;
using Microsoft.Extensions.DependencyInjection;

namespace Laganor.Platform.Tests;

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "laganor-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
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

internal sealed class FakeEnvironment : IEnvironmentVariables
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    public FakeEnvironment Set(string name, string value)
    {
        _values[name] = value;
        return this;
    }

    public string? GetVariable(string name) => _values.GetValueOrDefault(name);
}

internal static class DotnetProcess
{
    public static Process Start(string assemblyFileName, IEnumerable<string> arguments, IReadOnlyDictionary<string, string> environment)
    {
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, assemblyFileName));
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        foreach (var name in new[] { "LAGANOR_VAULT_KEY", "LAGANOR_VAULT_KEY_FILE", "LAGANOR_VAULT_PROTECTOR", "CREDENTIALS_DIRECTORY", "LAGANOR_HOME" })
        {
            info.Environment.Remove(name);
        }

        foreach (var (name, value) in environment)
        {
            info.Environment[name] = value;
        }

        return Process.Start(info) ?? throw new InvalidOperationException("The process did not start.");
    }
}

internal static class PlatformServices
{
    public static IDataDirectoryHardening Hardening()
        => new ServiceCollection().AddLaganorPlatform().BuildServiceProvider().GetRequiredService<IDataDirectoryHardening>();
}
