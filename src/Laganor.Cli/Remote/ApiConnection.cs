using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Laganor.Cli.Remote;

internal sealed record ApiCredential(string? Token, string? SessionCookie, string? Csrf)
{
    public const string SessionCookieName = "__Host-laganor-session";
    public const string CsrfHeader = "X-CSRF-Token";

    public byte[] Serialize()
        => JsonSerializer.SerializeToUtf8Bytes(new JsonObject
        {
            ["token"] = Token,
            ["session"] = SessionCookie,
            ["csrf"] = Csrf,
        });

    public static ApiCredential Parse(byte[] content)
    {
        try
        {
            var node = JsonNode.Parse(content) as JsonObject ?? throw new JsonException("The stored credential is not an object.");
            return new ApiCredential((string?)node["token"], (string?)node["session"], (string?)node["csrf"]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(content);
        }
    }
}

internal sealed record ApiResponse(HttpStatusCode Status, string? ETag, string? ContentType, byte[] Body, string? FileName)
{
    public bool IsJson => ContentType is not null && (ContentType.Contains("json", StringComparison.OrdinalIgnoreCase));

    public JsonNode? Json() => Body.Length == 0 || !IsJson ? null : JsonNode.Parse(Body);
}

internal sealed class ApiConnection : IDisposable
{
    public const string ApiPrefix = "/api/v1";
    public const string ServerVariable = "LAGANOR_SERVER";
    public const string TokenVariable = "LAGANOR_TOKEN";
    public const string TokenFileVariable = "LAGANOR_TOKEN_FILE";

    private readonly HttpClient _client;
    private readonly Uri _server;
    private readonly ApiCredential? _credential;
    private readonly Text _text;

    public ApiConnection(Uri server, string? caFile, ApiCredential? credential, Text text, HttpMessageHandler? handler = null)
    {
        RequireSafeAddress(server);
        _server = server;
        _credential = credential;
        _text = text;
        if (handler is not null)
        {
            _client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            return;
        }

        var sockets = new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };
        if (caFile is not null)
        {
            var trusted = LoadCertificates(caFile);
            sockets.SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, errors) => Validate(certificate, errors, trusted),
            };
        }

        _client = new HttpClient(sockets) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public Uri Server => _server;

    public static void RequireSafeAddress(Uri server)
    {
        if (!server.IsAbsoluteUri || (server.Scheme != Uri.UriSchemeHttps && server.Scheme != Uri.UriSchemeHttp))
        {
            throw OptionParser.Usage(TextKeys.ErrorServerAddress, server.OriginalString);
        }

        if (server.Scheme == Uri.UriSchemeHttp && !server.IsLoopback)
        {
            throw OptionParser.Usage(TextKeys.ErrorServerInsecure, server.Host);
        }
    }

    public async Task<ApiResponse> SendAsync(HttpMethod method, string pathAndQuery, JsonNode? body, string? ifMatch, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(_server, pathAndQuery));
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.AcceptLanguage.ParseAdd(_text.Culture.TwoLetterISOLanguageName);
        request.Headers.UserAgent.ParseAdd("laganor-cli/" + Core.ProductInfo.Version.Split('+')[0]);
        if (_credential?.Token is { } token)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        else if (_credential?.SessionCookie is { } cookie)
        {
            request.Headers.Add("Cookie", ApiCredential.SessionCookieName + "=" + cookie);
            if (_credential.Csrf is { } csrf)
            {
                request.Headers.Add(ApiCredential.CsrfHeader, csrf);
            }
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new CliFailure(ExitCodes.ServerUnreachable, TextKeys.ErrorServerUnreachable, [_server.GetLeftPart(UriPartial.Authority), ex.HttpRequestError.ToString()], ex);
        }

        using (response)
        {
            var content = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var setCookie = response.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies.ToList() : [];
            LastSessionCookie = setCookie
                .Select(c => c.Split(';')[0])
                .Where(c => c.StartsWith(ApiCredential.SessionCookieName + "=", StringComparison.Ordinal))
                .Select(c => c[(ApiCredential.SessionCookieName.Length + 1)..])
                .LastOrDefault() ?? LastSessionCookie;
            return new ApiResponse(
                response.StatusCode,
                response.Headers.ETag?.ToString(),
                response.Content.Headers.ContentType?.MediaType,
                content,
                response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        }
    }

    public async Task<Stream> OpenStreamAsync(string pathAndQuery, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_server, pathAndQuery));
        request.Headers.AcceptLanguage.ParseAdd(_text.Culture.TwoLetterISOLanguageName);
        if (_credential?.Token is { } token)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        else if (_credential?.SessionCookie is { } cookie)
        {
            request.Headers.Add("Cookie", ApiCredential.SessionCookieName + "=" + cookie);
        }

        try
        {
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                var failure = Failure(new ApiResponse(response.StatusCode, null, response.Content.Headers.ContentType?.MediaType, body, null));
                response.Dispose();
                throw failure;
            }

            return await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new CliFailure(ExitCodes.ServerUnreachable, TextKeys.ErrorServerUnreachable, [_server.GetLeftPart(UriPartial.Authority), ex.HttpRequestError.ToString()], ex);
        }
        finally
        {
            request.Dispose();
        }
    }

    public string? LastSessionCookie { get; private set; }

    public static CliFailure Failure(ApiResponse response)
    {
        string? title = null;
        string? code = null;
        string? detail = null;
        var fields = new List<string>();
        if (response.IsJson && response.Body.Length > 0)
        {
            try
            {
                if (JsonNode.Parse(response.Body) is JsonObject problem)
                {
                    title = (string?)problem["title"];
                    code = (string?)problem["code"];
                    detail = (string?)problem["detail"];
                    if (problem["errors"] is JsonObject errors)
                    {
                        foreach (var (field, messages) in errors)
                        {
                            if (messages is JsonArray list)
                            {
                                fields.AddRange(list.Select(m => field + ": " + (string?)m));
                            }
                        }
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        var exitCode = response.Status switch
        {
            HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => ExitCodes.InvalidRequest,
            HttpStatusCode.Unauthorized => ExitCodes.NotSignedIn,
            HttpStatusCode.Forbidden => ExitCodes.Forbidden,
            HttpStatusCode.NotFound => ExitCodes.NotFound,
            HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.PreconditionRequired => ExitCodes.Conflict,
            HttpStatusCode.TooManyRequests => ExitCodes.TooManyRequests,
            _ => ExitCodes.ServerError,
        };
        var text = string.Join(Environment.NewLine, new[] { title ?? ((int)response.Status).ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + response.Status, detail }
            .Concat(fields.Select(f => "  " + f))
            .Where(line => !string.IsNullOrWhiteSpace(line)));
        return new CliFailure(exitCode, TextKeys.ErrorServer, [text, code ?? ""]);
    }

    public void Dispose() => _client.Dispose();

    private static X509Certificate2Collection LoadCertificates(string path)
    {
        try
        {
            var collection = new X509Certificate2Collection();
            collection.ImportFromPemFile(path);
            if (collection.Count == 0)
            {
                throw new CliFailure(ExitCodes.InvalidKeyMaterial, TextKeys.ErrorCaFile, [path]);
            }

            return collection;
        }
        catch (CryptographicException ex)
        {
            throw new CliFailure(ExitCodes.InvalidKeyMaterial, TextKeys.ErrorCaFile, [path], ex);
        }
        catch (Exception ex) when (Failures.IsIo(ex))
        {
            throw Failures.Io(path, ex);
        }
    }

    private static bool Validate(X509Certificate? certificate, SslPolicyErrors errors, X509Certificate2Collection trusted)
    {
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        if (certificate is null || (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
        {
            return false;
        }

        using var leaf = new X509Certificate2(certificate);
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(trusted);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(leaf);
    }
}
