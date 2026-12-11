using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Laganor.Server.Hosting;
using Laganor.Server.Network;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Laganor.Server.Tests;

internal sealed class KestrelHost : IAsyncDisposable
{
    private KestrelHost(WebApplication app, Uri address)
    {
        App = app;
        Address = address;
    }

    public WebApplication App { get; }

    public Uri Address { get; }

    public static string[] Arguments(string home, params string[] extra)
        => ["--home", home, "--Server:Listen:0=127.0.0.1:0", "--Secrets:Protector=keyfile", "--Logging:Console:Format=off", .. extra];

    public static void Quiet(WebApplicationBuilder builder)
    {
        builder.Services.RemoveAll<SetupTokenConsole>();
        builder.Services.AddSingleton(new SetupTokenConsole(null));
    }

    public static async Task<KestrelHost> StartAsync(string home, IEnumerable<string>? extra = null, Action<WebApplicationBuilder>? customize = null)
    {
        var app = LaganorServer.Build(Arguments(home, [.. extra ?? []]), builder =>
        {
            Quiet(builder);
            customize?.Invoke(builder);
        });
        await app.StartAsync(TestContext.Current.CancellationToken);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new KestrelHost(app, new Uri(address));
    }

    public async Task<(X509Certificate2 Certificate, SslProtocols Protocol)> HandshakeAsync()
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(Address.Host, Address.Port, TestContext.Current.CancellationToken);
        X509Certificate2? captured = null;
        await using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, certificate, _, _) =>
        {
            captured = certificate is null ? null : X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            return IsPinned(captured);
        });
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, TestContext.Current.CancellationToken);
        return (captured ?? throw new InvalidOperationException("No certificate was presented."), ssl.SslProtocol);
    }

    public HttpClient Client()
    {
        var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null && IsPinned(X509CertificateLoader.LoadCertificate(certificate.GetRawCertData())) },
        };
        return new HttpClient(handler) { BaseAddress = Address };
    }

    private bool IsPinned(X509Certificate2? certificate)
        => certificate is not null
           && CertificateProvider.Fingerprint(certificate) == App.Services.GetRequiredService<CertificateProvider>().Info?.FingerprintSha256;

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync(CancellationToken.None);
        await App.DisposeAsync();
    }
}
