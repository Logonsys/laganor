using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Laganor.Core.Configuration;
using Laganor.Core.Notifications;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Laganor.Notifications;

public sealed class EmailProvider : INotificationProvider
{
    public const string ProviderKind = "email";
    public const string ServerSetting = "server";
    public const string ServerOwn = "own";
    public const string ServerSystem = "system";
    public const string HostSetting = "host";
    public const string PortSetting = "port";
    public const string SecuritySetting = "security";
    public const string UserSetting = "user";
    public const string PasswordSecret = "password";
    public const string FromSetting = "from";
    public const string ToSetting = "to";
    public const string SecurityStartTls = "starttls";
    public const string SecurityTls = "tls";
    public const string SecurityNone = "none";
    public const int MaxRecipients = 50;
    public const int MaxHostLength = 255;
    public const int MaxAddressLength = 320;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private const string OwnServerOnly = ServerSetting + "=" + ServerOwn + "|";

    private readonly Microsoft.Extensions.Options.IOptionsMonitor<LaganorOptions>? _options;

    public EmailProvider()
        : this(null)
    {
    }

    public EmailProvider(Microsoft.Extensions.Options.IOptionsMonitor<LaganorOptions>? options)
    {
        _options = options;
    }

    public string Kind => ProviderKind;

    public NotificationProviderDescription Description { get; } = new()
    {
        DisplayOrder = 10,
        Fields =
        [
            new NotificationField(ServerSetting, NotificationFieldKind.Choice)
            {
                Required = true,
                Default = ServerOwn,
                Choices = [ServerOwn, ServerSystem],
            },
            new NotificationField(HostSetting, NotificationFieldKind.Text) { Required = true, VisibleWhen = OwnServerOnly },
            new NotificationField(PortSetting, NotificationFieldKind.Number) { Required = true, Default = "587", VisibleWhen = OwnServerOnly },
            new NotificationField(SecuritySetting, NotificationFieldKind.Choice)
            {
                Required = true,
                Default = SecurityStartTls,
                Choices = [SecurityStartTls, SecurityTls, SecurityNone],
                VisibleWhen = OwnServerOnly,
            },
            new NotificationField(UserSetting, NotificationFieldKind.Text) { VisibleWhen = OwnServerOnly },
            new NotificationField(PasswordSecret, NotificationFieldKind.Secret) { VisibleWhen = OwnServerOnly },
            new NotificationField(FromSetting, NotificationFieldKind.Text) { Required = true, VisibleWhen = OwnServerOnly },
            new NotificationField(ToSetting, NotificationFieldKind.List) { Required = true },
        ],
    };

    private MailServerOptions? SystemServer => _options?.CurrentValue.MailServer;

    public static string DefaultServer(MailServerOptions system)
    {
        ArgumentNullException.ThrowIfNull(system);
        return system.IsConfigured ? ServerSystem : ServerOwn;
    }

    public static bool UsesSystemServer(NotificationChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return channel.GetString(ServerSetting) == ServerSystem;
    }

    internal Func<SmtpClient> CreateClient { get; set; } = () => new SmtpClient();

    public IReadOnlyList<NotificationDiagnostic> Validate(NotificationChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var problems = new List<NotificationDiagnostic>();
        var server = channel.GetString(ServerSetting);
        if (server is not (null or "" or ServerOwn or ServerSystem))
        {
            problems.Add(new NotificationDiagnostic(NotificationErrors.SettingInvalid, ServerSetting));
        }
        else if (server == ServerSystem)
        {
            if (SystemServer is not { IsConfigured: true })
            {
                problems.Add(new NotificationDiagnostic(NotificationErrors.MailServerNotSet, ServerSetting));
            }

            ValidateRecipients(channel, problems);
            return problems;
        }

        var host = channel.GetString(HostSetting);
        if (string.IsNullOrWhiteSpace(host))
        {
            problems.Add(new NotificationDiagnostic(NotificationErrors.SettingRequired, HostSetting));
        }
        else if (host.Length > MaxHostLength || Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            problems.Add(new NotificationDiagnostic(NotificationErrors.SettingInvalid, HostSetting));
        }

        if (channel.GetInt64(PortSetting) is not (>= 1 and <= 65535))
        {
            problems.Add(new NotificationDiagnostic(NotificationErrors.SettingInvalid, PortSetting));
        }

        var security = channel.GetString(SecuritySetting);
        if (security is not (SecurityStartTls or SecurityTls or SecurityNone))
        {
            problems.Add(new NotificationDiagnostic(NotificationErrors.SettingInvalid, SecuritySetting));
        }

        var user = channel.GetString(UserSetting);
        if (user is { Length: > MaxAddressLength })
        {
            problems.Add(new NotificationDiagnostic(NotificationErrors.SettingInvalid, UserSetting));
        }

        if (security == SecurityNone && !string.IsNullOrWhiteSpace(user))
        {
            problems.Add(new NotificationDiagnostic(NotificationErrors.InsecureAddress, SecuritySetting));
        }

        var from = channel.GetString(FromSetting);
        if (string.IsNullOrWhiteSpace(from))
        {
            problems.Add(new NotificationDiagnostic(NotificationErrors.SettingRequired, FromSetting));
        }
        else if (!IsAddress(from))
        {
            problems.Add(new NotificationDiagnostic(NotificationErrors.SettingInvalid, FromSetting));
        }

        ValidateRecipients(channel, problems);
        return problems;
    }

    private static void ValidateRecipients(NotificationChannel channel, List<NotificationDiagnostic> problems)
    {
        var to = channel.GetList(ToSetting);
        if (to.Count == 0)
        {
            problems.Add(new NotificationDiagnostic(NotificationErrors.SettingRequired, ToSetting));
        }
        else if (to.Count > MaxRecipients || to.Any(a => !IsAddress(a)) || to.Distinct(StringComparer.OrdinalIgnoreCase).Count() != to.Count)
        {
            problems.Add(new NotificationDiagnostic(NotificationErrors.SettingInvalid, ToSetting));
        }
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
        if (Validate(channel) is [var problem, ..])
        {
            throw new NotificationException(problem.Code, transient: false, $"The setting '{problem.Field}' of the e-mail channel is not usable.");
        }

        var server = ServerOf(channel);
        using var mail = Compose(server.From, channel.GetList(ToSetting), message);
        var user = server.User;
        var password = string.IsNullOrWhiteSpace(user) ? null : secrets.GetString(server.PasswordSecretName);
        if (!string.IsNullOrWhiteSpace(user) && password is null)
        {
            throw new NotificationException(NotificationErrors.SecretMissing, transient: false, "The password of the mail account is not stored.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        using var client = CreateClient();
        client.Timeout = (int)Timeout.TotalMilliseconds;
        try
        {
            await client.ConnectAsync(server.Host, server.Port, SocketOptionsOf(server.Security), timeout.Token)
                .ConfigureAwait(false);
            if (password is not null)
            {
                await client.AuthenticateAsync(new NetworkCredential(user, password), timeout.Token).ConfigureAwait(false);
            }

            await client.SendAsync(mail, timeout.Token).ConfigureAwait(false);
            await client.DisconnectAsync(quit: true, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new NotificationException(NotificationErrors.TimedOut, transient: true, "The mail server did not answer in time.");
        }
        catch (MailKit.Security.AuthenticationException ex)
        {
            throw new NotificationException(NotificationErrors.AuthenticationFailed, transient: false, "The mail server refused the user name or password.", ex);
        }
        catch (Exception ex) when (ex is SslHandshakeException or System.Security.Authentication.AuthenticationException)
        {
            throw new NotificationException(NotificationErrors.TlsFailed, transient: false, "The TLS handshake with the mail server failed.", ex);
        }
        catch (SmtpCommandException ex)
        {
            var transient = (int)ex.StatusCode is >= 400 and < 500;
            var code = ex.ErrorCode is SmtpErrorCode.RecipientNotAccepted ? NotificationErrors.RecipientRejected : NotificationErrors.Rejected;
            throw new NotificationException(code, transient, Short(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"SMTP {(int)ex.StatusCode} {ex.Message}")), ex);
        }
        catch (NotSupportedException ex)
        {
            throw new NotificationException(NotificationErrors.TlsFailed, transient: false, "The mail server does not offer the chosen connection security.", ex);
        }
        catch (Exception ex) when (ex is SocketException or IOException or ProtocolException or ServiceNotConnectedException)
        {
            var detail = ex is SocketException socket ? socket.SocketErrorCode.ToString() : ex.GetType().Name;
            throw new NotificationException(NotificationErrors.Unreachable, transient: true, detail, ex);
        }
    }

    internal static MimeMessage Compose(string from, IReadOnlyList<string> to, NotificationMessage message)
    {
        var mail = new MimeMessage();
        mail.From.Add(MailboxAddress.Parse(from));
        foreach (var address in to)
        {
            mail.To.Add(MailboxAddress.Parse(address));
        }

        mail.Subject = "[Laganor] " + message.Subject;
        mail.Headers.Add("Auto-Submitted", "auto-generated");
        mail.Headers.Add("X-Laganor-Event", message.Event.Kind);
        var builder = new BodyBuilder { TextBody = PlainText(message), HtmlBody = Html(message) };
        mail.Body = builder.ToMessageBody();
        return mail;
    }

    internal static string PlainText(NotificationMessage message)
    {
        var text = new StringBuilder();
        text.Append(message.Subject).Append("\r\n\r\n").Append(message.Summary).Append("\r\n\r\n");
        foreach (var line in message.Lines)
        {
            text.Append(line.Label).Append(": ").Append(line.Value).Append("\r\n");
        }

        if (message.UnitsHeading is not null)
        {
            text.Append("\r\n").Append(message.UnitsHeading).Append("\r\n");
            foreach (var unit in message.Units)
            {
                text.Append("  ").Append(unit.Name);
                if (unit.Text.Length > 0)
                {
                    text.Append(": ").Append(unit.Text);
                }

                text.Append("\r\n");
            }
        }

        text.Append("\r\n-- \r\n").Append(message.Footer).Append("\r\n");
        return text.ToString();
    }

    internal static string Html(NotificationMessage message)
    {
        const string cell = "padding:3px 16px 3px 0;vertical-align:top";
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html><html lang=\"").Append(message.Culture.TwoLetterISOLanguageName).Append("\"><body style=\"font-family:Segoe UI,Arial,sans-serif;font-size:14px;color:#1b1f24\">");
        html.Append("<h1 style=\"font-size:16px;margin:0 0 8px\">").Append(WebUtility.HtmlEncode(message.Subject)).Append("</h1>");
        html.Append("<p style=\"margin:0 0 12px\">").Append(WebUtility.HtmlEncode(message.Summary)).Append("</p>");
        html.Append("<table role=\"presentation\" style=\"border-collapse:collapse\">");
        foreach (var line in message.Lines)
        {
            html.Append("<tr><th style=\"").Append(cell).Append(";text-align:left;font-weight:600\">").Append(WebUtility.HtmlEncode(line.Label));
            html.Append("</th><td style=\"").Append(cell).Append("\">").Append(WebUtility.HtmlEncode(line.Value)).Append("</td></tr>");
        }

        html.Append("</table>");
        if (message.UnitsHeading is not null)
        {
            html.Append("<h2 style=\"font-size:14px;margin:16px 0 4px\">").Append(WebUtility.HtmlEncode(message.UnitsHeading)).Append("</h2>");
            html.Append("<table role=\"presentation\" style=\"border-collapse:collapse\">");
            foreach (var unit in message.Units)
            {
                html.Append("<tr><td style=\"").Append(cell).Append(";font-family:Consolas,monospace\">").Append(WebUtility.HtmlEncode(unit.Name));
                html.Append("</td><td style=\"").Append(cell).Append("\">").Append(WebUtility.HtmlEncode(unit.Text)).Append("</td></tr>");
            }

            html.Append("</table>");
        }

        html.Append("<p style=\"margin:16px 0 0;color:#57606a;font-size:12px\">").Append(WebUtility.HtmlEncode(message.Footer)).Append("</p></body></html>");
        return html.ToString();
    }

    private MailServerSettings ServerOf(NotificationChannel channel)
    {
        if (UsesSystemServer(channel) && SystemServer is { IsConfigured: true } system)
        {
            return new MailServerSettings(
                system.Host!.Trim(),
                system.Port,
                system.Security,
                string.IsNullOrWhiteSpace(system.User) ? null : system.User.Trim(),
                system.From!.Trim(),
                MailServerOptions.PasswordSecretName);
        }

        return new MailServerSettings(
            channel.GetString(HostSetting)!,
            (int)channel.GetInt64(PortSetting)!.Value,
            channel.GetString(SecuritySetting)!,
            channel.GetString(UserSetting),
            channel.GetString(FromSetting)!,
            NotificationSecretNames.For(channel.Id, PasswordSecret));
    }

    private static SecureSocketOptions SocketOptionsOf(string? security) => security switch
    {
        SecurityTls => SecureSocketOptions.SslOnConnect,
        SecurityNone => SecureSocketOptions.None,
        _ => SecureSocketOptions.StartTls,
    };

    private static bool IsAddress(string value)
        => value.Length <= MaxAddressLength
           && MailboxAddress.TryParse(value, out var mailbox)
           && mailbox.Address.Contains('@', StringComparison.Ordinal)
           && !value.Any(char.IsControl);

    private static string Short(string text) => text.Length > 300 ? text[..300] : text;
}

internal sealed record MailServerSettings(string Host, int Port, string Security, string? User, string From, string PasswordSecretName);
