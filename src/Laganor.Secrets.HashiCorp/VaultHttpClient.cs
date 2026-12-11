using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Laganor.Secrets.HashiCorp;

public enum VaultFailure
{
    Denied,
    NotFound,
    Unreachable,
    Rejected,
}

public sealed class VaultRequestException : Exception
{
    public VaultRequestException()
    {
    }

    public VaultRequestException(string message)
        : base(message)
    {
    }

    public VaultRequestException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public VaultRequestException(VaultFailure failure, HttpStatusCode? status, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
        Status = status;
    }

    public VaultFailure Failure { get; } = VaultFailure.Rejected;

    public HttpStatusCode? Status { get; }
}

public abstract record VaultAuth
{
    public abstract string Fingerprint { get; }

    public sealed record Token(string Value) : VaultAuth
    {
        public override string Fingerprint => Hash("token", Value);

        public override string ToString() => "Vault token";
    }

    public sealed record AppRole(string Mount, string RoleId, string SecretId) : VaultAuth
    {
        public override string Fingerprint => Hash("approle", Mount, RoleId, SecretId);

        public override string ToString() => "Vault AppRole " + RoleId;
    }

    private static string Hash(params string[] parts)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))));
}

internal sealed class VaultHttpClient : IDisposable
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private const string ApiPrefix = "v1/";
    private static readonly TimeSpan _renewMargin = TimeSpan.FromSeconds(30);

    private readonly HttpClient _client;
    private readonly Uri _address;
    private readonly string? _namespace;
    private readonly VaultAuth _auth;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _login = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public VaultHttpClient(Uri address, string? vaultNamespace, string? caPem, VaultAuth auth, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(time);
        _address = address.AbsoluteUri.EndsWith('/') ? address : new Uri(address.AbsoluteUri + "/");
        _namespace = vaultNamespace;
        _auth = auth;
        _time = time;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            UseCookies = false,
        };
        if (!string.IsNullOrWhiteSpace(caPem))
        {
            var trusted = new X509Certificate2Collection();
            trusted.ImportFromPem(caPem);
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) => Validate(certificate, errors, trusted);
        }

        _client = new HttpClient(handler, disposeHandler: true) { BaseAddress = _address, Timeout = Timeout };
        _client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Laganor", ProductVersion()));
        if (auth is VaultAuth.Token token)
        {
            _token = token.Value;
            _tokenExpires = DateTimeOffset.MaxValue;
        }
    }

    public async Task<JsonElement> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(path);
        var token = await TokenAsync(forceLogin: false, cancellationToken).ConfigureAwait(false);
        try
        {
            return await SendOnceAsync(method, path, body, token, cancellationToken).ConfigureAwait(false);
        }
        catch (VaultRequestException ex) when (ex.Status == HttpStatusCode.Forbidden && _auth is VaultAuth.AppRole)
        {
            token = await TokenAsync(forceLogin: true, cancellationToken).ConfigureAwait(false);
            return await SendOnceAsync(method, path, body, token, cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _login.Dispose();
    }

    internal static string Encode(string path)
        => string.Join('/', path.Trim('/').Split('/').Select(Uri.EscapeDataString));

    private async Task<string> TokenAsync(bool forceLogin, CancellationToken cancellationToken)
    {
        if (_auth is VaultAuth.Token)
        {
            return _token!;
        }

        await _login.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceLogin && _token is not null && _time.GetUtcNow() < _tokenExpires)
            {
                return _token;
            }

            var role = (VaultAuth.AppRole)_auth;
            JsonElement login;
            try
            {
                login = await SendOnceAsync(
                        HttpMethod.Post,
                        "auth/" + Encode(role.Mount) + "/login",
                        new JsonObject { ["role_id"] = role.RoleId, ["secret_id"] = role.SecretId },
                        token: null,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (VaultRequestException ex) when (ex.Failure is VaultFailure.Rejected or VaultFailure.NotFound)
            {
                throw new VaultRequestException(VaultFailure.Denied, ex.Status, "Vault refused the AppRole sign-in of this role.", ex);
            }
            if (!login.TryGetProperty("auth", out var auth) || !auth.TryGetProperty("client_token", out var clientToken) || clientToken.GetString() is not { Length: > 0 } value)
            {
                throw new VaultRequestException(VaultFailure.Rejected, null, "The AppRole login returned no token.");
            }

            var lease = auth.TryGetProperty("lease_duration", out var duration) && duration.TryGetInt64(out var seconds) && seconds > 0
                ? TimeSpan.FromSeconds(seconds)
                : TimeSpan.FromMinutes(5);
            _token = value;
            _tokenExpires = _time.GetUtcNow() + (lease > _renewMargin * 2 ? lease - _renewMargin : lease / 2);
            return value;
        }
        finally
        {
            _login.Release();
        }
    }

    private async Task<JsonElement> SendOnceAsync(HttpMethod method, string path, JsonObject? body, string? token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(ApiPrefix + path, UriKind.Relative));
        if (token is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Vault-Token", token);
        }

        if (_namespace is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Vault-Namespace", _namespace);
        }

        request.Headers.TryAddWithoutValidation("X-Vault-Request", "true");
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new VaultRequestException(VaultFailure.Unreachable, null, $"Vault at {_address.Host} cannot be reached ({ex.HttpRequestError}).", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new VaultRequestException(VaultFailure.Unreachable, null, $"Vault at {_address.Host} did not answer in time.", ex);
        }

        using (response)
        {
            var status = response.StatusCode;
            if (status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                throw new VaultRequestException(VaultFailure.Denied, status, "Vault refused access with this token or role.");
            }

            if (status == HttpStatusCode.NotFound)
            {
                throw new VaultRequestException(VaultFailure.NotFound, status, "Vault has nothing at this path.");
            }

            if ((int)status >= 500 || status == HttpStatusCode.TooManyRequests)
            {
                throw new VaultRequestException(VaultFailure.Unreachable, status, $"Vault is not available ({(int)status}).");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new VaultRequestException(VaultFailure.Rejected, status, $"Vault rejected the request ({(int)status}).");
            }

            var content = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (content.Length == 0)
            {
                return default;
            }

            try
            {
                using var document = JsonDocument.Parse(content);
                return document.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                throw new VaultRequestException(VaultFailure.Rejected, status, "Vault answered with something that is not JSON.", ex);
            }
            finally
            {
                Array.Clear(content);
            }
        }
    }

    private static bool Validate(X509Certificate? certificate, SslPolicyErrors errors, X509Certificate2Collection trusted)
    {
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        if (certificate is null || (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0 || (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0)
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

    private static string ProductVersion()
        => typeof(VaultHttpClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";
}
