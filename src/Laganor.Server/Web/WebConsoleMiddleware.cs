using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Laganor.Server.Web;

public sealed class WebConsoleMiddleware
{
    public const string ImmutableCacheControl = "public, max-age=31536000, immutable";
    public const string RevalidateCacheControl = "no-cache";

    private readonly RequestDelegate _next;
    private readonly WebAssets _assets;

    public WebConsoleMiddleware(RequestDelegate next, WebAssets assets)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(assets);
        _next = next;
        _assets = assets;
    }

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.Request;
        var path = request.Path.Value ?? "/";
        if (!(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) || IsReserved(path))
        {
            return _next(context);
        }

        if (_assets.TryGet(path, out var asset))
        {
            return ServeAsync(context, asset);
        }

        if (!HasExtension(path) && _assets.Index is { } index)
        {
            return ServeAsync(context, index);
        }

        return _next(context);
    }

    public static bool IsReserved(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return IsUnder(path, "/api") || IsUnder(path, "/healthz") || IsUnder(path, "/metrics");
    }

    private static bool IsUnder(string path, string prefix)
        => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
           && (path.Length == prefix.Length || path[prefix.Length] == '/');

    private static bool HasExtension(string path)
    {
        var segment = path[(path.LastIndexOf('/') + 1)..];
        return segment.Contains('.', StringComparison.Ordinal);
    }

    private static async Task ServeAsync(HttpContext context, WebAsset asset)
    {
        var response = context.Response;
        var body = asset.Select(Accepts(context.Request, WebAsset.BrotliEncoding), Accepts(context.Request, WebAsset.GzipEncoding));
        response.Headers.CacheControl = asset.Immutable ? ImmutableCacheControl : RevalidateCacheControl;
        response.Headers.ETag = body.ETag;
        if (asset.Compressible)
        {
            response.Headers.Vary = HeaderNames.AcceptEncoding;
        }

        if (Matches(context.Request.Headers.IfNoneMatch, body.ETag))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = asset.ContentType;
        response.ContentLength = body.Content.Length;
        if (body.Encoding is not null)
        {
            response.Headers.ContentEncoding = body.Encoding;
        }

        if (HttpMethods.IsHead(context.Request.Method))
        {
            return;
        }

        await response.Body.WriteAsync(body.Content, context.RequestAborted).ConfigureAwait(false);
    }

    private static bool Accepts(HttpRequest request, string encoding)
    {
        foreach (var value in request.Headers.AcceptEncoding)
        {
            if (value is null)
            {
                continue;
            }

            foreach (var candidate in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!StringWithQualityHeaderValue.TryParse(candidate, out var parsed))
                {
                    continue;
                }

                if (parsed.Value.Equals(encoding, StringComparison.OrdinalIgnoreCase) && parsed.Quality is null or > 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool Matches(StringValues ifNoneMatch, string etag)
    {
        if (ifNoneMatch.Count == 0)
        {
            return false;
        }

        foreach (var value in ifNoneMatch)
        {
            if (value is null)
            {
                continue;
            }

            foreach (var candidate in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (candidate == "*" || string.Equals(candidate, etag, StringComparison.Ordinal)
                    || (EntityTagHeaderValue.TryParse(candidate, out var parsed) && string.Equals(parsed.Tag.Value, etag, StringComparison.Ordinal)))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
