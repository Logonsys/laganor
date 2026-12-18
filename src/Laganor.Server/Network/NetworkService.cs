using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Platform;
using Laganor.Persistence;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Identity;
using Laganor.Server.Api;
using Laganor.Server.Hosting;
using Laganor.Server.Identity;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace Laganor.Server.Network;

public static class NetworkReach
{
    public const string Local = "local";
    public const string Network = "network";
    public const string Proxy = "proxy";
}

public static class NetworkCertificates
{
    public const string SelfSigned = "self-signed";
    public const string Provided = "provided";
    public const string None = "none";

    public static string Name(TlsMode mode) => mode switch
    {
        TlsMode.SelfSigned => SelfSigned,
        TlsMode.Provided => Provided,
        _ => None,
    };
}

public static class NetworkCodes
{
    public const string AddressNotLocal = "server.address-not-local";
    public const string PortInUse = "server.port-in-use";
    public const string ProxyRequired = "server.proxy-required";
    public const string ValueLocked = "server.value-locked";
}

public sealed class NetworkChangeRequest
{
    public string? Reach { get; set; }

    public string? Address { get; set; }

    public int? Port { get; set; }

    public string? Certificate { get; set; }

    public string? CertificatePath { get; set; }

    public string? KeyPath { get; set; }

    public string? PasswordFile { get; set; }

    public List<string>? TrustedProxies { get; set; }
}

public sealed record NetworkSourcesDto(
    NetworkValueSource Listen,
    NetworkValueSource TlsMode,
    NetworkValueSource HostNames,
    NetworkValueSource CertificatePath,
    NetworkValueSource KeyPath,
    NetworkValueSource PasswordFile,
    NetworkValueSource KnownProxies,
    NetworkValueSource KnownNetworks);

public sealed record NetworkConfigurationDto(
    string Reach,
    string Address,
    int Port,
    string Certificate,
    string? CertificatePath,
    string? KeyPath,
    string? PasswordFile,
    IReadOnlyList<string> TrustedProxies,
    IReadOnlyList<string> HostNames,
    IReadOnlyList<string> Listen,
    NetworkSourcesDto Sources,
    string Url,
    TlsInfoDto? CertificateInfo,
    string RunMode,
    long Version);

public sealed record NetworkPreviewDto(string Url, IReadOnlyList<string> Listen, string Certificate, string? FingerprintSha256, bool Changed);

public sealed record NetworkChangeResultDto(NetworkConfigurationDto Configuration, string Url, bool Rebinding);

public sealed partial class NetworkService : IDisposable
{
    public static readonly TimeSpan BindCheckTimeout = TimeSpan.FromSeconds(10);

    private readonly NetworkRuntime _runtime;
    private readonly CertificateProvider _certificates;
    private readonly IDataDirectoryHardening _hardening;
    private readonly IServiceProvider _services;
    private readonly ServerState _state;
    private readonly ILogger<NetworkService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (string Key, PreparedCertificate Prepared)? _preview;

    public NetworkService(
        NetworkRuntime runtime,
        CertificateProvider certificates,
        IDataDirectoryHardening hardening,
        IServiceProvider services,
        ServerState state,
        ILogger<NetworkService> logger)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(certificates);
        ArgumentNullException.ThrowIfNull(hardening);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(logger);
        _runtime = runtime;
        _certificates = certificates;
        _hardening = hardening;
        _services = services;
        _state = state;
        _logger = logger;
    }

    public static string ReachOf(NetworkSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.HasProxies)
        {
            return NetworkReach.Proxy;
        }

        return settings.AllLoopback ? NetworkReach.Local : NetworkReach.Network;
    }

    public static string UrlOf(NetworkSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var endpoint = settings.Listen[0];
        string host;
        if (endpoint.IsLocalhost || (endpoint.Address is not null && IPAddress.IsLoopback(endpoint.Address)))
        {
            host = endpoint.IsLocalhost ? ListenEndpoint.LocalhostName : Bracket(endpoint.Address!);
        }
        else if (settings.HostNames.Count > 0)
        {
            host = settings.HostNames[0];
        }
        else if (endpoint.IsAny || endpoint.Address is null)
        {
            host = MachineName();
        }
        else
        {
            host = Bracket(endpoint.Address);
        }

        var scheme = settings.UsesTls ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
        return string.Create(CultureInfo.InvariantCulture, $"{scheme}{Uri.SchemeDelimiter}{host}:{endpoint.Port}");
    }

    public NetworkConfigurationDto Describe()
    {
        var settings = _runtime.Current;
        var file = _runtime.File;
        var endpoint = settings.Listen[0];
        var info = _certificates.Info;
        return new NetworkConfigurationDto(
            ReachOf(settings),
            endpoint.IsLocalhost ? ListenEndpoint.LocalhostName : endpoint.Address is null ? ListenEndpoint.AnyHost : endpoint.Address.ToString(),
            endpoint.Port,
            NetworkCertificates.Name(settings.TlsMode),
            settings.CertificatePath,
            settings.KeyPath,
            settings.PasswordFile,
            [.. settings.KnownProxies.Select(p => p.ToString()), .. settings.KnownNetworks.Select(n => n.ToString())],
            settings.HostNames,
            [.. settings.Listen.Select(l => l.ToString())],
            Sources(file.Values),
            UrlOf(settings),
            info is null ? null : new TlsInfoDto(info.Source, info.Subject, info.FingerprintSha256, info.NotBeforeUtc, info.NotAfterUtc, info.Names),
            _state.RunMode.ToString(),
            file.Version);
    }

    public NetworkPreviewDto Preview(NetworkChangeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (settings, _) = Validate(request);
        var prepared = PrepareCached(settings);
        return new NetworkPreviewDto(
            UrlOf(settings),
            [.. settings.Listen.Select(l => l.ToString())],
            NetworkCertificates.Name(settings.TlsMode),
            prepared.Info?.FingerprintSha256,
            !Same(settings, _runtime.Current));
    }

    public async Task<NetworkChangeResultDto> ApplyAsync(HttpContext context, NetworkChangeRequest request, long expectedVersion)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);
        await _gate.WaitAsync(context.RequestAborted).ConfigureAwait(false);
        try
        {
            var previousFile = _runtime.File;
            if (previousFile.Version != expectedVersion)
            {
                throw new ApiException(StatusCodes.Status412PreconditionFailed, ApiCodes.PreconditionFailed);
            }

            var previous = _runtime.Current;
            var (settings, values) = Validate(request);
            var prepared = PrepareCached(settings);
            _preview = null;
            var file = new NetworkFile(values, previousFile.Version + 1);
            NetworkConfigurationFile.Write(_runtime.Paths, _hardening, values, file.Version);
            _runtime.Commit(file, settings);
            using (prepared)
            {
                _certificates.Activate(prepared);
            }

            var changed = !Same(settings, previous);
            var audit = _services.GetRequiredService<AuditWriter>();
            await audit.WriteAsync(
                    context,
                    AuditActions.NetworkChanged,
                    AuditOutcome.Success,
                    context.User.Actor(),
                    "server",
                    "network",
                    new JsonObject { ["old"] = Snapshot(previous), ["new"] = Snapshot(settings), ["rebinding"] = changed })
                .ConfigureAwait(false);
            await _services.GetRequiredService<ISetupStateStore>().ConfirmNetworkAsync(context.User.Actor().Name, context.RequestAborted).ConfigureAwait(false);
            if (changed && _runtime.BoundByKestrel)
            {
                var actor = context.User.Actor();
                var address = context.Connection.RemoteIpAddress?.ToString();
                context.Response.OnCompleted(() =>
                {
                    _ = Task.Run(() => RebindAsync(previous, previousFile, settings, actor, address));
                    return Task.CompletedTask;
                });
            }

            return new NetworkChangeResultDto(Describe(), UrlOf(settings), changed && _runtime.BoundByKestrel);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _preview?.Prepared.Dispose();
        _gate.Dispose();
    }

    internal (NetworkSettings Settings, Dictionary<string, string?> Values) Validate(NetworkChangeRequest request)
    {
        var errors = new List<(string Field, string Code)>();
        var sources = _runtime.Sources;
        var current = _runtime.Current;
        var values = new Dictionary<string, string?>(_runtime.File.Values, StringComparer.OrdinalIgnoreCase);
        var reach = request.Reach ?? ReachOf(current);
        if (reach is not (NetworkReach.Local or NetworkReach.Network or NetworkReach.Proxy))
        {
            errors.Add(("reach", Persistence.ValidationCodes.InvalidFormat));
        }

        if (!sources.IsLocked(NetworkFields.Listen))
        {
            Remove(values, NetworkFields.Listen);
            var port = request.Port ?? current.Listen[0].Port;
            var address = string.IsNullOrWhiteSpace(request.Address) ? (reach == NetworkReach.Local ? ListenEndpoint.LocalhostName : "") : request.Address.Trim();
            if (port is < 1 or > 65535)
            {
                errors.Add(("port", Persistence.ValidationCodes.OutOfRange));
            }

            if (address.Length == 0)
            {
                errors.Add(("address", Persistence.ValidationCodes.Required));
            }
            else if (TryEndpoint(address, port, out var endpoint))
            {
                if (reach == NetworkReach.Local && !endpoint.IsLoopback)
                {
                    errors.Add(("address", ApiCodes.ValueNotAllowed));
                }
                else if (reach != NetworkReach.Local && endpoint.IsLoopback && reach == NetworkReach.Network)
                {
                    errors.Add(("address", ApiCodes.ValueNotAllowed));
                }
                else if (endpoint.Address is not null && !endpoint.IsAny && !endpoint.IsLoopback && !IsLocalAddress(endpoint.Address))
                {
                    errors.Add(("address", NetworkCodes.AddressNotLocal));
                }
                else if (port is >= 1 and <= 65535 && !IsPortAvailable(endpoint, current))
                {
                    errors.Add(("port", NetworkCodes.PortInUse));
                }

                values[NetworkFields.Listen + ":0"] = endpoint.ToString();
            }
            else
            {
                errors.Add(("address", ServerErrors.ListenAddressInvalid));
            }
        }

        var certificate = sources.IsLocked(NetworkFields.TlsMode) ? NetworkCertificates.Name(current.TlsMode) : request.Certificate ?? NetworkCertificates.Name(current.TlsMode);
        if (!sources.IsLocked(NetworkFields.TlsMode))
        {
            if (certificate is not (NetworkCertificates.SelfSigned or NetworkCertificates.Provided))
            {
                errors.Add(("certificate", ApiCodes.ValueNotAllowed));
            }
            else
            {
                values[NetworkFields.TlsMode] = certificate;
            }
        }

        foreach (var (field, key, value) in new[]
                 {
                     ("certificatePath", NetworkFields.CertificatePath, request.CertificatePath),
                     ("keyPath", NetworkFields.KeyPath, request.KeyPath),
                     ("passwordFile", NetworkFields.PasswordFile, request.PasswordFile),
                 })
        {
            if (sources.IsLocked(key))
            {
                continue;
            }

            Remove(values, key);
            if (certificate == NetworkCertificates.Provided && !string.IsNullOrWhiteSpace(value))
            {
                if (value.Length > Persistence.Storage.ServerProfileLimits.MaxPathLength || !Path.IsPathFullyQualified(value.Trim()))
                {
                    errors.Add((field, Persistence.ValidationCodes.InvalidFormat));
                }
                else
                {
                    values[key] = value.Trim();
                }
            }
        }

        if (!sources.IsLocked(NetworkFields.KnownProxies) && !sources.IsLocked(NetworkFields.KnownNetworks))
        {
            Remove(values, NetworkFields.KnownProxies);
            Remove(values, NetworkFields.KnownNetworks);
            if (reach == NetworkReach.Proxy)
            {
                var proxies = (request.TrustedProxies ?? []).Select(p => p.Trim()).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (proxies.Count == 0)
                {
                    errors.Add(("trustedProxies", NetworkCodes.ProxyRequired));
                }
                else if (proxies.Count > 32)
                {
                    errors.Add(("trustedProxies", Persistence.ValidationCodes.TooMany));
                }

                var proxyIndex = 0;
                var networkIndex = 0;
                foreach (var proxy in proxies)
                {
                    if (proxy.Contains('/', StringComparison.Ordinal))
                    {
                        values[NetworkFields.KnownNetworks + ":" + networkIndex.ToString(CultureInfo.InvariantCulture)] = proxy;
                        networkIndex++;
                    }
                    else
                    {
                        values[NetworkFields.KnownProxies + ":" + proxyIndex.ToString(CultureInfo.InvariantCulture)] = proxy;
                        proxyIndex++;
                    }
                }
            }
        }
        else if (reach == NetworkReach.Proxy && !current.HasProxies)
        {
            errors.Add(("trustedProxies", NetworkCodes.ValueLocked));
        }

        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
        }

        NetworkSettings settings;
        try
        {
            settings = _runtime.Compose(values);
            settings.Validate();
        }
        catch (StartupException ex)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, [(FieldOf(ex.Code), ex.Code)]);
        }

        if (settings.TlsMode == TlsMode.Provided && settings.CertificatePath is null)
        {
            throw ApiException.Validation("certificatePath", ServerErrors.TlsCertificateMissing);
        }

        return (settings, values);
    }

    private PreparedCertificate PrepareCached(NetworkSettings settings)
    {
        var key = CertificateKey(settings);
        if (_preview is { } cached && cached.Key == key && cached.Prepared.Loaded is not null)
        {
            return cached.Prepared;
        }

        try
        {
            var prepared = _certificates.Prepare(settings);
            _preview?.Prepared.Dispose();
            _preview = (key, prepared);
            return prepared;
        }
        catch (StartupException ex)
        {
            throw ApiException.Validation("certificatePath", ex.Code);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw ApiException.Validation("certificatePath", ServerErrors.TlsCertificateMissing);
        }
    }

    private async Task RebindAsync(NetworkSettings previous, NetworkFile previousFile, NetworkSettings settings, AuditActor actor, string? address)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            _runtime.Rebind();
            LogRebinding(string.Join(", ", settings.Listen.Select(l => l.ToString())));
            if (await WaitForBindingAsync(settings).ConfigureAwait(false))
            {
                return;
            }

            LogRebindFailed(string.Join(", ", settings.Listen.Select(l => l.ToString())));
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var revert = new NetworkFile(previousFile.Values, _runtime.File.Version + 1);
                if (previousFile.Values.Count == 0 && previousFile.Version == 0)
                {
                    NetworkConfigurationFile.Delete(_runtime.Paths);
                    revert = NetworkFile.Empty with { Version = _runtime.File.Version + 1 };
                }
                else
                {
                    NetworkConfigurationFile.Write(_runtime.Paths, _hardening, previousFile.Values, revert.Version);
                }

                _runtime.Commit(revert, previous);
                using (var prepared = _certificates.Prepare(previous))
                {
                    _certificates.Activate(prepared);
                }

                _runtime.Rebind();
            }
            finally
            {
                _gate.Release();
            }

            await _services.GetRequiredService<IAuditLog>().AppendAsync(new AuditEntry
            {
                Action = AuditActions.NetworkChanged,
                Actor = actor,
                Outcome = AuditOutcome.Failure,
                TargetType = "server",
                TargetId = "network",
                SourceAddress = address,
                Detail = new JsonObject { ["error"] = ServerErrors.ListenFailed, ["reverted"] = true },
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StartupException or PersistenceException or InvalidOperationException)
        {
            LogRebindFailed(ex.GetType().Name);
        }
    }

    private async Task<bool> WaitForBindingAsync(NetworkSettings settings)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var server = _services.GetService<IServer>();
        while (watch.Elapsed < BindCheckTimeout)
        {
            var addresses = server?.Features.Get<IServerAddressesFeature>()?.Addresses.ToList() ?? [];
            if (settings.Listen.All(l => addresses.Any(a => a.EndsWith(":" + l.Port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))))
            {
                return true;
            }

            await Task.Delay(200).ConfigureAwait(false);
        }

        return false;
    }

    private NetworkSourcesDto Sources(IReadOnlyDictionary<string, string?> file)
    {
        var sources = _runtime.Sources;
        return new NetworkSourcesDto(
            sources.SourceOf(NetworkFields.Listen, file),
            sources.SourceOf(NetworkFields.TlsMode, file),
            sources.SourceOf(NetworkFields.HostNames, file),
            sources.SourceOf(NetworkFields.CertificatePath, file),
            sources.SourceOf(NetworkFields.KeyPath, file),
            sources.SourceOf(NetworkFields.PasswordFile, file),
            sources.SourceOf(NetworkFields.KnownProxies, file),
            sources.SourceOf(NetworkFields.KnownNetworks, file));
    }

    private static JsonObject Snapshot(NetworkSettings settings)
        => new()
        {
            ["listen"] = new JsonArray([.. settings.Listen.Select(l => JsonValue.Create(l.ToString()))]),
            ["tls"] = NetworkCertificates.Name(settings.TlsMode),
            ["certificatePath"] = settings.CertificatePath,
            ["keyPath"] = settings.KeyPath,
            ["trustedProxies"] = new JsonArray([.. settings.KnownProxies.Select(p => JsonValue.Create(p.ToString())), .. settings.KnownNetworks.Select(n => JsonValue.Create(n.ToString()))]),
        };

    private static bool Same(NetworkSettings a, NetworkSettings b)
        => a.TlsMode == b.TlsMode
           && a.Listen.Select(l => l.ToString()).SequenceEqual(b.Listen.Select(l => l.ToString()), StringComparer.OrdinalIgnoreCase)
           && a.CertificatePath == b.CertificatePath
           && a.KeyPath == b.KeyPath
           && a.PasswordFile == b.PasswordFile
           && a.HostNames.SequenceEqual(b.HostNames, StringComparer.OrdinalIgnoreCase)
           && a.KnownProxies.SequenceEqual(b.KnownProxies)
           && a.KnownNetworks.SequenceEqual(b.KnownNetworks);

    private static string CertificateKey(NetworkSettings settings)
        => string.Join(
            '|',
            settings.TlsMode.ToString(),
            string.Join(',', CertificateProvider.DesiredNames(settings)),
            settings.CertificatePath,
            settings.KeyPath,
            settings.PasswordFile);

    private static string FieldOf(string code) => code switch
    {
        ServerErrors.TlsNoneNotAllowed => "certificate",
        ServerErrors.TlsCertificateMissing or ServerErrors.TlsCertificateInvalid => "certificatePath",
        ServerErrors.ProxyAddressInvalid => "trustedProxies",
        _ => "address",
    };

    private static void Remove(Dictionary<string, string?> values, string field)
    {
        foreach (var key in values.Keys.Where(k => NetworkFields.IsUnder(k, field)).ToList())
        {
            values.Remove(key);
        }
    }

    private static bool TryEndpoint(string address, int port, out ListenEndpoint endpoint)
    {
        var host = address.Contains(':', StringComparison.Ordinal) && !address.StartsWith('[') ? "[" + address + "]" : address;
        try
        {
            endpoint = ListenEndpoint.Parse(host + ":" + port.ToString(CultureInfo.InvariantCulture));
            return true;
        }
        catch (StartupException)
        {
            endpoint = null!;
            return false;
        }
    }

    private static bool IsLocalAddress(IPAddress address)
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(i => i.GetIPProperties().UnicastAddresses)
                .Any(u => u.Address.Equals(address));
        }
        catch (NetworkInformationException)
        {
            return false;
        }
    }

    private static bool IsPortAvailable(ListenEndpoint endpoint, NetworkSettings current)
    {
        if (current.Listen.Any(l => l.Port == endpoint.Port))
        {
            return true;
        }

        var address = endpoint.IsLocalhost ? IPAddress.Loopback : endpoint.Address is null || endpoint.IsAny ? IPAddress.Any : endpoint.Address;
        try
        {
            var listener = new TcpListener(address, endpoint.Port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static string Bracket(IPAddress address)
        => address.AddressFamily == AddressFamily.InterNetworkV6 ? "[" + address + "]" : address.ToString();

    private static string MachineName()
    {
        var name = Environment.MachineName.ToLowerInvariant();
        try
        {
            var domain = IPGlobalProperties.GetIPGlobalProperties().DomainName;
            return string.IsNullOrWhiteSpace(domain) ? name : name + "." + domain.Trim('.').ToLowerInvariant();
        }
        catch (NetworkInformationException)
        {
            return name;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The network configuration was changed from the console; rebinding to {Endpoints}.")]
    private partial void LogRebinding(string endpoints);

    [LoggerMessage(Level = LogLevel.Error, Message = "Binding the changed network configuration failed ({Detail}); the previous configuration is restored.")]
    private partial void LogRebindFailed(string detail);
}
