using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Laganor.Core.Storage;
using Xunit;

namespace Laganor.Storage.AzureBlob.Tests;

internal static class Urls
{
    public static string Https(string rest) => Uri.UriSchemeHttps + Uri.SchemeDelimiter + rest;

    public static string Http(string rest) => Uri.UriSchemeHttp + Uri.SchemeDelimiter + rest;
}

internal sealed class TestSecrets : IStorageSecretSource
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    public TestSecrets With(string name, string value)
    {
        _values[name] = value;
        return this;
    }

    public byte[]? GetBytes(string name) => _values.TryGetValue(name, out var value) ? Encoding.UTF8.GetBytes(value) : null;

    public string? GetString(string name) => _values.GetValueOrDefault(name);
}

internal sealed record RecordedRequest(string Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, byte[] Body)
{
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    public string Query(string name)
    {
        foreach (var part in Uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var cut = part.IndexOf('=', StringComparison.Ordinal);
            var key = cut < 0 ? part : part[..cut];
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                return cut < 0 ? "" : Uri.UnescapeDataString(part[(cut + 1)..]);
            }
        }

        return "";
    }
}

internal sealed class MockTransport(Func<RecordedRequest, MockResponse> handler) : HttpPipelineTransport
{
    private readonly HttpClientTransport _requests = HttpClientTransport.Shared;

    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    public override Request CreateRequest() => _requests.CreateRequest();

    public override void Process(HttpMessage message) => ProcessAsync(message).AsTask().GetAwaiter().GetResult();

    public override async ValueTask ProcessAsync(HttpMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var body = Array.Empty<byte>();
        if (message.Request.Content is { } content)
        {
            using var buffer = new MemoryStream();
            await content.WriteToAsync(buffer, message.CancellationToken);
            body = buffer.ToArray();
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in message.Request.Headers)
        {
            headers[header.Name] = header.Value;
        }

        var recorded = new RecordedRequest(message.Request.Method.Method, message.Request.Uri.ToUri(), headers, body);
        Requests.Enqueue(recorded);
        var response = handler(recorded);
        if (recorded.Header("Content-MD5") is { } md5)
        {
            response.With("Content-MD5", md5);
        }

        response.ClientRequestId = message.Request.ClientRequestId;
        message.Response = response;
    }
}

[SuppressMessage("Design", "CA1065:Do not raise exceptions in unexpected locations", Justification = "Test double.")]
internal sealed class MockResponse : Response
{
    private readonly Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);

    public MockResponse(int status, string? errorCode = null, string body = "")
    {
        Status = status;
        ContentStream = new MemoryStream(Encoding.UTF8.GetBytes(body));
        _headers["x-ms-request-id"] = "0f1e2d3c-0000-0000-0000-000000000001";
        _headers["Date"] = DateTimeOffset.Parse("2026-12-01T10:00:00Z", CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture);
        if (errorCode is not null)
        {
            _headers["x-ms-error-code"] = errorCode;
        }
    }

    public override int Status { get; }

    public override string ReasonPhrase => Status.ToString(CultureInfo.InvariantCulture);

    public override Stream? ContentStream { get; set; }

    public override string ClientRequestId { get; set; } = "";

    public MockResponse With(string name, string value)
    {
        _headers[name] = value;
        return this;
    }

    public override void Dispose() => ContentStream?.Dispose();

    protected override bool ContainsHeader(string name) => _headers.ContainsKey(name);

    protected override IEnumerable<HttpHeader> EnumerateHeaders() => _headers.Select(h => new HttpHeader(h.Key, h.Value));

    protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value) => _headers.TryGetValue(name, out value);

    protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
    {
        if (_headers.TryGetValue(name, out var value))
        {
            values = [value];
            return true;
        }

        values = null;
        return false;
    }
}

internal static class Mock
{
    public const string AccountName = "laganortest";
    public const string AccountKey = "bGFnYW5vci10ZXN0LWFjY291bnQta2V5LW5vdC1hLXJlYWwtc2VjcmV0LXZhbHVlIQ==";
    public const string SasToken = "sv=2025-11-05&ss=b&srt=co&sp=rwdlac&se=2027-01-01T00%3A00%3A00Z&sig=c2VjcmV0LXNhcy1zaWduYXR1cmUtdmFsdWU%3D";
    public const string SasSignature = "c2VjcmV0LXNhcy1zaWduYXR1cmUtdmFsdWU";

    public static JsonObject Settings(string authentication = "shared-key", Action<JsonObject>? change = null)
    {
        var settings = new JsonObject
        {
            [AzureBlobSettings.AccountNameSetting] = AccountName,
            [AzureBlobSettings.ContainerSetting] = "backups",
            [AzureBlobSettings.AuthenticationSetting] = authentication,
        };
        change?.Invoke(settings);
        return settings;
    }

    public static TestSecrets Secrets() => new TestSecrets()
        .With(AzureBlobClients.AccountKeySecret, AccountKey)
        .With(AzureBlobClients.SasTokenSecret, "?" + SasToken);

    public static AzureBlobBackupStorage Storage(MockTransport transport, JsonObject settings, TimeProvider? time = null, IStorageSecretSource? secrets = null)
    {
        var provider = new AzureBlobStorageProvider(time ?? TimeProvider.System, options => options.Transport = transport);
        var target = new StorageTarget { Id = "azure", Name = "Azure", Kind = AzureBlobStorageProvider.ProviderKind, Settings = settings };
        return (AzureBlobBackupStorage)provider.Create(target, secrets ?? Secrets());
    }

    public static MockResponse Created(string? versionId = null)
    {
        var response = new MockResponse(201)
            .With("ETag", "\"0x8DD000000000001\"")
            .With("Last-Modified", "Tue, 01 Dec 2026 10:00:00 GMT");
        return versionId is null ? response : response.With("x-ms-version-id", versionId);
    }

    public static async Task<T> PumpAsync<T>(Laganor.Storage.Contract.TestTimeProvider time, Task<T> task)
    {
        while (!task.IsCompleted)
        {
            if (time.PendingTimers > 0)
            {
                time.Advance(TimeSpan.FromSeconds(1));
            }

            await Task.WhenAny(task, Task.Delay(5, TestContext.Current.CancellationToken));
        }

        return await task;
    }
}
