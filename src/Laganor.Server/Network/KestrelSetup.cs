using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using Laganor.Server.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Network;

public sealed class KestrelSetup : IConfigureOptions<KestrelServerOptions>
{
    public const long MaxRequestBodyBytes = 1024 * 1024;
    public const int MaxRequestHeadersBytes = 32 * 1024;
    public static readonly TimeSpan RequestHeadersTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan KeepAliveTimeout = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    private readonly NetworkRuntime _runtime;
    private readonly CertificateProvider _certificates;

    public KestrelSetup(NetworkRuntime runtime, CertificateProvider certificates)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(certificates);

        _runtime = runtime;
        _certificates = certificates;
    }

    public void Configure(KestrelServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.AddServerHeader = false;
        options.Limits.MaxRequestBodySize = MaxRequestBodyBytes;
        options.Limits.MaxRequestHeadersTotalSize = MaxRequestHeadersBytes;
        options.Limits.MaxRequestLineSize = 8 * 1024;
        options.Limits.MaxRequestHeaderCount = 64;
        options.Limits.RequestHeadersTimeout = RequestHeadersTimeout;
        options.Limits.KeepAliveTimeout = KeepAliveTimeout;
        options.Limits.Http2.MaxStreamsPerConnection = 100;

        _runtime.BoundByKestrel = true;
        options.ConfigureEndpointDefaults(Configure);
        options.Configure(_runtime.EndpointConfiguration, reloadOnChange: true);

        void Configure(ListenOptions listen)
        {
            if (!_runtime.Current.UsesTls)
            {
                listen.Protocols = HttpProtocols.Http1;
                return;
            }

            listen.Protocols = HttpProtocols.Http1AndHttp2;
            listen.UseHttps(new TlsHandshakeCallbackOptions
            {
                HandshakeTimeout = HandshakeTimeout,
                OnConnection = _ => ValueTask.FromResult(new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = _certificates.CurrentContext
                        ?? throw new InvalidOperationException("No TLS certificate is loaded."),
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateRequired = false,
                    CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
                    ApplicationProtocols = [SslApplicationProtocol.Http2, SslApplicationProtocol.Http11],
                }),
            });
        }
    }

    public static ForwardedHeadersOptions ForwardedHeaders(NetworkSettings network)
    {
        ArgumentNullException.ThrowIfNull(network);

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto,
            ForwardLimit = null,
            RequireHeaderSymmetry = false,
        };
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var proxy in network.KnownProxies)
        {
            options.KnownProxies.Add(proxy);
        }

        foreach (var proxyNetwork in network.KnownNetworks)
        {
            options.KnownIPNetworks.Add(new System.Net.IPNetwork(proxyNetwork.Prefix, proxyNetwork.PrefixLength));
        }

        return options;
    }

    public static bool IsLoopback(IPAddress? address) => address is not null && IPAddress.IsLoopback(address);
}

public sealed class ForwardedHeadersSwitch
{
    private readonly RequestDelegate _next;
    private readonly NetworkRuntime _runtime;
    private readonly ILoggerFactory _loggers;
    private Forwarding? _cached;

    public ForwardedHeadersSwitch(RequestDelegate next, NetworkRuntime runtime, ILoggerFactory loggers)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(loggers);
        _next = next;
        _runtime = runtime;
        _loggers = loggers;
    }

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var settings = _runtime.Current;
        if (!settings.HasProxies)
        {
            return _next(context);
        }

        var cached = Volatile.Read(ref _cached);
        if (cached is null || !ReferenceEquals(cached.Settings, settings))
        {
            cached = new Forwarding(settings, new ForwardedHeadersMiddleware(_next, _loggers, Microsoft.Extensions.Options.Options.Create(KestrelSetup.ForwardedHeaders(settings))));
            Volatile.Write(ref _cached, cached);
        }

        return cached.Middleware.Invoke(context);
    }

    private sealed record Forwarding(NetworkSettings Settings, ForwardedHeadersMiddleware Middleware);
}

public sealed class SecurityHeadersMiddleware
{
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self'; font-src 'self'; connect-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    public const string StrictTransportSecurity = "max-age=31536000";

    private readonly RequestDelegate _next;

    public SecurityHeadersMiddleware(RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(next);
        _next = next;
    }

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy = ContentSecurityPolicy;
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Cross-Origin-Opener-Policy"] = "same-origin";
            headers["Cross-Origin-Resource-Policy"] = "same-origin";
            headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
            if (string.IsNullOrEmpty(headers.CacheControl))
            {
                headers.CacheControl = "no-store";
            }

            headers.Remove("Server");
            if (context.Request.IsHttps && !KestrelSetup.IsLoopback(context.Connection.LocalIpAddress) && context.Connection.LocalIpAddress is not null)
            {
                headers.StrictTransportSecurity = StrictTransportSecurity;
            }

            return Task.CompletedTask;
        });
        return _next(context);
    }
}
