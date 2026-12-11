using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Secrets.External;
using Laganor.Persistence.Secrets;
using Laganor.Persistence.Transfer;
using Laganor.Server.Identity;

namespace Laganor.Server.Api;

public sealed record SecretSourceFieldDto(
    string Name,
    SecretSourceFieldKind Kind,
    bool Required,
    string? Default,
    IReadOnlyList<string> Choices,
    bool Secret,
    bool Advanced,
    string? VisibleWhen);

public sealed record SecretSourceKindDto(string Kind, IReadOnlyList<SecretSourceFieldDto> Fields, bool PathHasVersion, bool FieldRequired);

public sealed record SecretSourceOptionsDto(
    IReadOnlyList<SecretSourceKindDto> Kinds,
    int DefaultRefreshMinutes,
    int MinRefreshMinutes,
    int MaxRefreshMinutes,
    int DefaultMaxStaleHours,
    int MaxMaxStaleHours);

public sealed record SecretSourceDto(
    string Id,
    string Name,
    string Kind,
    bool Enabled,
    int RefreshMinutes,
    int MaxStaleHours,
    JsonObject Settings,
    IReadOnlyList<SecretStateDto> Secrets,
    int References,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    long Version);

public sealed class SecretSourceRequest
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public string? Kind { get; set; }

    public bool? Enabled { get; set; }

    public int? RefreshMinutes { get; set; }

    public int? MaxStaleHours { get; set; }

    public JsonObject? Settings { get; set; }

    public IReadOnlyDictionary<string, string>? Secrets { get; set; }
}

public sealed class SecretProbeRequest
{
    public string? SourceId { get; set; }

    public SecretSourceRequest? Source { get; set; }

    public string? Path { get; set; }

    public string? Field { get; set; }
}

public sealed record SecretProbeDto(bool Found, int Length, string? Version, string? ErrorCode, string? ErrorMessage)
{
    public string? ErrorFix { get; init; }
}

public sealed record ExternalSecretDto(
    string SecretName,
    string SourceId,
    string Path,
    string? Field,
    string? OwnerType,
    string? OwnerId,
    string? OwnerName,
    string? OwnerKind,
    string? OwnerField,
    bool Available,
    bool Stale,
    string? Version,
    DateTimeOffset? FetchedUtc,
    DateTimeOffset? LastAttemptUtc,
    string? ErrorCode,
    string? ErrorMessage);

public static class SecretSourceEndpoints
{
    public const string SourceType = "secret-source";

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        api.MapGet("/secret-source-options", Options).RequireAuthorization(Policies.Read).Returns<SecretSourceOptionsDto>("GetSecretSourceOptions");
        api.MapGet("/external-secrets", ListExternalAsync).RequireAuthorization(Policies.Read).Returns<IReadOnlyList<ExternalSecretDto>>("ListExternalSecrets");
        api.MapPost("/external-secrets/refresh", RefreshAsync).RequireAuthorization(Policies.Administer).Returns<IReadOnlyList<ExternalSecretDto>>("RefreshExternalSecrets");

        var sources = api.MapGroup("/secret-sources");
        sources.MapGet("/", ListAsync).RequireAuthorization(Policies.Read).Returns<IReadOnlyList<SecretSourceDto>>("ListSecretSources");
        sources.MapPost("/", CreateAsync).RequireAuthorization(Policies.Administer).Returns<SecretSourceDto>("CreateSecretSource", StatusCodes.Status201Created);
        sources.MapPost("/probe", ProbeAsync).RequireAuthorization(Policies.Administer).Returns<SecretProbeDto>("ProbeExternalSecret");
        sources.MapGet("/{id}", GetAsync).RequireAuthorization(Policies.Read).Returns<SecretSourceDto>("GetSecretSource");
        sources.MapPut("/{id}", UpdateAsync).RequireAuthorization(Policies.Administer).Returns<SecretSourceDto>("UpdateSecretSource");
        sources.MapDelete("/{id}", DeleteAsync).RequireAuthorization(Policies.Administer).ReturnsNothing("DeleteSecretSource");
    }

    private static Microsoft.AspNetCore.Http.HttpResults.Ok<SecretSourceOptionsDto> Options(ISecretSourceProviderRegistry providers)
        => TypedResults.Ok(new SecretSourceOptionsDto(
            [
                .. providers.Providers.Select(p => new SecretSourceKindDto(
                    p.Kind,
                    [.. p.Description.Fields.Select(f => new SecretSourceFieldDto(f.Name, f.Kind, f.Required, f.Default, f.Choices, f.IsSecret, f.Advanced, f.VisibleWhen))],
                    p.Description.PathHasVersion,
                    p.Description.FieldRequired)),
            ],
            SecretSource.DefaultRefreshMinutes,
            SecretSource.MinRefreshMinutes,
            SecretSource.MaxRefreshMinutes,
            SecretSource.DefaultMaxStaleHours,
            SecretSource.MaxMaxStaleHours));

    private static async Task<IResult> ListAsync(HttpContext context, ISecretSourceRepository sources)
    {
        var stored = await sources.ListStoredAsync(context.RequestAborted).ConfigureAwait(false);
        var references = sources.References();
        return TypedResults.Ok(stored.Select(s => ToDto(s, sources, references)).ToList());
    }

    private static async Task<IResult> GetAsync(HttpContext context, string id, ISecretSourceRepository sources)
    {
        var stored = await RequireAsync(sources, id, context.RequestAborted).ConfigureAwait(false);
        ETags.Set(context.Response, stored.Version);
        return TypedResults.Ok(ToDto(stored, sources, sources.References()));
    }

    private static async Task<IResult> CreateAsync(HttpContext context, SecretSourceRequest? body, ISecretSourceRepository sources)
    {
        var request = EndpointSupport.Require(body);
        var existing = await sources.ListStoredAsync(context.RequestAborted).ConfigureAwait(false);
        var source = Build(request, null);
        source.Id = string.IsNullOrWhiteSpace(request.Id)
            ? ServerProfile.MakeId(request.Name ?? "", existing.Select(s => s.Source.Id))
            : request.Id.Trim();
        var created = await sources.CreateAsync(source, request.Secrets, context.User.Actor().Name, context.RequestAborted).ConfigureAwait(false);
        ETags.Set(context.Response, created.Version);
        return TypedResults.Created($"/api/v1/secret-sources/{created.Source.Id}", ToDto(created, sources, sources.References()));
    }

    private static async Task<IResult> UpdateAsync(
        HttpContext context,
        string id,
        SecretSourceRequest? body,
        ISecretSourceRepository sources,
        ExternalSecretResolver resolver)
    {
        var request = EndpointSupport.Require(body);
        var version = ETags.RequireIfMatch(context.Request);
        var current = await RequireAsync(sources, id, context.RequestAborted).ConfigureAwait(false);
        if (request.Id is not null && !string.Equals(request.Id, id, StringComparison.Ordinal))
        {
            throw ApiException.Validation("id", Persistence.ValidationCodes.Immutable);
        }

        var source = Build(request, current.Source);
        source.Id = id;
        var updated = await sources.UpdateAsync(source, version, request.Secrets, context.User.Actor().Name, context.RequestAborted).ConfigureAwait(false);
        resolver.ForgetSource(id);
        ETags.Set(context.Response, updated.Version);
        return TypedResults.Ok(ToDto(updated, sources, sources.References()));
    }

    private static async Task<IResult> DeleteAsync(HttpContext context, string id, ISecretSourceRepository sources, ExternalSecretResolver resolver)
    {
        var version = ETags.RequireIfMatch(context.Request);
        await sources.DeleteAsync(id, version, context.User.Actor().Name, context.RequestAborted).ConfigureAwait(false);
        resolver.ForgetSource(id);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> ProbeAsync(
        HttpContext context,
        SecretProbeRequest? body,
        ISecretSourceRepository sources,
        ISecretSourceProviderRegistry providers,
        ExternalSecretResolver resolver,
        AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        var path = request.Path?.Trim();
        if (!ExternalSecretReference.IsValidPath(path))
        {
            throw ApiException.Validation("path", SecretSourceErrors.PathInvalid);
        }

        var field = string.IsNullOrWhiteSpace(request.Field) ? null : request.Field.Trim();
        if (!ExternalSecretReference.IsValidField(field))
        {
            throw ApiException.Validation("field", Persistence.ValidationCodes.InvalidFormat);
        }

        StoredSecretSource? stored = null;
        if (request.SourceId is { Length: > 0 } sourceId)
        {
            stored = await RequireAsync(sources, sourceId, context.RequestAborted).ConfigureAwait(false);
        }

        SecretSource source;
        Dictionary<string, string> given;
        if (request.Source is { } unsaved)
        {
            source = Build(unsaved, stored?.Source);
            source.Id = stored?.Source.Id ?? (string.IsNullOrWhiteSpace(unsaved.Id) ? "probe" : unsaved.Id.Trim());
            if (string.IsNullOrWhiteSpace(source.Name))
            {
                source.Name = source.Id;
            }

            given = unsaved.Secrets is null ? new(StringComparer.Ordinal) : new(unsaved.Secrets, StringComparer.Ordinal);
            var problems = providers.Validate(source).Concat(sources.ValidateSecrets(source, given, stored is null ? [] : sources.StoredSecrets(source))).ToList();
            if (problems.Count > 0)
            {
                throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, [.. problems.Select(p => ("source." + (p.Field ?? "settings"), p.Code))]);
            }
        }
        else if (stored is not null)
        {
            source = stored.Source;
            given = new(StringComparer.Ordinal);
        }
        else
        {
            throw ApiException.Validation("sourceId", SecretSourceErrors.SourceUnknown);
        }

        source.Enabled = true;
        var credentials = new ProbeCredentials(given, stored is null ? null : sources, stored?.Source.Id);
        var probe = await resolver.ProbeAsync(source, path, field, credentials, context.RequestAborted).ConfigureAwait(false);
        await EndpointSupport.AuditAsync(
                context,
                audit,
                "secret-source.probed",
                SourceType,
                stored?.Source.Id ?? source.Kind,
                new JsonObject { ["found"] = probe.Found, ["errorCode"] = probe.ErrorCode })
            .ConfigureAwait(false);
        return TypedResults.Ok(new SecretProbeDto(probe.Found, probe.Length, probe.Version, probe.ErrorCode, probe.ErrorCode is null ? null : ApiText.Find(probe.ErrorCode))
        {
            ErrorFix = probe.ErrorCode is null ? null : ApiText.Find(probe.ErrorCode + ".fix"),
        });
    }

    private static async Task<IResult> ListExternalAsync(HttpContext context, ExternalSecretResolver resolver, ISecretSourceRepository sources, ConfigurationOwners owners)
        => TypedResults.Ok(await DescribeAsync(resolver.Statuses(), sources, owners, context.RequestAborted).ConfigureAwait(false));

    private static async Task<IResult> RefreshAsync(HttpContext context, ExternalSecretResolver resolver, ISecretSourceRepository sources, ConfigurationOwners owners, AuditWriter audit)
    {
        sources.Reload();
        foreach (var reference in sources.References())
        {
            await resolver.RefreshAsync(reference, force: true, context.RequestAborted).ConfigureAwait(false);
        }

        var statuses = resolver.Statuses();
        await EndpointSupport.AuditAsync(
                context,
                audit,
                "secret-source.refreshed",
                SourceType,
                "all",
                new JsonObject { ["count"] = statuses.Count, ["unavailable"] = statuses.Count(s => !s.Available) })
            .ConfigureAwait(false);
        return TypedResults.Ok(await DescribeAsync(statuses, sources, owners, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<List<ExternalSecretDto>> DescribeAsync(
        IReadOnlyList<ExternalSecretStatus> statuses,
        ISecretSourceRepository sources,
        ConfigurationOwners owners,
        CancellationToken cancellationToken)
    {
        var byName = sources.References().ToDictionary(r => r.SecretName, StringComparer.Ordinal);
        var known = (await owners.ListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(o => o.SecretName, StringComparer.Ordinal);
        return
        [
            .. statuses.Select(s =>
            {
                var reference = byName.GetValueOrDefault(s.SecretName);
                var owner = known.GetValueOrDefault(s.SecretName);
                return new ExternalSecretDto(
                    s.SecretName,
                    s.SourceId,
                    reference?.Path ?? "",
                    reference?.Field,
                    owner?.OwnerType,
                    owner?.OwnerId,
                    owner?.OwnerName,
                    owner?.OwnerKind,
                    owner?.Field,
                    s.Available,
                    s.Stale,
                    s.Version,
                    s.FetchedUtc,
                    s.LastAttemptUtc,
                    s.ErrorCode,
                    s.ErrorCode is null ? null : ApiText.Find(s.ErrorCode));
            }),
        ];
    }

    private static async Task<StoredSecretSource> RequireAsync(ISecretSourceRepository sources, string id, CancellationToken cancellationToken)
        => await sources.GetStoredAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EndpointSupport.NotFound();

    private static SecretSource Build(SecretSourceRequest request, SecretSource? current)
    {
        var source = current?.Clone() ?? new SecretSource();
        source.Name = request.Name ?? source.Name;
        source.Kind = current?.Kind ?? request.Kind ?? "";
        if (current is not null && request.Kind is not null && !string.Equals(request.Kind, current.Kind, StringComparison.Ordinal))
        {
            throw ApiException.Validation("kind", Persistence.ValidationCodes.Immutable);
        }

        source.Enabled = request.Enabled ?? source.Enabled;
        source.RefreshMinutes = request.RefreshMinutes ?? source.RefreshMinutes;
        source.MaxStaleHours = request.MaxStaleHours ?? source.MaxStaleHours;
        if (request.Settings is not null)
        {
            source.Settings = (JsonObject)request.Settings.DeepClone();
        }

        return source;
    }

    private static SecretSourceDto ToDto(StoredSecretSource stored, ISecretSourceRepository sources, IReadOnlyList<ExternalSecretReference> references)
    {
        var source = stored.Source;
        var set = sources.StoredSecrets(source);
        return new SecretSourceDto(
            source.Id,
            source.Name,
            source.Kind,
            source.Enabled,
            source.RefreshMinutes,
            source.MaxStaleHours,
            (JsonObject)source.Settings.DeepClone(),
            [.. sources.SecretFields(source).Select(n => new SecretStateDto(n, set.Contains(n, StringComparer.Ordinal)))],
            references.Count(r => string.Equals(r.SourceId, source.Id, StringComparison.Ordinal)),
            stored.CreatedUtc,
            stored.UpdatedUtc,
            stored.Version);
    }

    private sealed class ProbeCredentials(IReadOnlyDictionary<string, string> given, ISecretSourceRepository? sources, string? sourceId) : ISecretSourceCredentials
    {
        public string? GetString(string name)
            => given.TryGetValue(name, out var value) ? value : sourceId is null || sources is null ? null : sources.StoredCredential(sourceId, name);
    }
}
