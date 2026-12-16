using System.Globalization;
using System.Text.Json.Nodes;
using Laganor.Core.Configuration;

namespace Laganor.Core.Notifications;

public sealed class NotificationChannel
{
    public const int MaxIdLength = 32;
    public const int MaxNameLength = 128;
    public const int MaxKindLength = 32;
    public const string DefaultLanguage = "en";

    public static IReadOnlyList<string> Languages { get; } = ["en", "tr"];

    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string Kind { get; set; } = "";

    public JsonObject Settings { get; set; } = [];

    public bool Enabled { get; set; } = true;

    public string Language { get; set; } = DefaultLanguage;

    public List<string> Events { get; set; } = [.. NotificationEventKinds.SubscribedByDefault];

    public List<string>? SourceIds { get; set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name;

    public CultureInfo Culture => CultureInfo.GetCultureInfo(Languages.Contains(Language, StringComparer.Ordinal) ? Language : DefaultLanguage);

    public static bool IsValidId(string? id) => id is not null && ServerProfile.IsValidId(id) && id.Length <= MaxIdLength;

    public bool Carries(NotificationEvent notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (!Enabled || !Events.Contains(notification.Kind, StringComparer.Ordinal))
        {
            return false;
        }

        return SourceIds is null || (notification.SourceId is not null && SourceIds.Contains(notification.SourceId, StringComparer.Ordinal));
    }

    public string? GetString(string setting)
        => Settings.TryGetPropertyValue(setting, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    public bool? GetBoolean(string setting)
        => Settings.TryGetPropertyValue(setting, out var node) && node is JsonValue value && value.TryGetValue<bool>(out var flag)
            ? flag
            : null;

    public long? GetInt64(string setting)
    {
        if (!Settings.TryGetPropertyValue(setting, out var node) || node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<long>(out var number))
        {
            return number;
        }

        return value.TryGetValue<int>(out var small) ? small : null;
    }

    public IReadOnlyList<string> GetList(string setting)
        => Settings.TryGetPropertyValue(setting, out var node) && node is JsonArray items
            ? [.. items.Select(i => i is JsonValue value && value.TryGetValue<string>(out var text) ? text : null).OfType<string>()]
            : [];

    public NotificationChannel Clone() => new()
    {
        Id = Id,
        Name = Name,
        Kind = Kind,
        Settings = (JsonObject)Settings.DeepClone(),
        Enabled = Enabled,
        Language = Language,
        Events = [.. Events],
        SourceIds = SourceIds is null ? null : [.. SourceIds],
    };
}

public enum NotificationFieldKind
{
    Text,
    Number,
    Secret,
    Switch,
    Choice,
    List,
}

public sealed record NotificationField(string Name, NotificationFieldKind Kind)
{
    public bool Required { get; init; }

    public string? Default { get; init; }

    public IReadOnlyList<string> Choices { get; init; } = [];

    public string? VisibleWhen { get; init; }

    public bool IsSecret => Kind == NotificationFieldKind.Secret;
}

public sealed record NotificationProviderDescription
{
    public int DisplayOrder { get; init; } = 1000;

    public IReadOnlyList<NotificationField> Fields { get; init; } = [];
}

public sealed record NotificationDiagnostic(string Code, string? Field = null);

public interface INotificationSecretSource
{
    string? GetString(string name);
}

public interface IFailureTextSource
{
    string? Describe(string code, string? engineId, CultureInfo culture);
}

public static class NotificationSecretNames
{
    public const string Prefix = "notify-";

    public static string For(string channelId, string field)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        return Prefix + channelId + "-" + field.ToLowerInvariant();
    }
}

public interface INotificationProviderRegistry
{
    IReadOnlyList<INotificationProvider> Providers { get; }

    bool TryResolve(string kind, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out INotificationProvider? provider);

    IReadOnlyList<NotificationDiagnostic> Validate(NotificationChannel channel);
}

public sealed record NotificationLine(string Label, string Value);

public sealed record NotificationUnitLine(string Name, string Outcome, string Text);

public sealed record NotificationMessage(NotificationEvent Event, string Subject, string Summary)
{
    public required string ServerName { get; init; }

    public required CultureInfo Culture { get; init; }

    public IReadOnlyList<NotificationLine> Lines { get; init; } = [];

    public IReadOnlyList<NotificationUnitLine> Units { get; init; } = [];

    public string? UnitsHeading { get; init; }

    public string Footer { get; init; } = "";
}

public interface INotificationProvider
{
    string Kind { get; }

    NotificationProviderDescription Description { get; }

    IReadOnlyList<string> SecretNames => [.. Description.Fields.Where(f => f.IsSecret).Select(f => f.Name)];

    IReadOnlyList<NotificationDiagnostic> Validate(NotificationChannel channel);

    NotificationDiagnostic? ValidateSecret(NotificationChannel channel, string name, string value) => null;

    Task SendAsync(
        NotificationChannel channel,
        NotificationMessage message,
        INotificationSecretSource secrets,
        CancellationToken cancellationToken = default);
}

public static class NotificationErrors
{
    public const string Unreachable = "notify.unreachable";
    public const string TimedOut = "notify.timed-out";
    public const string TlsFailed = "notify.tls-failed";
    public const string AuthenticationFailed = "notify.authentication-failed";
    public const string Rejected = "notify.rejected";
    public const string RecipientRejected = "notify.recipient-rejected";
    public const string SecretMissing = "notify.secret-missing";
    public const string UnknownKind = "notify.unknown-kind";
    public const string SettingRequired = "notify.setting-required";
    public const string SettingInvalid = "notify.setting-invalid";
    public const string InsecureAddress = "notify.insecure-address";
    public const string MailServerNotSet = "notify.mail-server-not-set";
    public const string SecretValueNotAllowed = "notify.secret-value-not-allowed";
    public const string EventUnknown = "notify.event-unknown";
    public const string LanguageUnknown = "notify.language-unknown";
    public const string SourceUnknown = "notify.source-unknown";
    public const string Failed = "notify.failed";
}

public sealed class NotificationException : Exception
{
    public NotificationException()
    {
    }

    public NotificationException(string message)
        : base(message)
    {
    }

    public NotificationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public NotificationException(string code, bool transient, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        Transient = transient;
    }

    public string Code { get; } = NotificationErrors.Failed;

    public bool Transient { get; }
}

public interface INotificationChannelStore
{
    Task<IReadOnlyList<NotificationChannel>> ListAsync(CancellationToken cancellationToken = default);

    Task<NotificationChannel?> GetAsync(string id, CancellationToken cancellationToken = default);
}

public static class NotificationDeliveryOutcomes
{
    public const string Delivered = "delivered";
    public const string Failed = "failed";
}

public sealed record NotificationDelivery
{
    public long Id { get; init; }

    public required string ChannelId { get; init; }

    public required string ChannelName { get; init; }

    public required string ChannelKind { get; init; }

    public required string EventKind { get; init; }

    public string? SourceId { get; init; }

    public required string Outcome { get; init; }

    public string? ErrorCode { get; init; }

    public int Attempts { get; init; }

    public DateTimeOffset OccurredUtc { get; init; }

    public DateTimeOffset FinishedUtc { get; init; }

    public string? Detail { get; init; }
}

public interface INotificationDeliveryLog
{
    Task AppendAsync(NotificationDelivery delivery, CancellationToken cancellationToken = default);
}

public interface INotifier
{
    void Publish(NotificationEvent notification);

    Task<NotificationDelivery> SendTestAsync(NotificationChannel channel, CancellationToken cancellationToken = default);
}
