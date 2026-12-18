using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Laganor.Core.Auditing;
using Laganor.Core.Storage;
using Laganor.Core.Secrets;
using Laganor.Persistence;
using Laganor.Persistence.Catalog;
using Laganor.Persistence.Targets;
using Laganor.Server.Identity;
using Laganor.Server.Operations;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Laganor.Server.Api;

public static class StorageTargetEndpoints
{
    public const string TargetType = "storage-target";
    public const int MaxSecretLength = 16 * 1024;

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        var targets = api.MapGroup("/storage-targets");
        targets.MapGet("/", ListAsync).RequireAuthorization(Policies.Read).Returns<IReadOnlyList<StorageTargetDto>>("ListStorageTargets");
        targets.MapPost("/", CreateAsync).RequireAuthorization(Policies.Administer).Returns<StorageTargetDto>("CreateStorageTarget", StatusCodes.Status201Created);
        targets.MapPost("/validate", ValidateUnsaved).RequireAuthorization(Policies.Operate).Returns<ValidationResultDto>("ValidateUnsavedStorageTarget");
        targets.MapGet("/{id}", GetAsync).RequireAuthorization(Policies.Read).Returns<StorageTargetDto>("GetStorageTarget");
        targets.MapPut("/{id}", UpdateAsync).RequireAuthorization(Policies.Administer).Returns<StorageTargetDto>("UpdateStorageTarget");
        targets.MapDelete("/{id}", DeleteAsync).RequireAuthorization(Policies.Administer).ReturnsNothing("DeleteStorageTarget");
        targets.MapPost("/{id}/enable", (HttpContext c, string id, IStorageTargetRepository r, IStorageProviderRegistry p, ISecretStore s) => SetEnabledAsync(c, id, true, r, p, s))
            .RequireAuthorization(Policies.Administer).Returns<StorageTargetDto>("EnableStorageTarget");
        targets.MapPost("/{id}/disable", (HttpContext c, string id, IStorageTargetRepository r, IStorageProviderRegistry p, ISecretStore s) => SetEnabledAsync(c, id, false, r, p, s))
            .RequireAuthorization(Policies.Administer).Returns<StorageTargetDto>("DisableStorageTarget");
        targets.MapPost("/{id}/validate", ValidateSavedAsync).RequireAuthorization(Policies.Operate).Returns<ValidationResultDto>("ValidateStorageTarget");
        targets.MapPost("/{id}/probe", StartProbeAsync).RequireAuthorization(Policies.Operate).StartsOperation("StartStorageProbe");
        targets.MapGet("/{id}/access-policy", AccessPolicyAsync).RequireAuthorization(Policies.Administer).Returns<AccessPolicyDto>("GetStorageTargetAccessPolicy");
    }

    private static async Task<IResult> AccessPolicyAsync(HttpContext context, string id, IStorageTargetRepository targets, IStorageProviderRegistry providers, Laganor.Core.Platform.IMachineFacts machine)
    {
        var stored = await RequireAsync(targets, id, context.RequestAborted).ConfigureAwait(false);
        if (providers.Resolve(stored.Target.Kind) is not IStorageAccessPolicySource source)
        {
            throw new ApiException(StatusCodes.Status409Conflict, TargetDraftCodes.AccessPolicyNotSupported);
        }

        var policy = source.DescribeAccess(stored.Target, new StorageAccessContext(machine.Describe().Account));
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(new AccessPolicyDto(policy.MediaType, policy.FileName, policy.Content, policy.Scope, [.. policy.Notes.Select(n => ApiText.Find(n) ?? n)]));
    }

    public static async Task<StoredStorageTarget> RequireAsync(IStorageTargetRepository targets, string id, CancellationToken cancellationToken)
        => await targets.GetStoredAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EndpointSupport.NotFound();

    public static StorageTargetDto ToDto(StoredStorageTarget stored, IStorageProviderRegistry providers, ISecretStore secrets)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(secrets);
        var target = stored.Target;
        var names = providers.TryResolve(target.Kind, out var provider) ? provider.SecretNames : [];
        return new StorageTargetDto(
            target.Id,
            target.Name,
            target.Kind,
            target.Enabled,
            (JsonObject)target.Settings.DeepClone(),
            RetentionDto(target.Retention),
            target.BandwidthLimitBytesPerSecond,
            WindowDto(target.BandwidthWindow),
            new RetryDto(target.Retry.MaxAttempts, target.Retry.InitialDelay.TotalSeconds, target.Retry.MaxDelay.TotalSeconds),
            [.. names.Select(n => ExternalSecretBinding.State(secrets, n, StorageSecretNames.For(target.Id, n)))],
            [.. providers.Validate(target).Where(d => !d.IsError).Select(DiagnosticDto.From)],
            stored.CreatedUtc,
            stored.UpdatedUtc,
            stored.Version)
        {
            DatabaseServerCanWrite = providers.DescribeForServerWrite(target) is not null,
        };
    }

    private static async Task<IResult> ListAsync(HttpContext context, IStorageTargetRepository targets, IStorageProviderRegistry providers, ISecretStore secrets)
    {
        var list = await targets.ListStoredAsync(context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(list.OrderBy(t => t.Target.Id, StringComparer.Ordinal).Select(t => ToDto(t, providers, secrets)).ToList());
    }

    private static async Task<IResult> GetAsync(HttpContext context, string id, IStorageTargetRepository targets, IStorageProviderRegistry providers, ISecretStore secrets)
    {
        var stored = await RequireAsync(targets, id, context.RequestAborted).ConfigureAwait(false);
        ETags.Set(context.Response, stored.Version);
        return TypedResults.Ok(ToDto(stored, providers, secrets));
    }

    private static async Task<IResult> CreateAsync(
        HttpContext context,
        StorageTargetRequest? body,
        IStorageTargetRepository targets,
        IStorageProviderRegistry providers,
        ISecretStore secrets)
    {
        var request = EndpointSupport.Require(body);
        var existing = await targets.ListStoredAsync(context.RequestAborted).ConfigureAwait(false);
        var target = Build(request, null);
        target.Id = string.IsNullOrWhiteSpace(request.Id)
            ? Laganor.Core.Configuration.ServerProfile.MakeId(request.Name, existing.Select(t => t.Target.Id))
            : request.Id.Trim();
        ValidateSecrets(context, request, providers, target.Kind);
        var created = await targets.CreateAsync(target, context.User.Actor().Name, context.RequestAborted).ConfigureAwait(false);
        await ApplySecretsAsync(context, request, created.Target, targets, secrets).ConfigureAwait(false);
        ETags.Set(context.Response, created.Version);
        return TypedResults.Created($"/api/v1/storage-targets/{created.Target.Id}", ToDto(created, providers, secrets));
    }

    private static async Task<IResult> UpdateAsync(
        HttpContext context,
        string id,
        StorageTargetRequest? body,
        IStorageTargetRepository targets,
        IStorageProviderRegistry providers,
        ISecretStore secrets)
    {
        var request = EndpointSupport.Require(body);
        var version = ETags.RequireIfMatch(context.Request);
        var current = await RequireAsync(targets, id, context.RequestAborted).ConfigureAwait(false);
        if (request.Id is not null && !string.Equals(request.Id, id, StringComparison.Ordinal))
        {
            throw ApiException.Validation("id", ValidationCodes.Immutable);
        }

        var target = Build(request, current.Target);
        target.Id = id;
        ValidateSecrets(context, request, providers, target.Kind);
        var updated = await targets.UpdateAsync(target, version, context.User.Actor().Name, context.RequestAborted).ConfigureAwait(false);
        await ApplySecretsAsync(context, request, updated.Target, targets, secrets).ConfigureAwait(false);
        ETags.Set(context.Response, updated.Version);
        return TypedResults.Ok(ToDto(updated, providers, secrets));
    }

    private static async Task<IResult> DeleteAsync(
        HttpContext context,
        string id,
        bool? force,
        IStorageTargetRepository targets,
        ICatalogReader catalog,
        IAuditRecorder recorder)
    {
        var version = ETags.RequireIfMatch(context.Request);
        var current = await RequireAsync(targets, id, context.RequestAborted).ConfigureAwait(false);
        if (current.Version != version)
        {
            throw new ApiException(StatusCodes.Status412PreconditionFailed, ApiCodes.PreconditionFailed);
        }

        var copies = await catalog.CountLiveCopiesOnTargetAsync(id, context.RequestAborted).ConfigureAwait(false);
        if (copies > 0 && force != true)
        {
            throw new ApiException(StatusCodes.Status409Conflict, ApiCodes.TargetHasCopies);
        }

        var actor = context.User.Actor();
        if (copies > 0)
        {
            var marked = await catalog.MarkCopiesOfTargetAsync(id, StorageErrorCodes.TargetDeleted, context.RequestAborted).ConfigureAwait(false);
            await recorder.RecordAsync(
                    new AuditEvent(Laganor.Core.Auditing.AuditActions.CatalogCopiesMarked)
                    {
                        ActorId = actor.Id,
                        ActorName = actor.Name,
                        TargetType = AuditTargetTypes.StorageTarget,
                        TargetId = id,
                        Detail = new Dictionary<string, string?>(StringComparer.Ordinal)
                        {
                            ["copies"] = marked.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ["state"] = "missing",
                            ["reason"] = StorageErrorCodes.TargetDeleted,
                        },
                    },
                    context.RequestAborted)
                .ConfigureAwait(false);
        }

        await targets.DeleteAsync(id, version, actor.Name, context.RequestAborted).ConfigureAwait(false);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> SetEnabledAsync(
        HttpContext context,
        string id,
        bool enabled,
        IStorageTargetRepository targets,
        IStorageProviderRegistry providers,
        ISecretStore secrets)
    {
        var version = ETags.RequireIfMatch(context.Request);
        var updated = await targets.SetEnabledAsync(id, enabled, version, context.User.Actor().Name, context.RequestAborted).ConfigureAwait(false);
        ETags.Set(context.Response, updated.Version);
        return TypedResults.Ok(ToDto(updated, providers, secrets));
    }

    private static Ok<ValidationResultDto> ValidateUnsaved(StorageTargetRequest? body, IStorageProviderRegistry providers)
    {
        var request = EndpointSupport.Require(body);
        var target = Build(request, null);
        target.Id = string.IsNullOrWhiteSpace(request.Id) ? "unsaved" : request.Id.Trim();
        return TypedResults.Ok(Validate(target, providers));
    }

    private static async Task<IResult> ValidateSavedAsync(HttpContext context, string id, IStorageTargetRepository targets, IStorageProviderRegistry providers)
    {
        var stored = await RequireAsync(targets, id, context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(Validate(stored.Target, providers));
    }

    private static ValidationResultDto Validate(StorageTarget target, IStorageProviderRegistry providers)
    {
        var diagnostics = providers.Validate(target);
        return new ValidationResultDto(!diagnostics.Any(d => d.IsError), [.. diagnostics.Select(DiagnosticDto.From)]);
    }

    private static async Task<IResult> StartProbeAsync(
        HttpContext context,
        string id,
        IStorageTargetRepository targets,
        IStorageProviderRegistry providers,
        OperationManager operations,
        AuditWriter audit)
    {
        var stored = await RequireAsync(targets, id, context.RequestAborted).ConfigureAwait(false);
        var target = stored.Target;
        var operation = operations.Start(
            OperationKind.Probe,
            new OperationScope(TargetId: id),
            context.User.Actor(),
            "probe:" + id,
            ApiCodes.OperationConflict,
            async ctx =>
            {
                var storage = providers.Create(target);
                await using (storage.ConfigureAwait(false))
                {
                    var probe = await storage.ProbeAsync(ctx.Token).ConfigureAwait(false);
                    var result = new ProbeResultDto(
                        probe.Succeeded,
                        probe.Reachable,
                        probe.CanWrite,
                        probe.CanRead,
                        probe.CanDelete,
                        probe.FreeBytes,
                        probe.ErrorCode is { } code ? DiagnosticDto.Of(code) : null);
                    return probe.Succeeded ? result : throw new OperationFailedException(probe.ErrorCode ?? StorageErrorCodes.ProbeFailed, result);
                }
            });
        await EndpointSupport.AuditAsync(context, audit, "storage-target.probe-started", TargetType, id, new JsonObject { ["operationId"] = operation.Id })
            .ConfigureAwait(false);
        return EndpointSupport.Accepted(operation);
    }

    private static StorageTarget Build(StorageTargetRequest request, StorageTarget? current)
    {
        var target = current?.Clone() ?? new StorageTarget();
        target.Name = request.Name ?? target.Name;
        target.Kind = request.Kind?.Trim() ?? target.Kind;
        target.Enabled = request.Enabled ?? target.Enabled;
        target.Settings = request.Settings is { } settings ? (JsonObject)settings.DeepClone() : target.Settings;
        if (request.Retention is { } retention)
        {
            target.Retention = Retention(retention);
        }
        else if (current is null)
        {
            target.Retention = null;
        }

        target.BandwidthLimitBytesPerSecond = request.BandwidthLimitBytesPerSecond ?? (current is null ? null : target.BandwidthLimitBytesPerSecond);
        if (request.BandwidthWindow is { } window)
        {
            target.BandwidthWindow = Window(window, "bandwidthWindow");
        }
        else if (current is null)
        {
            target.BandwidthWindow = null;
        }
        if (request.Retry is { } retry)
        {
            var errors = new List<(string, string)>();
            if (retry.InitialDelaySeconds is < 0 or > 3600)
            {
                errors.Add(("retry.initialDelaySeconds", ValidationCodes.OutOfRange));
            }

            if (retry.MaxDelaySeconds is < 0 or > 3600)
            {
                errors.Add(("retry.maxDelaySeconds", ValidationCodes.OutOfRange));
            }

            if (errors.Count > 0)
            {
                throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
            }

            target.Retry = new StorageRetryOptions
            {
                MaxAttempts = retry.MaxAttempts ?? target.Retry.MaxAttempts,
                InitialDelay = retry.InitialDelaySeconds is { } initial ? TimeSpan.FromSeconds(initial) : target.Retry.InitialDelay,
                MaxDelay = retry.MaxDelaySeconds is { } max ? TimeSpan.FromSeconds(max) : target.Retry.MaxDelay,
            };
        }

        return target;
    }

    public static RetentionPolicyDto? RetentionDto(StorageRetentionPolicy? retention)
        => retention is null
            ? null
            : new RetentionPolicyDto(retention.Days, retention.KeepLastPerUnit, retention.KeepDaily, retention.KeepWeekly, retention.KeepMonthly, retention.KeepYearly, retention.KeepPerDay);

    public static BandwidthWindowDto? WindowDto(BandwidthWindow? window)
        => window is null
            ? null
            : new BandwidthWindowDto(
                [.. window.Days.Order()],
                window.From.ToString("HH:mm", CultureInfo.InvariantCulture),
                window.To.ToString("HH:mm", CultureInfo.InvariantCulture));

    public static StorageRetentionPolicy Retention(RetentionPolicyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var tiered = request.KeepDaily is not null || request.KeepWeekly is not null || request.KeepMonthly is not null || request.KeepYearly is not null;
        var policy = tiered
            ? new StorageRetentionPolicy
            {
                KeepDaily = request.KeepDaily ?? 0,
                KeepPerDay = request.KeepPerDay ?? 1,
                KeepWeekly = request.KeepWeekly ?? 0,
                KeepMonthly = request.KeepMonthly ?? 0,
                KeepYearly = request.KeepYearly ?? 0,
            }
            : new StorageRetentionPolicy { Days = request.Days ?? 14, KeepLastPerUnit = request.KeepLastPerUnit ?? 7 };
        if (!policy.IsValid)
        {
            var errors = new List<(string, string)>();
            foreach (var (field, value, max) in new[]
                     {
                         ("retention.keepDaily", policy.KeepDaily, StorageRetentionPolicy.MaxKeepDaily),
                         ("retention.keepWeekly", policy.KeepWeekly, StorageRetentionPolicy.MaxKeepWeekly),
                         ("retention.keepMonthly", policy.KeepMonthly, StorageRetentionPolicy.MaxKeepMonthly),
                         ("retention.keepYearly", policy.KeepYearly, StorageRetentionPolicy.MaxKeepYearly),
                     })
            {
                if (value is < 0 || value > max)
                {
                    errors.Add((field, ValidationCodes.OutOfRange));
                }
            }

            if (policy.KeepPerDay is < 1 or > StorageRetentionPolicy.MaxKeepPerDay)
            {
                errors.Add(("retention.keepPerDay", ValidationCodes.OutOfRange));
            }

            if (errors.Count == 0)
            {
                errors.Add(("retention", ValidationCodes.OutOfRange));
            }

            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
        }

        return policy;
    }

    public static BandwidthWindow Window(BandwidthWindowRequest request, string field)
    {
        ArgumentNullException.ThrowIfNull(request);
        var errors = new List<(string, string)>();
        var days = request.Days ?? [];
        if (days.Count == 0 || days.Distinct().Count() != days.Count || !days.All(Enum.IsDefined))
        {
            errors.Add((field + ".days", days.Count == 0 ? ValidationCodes.Required : ValidationCodes.InvalidFormat));
        }

        var from = ParseTime(request.From);
        var to = ParseTime(request.To);
        if (from is null)
        {
            errors.Add((field + ".from", string.IsNullOrWhiteSpace(request.From) ? ValidationCodes.Required : ValidationCodes.InvalidFormat));
        }

        if (to is null)
        {
            errors.Add((field + ".to", string.IsNullOrWhiteSpace(request.To) ? ValidationCodes.Required : ValidationCodes.InvalidFormat));
        }
        else if (from == to)
        {
            errors.Add((field + ".to", ValidationCodes.OutOfRange));
        }

        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
        }

        return new BandwidthWindow { Days = [.. days.Order()], From = from!.Value, To = to!.Value };
    }

    private static TimeOnly? ParseTime(string? value)
        => TimeOnly.TryParseExact(value?.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;

    private static void ValidateSecrets(HttpContext context, StorageTargetRequest request, IStorageProviderRegistry providers, string kind)
    {
        var allowed = providers.TryResolve(kind, out var provider) ? provider.SecretNames : [];
        ExternalSecretBinding.Validate(
            context,
            request.SecretReferences,
            allowed,
            request.Secrets?.Where(p => !string.IsNullOrEmpty(p.Value)).ToDictionary(p => p.Key, p => p.Value!, StringComparer.Ordinal));
        if (request.Secrets is not { Count: > 0 } secrets)
        {
            return;
        }

        var errors = new List<(string, string)>();
        foreach (var (name, value) in secrets)
        {
            if (!allowed.Contains(name, StringComparer.Ordinal))
            {
                errors.Add(("secrets." + name, ApiCodes.SecretUnknown));
            }
            else if (value is { Length: > MaxSecretLength })
            {
                errors.Add(("secrets." + name, ValidationCodes.TooLong));
            }
        }

        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
        }
    }

    private static async Task ApplySecretsAsync(
        HttpContext context,
        StorageTargetRequest request,
        StorageTarget target,
        IStorageTargetRepository targets,
        ISecretStore secrets)
    {
        ExternalSecretBinding.Apply(secrets, request.SecretReferences, field => StorageSecretNames.For(target.Id, field));
        if (request.Secrets is not { Count: > 0 } values)
        {
            return;
        }

        foreach (var (name, value) in values)
        {
            if (string.IsNullOrEmpty(value))
            {
                secrets.Delete(StorageSecretNames.For(target.Id, name));
                continue;
            }

            var bytes = Encoding.UTF8.GetBytes(value);
            try
            {
                await targets.SetSecretAsync(target.Id, name, bytes, context.User.Actor().Name, context.RequestAborted).ConfigureAwait(false);
            }
            finally
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }
}
