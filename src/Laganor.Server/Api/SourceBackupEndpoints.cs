using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Engines;
using Laganor.Core.Preflight;
using Laganor.Core.Retention;
using Laganor.Core.Scheduling;
using Laganor.Core.Secrets;
using Laganor.Core.Storage;
using Laganor.Persistence;
using Laganor.Persistence.Catalog;
using Laganor.Persistence.History;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Targets;
using Laganor.Server.Identity;
using Laganor.Server.Operations;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Api;

public static class SourceCodes
{
    public const string StorageTargetUnknown = "source.storage-target-unknown";
    public const string CheckNotAcknowledgeable = "source.check-not-acknowledgeable";

    public static IReadOnlyList<string> All { get; } = [CheckNotAcknowledgeable];
}

public sealed record ProtectionTargetDto(string Id, string Name, string Kind, bool Enabled, bool Usable, ReasonDto? Problem);

public sealed record ProtectionRunDto(long Id, RunOutcome Outcome, DateTimeOffset StartedUtc, DateTimeOffset? FinishedUtc, string? StartedBy, ReasonDto? Reason);

public sealed record ChecksSummaryDto(DateTimeOffset RunUtc, string StartedBy, int Total, int Passed, int Errors, int Warnings, int Unacknowledged);

public sealed record UnitRestorePointDto(string Unit, string UnitKind, DateTimeOffset LatestUtc, string LatestArtifactId, long PlaintextSize, int RestorePoints);

public sealed record RestorePointDto(string ArtifactId, string Unit, string BackupKind, DateTimeOffset StartedUtc);

public sealed record SourceProtectionDto(
    DateTimeOffset GeneratedUtc,
    bool Enabled,
    bool AllTargets,
    IReadOnlyList<ProtectionTargetDto> Targets,
    bool EncryptionEnabled,
    string? ActiveKeyId,
    DateTimeOffset? LatestRestorePointUtc,
    DateTimeOffset? EarliestRestorePointUtc,
    int RestorePoints,
    long PlaintextBytes,
    long StoredBytes,
    ProtectionRunDto? LastRun,
    ProtectionRunDto? LastSuccess,
    string? RunningOperationId,
    ChecksSummaryDto? Checks,
    IReadOnlyList<UnitRestorePointDto> Units,
    IReadOnlyList<RestorePointDto> Recent);

public sealed record RetentionReasonDto(RetentionRule Rule, DateTimeOffset? UntilUtc);

public sealed record RetentionStandingDto(IReadOnlyList<RetentionReasonDto> Rules, bool Newest, bool Expired, DateTimeOffset? ExpiresUtc);

public sealed record BackupCopyDto(
    string TargetId,
    string? TargetName,
    CopyState? State,
    long CiphertextSize,
    DateTimeOffset? CommittedUtc,
    DateTimeOffset? LockedUntilUtc,
    int Attempts,
    ReasonDto? Reason,
    RetentionStandingDto? Retention);

public sealed record BackupItemDto(
    string Unit,
    string UnitKind,
    string BackupKind,
    BackupStatus? Status,
    BackupPhase? FailedPhase,
    ReasonDto? Reason,
    long? DurationMilliseconds,
    string? ArtifactId,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? FinishedUtc,
    long? PlaintextSize,
    string? PlaintextSha256,
    bool Encrypted,
    string? KeyId,
    IReadOnlyList<BackupCopyDto> Copies);

public sealed record BackupGroupDto(
    long? RunId,
    RunOutcome? Outcome,
    RunTrigger? Trigger,
    string? StartedBy,
    DateTimeOffset StartedUtc,
    DateTimeOffset? FinishedUtc,
    ReasonDto? Failure,
    ReasonDto? RetentionError,
    IReadOnlyList<BackupItemDto> Items);

public sealed record SourceChecksDto(
    DateTimeOffset? RunUtc,
    string? StartedBy,
    ChecksSummaryDto? Summary,
    PreflightResultDto? Result,
    IReadOnlyList<CheckAcknowledgementDto> Acknowledgements);

public sealed class SourceAcknowledgementRequest
{
    public string? Kind { get; set; }

    public string? Finding { get; set; }
}

public static class SourceBackupEndpoints
{
    public const int RecentDays = 7;

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var sources = api.MapGroup("/sources");
        sources.MapGet("/{id}/protection", ProtectionAsync).RequireAuthorization(Policies.Read).Returns<SourceProtectionDto>("GetSourceProtection");
        sources.MapGet("/{id}/backups", BackupsAsync).RequireAuthorization(Policies.Read).Returns<PageDto<BackupGroupDto>>("ListSourceBackups");
        sources.MapGet("/{id}/runs/{runId:long}", RunAsync).RequireAuthorization(Policies.Read).Returns<BackupGroupDto>("GetSourceRun");
        sources.MapGet("/{id}/checks", ChecksAsync).RequireAuthorization(Policies.Read).Returns<SourceChecksDto>("GetSourceChecks");
        sources.MapPost("/{id}/checks/acknowledgements", AcknowledgeAsync).RequireAuthorization(Policies.Administer).Returns<SourceChecksDto>("AcknowledgeSourceCheck");
    }

    private static async Task<IResult> ProtectionAsync(HttpContext context, string id, SourceBackupServices services)
    {
        var ct = context.RequestAborted;
        var stored = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        var profile = stored.Profile;
        var now = services.Time.GetUtcNow();
        var selection = await StorageTargetSelector.SelectAsync(profile, services.Targets, services.Providers, ct).ConfigureAwait(false);
        var all = await services.Targets.ListStoredAsync(ct).ConfigureAwait(false);
        var names = all.ToDictionary(t => t.Target.Id, t => t.Target, StringComparer.Ordinal);
        var targets = new List<ProtectionTargetDto>();
        foreach (var usable in selection.Usable)
        {
            targets.Add(new ProtectionTargetDto(usable.Id, usable.DisplayName, usable.Kind, usable.Enabled, true, null));
        }

        foreach (var skipped in selection.Skipped)
        {
            var known = names.GetValueOrDefault(skipped.TargetId);
            targets.Add(new ProtectionTargetDto(skipped.TargetId, known?.DisplayName ?? skipped.TargetId, known?.Kind ?? "", known?.Enabled ?? false, false, ReasonDto.Of(skipped.Code)));
        }

        var committed = await services.Catalog.ListAsync(new CatalogQuery { SourceId = id, States = [CopyState.Committed] }, ct).ConfigureAwait(false);
        var artifacts = committed.GroupBy(e => e.Artifact.ArtifactId, StringComparer.Ordinal).Select(g => g.First().Artifact).ToList();
        var since = now.AddDays(-RecentDays);
        var units = artifacts
            .GroupBy(a => ArtifactNames.UnitKey(a), StringComparer.Ordinal)
            .Select(g =>
            {
                var latest = g.OrderByDescending(a => a.StartedUtc).ThenByDescending(a => a.ArtifactId, StringComparer.Ordinal).First();
                return new UnitRestorePointDto(latest.Unit, latest.UnitKind, latest.StartedUtc, latest.ArtifactId, latest.PlaintextSize, g.Count());
            })
            .OrderBy(u => u.UnitKind == ArtifactNames.GlobalsUnit ? 0 : 1)
            .ThenBy(u => u.Unit, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var recent = artifacts
            .Where(a => a.StartedUtc >= since)
            .OrderBy(a => a.StartedUtc)
            .Select(a => new RestorePointDto(a.ArtifactId, a.Unit, a.BackupKind, a.StartedUtc))
            .ToList();

        var last = await LatestAsync(services.History, id, null, ct).ConfigureAwait(false);
        var success = await LatestAsync(services.History, id, [RunOutcome.Succeeded, RunOutcome.CompletedWithErrors], ct).ConfigureAwait(false);
        var checks = await services.CheckRuns.GetAsync(id, ct).ConfigureAwait(false);
        var acknowledged = await services.Acknowledgements.ListAsync(id, ct).ConfigureAwait(false);
        var running = services.Operations.List()
            .FirstOrDefault(o => o.Kind == OperationKind.Backup && !o.IsFinished && string.Equals(o.Scope.SourceId, id, StringComparison.Ordinal));
        var options = services.Options.CurrentValue;
        return TypedResults.Ok(new SourceProtectionDto(
            now,
            profile.Enabled,
            profile.StorageTargets.Count == 0,
            targets,
            options.Encryption.Enabled,
            ActiveKey(services),
            artifacts.Count == 0 ? null : artifacts.Max(a => a.StartedUtc),
            artifacts.Count == 0 ? null : artifacts.Min(a => a.StartedUtc),
            artifacts.Count,
            artifacts.Sum(a => a.PlaintextSize),
            committed.Sum(e => e.Copy.CiphertextSize),
            Run(last),
            Run(success),
            running?.Id,
            checks is null ? null : Summary(checks, acknowledged),
            units,
            recent));
    }

    private static async Task<IResult> BackupsAsync(HttpContext context, string id, int? offset, int? limit, SourceBackupServices services)
    {
        var ct = context.RequestAborted;
        var (o, l) = EndpointSupport.Paging(offset, limit);
        _ = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        var runs = await services.History.ListKeysAsync(id, ct).ConfigureAwait(false);
        var referenced = runs.SelectMany(r => r.ArtifactIds).ToHashSet(StringComparer.Ordinal);
        var orphans = (await services.Reader.ListArtifactKeysAsync(id, ct).ConfigureAwait(false))
            .Where(a => a.EverStored && !referenced.Contains(a.ArtifactId))
            .ToList();
        var keys = runs.Select(r => (Started: r.StartedUtc, RunId: (long?)r.Id, ArtifactId: (string?)null))
            .Concat(orphans.Select(a => (Started: a.StartedUtc, RunId: (long?)null, ArtifactId: (string?)a.ArtifactId)))
            .OrderByDescending(k => k.Started)
            .ThenByDescending(k => k.RunId ?? long.MinValue)
            .ThenByDescending(k => k.ArtifactId, StringComparer.Ordinal)
            .ToList();
        var page = keys.Skip(o).Take(l).ToList();
        var groups = await BuildGroupsAsync(
                id,
                [.. page.Where(k => k.RunId is not null).Select(k => k.RunId!.Value)],
                [.. page.Where(k => k.ArtifactId is not null).Select(k => k.ArtifactId!)],
                services,
                ct)
            .ConfigureAwait(false);
        var items = page
            .Select(k => groups.FirstOrDefault(g => k.RunId is { } runId ? g.RunId == runId : g.RunId is null && g.Items.Any(i => i.ArtifactId == k.ArtifactId)))
            .OfType<BackupGroupDto>()
            .ToList();
        return TypedResults.Ok(new PageDto<BackupGroupDto>(items, o, l, keys.Count));
    }

    private static async Task<IResult> RunAsync(HttpContext context, string id, long runId, SourceBackupServices services)
    {
        var ct = context.RequestAborted;
        _ = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        var groups = await BuildGroupsAsync(id, [runId], [], services, ct).ConfigureAwait(false);
        return TypedResults.Ok(groups.FirstOrDefault(g => g.RunId == runId) ?? throw EndpointSupport.NotFound());
    }

    private static async Task<IResult> ChecksAsync(HttpContext context, string id, SourceBackupServices services)
    {
        var ct = context.RequestAborted;
        var stored = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        return TypedResults.Ok(await ChecksDtoAsync(stored.Profile, services, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> AcknowledgeAsync(HttpContext context, string id, SourceAcknowledgementRequest? body, SourceBackupServices services, AuditWriter audit)
    {
        var ct = context.RequestAborted;
        var request = EndpointSupport.Require(body);
        if (string.IsNullOrWhiteSpace(request.Kind))
        {
            throw ApiException.Validation("kind", ValidationCodes.Required);
        }

        if (string.IsNullOrWhiteSpace(request.Finding))
        {
            throw ApiException.Validation("finding", ValidationCodes.Required);
        }

        var stored = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        var run = await services.CheckRuns.GetAsync(id, ct).ConfigureAwait(false);
        var check = run?.Checks.FirstOrDefault(c => c.Kind == request.Kind && c.Finding == request.Finding);
        if (check is null || check.Permanent || check.Status is not (CheckStatus.Warning or CheckStatus.Skipped))
        {
            await EndpointSupport.AuditAsync(
                    context,
                    audit,
                    "source.check-acknowledged",
                    SourceEndpoints.TargetType,
                    id,
                    new JsonObject { ["kind"] = request.Kind, ["finding"] = request.Finding, ["error"] = SourceCodes.CheckNotAcknowledgeable },
                    Laganor.Persistence.Audit.AuditOutcome.Failure)
                .ConfigureAwait(false);
            throw new ApiException(StatusCodes.Status409Conflict, SourceCodes.CheckNotAcknowledgeable);
        }

        await services.Acknowledgements.AddAsync(id, [new CheckAcknowledgement(check.Kind, check.Finding)], context.User.Actor().Name, services.Time.GetUtcNow(), ct)
            .ConfigureAwait(false);
        await EndpointSupport.AuditAsync(
                context,
                audit,
                "source.check-acknowledged",
                SourceEndpoints.TargetType,
                id,
                new JsonObject
                {
                    ["kind"] = check.Kind,
                    ["finding"] = check.Finding,
                    ["status"] = JsonNamingPolicy.KebabCaseLower.ConvertName(check.Status.ToString()),
                })
            .ConfigureAwait(false);
        return TypedResults.Ok(await ChecksDtoAsync(stored.Profile, services, ct).ConfigureAwait(false));
    }

    private static async Task<SourceChecksDto> ChecksDtoAsync(ServerProfile profile, SourceBackupServices services, CancellationToken cancellationToken)
    {
        var run = await services.CheckRuns.GetAsync(profile.Id, cancellationToken).ConfigureAwait(false);
        var acknowledged = await services.Acknowledgements.ListAsync(profile.Id, cancellationToken).ConfigureAwait(false);
        var acknowledgements = acknowledged.Select(a => new CheckAcknowledgementDto(a.Kind, a.Finding, a.AcknowledgedBy, a.AcknowledgedUtc)).ToList();
        if (run is null)
        {
            return new SourceChecksDto(null, null, null, null, acknowledgements);
        }

        var engineName = services.Engines.TryResolve(profile.Engine, out var engine) ? engine.Description.DisplayName : profile.Engine;
        var result = new PreflightResultDto(
            run.Errors == 0,
            run.Errors,
            run.Warnings,
            [.. run.Checks.Select(c => SourceEndpoints.CheckDto(c, profile.Engine, engineName))]);
        return new SourceChecksDto(run.RunUtc, run.StartedBy, Summary(run, acknowledged), result, acknowledgements);
    }

    private static ChecksSummaryDto Summary(StoredSourceCheckRun run, IReadOnlyList<StoredCheckAcknowledgement> acknowledged)
    {
        var unacknowledged = run.Checks.Count(c => c.Status is CheckStatus.Warning or CheckStatus.Skipped
                                                    && !acknowledged.Any(a => a.Kind == c.Kind && a.Finding == c.Finding));
        return new ChecksSummaryDto(run.RunUtc, run.StartedBy, run.Checks.Count, run.Checks.Count(c => c.Status == CheckStatus.Ok), run.Errors, run.Warnings, unacknowledged);
    }

    private static string? ActiveKey(SourceBackupServices services)
    {
        try
        {
            if (services.Vault.GetStatus().ErrorCode is not null)
            {
                return null;
            }

            return services.Keyring.List().FirstOrDefault(k => k.State == MasterKeyState.Active)?.Id.ToString();
        }
        catch (Exception ex) when (ex is KeyringException or SecretVaultException or InvalidOperationException)
        {
            return null;
        }
    }

    private static ProtectionRunDto? Run(RunHistoryEntry? entry)
        => entry is null
            ? null
            : new ProtectionRunDto(
                entry.Id,
                entry.Outcome,
                entry.Report.StartedUtc,
                entry.Report.FinishedUtc,
                entry.Report.StartedBy,
                ReasonDto.Of(RunDto.FirstErrorCode(entry.Report), null, entry.Report.EngineId));

    private static async Task<RunHistoryEntry?> LatestAsync(IRunHistoryStore history, string sourceId, IReadOnlyCollection<RunOutcome>? outcomes, CancellationToken cancellationToken)
    {
        var page = await history.QueryAsync(new RunHistoryQuery { ServerId = sourceId, Outcomes = outcomes, Limit = 1 }, cancellationToken).ConfigureAwait(false);
        return page.Items.Count > 0 ? page.Items[0] : null;
    }

    private static async Task<IReadOnlyList<BackupGroupDto>> BuildGroupsAsync(
        string sourceId,
        IReadOnlyList<long> runIds,
        IReadOnlyList<string> orphanIds,
        SourceBackupServices services,
        CancellationToken cancellationToken)
    {
        var runs = (await services.History.GetManyAsync(runIds, cancellationToken).ConfigureAwait(false))
            .Where(r => string.Equals(r.Report.ServerId, sourceId, StringComparison.Ordinal))
            .ToList();
        var artifactIds = runs.SelectMany(r => r.Report.Results).Select(r => r.ArtifactId).OfType<string>().Concat(orphanIds).ToList();
        var artifacts = (await services.Reader.GetManyAsync(artifactIds, cancellationToken).ConfigureAwait(false))
            .ToDictionary(a => a.Artifact.ArtifactId, StringComparer.Ordinal);
        var retention = await RetentionContextAsync(sourceId, services, cancellationToken).ConfigureAwait(false);

        var groups = new List<BackupGroupDto>();
        foreach (var entry in runs)
        {
            var report = entry.Report;
            var items = report.Results.Select(result => Item(result, result.ArtifactId is { } a ? artifacts.GetValueOrDefault(a) : null, report.EngineId, retention)).ToList();
            groups.Add(new BackupGroupDto(
                entry.Id,
                entry.Outcome,
                report.Trigger,
                report.StartedBy,
                report.StartedUtc,
                report.FinishedUtc,
                ReasonDto.Of(RunDto.FailureCode(report.Failure), report.FailureDetail, report.EngineId),
                ReasonDto.Of(report.RetentionErrorCode, null, report.EngineId),
                items));
        }

        foreach (var orphan in orphanIds)
        {
            if (artifacts.GetValueOrDefault(orphan) is not { } artifact)
            {
                continue;
            }

            groups.Add(new BackupGroupDto(
                null,
                null,
                null,
                null,
                artifact.Artifact.StartedUtc,
                artifact.Artifact.FinishedUtc,
                null,
                null,
                [Item(null, artifact, artifact.Artifact.EngineId, retention)]));
        }

        return groups;
    }

    private static BackupItemDto Item(BackupResult? result, ArtifactWithCopies? artifact, string engineId, RetentionStandings retention)
    {
        var catalogCopies = artifact?.Copies ?? [];
        var runCopies = result?.Copies ?? [];
        var targetIds = catalogCopies.Select(c => c.TargetId).Concat(runCopies.Select(c => c.TargetId)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var copies = new List<BackupCopyDto>();
        foreach (var targetId in targetIds)
        {
            var catalogCopy = catalogCopies.FirstOrDefault(c => c.TargetId == targetId);
            var runCopy = runCopies.FirstOrDefault(c => c.TargetId == targetId);
            var errorCode = catalogCopy?.State is CopyState.Failed or CopyState.Missing ? catalogCopy.ErrorCode ?? runCopy?.ErrorCode : runCopy?.ErrorCode;
            var showError = catalogCopy?.State is null or CopyState.Failed or CopyState.Missing;
            copies.Add(new BackupCopyDto(
                targetId,
                retention.TargetName(targetId),
                catalogCopy?.State,
                catalogCopy?.CiphertextSize ?? runCopy?.CiphertextSize ?? 0,
                catalogCopy?.CommittedUtc,
                catalogCopy?.RetainUntilUtc is { } until && until > retention.Now ? until : null,
                runCopy?.Attempts ?? 0,
                showError ? ReasonDto.Of(errorCode, runCopy?.ErrorDetail, engineId) : null,
                catalogCopy is { State: CopyState.Committed } && artifact is not null ? retention.Standing(artifact.Artifact, catalogCopy) : null));
        }

        var a = artifact?.Artifact;
        return new BackupItemDto(
            result?.Database ?? a!.Unit,
            a?.UnitKind ?? ArtifactNames.DatabaseUnit,
            a?.BackupKind ?? ArtifactNames.FullBackup,
            result?.Status,
            result?.FailedPhase,
            ReasonDto.Of(result?.ErrorCode, result?.ErrorDetail, engineId),
            result is null ? null : (long)result.Duration.TotalMilliseconds,
            a?.ArtifactId ?? result?.ArtifactId,
            a?.StartedUtc,
            a?.FinishedUtc,
            a?.PlaintextSize ?? (result is { SizeBytes: > 0 } ? result.SizeBytes : null),
            a?.PlaintextSha256,
            a?.Encrypted ?? false,
            a?.KeyId,
            copies);
    }

    private static Task<RetentionStandings> RetentionContextAsync(string sourceId, SourceBackupServices services, CancellationToken cancellationToken)
        => RetentionStandings.CreateAsync(sourceId, services.Catalog, services.Targets, services.Engines, services.Options.CurrentValue, services.Time.GetUtcNow(), cancellationToken);
}

public sealed class SourceBackupServices
{
    public SourceBackupServices(
        IServerProfileRepository profiles,
        IStorageTargetRepository targets,
        IStorageProviderRegistry providers,
        IRunHistoryStore history,
        IBackupCatalog catalog,
        ICatalogReader reader,
        ISourceCheckRunStore checkRuns,
        ICheckAcknowledgementStore acknowledgements,
        IDatabaseEngineRegistry engines,
        IKeyring keyring,
        ISecretVault vault,
        OperationManager operations,
        IOptionsMonitor<LaganorOptions> options,
        TimeProvider time)
    {
        Profiles = profiles;
        Targets = targets;
        Providers = providers;
        History = history;
        Catalog = catalog;
        Reader = reader;
        CheckRuns = checkRuns;
        Acknowledgements = acknowledgements;
        Engines = engines;
        Keyring = keyring;
        Vault = vault;
        Operations = operations;
        Options = options;
        Time = time;
    }

    public IServerProfileRepository Profiles { get; }

    public IStorageTargetRepository Targets { get; }

    public IStorageProviderRegistry Providers { get; }

    public IRunHistoryStore History { get; }

    public IBackupCatalog Catalog { get; }

    public ICatalogReader Reader { get; }

    public ISourceCheckRunStore CheckRuns { get; }

    public ICheckAcknowledgementStore Acknowledgements { get; }

    public IDatabaseEngineRegistry Engines { get; }

    public IKeyring Keyring { get; }

    public ISecretVault Vault { get; }

    public OperationManager Operations { get; }

    public IOptionsMonitor<LaganorOptions> Options { get; }

    public TimeProvider Time { get; }
}
