using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Storage;

namespace Laganor.Storage.GoogleDrive;

public static class GoogleEndpoints
{
    private const string Scheme = "https:";

    public static readonly string Token = Scheme + "/" + "/oauth2.googleapis.com/token";
    public static readonly string Authorization = Scheme + "/" + "/accounts.google.com/o/oauth2/v2/auth";
    public static readonly string Api = Scheme + "/" + "/www.googleapis.com/drive/v3/";
    public static readonly string Upload = Scheme + "/" + "/www.googleapis.com/upload/drive/v3/files";
    public static readonly string DriveFileScope = Scheme + "/" + "/www.googleapis.com/auth/drive.file";
    public static readonly string DriveScope = Scheme + "/" + "/www.googleapis.com/auth/drive";
}

public sealed record ServiceAccountKey(string ClientEmail, string PrivateKeyPem)
{
    public static ServiceAccountKey? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(json) is not JsonObject root
                || root["type"]?.GetValue<string>() != "service_account"
                || root["client_email"]?.GetValue<string>() is not { Length: > 0 } email
                || root["private_key"]?.GetValue<string>() is not { Length: > 0 } key)
            {
                return null;
            }

            using var rsa = RSA.Create();
            rsa.ImportFromPem(key);
            return new ServiceAccountKey(email, key);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or CryptographicException or FormatException)
        {
            return null;
        }
    }

    public override string ToString() => $"ServiceAccountKey {{ ClientEmail = {ClientEmail} }}";
}

internal abstract class GoogleDriveCredentials : IDisposable
{
    private static readonly TimeSpan _early = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    protected GoogleDriveCredentials(HttpClient http, TimeProvider time)
    {
        _http = http;
        _time = time;
    }

    public virtual async Task<string> AccessTokenAsync(CancellationToken cancellationToken)
    {
        if (_token is { } current && _time.GetUtcNow() < _expires)
        {
            return current;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_token is { } again && _time.GetUtcNow() < _expires)
            {
                return again;
            }

            var form = TokenRequest();
            using var response = await PostTokenAsync(_http, form, cancellationToken).ConfigureAwait(false);
            var body = await ReadTokenResponseAsync(response, Map, cancellationToken).ConfigureAwait(false);
            var token = body["access_token"]?.GetValue<string>()
                ?? throw new StorageException(StorageErrorKind.Authentication, GoogleDriveCodes.RequestFailed, "The token response has no access token.");
            var seconds = body["expires_in"]?.GetValue<int>() ?? 3600;
            _token = token;
            _expires = _time.GetUtcNow() + TimeSpan.FromSeconds(seconds) - _early;
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Invalidate() => _token = null;

    public void Dispose()
    {
        _token = null;
        _gate.Dispose();
    }

    internal static async Task<HttpResponseMessage> PostTokenAsync(HttpClient http, IReadOnlyList<KeyValuePair<string, string>> form, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, GoogleEndpoints.Token) { Content = new FormUrlEncodedContent(form) };
        try
        {
            return await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new StorageException(StorageErrorKind.Transient, GoogleDriveCodes.Unreachable, "Google's token service cannot be reached.", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new StorageException(StorageErrorKind.Transient, GoogleDriveCodes.Unreachable, "Google's token service did not answer in time.", ex);
        }
    }

    internal static async Task<JsonObject> ReadTokenResponseAsync(HttpResponseMessage response, Func<string, StorageException> map, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        JsonObject? body = null;
        try
        {
            body = JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
        }

        if (response.IsSuccessStatusCode && body is not null)
        {
            return body;
        }

        if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new StorageException(StorageErrorKind.Transient, GoogleDriveCodes.Unreachable, $"Google's token service answered {(int)response.StatusCode}.");
        }

        throw map(body?["error"]?.GetValue<string>() ?? "");
    }

    protected abstract IReadOnlyList<KeyValuePair<string, string>> TokenRequest();

    protected abstract StorageException Map(string error);
}

internal sealed class RefreshTokenCredentials : GoogleDriveCredentials
{
    private readonly string _clientId;
    private readonly string? _clientSecret;
    private readonly string _refreshToken;

    public RefreshTokenCredentials(HttpClient http, TimeProvider time, string clientId, string? clientSecret, string refreshToken)
        : base(http, time)
    {
        _clientId = clientId;
        _clientSecret = clientSecret;
        _refreshToken = refreshToken;
    }

    public static StorageException MapError(string error) => error switch
    {
        "invalid_grant" => new StorageException(
            StorageErrorKind.Authentication,
            GoogleDriveCodes.AuthorizationExpired,
            "Google no longer accepts the stored authorization; connect the Google account again."),
        "invalid_client" or "unauthorized_client" => new StorageException(
            StorageErrorKind.Authentication,
            GoogleDriveCodes.ClientInvalid,
            "Google does not accept the OAuth client ID or client secret."),
        _ => new StorageException(StorageErrorKind.Authentication, GoogleDriveCodes.RequestFailed, "Google refused the token request."),
    };

    protected override IReadOnlyList<KeyValuePair<string, string>> TokenRequest()
    {
        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "refresh_token"),
            new("refresh_token", _refreshToken),
            new("client_id", _clientId),
        };
        if (_clientSecret is not null)
        {
            form.Add(new("client_secret", _clientSecret));
        }

        return form;
    }

    protected override StorageException Map(string error) => MapError(error);
}

internal sealed class ServiceAccountCredentials : GoogleDriveCredentials
{
    private readonly ServiceAccountKey _key;
    private readonly TimeProvider _time;

    public ServiceAccountCredentials(HttpClient http, TimeProvider time, ServiceAccountKey key)
        : base(http, time)
    {
        _key = key;
        _time = time;
    }

    public static string Assertion(ServiceAccountKey key, DateTimeOffset now, string scope)
    {
        ArgumentNullException.ThrowIfNull(key);
        var header = Encode("""{"alg":"RS256","typ":"JWT"}"""u8);
        var claims = new JsonObject
        {
            ["iss"] = key.ClientEmail,
            ["scope"] = scope,
            ["aud"] = GoogleEndpoints.Token,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.AddHours(1).ToUnixTimeSeconds(),
        };
        var payload = Encode(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        var signed = header + "." + payload;
        using var rsa = RSA.Create();
        rsa.ImportFromPem(key.PrivateKeyPem);
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return signed + "." + Encode(signature);
    }

    protected override IReadOnlyList<KeyValuePair<string, string>> TokenRequest() =>
    [
        new("grant_type", "urn:ietf:params:oauth:grant-type:jwt-bearer"),
        new("assertion", Assertion(_key, _time.GetUtcNow(), GoogleEndpoints.DriveScope)),
    ];

    protected override StorageException Map(string error) => new(
        StorageErrorKind.Authentication,
        GoogleDriveCodes.ServiceAccountRefused,
        "Google does not accept the service account key; it may have been deleted or disabled.");

    private static string Encode(ReadOnlySpan<byte> bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

internal sealed class FailingCredentials : GoogleDriveCredentials
{
    private readonly StorageException _failure;

    public FailingCredentials(HttpClient http, TimeProvider time, StorageException failure)
        : base(http, time)
    {
        _failure = failure;
    }

    public override Task<string> AccessTokenAsync(CancellationToken cancellationToken) => Task.FromException<string>(_failure);

    protected override IReadOnlyList<KeyValuePair<string, string>> TokenRequest() => [];

    protected override StorageException Map(string error) => _failure;
}

internal sealed class IssuedCredentials : GoogleDriveCredentials
{
    private readonly string _accessToken;

    public IssuedCredentials(HttpClient http, TimeProvider time, string accessToken)
        : base(http, time)
    {
        _accessToken = accessToken;
    }

    public override Task<string> AccessTokenAsync(CancellationToken cancellationToken) => Task.FromResult(_accessToken);

    protected override IReadOnlyList<KeyValuePair<string, string>> TokenRequest() => [];

    protected override StorageException Map(string error)
        => new(StorageErrorKind.Authentication, GoogleDriveCodes.NotAuthorized, "Google refused the token it had just issued.");
}
