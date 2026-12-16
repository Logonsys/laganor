using System.Text;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Secrets;
using Laganor.Core.Staging;
using Microsoft.Extensions.Options;

namespace Laganor.Engines.SqlServer.Tests;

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

internal sealed class FakeCatalog : ISqlServerCatalog
{
    public ConnectionTestResult Connection { get; set; } = new(true, "16.0", "Developer Edition (64-bit)");

    public SqlServerEnvironment Environment { get; set; } = new()
    {
        MachineName = "sql01",
        Edition = "Developer Edition (64-bit)",
        EngineEdition = 3,
        ProductVersion = "16.0.4000.1",
        LoginName = "backup",
        MayVerifyBackups = true,
    };

    public List<DatabaseInfo> Databases { get; } = [];

    public HashSet<string> Denied { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static DatabaseInfo Online(string name, long sizeBytes) => new(name, sizeBytes, IsOnline: true, IsSystem: false, State: "ONLINE");

    public Task<ConnectionTestResult> TestConnectionAsync(
        ServerProfile server, TransientCredential? credential = null, CancellationToken cancellationToken = default)
        => Task.FromResult(Connection);

    public Task<EngineEnvironment> GetEnvironmentAsync(
        ServerProfile server, TransientCredential? credential = null, CancellationToken cancellationToken = default)
        => Task.FromResult(Environment.ToEngineEnvironment());

    public Task<SqlServerEnvironment> GetSqlServerEnvironmentAsync(
        ServerProfile server, TransientCredential? credential = null, CancellationToken cancellationToken = default)
        => Task.FromResult(Environment);

    public Task<IReadOnlyList<DatabaseBackupAccess>> GetBackupAccessAsync(
        ServerProfile server, IReadOnlyCollection<string> databases, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<DatabaseBackupAccess>>([.. databases.Select(d => new DatabaseBackupAccess(d, !Denied.Contains(d)))]);

    public Task<IReadOnlyList<DatabaseInfo>> ListDatabasesAsync(
        ServerProfile server, TransientCredential? credential = null, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<DatabaseInfo>>(Databases);
}

internal sealed class FakeBackupService : ISqlServerBackup
{
    public bool WriteProbeFile { get; set; } = true;

    public List<(string Database, string Path, StagingPathMap Staging)> Probes { get; } = [];

    public Exception? ProbeFailure { get; set; }

    public Task<BackupArtifact> BackupAsync(
        BackupRequest request, IProgress<int>? percent = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public async Task<bool> ProbeBackupAsync(
        ServerProfile server,
        StagingPathMap staging,
        string database,
        string agentPath,
        bool compression,
        CancellationToken cancellationToken = default)
    {
        Probes.Add((database, agentPath, staging));
        if (ProbeFailure is not null)
        {
            throw ProbeFailure;
        }

        if (WriteProbeFile)
        {
            await File.WriteAllTextAsync(agentPath, "probe", cancellationToken);
        }

        return compression;
    }

    public Task VerifyAsync(StagedArtifact artifact, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task RestoreAsNewDatabaseAsync(
        StagedArtifact artifact, string newDatabaseName, IProgress<int>? percent = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
}

internal sealed class FixedHostIdentity(params string[] localNames) : Core.Platform.IHostIdentity
{
    public bool IsThisMachine(string hostName) => localNames.Contains(hostName, StringComparer.OrdinalIgnoreCase);
}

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
