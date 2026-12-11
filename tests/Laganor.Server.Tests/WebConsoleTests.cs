using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Laganor.Server.Network;
using Laganor.Server.Web;
using Xunit;

namespace Laganor.Server.Tests;

public sealed partial class WebConsoleTests
{
    public const string UpdateSnapshotVariable = "LAGANOR_UPDATE_OPENAPI_SNAPSHOT";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheOpenApiSnapshotOfTheWebConsoleMatchesTheServer()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        using var response = await admin.GetAsync("/api/v1/openapi.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var actual = Normalize(await response.Content.ReadAsStringAsync(Ct));
        var path = SnapshotPath();

        if (Environment.GetEnvironmentVariable(UpdateSnapshotVariable) == "1")
        {
            await File.WriteAllTextAsync(path, actual, Ct);
            return;
        }

        var expected = File.Exists(path) ? (await File.ReadAllTextAsync(path, Ct)).ReplaceLineEndings("\n") : "";
        Assert.True(
            expected == actual,
            $"{path} differs from the OpenAPI document the server produces. Regenerate it by running the server tests with {UpdateSnapshotVariable}=1 "
            + "(dotnet test tests/Laganor.Server.Tests -c Release -- --filter-method \"*TheOpenApiSnapshotOfTheWebConsoleMatchesTheServer\") and commit the file.");
    }

    [Fact]
    public async Task TheConsoleIsEmbeddedAndItsIndexHasNoInlineScriptOrStyle()
    {
        await using var factory = new LaganorFactory();
        var assets = factory.Service<WebAssets>();
        Assert.True(assets.Count > 3, "The web console is not embedded in laganord.");
        var index = await IndexAsync(factory);

        Assert.DoesNotContain("<style", index, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("style=", index, StringComparison.OrdinalIgnoreCase);
        foreach (Match script in ScriptTag().Matches(index))
        {
            Assert.Contains("src=", script.Value, StringComparison.Ordinal);
        }

        Assert.NotEmpty(ScriptTag().Matches(index));
    }

    [Fact]
    public async Task InSetupStateTheConsoleIsServedButTheApiStaysGated()
    {
        await using var factory = new LaganorFactory();
        using var client = factory.RawClient();

        using var root = await client.GetAsync(new Uri("/", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, root.StatusCode);
        Assert.Equal("text/html", root.Content.Headers.ContentType?.MediaType);

        using var deepLink = await client.GetAsync(new Uri("/sources/erp", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, deepLink.StatusCode);
        Assert.Equal("text/html", deepLink.Content.Headers.ContentType?.MediaType);

        using var asset = await client.GetAsync(new Uri(AssetPath(await root.Content.ReadAsStringAsync(Ct)), UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, asset.StatusCode);

        foreach (var path in new[] { "/api/v1/sources", "/api/v1/system/info", "/api/v1/unknown", "/api", "/api/", "/missing.js" })
        {
            using var gated = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, gated.StatusCode);
            Assert.Equal("application/problem+json", gated.Content.Headers.ContentType?.MediaType);
            Assert.Equal("server.setup-required", await gated.Code());
        }

        using var setup = await client.GetAsync(new Uri("/api/v1/setup", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        Assert.True((await setup.Body()).GetProperty("setupRequired").GetBoolean());

        using var health = await client.GetAsync(new Uri("/healthz", UriKind.Relative), Ct);
        Assert.Equal("{\"status\":\"ok\"}", await health.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task HashedAssetsAreImmutableAndTheIndexIsRevalidated()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        using var client = factory.RawClient();

        using var index = await client.GetAsync(new Uri("/", UriKind.Relative), Ct);
        Assert.Equal("no-cache", index.Headers.CacheControl?.ToString());
        Assert.NotNull(index.Headers.ETag);

        foreach (var path in AssetPaths(await index.Content.ReadAsStringAsync(Ct)))
        {
            using var asset = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
            Assert.Equal("public, max-age=31536000, immutable", asset.Headers.CacheControl?.ToString());
            Assert.NotEqual("text/html", asset.Content.Headers.ContentType?.MediaType);
        }

        using var theme = await client.GetAsync(new Uri("/theme-init.js", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, theme.StatusCode);
        Assert.Equal("no-cache", theme.Headers.CacheControl?.ToString());
        Assert.Equal("text/javascript", theme.Content.Headers.ContentType?.MediaType);

        using var api = await admin.GetAsync("/api/v1/sources");
        Assert.Equal("no-store", api.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task AnUnchangedIndexAnswersNotModified()
    {
        await using var factory = new LaganorFactory();
        using var client = factory.RawClient();
        using var first = await client.GetAsync(new Uri("/", UriKind.Relative), Ct);
        var etag = first.Headers.ETag!.ToString();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        using var second = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.NotModified, second.StatusCode);
        Assert.Empty(await second.Content.ReadAsByteArrayAsync(Ct));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/sources/erp")]
    [InlineData("/storage-targets/vault")]
    [InlineData("/administration/system")]
    [InlineData("/sign-in")]
    public async Task DeepLinksWithoutAnExtensionReturnTheIndexWithoutAuthentication(string path)
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        using var client = factory.RawClient();
        var index = await IndexAsync(factory);

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(index, await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
    }

    [Theory]
    [InlineData("/api/v1/unknown", HttpStatusCode.NotFound)]
    [InlineData("/api/v1/sources", HttpStatusCode.Unauthorized)]
    [InlineData("/api", HttpStatusCode.NotFound)]
    [InlineData("/API/V1/unknown", HttpStatusCode.NotFound)]
    [InlineData("/healthz/extra", HttpStatusCode.NotFound)]
    [InlineData("/missing.js", HttpStatusCode.NotFound)]
    [InlineData("/assets/missing-0000.js", HttpStatusCode.NotFound)]
    public async Task ApiAndHealthPathsAndMissingFilesNeverFallBackToTheIndex(string path, HttpStatusCode expected)
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        using var client = factory.RawClient();

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task OnlyGetAndHeadServeTheConsole()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        using var client = factory.RawClient();

        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/sources/erp"), Ct);
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync(Ct));

        using var post = await client.PostAsync(new Uri("/sources/erp", UriKind.Relative), new StringContent("{}"), Ct);
        Assert.NotEqual(HttpStatusCode.OK, post.StatusCode);
        Assert.NotEqual("text/html", post.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task TheConsoleIsServedWithAStrictContentSecurityPolicy()
    {
        await using var factory = new LaganorFactory();
        using var client = factory.RawClient();

        using var response = await client.GetAsync(new Uri("/", UriKind.Relative), Ct);
        var policy = response.Headers.GetValues("Content-Security-Policy").Single();

        Assert.Equal(SecurityHeadersMiddleware.ContentSecurityPolicy, policy);
        var directives = policy.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToDictionary(d => d.Split(' ')[0], d => d.Split(' ').Skip(1).ToArray(), StringComparer.Ordinal);
        Assert.Equal(["'self'"], directives["default-src"]);
        Assert.Equal(["'self'"], directives["script-src"]);
        Assert.Equal(["'self'"], directives["style-src"]);
        Assert.Equal(["'self'"], directives["font-src"]);
        Assert.Equal(["'self'"], directives["img-src"]);
        Assert.Equal(["'self'"], directives["connect-src"]);
        Assert.Equal(["'none'"], directives["frame-ancestors"]);
        Assert.DoesNotContain("unsafe", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("data:", policy, StringComparison.Ordinal);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
    }

    [Fact]
    public void ReservedPathsAreRecognised()
    {
        Assert.True(WebConsoleMiddleware.IsReserved("/api"));
        Assert.True(WebConsoleMiddleware.IsReserved("/api/v1/sources"));
        Assert.True(WebConsoleMiddleware.IsReserved("/Api/V1"));
        Assert.True(WebConsoleMiddleware.IsReserved("/healthz"));
        Assert.True(WebConsoleMiddleware.IsReserved("/healthz/x"));
        Assert.False(WebConsoleMiddleware.IsReserved("/apiary"));
        Assert.False(WebConsoleMiddleware.IsReserved("/healthzone"));
        Assert.False(WebConsoleMiddleware.IsReserved("/sources/api"));
    }

    [Fact]
    public void AssetsUnderTheAssetsFolderAreImmutableAndOthersAreNot()
    {
        var assets = new WebAssets(
        [
            new KeyValuePair<string, byte[]>("index.html", "<html></html>"u8.ToArray()),
            new KeyValuePair<string, byte[]>("assets\\index-abc123.js", "x"u8.ToArray()),
            new KeyValuePair<string, byte[]>("assets/font-def456.woff2", [1, 2, 3]),
            new KeyValuePair<string, byte[]>("theme-init.js", "y"u8.ToArray()),
        ]);

        Assert.True(assets.TryGet("/assets/index-abc123.js", out var script));
        Assert.True(script.Immutable);
        Assert.StartsWith("text/javascript", script.ContentType, StringComparison.Ordinal);
        Assert.True(assets.TryGet("/assets/font-def456.woff2", out var font));
        Assert.Equal("font/woff2", font.ContentType);
        Assert.True(assets.TryGet("/theme-init.js", out var theme));
        Assert.False(theme.Immutable);
        Assert.Equal("text/html; charset=utf-8", assets.Index!.ContentType);
        Assert.NotEqual(script.Identity.ETag, theme.Identity.ETag);
    }

    [Fact]
    public void LargeTextAssetsAreCompressedAndSmallOrBinaryOnesAreNot()
    {
        var text = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("export const value = 1; ", 200)));
        var assets = new WebAssets(
        [
            new KeyValuePair<string, byte[]>("assets/index-abc123.js", text),
            new KeyValuePair<string, byte[]>("assets/font-def456.woff2", new byte[4096]),
            new KeyValuePair<string, byte[]>("theme-init.js", "y"u8.ToArray()),
        ]);

        Assert.True(assets.TryGet("/assets/index-abc123.js", out var script));
        var brotli = script.Select(acceptsBrotli: true, acceptsGzip: true);
        var gzip = script.Select(acceptsBrotli: false, acceptsGzip: true);
        var identity = script.Select(acceptsBrotli: false, acceptsGzip: false);
        Assert.Equal("br", brotli.Encoding);
        Assert.Equal("gzip", gzip.Encoding);
        Assert.Null(identity.Encoding);
        Assert.True(brotli.Content.Length < text.Length);
        Assert.True(gzip.Content.Length < text.Length);
        Assert.Equal(3, new[] { brotli.ETag, gzip.ETag, identity.ETag }.Distinct(StringComparer.Ordinal).Count());

        using var decoded = new MemoryStream();
        using (var reader = new System.IO.Compression.BrotliStream(new MemoryStream(brotli.Content), System.IO.Compression.CompressionMode.Decompress))
        {
            reader.CopyTo(decoded);
        }

        Assert.Equal(text, decoded.ToArray());

        Assert.True(assets.TryGet("/assets/font-def456.woff2", out var font));
        Assert.Null(font.Select(acceptsBrotli: true, acceptsGzip: true).Encoding);
        Assert.True(assets.TryGet("/theme-init.js", out var theme));
        Assert.Null(theme.Select(acceptsBrotli: true, acceptsGzip: true).Encoding);
    }

    [Theory]
    [InlineData("br, gzip", "br")]
    [InlineData("gzip, deflate", "gzip")]
    [InlineData("br;q=0, gzip", "gzip")]
    [InlineData("identity", null)]
    [InlineData(null, null)]
    public async Task TheScriptIsServedInTheEncodingTheBrowserAccepts(string? acceptEncoding, string? expected)
    {
        await using var factory = new LaganorFactory();
        using var client = factory.RawClient();
        var path = AssetPaths(await IndexAsync(factory)).First(p => p.EndsWith(".js", StringComparison.Ordinal));

        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (acceptEncoding is not null)
        {
            request.Headers.TryAddWithoutValidation("Accept-Encoding", acceptEncoding);
        }

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expected, response.Content.Headers.ContentEncoding.SingleOrDefault());
        Assert.Contains("Accept-Encoding", response.Headers.Vary);
        Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl?.ToString());
    }

    private static async Task<string> IndexAsync(LaganorFactory factory)
    {
        using var client = factory.RawClient();
        using var response = await client.GetAsync(new Uri("/index.html", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    private static string AssetPath(string index) => AssetPaths(index).First();

    private static List<string> AssetPaths(string index)
    {
        var paths = AssetReference().Matches(index).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();
        Assert.Contains(paths, p => p.EndsWith(".js", StringComparison.Ordinal));
        Assert.Contains(paths, p => p.EndsWith(".css", StringComparison.Ordinal));
        return paths;
    }

    private static string Normalize(string document)
    {
        var json = JsonNode.Parse(document)!.AsObject();
        json.Remove("servers");
        return json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).ReplaceLineEndings("\n") + "\n";
    }

    private static string SnapshotPath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Laganor.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return Path.Combine(directory.FullName, "src", "Laganor.Web", "api", "openapi.json");
    }

    [GeneratedRegex("<script\\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptTag();

    [GeneratedRegex("\"(/assets/[^\"]+)\"")]
    private static partial Regex AssetReference();
}
