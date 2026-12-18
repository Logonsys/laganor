using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Persistence.Initialization;
using Laganor.Server.Hosting;
using Laganor.Server.Identity;
using Laganor.Server.Network;
using Laganor.Server.Scheduling;
using Laganor.Server.Time;
using Laganor.Core.Scheduling;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Laganor.Server.Api;

public sealed record ClockDto(string State, DateTimeOffset ServerUtc, double? OffsetSeconds, DateTimeOffset? CheckedUtc, string? Server, double SkewThresholdSeconds);

public sealed record UpdatesDto(string State, string CurrentVersion, string? LatestVersion, DateTimeOffset? Published, bool Security, string? Notes, DateTimeOffset? CheckedUtc, string? Error)
{
    public static UpdatesDto From(Updates.UpdateStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return new(status.State, status.CurrentVersion, status.LatestVersion, status.Published, status.Security, status.Notes, status.CheckedUtc, status.Error);
    }
}

public sealed record HeartbeatDto(string State, bool AddressSet)
{
    public string? AddressHost { get; init; }

    public DateTimeOffset? LastAttemptUtc { get; init; }

    public DateTimeOffset? LastSentUtc { get; init; }

    public string? ErrorCode { get; init; }

    public string? Message { get; init; }

    public string? Fix { get; init; }

    public int? OpenAlarms { get; init; }
}

public sealed record HeartbeatAddressRequest(string? Address);

public sealed record MailServerDto(bool Configured, bool PasswordSet);

public sealed record MailServerPasswordRequest(string? Password);

public sealed record MailServerTestRequest(string? To);

public static class MailServerAuditActions
{
    public const string Target = "mail-server";
    public const string PasswordSet = "mail-server.password-set";
    public const string PasswordCleared = "mail-server.password-cleared";
    public const string Tested = "mail-server.tested";
    public const string TestChannelId = "mail-server";
}

public static class HeartbeatAuditActions
{
    public const string Target = "heartbeat";
    public const string AddressSet = "heartbeat.address-set";
    public const string AddressCleared = "heartbeat.address-cleared";
    public const string Tested = "heartbeat.tested";
}

public sealed record TimeZoneDto(string Id, int OffsetMinutes);

public sealed record TimeZonesDto(string Machine, IReadOnlyList<TimeZoneDto> Zones);

public sealed record RecoverySecretDto(string OwnerType, string OwnerId, string OwnerName, string OwnerKind, string Field, bool Present);

public sealed record RecoveryTargetDto(string Id, string Name, string Kind, bool Enabled, int Copies);

public sealed record RecoveryDto(
    bool ActiveKey,
    int Keys,
    bool ConfigurationEmpty,
    int Sources,
    IReadOnlyList<RecoverySecretDto> Secrets,
    IReadOnlyList<RecoveryTargetDto> Targets);

public sealed record SystemInfoDto(
    string Product,
    string Version,
    string HostName,
    string OperatingSystem,
    DateTimeOffset? StartedUtc,
    long UptimeSeconds,
    string RunMode,
    bool SetupRequired,
    DataDirectoryInfoDto DataDirectory,
    DatabaseInfoDto Database,
    VaultInfoDto Vault,
    KeyringInfoDto Keyring,
    NetworkInfoDto Network,
    SchedulerInfoDto Scheduler)
{
    public string License { get; init; } = ProductInfo.License;

    public string SourceUrl { get; init; } = ProductInfo.SourceUrl;
}

public sealed record DataDirectoryInfoDto(string Root, long? FreeBytes, DirectoryCheckDto Private, DirectoryCheckDto Staging);

public sealed record DirectoryCheckDto(string Path, bool Ok, IReadOnlyList<string> Findings);

public sealed record DatabaseInfoDto(bool Exists, bool Current, int AppliedMigrations, int PendingMigrations, string? LatestMigration);

public sealed record VaultInfoDto(bool Exists, string Protector, int? FormatVersion, int? SecretCount, string? ErrorCode);

public sealed record KeyringInfoDto(bool Present, string? ActiveKeyId, int Keys);

public sealed record NetworkInfoDto(IReadOnlyList<string> Listen, bool ReachableFromNetwork, string TlsMode, int TrustedProxies, TlsInfoDto? Certificate);

public sealed record TlsInfoDto(string Source, string Subject, string FingerprintSha256, DateTimeOffset NotBeforeUtc, DateTimeOffset NotAfterUtc, IReadOnlyList<string> Names);

public sealed record SchedulerInfoDto(string State, bool ScheduleEnabled, string TimeZone, IReadOnlyList<string> RunningServers, IReadOnlyList<ScheduledJobInfo> Jobs)
{
    public int MaxConcurrentRuns { get; init; }

    public int MaxConcurrentRunsPerSource { get; init; }

    public int RunningRuns { get; init; }

    public int WaitingRuns { get; init; }
}

public static class SystemEndpoints
{
    public const string SupportBundleCreated = "support-bundle.created";

    public static void Map(IEndpointRouteBuilder app, RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(api);

        app.MapGet("/healthz", () => TypedResults.Ok(new HealthDto("ok")))
            .AllowAnonymous()
            .WithName("Health");
        app.MapGet("/metrics", MetricsAsync)
            .RequireAuthorization(Policies.Read)
            .WithName("GetMetrics")
            .Produces<string>(StatusCodes.Status200OK, "text/plain");
        api.MapGet("/system/info", InfoAsync)
            .RequireAuthorization(Policies.Read)
            .Returns<SystemInfoDto>("GetSystemInfo");
        api.MapPost("/system/support-bundle", SupportBundleAsync)
            .RequireAuthorization(Policies.Administer)
            .WithName("CreateSupportBundle")
            .Produces(StatusCodes.Status200OK, contentType: Support.SupportBundle.ContentType);
        api.MapGet("/system/recovery", RecoveryAsync)
            .RequireAuthorization(Policies.Administer)
            .Returns<RecoveryDto>("GetRecoveryState");
        api.MapGet("/system/clock", ClockAsync)
            .RequireAuthorization(Policies.Read)
            .Returns<ClockDto>("GetClock");
        api.MapGet("/system/updates", (Updates.UpdateService updates) => TypedResults.Ok(UpdatesDto.From(updates.Cached)))
            .RequireAuthorization(Policies.Read)
            .Returns<UpdatesDto>("GetUpdates");
        api.MapPost("/system/updates/check", async (HttpContext context, Updates.UpdateService updates) => TypedResults.Ok(UpdatesDto.From(await updates.CheckAsync(context.RequestAborted).ConfigureAwait(false))))
            .RequireAuthorization(Policies.Administer)
            .Returns<UpdatesDto>("CheckUpdates");
        api.MapGet("/system/heartbeat", (Scheduling.HeartbeatService heartbeat) => TypedResults.Ok(ToDto(heartbeat.GetStatus())))
            .RequireAuthorization(Policies.Read)
            .Returns<HeartbeatDto>("GetHeartbeat");
        api.MapPut("/system/heartbeat/address", SetHeartbeatAddressAsync)
            .RequireAuthorization(Policies.Administer)
            .Returns<HeartbeatDto>("SetHeartbeatAddress");
        api.MapDelete("/system/heartbeat/address", ClearHeartbeatAddressAsync)
            .RequireAuthorization(Policies.Administer)
            .Returns<HeartbeatDto>("ClearHeartbeatAddress");
        api.MapPost("/system/heartbeat/test", TestHeartbeatAsync)
            .RequireAuthorization(Policies.Administer)
            .Returns<HeartbeatDto>("TestHeartbeat");
        api.MapGet("/system/mail-server", MailServerState)
            .RequireAuthorization(Policies.Read)
            .Returns<MailServerDto>("GetMailServer");
        api.MapPut("/system/mail-server/password", SetMailServerPasswordAsync)
            .RequireAuthorization(Policies.Administer)
            .Returns<MailServerDto>("SetMailServerPassword");
        api.MapDelete("/system/mail-server/password", ClearMailServerPasswordAsync)
            .RequireAuthorization(Policies.Administer)
            .Returns<MailServerDto>("ClearMailServerPassword");
        api.MapPost("/system/mail-server/test", TestMailServerAsync)
            .RequireAuthorization(Policies.Administer)
            .Returns<NotificationDeliveryDto>("TestMailServer");
        api.MapGet("/system/time-zones", TimeZones)
            .RequireAuthorization(Policies.Read)
            .Returns<TimeZonesDto>("ListTimeZones");
        var network = api.MapGroup("/system/network").RequireAuthorization(Policies.Administer);
        network.MapGet("/", GetNetwork).Returns<NetworkConfigurationDto>("GetNetworkConfiguration");
        network.MapPost("/preview", PreviewNetwork).RequireAuthorization(Policies.Session).Returns<NetworkPreviewDto>("PreviewNetworkConfiguration");
        network.MapPut("/", SetNetworkAsync).RequireAuthorization(Policies.Session).Returns<NetworkChangeResultDto>("UpdateNetworkConfiguration");
    }

    public static long? FreeBytes(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static async Task<IResult> MetricsAsync(HttpContext context, Monitoring.MetricsCollector metrics)
    {
        var families = await metrics.CollectAsync(context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Text(Monitoring.PrometheusText.Write(families), Monitoring.PrometheusText.ContentType);
    }

    private static HeartbeatDto ToDto(Scheduling.HeartbeatStatus status) => new(status.State, status.AddressSet)
    {
        AddressHost = status.AddressHost,
        LastAttemptUtc = status.LastAttemptUtc,
        LastSentUtc = status.LastSentUtc,
        ErrorCode = status.ErrorCode,
        Message = status.ErrorCode is null ? null : DiagnosticText.Message(status.ErrorCode),
        Fix = status.ErrorCode is null ? null : DiagnosticText.Fix(status.ErrorCode),
        OpenAlarms = status.OpenAlarms,
    };

    private static async Task<IResult> SetHeartbeatAddressAsync(
        HttpContext context,
        HeartbeatAddressRequest? body,
        Scheduling.HeartbeatService heartbeat,
        Laganor.Core.Secrets.ISecretStore secrets,
        IOptionsMonitor<LaganorOptions> options,
        AuditWriter audit)
    {
        var address = EndpointSupport.Require(body).Address?.Trim();
        if (Laganor.Notifications.HttpDelivery.ValidateAddress("address", address, options.CurrentValue.Heartbeat.AllowHttp) is { } problem)
        {
            throw ApiException.Validation("address", problem.Code);
        }

        secrets.SetString(HeartbeatOptions.AddressSecretName, address!);
        await EndpointSupport.AuditAsync(context, audit, HeartbeatAuditActions.AddressSet, HeartbeatAuditActions.Target, null).ConfigureAwait(false);
        heartbeat.Wake();
        return TypedResults.Ok(ToDto(heartbeat.GetStatus()));
    }

    private static async Task<IResult> ClearHeartbeatAddressAsync(
        HttpContext context,
        Scheduling.HeartbeatService heartbeat,
        Laganor.Core.Secrets.ISecretStore secrets,
        AuditWriter audit)
    {
        secrets.Delete(HeartbeatOptions.AddressSecretName);
        await EndpointSupport.AuditAsync(context, audit, HeartbeatAuditActions.AddressCleared, HeartbeatAuditActions.Target, null).ConfigureAwait(false);
        heartbeat.Wake();
        return TypedResults.Ok(ToDto(heartbeat.GetStatus()));
    }

    private static async Task<IResult> TestHeartbeatAsync(HttpContext context, Scheduling.HeartbeatService heartbeat, AuditWriter audit)
    {
        var status = await heartbeat.BeatAsync(force: true, context.RequestAborted).ConfigureAwait(false);
        await EndpointSupport.AuditAsync(
                context,
                audit,
                HeartbeatAuditActions.Tested,
                HeartbeatAuditActions.Target,
                null,
                status.ErrorCode is null ? null : new System.Text.Json.Nodes.JsonObject { ["error"] = status.ErrorCode },
                status.State == Scheduling.HeartbeatStates.Sent ? Laganor.Persistence.Audit.AuditOutcome.Success : Laganor.Persistence.Audit.AuditOutcome.Failure)
            .ConfigureAwait(false);
        return TypedResults.Ok(ToDto(status));
    }

    private static Ok<MailServerDto> MailServerState(Laganor.Core.Secrets.ISecretStore secrets, IOptionsMonitor<LaganorOptions> options)
        => TypedResults.Ok(MailServerOf(secrets, options));

    private static MailServerDto MailServerOf(Laganor.Core.Secrets.ISecretStore secrets, IOptionsMonitor<LaganorOptions> options)
        => new(options.CurrentValue.MailServer.IsConfigured, secrets.Exists(MailServerOptions.PasswordSecretName));

    private static async Task<IResult> SetMailServerPasswordAsync(
        HttpContext context,
        MailServerPasswordRequest? body,
        Laganor.Core.Secrets.ISecretStore secrets,
        IOptionsMonitor<LaganorOptions> options,
        AuditWriter audit)
    {
        var password = EndpointSupport.Require(body).Password;
        if (string.IsNullOrEmpty(password))
        {
            throw ApiException.Validation("password", Laganor.Persistence.ValidationCodes.Required);
        }

        if (password.Length > MailServerOptions.MaxAddressLength)
        {
            throw ApiException.Validation("password", Laganor.Persistence.ValidationCodes.TooLong);
        }

        secrets.SetString(MailServerOptions.PasswordSecretName, password);
        await EndpointSupport.AuditAsync(context, audit, MailServerAuditActions.PasswordSet, MailServerAuditActions.Target, null).ConfigureAwait(false);
        return TypedResults.Ok(MailServerOf(secrets, options));
    }

    private static async Task<IResult> ClearMailServerPasswordAsync(
        HttpContext context,
        Laganor.Core.Secrets.ISecretStore secrets,
        IOptionsMonitor<LaganorOptions> options,
        AuditWriter audit)
    {
        secrets.Delete(MailServerOptions.PasswordSecretName);
        await EndpointSupport.AuditAsync(context, audit, MailServerAuditActions.PasswordCleared, MailServerAuditActions.Target, null).ConfigureAwait(false);
        return TypedResults.Ok(MailServerOf(secrets, options));
    }

    private static async Task<IResult> TestMailServerAsync(
        HttpContext context,
        MailServerTestRequest? body,
        Laganor.Core.Notifications.INotifier notifier,
        IOptionsMonitor<LaganorOptions> options,
        AuditWriter audit)
    {
        var to = EndpointSupport.Require(body).To?.Trim();
        if (string.IsNullOrEmpty(to))
        {
            throw ApiException.Validation("to", Laganor.Persistence.ValidationCodes.Required);
        }

        if (!options.CurrentValue.MailServer.IsConfigured)
        {
            throw new ApiException(StatusCodes.Status409Conflict, Laganor.Core.Notifications.NotificationErrors.MailServerNotSet);
        }

        var language = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        var channel = new Laganor.Core.Notifications.NotificationChannel
        {
            Id = MailServerAuditActions.TestChannelId,
            Name = ApiText.Get("mail-server.channel-name"),
            Kind = Laganor.Notifications.EmailProvider.ProviderKind,
            Language = Laganor.Core.Notifications.NotificationChannel.Languages.Contains(language, StringComparer.Ordinal) ? language : Laganor.Core.Notifications.NotificationChannel.DefaultLanguage,
            Settings = new System.Text.Json.Nodes.JsonObject
            {
                [Laganor.Notifications.EmailProvider.ServerSetting] = Laganor.Notifications.EmailProvider.ServerSystem,
                [Laganor.Notifications.EmailProvider.ToSetting] = new System.Text.Json.Nodes.JsonArray(to),
            },
        };
        var delivery = await notifier.SendTestAsync(channel, context.RequestAborted).ConfigureAwait(false);
        await EndpointSupport.AuditAsync(
                context,
                audit,
                MailServerAuditActions.Tested,
                MailServerAuditActions.Target,
                null,
                new System.Text.Json.Nodes.JsonObject { ["outcome"] = delivery.Outcome, ["errorCode"] = delivery.ErrorCode },
                delivery.ErrorCode is null ? Laganor.Persistence.Audit.AuditOutcome.Success : Laganor.Persistence.Audit.AuditOutcome.Failure)
            .ConfigureAwait(false);
        return TypedResults.Ok(NotificationDeliveryDto.From(delivery));
    }

    private static async Task<IResult> ClockAsync(HttpContext context, ClockService clock)
    {
        var status = await clock.GetAsync(context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(new ClockDto(status.State, status.ServerUtc, status.OffsetSeconds, status.CheckedUtc, status.Server, ClockService.SkewThreshold.TotalSeconds));
    }

    private static Ok<TimeZonesDto> TimeZones(TimeProvider time)
    {
        var now = time.GetUtcNow();
        var zones = ScheduleHelper.IanaTimeZoneIds()
            .Select(id => new TimeZoneDto(id, (int)ScheduleHelper.ResolveTimeZone(id).GetUtcOffset(now).TotalMinutes))
            .OrderBy(z => z.OffsetMinutes)
            .ThenBy(z => z.Id, StringComparer.Ordinal)
            .ToList();
        return TypedResults.Ok(new TimeZonesDto(ScheduleHelper.IanaIdOf(TimeZoneInfo.Local), zones));
    }

    private static Ok<NetworkConfigurationDto> GetNetwork(HttpContext context, NetworkService network)
    {
        var description = network.Describe();
        ETags.Set(context.Response, description.Version);
        return TypedResults.Ok(description);
    }

    private static Ok<NetworkPreviewDto> PreviewNetwork(NetworkChangeRequest? body, NetworkService network)
        => TypedResults.Ok(network.Preview(EndpointSupport.Require(body)));

    private static async Task<IResult> SetNetworkAsync(HttpContext context, NetworkChangeRequest? body, NetworkService network)
    {
        var request = EndpointSupport.Require(body);
        var version = ETags.RequireIfMatch(context.Request);
        var result = await network.ApplyAsync(context, request, version).ConfigureAwait(false);
        ETags.Set(context.Response, result.Configuration.Version);
        return TypedResults.Ok(result);
    }

    private static async Task<IResult> SupportBundleAsync(HttpContext context, Support.SupportBundle bundle, AuditWriter audit)
    {
        var file = await bundle.CreateAsync(context.RequestAborted).ConfigureAwait(false);
        await EndpointSupport.AuditAsync(
                context,
                audit,
                SupportBundleCreated,
                AdministrationEndpoints.SettingsTarget,
                null,
                new System.Text.Json.Nodes.JsonObject { ["files"] = file.Entries.Count, ["logsTruncated"] = file.LogsTruncated })
            .ConfigureAwait(false);
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.File(file.Content, Support.SupportBundle.ContentType, file.FileName);
    }

    private static async Task<IResult> RecoveryAsync(
        HttpContext context,
        IOptionsMonitor<LaganorOptions> options,
        Laganor.Persistence.Targets.IStorageTargetRepository targets,
        Laganor.Core.Notifications.INotificationChannelStore channels,
        Laganor.Core.Storage.IStorageProviderRegistry providers,
        Laganor.Core.Notifications.INotificationProviderRegistry notifications,
        Laganor.Persistence.Catalog.ICatalogReader catalog,
        Laganor.Persistence.Transfer.IConfigurationTransfer transfer,
        ISecretStore secrets,
        ISecretVault vault,
        IKeyring keyring,
        ConfigurationOwners owners)
    {
        var ct = context.RequestAborted;
        var stored = (await targets.ListStoredAsync(ct).ConfigureAwait(false)).Select(t => t.Target).OrderBy(t => t.Id, StringComparer.Ordinal).ToList();
        var counts = (await catalog.CountCopiesPerTargetAsync(ct).ConfigureAwait(false)).ToDictionary(c => c.TargetId, StringComparer.Ordinal);
        var references = await owners.ListAsync(ct).ConfigureAwait(false);
        var keys = vault.GetStatus().ErrorCode is null ? keyring.List() : [];
        var expected = await transfer.ImportedSecretNamesAsync(ct).ConfigureAwait(false);
        return TypedResults.Ok(new RecoveryDto(
            keys.Any(k => k.State == MasterKeyState.Active),
            keys.Count,
            await transfer.IsEmptyAsync(ct).ConfigureAwait(false),
            options.CurrentValue.Servers.Count,
            [
                .. references
                    .Select(r => (Reference: r, Present: secrets.Exists(r.SecretName)))
                    .Where(r => r.Present || expected.Contains(r.Reference.SecretName))
                    .Select(r => new RecoverySecretDto(r.Reference.OwnerType, r.Reference.OwnerId, r.Reference.OwnerName, r.Reference.OwnerKind, r.Reference.Field, r.Present)),
            ],
            [.. stored.Select(t => new RecoveryTargetDto(t.Id, t.DisplayName, t.Kind, t.Enabled, counts.TryGetValue(t.Id, out var count) ? count.Committed : 0))]));
    }

    private static async Task<IResult> InfoAsync(HttpContext context, SystemInfoReader reader)
        => TypedResults.Ok(await reader.ReadAsync(context.RequestAborted).ConfigureAwait(false));
}
