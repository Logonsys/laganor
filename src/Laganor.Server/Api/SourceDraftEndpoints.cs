using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Diagnostics;
using Laganor.Core.Engines;
using Laganor.Core.Platform;
using Laganor.Core.Preflight;
using Laganor.Core.Secrets.External;
using Laganor.Core.Staging;
using Laganor.Persistence;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Profiles;
using Laganor.Server.Identity;
using Laganor.Server.Operations;
using Laganor.Server.Sources;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Api;

public static class SourceDraftCodes
{
    public const string ChecksNotRun = "source-draft.checks-not-run";
    public const string ChecksOutdated = "source-draft.checks-outdated";
    public const string ChecksFailed = "source-draft.checks-failed";
    public const string ChecksUnacknowledged = "source-draft.checks-unacknowledged";
    public const string CheckNotAcknowledgeable = "source-draft.check-not-acknowledgeable";
    public const string StagingNotShared = "source-draft.staging-not-shared";

    public static IReadOnlyList<string> All { get; } =
    [
        ChecksNotRun, ChecksOutdated, ChecksFailed, ChecksUnacknowledged, CheckNotAcknowledgeable, StagingNotShared,
        StagingFixCodes.InvalidName, StagingFixCodes.PrivilegeRequired, StagingFixCodes.ShareNameTaken, StagingFixCodes.AccountNotFound,
        StagingFixCodes.ToolMissing, StagingFixCodes.CommandFailed, StagingFixCodes.NotApplicable, StagingFixCodes.NothingToFix,
    ];
}

public static class SourceDraftEndpoints
{
    public const string FallbackSourceId = "source";
    public const string ScriptPartAgent = "agent";
    public const string ScriptPartServer = "server";
    public const string LayoutAgentShare = "agent-share";
    public const string LayoutServerShare = "server-share";

    private static readonly JsonNamingPolicy _kebab = JsonNamingPolicy.KebabCaseLower;

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        api.MapGet("/system/machine", Machine).RequireAuthorization(Policies.Administer).Returns<MachineDto>("GetMachineFacts");
        api.MapGet("/sources/{id}/acknowledgements", ListAcknowledgementsAsync)
            .RequireAuthorization(Policies.Read)
            .Returns<IReadOnlyList<CheckAcknowledgementDto>>("ListSourceCheckAcknowledgements");

        var drafts = api.MapGroup("/source-drafts").RequireAuthorization(Policies.Administer);
        StagingShareEndpoints.Map(drafts);
        DraftProvisionEndpoints.Map(drafts);
        drafts.MapPost("/", CreateAsync).Returns<SourceDraftDto>("CreateSourceDraft", StatusCodes.Status201Created);
        drafts.MapGet("/{id}", Get).Returns<SourceDraftDto>("GetSourceDraft");
        drafts.MapPut("/{id}", UpdateAsync).Returns<SourceDraftDto>("UpdateSourceDraft");
        drafts.MapDelete("/{id}", Delete).ReturnsNothing("DeleteSourceDraft");
        drafts.MapPost("/{id}/test-connection", TestConnectionAsync).Returns<DraftConnectionTestDto>("TestSourceDraftConnection");
        drafts.MapGet("/{id}/databases", ListDatabasesAsync).Returns<DraftDatabasesDto>("ListSourceDraftDatabases");
        drafts.MapGet("/{id}/staging", StagingAsync).Returns<StagingFactsDto>("GetSourceDraftStaging");
        drafts.MapPost("/{id}/preflight", StartPreflightAsync).StartsOperation("StartSourceDraftPreflight");
        drafts.MapPost("/{id}/acknowledgements", AcknowledgeAsync).Returns<SourceDraftDto>("AcknowledgeSourceDraftCheck");
        drafts.MapGet("/{id}/staging-fix", StagingFixAsync).Returns<StagingFixDto>("GetSourceDraftStagingFix");
        drafts.MapGet("/{id}/staging-fix/script", ScriptAsync)
            .WithName("DownloadSourceDraftStagingScript")
            .Produces<string>(StatusCodes.Status200OK, "text/plain");
        drafts.MapPost("/{id}/staging-fix/apply", ApplyFixAsync)
            .RequireAuthorization(Policies.Session)
            .Returns<StagingFixResultDto>("ApplySourceDraftStagingFix");
        drafts.MapPost("/{id}/staging-fix/report", ReportFixAsync).Returns<StagingFixResultDto>("ReportSourceDraftStagingFix");
        drafts.MapPost("/{id}/save", SaveAsync).Returns<SourceDto>("SaveSourceDraft", StatusCodes.Status201Created).Produces<SourceDto>(StatusCodes.Status200OK);
    }

    public static MachineDto ToDto(MachineFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return new MachineDto(
            facts.HostName,
            facts.Domain,
            _kebab.ConvertName(facts.Kind.ToString()),
            facts.OperatingSystem.ToString().ToLowerInvariant(),
            facts.Account,
            facts.NetworkAccount,
            facts.IsElevated);
    }

    private static Microsoft.AspNetCore.Http.HttpResults.Ok<MachineDto> Machine(IMachineFacts machine) => TypedResults.Ok(ToDto(machine.Describe()));

    private static async Task<IResult> ListAcknowledgementsAsync(HttpContext context, string id, IServerProfileRepository profiles, ICheckAcknowledgementStore acknowledgements)
    {
        await SourceEndpoints.RequireAsync(profiles, id, context.RequestAborted).ConfigureAwait(false);
        var list = await acknowledgements.ListAsync(id, context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(list.Select(a => new CheckAcknowledgementDto(a.Kind, a.Finding, a.AcknowledgedBy, a.AcknowledgedUtc)).ToList());
    }

    private static async Task<IResult> CreateAsync(HttpContext context, SourceDraftRequest? body, DraftServices services)
    {
        var request = EndpointSupport.Require(body);
        var original = request.FromSourceId is { } sourceId
            ? await services.Profiles.GetAsync(sourceId, context.RequestAborted).ConfigureAwait(false) ?? throw EndpointSupport.NotFound()
            : null;
        ValidateReferences(context, request);
        var draft = services.Drafts.Create(context.User.RequireUserId());
        try
        {
            if (original is null)
            {
                await ApplyAsync(draft, request, services, context.RequestAborted).ConfigureAwait(false);
            }
            else
            {
                StartFrom(draft, original, services);
            }
        }
        catch
        {
            services.Drafts.Remove(draft.Id);
            throw;
        }

        return TypedResults.Created("/api/v1/source-drafts/" + draft.Id, await DtoAsync(draft, services, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> Get(HttpContext context, string id, DraftServices services)
    {
        var draft = Require(context, id, services);
        return TypedResults.Ok(await DtoAsync(draft, services, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> UpdateAsync(HttpContext context, string id, SourceDraftRequest? body, DraftServices services)
    {
        var request = EndpointSupport.Require(body);
        var draft = Require(context, id, services);
        ValidateReferences(context, request);
        await draft.Gate.WaitAsync(context.RequestAborted).ConfigureAwait(false);
        try
        {
            await ApplyAsync(draft, request, services, context.RequestAborted).ConfigureAwait(false);
        }
        finally
        {
            draft.Gate.Release();
        }

        return TypedResults.Ok(await DtoAsync(draft, services, context.RequestAborted).ConfigureAwait(false));
    }

    private static Microsoft.AspNetCore.Http.HttpResults.NoContent Delete(HttpContext context, string id, DraftServices services)
    {
        var draft = Require(context, id, services);
        services.Drafts.Remove(draft.Id);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> TestConnectionAsync(HttpContext context, string id, DraftServices services)
    {
        var draft = Require(context, id, services);
        var engine = services.Engines.Resolve(draft.Profile.Engine);
        var profile = await RunProfileAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
        ConnectionTestResult result;
        try
        {
            result = await engine.Catalog.TestConnectionAsync(profile, null, context.RequestAborted).ConfigureAwait(false);
        }
        catch (EngineOperationException ex)
        {
            return TypedResults.Ok(new DraftConnectionTestDto(false, null, null, null, null, 0, DiagnosticDto.Of(ex.Code, DiagnosticSeverity.Error, engine.Id), null));
        }

        return TypedResults.Ok(new DraftConnectionTestDto(
            result.Success,
            result.ProductName,
            result.ProductVersion,
            result.Edition,
            result.LoginName,
            (long)result.Elapsed.TotalMilliseconds,
            result.Success ? null : DiagnosticDto.Of(PreflightFindings.ConnectionFailed, DiagnosticSeverity.Error, engine.Id),
            result.Success ? null : result.ErrorDetail));
    }

    private static async Task<IResult> ListDatabasesAsync(HttpContext context, string id, DraftServices services)
    {
        var draft = Require(context, id, services);
        var engine = services.Engines.Resolve(draft.Profile.Engine);
        var profile = await RunProfileAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
        var detail = engine.Description.DatabaseDetail;
        var label = detail is null ? null : ApiText.Find(detail) ?? detail;
        try
        {
            var all = await engine.Catalog.ListDatabasesAsync(profile, null, context.RequestAborted).ConfigureAwait(false);
            var databases = all
                .Where(d => d.Unit == BackupUnit.Database)
                .Select(d => new DraftDatabaseDto(
                    d.Name,
                    d.State,
                    d.SizeBytes,
                    d.IsOnline,
                    d.IsSystem,
                    d.Detail,
                    detail is null || d.Detail is null ? null : ApiText.Find(detail + "." + d.Detail) ?? d.Detail))
                .ToList();
            return TypedResults.Ok(new DraftDatabasesDto(label, databases, null, null));
        }
        catch (Exception ex) when (ex is EngineOperationException or InvalidOperationException or ArgumentException || IsDriverFailure(ex))
        {
            var code = ex is EngineOperationException engineFailure ? engineFailure.Code : PreflightFindings.DatabaseListFailed;
            return TypedResults.Ok(new DraftDatabasesDto(label, [], DiagnosticDto.Of(code, DiagnosticSeverity.Error, engine.Id), ex.Message));
        }
    }

    private static async Task<IResult> StagingAsync(HttpContext context, string id, DraftServices services)
    {
        var draft = Require(context, id, services);
        var (assessment, diagnostic) = await AssessAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
        var profile = await RunProfileAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
        var defaultDirectory = DefaultStaging(draft, services);
        var suggestion = assessment.Scenario is StagingScenario.NotRequired or StagingScenario.Unknown
            ? null
            : StagingFixPlanner.SuggestPaths(assessment, profile.StagingDirectory!, defaultDirectory);
        return TypedResults.Ok(new StagingFactsDto(
            assessment.Scenario != StagingScenario.NotRequired,
            _kebab.ConvertName(assessment.Scenario.ToString()),
            _kebab.ConvertName(assessment.Location.ToString()),
            NullIfEmpty(assessment.Server?.MachineName),
            assessment.Server?.Domain,
            _kebab.ConvertName((assessment.Server?.Platform ?? ServerPlatform.Unknown).ToString()),
            assessment.WritesAs,
            assessment.SeenAs,
            _kebab.ConvertName(assessment.SeenAsKind.ToString()),
            ToDto(assessment.Agent),
            defaultDirectory,
            suggestion?.AgentDirectory,
            suggestion?.ServerDirectory,
            diagnostic)
        {
            SeenAsKnownHere = assessment.SeenAsKnownHere,
            SuggestedShare = await SuggestedShareAsync(assessment, profile, services, context.RequestAborted).ConfigureAwait(false),
            ShareRecommended = ShareRecommended(assessment),
        });
    }

    internal static bool ShareRecommended(StagingAssessment assessment)
        => assessment.Server?.Platform == ServerPlatform.Windows
           && assessment.Location == ServerLocation.OtherMachine
           && (assessment.Agent.OperatingSystem != HostOperatingSystem.Windows
               || assessment.Agent.Kind == MachineKind.Container
               || assessment.Scenario is StagingScenario.Mixed or StagingScenario.Workgroup
               || assessment.SeenAsKind is NetworkIdentityKind.None or NetworkIdentityKind.Local);

    private static async Task<StagingShareDto?> SuggestedShareAsync(StagingAssessment assessment, ServerProfile profile, DraftServices services, CancellationToken cancellationToken)
    {
        if (assessment.Server is not { Platform: ServerPlatform.Windows } server || assessment.Location != ServerLocation.OtherMachine)
        {
            return null;
        }

        var host = StagingShareEndpoints.HostOf(profile.Connection.Host);
        if (await StagingShareEndpoints.KnownShareAsync(host, services, cancellationToken).ConfigureAwait(false) is { } known)
        {
            return StagingShareEndpoints.ToDto(known, services.Secrets);
        }

        var suggested = StagingShareEndpoints.ToDto(
            new StagingShareSettings
            {
                Host = host,
                Share = StagingShareSetup.DefaultShareName,
                ServerRoot = StagingShareSetup.DefaultServerRoot,
                Domain = server.MachineName,
                UserName = StagingShareSetup.DefaultLocalUser,
                PasswordSecretName = StagingShareEndpoints.SecretNameFor(host, StagingShareSetup.DefaultShareName),
            },
            services.Secrets)!;
        return suggested with { PasswordStored = false };
    }

    private static async Task<IResult> StartPreflightAsync(HttpContext context, string id, DraftServices services, OperationManager operations)
    {
        var draft = Require(context, id, services);
        var engine = services.Engines.Resolve(draft.Profile.Engine);
        var profile = await RunProfileAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
        var revision = draft.Revision;
        var engineName = engine.Description.DisplayName;
        var operation = operations.Start(
            OperationKind.Preflight,
            new OperationScope(),
            context.User.Actor(),
            "draft-preflight:" + draft.Id,
            ApiCodes.OperationConflict,
            async ctx =>
            {
                var (assessment, _) = await AssessAsync(draft, services, ctx.Token).ConfigureAwait(false);
                var extra = Extra(assessment);
                var progress = new SyncProgress<PreflightCheck>(check => ctx.Emit(OperationEventTypes.Check, SourceEndpoints.CheckDto(check, engine.Id, engineName, extra)));
                var report = await services.Preflight.RunAsync(profile, progress, ctx.Token).ConfigureAwait(false);
                draft.Preflight = new DraftPreflight(revision, services.Time.GetUtcNow(), report, assessment.SeenAs);
                return Result(report, engine.Id, engineName, extra);
            });
        await EndpointSupport.AuditAsync(
                context,
                services.Audit,
                "source.preflight-started",
                SourceEndpoints.TargetType,
                profile.Id,
                new JsonObject { ["operationId"] = operation.Id, ["draft"] = true })
            .ConfigureAwait(false);
        return EndpointSupport.Accepted(operation);
    }

    private static async Task<IResult> AcknowledgeAsync(HttpContext context, string id, AcknowledgementRequest? body, DraftServices services)
    {
        var request = EndpointSupport.Require(body);
        var draft = Require(context, id, services);
        if (string.IsNullOrWhiteSpace(request.Kind))
        {
            throw ApiException.Validation("kind", ValidationCodes.Required);
        }

        if (string.IsNullOrWhiteSpace(request.Finding))
        {
            throw ApiException.Validation("finding", ValidationCodes.Required);
        }

        var run = draft.Preflight;
        var check = run?.Report.Checks.FirstOrDefault(c => c.Kind == request.Kind && c.Finding == request.Finding);
        var effectiveId = EffectiveId(draft, await OtherIdsAsync(draft, services, context.RequestAborted).ConfigureAwait(false));
        if (run is null || run.Revision != draft.Revision || check is null || check.Status is not (CheckStatus.Warning or CheckStatus.Skipped))
        {
            await EndpointSupport.AuditAsync(
                    context,
                    services.Audit,
                    "source.check-acknowledged",
                    SourceEndpoints.TargetType,
                    effectiveId,
                    new JsonObject { ["kind"] = request.Kind, ["finding"] = request.Finding, ["error"] = SourceDraftCodes.CheckNotAcknowledgeable },
                    AuditOutcome.Failure)
                .ConfigureAwait(false);
            throw new ApiException(StatusCodes.Status409Conflict, SourceDraftCodes.CheckNotAcknowledgeable);
        }

        draft.Acknowledge(check.Kind, check.Finding);
        await EndpointSupport.AuditAsync(
                context,
                services.Audit,
                "source.check-acknowledged",
                SourceEndpoints.TargetType,
                effectiveId,
                new JsonObject { ["kind"] = check.Kind, ["finding"] = check.Finding, ["status"] = _kebab.ConvertName(check.Status.ToString()), ["draft"] = true })
            .ConfigureAwait(false);
        return TypedResults.Ok(await DtoAsync(draft, services, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> StagingFixAsync(HttpContext context, string id, string? layout, DraftServices services)
    {
        var draft = Require(context, id, services);
        var (plan, _) = await PlanAsync(draft, services, context.RequestAborted, LayoutOf(layout)).ConfigureAwait(false);
        return TypedResults.Ok(FixDto(plan));
    }

    private static async Task<IResult> ScriptAsync(HttpContext context, string id, string? part, string? layout, DraftServices services)
    {
        var draft = Require(context, id, services);
        var (plan, effectiveId) = await PlanAsync(draft, services, context.RequestAborted, LayoutOf(layout)).ConfigureAwait(false);
        var server = string.Equals(part, ScriptPartServer, StringComparison.Ordinal);
        if (part is not null && !server && !string.Equals(part, ScriptPartAgent, StringComparison.Ordinal))
        {
            throw ApiException.Validation("part", ValidationCodes.InvalidFormat);
        }

        var steps = server ? plan.OtherMachineSteps : plan.Steps;
        if (steps.Count == 0)
        {
            throw new ApiException(StatusCodes.Status409Conflict, StagingFixCodes.NothingToFix);
        }

        var text = ScriptText();
        var shell = steps[0].Shell;
        var script = shell == StagingShell.PowerShell ? StagingCommands.PowerShellScript(steps, text) : StagingCommands.PosixScript(steps, text);
        var extension = shell == StagingShell.PowerShell ? ".ps1" : ".sh";
        var bytes = Encoding.UTF8.GetBytes(shell == StagingShell.PowerShell ? script.Replace("\n", "\r\n", StringComparison.Ordinal) : script);
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.File(bytes, "text/plain; charset=utf-8", "laganor-staging-" + effectiveId + (server ? "-server" : "") + extension);
    }

    private static async Task<IResult> ApplyFixAsync(HttpContext context, string id, string? layout, DraftServices services, IStagingFixExecutor executor)
    {
        var draft = Require(context, id, services);
        var chosen = LayoutOf(layout);
        await draft.Gate.WaitAsync(context.RequestAborted).ConfigureAwait(false);
        try
        {
            var (plan, effectiveId) = await PlanAsync(draft, services, context.RequestAborted, chosen).ConfigureAwait(false);
            var detail = new JsonObject
            {
                ["scenario"] = _kebab.ConvertName(plan.Scenario.ToString()),
                ["account"] = plan.Account,
                ["share"] = plan.ShareName,
                ["folder"] = plan.Folder,
                ["draft"] = true,
            };
            if (!plan.CanApply)
            {
                detail["error"] = StagingFixCodes.NotApplicable;
                await EndpointSupport.AuditAsync(context, services.Audit, "source.staging-fix-applied", SourceEndpoints.TargetType, effectiveId, detail, AuditOutcome.Failure)
                    .ConfigureAwait(false);
                throw new ApiException(StatusCodes.Status409Conflict, StagingFixCodes.NotApplicable);
            }

            StagingFixOutcome outcome;
            try
            {
                outcome = await executor.ApplyAsync(plan.Steps, context.RequestAborted).ConfigureAwait(false);
            }
            catch (StagingFixException ex)
            {
                detail["error"] = ex.Code;
                detail["commands"] = Lines(ex.Completed);
                detail["undo"] = Lines(ex.Undo);
                await EndpointSupport.AuditAsync(context, services.Audit, "source.staging-fix-applied", SourceEndpoints.TargetType, effectiveId, detail, AuditOutcome.Failure)
                    .ConfigureAwait(false);
                throw new ApiException(ex.Code == StagingFixCodes.CommandFailed ? StatusCodes.Status502BadGateway : StatusCodes.Status409Conflict, ex.Code);
            }

            detail["commands"] = Lines(outcome.Applied);
            detail["undo"] = Lines(outcome.Undo);
            detail["shareCreated"] = outcome.ShareCreated;
            await EndpointSupport.AuditAsync(context, services.Audit, "source.staging-fix-applied", SourceEndpoints.TargetType, effectiveId, detail)
                .ConfigureAwait(false);
            if (plan.Paths is { } paths)
            {
                draft.Profile.StagingDirectory = paths.AgentDirectory;
                draft.Profile.ServerStagingDirectory = paths.ServerDirectory;
                draft.Revision++;
            }

            var dto = await DtoAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
            return TypedResults.Ok(new StagingFixResultDto(outcome.Applied, outcome.Undo, outcome.ShareCreated, dto));
        }
        finally
        {
            draft.Gate.Release();
        }
    }

    private static async Task<IResult> ReportFixAsync(HttpContext context, string id, StagingFixReportRequest? body, DraftServices services)
    {
        var request = EndpointSupport.Require(body);
        var draft = Require(context, id, services);
        await draft.Gate.WaitAsync(context.RequestAborted).ConfigureAwait(false);
        try
        {
            var (plan, effectiveId) = await PlanAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
            var applied = request.Applied ?? [];
            var detail = new JsonObject
            {
                ["scenario"] = _kebab.ConvertName(plan.Scenario.ToString()),
                ["account"] = plan.Account,
                ["share"] = plan.ShareName,
                ["folder"] = plan.Folder,
                ["draft"] = true,
                ["appliedBy"] = "cli",
                ["commands"] = Lines(applied),
                ["undo"] = Lines(request.Undo ?? []),
            };
            if (!plan.CanApply || !applied.All(line => StagingCommands.Describe(plan.Steps).Contains(line, StringComparer.Ordinal)))
            {
                detail["error"] = StagingFixCodes.NotApplicable;
                await EndpointSupport.AuditAsync(context, services.Audit, "source.staging-fix-applied", SourceEndpoints.TargetType, effectiveId, detail, AuditOutcome.Failure)
                    .ConfigureAwait(false);
                throw new ApiException(StatusCodes.Status409Conflict, StagingFixCodes.NotApplicable);
            }

            if (request.ErrorCode is { } error)
            {
                detail["error"] = error.Length <= 64 && error.All(c => char.IsAsciiLetterLower(c) || c is '.' or '-') ? error : StagingFixCodes.CommandFailed;
                await EndpointSupport.AuditAsync(context, services.Audit, "source.staging-fix-applied", SourceEndpoints.TargetType, effectiveId, detail, AuditOutcome.Failure)
                    .ConfigureAwait(false);
                return TypedResults.Ok(new StagingFixResultDto(applied, request.Undo ?? [], request.ShareCreated, await DtoAsync(draft, services, context.RequestAborted).ConfigureAwait(false)));
            }

            detail["shareCreated"] = request.ShareCreated;
            await EndpointSupport.AuditAsync(context, services.Audit, "source.staging-fix-applied", SourceEndpoints.TargetType, effectiveId, detail)
                .ConfigureAwait(false);
            if (plan.Paths is { } paths)
            {
                draft.Profile.StagingDirectory = paths.AgentDirectory;
                draft.Profile.ServerStagingDirectory = paths.ServerDirectory;
                draft.Revision++;
            }

            var dto = await DtoAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
            return TypedResults.Ok(new StagingFixResultDto(applied, request.Undo ?? [], request.ShareCreated, dto));
        }
        finally
        {
            draft.Gate.Release();
        }
    }

    private static async Task<IResult> SaveAsync(HttpContext context, string id, SaveDraftRequest? body, DraftServices services)
    {
        var request = EndpointSupport.Require(body);
        var draft = Require(context, id, services);
        await draft.Gate.WaitAsync(context.RequestAborted).ConfigureAwait(false);
        try
        {
            if (draft.Original is { } original)
            {
                return await SaveChangesAsync(context, draft, original, services).ConfigureAwait(false);
            }

            var enable = request.Enable ?? false;
            var existing = await OtherIdsAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
            var effectiveId = EffectiveId(draft, existing);
            if (IdProblem(effectiveId, existing) is { } problem)
            {
                throw ApiException.Validation("id", problem);
            }

            if (enable && EnableBlockedBy(draft) is { } blocked)
            {
                throw new ApiException(StatusCodes.Status409Conflict, blocked);
            }

            var profile = await RunProfileAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
            profile.Id = effectiveId;
            profile.Enabled = enable;
            profile.Connection.PasswordSecretName = null;
            if (!services.Engines.Resolve(profile.Engine).Capabilities.RequiresSharedStaging)
            {
                profile.ServerStagingDirectory = null;
            }

            if (string.Equals(profile.StagingDirectory, DefaultStaging(draft, services), StringComparison.Ordinal))
            {
                profile.StagingDirectory = null;
            }

            if (profile.Jobs.Count == 0)
            {
                profile.Jobs = [SourceEndpoints.DefaultJob(null, context)];
            }

            var report = draft.Preflight?.Revision == draft.Revision ? draft.Preflight.Report : null;
            var acknowledged = report is null
                ? []
                : report.Checks.Where(c => c.Status is CheckStatus.Warning or CheckStatus.Skipped && draft.IsAcknowledged(c.Kind, c.Finding))
                    .Select(c => new CheckAcknowledgement(c.Kind, c.Finding))
                    .Distinct()
                    .ToList();
            var created = await EndpointSupport.AuditedAsync(
                    context,
                    services.Audit,
                    "source.created",
                    SourceEndpoints.TargetType,
                    effectiveId,
                    () => services.Profiles.CreateAsync(profile, context.RequestAborted),
                    s => new JsonObject
                    {
                        ["name"] = s.Profile.Name,
                        ["engine"] = s.Profile.Engine,
                        ["enabled"] = s.Profile.Enabled,
                        ["passwordChanged"] = draft.PasswordSet,
                        ["draft"] = true,
                        ["checksRun"] = report is not null,
                        ["checksFailed"] = report?.Errors ?? 0,
                        ["acknowledged"] = acknowledged.Count,
                    })
                .ConfigureAwait(false);
            services.Drafts.MovePassword(draft, created.Profile.DefaultPasswordSecretName);
            if (acknowledged.Count > 0)
            {
                await services.Acknowledgements.AddAsync(created.Profile.Id, acknowledged, context.User.Actor().Name, services.Time.GetUtcNow(), context.RequestAborted)
                    .ConfigureAwait(false);
            }

            if (report is not null && draft.Preflight is { } run)
            {
                await services.CheckRuns.SaveAsync(created.Profile.Id, run.RunUtc, context.User.Actor().Name, report.Checks, context.RequestAborted).ConfigureAwait(false);
            }

            services.Drafts.Remove(draft.Id);
            ETags.Set(context.Response, created.Version);
            return TypedResults.Created("/api/v1/sources/" + created.Profile.Id, SourceEndpoints.ToDto(created, services.Secrets));
        }
        finally
        {
            draft.Gate.Release();
        }
    }

    private static async Task<IResult> SaveChangesAsync(HttpContext context, SourceDraft draft, ServerProfile original, DraftServices services)
    {
        if (original.Enabled && EnableBlockedBy(draft) is { } blocked)
        {
            throw new ApiException(StatusCodes.Status409Conflict, blocked);
        }

        var profile = await RunProfileAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
        profile.Id = original.Id;
        profile.Engine = original.Engine;
        profile.Connection.PasswordSecretName = original.Connection.PasswordSecretName;
        if (!services.Engines.Resolve(profile.Engine).Capabilities.RequiresSharedStaging)
        {
            profile.ServerStagingDirectory = null;
        }

        if (string.Equals(profile.StagingDirectory, DefaultStaging(draft, services), StringComparison.Ordinal))
        {
            profile.StagingDirectory = null;
        }

        var report = draft.Preflight?.Revision == draft.Revision ? draft.Preflight.Report : null;
        var acknowledged = report is null
            ? []
            : report.Checks.Where(c => c.Status is CheckStatus.Warning or CheckStatus.Skipped && draft.IsAcknowledged(c.Kind, c.Finding))
                .Select(c => new CheckAcknowledgement(c.Kind, c.Finding))
                .Distinct()
                .ToList();
        var passwordChanged = draft.PasswordSet;
        var updated = await EndpointSupport.AuditedAsync(
                context,
                services.Audit,
                "source.updated",
                SourceEndpoints.TargetType,
                original.Id,
                () => services.Profiles.UpdateAsync(profile, draft.OriginalVersion, context.RequestAborted),
                s => new JsonObject
                {
                    ["name"] = s.Profile.Name,
                    ["engine"] = s.Profile.Engine,
                    ["enabled"] = s.Profile.Enabled,
                    ["passwordChanged"] = passwordChanged,
                    ["draft"] = true,
                    ["checksRun"] = report is not null,
                    ["checksFailed"] = report?.Errors ?? 0,
                    ["acknowledged"] = acknowledged.Count,
                })
            .ConfigureAwait(false);
        services.Drafts.MovePassword(draft, draft.StoredPasswordSecretName ?? updated.Profile.DefaultPasswordSecretName);
        if (acknowledged.Count > 0)
        {
            await services.Acknowledgements.AddAsync(updated.Profile.Id, acknowledged, context.User.Actor().Name, services.Time.GetUtcNow(), context.RequestAborted)
                .ConfigureAwait(false);
        }

        if (report is not null && draft.Preflight is { } run)
        {
            await services.CheckRuns.SaveAsync(updated.Profile.Id, run.RunUtc, context.User.Actor().Name, report.Checks, context.RequestAborted).ConfigureAwait(false);
        }

        services.Drafts.Remove(draft.Id);
        ETags.Set(context.Response, updated.Version);
        return TypedResults.Ok(SourceEndpoints.ToDto(updated, services.Secrets));
    }

    internal static SourceDraft RequireDraft(HttpContext context, string id, DraftServices services) => Require(context, id, services);

    internal static Task<SourceDraftDto> DraftDtoAsync(SourceDraft draft, DraftServices services, CancellationToken cancellationToken) => DtoAsync(draft, services, cancellationToken);

    internal static Task<ServerProfile> ProfileForRunAsync(SourceDraft draft, DraftServices services, CancellationToken cancellationToken) => RunProfileAsync(draft, services, cancellationToken);

    private static SourceDraft Require(HttpContext context, string id, DraftServices services)
        => services.Drafts.Find(id, context.User.RequireUserId()) ?? throw EndpointSupport.NotFound();

    private static void ValidateReferences(HttpContext context, SourceDraftRequest request)
        => ExternalSecretBinding.Validate(
            context,
            request.SecretReferences,
            [SourceEndpoints.PasswordSecret],
            request.Password is { Length: > 0 } password ? new Dictionary<string, string>(StringComparer.Ordinal) { [SourceEndpoints.PasswordSecret] = password } : null);

    private static async Task ApplyAsync(SourceDraft draft, SourceDraftRequest request, DraftServices services, CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        if (request.FromSourceId is not null)
        {
            throw ApiException.Validation("fromSourceId", ApiCodes.ValueNotAllowed);
        }

        if (draft.Original is { } edited)
        {
            if (request.Engine is not null && !string.Equals(request.Engine, edited.Engine, StringComparison.Ordinal))
            {
                throw ApiException.Validation("engine", ValidationCodes.Immutable);
            }

            if (!string.IsNullOrWhiteSpace(request.Id) && !string.Equals(request.Id.Trim(), edited.Id, StringComparison.Ordinal))
            {
                throw ApiException.Validation("id", ValidationCodes.Immutable);
            }

            request.Engine = edited.Engine;
            request.Id = edited.Id;
        }

        if (!services.Engines.TryResolve(request.Engine, out var engine))
        {
            throw ApiException.Validation("engine", string.IsNullOrWhiteSpace(request.Engine) ? ValidationCodes.Required : EngineErrorCodes.UnknownEngine);
        }

        var description = engine.Description;
        var signIn = request.SignIn ?? (description.Supports(SignInMode.Password) ? SignInMode.Password : description.SignInModes[0]);
        if (!description.Supports(signIn))
        {
            errors.Add(("signIn", ApiCodes.ValueNotAllowed));
        }

        var requestedId = string.IsNullOrWhiteSpace(request.Id) ? null : request.Id.Trim();
        if (requestedId is { Length: > ServerProfile.MaxIdLength })
        {
            errors.Add(("id", ValidationCodes.TooLong));
        }

        var choices = new ConnectionChoices
        {
            SignIn = signIn,
            Encrypt = request.Encrypt ?? true,
            AcceptUnverifiedCertificate = request.AcceptUnverifiedCertificate ?? false,
            CertificateAuthorityPath = string.IsNullOrWhiteSpace(request.CertificateAuthorityPath) ? null : request.CertificateAuthorityPath.Trim(),
        };
        if (description.CertificateAuthorityRequiredForVerification && choices.Encrypt && !choices.AcceptUnverifiedCertificate && choices.CertificateAuthorityPath is null)
        {
            errors.Add(("certificateAuthorityPath", ValidationCodes.Required));
        }

        foreach (var (field, path) in new[] { ("stagingDirectory", request.StagingDirectory), ("serverStagingDirectory", request.ServerStagingDirectory) })
        {
            if (path is { Length: > Laganor.Persistence.Storage.ServerProfileLimits.MaxPathLength })
            {
                errors.Add((field, ValidationCodes.TooLong));
            }
        }

        var connection = request.Connection ?? new ConnectionRequest();
        if (string.IsNullOrWhiteSpace(connection.Host))
        {
            errors.Add(("connection.host", ValidationCodes.Required));
        }

        if (connection.Port is { } port && (port < 1 || port > 65535))
        {
            errors.Add(("connection.port", ValidationCodes.OutOfRange));
        }

        if (signIn == SignInMode.Password && string.IsNullOrWhiteSpace(connection.UserName))
        {
            errors.Add(("connection.userName", ValidationCodes.Required));
        }

        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
        }

        var source = new SourceRequest
        {
            Engine = engine.Id,
            Name = request.Name?.Trim() ?? "",
            Connection = new ConnectionRequest
            {
                Host = connection.Host!.Trim(),
                Port = connection.Port,
                UserName = signIn == SignInMode.Password ? connection.UserName?.Trim() : null,
                ConnectTimeoutSeconds = connection.ConnectTimeoutSeconds,
            },
            EngineSettings = new Dictionary<string, string>(engine.ConnectionSettings(choices), StringComparer.OrdinalIgnoreCase),
            Databases = request.Databases,
            StagingDirectory = string.IsNullOrWhiteSpace(request.StagingDirectory) ? null : request.StagingDirectory.Trim(),
            ServerStagingDirectory = string.IsNullOrWhiteSpace(request.ServerStagingDirectory) ? null : request.ServerStagingDirectory.Trim(),
            Password = request.Password,
        };
        if (draft.Original is { } current)
        {
            source.EngineSettings = MergedSettings(current, engine, source.EngineSettings);
        }

        var profile = SourceEndpoints.Build(source, draft.Original, services.Engines);
        var shareErrors = new List<(string, string)>();
        profile.StagingShare = request.StagingShare is null || !engine.Capabilities.RequiresSharedStaging
            ? null
            : StagingShareEndpoints.Build(request.StagingShare, draft.Profile.StagingShare, shareErrors);
        if (shareErrors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, shareErrors);
        }

        StagingShareEndpoints.ApplyPassword(services.Secrets, profile.StagingShare, request.StagingShare);
        profile.Connection.PasswordSecretName = draft.SecretName;
        if (!engine.Capabilities.RequiresSharedStaging)
        {
            profile.ServerStagingDirectory = null;
        }

        draft.Profile = profile;
        draft.RequestedId = requestedId;
        draft.Choices = choices;
        draft.Revision++;
        services.Drafts.SetPassword(draft, request.Password);
        if (ExternalSecretBinding.Apply(services.Secrets, request.SecretReferences, _ => draft.SecretName).Count > 0)
        {
            draft.PasswordSet = true;
        }

        if (!draft.PasswordSet && draft.StoredPasswordSecretName is { } stored)
        {
            profile.Connection.PasswordSecretName = stored;
        }

        var effective = EffectiveId(draft, await OtherIdsAsync(draft, services, cancellationToken).ConfigureAwait(false));
        profile.Id = IdProblem(effective, []) is null ? effective : FallbackSourceId;
    }

    private static async Task<ServerProfile> RunProfileAsync(SourceDraft draft, DraftServices services, CancellationToken cancellationToken)
    {
        var existing = await OtherIdsAsync(draft, services, cancellationToken).ConfigureAwait(false);
        var profile = draft.Profile.Clone();
        var effective = EffectiveId(draft, existing);
        profile.Id = IdProblem(effective, []) is null ? effective : FallbackSourceId;
        profile.StagingDirectory = string.IsNullOrWhiteSpace(draft.Profile.StagingDirectory)
            ? services.Options.CurrentValue.StagingFor(Without(profile), services.Paths)
            : draft.Profile.StagingDirectory;
        return profile;
    }

    private static ServerProfile Without(ServerProfile profile)
    {
        var copy = profile.Clone();
        copy.StagingDirectory = null;
        return copy;
    }

    private static string DefaultStaging(SourceDraft draft, DraftServices services)
    {
        var copy = draft.Profile.Clone();
        copy.Id = string.IsNullOrEmpty(draft.Profile.Id) ? FallbackSourceId : draft.Profile.Id;
        copy.StagingDirectory = null;
        return services.Options.CurrentValue.StagingFor(copy, services.Paths);
    }

    private static async Task<IReadOnlyList<string>> ExistingIdsAsync(DraftServices services, CancellationToken cancellationToken)
    {
        var list = await services.Profiles.ListAsync(cancellationToken).ConfigureAwait(false);
        return [.. list.Select(p => p.Profile.Id)];
    }

    private static async Task<IReadOnlyList<string>> OtherIdsAsync(SourceDraft draft, DraftServices services, CancellationToken cancellationToken)
    {
        var all = await ExistingIdsAsync(services, cancellationToken).ConfigureAwait(false);
        return draft.Original is { } edited ? [.. all.Where(id => !string.Equals(id, edited.Id, StringComparison.OrdinalIgnoreCase))] : all;
    }

    private static void StartFrom(SourceDraft draft, StoredServerProfile stored, DraftServices services)
    {
        var engine = services.Engines.Resolve(stored.Profile.Engine);
        var profile = stored.Profile.Clone();
        draft.Original = stored.Profile.Clone();
        draft.OriginalVersion = stored.Version;
        draft.StoredPasswordSecretName = string.IsNullOrWhiteSpace(profile.Connection.PasswordSecretName)
            ? profile.DefaultPasswordSecretName
            : profile.Connection.PasswordSecretName.Trim();
        profile.Connection.PasswordSecretName = draft.StoredPasswordSecretName;
        if (!engine.Capabilities.RequiresSharedStaging)
        {
            profile.ServerStagingDirectory = null;
        }

        draft.Profile = profile;
        draft.RequestedId = profile.Id;
        draft.Choices = engine.ConnectionChoicesFrom(stored.Profile);
        draft.Revision++;
    }

    internal static Dictionary<string, string> MergedSettings(ServerProfile current, IDatabaseEngine engine, IReadOnlyDictionary<string, string>? connection)
    {
        var connectionKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var signIn in engine.Description.SignInModes)
        {
            foreach (var encrypt in new[] { true, false })
            {
                foreach (var accept in new[] { true, false })
                {
                    var probe = new ConnectionChoices { SignIn = signIn, Encrypt = encrypt, AcceptUnverifiedCertificate = accept, CertificateAuthorityPath = "probe" };
                    connectionKeys.UnionWith(engine.ConnectionSettings(probe).Keys);
                }
            }
        }

        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in current.EngineSettings.Where(s => !connectionKeys.Contains(s.Key)))
        {
            merged[key] = value;
        }

        foreach (var (key, value) in connection ?? new Dictionary<string, string>())
        {
            merged[key] = value;
        }

        return merged;
    }

    private static string EffectiveId(SourceDraft draft, IReadOnlyList<string> existing)
        => draft.RequestedId ?? ServerProfile.MakeId(draft.Profile.Name, existing);

    private static string? IdProblem(string id, IReadOnlyList<string> existing)
    {
        if (id.Length > ServerProfile.MaxIdLength)
        {
            return ValidationCodes.TooLong;
        }

        if (!ServerProfile.IsValidId(id))
        {
            return ValidationCodes.InvalidFormat;
        }

        return existing.Contains(id, StringComparer.OrdinalIgnoreCase) ? PersistenceErrors.AlreadyExists : null;
    }

    private static string? EnableBlockedBy(SourceDraft draft)
    {
        var run = draft.Preflight;
        if (run is null)
        {
            return SourceDraftCodes.ChecksNotRun;
        }

        if (run.Revision != draft.Revision)
        {
            return SourceDraftCodes.ChecksOutdated;
        }

        if (run.Report.Checks.Any(c => c.Status == CheckStatus.Error))
        {
            return SourceDraftCodes.ChecksFailed;
        }

        return run.Report.Checks.Any(c => c.Status is CheckStatus.Warning or CheckStatus.Skipped && !draft.IsAcknowledged(c.Kind, c.Finding))
            ? SourceDraftCodes.ChecksUnacknowledged
            : null;
    }

    private static async Task<SourceDraftDto> DtoAsync(SourceDraft draft, DraftServices services, CancellationToken cancellationToken)
    {
        var existing = await OtherIdsAsync(draft, services, cancellationToken).ConfigureAwait(false);
        var effective = EffectiveId(draft, existing);
        var engine = services.Engines.Resolve(draft.Profile.Engine);
        var engineName = engine.Description.DisplayName;
        var profile = draft.Profile;
        DraftChecksDto? checks = null;
        if (draft.Preflight is { } run)
        {
            var extra = Extra(run.NetworkAccount, services.Machine.Describe().Kind);
            checks = new DraftChecksDto(run.RunUtc, run.Revision == draft.Revision, run.Report.Errors, run.Report.Warnings, Result(run.Report, engine.Id, engineName, extra));
        }

        var acknowledgements = draft.Acknowledged.OrderBy(a => a.Kind, StringComparer.Ordinal).ThenBy(a => a.Finding, StringComparer.Ordinal)
            .Select(a => new DraftAcknowledgementDto(a.Kind, a.Finding))
            .ToList();
        var blocked = EnableBlockedBy(draft);
        var defaultStaging = DefaultStaging(draft, services);
        return new SourceDraftDto(
            draft.Id,
            profile.Engine,
            profile.Name,
            draft.RequestedId,
            effective,
            IdProblem(effective, existing),
            new ConnectionDto(profile.Connection.Host, profile.Connection.Port, profile.Connection.UserName, profile.Connection.ConnectTimeoutSeconds),
            draft.Choices.SignIn,
            draft.Choices.Encrypt,
            draft.Choices.AcceptUnverifiedCertificate,
            draft.Choices.CertificateAuthorityPath,
            new DatabaseSelectionDto(profile.Databases.Mode, profile.Databases.Include, profile.Databases.Exclude, profile.Databases.IncludeSystemDatabases),
            string.IsNullOrWhiteSpace(profile.StagingDirectory) ? defaultStaging : profile.StagingDirectory,
            profile.ServerStagingDirectory,
            defaultStaging,
            draft.PasswordSet,
            draft.Revision,
            services.Drafts.ExpiresUtc(draft),
            checks,
            acknowledgements,
            blocked is null,
            blocked)
        {
            EditsSourceId = draft.Original?.Id,
            PasswordStored = draft.StoredPasswordSecretName is { } stored && services.Secrets.Exists(stored),
            PasswordReference = ExternalSecretBinding.Dto((services.Secrets as IExternalSecretReferences)?.Find(draft.PasswordSet ? draft.SecretName : draft.StoredPasswordSecretName ?? draft.SecretName)),
            SourceEnabled = draft.Original?.Enabled ?? false,
            StagingShare = StagingShareEndpoints.ToDto(draft.Profile.StagingShare, services.Secrets),
        };
    }

    private static PreflightResultDto Result(PreflightReport report, string engineId, string engineName, IReadOnlyDictionary<string, string>? extra)
        => new(report.Ready, report.Errors, report.Warnings, [.. report.Checks.Select(c => SourceEndpoints.CheckDto(c, engineId, engineName, extra))]);

    private static Dictionary<string, string>? Extra(StagingAssessment assessment)
        => Extra(assessment.SeenAs, assessment.Agent.Kind);

    private static Dictionary<string, string>? Extra(string? networkAccount, MachineKind agentKind)
    {
        var extra = new Dictionary<string, string>(StringComparer.Ordinal);
        if (networkAccount is not null)
        {
            extra[PreflightArguments.NetworkAccount] = networkAccount;
        }

        if (agentKind == MachineKind.Container)
        {
            extra[PreflightArguments.AgentKind] = PreflightArguments.AgentInContainer;
        }

        return extra.Count == 0 ? null : extra;
    }

    private static async Task<(StagingAssessment Assessment, DiagnosticDto? Diagnostic)> AssessAsync(SourceDraft draft, DraftServices services, CancellationToken cancellationToken)
    {
        var engine = services.Engines.Resolve(draft.Profile.Engine);
        var machine = services.Machine.Describe();
        var profile = await RunProfileAsync(draft, services, cancellationToken).ConfigureAwait(false);
        try
        {
            var environment = await engine.Catalog.GetEnvironmentAsync(profile, null, cancellationToken).ConfigureAwait(false);
            bool? local = string.IsNullOrWhiteSpace(environment.MachineName) || services.HostIdentity is null
                ? null
                : services.HostIdentity.IsThisMachine(environment.MachineName) || services.HostIdentity.IsThisMachine(profile.Connection.Host) && environment.InContainer != true;
            var server = DatabaseServerFacts.From(environment, local);
            return (KnownHere(StagingAnalyzer.Analyze(machine, server, engine.Capabilities.RequiresSharedStaging), services.Accounts), null);
        }
        catch (Exception ex) when (ex is EngineOperationException or InvalidOperationException or ArgumentException || IsDriverFailure(ex))
        {
            var code = ex is EngineOperationException engineFailure ? engineFailure.Code : PreflightFindings.ConnectionFailed;
            return (StagingAnalyzer.Analyze(machine, null, engine.Capabilities.RequiresSharedStaging), DiagnosticDto.Of(code, DiagnosticSeverity.Error, engine.Id));
        }
    }

    private static StagingAssessment KnownHere(StagingAssessment assessment, IAccountLookup? accounts)
        => accounts is null
           || assessment.SeenAs is null
           || assessment.SeenAsKind is not (NetworkIdentityKind.Account or NetworkIdentityKind.MachineAccount)
           || assessment.Agent.OperatingSystem != HostOperatingSystem.Windows
            ? assessment
            : assessment with { SeenAsKnownHere = accounts.IsKnown(assessment.SeenAs) };

    private static StagingLayout? LayoutOf(string? layout) => layout switch
    {
        null or "" => null,
        LayoutAgentShare => StagingLayout.AgentShare,
        LayoutServerShare => StagingLayout.ServerShare,
        _ => throw ApiException.Validation("layout", ValidationCodes.InvalidFormat),
    };

    private static async Task<(StagingFixPlan Plan, string EffectiveId)> PlanAsync(
        SourceDraft draft,
        DraftServices services,
        CancellationToken cancellationToken,
        StagingLayout? layout = null)
    {
        var engine = services.Engines.Resolve(draft.Profile.Engine);
        if (!engine.Capabilities.RequiresSharedStaging)
        {
            throw new ApiException(StatusCodes.Status409Conflict, SourceDraftCodes.StagingNotShared);
        }

        var (assessment, _) = await AssessAsync(draft, services, cancellationToken).ConfigureAwait(false);
        var profile = await RunProfileAsync(draft, services, cancellationToken).ConfigureAwait(false);
        try
        {
            return (StagingFixPlanner.Plan(assessment, profile.StagingDirectory!, profile.ServerStagingDirectory, profile.Id, layout, DefaultStaging(draft, services)), profile.Id);
        }
        catch (StagingFixException ex)
        {
            throw new ApiException(StatusCodes.Status409Conflict, ex.Code);
        }
    }

    private static StagingFixDto FixDto(StagingFixPlan plan)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sharePath"] = plan.SharePath ?? "",
            ["share"] = plan.ShareName ?? "",
            ["account"] = plan.Account ?? "",
            ["folder"] = plan.Folder ?? "",
            ["leaf"] = Leaf(plan.Folder),
            ["server"] = plan.Checklist.SelectMany(c => c.Arguments).FirstOrDefault(a => a.Key == "server").Value ?? "",
        };
        var summary = new TextWithValuesDto(ApiText.Find(plan.Finding) ?? plan.Finding, values);
        var blocked = plan.ApplyBlockedBy is null ? null : new TextWithValuesDto(ApiText.Find(plan.ApplyBlockedBy) ?? plan.ApplyBlockedBy, values);
        IReadOnlyList<string> commands = [];
        IReadOnlyList<string> undo = [];
        IReadOnlyList<string> serverCommands = [];
        IReadOnlyList<string> serverUndo = [];
        try
        {
            commands = StagingCommands.Describe(plan.Steps);
            undo = StagingCommands.DescribeUndo(plan.Steps);
            serverCommands = StagingCommands.Describe(plan.OtherMachineSteps);
            serverUndo = StagingCommands.DescribeUndo(plan.OtherMachineSteps);
        }
        catch (StagingFixException ex)
        {
            throw new ApiException(StatusCodes.Status409Conflict, ex.Code);
        }

        return new StagingFixDto(
            _kebab.ConvertName(plan.Scenario.ToString()),
            plan.Finding,
            summary,
            plan.CanApply,
            blocked,
            ShellName(plan.Steps.Count > 0 ? plan.Steps[0].Shell : plan.Shell),
            commands,
            undo,
            plan.OtherMachineSteps.Count > 0 ? ShellName(plan.OtherMachineSteps[0].Shell) : null,
            values["server"].Length == 0 ? null : values["server"],
            serverCommands,
            serverUndo,
            [.. plan.Checklist.Select(c => new TextWithValuesDto(ApiText.Find(c.Code) ?? c.Code, c.Arguments))],
            plan.Paths is { } paths ? new StagingPathsDto(paths.AgentDirectory, paths.ServerDirectory) : null)
        {
            Layout = plan.Layout is { } layout ? _kebab.ConvertName(layout.ToString()) : null,
            Layouts = [.. plan.Layouts.Select(l => _kebab.ConvertName(l.ToString()))],
            Steps = [.. plan.Steps.Select(step => new StagingStepDto(
                _kebab.ConvertName(step.Kind.ToString()),
                ShellName(step.Shell),
                step.Path,
                step.Account,
                step.ShareName,
                step.Remote))],
        };
    }

    private static string ShellName(StagingShell shell) => shell == StagingShell.PowerShell ? "powershell" : "posix";

    private static string Leaf(string? folder)
    {
        if (string.IsNullOrEmpty(folder))
        {
            return "";
        }

        var index = folder.LastIndexOfAny(['\\', '/']);
        return index < 0 ? folder : folder[(index + 1)..];
    }

    private static StagingScriptText ScriptText()
        => new(
            ApiText.Get("staging.script.done"),
            ApiText.Get("staging.script.share-taken"),
            ApiText.Get("staging.script.command-failed"));

    private static JsonArray Lines(IReadOnlyList<string> lines) => new([.. lines.Select(l => JsonValue.Create(l))]);

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static bool IsDriverFailure(Exception ex)
        => ex is System.Data.Common.DbException or TimeoutException or IOException or System.Net.Sockets.SocketException
           || ex.GetType().Name.EndsWith("Exception", StringComparison.Ordinal) && ex.GetType().Namespace is { } space
              && (space.StartsWith("Microsoft.Data.SqlClient", StringComparison.Ordinal) || space.StartsWith("Npgsql", StringComparison.Ordinal) || space.StartsWith("MySqlConnector", StringComparison.Ordinal));
}

public sealed class DraftServices
{
    public DraftServices(
        SourceDraftStore drafts,
        IDatabaseEngineRegistry engines,
        IServerProfileRepository profiles,
        ICheckAcknowledgementStore acknowledgements,
        Laganor.Core.Secrets.ISecretStore secrets,
        IServerPreflight preflight,
        IMachineFacts machine,
        IOptionsMonitor<LaganorOptions> options,
        AppPaths paths,
        AuditWriter audit,
        TimeProvider time,
        ISourceCheckRunStore checkRuns,
        IHostIdentity? hostIdentity = null,
        IAccountLookup? accounts = null)
    {
        Drafts = drafts;
        Engines = engines;
        Profiles = profiles;
        Acknowledgements = acknowledgements;
        Secrets = secrets;
        Preflight = preflight;
        Machine = machine;
        Options = options;
        Paths = paths;
        Audit = audit;
        Time = time;
        CheckRuns = checkRuns;
        HostIdentity = hostIdentity;
        Accounts = accounts;
    }

    public SourceDraftStore Drafts { get; }

    public IDatabaseEngineRegistry Engines { get; }

    public IServerProfileRepository Profiles { get; }

    public ICheckAcknowledgementStore Acknowledgements { get; }

    public Laganor.Core.Secrets.ISecretStore Secrets { get; }

    public IServerPreflight Preflight { get; }

    public IMachineFacts Machine { get; }

    public IOptionsMonitor<LaganorOptions> Options { get; }

    public AppPaths Paths { get; }

    public AuditWriter Audit { get; }

    public TimeProvider Time { get; }

    public ISourceCheckRunStore CheckRuns { get; }

    public IHostIdentity? HostIdentity { get; }

    public IAccountLookup? Accounts { get; }
}
