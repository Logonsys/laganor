using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Notifications;

namespace Laganor.Notifications;

public sealed class WebhookProvider : INotificationProvider
{
    public const string ProviderKind = "webhook";
    public const string UrlSecret = "url";
    public const string SigningSecret = "signingsecret";
    public const string BearerSecret = "bearertoken";
    public const string AllowHttpSetting = "allowHttp";
    public const string SignatureHeader = "X-Laganor-Signature";
    public const string TimestampHeader = "X-Laganor-Timestamp";
    public const string EventHeader = "X-Laganor-Event";
    public const int PayloadVersion = 1;

    private readonly HttpDelivery _http;
    private readonly TimeProvider _time;

    public WebhookProvider(HttpDelivery http, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(time);
        _http = http;
        _time = time;
    }

    public string Kind => ProviderKind;

    public NotificationProviderDescription Description { get; } = new()
    {
        DisplayOrder = 20,
        Fields =
        [
            new NotificationField(UrlSecret, NotificationFieldKind.Secret) { Required = true },
            new NotificationField(BearerSecret, NotificationFieldKind.Secret),
            new NotificationField(SigningSecret, NotificationFieldKind.Secret),
            new NotificationField(AllowHttpSetting, NotificationFieldKind.Switch) { Default = "false" },
        ],
    };

    public IReadOnlyList<NotificationDiagnostic> Validate(NotificationChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return [];
    }

    public NotificationDiagnostic? ValidateSecret(NotificationChannel channel, string name, string value)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return name == UrlSecret ? HttpDelivery.ValidateAddress(UrlSecret, value, channel.GetBoolean(AllowHttpSetting) == true) : null;
    }

    public async Task SendAsync(
        NotificationChannel channel,
        NotificationMessage message,
        INotificationSecretSource secrets,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(secrets);
        var address = secrets.GetString(NotificationSecretNames.For(channel.Id, UrlSecret))
            ?? throw new NotificationException(NotificationErrors.SecretMissing, transient: false, "The address of the webhook is not stored.");
        var body = Encoding.UTF8.GetBytes(Payload(message).ToJsonString());
        var headers = new List<KeyValuePair<string, string>> { new(EventHeader, message.Event.Kind) };
        if (secrets.GetString(NotificationSecretNames.For(channel.Id, BearerSecret)) is { Length: > 0 } token)
        {
            headers.Add(new("Authorization", "Bearer " + token));
        }

        if (secrets.GetString(NotificationSecretNames.For(channel.Id, SigningSecret)) is { Length: > 0 } secret)
        {
            var timestamp = _time.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            headers.Add(new(TimestampHeader, timestamp));
            headers.Add(new(SignatureHeader, Sign(secret, timestamp, body)));
        }

        await _http.PostJsonAsync(address, channel.GetBoolean(AllowHttpSetting) == true, body, headers, cancellationToken).ConfigureAwait(false);
    }

    public static string Sign(string secret, string timestamp, ReadOnlySpan<byte> body)
    {
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(timestamp);
        var prefix = Encoding.UTF8.GetBytes(timestamp + ".");
        var signed = new byte[prefix.Length + body.Length];
        prefix.CopyTo(signed, 0);
        body.CopyTo(signed.AsSpan(prefix.Length));
        var key = Encoding.UTF8.GetBytes(secret);
        try
        {
            return "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(key, signed));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static JsonObject Payload(NotificationMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var notification = message.Event;
        var payload = new JsonObject
        {
            ["version"] = PayloadVersion,
            ["event"] = notification.Kind,
            ["severity"] = JsonNamingPolicy.CamelCase.ConvertName(notification.Severity.ToString()),
            ["occurredUtc"] = notification.OccurredUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            ["server"] = message.ServerName,
            ["language"] = message.Culture.TwoLetterISOLanguageName,
            ["subject"] = message.Subject,
            ["summary"] = message.Summary,
        };
        if (notification.SourceId is not null)
        {
            payload["source"] = new JsonObject { ["id"] = notification.SourceId, ["name"] = notification.SourceName, ["engine"] = notification.EngineId };
        }

        Set(payload, "database", notification.Database);
        if (notification.DestinationDatabase is not null)
        {
            var destination = new JsonObject { ["database"] = notification.DestinationDatabase };
            Set(destination, "source", notification.DestinationSource);
            payload["restoredTo"] = destination;
        }

        Set(payload, "job", notification.JobName);
        Set(payload, "scheduledUtc", notification.ScheduledUtc?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        Set(payload, "lastSuccessUtc", notification.LastSuccessUtc?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        if (notification.Threshold is { } threshold)
        {
            payload["thresholdSeconds"] = Math.Round(threshold.TotalSeconds);
        }

        Set(payload, "trigger", notification.Trigger);
        Set(payload, "startedBy", notification.StartedBy);
        Set(payload, "startedUtc", notification.StartedUtc?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        if (notification.Duration is { } duration)
        {
            payload["durationSeconds"] = Math.Round(duration.TotalSeconds, 3);
        }

        if (notification.SizeBytes is { } size)
        {
            payload["sizeBytes"] = size;
        }

        Set(payload, "failureCode", notification.FailureCode);
        if (notification.Units.Count > 0)
        {
            var units = new JsonArray();
            foreach (var unit in notification.Units)
            {
                var item = new JsonObject { ["name"] = unit.Name, ["outcome"] = unit.Outcome };
                Set(item, "kind", unit.BackupKind);
                if (unit.SizeBytes is { } unitSize)
                {
                    item["sizeBytes"] = unitSize;
                }

                Set(item, "failureCode", unit.FailureCode);
                units.Add(item);
            }

            payload["units"] = units;
        }

        return payload;
    }

    private static void Set(JsonObject target, string name, string? value)
    {
        if (value is not null)
        {
            target[name] = value;
        }
    }
}
