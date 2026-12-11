using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Jobs;
using Laganor.Core.Restore;
using Laganor.Persistence;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Restores;
using Laganor.Server.Identity;
using Laganor.Server.Restores;
using Laganor.Server.Scheduling;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Api;

public sealed record DrillCandidateDto(string Name, bool Restorable, DateTimeOffset? LastProvenUtc);

public sealed record DrillPlanDto(
    string SourceId,
    bool Stored,
    bool Enabled,
    JobScheduleDto Schedule,
    DrillSelection Selection,
    IReadOnlyList<string> Databases,
    string TargetSourceId,
    string TargetSourceName,
    bool Check,
    bool CheckAvailable,
    string? CheckName,
    ReasonDto? CheckUnavailable,
    int MaxHours,
    DrillNotify Notify,
    string TimeZone,
    DateTimeOffset? NextRunUtc,
    IReadOnlyList<string> NextDatabases,
    IReadOnlyList<DrillCandidateDto> Candidates,
    IReadOnlyList<RestoreServerDto> Servers,
    DrillRunDto? Latest,
    string? RunningOperationId);

public sealed class DrillPlanRequest
{
    public bool? Enabled { get; set; }

    public JobScheduleRequest? Schedule { get; set; }

    public DrillSelection? Selection { get; set; }

    public List<string>? Databases { get; set; }

    public string? TargetSourceId { get; set; }

    public bool? Check { get; set; }

    public int? MaxHours { get; set; }

    public DrillNotify? Notify { get; set; }
}

public sealed record DrillRunDto(
    long Id,
    string? OperationId,
    string SourceId,
    string Trigger,
    string StartedBy,
    DateTimeOffset StartedUtc,
    DateTimeOffset? FinishedUtc,
    string Outcome,
    ReasonDto? Error,
    string TargetSourceId,
    string TargetSourceName,
    string Selection,
    bool Check,
    int MaxHours,
    int Databases,
    int Passed,
    long? LongestMs);

public sealed record DrillStepDto(string ArtifactId, string Kind, string TargetId, DateTimeOffset TakenUtc, long DownloadBytes);

public sealed record DrillItemDto(
    string Database,
    string? DrillDatabase,
    string Outcome,
    ReasonDto? Error,
    IReadOnlyList<string> Acknowledged,
    long? RestoreRunId,
    DateTimeOffset? RestoredPointUtc,
    long? PointAgeSeconds,
    long? DownloadMs,
    long? RestoreMs,
    long? CheckMs,
    long? TotalMs,
    long? DownloadBytes,
    string? CheckOutcome,
    int? CheckErrors,
    RestoreTargetCondition? Condition,
    bool? StagingRemoved,
    string? ErrorDetail,
    IReadOnlyList<DrillStepDto> Steps);

public sealed record DrillReportDto(DrillRunDto Run, string EngineId, string? CheckName, IReadOnlyList<DrillItemDto> Items);

public static class DrillEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        var sources = api.MapGroup("/sources");
        sources.MapGet("/{id}/drill", GetPlanAsync).RequireAuthorization(Policies.Read).Returns<DrillPlanDto>("GetDrillPlan");
        sources.MapPut("/{id}/drill", SetPlanAsync).RequireAuthorization(Policies.Administer).Returns<DrillPlanDto>("SetDrillPlan");
        sources.MapPost("/{id}/drills", StartAsync).RequireAuthorization(Policies.Operate).StartsOperation("StartDrill");
        sources.MapGet("/{id}/drills", ListAsync).RequireAuthorization(Policies.Read).Returns<PageDto<DrillRunDto>>("ListDrills");
        sources.MapGet("/{id}/drills/{runId:long}", ReportAsync).RequireAuthorization(Policies.Read).Returns<DrillReportDto>("GetDrillReport");
    }

    private static async Task<IResult> GetPlanAsync(HttpContext context, string id, DrillServices services)
    {
        var stored = await SourceEndpoints.RequireAsync(services.Profiles, id, context.RequestAborted).ConfigureAwait(false);
        ETags.Set(context.Response, stored.Version);
        return TypedResults.Ok(await PlanDtoAsync(stored.Profile, services, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> SetPlanAsync(HttpContext context, string id, DrillPlanRequest? body, DrillServices services, AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        var ct = context.RequestAborted;
        var version = ETags.RequireIfMatch(context.Request);
        var current = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        var profile = current.Profile.Clone();
        var plan = profile.Drill?.Clone() ?? new RestoreDrillPlan();
        var errors = new List<(string, string)>();
        plan.Enabled = request.Enabled ?? plan.Enabled;
        if (request.Schedule is { } schedule)
        {
            plan.Schedule = JobMapping.Schedule(schedule, plan.Schedule, "schedule", errors);
        }

        plan.Selection = request.Selection ?? plan.Selection;
        if (request.Databases is { } databases)
        {
            plan.Databases = [.. databases.Select(d => d?.Trim() ?? "")];
        }

        if (request.TargetSourceId is { } targetId)
        {
            plan.TargetSourceId = string.IsNullOrWhiteSpace(targetId) || string.Equals(targetId, id, StringComparison.Ordinal) ? null : targetId.Trim();
        }

        plan.Check = request.Check ?? plan.Check;
        plan.MaxHours = request.MaxHours ?? plan.MaxHours;
        plan.Notify = request.Notify ?? plan.Notify;
        foreach (var field in plan.Validate().Where(f => !f.StartsWith("schedule.", StringComparison.Ordinal)))
        {
            errors.Add((field, field == "maxHours" ? ValidationCodes.OutOfRange : ValidationCodes.InvalidFormat));
        }

        if (plan.TargetSourceId is { } target)
        {
            var targetProfile = (await services.Profiles.GetAsync(target, ct).ConfigureAwait(false))?.Profile;
            if (targetProfile is null)
            {
                errors.Add(("targetSourceId", RestoreDrillCodes.TargetMissing));
            }
            else if (!string.Equals(targetProfile.Engine, profile.Engine, StringComparison.Ordinal))
            {
                errors.Add(("targetSourceId", RestoreCodes.EngineMismatch));
            }
        }

        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors.Distinct().ToList());
        }

        profile.Drill = plan;
        var updated = await EndpointSupport.AuditedAsync(
                context,
                audit,
                "source.drill-changed",
                SourceEndpoints.TargetType,
                id,
                () => services.Profiles.UpdateAsync(profile, version, ct),
                s => new JsonObject
                {
                    ["enabled"] = plan.Enabled,
                    ["schedule"] = JobScheduleText.Canonical(plan.Schedule),
                    ["selection"] = JsonNamingPolicy.KebabCaseLower.ConvertName(plan.Selection.ToString()),
                    ["databases"] = plan.Databases.Count,
                    ["targetSourceId"] = plan.TargetSourceId ?? id,
                    ["check"] = plan.Check,
                    ["maxHours"] = plan.MaxHours,
                    ["notify"] = JsonNamingPolicy.KebabCaseLower.ConvertName(plan.Notify.ToString()),
                })
            .ConfigureAwait(false);
        services.Scheduler.PlanChanged(id);
        ETags.Set(context.Response, updated.Version);
        return TypedResults.Ok(await PlanDtoAsync(updated.Profile, services, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> StartAsync(HttpContext context, string id, DrillServices services, AuditWriter audit)
    {
        var stored = await SourceEndpoints.RequireAsync(services.Profiles, id, context.RequestAborted).ConfigureAwait(false);
        var operation = services.Runner.Start(stored.Profile, DrillTriggers.Manual, context.User.Actor(), context.Connection.RemoteIpAddress?.ToString());
        await EndpointSupport.AuditAsync(context, audit, "drill.requested", SourceEndpoints.TargetType, id, new JsonObject { ["operationId"] = operation.Id }).ConfigureAwait(false);
        return EndpointSupport.Accepted(operation);
    }

    private static async Task<IResult> ListAsync(HttpContext context, string id, int? offset, int? limit, DrillServices services)
    {
        var (o, l) = EndpointSupport.Paging(offset, limit);
        var stored = await SourceEndpoints.RequireAsync(services.Profiles, id, context.RequestAborted).ConfigureAwait(false);
        var page = await services.Drills.ListForSourceAsync(id, o, l, context.RequestAborted).ConfigureAwait(false);
        var engineId = stored.Profile.Engine;
        var rows = new List<DrillRunDto>();
        foreach (var run in page.Items)
        {
            rows.Add(await RunDtoAsync(run, engineId, services, context.RequestAborted).ConfigureAwait(false));
        }

        return TypedResults.Ok(new PageDto<DrillRunDto>(rows, page.Offset, page.Limit, page.TotalCount));
    }

    private static async Task<IResult> ReportAsync(HttpContext context, string id, long runId, DrillServices services)
    {
        var ct = context.RequestAborted;
        var stored = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        var run = await services.Drills.GetAsync(runId, ct).ConfigureAwait(false);
        if (run is null || !string.Equals(run.SourceId, id, StringComparison.Ordinal))
        {
            throw new ApiException(StatusCodes.Status404NotFound, ApiCodes.NotFound);
        }

        var engineId = stored.Profile.Engine;
        var items = new List<DrillItemDto>();
        foreach (var item in run.Items)
        {
            var restore = item.RestoreRunId is { } restoreId ? await services.Runs.GetAsync(restoreId, ct).ConfigureAwait(false) : null;
            items.Add(ItemDto(item, restore, engineId));
        }

        var capabilities = services.Engines.Resolve(stored.Profile).Capabilities.Restore;
        return TypedResults.Ok(new DrillReportDto(await RunDtoAsync(run, engineId, services, ct).ConfigureAwait(false), engineId, capabilities?.ConsistencyCheckName, items));
    }

    private static DrillItemDto ItemDto(DrillRunItem item, RestoreRunRecord? restore, string engineId)
    {
        var error = item.ErrorCode is null ? null : RestoreEndpoints.Reason(item.ErrorCode, engineId);
        if (restore is null)
        {
            return new DrillItemDto(item.Database, item.DrillDatabase, item.Outcome, error, item.Acknowledged, null, null, null, null, null, null, null, null, null, null, null, null, null, []);
        }

        var dto = RestoreEndpoints.ToDto(restore);
        long? age = restore.RestoredPointUtc is { } point ? (long)(restore.StartedUtc - point).TotalSeconds : null;
        long? total = restore.FinishedUtc is { } finished ? (long)(finished - restore.StartedUtc).TotalMilliseconds : null;
        return new DrillItemDto(
            item.Database,
            item.DrillDatabase,
            item.Outcome,
            error,
            item.Acknowledged,
            restore.Id,
            restore.RestoredPointUtc,
            age is < 0 ? 0 : age,
            restore.DownloadMs,
            restore.RestoreMs,
            restore.CheckMs,
            total,
            restore.DownloadBytes,
            restore.CheckOutcome,
            restore.CheckErrors,
            dto.Condition,
            restore.FinishedUtc is null ? null : restore.StagingRemoved,
            restore.ErrorDetail,
            [.. restore.Steps.Select(s => new DrillStepDto(s.ArtifactId, s.Kind, s.TargetId, s.StartedUtc, s.DownloadBytes))]);
    }

    private static async Task<DrillRunDto> RunDtoAsync(DrillRunRecord run, string engineId, DrillServices services, CancellationToken ct)
    {
        long? longest = null;
        foreach (var item in run.Items.Where(i => i.RestoreRunId is not null))
        {
            var restore = await services.Runs.GetAsync(item.RestoreRunId!.Value, ct).ConfigureAwait(false);
            if (restore?.FinishedUtc is { } finished && restore.Outcome == RestoreRunOutcomes.Succeeded)
            {
                var ms = (long)(finished - restore.StartedUtc).TotalMilliseconds;
                longest = longest is null || ms > longest ? ms : longest;
            }
        }

        return new DrillRunDto(
            run.Id,
            run.OperationId,
            run.SourceId,
            run.Trigger,
            run.StartedBy,
            run.StartedUtc,
            run.FinishedUtc,
            run.Outcome,
            run.ErrorCode is null ? null : RestoreEndpoints.Reason(run.ErrorCode, engineId),
            run.Settings.TargetSourceId,
            run.Settings.TargetSourceName,
            run.Settings.Selection,
            run.Settings.Check,
            run.Settings.MaxHours,
            run.Items.Count,
            run.Items.Count(i => i.Outcome == RestoreDrillOutcomes.ItemPassed),
            longest);
    }

    private static async Task<DrillPlanDto> PlanDtoAsync(ServerProfile source, DrillServices services, CancellationToken ct)
    {
        var plan = source.Drill ?? new RestoreDrillPlan();
        var engine = services.Engines.Resolve(source);
        var capabilities = engine.Capabilities.Restore;
        var checkAvailable = capabilities?.ConsistencyCheck == true;
        var units = await services.Coordinator.UnitsAsync(source, ct).ConfigureAwait(false);
        var restorable = units.Where(u => u.Value.Any(e => e.Stored(null))).Select(u => u.Key).ToHashSet(StringComparer.Ordinal);
        var proven = await services.Runs.LastProvenAsync(source.Id, ct).ConfigureAwait(false);
        var names = restorable.Concat(plan.Databases).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase);
        var candidates = names
            .Select(n => new DrillCandidateDto(n, restorable.Contains(n), proven.TryGetValue(n, out var at) ? at : null))
            .ToList();
        var profiles = await services.Profiles.ListAsync(ct).ConfigureAwait(false);
        var servers = profiles
            .Where(p => string.Equals(p.Profile.Engine, source.Engine, StringComparison.Ordinal))
            .OrderByDescending(p => string.Equals(p.Profile.Id, source.Id, StringComparison.Ordinal))
            .ThenBy(p => p.Profile.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(p => new RestoreServerDto(p.Profile.Id, p.Profile.DisplayName, p.Profile.Connection.Host, string.Equals(p.Profile.Id, source.Id, StringComparison.Ordinal), p.Profile.Enabled))
            .ToList();
        var targetId = plan.TargetSourceId ?? source.Id;
        var targetName = profiles.FirstOrDefault(p => string.Equals(p.Profile.Id, targetId, StringComparison.Ordinal))?.Profile.DisplayName ?? targetId;
        var latestPage = await services.Drills.ListForSourceAsync(source.Id, 0, 1, ct).ConfigureAwait(false);
        var latest = latestPage.Items.Count == 0 ? null : await RunDtoAsync(latestPage.Items[0], source.Engine, services, ct).ConfigureAwait(false);
        var running = services.Operations.List().FirstOrDefault(o => o.Kind == Operations.OperationKind.Drill && !o.IsFinished && o.Scope.SourceId == source.Id);
        return new DrillPlanDto(
            source.Id,
            source.Drill is not null,
            plan.Enabled,
            JobMapping.ScheduleDto(plan.Schedule),
            plan.Selection,
            plan.Databases,
            targetId,
            targetName,
            plan.Check && checkAvailable,
            checkAvailable,
            capabilities?.ConsistencyCheckName,
            checkAvailable ? null : RestoreEndpoints.Reason(capabilities?.ReasonFor(RestoreOption.ConsistencyCheck) ?? RestoreCodes.EngineCannotRestore, engine.Id),
            plan.MaxHours,
            plan.Notify,
            services.Options.CurrentValue.Schedule.TimeZone,
            services.Scheduler.NextRun(source),
            RestoreDrillPlanner.Choose(plan, restorable, proven),
            candidates,
            servers,
            latest,
            running?.Id);
    }
}

public sealed class DrillServices
{
    public DrillServices(
        IServerProfileRepository profiles,
        IDatabaseEngineRegistry engines,
        RestoreCoordinator coordinator,
        IRestoreRunStore runs,
        IDrillRunStore drills,
        DrillRunner runner,
        DrillScheduler scheduler,
        Operations.OperationManager operations,
        IOptionsMonitor<LaganorOptions> options)
    {
        Profiles = profiles;
        Engines = engines;
        Coordinator = coordinator;
        Runs = runs;
        Drills = drills;
        Runner = runner;
        Scheduler = scheduler;
        Operations = operations;
        Options = options;
    }

    public IServerProfileRepository Profiles { get; }

    public IDatabaseEngineRegistry Engines { get; }

    public RestoreCoordinator Coordinator { get; }

    public IRestoreRunStore Runs { get; }

    public IDrillRunStore Drills { get; }

    public DrillRunner Runner { get; }

    public DrillScheduler Scheduler { get; }

    public Operations.OperationManager Operations { get; }

    public IOptionsMonitor<LaganorOptions> Options { get; }
}
