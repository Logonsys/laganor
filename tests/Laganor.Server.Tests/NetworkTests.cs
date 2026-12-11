using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Laganor.Core.Secrets;
using Laganor.Server.Hosting;
using Laganor.Server.Network;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class NetworkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("none", "127.0.0.1:8080", null, null)]
    [InlineData("none", "localhost:8080", null, null)]
    [InlineData("none", "[::1]:8080", null, null)]
    [InlineData("none", "0.0.0.0:8080", null, "server.tls-none-not-allowed")]
    [InlineData("none", "*:8080", null, "server.tls-none-not-allowed")]
    [InlineData("none", "192.0.2.4:8080", null, "server.tls-none-not-allowed")]
    [InlineData("none", "0.0.0.0:8080", "10.0.0.5", null)]
    [InlineData("self-signed", "0.0.0.0:8443", null, null)]
    [InlineData("plain", "127.0.0.1:8080", null, "server.tls-mode-invalid")]
    [InlineData("none", "example.com:8080", null, "server.listen-address-invalid")]
    [InlineData("none", "127.0.0.1:70000", null, "server.listen-address-invalid")]
    [InlineData("none", "127.0.0.1:8080", "not-an-ip", "server.proxy-address-invalid")]
    [InlineData("provided", "127.0.0.1:8443", null, "server.tls-certificate-missing")]
    public void TlsModeAndListenAddressesAreValidated(string mode, string listen, string? proxy, string? expectedCode)
    {
        var values = new Dictionary<string, string?> { ["Server:Tls:Mode"] = mode, ["Server:Listen:0"] = listen };
        if (proxy is not null)
        {
            values["Server:Proxy:KnownProxies:0"] = proxy;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        if (expectedCode is null)
        {
            Assert.NotNull(NetworkSettings.Load(configuration));
        }
        else
        {
            var ex = Assert.Throws<StartupException>(() => NetworkSettings.Load(configuration));
            Assert.Equal(expectedCode, ex.Code);
            Assert.Equal(StartupStage.Bootstrap, ex.Stage);
        }
    }

    [Fact]
    public async Task TheSelfSignedCertificateIsGeneratedKeptInTheVaultAndReusedAfterARestart()
    {
        using var home = new TempHome();
        string firstFingerprint;
        await using (var first = await KestrelHost.StartAsync(home.Path))
        {
            var (certificate, protocol) = await first.HandshakeAsync();
            using (certificate)
            {
                firstFingerprint = CertificateProvider.Fingerprint(certificate);
                Assert.True(protocol is SslProtocols.Tls12 or SslProtocols.Tls13);
                var names = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single().EnumerateDnsNames().ToList();
                Assert.Contains("localhost", names);
            }

            Assert.Equal(firstFingerprint, first.App.Services.GetRequiredService<CertificateProvider>().Info!.FingerprintSha256);
            Assert.True(first.App.Services.GetRequiredService<ISecretStore>().Exists(CertificateProvider.SelfSignedSecretName));
            using var client = first.Client();
            using var health = await client.GetAsync(new Uri("/healthz", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            Assert.False(health.Headers.Contains("Server"));
            Assert.Equal("nosniff", health.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.False(health.Headers.Contains("Strict-Transport-Security"));
        }

        Assert.DoesNotContain(
            Directory.EnumerateFiles(home.Path, "*", SearchOption.AllDirectories),
            f => f.EndsWith(".pem", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".crt", StringComparison.OrdinalIgnoreCase));

        await using var second = await KestrelHost.StartAsync(home.Path);
        var (again, _) = await second.HandshakeAsync();
        using (again)
        {
            Assert.Equal(firstFingerprint, CertificateProvider.Fingerprint(again));
        }
    }

    [Fact]
    public async Task ChangedHostNamesProduceANewSelfSignedCertificate()
    {
        using var home = new TempHome();
        string first;
        await using (var host = await KestrelHost.StartAsync(home.Path))
        {
            first = host.App.Services.GetRequiredService<CertificateProvider>().Info!.FingerprintSha256;
        }

        await using var renamed = await KestrelHost.StartAsync(home.Path, ["--Server:Tls:HostNames:0=backup.example.test"]);
        var info = renamed.App.Services.GetRequiredService<CertificateProvider>().Info!;

        Assert.NotEqual(first, info.FingerprintSha256);
        Assert.Contains("backup.example.test", info.Names);
    }

    [Fact]
    public async Task AProvidedCertificateIsServedAndReloadedWhenItsFilesChange()
    {
        using var home = new TempHome();
        var certificates = Path.Combine(home.Path + "-certs");
        Directory.CreateDirectory(certificates);
        try
        {
            var certificatePath = Path.Combine(certificates, "server.crt");
            var keyPath = Path.Combine(certificates, "server.key");
            var firstFingerprint = WritePem(certificatePath, keyPath, "CN=first.example");

            await using var host = await KestrelHost.StartAsync(
                home.Path,
                ["--Server:Tls:Mode=provided", $"--Server:Tls:CertificatePath={certificatePath}", $"--Server:Tls:KeyPath={keyPath}"],
                builder =>
                {
                    builder.Services.RemoveAll<CertificateReloadOptions>();
                    builder.Services.AddSingleton(new CertificateReloadOptions { PollInterval = TimeSpan.FromMilliseconds(100) });
                });

            var (served, _) = await host.HandshakeAsync();
            using (served)
            {
                Assert.Equal(firstFingerprint, CertificateProvider.Fingerprint(served));
            }

            var secondFingerprint = WritePem(certificatePath, keyPath, "CN=second.example");
            await LaganorFactory.WaitForAsync(async () =>
            {
                try
                {
                    var (current, _) = await host.HandshakeAsync();
                    using (current)
                    {
                        return CertificateProvider.Fingerprint(current) == secondFingerprint;
                    }
                }
                catch (AuthenticationException)
                {
                    return false;
                }
            });

            await File.WriteAllTextAsync(certificatePath, "not a certificate", Ct);
            await Task.Delay(500, Ct);
            var (afterBroken, _) = await host.HandshakeAsync();
            using (afterBroken)
            {
                Assert.Equal(secondFingerprint, CertificateProvider.Fingerprint(afterBroken));
            }
        }
        finally
        {
            Directory.Delete(certificates, recursive: true);
        }
    }

    [Fact]
    public async Task AProvidedPasswordProtectedPfxIsServed()
    {
        using var home = new TempHome();
        var certificates = home.Path + "-pfx";
        Directory.CreateDirectory(certificates);
        try
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=pfx.example", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30));
            var pfxPath = Path.Combine(certificates, "server.pfx");
            var passwordPath = Path.Combine(certificates, "password.txt");
            await File.WriteAllBytesAsync(pfxPath, certificate.Export(X509ContentType.Pkcs12, "pfx-password-for-tests"), Ct);
            await File.WriteAllTextAsync(passwordPath, "pfx-password-for-tests\n", Ct);

            await using var host = await KestrelHost.StartAsync(
                home.Path,
                ["--Server:Tls:Mode=provided", $"--Server:Tls:CertificatePath={pfxPath}", $"--Server:Tls:PasswordFile={passwordPath}"]);
            var (served, _) = await host.HandshakeAsync();
            using (served)
            {
                Assert.Equal(CertificateProvider.Fingerprint(certificate), CertificateProvider.Fingerprint(served));
            }

            Assert.Equal("provided", host.App.Services.GetRequiredService<CertificateProvider>().Info!.Source);
        }
        finally
        {
            Directory.Delete(certificates, recursive: true);
        }
    }

    [Fact]
    public async Task ForwardedHeadersAreHonouredOnlyFromConfiguredProxies()
    {
        await using var factory = new LaganorFactory().With("Server:Proxy:KnownProxies:0", "10.0.0.5");
        (await factory.CompleteSetupAsync()).Dispose();
        await FailSignInAsync(factory, "10.0.0.5", "203.0.113.50");
        await FailSignInAsync(factory, "10.0.0.9", "203.0.113.51");

        await using var direct = new LaganorFactory();
        (await direct.CompleteSetupAsync()).Dispose();
        await FailSignInAsync(direct, "10.0.0.5", "203.0.113.52");

        var trusted = (await factory.AuditAsync()).Where(a => a.Action == "auth.sign-in" && a.Outcome == Persistence.Audit.AuditOutcome.Failure).Select(a => a.SourceAddress).ToList();
        var untrusted = (await direct.AuditAsync()).Where(a => a.Action == "auth.sign-in" && a.Outcome == Persistence.Audit.AuditOutcome.Failure).Select(a => a.SourceAddress).ToList();
        Assert.Contains("203.0.113.50", trusted);
        Assert.Contains("10.0.0.9", trusted);
        Assert.DoesNotContain("203.0.113.51", trusted);
        Assert.Equal(["10.0.0.5"], untrusted);
    }

    [Fact]
    public async Task RateLimitingUsesTheForwardedClientAddressBehindATrustedProxy()
    {
        await using var factory = new LaganorFactory().With("Server:Proxy:KnownNetworks:0", "10.0.0.0/8");
        factory.RateLimits.PermitLimit = 2;
        (await factory.CompleteSetupAsync()).Dispose();

        var first = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            first.Add(await FailSignInAsync(factory, "10.1.2.3", "198.51.100.1"));
        }

        var second = await FailSignInAsync(factory, "10.1.2.3", "198.51.100.2");

        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests], first);
        Assert.Equal(HttpStatusCode.Unauthorized, second);
    }

    [Fact]
    public async Task SecurityHeadersAreSentAndHstsOnlyForTlsOnANonLoopbackAddress()
    {
        await using var factory = new LaganorFactory().With("Server:Proxy:KnownProxies:0", "10.0.0.5");
        using var https = factory.RawClient();
        using var http = factory.RawClient("http");

        using var loopback = await Get(https, "/healthz", local: "127.0.0.1");
        using var remote = await Get(https, "/api/v1/system/info", local: "192.0.2.10");
        using var plain = await Get(http, "/healthz", local: "192.0.2.10");
        using var viaProxy = await Get(http, "/healthz", local: "192.0.2.10", remote: "10.0.0.5", forwardedProto: "https");

        var csp = remote.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
        Assert.Contains("script-src 'self'", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-inline", csp, StringComparison.Ordinal);
        Assert.Equal("nosniff", remote.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", remote.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("no-referrer", remote.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("no-store", remote.Headers.CacheControl?.ToString());
        Assert.True(remote.Headers.Contains("Strict-Transport-Security"));
        Assert.False(loopback.Headers.Contains("Strict-Transport-Security"));
        Assert.False(plain.Headers.Contains("Strict-Transport-Security"));
        Assert.True(viaProxy.Headers.Contains("Strict-Transport-Security"));
    }

    [Fact]
    public async Task OversizedRequestBodiesAreRejected()
    {
        using var home = new TempHome();
        await using var host = await KestrelHost.StartAsync(home.Path, ["--Server:Tls:Mode=none"]);
        using var client = new HttpClient { BaseAddress = host.Address };
        var huge = new string('a', (int)KestrelSetup.MaxRequestBodyBytes + 10);

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v1/setup", UriKind.Relative))
        {
            Content = new StringContent($"{{\"userName\":\"{huge}\"}}", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.ExpectContinue = true;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    private static async Task<HttpStatusCode> FailSignInAsync(LaganorFactory factory, string remote, string forwardedFor)
    {
        using var client = factory.RawClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/sign-in") { Content = TestJson.Content(new { userName = "admin", password = "wrong-password-value" }) };
        request.Headers.Add(TestNetworkFilter.RemoteHeader, remote);
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        return response.StatusCode;
    }

    private static async Task<HttpResponseMessage> Get(HttpClient client, string path, string local, string? remote = null, string? forwardedProto = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(TestNetworkFilter.LocalHeader, local);
        if (remote is not null)
        {
            request.Headers.Add(TestNetworkFilter.RemoteHeader, remote);
        }

        if (forwardedProto is not null)
        {
            request.Headers.Add("X-Forwarded-Proto", forwardedProto);
        }

        return await client.SendAsync(request, Ct);
    }

    private static string WritePem(string certificatePath, string keyPath, string subject)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30));
        File.WriteAllText(keyPath, key.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(certificatePath, certificate.ExportCertificatePem());
        return CertificateProvider.Fingerprint(certificate);
    }
}
