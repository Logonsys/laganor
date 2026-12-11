using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Storage;
using Laganor.Persistence;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Targets;
using Laganor.Server.Identity;

namespace Laganor.Server.Api;

public sealed record DirectWriteDto(string TargetId, string? NativeEncryptionCertificate, string AcknowledgedBy, DateTimeOffset AcknowledgedUtc);

public sealed class DirectWriteRequest
{
    public string? TargetId { get; set; }

    public string? NativeEncryptionCertificate { get; set; }

    public bool? AcceptRisks { get; set; }

    public string? ConfirmSourceName { get; set; }
}

public sealed class DirectWriteServices(
    IServerProfileRepository profiles,
    IStorageTargetRepository targets,
    IStorageProviderRegistry providers,
    IDatabaseEngineRegistry engines,
    TimeProvider time)
{
    public IServerProfileRepository Profiles { get; } = profiles;

    public IStorageTargetRepository Targets { get; } = targets;

    public IStorageProviderRegistry Providers { get; } = providers;

    public IDatabaseEngineRegistry Engines { get; } = engines;

    public TimeProvider Time { get; } = time;
}

public static class DirectWriteEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        var sources = api.MapGroup("/sources");
        sources.MapPut("/{id}/direct-write", EnableAsync).RequireAuthorization(Policies.Administer).Returns<SourceDto>("EnableDirectWrite");
        sources.MapDelete("/{id}/direct-write", DisableAsync).RequireAuthorization(Policies.Administer).Returns<SourceDto>("DisableDirectWrite");
    }

    public static DirectWriteDto? ToDto(DirectWriteSettings? settings)
        => settings is null ? null : new DirectWriteDto(settings.TargetId, settings.NativeEncryptionCertificate, settings.AcknowledgedBy, settings.AcknowledgedUtc);

    private static async Task<IResult> EnableAsync(
        HttpContext context,
        string id,
        DirectWriteRequest? body,
        DirectWriteServices services,
        Laganor.Core.Secrets.ISecretStore secrets,
        AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        var ct = context.RequestAborted;
        var version = ETags.RequireIfMatch(context.Request);
        var current = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        var profile = current.Profile.Clone();
        var errors = new List<(string, string)>();
        var targetId = request.TargetId?.Trim() ?? "";
        var certificate = string.IsNullOrWhiteSpace(request.NativeEncryptionCertificate) ? null : request.NativeEncryptionCertificate.Trim();
        if (request.AcceptRisks != true)
        {
            errors.Add(("acceptRisks", ValidationCodes.Required));
        }

        if (!string.Equals(request.ConfirmSourceName, profile.Name, StringComparison.Ordinal))
        {
            errors.Add(("confirmSourceName", DirectWriteCodes.ConfirmationMismatch));
        }

        if (!services.Engines.TryResolve(profile.Engine, out var engine) || !engine.Capabilities.SupportsDirectWrite)
        {
            errors.Add(("targetId", DirectWriteCodes.EngineUnsupported));
        }

        if (targetId.Length == 0)
        {
            errors.Add(("targetId", ValidationCodes.Required));
        }
        else if (profile.StorageTargets.Count > 0 && !profile.StorageTargets.Contains(targetId, StringComparer.Ordinal))
        {
            errors.Add(("targetId", DirectWriteCodes.TargetNotOnSource));
        }
        else if (await services.Targets.GetAsync(targetId, ct).ConfigureAwait(false) is not { } target || services.Providers.DescribeForServerWrite(target) is null)
        {
            errors.Add(("targetId", DirectWriteCodes.TargetUnsupported));
        }

        if (certificate is not null && !DirectWriteSettings.IsValidCertificateName(certificate))
        {
            errors.Add(("nativeEncryptionCertificate", ValidationCodes.InvalidFormat));
        }

        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors.Distinct().ToList());
        }

        var actor = context.User.Actor();
        profile.DirectWrite = new DirectWriteSettings
        {
            TargetId = targetId,
            NativeEncryptionCertificate = certificate,
            AcknowledgedBy = actor.Name,
            AcknowledgedUtc = services.Time.GetUtcNow(),
        };
        var updated = await EndpointSupport.AuditedAsync(
                context,
                audit,
                "source.direct-write-enabled",
                SourceEndpoints.TargetType,
                id,
                () => services.Profiles.UpdateAsync(profile, version, ct),
                _ => new JsonObject
                {
                    ["targetId"] = targetId,
                    ["nativeEncryption"] = certificate is not null,
                    ["laganorEncryption"] = false,
                })
            .ConfigureAwait(false);
        ETags.Set(context.Response, updated.Version);
        return TypedResults.Ok(SourceEndpoints.ToDto(updated, secrets));
    }

    private static async Task<IResult> DisableAsync(
        HttpContext context,
        string id,
        DirectWriteServices services,
        Laganor.Core.Secrets.ISecretStore secrets,
        AuditWriter audit)
    {
        var ct = context.RequestAborted;
        var version = ETags.RequireIfMatch(context.Request);
        var current = await SourceEndpoints.RequireAsync(services.Profiles, id, ct).ConfigureAwait(false);
        var profile = current.Profile.Clone();
        profile.DirectWrite = null;
        var updated = await EndpointSupport.AuditedAsync(
                context,
                audit,
                "source.direct-write-disabled",
                SourceEndpoints.TargetType,
                id,
                () => services.Profiles.UpdateAsync(profile, version, ct),
                _ => new JsonObject())
            .ConfigureAwait(false);
        ETags.Set(context.Response, updated.Version);
        return TypedResults.Ok(SourceEndpoints.ToDto(updated, secrets));
    }
}
