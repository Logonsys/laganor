using System.Globalization;
using System.Net;
using Laganor.Core.Configuration;
using Laganor.Server.Hosting;
using Microsoft.Extensions.Configuration;

namespace Laganor.Server.Network;

public enum TlsMode
{
    SelfSigned,
    Provided,
    None,
}

public sealed record ListenEndpoint(string Host, IPAddress? Address, int Port)
{
    public const string LocalhostName = "localhost";
    public const string AnyHost = "*";

    public bool IsLocalhost => Host.Equals(LocalhostName, StringComparison.OrdinalIgnoreCase);

    public bool IsAny => Host == AnyHost || (Address is not null && (Address.Equals(IPAddress.Any) || Address.Equals(IPAddress.IPv6Any)));

    public bool IsLoopback => IsLocalhost || (Address is not null && IPAddress.IsLoopback(Address));

    public override string ToString()
        => Address is { AddressFamily: System.Net.Sockets.AddressFamily.InterNetworkV6 }
            ? string.Create(CultureInfo.InvariantCulture, $"[{Address}]:{Port}")
            : string.Create(CultureInfo.InvariantCulture, $"{Host}:{Port}");

    public static ListenEndpoint Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var text = value.Trim();
        var colon = text.LastIndexOf(':');
        if (colon <= 0 || colon == text.Length - 1)
        {
            throw Invalid(value);
        }

        var host = text[..colon];
        if (!int.TryParse(text[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port > 65535)
        {
            throw Invalid(value);
        }

        if (host.StartsWith('[') && host.EndsWith(']'))
        {
            host = host[1..^1];
        }

        if (host.Equals(LocalhostName, StringComparison.OrdinalIgnoreCase))
        {
            return new ListenEndpoint(LocalhostName, null, port);
        }

        if (host == AnyHost)
        {
            return new ListenEndpoint(AnyHost, null, port);
        }

        if (IPAddress.TryParse(host, out var address))
        {
            return new ListenEndpoint(address.ToString(), address, port);
        }

        throw Invalid(value);
    }

    private static StartupException Invalid(string value)
        => new(
            StartupStage.Bootstrap,
            ServerErrors.ListenAddressInvalid,
            $"The listen address '{value}' is not valid; use host:port where host is localhost, *, an IPv4 address or an IPv6 address in brackets.");
}

public sealed record ProxyNetwork(IPAddress Prefix, int PrefixLength)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Prefix}/{PrefixLength}");
}

public sealed record NetworkSettings
{
    public const string DefaultListen = NetworkConfigurationFile.DefaultListen;
    public static readonly TimeSpan DefaultShutdownGracePeriod = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MaxShutdownGracePeriod = TimeSpan.FromHours(6);

    public required IReadOnlyList<ListenEndpoint> Listen { get; init; }

    public required TlsMode TlsMode { get; init; }

    public required IReadOnlyList<string> HostNames { get; init; }

    public string? CertificatePath { get; init; }

    public string? KeyPath { get; init; }

    public string? PasswordFile { get; init; }

    public required IReadOnlyList<IPAddress> KnownProxies { get; init; }

    public required IReadOnlyList<ProxyNetwork> KnownNetworks { get; init; }

    public TimeSpan ShutdownGracePeriod { get; init; } = DefaultShutdownGracePeriod;

    public bool UsesTls => TlsMode != TlsMode.None;

    public bool HasProxies => KnownProxies.Count > 0 || KnownNetworks.Count > 0;

    public bool AllLoopback => Listen.All(l => l.IsLoopback);

    public static NetworkSettings Load(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var listenValues = List(configuration, "Server:Listen");
        var listen = (listenValues.Count == 0 ? [DefaultListen] : listenValues).Select(ListenEndpoint.Parse).ToList();

        var settings = new NetworkSettings
        {
            Listen = listen,
            TlsMode = ParseMode(configuration["Server:Tls:Mode"]),
            HostNames = [.. List(configuration, "Server:Tls:HostNames").Select(h => h.Trim()).Where(h => h.Length > 0)],
            CertificatePath = Path(configuration["Server:Tls:CertificatePath"]),
            KeyPath = Path(configuration["Server:Tls:KeyPath"]),
            PasswordFile = Path(configuration["Server:Tls:PasswordFile"]),
            KnownProxies = [.. List(configuration, "Server:Proxy:KnownProxies").Select(ParseProxy)],
            KnownNetworks = [.. List(configuration, "Server:Proxy:KnownNetworks").Select(ParseNetwork)],
            ShutdownGracePeriod = ParseGrace(configuration["Server:ShutdownGracePeriod"]),
        };

        settings.Validate();
        return settings;
    }

    public void Validate()
    {
        if (TlsMode == TlsMode.None && !AllLoopback && !HasProxies)
        {
            throw new StartupException(
                StartupStage.Bootstrap,
                ServerErrors.TlsNoneNotAllowed,
                "Server:Tls:Mode is none but a non-loopback listen address is configured and Server:Proxy lists no trusted proxy; refusing to serve plain HTTP to the network.");
        }

        if (TlsMode == TlsMode.Provided && CertificatePath is null)
        {
            throw new StartupException(
                StartupStage.Bootstrap,
                ServerErrors.TlsCertificateMissing,
                "Server:Tls:Mode is provided but Server:Tls:CertificatePath is not set.");
        }

        foreach (var name in HostNames)
        {
            if (Uri.CheckHostName(name) == UriHostNameType.Unknown)
            {
                throw new StartupException(
                    StartupStage.Bootstrap,
                    ServerErrors.BootstrapValueInvalid,
                    $"Server:Tls:HostNames contains '{name}', which is not a host name or IP address.");
            }
        }
    }

    private static TlsMode ParseMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "self-signed" => TlsMode.SelfSigned,
        "provided" => TlsMode.Provided,
        "none" => TlsMode.None,
        _ => throw new StartupException(
            StartupStage.Bootstrap,
            ServerErrors.TlsModeInvalid,
            "Server:Tls:Mode must be self-signed, provided or none."),
    };

    private static TimeSpan ParseGrace(string? value)
    {
        TimeSpan? parsed;
        try
        {
            parsed = BootstrapConfiguration.ParseDuration("Server:ShutdownGracePeriod", value);
        }
        catch (BootstrapConfigurationException ex)
        {
            throw new StartupException(StartupStage.Bootstrap, ServerErrors.BootstrapValueInvalid, ex.Message, ex);
        }

        if (parsed is { } grace && grace > MaxShutdownGracePeriod)
        {
            throw new StartupException(
                StartupStage.Bootstrap,
                ServerErrors.BootstrapValueInvalid,
                "Server:ShutdownGracePeriod must not exceed 6 hours.");
        }

        return parsed ?? DefaultShutdownGracePeriod;
    }

    private static IPAddress ParseProxy(string value)
        => IPAddress.TryParse(value.Trim(), out var address)
            ? address
            : throw new StartupException(
                StartupStage.Bootstrap,
                ServerErrors.ProxyAddressInvalid,
                $"Server:Proxy:KnownProxies contains '{value}', which is not an IP address.");

    private static ProxyNetwork ParseNetwork(string value)
    {
        var parts = value.Trim().Split('/');
        if (parts.Length == 2
            && IPAddress.TryParse(parts[0], out var prefix)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var length)
            && length <= (prefix.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32))
        {
            return new ProxyNetwork(prefix, length);
        }

        throw new StartupException(
            StartupStage.Bootstrap,
            ServerErrors.ProxyAddressInvalid,
            $"Server:Proxy:KnownNetworks contains '{value}', which is not a network in CIDR notation such as 10.0.0.0/8.");
    }

    private static string? Path(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : System.IO.Path.GetFullPath(value.Trim());

    private static List<string> List(IConfiguration configuration, string key)
        => [.. configuration.GetSection(key).GetChildren()
            .OrderBy(c => int.TryParse(c.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? i : int.MaxValue)
            .Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!)];
}
