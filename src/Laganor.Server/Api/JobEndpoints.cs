using System.Globalization;
using System.Text.Json.Nodes;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Jobs;
using Laganor.Core.Scheduling;
using Laganor.Core.Secrets;
using Laganor.Persistence;
using Laganor.Persistence.History;
using Laganor.Persistence.Jobs;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Targets;
using Laganor.Server.Identity;
using Laganor.Server.Operations;
using Laganor.Server.Scheduling;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Api;

public sealed class JobServices
{
    public JobServices(
        IServerProfileRepository profiles,
        IBackupJobRepository jobs,
        IStorageTargetRepository targets,
        IRunHistoryStore history,
        IDatabaseEngineRegistry engines,
        JobScheduler scheduler,
        RunCoordinator runs,
        JobPlanService plans,
        OperationManager operations,
        IOptionsMonitor<LaganorOptions> options,
        ISecretStore secrets,
        IJobStateStore states,
        TimeProvider time)
    {
        States = states;
        Profiles = profiles;
        Jobs = jobs;
        Targets = targets;
        History = history;
        Engines = engines;
        Scheduler = scheduler;
        Runs = runs;
        Plans = plans;
        Operations = operations;
        Options = options;
        Secrets = secrets;
        Time = time;
    }

    public IJobStateStore States { get; }

    public IServerProfileRepository Profiles { get; }

    public IBackupJobRepository Jobs { get; }

    public IStorageTargetRepository Targets { get; }

    public IRunHistoryStore History { get; }

    public IDatabaseEngineRegistry Engines { get; }

    public JobScheduler Scheduler { get; }

    public RunCoordinator Runs { get; }

    public JobPlanService Plans { get; }

    public OperationManager Operations { get; }

    public IOptionsMonitor<LaganorOptions> Options { get; }

    public ISecretStore Secrets { get; }

    public TimeProvider Time { get; }
}

public static class JobEndpoints
{
    public const string TargetType = "job";
    public const int DefaultPreviewCount = 3;

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var sources = api.MapGroup("/sources");
        sources.MapGet("/{id}/jobs", ListAsync).RequireAuthorization(Policies.Read).Returns<JobListDto>("ListJobs");
        sources.MapPost("/{id}/jobs", CreateAsync).RequireAuthorization(Policies.Administer).Returns<JobDto>("CreateJob", StatusCodes.Status201Created);
        sources.MapGet("/{id}/jobs/{jobId}", GetAsync).RequireAuthorization(Policies.Read).Returns<JobDto>("GetJob");
        sources.MapPut("/{id}/jobs/{jobId}", UpdateAsync).RequireAuthorization(Policies.Administer).Returns<JobDto>("UpdateJob");
        sources.MapDelete("/{id}/jobs/{jobId}", DeleteAsync).RequireAuthorization(Policies.Administer).ReturnsNothing("DeleteJob");
        sources.MapPost("/{id}/jobs/{jobId}/enable", (HttpContext c, string id, string jobId, JobServices s, AuditWriter a) => SetEnabledAsync(c, id, jobId, true, s, a))
            .RequireAuthorization(Policies.Administer).Returns<JobDto>("EnableJob");
        sources.MapPost("/{id}/jobs/{jobId}/disable", (HttpContext c, string id, string jobId, JobServices s, AuditWriter a) => SetEnabledAsync(c, id, jobId, false, s, a))
            .RequireAuthorization(Policies.Administer).Returns<JobDto>("DisableJob");
        sources.MapPost("/{id}/jobs/{jobId}/runs", RunNowAsync).RequireAuthorization(Policies.Operate).StartsOperation("RunJobNow");
        sources.MapGet("/{id}/job-options", OptionsAsync).RequireAuthorization(Policies.Read).Returns<JobOptionsDto>("GetJobOptions");
        sources.MapGet("/{id}/schedule-plan", PlanAsync).RequireAuthorization(Policies.Read).Returns<SchedulePlanDto>("GetSchedulePlan");
        sources.MapPost("/{id}/schedule-plan/evaluate", EvaluateAsync).RequireAuthorization(Policies.Read).Returns<SchedulePlanDto>("EvaluateSchedulePlan");
        sources.MapPut("/{id}/objective", ObjectiveAsync).RequireAuthorization(Policies.Administer).Returns<SourceDto>("SetSourceObjective");
        sources.MapPut("/{id}/backup-window", WindowAsync).RequireAuthorization(Policies.Administer).Returns<SourceDto>("SetSourceBackupWindow");
        sources.MapDelete("/{id}/backup-window", ClearWindowAsync).RequireAuthorization(Policies.Administer).Returns<SourceDto>("ClearSourceBackupWindow");
        sources.MapPost("/{id}/pause", PauseAsync).RequireAuthorization(Policies.Administer).Returns<SourceDto>("PauseSource");
        sources.MapDelete("/{id}/pause", ResumeAsync).RequireAuthorization(Policies.Administer).Returns<SourceDto>("ResumeSource");
        api.MapPost("/schedules/preview", Preview).RequireAuthorization(Policies.Read).Returns<SchedulePreviewDto>("PreviewSchedule");
    }

    private static async Task<IResult> ListAsync(HttpContext context, string id, JobServices services)
    {
        var ct = context.RequestAborted;
        var stored = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        var jobs = await services.Jobs.ListAsync(id, ct).ConfigureAwait(false);
        var names = await TargetNamesAsync(services, ct).ConfigureAwait(false);
        var options = services.Options.CurrentValue;
        var zone = JobScheduler.ZoneOf(options);
        var now = services.Time.GetUtcNow();
        var dtos = new List<JobDto>();
        foreach (var job in jobs)
        {
            dtos.Add(await ToDtoAsync(stored.Profile, job, names, services, ct).ConfigureAwait(false));
        }

        return TypedResults.Ok(new JobListDto(
            id,
            ScheduleHelper.IanaIdOf(zone),
            (int)zone.GetUtcOffset(now).TotalMinutes,
            stored.Profile.PausedUntilUtc is { } paused && paused > now ? paused : null,
            JobMapping.WindowDto(stored.Profile.Window),
            JobMapping.ObjectiveDto(stored.Profile.Objective),
            stored.Version,
            dtos));
    }

    private static async Task<IResult> GetAsync(HttpContext context, string id, string jobId, JobServices services)
    {
        var ct = context.RequestAborted;
        var stored = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        var job = await services.Jobs.GetAsync(id, jobId, ct).ConfigureAwait(false) ?? throw EndpointSupport.NotFound();
        ETags.Set(context.Response, job.Version);
        return TypedResults.Ok(await ToDtoAsync(stored.Profile, job, await TargetNamesAsync(services, ct).ConfigureAwait(false), services, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> CreateAsync(HttpContext context, string id, JobRequest? body, JobServices services, AuditWriter audit)
    {
        var ct = context.RequestAborted;
        var request = EndpointSupport.Require(body);
        var stored = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        var engine = services.Engines.TryResolve(stored.Profile.Engine, out var resolved) ? resolved : null;
        var names = await TargetNamesAsync(services, ct).ConfigureAwait(false);
        if (request.Name is null)
        {
            throw ApiException.Validation("name", ValidationCodes.Required);
        }

        if (request.Kind is null)
        {
            throw ApiException.Validation("kind", ValidationCodes.Required);
        }

        var job = JobMapping.Build(request, null, engine, names.Keys.ToHashSet(StringComparer.Ordinal));
        job.Id = string.IsNullOrWhiteSpace(request.Id) ? JobMapping.NewId(request.Name, stored.Profile.Jobs.Select(j => j.Id)) : request.Id.Trim();
        if (!BackupJob.IsValidId(job.Id))
        {
            throw ApiException.Validation("id", ValidationCodes.InvalidFormat);
        }

        var created = await EndpointSupport.AuditedAsync(
                context,
                audit,
                "job.created",
                TargetType,
                AuditId(id, job.Id),
                () => services.Jobs.CreateAsync(id, job, ct),
                s => Detail(s.Job))
            .ConfigureAwait(false);
        ETags.Set(context.Response, created.Version);
        var profile = (await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false)).Profile;
        return TypedResults.Created($"/api/v1/sources/{id}/jobs/{created.Job.Id}", await ToDtoAsync(profile, created, names, services, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> UpdateAsync(HttpContext context, string id, string jobId, JobRequest? body, JobServices services, AuditWriter audit)
    {
        var ct = context.RequestAborted;
        var request = EndpointSupport.Require(body);
        var version = ETags.RequireIfMatch(context.Request);
        var stored = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        var current = await services.Jobs.GetAsync(id, jobId, ct).ConfigureAwait(false) ?? throw EndpointSupport.NotFound();
        if (request.Id is not null && !string.Equals(request.Id, jobId, StringComparison.Ordinal))
        {
            throw ApiException.Validation("id", ValidationCodes.Immutable);
        }

        var engine = services.Engines.TryResolve(stored.Profile.Engine, out var resolved) ? resolved : null;
        var names = await TargetNamesAsync(services, ct).ConfigureAwait(false);
        var job = JobMapping.Build(request, current.Job, engine, names.Keys.ToHashSet(StringComparer.Ordinal));
        job.Id = jobId;
        var updated = await EndpointSupport.AuditedAsync(
                context,
                audit,
                "job.updated",
                TargetType,
                AuditId(id, jobId),
                () => services.Jobs.UpdateAsync(id, job, version, ct),
                s => Detail(s.Job))
            .ConfigureAwait(false);
        ETags.Set(context.Response, updated.Version);
        var profile = (await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false)).Profile;
        return TypedResults.Ok(await ToDtoAsync(profile, updated, names, services, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> DeleteAsync(HttpContext context, string id, string jobId, JobServices services, AuditWriter audit)
    {
        var ct = context.RequestAborted;
        var version = ETags.RequireIfMatch(context.Request);
        _ = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        if (services.Runs.IsRunning(id, jobId))
        {
            throw new ApiException(StatusCodes.Status409Conflict, ApiCodes.RunAlreadyRunning);
        }

        await EndpointSupport.AuditedAsync(
                context,
                audit,
                "job.deleted",
                TargetType,
                AuditId(id, jobId),
                async () =>
                {
                    await services.Jobs.DeleteAsync(id, jobId, version, ct).ConfigureAwait(false);
                    return true;
                })
            .ConfigureAwait(false);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> SetEnabledAsync(HttpContext context, string id, string jobId, bool enabled, JobServices services, AuditWriter audit)
    {
        var ct = context.RequestAborted;
        var version = ETags.RequireIfMatch(context.Request);
        _ = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        var current = await services.Jobs.GetAsync(id, jobId, ct).ConfigureAwait(false) ?? throw EndpointSupport.NotFound();
        var job = current.Job.Clone();
        job.Enabled = enabled;
        var updated = await EndpointSupport.AuditedAsync(
                context,
                audit,
                enabled ? "job.enabled" : "job.disabled",
                TargetType,
                AuditId(id, jobId),
                () => services.Jobs.UpdateAsync(id, job, version, ct))
            .ConfigureAwait(false);
        ETags.Set(context.Response, updated.Version);
        var profile = (await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false)).Profile;
        return TypedResults.Ok(await ToDtoAsync(profile, updated, await TargetNamesAsync(services, ct).ConfigureAwait(false), services, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> RunNowAsync(HttpContext context, string id, string jobId, JobRunRequest? body, JobServices services, Laganor.Core.Backup.IRunLock runLock, AuditWriter audit)
    {
        var ct = context.RequestAborted;
        var stored = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        var job = stored.Profile.FindJob(jobId) ?? throw EndpointSupport.NotFound();
        var units = body?.Units is { Count: > 0 } named ? named.Distinct(StringComparer.Ordinal).ToList() : null;
        if (units is not null && units.Any(string.IsNullOrWhiteSpace))
        {
            throw ApiException.Validation("units", ValidationCodes.InvalidFormat);
        }

        if (runLock.IsRunning(id, jobId))
        {
            throw new ApiException(StatusCodes.Status409Conflict, ApiCodes.RunAlreadyRunning);
        }

        var actor = context.User.Actor();
        var operation = services.Runs.Start(new JobRunStart
        {
            Server = stored.Profile,
            Job = job,
            Units = units,
            Trigger = RunTrigger.Manual,
            Actor = actor,
            StartedBy = actor.Name,
        });
        await EndpointSupport.AuditAsync(
                context,
                audit,
                "job.run-started",
                TargetType,
                AuditId(id, jobId),
                new JsonObject { ["operationId"] = operation.Id, ["units"] = units is null ? null : units.Count })
            .ConfigureAwait(false);
        return EndpointSupport.Accepted(operation);
    }

    private static async Task<IResult> OptionsAsync(HttpContext context, string id, bool? refresh, JobServices services)
    {
        var ct = context.RequestAborted;
        var stored = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        var profile = stored.Profile;
        var engine = services.Engines.TryResolve(profile.Engine, out var resolved) ? resolved : null;
        var units = await services.Plans.Units.GetAsync(profile, refresh ?? false, ct).ConfigureAwait(false);
        var kinds = new List<JobKindOptionDto>();
        foreach (var kind in new[] { BackupKind.Full, BackupKind.Differential, BackupKind.Log })
        {
            var kindUnits = engine is null || (kind != BackupKind.Full && engine.Chain is null)
                ? []
                : new[] { BackupUnit.Database, BackupUnit.Instance }.Where(u => engine.Capabilities.Supports(kind, u)).ToList();
            var supported = kindUnits.Count > 0;
            var reason = supported ? null : engine?.Capabilities.UnsupportedReason(kind) ?? Laganor.Core.Engines.EngineErrorCodes.UnknownEngine;
            KindEligibilityDto? eligibility = null;
            if (supported && kindUnits.Contains(BackupUnit.Database) && engine!.Capabilities.EligibilityCode(kind) is { } code)
            {
                eligibility = new KindEligibilityDto(
                    code,
                    DiagnosticText.Message(code, engine.Id),
                    units.Live ? units.Units.Count(u => u.IneligibleReason(kind) is null) : null,
                    units.Live ? units.Units.Count : null);
            }

            kinds.Add(new JobKindOptionDto(kind, supported, JobMapping.KindMeaning(kind), ReasonDto.Of(reason, null, engine?.Id), eligibility) { Units = kindUnits });
        }

        var targets = (await services.Targets.ListStoredAsync(ct).ConfigureAwait(false))
            .Select(t => new TargetRefDto(t.Target.Id, t.Target.DisplayName))
            .OrderBy(t => t.Id, StringComparer.Ordinal)
            .ToList();
        return TypedResults.Ok(new JobOptionsDto(
            id,
            profile.Engine,
            engine?.Capabilities.SupportsCopyOnly ?? false,
            units.Live,
            units.Units.Count,
            kinds,
            [.. units.Units.Select(u => new JobUnitDto(
                u.Name,
                u.SizeBytes,
                [.. u.Ineligible.OrderBy(p => p.Key).Select(p => new UnitIneligibilityDto(p.Key, ReasonDto.Of(p.Value, null, engine?.Id)!))]))],
            targets,
            BackupJob.MaxParallelism));
    }

    private static async Task<IResult> PlanAsync(HttpContext context, string id, bool? refresh, JobServices services)
    {
        var ct = context.RequestAborted;
        var stored = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        var input = await services.Plans.InputAsync(stored.Profile, stored.Profile.Jobs, refresh ?? false, ct).ConfigureAwait(false);
        return TypedResults.Ok(PlanDtos.From(id, input, JobPlanner.Evaluate(input), unsaved: false));
    }

    private static async Task<IResult> EvaluateAsync(HttpContext context, string id, PlanEvaluationRequest? body, JobServices services)
    {
        var ct = context.RequestAborted;
        var request = EndpointSupport.Require(body);
        var stored = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        var profile = stored.Profile.Clone();
        var engine = services.Engines.TryResolve(profile.Engine, out var resolved) ? resolved : null;
        var names = await TargetNamesAsync(services, ct).ConfigureAwait(false);
        var known = names.Keys.ToHashSet(StringComparer.Ordinal);
        var jobs = new List<BackupJob>();
        var requests = request.Jobs ?? [];
        if (requests.Count > 64)
        {
            throw ApiException.Validation("jobs", ValidationCodes.TooMany);
        }

        for (var i = 0; i < requests.Count; i++)
        {
            var item = requests[i] ?? throw ApiException.Validation($"jobs[{i}]", ValidationCodes.Required);
            var current = item.Id is { } existingId ? profile.FindJob(existingId) : null;
            var job = JobMapping.Build(item, current, engine, known, $"jobs[{i}].");
            job.Id = current?.Id ?? (string.IsNullOrWhiteSpace(item.Id) ? JobMapping.NewId(item.Name ?? "job", jobs.Select(j => j.Id)) : item.Id.Trim());
            if (jobs.Any(j => j.Id == job.Id))
            {
                job.Id = JobMapping.NewId(job.Id, jobs.Select(j => j.Id));
            }

            jobs.Add(job);
        }

        if (request.Objective is { } objective)
        {
            profile.Objective = JobMapping.Objective(objective);
        }

        if (request.Window is { } window)
        {
            profile.Window = JobMapping.Window(window, "window");
        }

        profile.Jobs = jobs;
        var input = await services.Plans.InputAsync(profile, jobs, refreshUnits: false, ct).ConfigureAwait(false);
        return TypedResults.Ok(PlanDtos.From(id, input, JobPlanner.Evaluate(input), unsaved: true));
    }

    private static async Task<IResult> ObjectiveAsync(HttpContext context, string id, ObjectiveRequest? body, JobServices services, AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        var objective = JobMapping.Objective(request);
        return await ChangeSourceAsync(context, id, services, audit, "source.objective-changed", p => p.Objective = objective, p => new JsonObject
        {
            ["maxDataLossMinutes"] = p.Objective?.MaxDataLossMinutes,
            ["maxDowntimeMinutes"] = p.Objective?.MaxDowntimeMinutes,
        }).ConfigureAwait(false);
    }

    private static async Task<IResult> WindowAsync(HttpContext context, string id, BandwidthWindowRequest? body, JobServices services, AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        var window = JobMapping.Window(request, "window");
        return await ChangeSourceAsync(context, id, services, audit, "source.window-changed", p => p.Window = window, p => new JsonObject
        {
            ["from"] = p.Window?.From.ToString("HH:mm", CultureInfo.InvariantCulture),
            ["to"] = p.Window?.To.ToString("HH:mm", CultureInfo.InvariantCulture),
            ["days"] = p.Window?.Days.Count,
        }).ConfigureAwait(false);
    }

    private static Task<IResult> ClearWindowAsync(HttpContext context, string id, JobServices services, AuditWriter audit)
        => ChangeSourceAsync(context, id, services, audit, "source.window-changed", p => p.Window = null, _ => new JsonObject { ["cleared"] = true });

    private static async Task<IResult> PauseAsync(HttpContext context, string id, PauseRequest? body, JobServices services, AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        if (request.UntilUtc is not { } until)
        {
            throw ApiException.Validation("untilUtc", ValidationCodes.Required);
        }

        if (until <= services.Time.GetUtcNow())
        {
            throw ApiException.Validation("untilUtc", JobCodes.PauseInPast);
        }

        return await ChangeSourceAsync(context, id, services, audit, "source.paused", p => p.PausedUntilUtc = until.ToUniversalTime(), p => new JsonObject
        {
            ["untilUtc"] = p.PausedUntilUtc,
        }).ConfigureAwait(false);
    }

    private static Task<IResult> ResumeAsync(HttpContext context, string id, JobServices services, AuditWriter audit)
        => ChangeSourceAsync(context, id, services, audit, "source.resumed", p => p.PausedUntilUtc = null, _ => null);

    private static Microsoft.AspNetCore.Http.HttpResults.Ok<SchedulePreviewDto> Preview(SchedulePreviewRequest? body, IOptionsMonitor<LaganorOptions> options, TimeProvider time)
    {
        var request = EndpointSupport.Require(body);
        var count = request.Count ?? DefaultPreviewCount;
        if (count is < 1 or > JobScheduleEvaluator.MaxPreviewCount)
        {
            throw ApiException.Validation("count", ValidationCodes.OutOfRange);
        }

        var errors = new List<(string, string)>();
        var schedule = JobMapping.Schedule(request.Schedule ?? new JobScheduleRequest(), null, "schedule", errors);
        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
        }

        var zone = JobScheduler.ZoneOf(options.CurrentValue);
        var occurrences = JobScheduleEvaluator.Next(schedule, zone, time.GetUtcNow(), count)
            .Select(o => new ScheduleOccurrenceDto(o, TimeZoneInfo.ConvertTime(o, zone).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)))
            .ToList();
        return TypedResults.Ok(new SchedulePreviewDto(ScheduleHelper.IanaIdOf(zone), JobScheduleText.Canonical(schedule), occurrences));
    }

    private static async Task<IResult> ChangeSourceAsync(
        HttpContext context,
        string id,
        JobServices services,
        AuditWriter audit,
        string action,
        Action<ServerProfile> change,
        Func<ServerProfile, JsonObject?> detail)
    {
        var ct = context.RequestAborted;
        var version = ETags.RequireIfMatch(context.Request);
        var current = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        var profile = current.Profile.Clone();
        change(profile);
        var updated = await EndpointSupport.AuditedAsync(
                context,
                audit,
                action,
                SourceEndpoints.TargetType,
                id,
                () => services.Profiles.UpdateAsync(profile, version, ct),
                s => detail(s.Profile))
            .ConfigureAwait(false);
        services.Scheduler.Wake();
        ETags.Set(context.Response, updated.Version);
        return TypedResults.Ok(SourceEndpoints.ToDto(updated, services.Secrets));
    }

    private static async Task<JobDto> ToDtoAsync(ServerProfile profile, StoredBackupJob stored, IReadOnlyDictionary<string, string> targetNames, JobServices services, CancellationToken ct)
    {
        var job = stored.Job;
        var last = await LatestAsync(services.History, profile.Id, job.Id, null, ct).ConfigureAwait(false);
        var success = await LatestAsync(services.History, profile.Id, job.Id, [RunOutcome.Succeeded], ct).ConfigureAwait(false);
        var now = services.Time.GetUtcNow();
        var alert = JobAlerts.Evaluate(job, success?.Report.FinishedUtc, stored.CreatedUtc, now, profile.Enabled);
        var state = (await services.States.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(s => s.SourceId == profile.Id && s.JobId == job.Id);
        var missed = JobAlerts.MissedStart(job, state?.LastSkippedUtc, state?.LastSkipReason, success?.Report.StartedUtc, profile.Enabled);
        var running = services.Operations.List()
            .FirstOrDefault(o => o.Kind == OperationKind.Backup && !o.IsFinished && o.Scope.SourceId == profile.Id && o.Scope.JobId == job.Id);
        var storedIn = job.Targets.Count > 0
            ? job.Targets.Where(t => t.Enabled).Select(t => t.TargetId)
            : profile.StorageTargets.Count > 0 ? profile.StorageTargets : targetNames.Keys;
        var units = services.Plans.Units.Peek(profile);
        int? databaseCount = units is null
            ? null
            : JobPlanner.UnitsFor(job, [.. units.Units.Select(u => new PlanUnit(u.Name, u.SizeBytes, u.Ineligible))], profile).Count;
        return new JobDto(
            job.Id,
            profile.Id,
            job.Name,
            job.Kind,
            job.Enabled,
            JobMapping.ScheduleDto(job.Schedule),
            new JobScopeDto(job.Scope.Mode, job.Scope.Databases),
            job.Parallelism,
            new JobRulesDto(job.Rules.OnlyInWindow, job.Rules.VerifyAfterBackup, job.Rules.FullWhenChainBroken, job.Rules.RunMissedStart, job.Rules.CopyOnly),
            new JobRetryDto(job.Retry.Attempts, (int)job.Retry.Delay.TotalMinutes),
            job.StopAfter is { } stop ? (int)stop.TotalMinutes : null,
            job.AlertAfter is { } after ? (int)after.TotalMinutes : null,
            [.. job.Targets.Select(t => new JobTargetDto(t.TargetId, targetNames.GetValueOrDefault(t.TargetId), t.Enabled, StorageTargetEndpoints.RetentionDto(t.Retention)))],
            [.. storedIn.Distinct(StringComparer.Ordinal).Select(t => new TargetRefDto(t, targetNames.GetValueOrDefault(t) ?? t))],
            databaseCount,
            Summary(last),
            Summary(success),
            services.Scheduler.NextRun(profile, job),
            running?.Id,
            alert is null ? null : new JobAlertDto(alert.Code, DiagnosticText.Message(alert.Code), alert.SinceUtc, (int)alert.Threshold.TotalMinutes),
            stored.CreatedUtc,
            stored.UpdatedUtc,
            stored.Version)
        {
            MissedStart = missed is null
                ? null
                : new JobMissedStartDto(missed.Code, DiagnosticText.Message(missed.Code), DiagnosticText.Fix(missed.Code), missed.ScheduledUtc),
            Unit = job.Unit,
        };
    }

    private static JobRunSummaryDto? Summary(RunHistoryEntry? entry)
    {
        if (entry is null)
        {
            return null;
        }

        var report = entry.Report;
        long? duration = report.FinishedUtc is { } finished ? (long)(finished - report.StartedUtc).TotalMilliseconds : null;
        var fullInstead = report.JobKind is { } jobKind && !string.Equals(jobKind, ArtifactNames.FullBackup, StringComparison.Ordinal)
            ? report.Results.Where(r => r.Status != BackupStatus.Failed && string.Equals(r.BackupKind, ArtifactNames.FullBackup, StringComparison.Ordinal) && r.ChainCode is not null).ToList()
            : [];
        return new JobRunSummaryDto(
            entry.Id,
            entry.Outcome,
            report.Trigger,
            report.StartedUtc,
            report.FinishedUtc,
            duration,
            report.SuccessCount,
            report.FailedCount,
            report.PartialCount,
            report.Results.Count,
            [.. report.Results.Where(r => r.Status is not (BackupStatus.Success or BackupStatus.Skipped)).Select(r => r.Database)],
            ReasonDto.Of(report.StopReason ?? RunDto.FirstErrorCode(report), report.FailureDetail, report.EngineId))
        {
            FullInstead = fullInstead.Count,
            ChainReason = fullInstead.Count == 0 ? null : ReasonDto.Of(fullInstead[0].ChainCode, null, report.EngineId),
        };
    }

    private static async Task<RunHistoryEntry?> LatestAsync(IRunHistoryStore history, string sourceId, string jobId, IReadOnlyCollection<RunOutcome>? outcomes, CancellationToken cancellationToken)
    {
        var page = await history.QueryAsync(new RunHistoryQuery { ServerId = sourceId, JobId = jobId, Outcomes = outcomes, Limit = 1 }, cancellationToken).ConfigureAwait(false);
        return page.Items.Count > 0 ? page.Items[0] : null;
    }

    private static async Task<IReadOnlyDictionary<string, string>> TargetNamesAsync(JobServices services, CancellationToken cancellationToken)
        => (await services.Targets.ListStoredAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(t => t.Target.Id, t => t.Target.DisplayName, StringComparer.Ordinal);

    private static string AuditId(string sourceId, string jobId) => sourceId + "/" + jobId;

    private static JsonObject Detail(BackupJob job) => new()
    {
        ["name"] = job.Name,
        ["kind"] = ArtifactNames.KindName(job.Kind),
        ["enabled"] = job.Enabled,
        ["schedule"] = JobScheduleText.Canonical(job.Schedule),
        ["targets"] = job.Targets.Count,
    };
}
