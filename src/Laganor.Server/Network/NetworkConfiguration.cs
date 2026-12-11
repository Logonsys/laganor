using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Platform;
using Laganor.Server.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

namespace Laganor.Server.Network;

public enum NetworkValueSource
{
    Default,
    File,
    BootstrapFile,
    Environment,
}

public static class NetworkFields
{
    public const string Listen = "Server:Listen";
    public const string TlsMode = "Server:Tls:Mode";
    public const string HostNames = "Server:Tls:HostNames";
    public const string CertificatePath = "Server:Tls:CertificatePath";
    public const string KeyPath = "Server:Tls:KeyPath";
    public const string PasswordFile = "Server:Tls:PasswordFile";
    public const string KnownProxies = "Server:Proxy:KnownProxies";
    public const string KnownNetworks = "Server:Proxy:KnownNetworks";

    public static IReadOnlyList<string> All { get; } = [Listen, TlsMode, HostNames, CertificatePath, KeyPath, PasswordFile, KnownProxies, KnownNetworks];

    public static bool IsUnder(string key, string field)
        => key.Equals(field, StringComparison.OrdinalIgnoreCase)
           || key.StartsWith(field + ":", StringComparison.OrdinalIgnoreCase);

    public static bool IsLocked(NetworkValueSource source) => source is NetworkValueSource.Environment or NetworkValueSource.BootstrapFile;
}

public sealed class NetworkSources
{
    private readonly Dictionary<string, string?> _environment;
    private readonly Dictionary<string, string?> _bootstrapFile;

    public NetworkSources(IEnumerable<KeyValuePair<string, string?>> environment, IEnumerable<KeyValuePair<string, string?>> bootstrapFile)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(bootstrapFile);
        _environment = new Dictionary<string, string?>(environment.Where(p => !string.IsNullOrWhiteSpace(p.Value)), StringComparer.OrdinalIgnoreCase);
        _bootstrapFile = new Dictionary<string, string?>(bootstrapFile.Where(p => !string.IsNullOrWhiteSpace(p.Value)), StringComparer.OrdinalIgnoreCase);
    }

    public static NetworkSources None { get; } = new([], []);

    public NetworkValueSource SourceOf(string field, IReadOnlyDictionary<string, string?> file)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(file);
        if (Has(_environment, field))
        {
            return NetworkValueSource.Environment;
        }

        if (Has(_bootstrapFile, field))
        {
            return NetworkValueSource.BootstrapFile;
        }

        return Has(file, field) ? NetworkValueSource.File : NetworkValueSource.Default;
    }

    public bool IsLocked(string field) => NetworkFields.IsLocked(SourceOf(field, new Dictionary<string, string?>()));

    public Dictionary<string, string?> Compose(IReadOnlyDictionary<string, string?> file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var result = new Dictionary<string, string?>(_bootstrapFile, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in _environment)
        {
            result[key] = value;
        }

        foreach (var field in NetworkFields.All)
        {
            foreach (var key in result.Keys.Where(k => NetworkFields.IsUnder(k, field)).ToList())
            {
                result.Remove(key);
            }

            IEnumerable<KeyValuePair<string, string?>> chosen = SourceOf(field, file) switch
            {
                NetworkValueSource.Environment => _environment,
                NetworkValueSource.BootstrapFile => _bootstrapFile,
                NetworkValueSource.File => file,
                _ => [],
            };
            foreach (var (key, value) in chosen.Where(p => NetworkFields.IsUnder(p.Key, field)))
            {
                result[key] = value;
            }
        }

        return result;
    }

    private static bool Has(IReadOnlyDictionary<string, string?> values, string field)
        => values.Any(p => p.Value is not null && NetworkFields.IsUnder(p.Key, field));
}

public sealed record NetworkFile(IReadOnlyDictionary<string, string?> Values, long Version)
{
    public static NetworkFile Empty { get; } = new(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase), 0);
}

public static class NetworkConfigurationFile
{
    private const string TempMarker = ".tmp-";

    public static NetworkFile Read(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var path = paths.NetworkConfigurationPath;
        if (!File.Exists(path))
        {
            return NetworkFile.Empty;
        }

        var version = ReadVersion(path);
        var values = BootstrapConfiguration.ReadNetworkFile(path);
        return new NetworkFile(new Dictionary<string, string?>(values.Where(p => p.Value is not null), StringComparer.OrdinalIgnoreCase), version);
    }

    public static void Write(AppPaths paths, IDataDirectoryHardening hardening, IReadOnlyDictionary<string, string?> values, long version)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(hardening);
        ArgumentNullException.ThrowIfNull(values);
        var root = new JsonObject { [BootstrapConfiguration.NetworkFileVersionKey] = version };
        foreach (var (key, value) in values.Where(p => p.Value is not null).OrderBy(p => SortKey(p.Key), StringComparer.Ordinal))
        {
            Insert(root, key.Split(':'), value!);
        }

        var path = paths.NetworkConfigurationPath;
        var temp = path + TempMarker + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        try
        {
            using (var stream = hardening.CreatePrivateFile(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n"));
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    public static bool Delete(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (!File.Exists(paths.NetworkConfigurationPath))
        {
            return false;
        }

        File.Delete(paths.NetworkConfigurationPath);
        return true;
    }

    private static string SortKey(string key)
        => string.Join(':', key.Split(':').Select(s => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? i.ToString("D6", CultureInfo.InvariantCulture) : s));

    private static long ReadVersion(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty(BootstrapConfiguration.NetworkFileVersionKey, out var version)
                   && version.TryGetInt64(out var number)
                   && number > 0
                ? number
                : 1;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return 1;
        }
    }

    private static void Insert(JsonObject root, string[] segments, string value)
    {
        JsonNode current = root;
        for (var i = 0; i < segments.Length; i++)
        {
            var last = i == segments.Length - 1;
            var nextIsIndex = !last && int.TryParse(segments[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out _);
            if (current is JsonObject obj)
            {
                if (last)
                {
                    obj[segments[i]] = value;
                    return;
                }

                current = obj[segments[i]] ??= nextIsIndex ? new JsonArray() : new JsonObject();
            }
            else if (current is JsonArray array)
            {
                if (last)
                {
                    array.Add(value);
                    return;
                }

                JsonNode child = nextIsIndex ? new JsonArray() : new JsonObject();
                array.Add(child);
                current = child;
            }
        }
    }
}

public sealed class EndpointConfigurationSource : IConfigurationSource
{
    public EndpointConfigurationProvider Provider { get; } = new();

    public IConfigurationProvider Build(IConfigurationBuilder builder) => Provider;
}

public sealed class EndpointConfigurationProvider : ConfigurationProvider
{
    public void Replace(IDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        Data = new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase);
        OnReload();
    }
}

public sealed class NetworkRuntime
{
    public const string EndpointsSection = "Endpoints";

    private readonly Lock _gate = new();
    private readonly EndpointConfigurationSource _source = new();
    private NetworkSettings _current;
    private NetworkFile _file;

    public NetworkRuntime(BootstrapSettings bootstrap)
    {
        ArgumentNullException.ThrowIfNull(bootstrap);
        Paths = bootstrap.Paths;
        Sources = bootstrap.NetworkSources;
        _file = bootstrap.NetworkFile;
        _current = bootstrap.Network;
        EndpointConfiguration = new ConfigurationBuilder().Add(_source).Build();
        _source.Provider.Replace(EndpointValues(_current));
    }

    public AppPaths Paths { get; }

    public NetworkSources Sources { get; }

    public IConfigurationRoot EndpointConfiguration { get; }

    public bool BoundByKestrel { get; internal set; }

    public NetworkSettings Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public NetworkFile File
    {
        get
        {
            lock (_gate)
            {
                return _file;
            }
        }
    }

    public IChangeToken ChangeToken => EndpointConfiguration.GetReloadToken();

    public NetworkSettings Compose(IReadOnlyDictionary<string, string?> fileValues)
    {
        ArgumentNullException.ThrowIfNull(fileValues);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(Sources.Compose(fileValues)).Build();
        return NetworkSettings.Load(configuration);
    }

    public void Commit(NetworkFile file, NetworkSettings settings)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            _file = file;
            _current = settings;
        }
    }

    public void Rebind() => _source.Provider.Replace(EndpointValues(Current));

    public static Dictionary<string, string?> EndpointValues(NetworkSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var tag = settings.TlsMode.ToString() + "|" + string.Join(',', settings.HostNames) + "|" + settings.CertificatePath + "|" + settings.KeyPath;
        for (var i = 0; i < settings.Listen.Count; i++)
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"{EndpointsSection}:laganor{i}");
            values[name + ":Url"] = Url("http", settings.Listen[i]);
            values[name + ":LaganorTls"] = tag;
        }

        return values;
    }

    public static string Url(string scheme, ListenEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        ArgumentNullException.ThrowIfNull(endpoint);
        var host = endpoint.IsLocalhost
            ? ListenEndpoint.LocalhostName
            : endpoint.Address is null || endpoint.IsAny
                ? ListenEndpoint.AnyHost
                : endpoint.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                    ? "[" + endpoint.Address + "]"
                    : endpoint.Address.ToString();
        return string.Create(CultureInfo.InvariantCulture, $"{scheme}{Uri.SchemeDelimiter}{host}:{endpoint.Port}");
    }
}
