using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.AspNetCore.StaticFiles;

namespace Laganor.Server.Web;

public sealed record WebAssetBody(byte[] Content, string? Encoding, string ETag);

public sealed class WebAsset
{
    public const string BrotliEncoding = "br";
    public const string GzipEncoding = "gzip";
    public const int SmallestCompressedLength = 1024;

    private readonly string _hash;
    private readonly Lazy<WebAssetBody?> _brotli;
    private readonly Lazy<WebAssetBody?> _gzip;

    public WebAsset(string path, byte[] content, string contentType, bool immutable)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(contentType);
        Path = path;
        ContentType = contentType;
        Immutable = immutable;
        Compressible = content.Length >= SmallestCompressedLength && IsText(contentType);
        _hash = Convert.ToHexStringLower(SHA256.HashData(content).AsSpan(0, 16));
        Identity = new WebAssetBody(content, null, Tag(null));
        _brotli = new Lazy<WebAssetBody?>(() => Compress(BrotliEncoding, output => new BrotliStream(output, CompressionLevel.SmallestSize, leaveOpen: true)));
        _gzip = new Lazy<WebAssetBody?>(() => Compress(GzipEncoding, output => new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true)));
    }

    public string Path { get; }

    public string ContentType { get; }

    public bool Immutable { get; }

    public bool Compressible { get; }

    public WebAssetBody Identity { get; }

    public WebAssetBody Select(bool acceptsBrotli, bool acceptsGzip)
    {
        if (!Compressible)
        {
            return Identity;
        }

        if (acceptsBrotli && _brotli.Value is { } brotli)
        {
            return brotli;
        }

        if (acceptsGzip && _gzip.Value is { } gzip)
        {
            return gzip;
        }

        return Identity;
    }

    private static bool IsText(string contentType)
        => contentType.StartsWith("text/", StringComparison.Ordinal)
           || contentType.StartsWith("application/json", StringComparison.Ordinal)
           || contentType.StartsWith("application/javascript", StringComparison.Ordinal)
           || contentType.StartsWith("image/svg+xml", StringComparison.Ordinal);

    private string Tag(string? encoding)
        => encoding is null ? "\"" + _hash + "\"" : "\"" + _hash + "-" + encoding + "\"";

    private WebAssetBody? Compress(string encoding, Func<Stream, Stream> open)
    {
        using var output = new MemoryStream();
        using (var compressor = open(output))
        {
            compressor.Write(Identity.Content);
        }

        return output.Length < Identity.Content.Length ? new WebAssetBody(output.ToArray(), encoding, Tag(encoding)) : null;
    }
}

public sealed class WebAssets
{
    public const string ResourcePrefix = "laganor-web/";
    public const string IndexPath = "/index.html";
    public const string ImmutablePrefix = "/assets/";

    private static readonly FileExtensionContentTypeProvider _contentTypes = new();
    private readonly Dictionary<string, WebAsset> _assets;

    public WebAssets(IEnumerable<KeyValuePair<string, byte[]>> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        _assets = new Dictionary<string, WebAsset>(StringComparer.Ordinal);
        foreach (var (name, content) in files)
        {
            var path = "/" + name.Replace('\\', '/').TrimStart('/');
            _assets[path] = new WebAsset(path, content, ContentTypeOf(path), path.StartsWith(ImmutablePrefix, StringComparison.Ordinal));
        }
    }

    public int Count => _assets.Count;

    public WebAsset? Index => _assets.GetValueOrDefault(IndexPath);

    public static WebAssets FromAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var files = new List<KeyValuePair<string, byte[]>>();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name);
            if (stream is null)
            {
                continue;
            }

            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            files.Add(new KeyValuePair<string, byte[]>(name[ResourcePrefix.Length..], buffer.ToArray()));
        }

        return new WebAssets(files);
    }

    public bool TryGet(string path, out WebAsset asset)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (_assets.TryGetValue(path, out var found))
        {
            asset = found;
            return true;
        }

        asset = null!;
        return false;
    }

    private static string ContentTypeOf(string path)
    {
        if (!_contentTypes.TryGetContentType(path, out var contentType))
        {
            return "application/octet-stream";
        }

        return contentType.StartsWith("text/", StringComparison.Ordinal) || contentType is "application/json" or "image/svg+xml"
            ? contentType + "; charset=utf-8"
            : contentType;
    }
}
