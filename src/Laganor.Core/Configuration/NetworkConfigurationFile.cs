using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Platform;

namespace Laganor.Core.Configuration;

public sealed record NetworkFile(IReadOnlyDictionary<string, string?> Values, long Version)
{
    public static NetworkFile Empty { get; } = new(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase), 0);
}

public static class NetworkConfigurationFile
{
    public const int DefaultPort = 8443;
    public const string DefaultListen = "localhost:8443";
    public const string ListenKey = "Server:Listen";

    private const string TempMarker = ".tmp-";

    public static bool SetsListen(IEnumerable<KeyValuePair<string, string?>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return values.Any(p => !string.IsNullOrWhiteSpace(p.Value)
                               && (p.Key.Equals(ListenKey, StringComparison.OrdinalIgnoreCase)
                                   || p.Key.StartsWith(ListenKey + ":", StringComparison.OrdinalIgnoreCase)));
    }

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
