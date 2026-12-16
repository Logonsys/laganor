using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Laganor.Core.Notifications;

namespace Laganor.Notifications.Tests;

internal sealed class MemorySecrets : INotificationSecretSource
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    public MemorySecrets Set(string channelId, string field, string value)
    {
        _values[NotificationSecretNames.For(channelId, field)] = value;
        return this;
    }

    public MemorySecrets SetNamed(string name, string value)
    {
        _values[name] = value;
        return this;
    }

    public string? GetString(string name) => _values.GetValueOrDefault(name);
}

internal sealed class FixedOptions<T>(T value) : Microsoft.Extensions.Options.IOptionsMonitor<T>
{
    public T CurrentValue { get; set; } = value;

    public T Get(string? name) => CurrentValue;

    public IDisposable? OnChange(Action<T, string?> listener) => null;
}

internal static class Samples
{
    public static readonly DateTimeOffset Now = new(2026, 12, 4, 2, 15, 30, TimeSpan.Zero);

    public static NotificationEvent FailedBackup() => new(NotificationEventKinds.BackupPartial, NotificationSeverity.Warning, Now)
    {
        SourceId = "erp",
        SourceName = "ERP production",
        EngineId = "sqlserver",
        JobName = "Nightly full",
        Trigger = "scheduled",
        StartedUtc = Now.AddMinutes(-12),
        Duration = TimeSpan.FromMinutes(12) + TimeSpan.FromSeconds(4),
        SizeBytes = 5L * 1024 * 1024 * 1024,
        Units =
        [
            new NotificationUnit("Billing", NotificationOutcomes.Succeeded) { BackupKind = "full", SizeBytes = 5L * 1024 * 1024 * 1024 },
            new NotificationUnit("Sales <archive>", NotificationOutcomes.Failed) { BackupKind = "full", FailureCode = "storage.access-denied" },
        ],
    };

    public static NotificationMessage Message(NotificationEvent? notification = null, string language = "en")
        => new NotificationRenderer(new Failures(), "backup-01").Render(notification ?? FailedBackup(), CultureInfo.GetCultureInfo(language));

    public static NotificationChannel Channel(string kind, string id = "ops", JsonObject? settings = null) => new()
    {
        Id = id,
        Name = "Operations",
        Kind = kind,
        Settings = settings ?? [],
        Events = [.. NotificationEventKinds.Subscribable],
    };

    internal sealed class Failures : IFailureTextSource
    {
        public string? Describe(string code, string? engineId, CultureInfo culture)
            => code == "storage.access-denied" ? (culture.TwoLetterISOLanguageName == "tr" ? "Eri\u015fim reddedildi." : "Access was denied.") : null;
    }
}

internal sealed record ReceivedRequest(string Method, string Path, IReadOnlyDictionary<string, string> Headers, byte[] Body)
{
    public JsonObject Json => (JsonObject)JsonNode.Parse(Body)!;
}

internal sealed class FakeHttpReceiver : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public FakeHttpReceiver()
    {
        _listener.Start();
        _loop = Task.Run(AcceptAsync);
    }

    public ConcurrentQueue<ReceivedRequest> Requests { get; } = new();

    public ConcurrentQueue<int> Statuses { get; } = new();

    public string Address => string.Create(CultureInfo.InvariantCulture, $"http:{"/"}{"/"}127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/hooks/laganor?token=abc");

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _loop;
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }

        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var buffer = new List<byte>();
            var one = new byte[1];
            while (!Ends(buffer))
            {
                if (await stream.ReadAsync(one) == 0)
                {
                    return;
                }

                buffer.Add(one[0]);
            }

            var head = Encoding.ASCII.GetString([.. buffer]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            var request = head[0].Split(' ');
            var headers = head.Skip(1).Select(l => l.Split(':', 2)).ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.OrdinalIgnoreCase);
            var body = new byte[int.Parse(headers.GetValueOrDefault("Content-Length", "0"), CultureInfo.InvariantCulture)];
            await stream.ReadExactlyAsync(body);
            Requests.Enqueue(new ReceivedRequest(request[0], request[1], headers, body));
            var status = Statuses.TryDequeue(out var next) ? next : 200;
            await stream.WriteAsync(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"HTTP/1.1 {status} X\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")));
        }
    }

    private static bool Ends(List<byte> buffer)
        => buffer.Count >= 4 && buffer[^4] == '\r' && buffer[^3] == '\n' && buffer[^2] == '\r' && buffer[^1] == '\n';
}

internal sealed record ReceivedMail(string From, IReadOnlyList<string> Recipients, string Data, bool Encrypted, string? User);

internal sealed class FakeSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly X509Certificate2 _certificate = NewCertificate();
    private readonly Task _loop;

    public FakeSmtpServer(bool implicitTls = false, bool offerStartTls = true)
    {
        ImplicitTls = implicitTls;
        OfferStartTls = offerStartTls;
        _listener.Start();
        _loop = Task.Run(AcceptAsync);
    }

    public bool ImplicitTls { get; }

    public bool OfferStartTls { get; }

    public string User { get; set; } = "mailer";

    public string Password { get; set; } = "mail-secret-for-tests";

    public HashSet<string> RejectedRecipients { get; } = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentQueue<string> DataReplies { get; } = new();

    public ConcurrentQueue<ReceivedMail> Mails { get; } = new();

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public string CertificateHash => _certificate.GetCertHashString();

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _loop;
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }

        _certificate.Dispose();
        _stop.Dispose();
    }

    private static X509Certificate2 NewCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                await TalkAsync(client.GetStream());
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    private async Task TalkAsync(Stream stream)
    {
        var encrypted = false;
        if (ImplicitTls)
        {
            stream = await SecureAsync(stream);
            encrypted = true;
        }

        string? user = null;
        string from = "";
        var recipients = new List<string>();
        await SendAsync(stream, "220 fake.test ESMTP");
        while (await ReadLineAsync(stream) is { } line)
        {
            var command = line.Split(' ', 2)[0].ToUpperInvariant();
            switch (command)
            {
                case "EHLO" or "HELO":
                    await SendAsync(stream, "250-fake.test");
                    if (OfferStartTls && !encrypted)
                    {
                        await SendAsync(stream, "250-STARTTLS");
                    }

                    if (encrypted)
                    {
                        await SendAsync(stream, "250-AUTH PLAIN LOGIN");
                    }

                    await SendAsync(stream, "250 8BITMIME");
                    break;
                case "STARTTLS":
                    await SendAsync(stream, "220 ready");
                    stream = await SecureAsync(stream);
                    encrypted = true;
                    break;
                case "AUTH":
                    user = await AuthenticateAsync(stream, line);
                    await SendAsync(stream, user is null ? "535 5.7.8 authentication failed" : "235 2.7.0 accepted");
                    break;
                case "MAIL":
                    from = Address(line);
                    recipients.Clear();
                    await SendAsync(stream, "250 ok");
                    break;
                case "RCPT":
                    var to = Address(line);
                    if (RejectedRecipients.Contains(to))
                    {
                        await SendAsync(stream, "550 5.1.1 no such user");
                    }
                    else
                    {
                        recipients.Add(to);
                        await SendAsync(stream, "250 ok");
                    }

                    break;
                case "DATA":
                    await SendAsync(stream, "354 go ahead");
                    var data = new StringBuilder();
                    while (await ReadLineAsync(stream) is { } dataLine && dataLine != ".")
                    {
                        data.Append(dataLine.StartsWith("..", StringComparison.Ordinal) ? dataLine[1..] : dataLine).Append("\r\n");
                    }

                    var reply = DataReplies.TryDequeue(out var next) ? next : "250 queued";
                    if (reply.StartsWith('2'))
                    {
                        Mails.Enqueue(new ReceivedMail(from, [.. recipients], data.ToString(), encrypted, user));
                    }

                    await SendAsync(stream, reply);
                    break;
                case "QUIT":
                    await SendAsync(stream, "221 bye");
                    return;
                default:
                    await SendAsync(stream, "250 ok");
                    break;
            }
        }
    }

    private async Task<string?> AuthenticateAsync(Stream stream, string line)
    {
        var parts = line.Split(' ');
        string user;
        string password;
        if (parts[1].Equals("PLAIN", StringComparison.OrdinalIgnoreCase))
        {
            var blob = parts.Length > 2 ? parts[2] : await PromptAsync(stream, "334 ");
            var fields = Encoding.UTF8.GetString(Convert.FromBase64String(blob)).Split('\0');
            (user, password) = (fields[^2], fields[^1]);
        }
        else
        {
            user = Encoding.UTF8.GetString(Convert.FromBase64String(parts.Length > 2 ? parts[2] : await PromptAsync(stream, "334 VXNlcm5hbWU6")));
            password = Encoding.UTF8.GetString(Convert.FromBase64String(await PromptAsync(stream, "334 UGFzc3dvcmQ6")));
        }

        return user == User && password == Password ? user : null;
    }

    private static async Task<string> PromptAsync(Stream stream, string prompt)
    {
        await SendAsync(stream, prompt);
        return await ReadLineAsync(stream) ?? "";
    }

    private async Task<Stream> SecureAsync(Stream stream)
    {
        var secure = new SslStream(stream, leaveInnerStreamOpen: false);
        await secure.AuthenticateAsServerAsync(_certificate);
        return secure;
    }

    private static string Address(string line)
    {
        var start = line.IndexOf('<', StringComparison.Ordinal);
        var end = line.IndexOf('>', StringComparison.Ordinal);
        return start >= 0 && end > start ? line[(start + 1)..end] : "";
    }

    private static Task SendAsync(Stream stream, string line) => stream.WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n")).AsTask();

    private static async Task<string?> ReadLineAsync(Stream stream)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            if (await stream.ReadAsync(one) == 0)
            {
                return bytes.Count == 0 ? null : Encoding.UTF8.GetString([.. bytes]);
            }

            if (one[0] == '\n')
            {
                if (bytes.Count > 0 && bytes[^1] == '\r')
                {
                    bytes.RemoveAt(bytes.Count - 1);
                }

                return Encoding.UTF8.GetString([.. bytes]);
            }

            bytes.Add(one[0]);
        }
    }
}
