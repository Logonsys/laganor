using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Laganor.Core.Platform;
using Laganor.Persistence.Audit;
using Laganor.Server.Hosting;
using Laganor.Server.Identity;
using Laganor.Server.Network;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class NetworkConfigurationTests
{
    private static readonly string[] _badProxies = ["not-an-address"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void EnvironmentAndCommandLineWinOverLaganorJsonWhichWinsOverTheConsoleFile()
    {
        var sources = new NetworkSources(
            [new("Server:Listen:0", "127.0.0.1:9000"), new("Home", "x")],
            new Dictionary<string, string?> { ["Server:Tls:Mode"] = "provided", ["Server:Tls:CertificatePath"] = "/etc/c.pem" });
        var file = new Dictionary<string, string?>
        {
            ["Server:Listen:0"] = "0.0.0.0:9443",
            ["Server:Listen:1"] = "10.0.0.1:9443",
            ["Server:Tls:Mode"] = "self-signed",
            ["Server:Proxy:KnownProxies:0"] = "10.0.0.5",
        };

        var composed = sources.Compose(file);

        Assert.Equal(NetworkValueSource.Environment, sources.SourceOf(NetworkFields.Listen, file));
        Assert.Equal(NetworkValueSource.BootstrapFile, sources.SourceOf(NetworkFields.TlsMode, file));
        Assert.Equal(NetworkValueSource.File, sources.SourceOf(NetworkFields.KnownProxies, file));
        Assert.Equal(NetworkValueSource.Default, sources.SourceOf(NetworkFields.KnownNetworks, file));
        Assert.Equal("127.0.0.1:9000", composed["Server:Listen:0"]);
        Assert.False(composed.ContainsKey("Server:Listen:1"));
        Assert.Equal("provided", composed["Server:Tls:Mode"]);
        Assert.Equal("10.0.0.5", composed["Server:Proxy:KnownProxies:0"]);
        Assert.True(sources.IsLocked(NetworkFields.Listen));
        Assert.True(sources.IsLocked(NetworkFields.CertificatePath));
        Assert.False(sources.IsLocked(NetworkFields.KnownProxies));
    }

    [Fact]
    public async Task TheConfigurationReportsEachFieldsSourceAndLockedFieldsAreNotWritten()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();

        using var response = await admin.GetAsync("/api/v1/system/network");
        var body = await response.Body();
        using var saved = await admin.PutAsync("/api/v1/system/network", new { reach = "local", address = "127.0.0.1", port = 8443, certificate = "provided", certificatePath = "C:" }, response.ETag());

        Assert.Equal("\"0\"", response.ETag());
        Assert.Equal("local", body.GetProperty("reach").GetString());
        Assert.Equal("none", body.GetProperty("certificate").GetString());
        Assert.Equal("environment", body.GetProperty("sources").GetProperty("tlsMode").GetString());
        Assert.Equal("default", body.GetProperty("sources").GetProperty("listen").GetString());
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var stored = BootstrapConfigurationFile(factory);
        Assert.Equal("127.0.0.1:8443", stored["Server:Listen:0"]);
        Assert.False(stored.ContainsKey("Server:Tls:Mode"));
        Assert.False(stored.ContainsKey("Server:Tls:CertificatePath"));
        Assert.Equal("file", (await saved.Body()).GetProperty("configuration").GetProperty("sources").GetProperty("listen").GetString());
        Assert.True(factory.Service<IDataDirectoryHardening>().CheckPrivateFile(Path.Combine(factory.Private, "network.json")).IsHardened);
    }

    [Fact]
    public async Task ProposalsAreValidatedField()
    {
        await using var factory = new LaganorFactory().With("Server:Tls:Mode", null);
        using var admin = await factory.CompleteSetupAsync();
        using var busy = new TcpListener(IPAddress.Loopback, 0);
        busy.Start();
        var busyPort = ((IPEndPoint)busy.LocalEndpoint).Port;

        var notLocal = await ErrorsAsync(admin, new { reach = "network", address = "203.0.113.77", port = 9443, certificate = "self-signed" });
        var inUse = await ErrorsAsync(admin, new { reach = "local", address = "127.0.0.1", port = busyPort, certificate = "self-signed" });
        var loopbackForNetwork = await ErrorsAsync(admin, new { reach = "network", address = "127.0.0.1", port = 9443, certificate = "self-signed" });
        var localElsewhere = await ErrorsAsync(admin, new { reach = "local", address = "0.0.0.0", port = 9443, certificate = "self-signed" });
        var noProxy = await ErrorsAsync(admin, new { reach = "proxy", address = "*", port = 9443, certificate = "self-signed", trustedProxies = Array.Empty<string>() });
        var badProxy = await ErrorsAsync(admin, new { reach = "proxy", address = "*", port = 9443, certificate = "self-signed", trustedProxies = _badProxies });
        var noCertificate = await ErrorsAsync(admin, new { reach = "local", address = "localhost", port = 9443, certificate = "provided" });
        var missingFile = await ErrorsAsync(admin, new { reach = "local", address = "localhost", port = 9443, certificate = "provided", certificatePath = Path.Combine(factory.Home, "missing.pem") });
        var badAddress = await ErrorsAsync(admin, new { reach = "network", address = "backup.example", port = 9443, certificate = "self-signed" });
        var plain = await ErrorsAsync(admin, new { reach = "network", address = "*", port = 9443, certificate = "none" });

        Assert.Equal(("address", "server.address-not-local"), notLocal);
        Assert.Equal(("port", "server.port-in-use"), inUse);
        Assert.Equal(("address", "api.value-not-allowed"), loopbackForNetwork);
        Assert.Equal(("address", "api.value-not-allowed"), localElsewhere);
        Assert.Equal(("trustedProxies", "server.proxy-required"), noProxy);
        Assert.Equal(("trustedProxies", "server.proxy-address-invalid"), badProxy);
        Assert.Equal(("certificatePath", "server.tls-certificate-missing"), noCertificate);
        Assert.Equal(("certificatePath", "server.tls-certificate-missing"), missingFile);
        Assert.Equal(("address", "server.listen-address-invalid"), badAddress);
        Assert.Equal(("certificate", "api.value-not-allowed"), plain);
        Assert.False(File.Exists(Path.Combine(factory.Private, "network.json")));
    }

    [Fact]
    public async Task ThePreviewShowsTheUrlAndTheFingerprintThatWillBeServed()
    {
        await using var factory = new LaganorFactory().With("Server:Tls:Mode", null);
        using var admin = await factory.CompleteSetupAsync();
        var certificates = Path.Combine(factory.Home, "certs");
        Directory.CreateDirectory(certificates);
        var (certificatePath, keyPath, fingerprint, keyPem) = WritePem(certificates);

        using var selfSigned = await admin.PostAsync("/api/v1/system/network/preview", new { reach = "network", address = "*", port = 9443, certificate = "self-signed" });
        var preview = await selfSigned.Body();
        var network = await admin.GetAsync("/api/v1/system/network");
        using var applied = await admin.PutAsync("/api/v1/system/network", new { reach = "network", address = "*", port = 9443, certificate = "self-signed" }, network.ETag());
        using var provided = await admin.PostAsync("/api/v1/system/network/preview", new { reach = "local", address = "localhost", port = 9443, certificate = "provided", certificatePath, keyPath });
        var providedPreview = await provided.Body();

        Assert.Equal(HttpStatusCode.OK, selfSigned.StatusCode);
        Assert.StartsWith("https" + Uri.SchemeDelimiter, preview.GetProperty("url").GetString(), StringComparison.Ordinal);
        Assert.EndsWith(":9443", preview.GetProperty("url").GetString(), StringComparison.Ordinal);
        Assert.True(preview.GetProperty("changed").GetBoolean());
        Assert.Matches("^([0-9A-F]{2}:){31}[0-9A-F]{2}$", preview.GetProperty("fingerprintSha256").GetString());
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        Assert.Equal(preview.GetProperty("fingerprintSha256").GetString(), factory.Service<CertificateProvider>().Info!.FingerprintSha256);
        Assert.Equal(fingerprint, providedPreview.GetProperty("fingerprintSha256").GetString());
        Assert.Equal("https" + Uri.SchemeDelimiter + "localhost:9443", providedPreview.GetProperty("url").GetString());
        var everything = factory.Logs.Everything() + string.Join("\n", (await factory.AuditAsync()).Select(a => a.Detail))
                         + await File.ReadAllTextAsync(Path.Combine(factory.Private, "network.json"), Ct) + await provided.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain(keyPem.Split('\n')[1], everything, StringComparison.Ordinal);
        var change = Assert.Single(await factory.AuditAsync(), a => a.Action == "server.network-changed");
        Assert.Equal("admin", change.Actor.Name);
        Assert.Contains("localhost:8443", change.Detail, StringComparison.Ordinal);
        Assert.Contains("*:9443", change.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SavingNeedsTheCurrentVersionAndTheFileIsReadAtTheNextStart()
    {
        using var home = new TempHome();
        await using (var first = new LaganorFactory(home).With("Server:Tls:Mode", null))
        {
            using var admin = await first.CompleteSetupAsync();
            using var stale = await admin.PutAsync("/api/v1/system/network", new { reach = "local", address = "localhost", port = 9555, certificate = "self-signed" }, "\"3\"");
            using var saved = await admin.PutAsync("/api/v1/system/network", new { reach = "local", address = "localhost", port = 9555, certificate = "self-signed" }, "\"0\"");
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            Assert.Equal("\"1\"", saved.ETag());
        }

        await using var second = new LaganorFactory(home).With("Server:Tls:Mode", null);
        using var again = await second.SignInAsync("admin", TestPasswords.Admin);
        var configuration = await again.JsonAsync("/api/v1/system/network");

        Assert.Equal(9555, configuration.GetProperty("port").GetInt32());
        Assert.Equal("file", configuration.GetProperty("sources").GetProperty("listen").GetString());
        Assert.Equal("file", configuration.GetProperty("sources").GetProperty("tlsMode").GetString());
        Assert.Equal(1, configuration.GetProperty("version").GetInt64());
        Assert.Equal(["localhost:9555"], second.Service<NetworkRuntime>().Current.Listen.Select(l => l.ToString()));
    }

    [Fact]
    public async Task AChangedAddressIsBoundWithoutARestart()
    {
        using var home = new TempHome();
        var first = FreePort();
        var initial = LaganorServer.Build(["--home", home.Path, "--Server:Listen:0=127.0.0.1:0", "--Secrets:Protector=keyfile", "--Logging:Console:Format=off"], KestrelHost.Quiet);
        await initial.StartAsync(Ct);
        await initial.StopAsync(Ct);
        await initial.DisposeAsync();
        await File.WriteAllTextAsync(Path.Combine(home.Private, "network.json"), $$"""{ "Version": 1, "Server": { "Listen": [ "127.0.0.1:{{first}}" ] } }""", Ct);
        var app = LaganorServer.Build(["--home", home.Path, "--Secrets:Protector=keyfile", "--Logging:Console:Format=off"], KestrelHost.Quiet);
        await app.StartAsync(Ct);
        try
        {
            using var handler = new SocketsHttpHandler
            {
                CookieContainer = new CookieContainer(),
                SslOptions = new System.Net.Security.SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, certificate, _, _) => Pinned(app, certificate) },
            };
            using var client = new HttpClient(handler);
            var origin = new Uri("https" + Uri.SchemeDelimiter + "127.0.0.1:" + first);
            var token = (await File.ReadAllTextAsync(Path.Combine(home.Private, "setup-token"), Ct)).Trim();
            using (var setup = await client.PostAsJsonAsync(new Uri(origin, "/api/v1/setup"), new { token, userName = "admin", password = TestPasswords.Admin }, Ct))
            {
                Assert.Equal(HttpStatusCode.Created, setup.StatusCode);
            }

            string csrf;
            using (var signIn = await client.PostAsJsonAsync(new Uri(origin, "/api/v1/auth/sign-in"), new { userName = "admin", password = TestPasswords.Admin }, Ct))
            {
                csrf = (await signIn.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("csrfToken").GetString()!;
            }

            var second = FreePort();
            using var request = new HttpRequestMessage(HttpMethod.Put, new Uri(origin, "/api/v1/system/network"))
            {
                Content = JsonContent.Create(new { reach = "local", address = "127.0.0.1", port = second, certificate = "self-signed" }),
            };
            request.Headers.Add(SessionCookie.CsrfHeader, csrf);
            request.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
            using var response = await client.SendAsync(request, Ct);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(body.GetProperty("rebinding").GetBoolean());
            Assert.Equal("https" + Uri.SchemeDelimiter + "127.0.0.1:" + second, body.GetProperty("url").GetString());
            using var fresh = new HttpClient(new SocketsHttpHandler { SslOptions = new System.Net.Security.SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, certificate, _, _) => Pinned(app, certificate) } });
            await LaganorFactory.WaitForAsync(async () =>
            {
                try
                {
                    using var health = await fresh.GetAsync(new Uri("https" + Uri.SchemeDelimiter + "127.0.0.1:" + second + "/healthz"), Ct);
                    return health.StatusCode == HttpStatusCode.OK;
                }
                catch (HttpRequestException)
                {
                    return false;
                }
            });
            await LaganorFactory.WaitForAsync(async () =>
            {
                try
                {
                    using var tcp = new TcpClient();
                    await tcp.ConnectAsync(IPAddress.Loopback, first, Ct);
                    return false;
                }
                catch (SocketException)
                {
                    return true;
                }
            });
            Assert.Contains("127.0.0.1:" + second, await File.ReadAllTextAsync(Path.Combine(home.Private, "network.json"), Ct), StringComparison.Ordinal);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
            await app.DisposeAsync();
        }
    }

    private static bool Pinned(Microsoft.AspNetCore.Builder.WebApplication app, X509Certificate? certificate)
        => certificate is not null
           && CertificateProvider.Fingerprint(X509CertificateLoader.LoadCertificate(certificate.GetRawCertData())) == app.Services.GetRequiredService<CertificateProvider>().Info?.FingerprintSha256;

    private static Dictionary<string, string?> BootstrapConfigurationFile(LaganorFactory factory)
        => new(Laganor.Core.Configuration.BootstrapConfiguration.ReadNetworkFile(Path.Combine(factory.Private, "network.json")));

    private static async Task<(string Field, string Code)> ErrorsAsync(ApiSession admin, object body)
    {
        using var response = await admin.PostAsync("/api/v1/system/network/preview", body);
        var json = await response.Body();
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, json.ToString());
        var error = json.GetProperty("errors")[0];
        return (error.GetProperty("field").GetString()!, error.GetProperty("code").GetString()!);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static (string Certificate, string Key, string Fingerprint, string KeyPem) WritePem(string directory)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=console.example", key, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30));
        var certificatePath = Path.Combine(directory, "console.crt");
        var keyPath = Path.Combine(directory, "console.key");
        var keyPem = key.ExportPkcs8PrivateKeyPem();
        File.WriteAllText(certificatePath, certificate.ExportCertificatePem());
        File.WriteAllText(keyPath, keyPem);
        return (certificatePath, keyPath, CertificateProvider.Fingerprint(certificate), keyPem);
    }
}
