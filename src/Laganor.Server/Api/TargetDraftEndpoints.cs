using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Diagnostics;
using Laganor.Core.Platform;
using Laganor.Core.Preflight;
using Laganor.Core.Secrets;
using Laganor.Core.Secrets.External;
using Laganor.Core.Storage;
using Laganor.Persistence;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Targets;
using Laganor.Server.Drafts;
using Laganor.Server.Identity;
using Laganor.Server.Operations;
using Laganor.Server.Targets;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Api;

public static class TargetDraftCodes
{
    public const string ChecksNotRun = "target-draft.checks-not-run";
    public const string ChecksOutdated = "target-draft.checks-outdated";
    public const string ChecksFailed = "target-draft.checks-failed";
    public const string ChecksUnacknowledged = "target-draft.checks-unacknowledged";
    public const string NothingToAcknowledge = "target-draft.nothing-to-acknowledge";
    public const string HostKeyNotSupported = "target-draft.host-key-not-supported";
    public const string AccessPolicyNotSupported = "target-draft.access-policy-not-supported";

    public static DraftBlockCodes Blocks { get; } = new(ChecksNotRun, ChecksOutdated, ChecksFailed, ChecksUnacknowledged);

    public static IReadOnlyList<string> All { get; } =
    [
        ChecksNotRun, ChecksOutdated, ChecksFailed, ChecksUnacknowledged, NothingToAcknowledge, HostKeyNotSupported, AccessPolicyNotSupported,
    ];
}

public static class TargetDraftEndpoints
{
    public const string FallbackTargetId = "target";
    public const string ReasonTextArgument = "reasonText";
    public const string CodeTextArgument = "codeText";

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        api.MapGet("/storage-targets/{id}/acknowledgements", ListAcknowledgementsAsync)
            .RequireAuthorization(Policies.Read)
            .Returns<IReadOnlyList<TargetAcknowledgementDto>>("ListStorageTargetCheckAcknowledgements");

        var drafts = api.MapGroup("/storage-target-drafts").RequireAuthorization(Policies.Administer);
        drafts.MapPost("/", CreateAsync).Returns<TargetDraftDto>("CreateStorageTargetDraft", StatusCodes.Status201Created);
        drafts.MapGet("/{id}", GetAsync).Returns<TargetDraftDto>("GetStorageTargetDraft");
        drafts.MapPut("/{id}", UpdateAsync).Returns<TargetDraftDto>("UpdateStorageTargetDraft");
        drafts.MapDelete("/{id}", Delete).ReturnsNothing("DeleteStorageTargetDraft");
        drafts.MapPost("/{id}/host-key", ScanHostKeyAsync).Returns<HostKeyDto>("ScanStorageTargetDraftHostKey");
        drafts.MapPost("/{id}/test-connection", TestConnectionAsync).Returns<TargetConnectionTestDto>("TestStorageTargetDraftConnection");
        drafts.MapGet("/{id}/protection", ProtectionAsync).Returns<ProtectionFactsDto>("GetStorageTargetDraftProtection");
        drafts.MapGet("/{id}/access-policy", AccessPolicyAsync).Returns<AccessPolicyDto>("GetStorageTargetDraftAccessPolicy");
        drafts.MapPost("/{id}/preflight", StartPreflightAsync).StartsOperation("StartStorageTargetDraftPreflight");
        drafts.MapPut("/{id}/acknowledgement", AcknowledgeAsync).Returns<TargetDraftDto>("AcknowledgeStorageTargetDraftChecks");
        drafts.MapPost("/{id}/save", SaveAsync).Returns<StorageTargetDto>("SaveStorageTargetDraft", StatusCodes.Status201Created).Produces<StorageTargetDto>(StatusCodes.Status200OK);
    }

    public static PreflightCheckDto CheckDto(PreflightCheck check, string providerName)
    {
        ArgumentNullException.ThrowIfNull(check);
        var extra = new Dictionary<string, string>(StringComparer.Ordinal);
        if (check.Arguments is { } arguments)
        {
            if (arguments.TryGetValue(StorageCheckArguments.Reasons, out var reasons))
            {
                extra[ReasonTextArgument] = string.Join(
                    "; ",
                    reasons.Split(PreflightArguments.Separator, StringSplitOptions.RemoveEmptyEntries).Select(StorageKindText.Reason));
            }

            if (arguments.TryGetValue(StorageCheckArguments.Code, out var code))
            {
                extra[CodeTextArgument] = DiagnosticText.Message(code);
            }
        }

        return SourceEndpoints.CheckDto(check, null, providerName, extra);
    }

    private static async Task<IResult> ListAcknowledgementsAsync(HttpContext context, string id, IStorageTargetRepository targets, IStorageTargetAcknowledgementStore acknowledgements)
    {
        await StorageTargetEndpoints.RequireAsync(targets, id, context.RequestAborted).ConfigureAwait(false);
        var list = await acknowledgements.ListAsync(id, context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(list.Select(a => new TargetAcknowledgementDto(a.Kind, a.Finding, a.AcknowledgedBy, a.AcknowledgedUtc)).ToList());
    }

    private static async Task<IResult> CreateAsync(HttpContext context, TargetDraftRequest? body, TargetDraftServices services)
    {
        var request = EndpointSupport.Require(body);
        var original = request.FromTargetId is { } targetId
            ? await services.Targets.GetStoredAsync(targetId, context.RequestAborted).ConfigureAwait(false) ?? throw EndpointSupport.NotFound()
            : null;
        var draft = services.Drafts.Create(context.User.RequireUserId());
        try
        {
            if (original is null)
            {
                await ApplyAsync(draft, request, services, context.RequestAborted).ConfigureAwait(false);
            }
            else
            {
                draft.Original = original.Target.Clone();
                draft.OriginalVersion = original.Version;
                draft.Target = original.Target.Clone();
                draft.Target.Enabled = false;
                draft.RequestedId = original.Target.Id;
                draft.Revision++;
            }
        }
        catch
        {
            services.Drafts.Remove(draft.Id);
            throw;
        }

        return TypedResults.Created("/api/v1/storage-target-drafts/" + draft.Id, await DtoAsync(context, draft, services, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> GetAsync(HttpContext context, string id, TargetDraftServices services)
    {
        var draft = Require(context, id, services);
        return TypedResults.Ok(await DtoAsync(context, draft, services, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> UpdateAsync(HttpContext context, string id, TargetDraftRequest? body, TargetDraftServices services)
    {
        var request = EndpointSupport.Require(body);
        var draft = Require(context, id, services);
        await draft.Gate.WaitAsync(context.RequestAborted).ConfigureAwait(false);
        try
        {
            await ApplyAsync(draft, request, services, context.RequestAborted).ConfigureAwait(false);
        }
        finally
        {
            draft.Gate.Release();
        }

        return TypedResults.Ok(await DtoAsync(context, draft, services, context.RequestAborted).ConfigureAwait(false));
    }

    private static Microsoft.AspNetCore.Http.HttpResults.NoContent Delete(HttpContext context, string id, TargetDraftServices services)
    {
        var draft = Require(context, id, services);
        services.Drafts.Remove(draft.Id);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> ScanHostKeyAsync(HttpContext context, string id, TargetDraftServices services)
    {
        var draft = Require(context, id, services);
        var provider = services.Providers.Resolve(draft.Target.Kind);
        if (provider is not IStorageHostKeyScanner scanner)
        {
            throw new ApiException(StatusCodes.Status409Conflict, TargetDraftCodes.HostKeyNotSupported);
        }

        var target = await RunTargetAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
        var key = await scanner.ScanHostKeyAsync(target, context.RequestAborted).ConfigureAwait(false);
        var pinned = target.GetString("hostKeyFingerprint") is { } current && string.Equals(current, key.Fingerprint, StringComparison.Ordinal);
        return TypedResults.Ok(new HostKeyDto(key.Algorithm, key.Fingerprint, key.KeyLength, pinned));
    }

    private static async Task<IResult> TestConnectionAsync(HttpContext context, string id, TargetDraftServices services)
    {
        var draft = Require(context, id, services);
        var target = await RunTargetAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
        var provider = services.Providers.Resolve(target.Kind);
        if (services.Providers.Validate(target).FirstOrDefault(d => d.IsError) is { } invalid)
        {
            return TypedResults.Ok(new TargetConnectionTestDto(false, false, 0, 0, null, DiagnosticDto.From(invalid), null));
        }

        IBackupStorage storage;
        try
        {
            storage = provider.Create(target, services.Drafts.SourceFor(draft));
        }
        catch (StorageException ex)
        {
            return TypedResults.Ok(new TargetConnectionTestDto(false, false, 0, 0, null, DiagnosticDto.Of(ex.Code), ex.Message));
        }

        await using (storage.ConfigureAwait(false))
        {
            var started = services.Time.GetTimestamp();
            var probe = await storage.ProbeAsync(context.RequestAborted).ConfigureAwait(false);
            var elapsed = (long)services.Time.GetElapsedTime(started).TotalMilliseconds;
            return TypedResults.Ok(new TargetConnectionTestDto(
                probe.Succeeded,
                probe.Reachable,
                probe.ProbeBytes,
                elapsed,
                probe.FreeBytes,
                probe.ErrorCode is { } code ? DiagnosticDto.Of(code) : null,
                probe.Succeeded ? null : probe.Detail));
        }
    }

    private static async Task<IResult> ProtectionAsync(HttpContext context, string id, TargetDraftServices services)
    {
        var draft = Require(context, id, services);
        var target = await RunTargetAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
        var provider = services.Providers.Resolve(target.Kind);
        if (provider.Description.Protection.Kind == StorageLockKind.None)
        {
            return TypedResults.Ok(Facts(StorageProtectionFacts.NotSupported));
        }

        if (services.Providers.Validate(target).FirstOrDefault(d => d.IsError) is { } invalid)
        {
            return TypedResults.Ok(Facts(new StorageProtectionFacts { Supported = true, ErrorCode = invalid.Code }));
        }

        try
        {
            var storage = provider.Create(target, services.Drafts.SourceFor(draft));
            await using (storage.ConfigureAwait(false))
            {
                var facts = storage is IStorageInspector inspector
                    ? await inspector.ReadProtectionAsync(context.RequestAborted).ConfigureAwait(false)
                    : StorageProtectionFacts.NotSupported;
                return TypedResults.Ok(Facts(facts));
            }
        }
        catch (StorageException ex)
        {
            return TypedResults.Ok(Facts(new StorageProtectionFacts { Supported = true, ErrorCode = ex.Code }));
        }
    }

    private static async Task<IResult> AccessPolicyAsync(HttpContext context, string id, TargetDraftServices services)
    {
        var draft = Require(context, id, services);
        var target = await RunTargetAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
        if (services.Providers.Resolve(target.Kind) is not IStorageAccessPolicySource source)
        {
            throw new ApiException(StatusCodes.Status409Conflict, TargetDraftCodes.AccessPolicyNotSupported);
        }

        var policy = source.DescribeAccess(target, new StorageAccessContext(services.Machine.Describe().Account));
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(new AccessPolicyDto(
            policy.MediaType,
            policy.FileName,
            policy.Content,
            policy.Scope,
            [.. policy.Notes.Select(n => ApiText.Find(n) ?? n)]));
    }

    private static async Task<IResult> StartPreflightAsync(HttpContext context, string id, TargetDraftServices services, OperationManager operations)
    {
        var draft = Require(context, id, services);
        var target = await RunTargetAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
        var provider = services.Providers.Resolve(target.Kind);
        var providerName = StorageKindText.DisplayName(provider.Kind);
        var revision = draft.Revision;
        var secrets = services.Drafts.SourceFor(draft);
        var largest = await LargestBackupAsync(services, context.RequestAborted).ConfigureAwait(false);
        var sample = await CopySampleAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
        var operation = operations.Start(
            OperationKind.Preflight,
            new OperationScope(),
            context.User.Actor(),
            "target-draft-preflight:" + draft.Id,
            ApiCodes.OperationConflict,
            async ctx =>
            {
                var progress = new SyncProgress<PreflightCheck>(check => ctx.Emit(OperationEventTypes.Check, CheckDto(check, providerName)));
                PreflightReport report;
                if (services.Providers.Validate(target).Where(d => d.IsError).ToList() is { Count: > 0 } invalid)
                {
                    var builder = new PreflightReportBuilder(progress);
                    foreach (var diagnostic in invalid)
                    {
                        builder.Add(StorageCheckKinds.SignIn, CheckStatus.Error, StorageFindings.SignInFailed, StoragePreflight.Code(diagnostic.Code), diagnostic.Field);
                    }

                    report = builder.Build(null);
                }
                else
                {
                    report = await StoragePreflight.RunAsync(
                            provider,
                            target,
                            secrets,
                            services.Time,
                            new StoragePreflightOptions { LargestBackupBytes = largest },
                            progress,
                            ctx.Token)
                        .ConfigureAwait(false);
                }

                if (report.Ready && await ExistingCopiesCheckAsync(provider, target, secrets, sample, ctx.Token).ConfigureAwait(false) is { } existing)
                {
                    progress.Report(existing);
                    report = new PreflightReport([.. report.Checks, existing], report.Environment);
                }

                draft.Checks = new DraftChecks(revision, services.Time.GetUtcNow(), report);
                return Result(report, providerName);
            });
        await EndpointSupport.AuditAsync(
                context,
                services.Audit,
                "storage-target.preflight-started",
                StorageTargetEndpoints.TargetType,
                target.Id,
                new JsonObject { ["operationId"] = operation.Id, ["draft"] = true, ["kind"] = target.Kind })
            .ConfigureAwait(false);
        return EndpointSupport.Accepted(operation);
    }

    private static async Task<IResult> AcknowledgeAsync(HttpContext context, string id, TargetAcknowledgementRequest? body, TargetDraftServices services)
    {
        var request = EndpointSupport.Require(body);
        var draft = Require(context, id, services);
        var acknowledged = request.Acknowledged ?? throw ApiException.Validation("acknowledged", ValidationCodes.Required);
        var effectiveId = EffectiveId(draft, await OtherIdsAsync(draft, services, context.RequestAborted).ConfigureAwait(false));
        var run = draft.Checks;
        if (!acknowledged)
        {
            draft.ClearAcknowledgements();
            await EndpointSupport.AuditAsync(
                    context,
                    services.Audit,
                    "storage-target.check-acknowledged",
                    StorageTargetEndpoints.TargetType,
                    effectiveId,
                    new JsonObject { ["acknowledged"] = false, ["draft"] = true })
                .ConfigureAwait(false);
            return TypedResults.Ok(await DtoAsync(context, draft, services, context.RequestAborted).ConfigureAwait(false));
        }

        var pending = run is null || run.Revision != draft.Revision ? [] : run.Report.Checks.Where(Draft.NeedsAcknowledgement).ToList();
        if (pending.Count == 0)
        {
            await EndpointSupport.AuditAsync(
                    context,
                    services.Audit,
                    "storage-target.check-acknowledged",
                    StorageTargetEndpoints.TargetType,
                    effectiveId,
                    new JsonObject { ["acknowledged"] = true, ["error"] = TargetDraftCodes.NothingToAcknowledge },
                    AuditOutcome.Failure)
                .ConfigureAwait(false);
            throw new ApiException(StatusCodes.Status409Conflict, TargetDraftCodes.NothingToAcknowledge);
        }

        foreach (var check in pending)
        {
            draft.Acknowledge(check.Kind, check.Finding);
        }

        await EndpointSupport.AuditAsync(
                context,
                services.Audit,
                "storage-target.check-acknowledged",
                StorageTargetEndpoints.TargetType,
                effectiveId,
                new JsonObject
                {
                    ["acknowledged"] = true,
                    ["draft"] = true,
                    ["checks"] = new JsonArray([.. pending.Select(c => (JsonNode?)JsonValue.Create(c.Kind + "/" + c.Finding))]),
                })
            .ConfigureAwait(false);
        return TypedResults.Ok(await DtoAsync(context, draft, services, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> SaveAsync(HttpContext context, string id, SaveDraftRequest? body, TargetDraftServices services)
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

            if (enable && draft.EnableBlockedBy(draft.Checks, TargetDraftCodes.Blocks) is { } blocked)
            {
                throw new ApiException(StatusCodes.Status409Conflict, blocked);
            }

            var target = draft.Target.Clone();
            target.Id = effectiveId;
            target.Enabled = enable;
            var actor = context.User.Actor();
            var created = await services.Targets.CreateAsync(target, actor.Name, context.RequestAborted).ConfigureAwait(false);
            var moved = services.Drafts.MoveSecrets(draft, created.Target.Id);
            var report = draft.Checks?.Revision == draft.Revision ? draft.Checks.Report : null;
            var acknowledged = report is null
                ? []
                : report.Checks.Where(c => Draft.NeedsAcknowledgement(c) && draft.IsAcknowledged(c.Kind, c.Finding))
                    .Select(c => new CheckAcknowledgement(c.Kind, c.Finding))
                    .Distinct()
                    .ToList();
            if (acknowledged.Count > 0)
            {
                await services.Acknowledgements.AddAsync(created.Target.Id, acknowledged, actor.Name, services.Time.GetUtcNow(), context.RequestAborted)
                    .ConfigureAwait(false);
            }

            await EndpointSupport.AuditAsync(
                    context,
                    services.Audit,
                    "storage-target.saved-from-draft",
                    StorageTargetEndpoints.TargetType,
                    created.Target.Id,
                    new JsonObject
                    {
                        ["kind"] = created.Target.Kind,
                        ["enabled"] = created.Target.Enabled,
                        ["secretsSet"] = new JsonArray([.. moved.Select(m => (JsonNode?)JsonValue.Create(m))]),
                        ["checksRun"] = report is not null,
                        ["checksFailed"] = report?.Errors ?? 0,
                        ["acknowledged"] = acknowledged.Count,
                    })
                .ConfigureAwait(false);
            services.Drafts.Remove(draft.Id);
            ETags.Set(context.Response, created.Version);
            return TypedResults.Created("/api/v1/storage-targets/" + created.Target.Id, StorageTargetEndpoints.ToDto(created, services.Providers, services.Secrets));
        }
        finally
        {
            draft.Gate.Release();
        }
    }

    private static async Task<IResult> SaveChangesAsync(HttpContext context, TargetDraft draft, StorageTarget original, TargetDraftServices services)
    {
        if (original.Enabled && draft.EnableBlockedBy(draft.Checks, TargetDraftCodes.Blocks) is { } blocked)
        {
            throw new ApiException(StatusCodes.Status409Conflict, blocked);
        }

        var target = draft.Target.Clone();
        target.Id = original.Id;
        target.Kind = original.Kind;
        target.Enabled = original.Enabled;
        var actor = context.User.Actor();
        var updated = await services.Targets.UpdateAsync(target, draft.OriginalVersion, actor.Name, context.RequestAborted).ConfigureAwait(false);
        var moved = services.Drafts.MoveSecrets(draft, updated.Target.Id);
        var report = draft.Checks?.Revision == draft.Revision ? draft.Checks.Report : null;
        var acknowledged = report is null
            ? []
            : report.Checks.Where(c => Draft.NeedsAcknowledgement(c) && draft.IsAcknowledged(c.Kind, c.Finding))
                .Select(c => new CheckAcknowledgement(c.Kind, c.Finding))
                .Distinct()
                .ToList();
        if (acknowledged.Count > 0)
        {
            await services.Acknowledgements.AddAsync(updated.Target.Id, acknowledged, actor.Name, services.Time.GetUtcNow(), context.RequestAborted)
                .ConfigureAwait(false);
        }

        await EndpointSupport.AuditAsync(
                context,
                services.Audit,
                "storage-target.saved-from-draft",
                StorageTargetEndpoints.TargetType,
                updated.Target.Id,
                new JsonObject
                {
                    ["kind"] = updated.Target.Kind,
                    ["enabled"] = updated.Target.Enabled,
                    ["edit"] = true,
                    ["secretsSet"] = new JsonArray([.. moved.Select(m => (JsonNode?)JsonValue.Create(m))]),
                    ["checksRun"] = report is not null,
                    ["checksFailed"] = report?.Errors ?? 0,
                    ["acknowledged"] = acknowledged.Count,
                })
            .ConfigureAwait(false);
        services.Drafts.Remove(draft.Id);
        ETags.Set(context.Response, updated.Version);
        return TypedResults.Ok(StorageTargetEndpoints.ToDto(updated, services.Providers, services.Secrets));
    }

    private static TargetDraft Require(HttpContext context, string id, TargetDraftServices services)
        => services.Drafts.Find(id, context.User.RequireUserId()) ?? throw EndpointSupport.NotFound();

    private static async Task ApplyAsync(TargetDraft draft, TargetDraftRequest request, TargetDraftServices services, CancellationToken cancellationToken)
    {
        if (request.FromTargetId is not null)
        {
            throw ApiException.Validation("fromTargetId", ApiCodes.ValueNotAllowed);
        }

        if (draft.Original is { } edited)
        {
            if (request.Kind is not null && !string.Equals(request.Kind.Trim(), edited.Kind, StringComparison.Ordinal))
            {
                throw ApiException.Validation("kind", ValidationCodes.Immutable);
            }

            if (!string.IsNullOrWhiteSpace(request.Id) && !string.Equals(request.Id.Trim(), edited.Id, StringComparison.Ordinal))
            {
                throw ApiException.Validation("id", ValidationCodes.Immutable);
            }

            request.Kind = edited.Kind;
            request.Id = edited.Id;
        }

        if (string.IsNullOrWhiteSpace(request.Kind))
        {
            throw ApiException.Validation("kind", ValidationCodes.Required);
        }

        if (!services.Providers.TryResolve(request.Kind.Trim(), out var provider))
        {
            throw ApiException.Validation("kind", StorageErrorCodes.UnknownProvider);
        }

        var errors = new List<(string, string)>();
        var name = request.Name?.Trim() ?? "";
        if (name.Length > StorageTarget.MaxNameLength)
        {
            errors.Add(("name", ValidationCodes.TooLong));
        }

        var requestedId = string.IsNullOrWhiteSpace(request.Id) ? null : request.Id.Trim();
        if (requestedId is { Length: > StorageTarget.MaxIdLength })
        {
            errors.Add(("id", ValidationCodes.TooLong));
        }

        ExternalSecretBinding.Validate(
            request.SecretReferences,
            provider.SecretNames,
            request.Secrets?.Where(p => !string.IsNullOrEmpty(p.Value)).ToDictionary(p => p.Key, p => p.Value!, StringComparer.Ordinal),
            services.ExternalSecrets,
            services.SecretSources);
        foreach (var (secret, value) in request.Secrets ?? [])
        {
            if (!provider.SecretNames.Contains(secret, StringComparer.Ordinal))
            {
                errors.Add(("secrets." + secret, ApiCodes.SecretUnknown));
            }
            else if (value is { Length: > StorageTargetEndpoints.MaxSecretLength })
            {
                errors.Add(("secrets." + secret, ValidationCodes.TooLong));
            }
        }

        if (request.BandwidthLimitBytesPerSecond is { } limit && limit < StorageTarget.MinBandwidthLimitBytesPerSecond)
        {
            errors.Add(("bandwidthLimitBytesPerSecond", ValidationCodes.OutOfRange));
        }

        if (request.BandwidthWindow is not null && request.BandwidthLimitBytesPerSecond is null)
        {
            errors.Add(("bandwidthLimitBytesPerSecond", ValidationCodes.Required));
        }

        if (request.Retry is { MaxAttempts: < 1 or > StorageRetryOptions.MaxAttemptsLimit })
        {
            errors.Add(("retry.maxAttempts", ValidationCodes.OutOfRange));
        }

        if (request.Retry is { InitialDelaySeconds: < 0 or > 3600 })
        {
            errors.Add(("retry.initialDelaySeconds", ValidationCodes.OutOfRange));
        }

        if (request.Retry is { MaxDelaySeconds: < 0 or > 3600 })
        {
            errors.Add(("retry.maxDelaySeconds", ValidationCodes.OutOfRange));
        }

        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
        }

        var settings = new JsonObject();
        foreach (var (key, value) in request.Settings ?? [])
        {
            if (value is not null && !(value is JsonValue text && text.GetValueKind() == JsonValueKind.String && string.IsNullOrWhiteSpace(text.GetValue<string>())))
            {
                settings[key] = value.DeepClone();
            }
        }

        var retry = new StorageRetryOptions();
        if (request.Retry is { } retryRequest)
        {
            retry.MaxAttempts = retryRequest.MaxAttempts ?? retry.MaxAttempts;
            retry.InitialDelay = retryRequest.InitialDelaySeconds is { } initial ? TimeSpan.FromSeconds(initial) : retry.InitialDelay;
            retry.MaxDelay = retryRequest.MaxDelaySeconds is { } max ? TimeSpan.FromSeconds(max) : retry.MaxDelay;
            if (retry.MaxDelay < retry.InitialDelay)
            {
                throw ApiException.Validation("retry.maxDelaySeconds", ValidationCodes.OutOfRange);
            }
        }

        var target = new StorageTarget
        {
            Name = name,
            Kind = provider.Kind,
            Settings = settings,
            Enabled = false,
            Retention = request.Retention is { } retention ? StorageTargetEndpoints.Retention(retention) : null,
            BandwidthLimitBytesPerSecond = request.BandwidthLimitBytesPerSecond,
            BandwidthWindow = request.BandwidthWindow is { } window ? StorageTargetEndpoints.Window(window, "bandwidthWindow") : null,
            Retry = retry,
        };

        services.Drafts.ForgetSecretsExcept(draft, provider.SecretNames);
        foreach (var (secret, value) in request.Secrets ?? [])
        {
            services.Drafts.SetSecret(draft, secret, value);
        }

        foreach (var field in ExternalSecretBinding.Apply(services.Secrets, request.SecretReferences, draft.SecretName))
        {
            draft.MarkSecret(field, set: true);
        }

        draft.Target = target;
        draft.RequestedId = requestedId;
        draft.Revision++;
        var effective = EffectiveId(draft, await OtherIdsAsync(draft, services, cancellationToken).ConfigureAwait(false));
        target.Id = IdProblem(effective, []) is null ? effective : FallbackTargetId;
    }

    private static async Task<StorageTarget> RunTargetAsync(TargetDraft draft, TargetDraftServices services, CancellationToken cancellationToken)
    {
        var existing = await OtherIdsAsync(draft, services, cancellationToken).ConfigureAwait(false);
        var target = draft.Target.Clone();
        var effective = EffectiveId(draft, existing);
        target.Id = IdProblem(effective, []) is null ? effective : FallbackTargetId;
        if (string.IsNullOrEmpty(target.Kind))
        {
            throw ApiException.Validation("kind", ValidationCodes.Required);
        }

        return target;
    }

    private static async Task<IReadOnlyList<string>> OtherIdsAsync(TargetDraft draft, TargetDraftServices services, CancellationToken cancellationToken)
    {
        var all = await ExistingIdsAsync(services, cancellationToken).ConfigureAwait(false);
        return draft.Original is { } edited ? [.. all.Where(id => !string.Equals(id, edited.Id, StringComparison.OrdinalIgnoreCase))] : all;
    }

    internal const int ExistingCopySample = 3;

    internal static async Task<PreflightCheck?> ExistingCopiesCheckAsync(
        IStorageProvider provider,
        StorageTarget target,
        IStorageSecretSource secrets,
        IReadOnlyList<Core.Catalog.CatalogCopy> sample,
        CancellationToken cancellationToken)
    {
        if (sample.Count == 0)
        {
            return null;
        }

        var found = 0;
        string? failure = null;
        try
        {
            var storage = provider.Create(target, secrets);
            await using (storage.ConfigureAwait(false))
            {
                foreach (var copy in sample)
                {
                    if (await storage.StatAsync(copy.ManifestKey, cancellationToken).ConfigureAwait(false) is not null)
                    {
                        found++;
                    }
                }
            }
        }
        catch (StorageException ex)
        {
            failure = ex.Code;
        }

        var arguments = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["found"] = found.ToString(CultureInfo.InvariantCulture),
            ["checked"] = sample.Count.ToString(CultureInfo.InvariantCulture),
        };
        if (failure is not null)
        {
            arguments["code"] = failure;
        }

        return found == sample.Count
            ? new PreflightCheck(StorageCheckKinds.ExistingCopies, CheckStatus.Ok, StorageFindings.ExistingCopiesFound, arguments)
            : found > 0
                ? new PreflightCheck(StorageCheckKinds.ExistingCopies, CheckStatus.Warning, StorageFindings.ExistingCopiesPartial, arguments)
                : new PreflightCheck(StorageCheckKinds.ExistingCopies, CheckStatus.Error, StorageFindings.ExistingCopiesMissing, arguments);
    }

    private static async Task<IReadOnlyList<Core.Catalog.CatalogCopy>> CopySampleAsync(TargetDraft draft, TargetDraftServices services, CancellationToken cancellationToken)
    {
        if (draft.Original is not { } original)
        {
            return [];
        }

        var page = await services.CatalogReader.QueryAsync(
                new Laganor.Persistence.Catalog.ArtifactQuery { TargetId = original.Id, CopyState = Core.Catalog.CopyState.Committed, Limit = ExistingCopySample },
                cancellationToken)
            .ConfigureAwait(false);
        return [.. page.Items.SelectMany(a => a.Copies).Where(c => c.TargetId == original.Id && c.State == Core.Catalog.CopyState.Committed).Take(ExistingCopySample)];
    }

    private static async Task<IReadOnlyList<string>> ExistingIdsAsync(TargetDraftServices services, CancellationToken cancellationToken)
    {
        var list = await services.Targets.ListStoredAsync(cancellationToken).ConfigureAwait(false);
        return [.. list.Select(t => t.Target.Id)];
    }

    private static string EffectiveId(TargetDraft draft, IReadOnlyList<string> existing)
    {
        if (draft.RequestedId is { } requested)
        {
            return requested;
        }

        var id = ServerProfile.MakeId(string.IsNullOrWhiteSpace(draft.Target.Name) ? FallbackTargetId : draft.Target.Name, existing);
        return id == ServerProfile.FallbackId ? ServerProfile.MakeId(FallbackTargetId, existing) : id;
    }

    private static string? IdProblem(string id, IReadOnlyList<string> existing)
    {
        if (id.Length > StorageTarget.MaxIdLength)
        {
            return ValidationCodes.TooLong;
        }

        if (!StorageTarget.IsValidId(id))
        {
            return ValidationCodes.InvalidFormat;
        }

        return existing.Contains(id, StringComparer.OrdinalIgnoreCase) ? PersistenceErrors.AlreadyExists : null;
    }

    private static async Task<long?> LargestBackupAsync(TargetDraftServices services, CancellationToken cancellationToken)
    {
        var entries = await services.Catalog.ListAsync(new CatalogQuery { States = [CopyState.Committed] }, cancellationToken).ConfigureAwait(false);
        return entries.Count == 0 ? null : entries.Max(e => e.Copy.CiphertextSize > 0 ? e.Copy.CiphertextSize : e.Artifact.PlaintextSize);
    }

    private static PreflightResultDto Result(PreflightReport report, string providerName)
        => new(report.Ready, report.Errors, report.Warnings, [.. report.Checks.Select(c => CheckDto(c, providerName))]);

    private static ProtectionFactsDto Facts(StorageProtectionFacts facts)
        => new(
            facts.Supported,
            facts.Reachable,
            facts.Versioning,
            facts.LockEnabled,
            facts.DefaultRetentionMode,
            facts.DefaultRetentionDays,
            facts.ContainerPolicy,
            facts.LegalHold,
            facts.ErrorCode is { } code ? DiagnosticDto.Of(code) : null);

    private static async Task<TargetDraftDto> DtoAsync(HttpContext context, TargetDraft draft, TargetDraftServices services, CancellationToken cancellationToken)
    {
        var existing = await OtherIdsAsync(draft, services, cancellationToken).ConfigureAwait(false);
        var effective = EffectiveId(draft, existing);
        var target = draft.Target;
        var providerName = StorageKindText.DisplayName(target.Kind);
        DraftChecksDto? checks = null;
        if (draft.Checks is { } run)
        {
            checks = new DraftChecksDto(run.RunUtc, run.Revision == draft.Revision, run.Report.Errors, run.Report.Warnings, Result(run.Report, providerName));
        }

        var names = services.Providers.TryResolve(target.Kind, out var provider) ? provider.SecretNames : [];
        var pending = draft.Checks is { } current && current.Revision == draft.Revision
            ? current.Report.Checks.Where(Draft.NeedsAcknowledgement).ToList()
            : [];
        var blocked = draft.EnableBlockedBy(draft.Checks, TargetDraftCodes.Blocks);
        var validationTarget = target.Clone();
        validationTarget.Id = IdProblem(effective, []) is null ? effective : FallbackTargetId;
        return new TargetDraftDto(
            draft.Id,
            target.Kind,
            target.Name,
            draft.RequestedId,
            effective,
            IdProblem(effective, existing),
            (JsonObject)target.Settings.DeepClone(),
            [
                .. names.Select(n => new SecretStateDto(n, draft.SecretsSet.Contains(n))
                {
                    Reference = ExternalSecretBinding.Dto((services.Secrets as IExternalSecretReferences)?.Find(
                        draft.SecretsSet.Contains(n) || draft.Original is null ? draft.SecretName(n) : StorageSecretNames.For(draft.Original.Id, n))),
                }),
            ],
            StorageTargetEndpoints.RetentionDto(target.Retention),
            target.BandwidthLimitBytesPerSecond,
            StorageTargetEndpoints.WindowDto(target.BandwidthWindow),
            new RetryDto(target.Retry.MaxAttempts, target.Retry.InitialDelay.TotalSeconds, target.Retry.MaxDelay.TotalSeconds),
            [.. services.Providers.Validate(validationTarget).Select(DiagnosticDto.From)],
            services.Options.CurrentValue.Schedule.TimeZone,
            draft.Revision,
            services.Drafts.ExpiresUtc(draft),
            checks,
            pending.Count > 0 && pending.All(c => draft.IsAcknowledged(c.Kind, c.Finding)),
            [.. draft.Acknowledged.OrderBy(a => a.Kind, StringComparer.Ordinal).ThenBy(a => a.Finding, StringComparer.Ordinal).Select(a => new DraftAcknowledgementDto(a.Kind, a.Finding))],
            blocked is null,
            blocked)
        {
            EditsTargetId = draft.Original?.Id,
            TargetEnabled = draft.Original?.Enabled ?? false,
            Authorization = !string.IsNullOrEmpty(target.Kind) && services.Providers.TryResolve(target.Kind, out var authorizing) && authorizing is IStorageAuthorizer authorizer
                ? new StorageAuthorizationStateDto(
                    StorageAuthorizationEndpoints.RedirectUri(context.Request, target.Kind),
                    draft.SecretsSet.Contains(authorizer.AuthorizationSecret)
                        || (draft.Original is { } stored && services.Secrets.Exists(StorageSecretNames.For(stored.Id, authorizer.AuthorizationSecret))))
                {
                    Failure = draft.AuthorizationFailure is { } failure ? DiagnosticDto.From(new StorageDiagnostic(failure)) : null,
                }
                : null,
            StoredSecrets = draft.Original is { } original ? [.. names.Where(n => services.Secrets.Exists(StorageSecretNames.For(original.Id, n)))] : null,
            CommittedCopies = draft.Original is { } edited ? await services.CatalogReader.CountLiveCopiesOnTargetAsync(edited.Id, cancellationToken).ConfigureAwait(false) : 0,
        };
    }
}

public sealed class TargetDraftServices
{
    public TargetDraftServices(
        TargetDraftStore drafts,
        IStorageProviderRegistry providers,
        IStorageTargetRepository targets,
        IStorageTargetAcknowledgementStore acknowledgements,
        IBackupCatalog catalog,
        ISecretStore secrets,
        IMachineFacts machine,
        IOptionsMonitor<LaganorOptions> options,
        AuditWriter audit,
        TimeProvider time,
        Laganor.Persistence.Catalog.ICatalogReader catalogReader,
        IExternalSecretDirectory externalSecrets,
        ISecretSourceProviderRegistry secretSources)
    {
        CatalogReader = catalogReader;
        ExternalSecrets = externalSecrets;
        SecretSources = secretSources;
        Drafts = drafts;
        Providers = providers;
        Targets = targets;
        Acknowledgements = acknowledgements;
        Catalog = catalog;
        Secrets = secrets;
        Machine = machine;
        Options = options;
        Audit = audit;
        Time = time;
    }

    public Laganor.Persistence.Catalog.ICatalogReader CatalogReader { get; }

    public IExternalSecretDirectory ExternalSecrets { get; }

    public ISecretSourceProviderRegistry SecretSources { get; }

    public TargetDraftStore Drafts { get; }

    public IStorageProviderRegistry Providers { get; }

    public IStorageTargetRepository Targets { get; }

    public IStorageTargetAcknowledgementStore Acknowledgements { get; }

    public IBackupCatalog Catalog { get; }

    public ISecretStore Secrets { get; }

    public IMachineFacts Machine { get; }

    public IOptionsMonitor<LaganorOptions> Options { get; }

    public AuditWriter Audit { get; }

    public TimeProvider Time { get; }
}
