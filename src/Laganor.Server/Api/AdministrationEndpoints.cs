using System.Text;
using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Engines;
using Laganor.Core.Identity;
using Laganor.Core.Storage;
using Laganor.Engines.MySql;
using Laganor.Engines.PostgreSql;
using Laganor.Persistence;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Catalog;
using Laganor.Persistence.Keys;
using Laganor.Persistence.Settings;
using Laganor.Persistence.Transfer;
using Laganor.Server.Identity;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Laganor.Server.Api;

public sealed record ConfigurationImportDto(int Sources, int StorageTargets, int NotificationChannels, IReadOnlyList<RecoverySecretDto>? SecretsToEnter);

public static class AdministrationEndpoints
{
    public const string SettingsTarget = "settings";

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        api.MapGet("/engines", ListEngines).RequireAuthorization(Policies.Read).Returns<IReadOnlyList<EngineDto>>("ListEngines");
        api.MapGet("/storage-kinds", ListStorageKinds).RequireAuthorization(Policies.Read).Returns<IReadOnlyList<StorageKindDto>>("ListStorageKinds");

        var settings = api.MapGroup("/settings");
        settings.MapGet("/", ListSectionsAsync).RequireAuthorization(Policies.Read).Returns<IReadOnlyList<SettingsSectionInfoDto>>("ListSettingsSections");
        MapSection(settings, SettingsSections.Schedule, "Schedule");
        MapSection(settings, SettingsSections.Retention, "Retention");
        MapSection(settings, SettingsSections.Backup, "Backup");
        MapSection(settings, SettingsSections.Encryption, "Encryption");
        MapSection(settings, SettingsSections.History, "History");
        MapSection(settings, SettingsSections.Security, "Security");
        MapSection(settings, SettingsSections.Clock, "Clock");
        MapSection(settings, SettingsSections.Updates, "Updates");
        MapSection(settings, SettingsSections.Heartbeat, "Heartbeat");
        MapSection(settings, SettingsSections.MailServer, "MailServer");

        var audit = api.MapGroup("/audit");
        audit.MapGet("/", ListAuditAsync).RequireAuthorization(Policies.Operate).Returns<PageDto<AuditRecordDto>>("ListAuditRecords");
        audit.MapGet("/verification", VerifyAuditAsync).RequireAuthorization(Policies.Administer).Returns<AuditVerificationDto>("VerifyAuditChain");

        var configuration = api.MapGroup("/configuration").RequireAuthorization(Policies.Administer);
        configuration.MapGet("/export", ExportConfigurationAsync).WithName("ExportConfiguration").Produces<ConfigurationDocument>();
        configuration.MapPost("/import", ImportConfigurationAsync).Returns<ConfigurationImportDto>("ImportConfiguration").Accepts<ConfigurationDocument>("application/json");
    }

    private static Ok<List<EngineDto>> ListEngines(IDatabaseEngineRegistry engines)
        => TypedResults.Ok(engines.Engines.OrderBy(e => e.Description.DisplayOrder).ThenBy(e => e.Id, StringComparer.Ordinal).Select(e => new EngineDto(
                e.Id,
                [.. e.Capabilities.BackupMethods.Select(m => new BackupMethodDto(m.Kind, m.Unit, m.ArtifactExtension))],
                e.Capabilities.RequiresSharedStaging,
                e.Capabilities.SupportsNativeVerify,
                e.Capabilities.SupportsProvisioning,
                e.Backup is IPostgreSqlBackup or MySqlBackupService,
                [.. e.Settings.Select(SettingDescriptorDto.From)],
                e.Description.DisplayName,
                e.Description.DefaultPort,
                e.Description.SignInModes,
                e.Description.SupportsEncryptionChoice,
                e.Description.CertificateAuthoritySetting,
                e.Description.CertificateAuthorityRequiredForVerification,
                e.Description.DatabaseDetail is { } detail ? ApiText.Find(detail) ?? detail : null,
                e.Description.PasswordSignInLabel is { } label ? ApiText.Find(label) ?? label : null)
        {
            SupportsDirectWrite = e.Capabilities.SupportsDirectWrite,
            PermissionsHint = e.Description.PermissionsHint is { } hint ? ApiText.Find(hint) ?? hint : null,
        })
            .ToList());

    private static Ok<List<StorageKindDto>> ListStorageKinds(IStorageProviderRegistry providers)
        => TypedResults.Ok(providers.Providers.OrderBy(p => p.Description.DisplayOrder).ThenBy(p => p.Kind, StringComparer.Ordinal).Select(p => new StorageKindDto(
                p.Kind,
                new StorageCapabilitiesDto(
                    p.Capabilities.AtomicPublish,
                    p.Capabilities.SupportsImmutability,
                    p.Capabilities.MaxObjectSizeBytes,
                    p.Capabilities.StronglyConsistentListing,
                    p.Capabilities.SupportsRangedReads,
                    p.Capabilities.ReportsChecksum,
                    p.Capabilities.ChecksumAlgorithm),
                [.. p.Settings.Select(SettingDescriptorDto.From)],
                p.SecretNames,
                StorageKindText.Describe(p)))
            .ToList());

    private static async Task<IResult> ListSectionsAsync(HttpContext context, ISettingsRepository settings)
    {
        var result = new List<SettingsSectionInfoDto>();
        foreach (var info in await Task.WhenAll(
                         Info(settings, SettingsSections.Backup, context.RequestAborted),
                         Info(settings, SettingsSections.Encryption, context.RequestAborted),
                         Info(settings, SettingsSections.Schedule, context.RequestAborted),
                         Info(settings, SettingsSections.Retention, context.RequestAborted),
                         Info(settings, SettingsSections.History, context.RequestAborted),
                         Info(settings, SettingsSections.Security, context.RequestAborted),
                         Info(settings, SettingsSections.Clock, context.RequestAborted),
                         Info(settings, SettingsSections.Updates, context.RequestAborted),
                         Info(settings, SettingsSections.Heartbeat, context.RequestAborted))
                     .ConfigureAwait(false))
        {
            result.Add(info);
        }

        return TypedResults.Ok(result);
    }

    private static async Task<SettingsSectionInfoDto> Info<T>(ISettingsRepository settings, SettingsSection<T> section, CancellationToken cancellationToken)
        where T : class, new()
    {
        var value = await settings.GetAsync(section, cancellationToken).ConfigureAwait(false);
        return new SettingsSectionInfoDto(section.Name, value.Version, value.UpdatedUtc);
    }

    private static void MapSection<T>(RouteGroupBuilder group, SettingsSection<T> section, string name)
        where T : class, new()
    {
        group.MapGet("/" + section.Name, async (HttpContext context, ISettingsRepository settings) =>
            {
                var value = await settings.GetAsync(section, context.RequestAborted).ConfigureAwait(false);
                ETags.Set(context.Response, value.Version);
                return TypedResults.Ok(value.Value);
            })
            .RequireAuthorization(Policies.Read)
            .Returns<T>("Get" + name + "Settings");
        group.MapPut("/" + section.Name, async (HttpContext context, T? body, ISettingsRepository settings, AuditWriter audit) =>
            {
                var value = EndpointSupport.Require(body);
                var version = ETags.RequireIfMatch(context.Request);
                var errors = section.ValidateValue(value);
                if (errors.Count > 0)
                {
                    throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, [.. errors.Select(e => (e.Field, e.Code))]);
                }

                var before = await settings.GetAsync(section, context.RequestAborted).ConfigureAwait(false);
                var updated = await EndpointSupport.AuditedAsync(
                        context,
                        audit,
                        "settings.updated",
                        SettingsTarget,
                        section.Name,
                        () => settings.UpdateAsync(section, value, version, context.RequestAborted),
                        v => new JsonObject { ["version"] = v.Version, ["changes"] = SettingsChanges.Describe(before.Value, v.Value) })
                    .ConfigureAwait(false);
                ETags.Set(context.Response, updated.Version);
                return TypedResults.Ok(updated.Value);
            })
            .RequireAuthorization(Policies.Administer)
            .Returns<T>("Update" + name + "Settings");
    }

    private static async Task<IResult> ListAuditAsync(
        HttpContext context,
        IAuditLog log,
        DateTimeOffset? from,
        DateTimeOffset? to,
        string? actor,
        string? action,
        string? targetType,
        string? targetId,
        string? outcome,
        int? offset,
        int? limit)
    {
        var (o, l) = EndpointSupport.Paging(offset, limit);
        EndpointSupport.RequireRange(from, to);
        if (action is not null && (action.Length == 0 || action.Any(ch => ch is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.'))))
        {
            throw ApiException.Validation("action", ValidationCodes.InvalidFormat);
        }

        AuditOutcome? wanted = outcome switch
        {
            null => null,
            "success" => AuditOutcome.Success,
            "failure" => AuditOutcome.Failure,
            "denied" => AuditOutcome.Denied,
            _ => throw ApiException.Validation("outcome", ValidationCodes.InvalidFormat),
        };

        var administrator = context.User.SeesWholeAuditLog();
        var page = await log.QueryAsync(
                new AuditQuery
                {
                    FromUtc = from,
                    ToUtc = to,
                    ActorName = administrator ? actor : null,
                    ActorId = administrator ? null : context.User.RequireUserId(),
                    ActionPrefix = action,
                    TargetType = targetType,
                    TargetId = targetId,
                    Outcome = wanted,
                    Offset = o,
                    Limit = l,
                },
                context.RequestAborted)
            .ConfigureAwait(false);
        return TypedResults.Ok(ApiPaging.Map(page, AuditRecordDto.From));
    }

    private static async Task<IResult> VerifyAuditAsync(HttpContext context, IAuditLog log)
    {
        var result = await log.VerifyAsync(context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(new AuditVerificationDto(result.IsIntact, result.RecordsVerified, result.BrokenAtSequence, result.Failure));
    }

    private static async Task ExportConfigurationAsync(HttpContext context, IConfigurationTransfer transfer, AuditWriter audit, TimeProvider time)
    {
        await EndpointSupport.AuditAsync(context, audit, "configuration.exported", SettingsTarget, null).ConfigureAwait(false);
        context.Response.ContentType = "application/json";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.ContentDisposition = "attachment; filename=laganor-configuration-"
            + time.GetUtcNow().UtcDateTime.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".json";
        await transfer.ExportAsync(context.Response.Body, context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task<IResult> ImportConfigurationAsync(HttpContext context, IConfigurationTransfer transfer, AuditWriter audit)
    {
        if (context.Request.ContentType is not { } type || !type.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiException(StatusCodes.Status415UnsupportedMediaType, ApiCodes.UnsupportedMediaType);
        }

        var result = await EndpointSupport.AuditedAsync(
                context,
                audit,
                "configuration.imported",
                SettingsTarget,
                null,
                () => transfer.ImportAsync(context.Request.Body, context.RequestAborted),
                r => new System.Text.Json.Nodes.JsonObject { ["sources"] = r.Sources, ["storageTargets"] = r.StorageTargets, ["notificationChannels"] = r.NotificationChannels })
            .ConfigureAwait(false);
        return TypedResults.Ok(new ConfigurationImportDto(
            result.Sources,
            result.StorageTargets,
            result.NotificationChannels,
            result.SecretsToEnter?.Select(r => new RecoverySecretDto(r.OwnerType, r.OwnerId, r.OwnerName, r.OwnerKind, r.Field, false)).ToList()));
    }
}
