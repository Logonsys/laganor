using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Persistence.Initialization;
using Laganor.Server.Hosting;
using Laganor.Server.Network;
using Laganor.Server.Scheduling;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Api;

public sealed class SystemInfoReader
{
    private readonly ServerState _state;
    private readonly BootstrapSettings _bootstrap;
    private readonly DataDirectoryLayout _layout;
    private readonly IDatabaseInitializer _database;
    private readonly ISecretVault _vault;
    private readonly IKeyring _keyring;
    private readonly CertificateProvider _certificates;
    private readonly NetworkRuntime _runtime;
    private readonly JobScheduler _synchronizer;
    private readonly RunSlots _slots;
    private readonly BackupRunTracker _tracker;
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly TimeProvider _time;

    public SystemInfoReader(
        ServerState state,
        BootstrapSettings bootstrap,
        DataDirectoryLayout layout,
        IDatabaseInitializer database,
        ISecretVault vault,
        IKeyring keyring,
        CertificateProvider certificates,
        NetworkRuntime runtime,
        JobScheduler synchronizer,
        RunSlots slots,
        BackupRunTracker tracker,
        IOptionsMonitor<LaganorOptions> options,
        TimeProvider time)
    {
        _state = state;
        _bootstrap = bootstrap;
        _layout = layout;
        _database = database;
        _vault = vault;
        _keyring = keyring;
        _certificates = certificates;
        _runtime = runtime;
        _synchronizer = synchronizer;
        _slots = slots;
        _tracker = tracker;
        _options = options;
        _time = time;
    }

    public async Task<SystemInfoDto> ReadAsync(CancellationToken cancellationToken)
    {
        var directories = _layout.Check();
        var databaseStatus = await _database.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        var vaultStatus = _vault.GetStatus();
        var keys = vaultStatus.ErrorCode is null ? _keyring.List() : [];
        var active = keys.FirstOrDefault(k => k.State == MasterKeyState.Active);
        var jobs = await _synchronizer.DescribeAsync(cancellationToken).ConfigureAwait(false);
        var schedule = _options.CurrentValue.Schedule;
        var network = _runtime.Current;
        var now = _time.GetUtcNow();

        var info = new SystemInfoDto(
            ProductInfo.Name,
            ProductInfo.Version,
            Environment.MachineName,
            AppPaths.CurrentOperatingSystem().ToString().ToLowerInvariant(),
            _state.StartedUtc,
            _state.StartedUtc is { } started ? (long)Math.Max(0, (now - started).TotalSeconds) : 0,
            _state.RunMode.ToString(),
            _state.SetupRequired,
            new DataDirectoryInfoDto(
                _bootstrap.Paths.RootDirectory,
                SystemEndpoints.FreeBytes(_bootstrap.Paths.RootDirectory),
                new DirectoryCheckDto(directories.Private.Path, directories.Private.IsHardened, [.. directories.Private.Findings.Select(f => f.Code)]),
                new DirectoryCheckDto(directories.Staging.Path, directories.Staging.Findings.Count == 0, [.. directories.Staging.Findings.Select(f => f.Code)])),
            new DatabaseInfoDto(
                databaseStatus.Exists,
                databaseStatus.IsCurrent,
                databaseStatus.AppliedMigrations.Count,
                databaseStatus.PendingMigrations.Count,
                databaseStatus.AppliedMigrations.Count > 0 ? databaseStatus.AppliedMigrations[^1] : null),
            new VaultInfoDto(vaultStatus.Exists, vaultStatus.ProtectorId ?? vaultStatus.ConfiguredProtectorId, vaultStatus.FormatVersion, vaultStatus.SecretCount, vaultStatus.ErrorCode),
            new KeyringInfoDto(active is not null, active?.Id.ToString(), keys.Count),
            new NetworkInfoDto(
                [.. network.Listen.Select(l => l.ToString())],
                !network.AllLoopback,
                network.TlsMode switch { TlsMode.SelfSigned => "self-signed", TlsMode.Provided => "provided", _ => "none" },
                network.KnownProxies.Count + network.KnownNetworks.Count,
                _certificates.Info is { } tls
                    ? new TlsInfoDto(tls.Source, tls.Subject, tls.FingerprintSha256, tls.NotBeforeUtc, tls.NotAfterUtc, tls.Names)
                    : null),
            new SchedulerInfoDto(
                _tracker.IsStopping ? "shutdown" : _synchronizer.IsRunning ? "running" : "not-started",
                schedule.Enabled,
                schedule.TimeZone,
                _tracker.RunningServers,
                jobs)
            {
                MaxConcurrentRuns = schedule.MaxConcurrentRuns,
                MaxConcurrentRunsPerSource = schedule.MaxConcurrentRunsPerSource,
                RunningRuns = _slots.Running,
                WaitingRuns = _slots.Waiting,
            });
        return info;
    }
}
