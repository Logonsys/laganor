using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Google.Apis.Auth.OAuth2;
using Google.Cloud.SecretManager.V1;
using Grpc.Core;
using Laganor.Core.Secrets.External;

namespace Laganor.Secrets.Google;

public sealed class GoogleSecretManagerProvider : ISecretSourceProvider
{
    public const string ProviderKind = "google-secret-manager";
    public const string ProjectSetting = "project";
    public const string AuthSetting = "auth";
    public const string CredentialsSecret = "serviceAccountKey";
    public const string AmbientAuth = "ambient";
    public const string ServiceAccountAuth = "service-account";
    public const string LatestVersion = "latest";

    private readonly ConcurrentDictionary<string, CachedClient> _clients = new(StringComparer.Ordinal);

    public string Kind => ProviderKind;

    public SecretSourceDescription Description { get; } = new()
    {
        DisplayOrder = 40,
        PathHasVersion = true,
        Fields =
        [
            new SecretSourceField(ProjectSetting, SecretSourceFieldKind.Text) { Required = true },
            new SecretSourceField(AuthSetting, SecretSourceFieldKind.Choice) { Default = AmbientAuth, Choices = [AmbientAuth, ServiceAccountAuth] },
            new SecretSourceField(CredentialsSecret, SecretSourceFieldKind.SecretText) { Required = true, VisibleWhen = AuthSetting + "=" + ServiceAccountAuth },
        ],
    };

    public IReadOnlyList<SecretSourceDiagnostic> Validate(SecretSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.GetString(ProjectSetting) is { } project && (project.Length > 63 || !project.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '.' or ':'))
            ? [new SecretSourceDiagnostic(SecretSourceErrors.SettingInvalid, ProjectSetting)]
            : [];
    }

    public SecretSourceDiagnostic? ValidatePath(string path)
    {
        var parts = path.Split('/');
        return parts.Length is 1 or 2 && parts.All(p => p.Length is > 0 and <= 255 && p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            ? null
            : new SecretSourceDiagnostic(SecretSourceErrors.PathInvalid);
    }

    public async Task<FetchedSecret> FetchAsync(SecretSource source, string path, ISecretSourceCredentials credentials, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(credentials);
        var project = source.GetString(ProjectSetting)
            ?? throw new SecretSourceException(SecretFetchFailure.Invalid, SecretSourceErrors.SettingRequired, "The Google Cloud project of this source is not set.");
        var cut = path.IndexOf('/', StringComparison.Ordinal);
        var name = new SecretVersionName(project, cut < 0 ? path : path[..cut], cut < 0 ? LatestVersion : path[(cut + 1)..]);
        var client = await ClientForAsync(source, credentials, cancellationToken).ConfigureAwait(false);
        try
        {
            var response = await client.AccessSecretVersionAsync(name, cancellationToken).ConfigureAwait(false);
            var version = SecretVersionName.TryParse(response.Name, out var parsed) ? parsed.SecretVersionId : null;
            return new FetchedSecret(response.Payload.Data.ToByteArray(), version);
        }
        catch (RpcException ex) when (ex.StatusCode is StatusCode.NotFound or StatusCode.FailedPrecondition)
        {
            throw new SecretSourceException(SecretFetchFailure.NotFound, SecretSourceErrors.NotFound, "Google Secret Manager has no enabled version of this secret.", ex);
        }
        catch (RpcException ex) when (ex.StatusCode is StatusCode.PermissionDenied or StatusCode.Unauthenticated)
        {
            throw new SecretSourceException(SecretFetchFailure.Denied, SecretSourceErrors.Denied, $"Google Secret Manager refused access ({ex.StatusCode}).", ex);
        }
        catch (RpcException ex) when (ex.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded or StatusCode.ResourceExhausted or StatusCode.Internal)
        {
            throw new SecretSourceException(SecretFetchFailure.Unreachable, SecretSourceErrors.Unreachable, $"Google Secret Manager is not available ({ex.StatusCode}).", ex);
        }
        catch (RpcException ex)
        {
            throw new SecretSourceException(SecretFetchFailure.Invalid, SecretSourceErrors.InvalidResponse, $"Google Secret Manager rejected the request ({ex.StatusCode}).", ex);
        }
    }

    private async Task<SecretManagerServiceClient> ClientForAsync(SecretSource source, ISecretSourceCredentials credentials, CancellationToken cancellationToken)
    {
        var auth = source.GetString(AuthSetting) ?? AmbientAuth;
        var json = auth == ServiceAccountAuth ? credentials.GetString(CredentialsSecret) : null;
        if (auth == ServiceAccountAuth && string.IsNullOrEmpty(json))
        {
            throw new SecretSourceException(SecretFetchFailure.Denied, SecretSourceErrors.Denied, "The service account key of this source is not set.");
        }

        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', auth, json))));
        if (_clients.TryGetValue(source.Id, out var cached) && cached.Fingerprint == fingerprint)
        {
            return cached.Client;
        }

        var builder = new SecretManagerServiceClientBuilder();
        try
        {
            if (json is not null)
            {
                builder.GoogleCredential = CredentialFactory.FromJson<ServiceAccountCredential>(json).ToGoogleCredential();
            }

            var client = await builder.BuildAsync(cancellationToken).ConfigureAwait(false);
            _clients[source.Id] = new CachedClient(fingerprint, client);
            return client;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or Newtonsoft.Json.JsonException)
        {
            throw new SecretSourceException(
                json is null ? SecretFetchFailure.Unreachable : SecretFetchFailure.Invalid,
                json is null ? SecretSourceErrors.Unreachable : SecretSourceErrors.SettingInvalid,
                json is null ? "No Google Cloud credentials are available on this host." : "The service account key of this source cannot be read.",
                ex);
        }
    }

    private sealed record CachedClient(string Fingerprint, SecretManagerServiceClient Client);
}
