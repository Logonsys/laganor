using System.Globalization;
using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Notifications;
using Laganor.Core.Secrets;
using Laganor.Persistence;
using Laganor.Persistence.Notifications;
using Laganor.Persistence.Profiles;
using Laganor.Server.Identity;

namespace Laganor.Server.Api;

public sealed record NotificationFieldDto(string Name, NotificationFieldKind Kind, bool Required, string? Default, IReadOnlyList<string> Choices, bool Secret)
{
    public string? VisibleWhen { get; init; }
}

public sealed record NotificationKindDto(string Kind, IReadOnlyList<NotificationFieldDto> Fields);

public sealed record NotificationOptionsDto(
    IReadOnlyList<NotificationKindDto> Kinds,
    IReadOnlyList<string> Events,
    IReadOnlyList<string> DefaultEvents,
    IReadOnlyList<string> Languages);

public sealed record NotificationDeliveryDto(
    long Id,
    string ChannelId,
    string ChannelName,
    string ChannelKind,
    string EventKind,
    string? SourceId,
    string Outcome,
    string? ErrorCode,
    string? ErrorMessage,
    string? Detail,
    int Attempts,
    DateTimeOffset OccurredUtc,
    DateTimeOffset FinishedUtc)
{
    public static NotificationDeliveryDto From(NotificationDelivery delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        return new NotificationDeliveryDto(
            delivery.Id,
            delivery.ChannelId,
            delivery.ChannelName,
            delivery.ChannelKind,
            delivery.EventKind,
            delivery.SourceId,
            delivery.Outcome,
            delivery.ErrorCode,
            delivery.ErrorCode is null ? null : ApiText.Find(delivery.ErrorCode),
            delivery.Detail,
            delivery.Attempts,
            delivery.OccurredUtc,
            delivery.FinishedUtc);
    }
}

public sealed record NotificationChannelDto(
    string Id,
    string Name,
    string Kind,
    bool Enabled,
    string Language,
    IReadOnlyList<string> Events,
    IReadOnlyList<string>? SourceIds,
    JsonObject Settings,
    IReadOnlyList<SecretStateDto> Secrets,
    NotificationDeliveryDto? LastDelivery,
    DateTimeOffset? LastDeliveredUtc,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    long Version);

public sealed class NotificationChannelRequest
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public string? Kind { get; set; }

    public bool? Enabled { get; set; }

    public string? Language { get; set; }

    public IReadOnlyList<string>? Events { get; set; }

    public IReadOnlyList<string>? SourceIds { get; set; }

    public JsonObject? Settings { get; set; }

    public IReadOnlyDictionary<string, string>? Secrets { get; set; }

    public IReadOnlyDictionary<string, ExternalSecretReferenceRequest>? SecretReferences { get; set; }
}

public sealed class FailureTextSource : IFailureTextSource
{
    public string? Describe(string code, string? engineId, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(code);
        var text = DiagnosticText.Message(code, engineId, culture);
        return string.Equals(text, ApiText.Get(ApiCodes.DiagnosticUnknown, culture), StringComparison.Ordinal) ? null : text;
    }
}

public static class NotificationEndpoints
{
    public const string ChannelType = "notification-channel";

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        api.MapGet("/notification-options", Options).RequireAuthorization(Policies.Read).Returns<NotificationOptionsDto>("GetNotificationOptions");
        api.MapGet("/notification-deliveries", ListDeliveriesAsync).RequireAuthorization(Policies.Read).Returns<PageDto<NotificationDeliveryDto>>("ListNotificationDeliveries");

        var channels = api.MapGroup("/notification-channels");
        channels.MapGet("/", ListAsync).RequireAuthorization(Policies.Read).Returns<IReadOnlyList<NotificationChannelDto>>("ListNotificationChannels");
        channels.MapPost("/", CreateAsync).RequireAuthorization(Policies.Administer).Returns<NotificationChannelDto>("CreateNotificationChannel", StatusCodes.Status201Created);
        channels.MapGet("/{id}", GetAsync).RequireAuthorization(Policies.Read).Returns<NotificationChannelDto>("GetNotificationChannel");
        channels.MapPut("/{id}", UpdateAsync).RequireAuthorization(Policies.Administer).Returns<NotificationChannelDto>("UpdateNotificationChannel");
        channels.MapDelete("/{id}", DeleteAsync).RequireAuthorization(Policies.Administer).ReturnsNothing("DeleteNotificationChannel");
        channels.MapPost("/{id}/enable", (HttpContext c, string id, INotificationChannelRepository r, INotificationDeliveryStore d) => SetEnabledAsync(c, id, true, r, d))
            .RequireAuthorization(Policies.Administer).Returns<NotificationChannelDto>("EnableNotificationChannel");
        channels.MapPost("/{id}/disable", (HttpContext c, string id, INotificationChannelRepository r, INotificationDeliveryStore d) => SetEnabledAsync(c, id, false, r, d))
            .RequireAuthorization(Policies.Administer).Returns<NotificationChannelDto>("DisableNotificationChannel");
        channels.MapPost("/{id}/test", TestAsync).RequireAuthorization(Policies.Administer).Returns<NotificationDeliveryDto>("TestNotificationChannel");
    }

    private static Microsoft.AspNetCore.Http.HttpResults.Ok<NotificationOptionsDto> Options(INotificationProviderRegistry providers, Microsoft.Extensions.Options.IOptionsMonitor<Laganor.Core.Configuration.LaganorOptions> options)
        => TypedResults.Ok(new NotificationOptionsDto(
            [
                .. providers.Providers.Select(p => new NotificationKindDto(
                    p.Kind,
                    [.. p.Description.Fields.Select(f => new NotificationFieldDto(f.Name, f.Kind, f.Required, DefaultOf(p.Kind, f, options.CurrentValue), f.Choices, f.IsSecret) { VisibleWhen = f.VisibleWhen })])),
            ],
            NotificationEventKinds.Subscribable,
            NotificationEventKinds.SubscribedByDefault,
            NotificationChannel.Languages));

    private static string? DefaultOf(string kind, NotificationField field, Laganor.Core.Configuration.LaganorOptions options)
        => kind == Laganor.Notifications.EmailProvider.ProviderKind && field.Name == Laganor.Notifications.EmailProvider.ServerSetting
            ? Laganor.Notifications.EmailProvider.DefaultServer(options.MailServer)
            : field.Default;

    private static async Task<IResult> ListAsync(HttpContext context, INotificationChannelRepository channels, INotificationDeliveryStore deliveries)
    {
        var stored = await channels.ListStoredAsync(context.RequestAborted).ConfigureAwait(false);
        var states = await deliveries.LatestPerChannelAsync(context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(stored.Select(s => ToDto(s, channels, states.FirstOrDefault(d => d.ChannelId == s.Channel.Id))).ToList());
    }

    private static async Task<IResult> GetAsync(HttpContext context, string id, INotificationChannelRepository channels, INotificationDeliveryStore deliveries)
    {
        var stored = await RequireAsync(channels, id, context.RequestAborted).ConfigureAwait(false);
        ETags.Set(context.Response, stored.Version);
        return TypedResults.Ok(await DtoAsync(stored, channels, deliveries, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> CreateAsync(
        HttpContext context,
        NotificationChannelRequest? body,
        INotificationChannelRepository channels,
        INotificationDeliveryStore deliveries,
        IServerProfileRepository profiles,
        ISecretStore secrets)
    {
        var request = EndpointSupport.Require(body);
        var existing = await channels.ListStoredAsync(context.RequestAborted).ConfigureAwait(false);
        var channel = Build(request, null);
        channel.Id = string.IsNullOrWhiteSpace(request.Id)
            ? ServerProfile.MakeId(request.Name ?? "", existing.Select(c => c.Channel.Id))
            : request.Id.Trim();
        await RequireKnownSourcesAsync(channel, profiles, context.RequestAborted).ConfigureAwait(false);
        ExternalSecretBinding.Validate(context, request.SecretReferences, channels.SecretFields(channel), request.Secrets);
        var applied = ExternalSecretBinding.Apply(secrets, request.SecretReferences, field => NotificationSecretNames.For(channel.Id, field));
        StoredNotificationChannel created;
        try
        {
            created = await channels.CreateAsync(channel, request.Secrets, context.User.Actor().Name, context.RequestAborted).ConfigureAwait(false);
        }
        catch
        {
            foreach (var field in applied)
            {
                secrets.Delete(NotificationSecretNames.For(channel.Id, field));
            }

            throw;
        }

        ETags.Set(context.Response, created.Version);
        return TypedResults.Created(
            $"/api/v1/notification-channels/{created.Channel.Id}",
            await DtoAsync(created, channels, deliveries, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> UpdateAsync(
        HttpContext context,
        string id,
        NotificationChannelRequest? body,
        INotificationChannelRepository channels,
        INotificationDeliveryStore deliveries,
        IServerProfileRepository profiles,
        ISecretStore secrets)
    {
        var request = EndpointSupport.Require(body);
        var version = ETags.RequireIfMatch(context.Request);
        var current = await RequireAsync(channels, id, context.RequestAborted).ConfigureAwait(false);
        if (request.Id is not null && !string.Equals(request.Id, id, StringComparison.Ordinal))
        {
            throw ApiException.Validation("id", ValidationCodes.Immutable);
        }

        var channel = Build(request, current.Channel);
        channel.Id = id;
        await RequireKnownSourcesAsync(channel, profiles, context.RequestAborted).ConfigureAwait(false);
        ExternalSecretBinding.Validate(context, request.SecretReferences, channels.SecretFields(channel), request.Secrets);
        ExternalSecretBinding.Apply(secrets, request.SecretReferences, field => NotificationSecretNames.For(id, field));
        var updated = await channels.UpdateAsync(channel, version, request.Secrets, context.User.Actor().Name, context.RequestAborted).ConfigureAwait(false);
        ETags.Set(context.Response, updated.Version);
        return TypedResults.Ok(await DtoAsync(updated, channels, deliveries, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> DeleteAsync(HttpContext context, string id, INotificationChannelRepository channels)
    {
        var version = ETags.RequireIfMatch(context.Request);
        await channels.DeleteAsync(id, version, context.User.Actor().Name, context.RequestAborted).ConfigureAwait(false);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> SetEnabledAsync(
        HttpContext context,
        string id,
        bool enabled,
        INotificationChannelRepository channels,
        INotificationDeliveryStore deliveries)
    {
        var version = ETags.RequireIfMatch(context.Request);
        var updated = await channels.SetEnabledAsync(id, enabled, version, context.User.Actor().Name, context.RequestAborted).ConfigureAwait(false);
        ETags.Set(context.Response, updated.Version);
        return TypedResults.Ok(await DtoAsync(updated, channels, deliveries, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> TestAsync(
        HttpContext context,
        string id,
        INotificationChannelRepository channels,
        INotifier notifier,
        AuditWriter audit)
    {
        var stored = await RequireAsync(channels, id, context.RequestAborted).ConfigureAwait(false);
        var delivery = await notifier.SendTestAsync(stored.Channel, context.RequestAborted).ConfigureAwait(false);
        await EndpointSupport.AuditAsync(
                context,
                audit,
                "notification-channel.tested",
                ChannelType,
                id,
                new JsonObject { ["outcome"] = delivery.Outcome, ["errorCode"] = delivery.ErrorCode })
            .ConfigureAwait(false);
        return TypedResults.Ok(NotificationDeliveryDto.From(delivery));
    }

    private static async Task<IResult> ListDeliveriesAsync(HttpContext context, string? channelId, int? offset, int? limit, INotificationDeliveryStore deliveries)
    {
        var (o, l) = ApiPaging.Read(offset, limit);
        var page = await deliveries.ListAsync(string.IsNullOrWhiteSpace(channelId) ? null : channelId, o, l, context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(ApiPaging.Map(page, NotificationDeliveryDto.From));
    }

    private static async Task<StoredNotificationChannel> RequireAsync(INotificationChannelRepository channels, string id, CancellationToken cancellationToken)
        => await channels.GetStoredAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EndpointSupport.NotFound();

    private static async Task RequireKnownSourcesAsync(NotificationChannel channel, IServerProfileRepository profiles, CancellationToken cancellationToken)
    {
        if (channel.SourceIds is not { Count: > 0 } wanted)
        {
            return;
        }

        var known = (await profiles.ListAsync(cancellationToken).ConfigureAwait(false)).Select(p => p.Profile.Id).ToHashSet(StringComparer.Ordinal);
        if (wanted.Any(id => !known.Contains(id)))
        {
            throw ApiException.Validation("sourceIds", NotificationErrors.SourceUnknown);
        }
    }

    private static NotificationChannel Build(NotificationChannelRequest request, NotificationChannel? current)
    {
        var channel = current?.Clone() ?? new NotificationChannel();
        channel.Name = request.Name ?? channel.Name;
        channel.Kind = current?.Kind ?? request.Kind ?? "";
        if (current is not null && request.Kind is not null && !string.Equals(request.Kind, current.Kind, StringComparison.Ordinal))
        {
            throw ApiException.Validation("kind", ValidationCodes.Immutable);
        }

        channel.Enabled = request.Enabled ?? channel.Enabled;
        channel.Language = request.Language ?? channel.Language;
        if (request.Events is not null)
        {
            channel.Events = [.. request.Events];
        }

        if (request.SourceIds is not null)
        {
            channel.SourceIds = request.SourceIds.Count == 0 ? null : [.. request.SourceIds];
        }

        if (request.Settings is not null)
        {
            channel.Settings = (JsonObject)request.Settings.DeepClone();
        }

        return channel;
    }

    private static async Task<NotificationChannelDto> DtoAsync(
        StoredNotificationChannel stored,
        INotificationChannelRepository channels,
        INotificationDeliveryStore deliveries,
        CancellationToken cancellationToken)
    {
        var states = await deliveries.LatestPerChannelAsync(cancellationToken).ConfigureAwait(false);
        return ToDto(stored, channels, states.FirstOrDefault(d => d.ChannelId == stored.Channel.Id));
    }

    private static NotificationChannelDto ToDto(StoredNotificationChannel stored, INotificationChannelRepository channels, ChannelDeliveryState? state)
    {
        var channel = stored.Channel;
        var set = channels.StoredSecrets(channel);
        return new NotificationChannelDto(
            channel.Id,
            channel.Name,
            channel.Kind,
            channel.Enabled,
            channel.Language,
            channel.Events,
            channel.SourceIds,
            (JsonObject)channel.Settings.DeepClone(),
            [.. channels.SecretFields(channel).Select(n => new SecretStateDto(n, set.Contains(n, StringComparer.Ordinal)) { Reference = channels.ReferenceOf(channel, n) is { } r ? ExternalSecretBinding.Dto(r) : null })],
            state is null ? null : NotificationDeliveryDto.From(state.Latest),
            state?.LastDeliveredUtc,
            stored.CreatedUtc,
            stored.UpdatedUtc,
            stored.Version);
    }
}
