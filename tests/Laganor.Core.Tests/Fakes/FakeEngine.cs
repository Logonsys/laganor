using System.Collections.Concurrent;
using Laganor.Core.Catalog;
using Laganor.Core.Chains;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Preflight;

namespace Laganor.Core.Tests.Fakes;

internal sealed class FakeEngine : IDatabaseEngine, IEngineCatalog, IEngineBackup, IEnginePreflight, IEngineProvisioner
{
    public const string ServerWritesId = "fake-server";
    public const string ServerWritesExtension = ".bak";
    public const string LogicalDumpId = "fake-dump";
    public const string LogicalDumpExtension = ".sql.gz";
    public const string ClusterArchiveExtension = ".tar";
    public const string GlobalsId = "fake-globals";
    public const string GlobalsExtension = ".globals.sql";
    public const long ReportedBytes = 4096;
    public const string ServerWritesContent = "BAK:";
    public const string LogicalDumpContent = "DUMP:";

    private FakeEngine(string id, EngineCapabilities capabilities)
    {
        Id = id;
        Capabilities = capabilities;
    }

    public string Id { get; }

    public EngineCapabilities Capabilities { get; }

    public IEngineCatalog Catalog => this;

    public IEngineBackup Backup => this;

    public IEnginePreflight Preflight => this;

    public IEngineProvisioner? Provisioner => Capabilities.SupportsProvisioning ? this : null;

    public IEngineChain? Chain { get; set; }

    public FakeRestore RestoreFake { get; } = new();

    public Laganor.Core.Restore.IEngineRestore? Restore => Capabilities.Restore is null ? null : RestoreFake;

    public FakeChain? Chains => Chain as FakeChain;

    public Func<BackupRequest, IReadOnlyDictionary<string, string>>? MetadataFor { get; set; }

    public List<DatabaseInfo> Databases { get; } = [];

    public ConnectionTestResult ConnectionResult { get; set; } = new(true, "1.0");

    public ConcurrentQueue<ServerProfile> Tested { get; } = new();

    public EngineEnvironment Environment { get; set; } = new() { ProductVersion = "1.0", LoginName = "backup" };

    public Exception? EnvironmentFailure { get; set; }

    public List<PreflightCheck> PreflightChecks { get; } = [];

    public EngineDescription? DescriptionOverride { get; set; }

    public EngineDescription Description => DescriptionOverride ?? new EngineDescription { DisplayName = Id };

    public bool ListsGlobals { get; set; }

    public bool ReportsCompressed { get; set; }

    public Exception? ListFailure { get; set; }

    public Func<CancellationToken, Task>? BeforeList { get; set; }

    public ConcurrentQueue<BackupRequest> Requests { get; } = new();

    public ConcurrentQueue<string> BackedUp { get; } = new();

    public ConcurrentQueue<string> Verified { get; } = new();

    public ConcurrentQueue<(string Path, string Database)> Restored { get; } = new();

    public ConcurrentQueue<BackupLoginRequest> Provisioned { get; } = new();

    public HashSet<string> FailBackupFor { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> FailVerifyFor { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Func<string, bool>? FailVerifyWhen { get; set; }

    public Exception? BackupFailure { get; set; }

    public Exception? VerifyFailure { get; set; }

    public Exception? RestoreFailure { get; set; }

    public Func<string, CancellationToken, Task>? OnBackup { get; set; }

    public Func<BackupArtifact, BackupArtifact>? ReportTakenAs { get; set; }

    public Exception? FailureAfterTaken { get; set; }

    public Func<BackupRequest, BackupArtifact?, BackupArtifact?>? Collect { get; set; }

    public ConcurrentQueue<BackupRequest> Collected { get; } = new();

    public ConcurrentQueue<string> Released { get; } = new();

    public Action<string, byte[]>? WriteToTarget { get; set; }

    public int UnsupportedCalls { get; private set; }

    public byte[]? Payload { get; set; }

    public Dictionary<string, string> ArtifactMetadata { get; } = new(StringComparer.Ordinal);

    public ConcurrentQueue<IReadOnlyDictionary<string, string>> VerifiedMetadata { get; } = new();

    public ConcurrentQueue<IReadOnlyDictionary<string, string>> RestoredMetadata { get; } = new();

    public static FakeEngine ServerWrites() => new(ServerWritesId, new EngineCapabilities
    {
        BackupMethods = [new BackupMethod(BackupKind.Full, BackupUnit.Database, ServerWritesExtension)],
        RequiresSharedStaging = true,
        SupportsNativeVerify = true,
        SupportsProvisioning = true,
    });

    public static FakeEngine LogicalDump() => new(LogicalDumpId, new EngineCapabilities
    {
        BackupMethods =
        [
            new BackupMethod(BackupKind.Full, BackupUnit.Database, LogicalDumpExtension),
            new BackupMethod(BackupKind.Full, BackupUnit.Instance, ClusterArchiveExtension),
        ],
    });

    public static FakeEngine Chained(bool verifies = false)
    {
        var chain = new FakeChain();
        return new FakeEngine(FakeChain.EngineId, new EngineCapabilities
        {
            BackupMethods =
            [
                new BackupMethod(BackupKind.Full, BackupUnit.Database, ServerWritesExtension),
                new BackupMethod(BackupKind.Differential, BackupUnit.Database, ServerWritesExtension),
                new BackupMethod(BackupKind.Log, BackupUnit.Database, ".trn"),
            ],
            SupportsCopyOnly = true,
            SupportsNativeVerify = verifies,
            SupportsDirectWrite = true,
            Eligibility = [new KindEligibility(BackupKind.Log, FakeChain.EngineId + ".eligible-log")],
        })
        {
            Chain = chain,
            MetadataFor = chain.Record,
        };
    }

    public static DatabaseInfo Simple(string name)
        => new(name, 1024, IsOnline: true, IsSystem: false)
        {
            Ineligible = new Dictionary<BackupKind, string> { [BackupKind.Log] = FakeChain.SimpleCode },
        };

    public static FakeEngine WithGlobals() => new(GlobalsId, new EngineCapabilities
    {
        BackupMethods =
        [
            new BackupMethod(BackupKind.Full, BackupUnit.Database, LogicalDumpExtension),
            new BackupMethod(BackupKind.Full, BackupUnit.Globals, GlobalsExtension),
        ],
        SupportsNativeVerify = true,
        SupportsDirectWrite = true,
        Restore = FakeRestore.Capabilities,
    })
    {
        ListsGlobals = true,
    };

    public static DatabaseInfo Globals(string name = ArtifactNames.GlobalsUnitName) => new(name, 0, IsOnline: true, IsSystem: false) { Unit = BackupUnit.Globals };

    public static FakeEngine ClusterOnly() => new("fake-cluster", new EngineCapabilities
    {
        BackupMethods = [new BackupMethod(BackupKind.Full, BackupUnit.Instance, ClusterArchiveExtension)],
    });

    public static DatabaseInfo User(string name) => new(name, 1024, IsOnline: true, IsSystem: false);

    public Task<ConnectionTestResult> TestConnectionAsync(
        ServerProfile server, TransientCredential? credential = null, CancellationToken cancellationToken = default)
    {
        Tested.Enqueue(server.Clone());
        return Task.FromResult(ConnectionResult);
    }

    public Task<EngineEnvironment> GetEnvironmentAsync(
        ServerProfile server, TransientCredential? credential = null, CancellationToken cancellationToken = default)
        => EnvironmentFailure is null ? Task.FromResult(Environment) : Task.FromException<EngineEnvironment>(EnvironmentFailure);

    public async Task<IReadOnlyList<DatabaseInfo>> ListDatabasesAsync(
        ServerProfile server, TransientCredential? credential = null, CancellationToken cancellationToken = default)
    {
        if (BeforeList is not null)
        {
            await BeforeList(cancellationToken);
        }

        if (ListFailure is not null)
        {
            throw ListFailure;
        }

        return ListsGlobals ? [.. Databases, Globals()] : [.. Databases];
    }

    public async Task<BackupArtifact> BackupAsync(
        BackupRequest request, IProgress<int>? percent = null, CancellationToken cancellationToken = default)
    {
        Requests.Enqueue(request);
        if (OnBackup is not null)
        {
            await OnBackup(request.Database, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (FailBackupFor.Contains(request.Database))
        {
            throw BackupFailure ?? new InvalidOperationException($"backup of {request.Database} failed");
        }

        percent?.Report(50);
        request.BytesWritten?.Report(ReportedBytes);
        percent?.Report(100);
        if (request.Direct is { } direct)
        {
            WriteToTarget!(direct.Key, System.Text.Encoding.UTF8.GetBytes(LogicalDumpContent + request.Database));
        }
        else if (Payload is not null)
        {
            await File.WriteAllBytesAsync(request.AgentPath, Payload, cancellationToken);
        }
        else
        {
            var content = (Capabilities.RequiresSharedStaging ? ServerWritesContent : LogicalDumpContent) + request.Database;
            await File.WriteAllTextAsync(request.AgentPath, content, cancellationToken);
        }
        BackedUp.Enqueue(request.Database);
        var metadata = new Dictionary<string, string>(ArtifactMetadata, StringComparer.Ordinal);
        foreach (var (key, value) in MetadataFor?.Invoke(request) ?? new Dictionary<string, string>())
        {
            metadata[key] = value;
        }

        var artifact = new BackupArtifact(request.AgentPath)
        {
            Metadata = metadata,
            CopyOnly = Capabilities.SupportsCopyOnly && request.Method.Kind == BackupKind.Full ? request.CopyOnly ?? false : null,
            Compressed = ReportsCompressed,
        };
        if (request.Method.Kind == BackupKind.Log)
        {
            if (request.Taken is { } taken && Chain is not null)
            {
                await taken(ReportTakenAs?.Invoke(artifact) ?? artifact);
            }

            if (FailureAfterTaken is not null)
            {
                throw FailureAfterTaken;
            }
        }

        return artifact;
    }

    public Task<BackupArtifact?> CollectAsync(BackupRequest request, BackupArtifact? known, CancellationToken cancellationToken = default)
    {
        Collected.Enqueue(request);
        return Task.FromResult(Collect?.Invoke(request, known));
    }

    public Task ReleaseAsync(StagedArtifact artifact, CancellationToken cancellationToken = default)
    {
        Released.Enqueue(artifact.Path);
        return Task.CompletedTask;
    }

    public Task VerifyAsync(StagedArtifact artifact, CancellationToken cancellationToken = default)
    {
        if (!Capabilities.SupportsNativeVerify)
        {
            UnsupportedCalls++;
            throw new InvalidOperationException("this engine cannot verify");
        }

        if (VerifyFailure is not null)
        {
            throw VerifyFailure;
        }

        if (FailVerifyWhen?.Invoke(artifact.Path) == true || FailVerifyFor.Any(db => Path.GetFileName(artifact.Path).StartsWith(db + "_", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("verify failed");
        }

        Verified.Enqueue(artifact.Path);
        VerifiedMetadata.Enqueue(artifact.Metadata);
        return Task.CompletedTask;
    }

    public Task RestoreAsNewDatabaseAsync(
        StagedArtifact artifact, string newDatabaseName, IProgress<int>? percent = null, CancellationToken cancellationToken = default)
    {
        if (RestoreFailure is not null)
        {
            throw RestoreFailure;
        }

        percent?.Report(100);
        Restored.Enqueue((artifact.Path, newDatabaseName));
        RestoredMetadata.Enqueue(artifact.Metadata);
        return Task.CompletedTask;
    }

    public Task<PreflightReport> RunAsync(
        ServerProfile server, IProgress<PreflightCheck>? progress = null, CancellationToken cancellationToken = default)
    {
        var run = new PreflightReportBuilder(progress);
        run.Add(PreflightCheckKinds.Connection, CheckStatus.Ok, PreflightFindings.Connected);
        foreach (var check in PreflightChecks)
        {
            run.Add(check.Kind, check.Status, check.Finding, check.Arguments, check.Detail, check.Permanent);
        }

        return Task.FromResult(run.Build(null));
    }

    public Task<ProvisionResult> EnsureBackupLoginAsync(
        ServerProfile adminConnection,
        TransientCredential adminCredential,
        BackupLoginRequest request,
        IReadOnlyCollection<string> databases,
        CancellationToken cancellationToken = default)
    {
        if (!Capabilities.SupportsProvisioning)
        {
            UnsupportedCalls++;
            throw new InvalidOperationException("this engine cannot provision");
        }

        Provisioned.Enqueue(request);
        return Task.FromResult(new ProvisionResult(true, [.. databases], []));
    }
}
