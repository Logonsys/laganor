using System.Text;
using System.Text.Json.Nodes;
using Laganor.Core.Notifications;

namespace Laganor.Notifications;

public abstract class ChatWebhookProvider : INotificationProvider
{
    public const string UrlSecret = "url";

    private readonly HttpDelivery _http;

    protected ChatWebhookProvider(HttpDelivery http)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
    }

    public abstract string Kind { get; }

    public abstract NotificationProviderDescription Description { get; }

    public IReadOnlyList<NotificationDiagnostic> Validate(NotificationChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return [];
    }

    public NotificationDiagnostic? ValidateSecret(NotificationChannel channel, string name, string value)
        => name == UrlSecret ? HttpDelivery.ValidateAddress(UrlSecret, value, allowHttp: false) : null;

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
            ?? throw new NotificationException(NotificationErrors.SecretMissing, transient: false, "The address of the channel is not stored.");
        var body = Encoding.UTF8.GetBytes(Payload(message).ToJsonString());
        await _http.PostJsonAsync(address, allowHttp: false, body, [], cancellationToken).ConfigureAwait(false);
    }

    public abstract JsonObject Payload(NotificationMessage message);

    protected static NotificationProviderDescription Describe(int order) => new()
    {
        DisplayOrder = order,
        Fields = [new NotificationField(UrlSecret, NotificationFieldKind.Secret) { Required = true }],
    };
}

public sealed class TeamsProvider(HttpDelivery http) : ChatWebhookProvider(http)
{
    public const string ProviderKind = "teams";

    public override string Kind => ProviderKind;

    public override NotificationProviderDescription Description { get; } = Describe(30);

    public override JsonObject Payload(NotificationMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var body = new JsonArray
        {
            new JsonObject { ["type"] = "TextBlock", ["text"] = message.Subject, ["weight"] = "Bolder", ["size"] = "Medium", ["wrap"] = true },
            new JsonObject { ["type"] = "TextBlock", ["text"] = message.Summary, ["wrap"] = true },
        };
        var facts = new JsonArray();
        foreach (var line in message.Lines)
        {
            facts.Add(new JsonObject { ["title"] = line.Label, ["value"] = line.Value });
        }

        body.Add(new JsonObject { ["type"] = "FactSet", ["facts"] = facts });
        if (message.UnitsHeading is not null)
        {
            body.Add(new JsonObject { ["type"] = "TextBlock", ["text"] = message.UnitsHeading, ["weight"] = "Bolder", ["wrap"] = true });
            var units = new JsonArray();
            foreach (var unit in message.Units)
            {
                units.Add(new JsonObject { ["title"] = unit.Name, ["value"] = unit.Text });
            }

            body.Add(new JsonObject { ["type"] = "FactSet", ["facts"] = units });
        }

        body.Add(new JsonObject { ["type"] = "TextBlock", ["text"] = message.Footer, ["isSubtle"] = true, ["size"] = "Small", ["wrap"] = true });
        return new JsonObject
        {
            ["type"] = "message",
            ["attachments"] = new JsonArray
            {
                new JsonObject
                {
                    ["contentType"] = "application/vnd.microsoft.card.adaptive",
                    ["content"] = new JsonObject
                    {
                        ["type"] = "AdaptiveCard",
                        ["version"] = "1.4",
                        ["body"] = body,
                    },
                },
            },
        };
    }
}

public sealed class SlackProvider(HttpDelivery http) : ChatWebhookProvider(http)
{
    public const string ProviderKind = "slack";
    private const int MaxSectionLength = 2900;

    public override string Kind => ProviderKind;

    public override NotificationProviderDescription Description { get; } = Describe(40);

    public override JsonObject Payload(NotificationMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var details = new StringBuilder();
        foreach (var line in message.Lines)
        {
            details.Append('*').Append(Escape(line.Label)).Append(":* ").Append(Escape(line.Value)).Append('\n');
        }

        var blocks = new JsonArray
        {
            Section("*" + Escape(message.Subject) + "*\n" + Escape(message.Summary)),
            Section(details.ToString().TrimEnd('\n')),
        };
        if (message.UnitsHeading is not null)
        {
            var units = new StringBuilder("*").Append(Escape(message.UnitsHeading)).Append("*\n");
            foreach (var unit in message.Units)
            {
                var text = unit.Text.Length == 0 ? Escape(unit.Name) : Escape(unit.Name) + ": " + Escape(unit.Text);
                if (units.Length + text.Length + 1 > MaxSectionLength)
                {
                    break;
                }

                units.Append(text).Append('\n');
            }

            blocks.Add(Section(units.ToString().TrimEnd('\n')));
        }

        blocks.Add(new JsonObject
        {
            ["type"] = "context",
            ["elements"] = new JsonArray { new JsonObject { ["type"] = "mrkdwn", ["text"] = Escape(message.Footer) } },
        });
        return new JsonObject { ["text"] = message.Subject, ["blocks"] = blocks };
    }

    internal static string Escape(string text)
        => text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);

    private static JsonObject Section(string text) => new()
    {
        ["type"] = "section",
        ["text"] = new JsonObject { ["type"] = "mrkdwn", ["text"] = text.Length > MaxSectionLength ? text[..MaxSectionLength] : text },
    };
}
