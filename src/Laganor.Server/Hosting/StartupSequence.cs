using System.Text.Json.Nodes;
using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Identity;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Persistence;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Identity;
using Laganor.Persistence.Initialization;
using Laganor.Platform.Hosting;
using Laganor.Server.Identity;
using Laganor.Server.Logging;
using Laganor.Server.Network;

namespace Laganor.Server.Hosting;

public sealed class SetupTokenConsole
{
    private readonly TextWriter? _writer;

    public SetupTokenConsole(TextWriter? writer)
    {
        _writer = writer;
    }

    public void Show(string token, string path)
    {
        if (_writer is null)
        {
            return;
        }

        _writer.WriteLine();
        _writer.WriteLine("Laganor is not set up yet. Complete the setup with this one-time setup token:");
        _writer.WriteLine();
        _writer.WriteLine("    " + token);
        _writer.WriteLine();
        _writer.WriteLine("The token is also stored in " + path + " (readable only by the service account) and can be shown again with 'laganor local setup-token'.");
        _writer.WriteLine();
        _writer.Flush();
    }
}

public sealed partial class StartupSequence : IHostedService
{
    private readonly BootstrapSettings _bootstrap;
    private readonly IServiceProvider _services;
    private readonly ServerState _state;
    private readonly LogPipeline _logs;
    private readonly TimeProvider _time;
    private readonly ILogger<StartupSequence> _logger;

    public StartupSequence(
        BootstrapSettings bootstrap,
        IServiceProvider services,
        ServerState state,
        LogPipeline logs,
        TimeProvider time,
        ILogger<StartupSequence> logger)
    {
        _bootstrap = bootstrap;
        _services = services;
        _state = state;
        _logs = logs;
        _time = time;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var runMode = _state.RunMode.ToString();
        LogStarting(ProductInfo.Version, runMode, _bootstrap.Paths.RootDirectory);

        await Stage(StartupStage.Bootstrap, () =>
        {
            _services.GetRequiredService<NetworkRuntime>().Current.Validate();
            return Task.CompletedTask;
        }).ConfigureAwait(false);

        await Stage(StartupStage.DataDirectory, () =>
        {
            PrepareDataDirectory();
            return Task.CompletedTask;
        }).ConfigureAwait(false);

        await Stage(StartupStage.Vault, () =>
        {
            OpenVault();
            return Task.CompletedTask;
        }).ConfigureAwait(false);

        await Stage(StartupStage.Database, () => InitializeDatabaseAsync(cancellationToken)).ConfigureAwait(false);

        await Stage(StartupStage.Keyring, () =>
        {
            CheckKeyring();
            return Task.CompletedTask;
        }).ConfigureAwait(false);

        await Stage(StartupStage.Identity, () => PrepareIdentityAsync(cancellationToken)).ConfigureAwait(false);

        await Stage(StartupStage.Tls, () =>
        {
            _services.GetRequiredService<CertificateProvider>().Initialize();
            return Task.CompletedTask;
        }).ConfigureAwait(false);

        await Stage(StartupStage.Listener, () => AnnounceNetworkAsync(cancellationToken)).ConfigureAwait(false);

        _state.MarkStarted(_time.GetUtcNow());
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static async Task Stage(StartupStage stage, Func<Task> step)
    {
        try
        {
            await step().ConfigureAwait(false);
        }
        catch (StartupException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var mapped = StartupException.From(ex);
            throw mapped.Stage == StartupStage.Unknown
                ? new StartupException(stage, ServerErrors.StartupFailed, $"Start-up failed at stage {stage}: {ex.GetType().Name}.", ex)
                : mapped;
        }
    }

    private void PrepareDataDirectory()
    {
        var layout = _services.GetRequiredService<DataDirectoryLayout>();
        var hardening = _services.GetRequiredService<IDataDirectoryHardening>();
        var paths = _bootstrap.Paths;
        layout.EnsureRoot();
        layout.EnsurePrivateDirectory();
        layout.RequireTrustedOwner();
        _services.GetRequiredService<ServerInstanceLock>().Acquire();
        _services.GetRequiredService<IStagingDirectoryPermissions>().Prepare(paths.StagingDirectory);
        if (!Directory.Exists(paths.LogsDirectory))
        {
            hardening.Apply(paths.LogsDirectory);
        }

        _logs.File.Activate(paths.LogsDirectory);
        var report = layout.Check();
        foreach (var finding in report.Private.Findings.Concat(report.Staging.Findings))
        {
            LogDirectoryFinding(finding.Code, finding.Arguments.GetValueOrDefault(HardeningFindings.PathArgument, ""));
        }
    }

    private void OpenVault()
    {
        var vault = _services.GetRequiredService<ISecretVault>();
        var status = vault.GetStatus();
        if (!status.Exists && status.ErrorCode is null)
        {
            status = vault.Initialize();
            LogVaultCreated(status.ConfiguredProtectorId);
        }

        if (status.ErrorCode is { } code)
        {
            throw new StartupException(StartupStage.Vault, code, $"The secret vault cannot be opened ({code}).");
        }

        LogVaultOpened(status.ProtectorId ?? status.ConfiguredProtectorId, status.SecretCount ?? 0);
    }

    private async Task InitializeDatabaseAsync(CancellationToken cancellationToken)
    {
        var result = await _services.GetRequiredService<IDatabaseInitializer>().InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (result.AppliedMigrations.Count > 0)
        {
            var applied = string.Join(", ", result.AppliedMigrations);
            LogMigrated(applied, result.SafetyCopyPath ?? "none");
        }
    }

    private void CheckKeyring()
    {
        var keys = _services.GetRequiredService<IKeyring>().List();
        _state.KeyringPresent = keys.Any(k => k.State == MasterKeyState.Active);
        if (!_state.KeyringPresent)
        {
            LogNoKeyring();
        }
    }

    private async Task PrepareIdentityAsync(CancellationToken cancellationToken)
    {
        var users = _services.GetRequiredService<IUserStore>();
        var tokens = _services.GetRequiredService<SetupTokenFile>();
        var setupRequired = !await users.AnyEnabledAdministratorAsync(cancellationToken).ConfigureAwait(false);
        _state.SetupRequired = setupRequired;
        _services.GetRequiredService<Api.SetupFinishedFlag>().Finished =
            (await _services.GetRequiredService<ISetupStateStore>().GetAsync(cancellationToken).ConfigureAwait(false)).Finished;
        if (!setupRequired)
        {
            tokens.Delete();
            return;
        }

        var token = tokens.ReadOrCreate();
        LogSetupRequired(tokens.FilePath);
        _services.GetRequiredService<SetupTokenConsole>().Show(token, tokens.FilePath);
    }

    private async Task AnnounceNetworkAsync(CancellationToken cancellationToken)
    {
        var network = _services.GetRequiredService<NetworkRuntime>().Current;
        var exposed = network.Listen.Where(l => !l.IsLoopback).Select(l => l.ToString()).ToList();
        var endpoints = string.Join(", ", network.Listen.Select(l => l.ToString()));
        var tlsMode = network.TlsMode.ToString();
        LogListening(endpoints, tlsMode);
        if (!ConsoleAddressFile.TryWrite(_bootstrap.Paths, NetworkService.UrlOf(network)))
        {
            LogConsoleAddressNotWritten(_bootstrap.Paths.ConsoleAddressPath);
        }

        if (exposed.Count == 0)
        {
            return;
        }

        var exposedList = string.Join(", ", exposed);
        LogExposed(exposedList, tlsMode, network.HasProxies);
        var detail = new JsonObject
        {
            ["listen"] = new JsonArray([.. exposed.Select(e => JsonValue.Create(e))]),
            ["tls"] = network.TlsMode.ToString().ToLowerInvariant(),
            ["trustedProxies"] = network.KnownProxies.Count + network.KnownNetworks.Count,
        };
        await _services.GetRequiredService<IAuditLog>().AppendAsync(
                new AuditEntry
                {
                    Action = AuditActions.NetworkExposed,
                    Actor = AuditActor.System,
                    Outcome = AuditOutcome.Success,
                    Detail = detail,
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Laganor {Version} starting ({RunMode}); data directory {Root}.")]
    private partial void LogStarting(string version, string runMode, string root);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Data directory check: {Code} on {Path}.")]
    private partial void LogDirectoryFinding(string code, string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "Created the secret vault with the {Protector} protector.")]
    private partial void LogVaultCreated(string protector);

    [LoggerMessage(Level = LogLevel.Information, Message = "Opened the secret vault ({Protector} protector, {Count} entries).")]
    private partial void LogVaultOpened(string protector, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied database migrations {Migrations}; safety copy {SafetyCopy}.")]
    private partial void LogMigrated(string migrations, string safetyCopy);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The backup keyring has no active key yet; encrypted backups cannot run until a key is created.")]
    private partial void LogNoKeyring();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Laganor is not set up: no administrator exists. Only the setup endpoints are available. The one-time setup token is in {Path}; show it with 'laganor local setup-token'.")]
    private partial void LogSetupRequired(string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "Listening on {Endpoints} (TLS mode {TlsMode}).")]
    private partial void LogListening(string endpoints, string tlsMode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not write the console address to {Path}; the Start menu shortcut may open an old address.")]
    private partial void LogConsoleAddressNotWritten(string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Laganor is reachable from the network on {Endpoints} (TLS mode {TlsMode}, trusted proxies configured {HasProxies}). Make sure this is intended.")]
    private partial void LogExposed(string endpoints, string tlsMode, bool hasProxies);
}
