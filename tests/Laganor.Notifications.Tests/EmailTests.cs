using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Laganor.Core.Notifications;
using MailKit.Net.Smtp;
using Xunit;

namespace Laganor.Notifications.Tests;

public sealed class EmailTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static NotificationChannel Channel(int port, string security, bool withUser = true, params string[] to) => Samples.Channel(
        EmailProvider.ProviderKind,
        settings: new JsonObject
        {
            [EmailProvider.HostSetting] = "localhost",
            [EmailProvider.PortSetting] = port,
            [EmailProvider.SecuritySetting] = security,
            [EmailProvider.UserSetting] = withUser ? "mailer" : null,
            [EmailProvider.FromSetting] = "Laganor <laganor@example.com>",
            [EmailProvider.ToSetting] = new JsonArray([.. (to.Length == 0 ? ["ops@example.com", "dba@example.com"] : to).Select(a => JsonValue.Create(a))]),
        });

    private static EmailProvider Trusting(FakeSmtpServer server) => new()
    {
        CreateClient = () => new SmtpClient
        {
            ServerCertificateValidationCallback = (_, certificate, _, _) => string.Equals(certificate?.GetCertHashString(), server.CertificateHash, StringComparison.Ordinal),
        },
    };

    private static MemorySecrets Password(string value = "mail-secret-for-tests") => new MemorySecrets().Set("ops", EmailProvider.PasswordSecret, value);

    [Fact]
    public async Task TheMessageIsSentOverStartTlsAfterSigningInWithTextAndHtmlParts()
    {
        await using var server = new FakeSmtpServer();

        await Trusting(server).SendAsync(Channel(server.Port, EmailProvider.SecurityStartTls), Samples.Message(), Password(), Token);

        var mail = Assert.Single(server.Mails);
        Assert.True(mail.Encrypted);
        Assert.Equal("mailer", mail.User);
        Assert.Equal("laganor@example.com", mail.From);
        Assert.Equal(["ops@example.com", "dba@example.com"], mail.Recipients);
        Assert.Contains("Subject: [Laganor] Backup completed with errors: ERP production", mail.Data, StringComparison.Ordinal);
        Assert.Contains("Auto-Submitted: auto-generated", mail.Data, StringComparison.Ordinal);
        Assert.Contains("X-Laganor-Event: backup.completed-with-errors", mail.Data, StringComparison.Ordinal);
        Assert.Contains("multipart/alternative", mail.Data, StringComparison.Ordinal);
        Assert.Contains("text/plain", mail.Data, StringComparison.Ordinal);
        Assert.Contains("text/html", mail.Data, StringComparison.Ordinal);
        Assert.DoesNotContain("mail-secret-for-tests", mail.Data, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChannelOnTheSystemMailServerSendsWithItsSettingsAndPassword()
    {
        await using var server = new FakeSmtpServer { User = "relay", Password = "relay-secret-for-tests" };
        var options = new FixedOptions<Laganor.Core.Configuration.LaganorOptions>(new()
        {
            MailServer = new() { Host = "localhost", Port = server.Port, Security = EmailProvider.SecurityStartTls, User = "relay", From = "Backups <backups@example.com>" },
        });
        var provider = new EmailProvider(options)
        {
            CreateClient = () => new SmtpClient
            {
                ServerCertificateValidationCallback = (_, certificate, _, _) => string.Equals(certificate?.GetCertHashString(), server.CertificateHash, StringComparison.Ordinal),
            },
        };
        var channel = Samples.Channel(
            EmailProvider.ProviderKind,
            settings: new JsonObject
            {
                [EmailProvider.ServerSetting] = EmailProvider.ServerSystem,
                [EmailProvider.ToSetting] = new JsonArray("ops@example.com"),
            });
        var secrets = new MemorySecrets().SetNamed(Laganor.Core.Configuration.MailServerOptions.PasswordSecretName, "relay-secret-for-tests");

        Assert.Empty(provider.Validate(channel));
        await provider.SendAsync(channel, Samples.Message(), secrets, Token);

        var mail = Assert.Single(server.Mails);
        Assert.True(mail.Encrypted);
        Assert.Equal("relay", mail.User);
        Assert.Equal("backups@example.com", mail.From);
        Assert.Equal(["ops@example.com"], mail.Recipients);
        Assert.Equal(EmailProvider.ServerSystem, EmailProvider.DefaultServer(options.CurrentValue.MailServer));
    }

    [Fact]
    public void TheSystemMailServerMustBeSetUpBeforeAChannelUsesIt()
    {
        var options = new FixedOptions<Laganor.Core.Configuration.LaganorOptions>(new());
        var provider = new EmailProvider(options);
        var channel = Samples.Channel(
            EmailProvider.ProviderKind,
            settings: new JsonObject
            {
                [EmailProvider.ServerSetting] = EmailProvider.ServerSystem,
                [EmailProvider.ToSetting] = new JsonArray("ops@example.com"),
            });

        var problem = Assert.Single(provider.Validate(channel));

        Assert.Equal((NotificationErrors.MailServerNotSet, EmailProvider.ServerSetting), (problem.Code, problem.Field));
        Assert.Equal(EmailProvider.ServerOwn, EmailProvider.DefaultServer(options.CurrentValue.MailServer));
    }

    [Fact]
    public void AChannelWithoutAServerChoiceKeepsItsOwnSettings()
    {
        var provider = new EmailProvider(new FixedOptions<Laganor.Core.Configuration.LaganorOptions>(new()
        {
            MailServer = new() { Host = "relay.example.com", From = "backups@example.com" },
        }));
        var own = Channel(25, EmailProvider.SecurityStartTls);
        var missingHost = Channel(25, EmailProvider.SecurityStartTls);
        missingHost.Settings.Remove(EmailProvider.HostSetting);

        Assert.Null(own.GetString(EmailProvider.ServerSetting));
        Assert.Empty(provider.Validate(own));
        Assert.Contains(provider.Validate(missingHost), p => p.Field == EmailProvider.HostSetting);
        Assert.All(
            provider.Description.Fields.Where(f => f.Name is not (EmailProvider.ServerSetting or EmailProvider.ToSetting)),
            f => Assert.Equal("server=own|", f.VisibleWhen));
    }

    [Fact]
    public async Task TheMessageIsSentOverImplicitTls()
    {
        await using var server = new FakeSmtpServer(implicitTls: true);

        await Trusting(server).SendAsync(Channel(server.Port, EmailProvider.SecurityTls), Samples.Message(), Password(), Token);

        Assert.True(Assert.Single(server.Mails).Encrypted);
    }

    [Fact]
    public async Task ARelayWithoutSignInIsUsedWithoutEncryptionOnlyWhenChosen()
    {
        await using var server = new FakeSmtpServer(offerStartTls: false);

        await new EmailProvider().SendAsync(Channel(server.Port, EmailProvider.SecurityNone, withUser: false), Samples.Message(), new MemorySecrets(), Token);

        var mail = Assert.Single(server.Mails);
        Assert.False(mail.Encrypted);
        Assert.Null(mail.User);
    }

    [Fact]
    public async Task ACertificateThatIsNotTrustedStopsTheMessage()
    {
        await using var server = new FakeSmtpServer();

        var failure = await Assert.ThrowsAsync<NotificationException>(() =>
            new EmailProvider().SendAsync(Channel(server.Port, EmailProvider.SecurityStartTls), Samples.Message(), Password(), Token));

        Assert.Equal(NotificationErrors.TlsFailed, failure.Code);
        Assert.False(failure.Transient);
        Assert.Empty(server.Mails);
    }

    [Fact]
    public async Task AServerWithoutStartTlsIsNotUsedWhenStartTlsIsRequired()
    {
        await using var server = new FakeSmtpServer(offerStartTls: false);

        var failure = await Assert.ThrowsAsync<NotificationException>(() =>
            Trusting(server).SendAsync(Channel(server.Port, EmailProvider.SecurityStartTls), Samples.Message(), Password(), Token));

        Assert.Equal(NotificationErrors.TlsFailed, failure.Code);
        Assert.Empty(server.Mails);
    }

    [Fact]
    public async Task AWrongPasswordIsAnAuthenticationFailureThatIsNotRetried()
    {
        await using var server = new FakeSmtpServer();

        var failure = await Assert.ThrowsAsync<NotificationException>(() =>
            Trusting(server).SendAsync(Channel(server.Port, EmailProvider.SecurityStartTls), Samples.Message(), Password("wrong-password-for-tests"), Token));

        Assert.Equal(NotificationErrors.AuthenticationFailed, failure.Code);
        Assert.False(failure.Transient);
        Assert.DoesNotContain("wrong-password-for-tests", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARefusedRecipientIsReportedAsSuch()
    {
        await using var server = new FakeSmtpServer();
        server.RejectedRecipients.Add("gone@example.com");

        var failure = await Assert.ThrowsAsync<NotificationException>(() =>
            Trusting(server).SendAsync(Channel(server.Port, EmailProvider.SecurityStartTls, true, "gone@example.com"), Samples.Message(), Password(), Token));

        Assert.Equal(NotificationErrors.RecipientRejected, failure.Code);
        Assert.False(failure.Transient);
    }

    [Fact]
    public async Task ATemporaryRefusalIsWorthRetrying()
    {
        await using var server = new FakeSmtpServer();
        server.DataReplies.Enqueue("451 4.3.0 try again later");

        var failure = await Assert.ThrowsAsync<NotificationException>(() =>
            Trusting(server).SendAsync(Channel(server.Port, EmailProvider.SecurityStartTls), Samples.Message(), Password(), Token));

        Assert.Equal(NotificationErrors.Rejected, failure.Code);
        Assert.True(failure.Transient);
        Assert.StartsWith("SMTP 451", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AServerThatDoesNotListenIsUnreachable()
    {
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();

        var failure = await Assert.ThrowsAsync<NotificationException>(() =>
            new EmailProvider().SendAsync(Channel(port, EmailProvider.SecurityStartTls), Samples.Message(), Password(), Token));

        Assert.Equal(NotificationErrors.Unreachable, failure.Code);
        Assert.True(failure.Transient);
    }

    [Fact]
    public async Task AMissingPasswordIsNoticedBeforeAnyConnection()
    {
        var failure = await Assert.ThrowsAsync<NotificationException>(() =>
            new EmailProvider().SendAsync(Channel(1, EmailProvider.SecurityStartTls), Samples.Message(), new MemorySecrets(), Token));

        Assert.Equal(NotificationErrors.SecretMissing, failure.Code);
    }

    [Fact]
    public void SettingsAreCheckedFieldByField()
    {
        var provider = new EmailProvider();
        var bad = Samples.Channel(EmailProvider.ProviderKind, settings: new JsonObject
        {
            [EmailProvider.HostSetting] = "not a host",
            [EmailProvider.PortSetting] = 70000,
            [EmailProvider.SecuritySetting] = "plain",
            [EmailProvider.FromSetting] = "nobody",
            [EmailProvider.ToSetting] = new JsonArray("ops@example.com", "OPS@example.com"),
        });
        var insecure = Channel(25, EmailProvider.SecurityNone);

        Assert.Empty(provider.Validate(Channel(587, EmailProvider.SecurityStartTls)));
        Assert.Equal(
            [EmailProvider.HostSetting, EmailProvider.PortSetting, EmailProvider.SecuritySetting, EmailProvider.FromSetting, EmailProvider.ToSetting],
            provider.Validate(bad).Select(d => d.Field));
        Assert.Equal(
            [NotificationErrors.SettingRequired, NotificationErrors.SettingInvalid, NotificationErrors.SettingInvalid, NotificationErrors.SettingRequired, NotificationErrors.SettingRequired],
            provider.Validate(Samples.Channel(EmailProvider.ProviderKind)).Select(d => d.Code));
        Assert.Equal(new NotificationDiagnostic(NotificationErrors.InsecureAddress, EmailProvider.SecuritySetting), Assert.Single(provider.Validate(insecure)));
    }

    [Fact]
    public void TheHtmlPartEscapesNamesTakenFromDatabases()
    {
        var html = EmailProvider.Html(Samples.Message());
        var text = EmailProvider.PlainText(Samples.Message());

        Assert.Contains("Sales &lt;archive&gt;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<archive>", html, StringComparison.Ordinal);
        Assert.Contains("  Sales <archive>: full, failed: Access was denied. (storage.access-denied)", text, StringComparison.Ordinal);
    }
}
