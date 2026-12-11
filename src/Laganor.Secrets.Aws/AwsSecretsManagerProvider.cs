using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Amazon;
using Amazon.Runtime;
using Amazon.Runtime.Credentials;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Laganor.Core.Secrets.External;

namespace Laganor.Secrets.Aws;

public sealed class AwsSecretsManagerProvider : ISecretSourceProvider, IDisposable
{
    public const string ProviderKind = "aws-secrets-manager";
    public const string RegionSetting = "region";
    public const string EndpointSetting = "endpoint";
    public const string AuthSetting = "auth";
    public const string AccessKeyIdSetting = "accessKeyId";
    public const string SecretAccessKeySecret = "secretAccessKey";
    public const string RoleArnSetting = "roleArn";
    public const string AmbientAuth = "ambient";
    public const string KeysAuth = "keys";

    private readonly ConcurrentDictionary<string, CachedClient> _clients = new(StringComparer.Ordinal);
    private readonly Func<AmazonSecretsManagerConfig, AWSCredentials?, IAmazonSecretsManager> _factory;

    public AwsSecretsManagerProvider()
        : this(null)
    {
    }

    internal AwsSecretsManagerProvider(Func<AmazonSecretsManagerConfig, AWSCredentials?, IAmazonSecretsManager>? factory)
    {
        _factory = factory ?? ((config, credentials) => credentials is null ? new AmazonSecretsManagerClient(config) : new AmazonSecretsManagerClient(credentials, config));
    }

    public string Kind => ProviderKind;

    public SecretSourceDescription Description { get; } = new()
    {
        DisplayOrder = 10,
        Fields =
        [
            new SecretSourceField(RegionSetting, SecretSourceFieldKind.Text) { Required = true },
            new SecretSourceField(AuthSetting, SecretSourceFieldKind.Choice) { Default = AmbientAuth, Choices = [AmbientAuth, KeysAuth] },
            new SecretSourceField(AccessKeyIdSetting, SecretSourceFieldKind.Text) { Required = true, VisibleWhen = AuthSetting + "=" + KeysAuth },
            new SecretSourceField(SecretAccessKeySecret, SecretSourceFieldKind.Secret) { Required = true, VisibleWhen = AuthSetting + "=" + KeysAuth },
            new SecretSourceField(RoleArnSetting, SecretSourceFieldKind.Text) { Advanced = true },
            new SecretSourceField(EndpointSetting, SecretSourceFieldKind.Url) { Advanced = true },
        ],
    };

    public IReadOnlyList<SecretSourceDiagnostic> Validate(SecretSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var problems = new List<SecretSourceDiagnostic>();
        if (source.GetString(RegionSetting) is { } region && (region.Length > 32 || !region.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')))
        {
            problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SettingInvalid, RegionSetting));
        }

        if (SecretSourceAddresses.Check(source.GetString(EndpointSetting), EndpointSetting, required: false) is { } endpoint)
        {
            problems.Add(endpoint);
        }

        if (source.GetString(RoleArnSetting) is { } role && !role.StartsWith("arn:", StringComparison.Ordinal))
        {
            problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SettingInvalid, RoleArnSetting));
        }

        return problems;
    }

    public SecretSourceDiagnostic? ValidatePath(string path)
        => path.Length > 2048 ? new SecretSourceDiagnostic(SecretSourceErrors.PathInvalid) : null;

    public async Task<FetchedSecret> FetchAsync(SecretSource source, string path, ISecretSourceCredentials credentials, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(credentials);
        var client = ClientFor(source, credentials);
        GetSecretValueResponse response;
        try
        {
            response = await client.GetSecretValueAsync(new GetSecretValueRequest { SecretId = path }, cancellationToken).ConfigureAwait(false);
        }
        catch (ResourceNotFoundException ex)
        {
            throw new SecretSourceException(SecretFetchFailure.NotFound, SecretSourceErrors.NotFound, "AWS Secrets Manager has no such secret.", ex);
        }
        catch (DecryptionFailureException ex)
        {
            throw new SecretSourceException(SecretFetchFailure.Denied, SecretSourceErrors.Denied, "AWS Secrets Manager could not decrypt the secret with its KMS key.", ex);
        }
        catch (AmazonServiceException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized
                                                 || ex.ErrorCode is "AccessDeniedException" or "UnrecognizedClientException" or "InvalidSignatureException" or "ExpiredTokenException")
        {
            throw new SecretSourceException(SecretFetchFailure.Denied, SecretSourceErrors.Denied, $"AWS Secrets Manager refused access ({ex.ErrorCode}).", ex);
        }
        catch (AmazonServiceException ex) when ((int)ex.StatusCode >= 500 || ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new SecretSourceException(SecretFetchFailure.Unreachable, SecretSourceErrors.Unreachable, $"AWS Secrets Manager is not available ({ex.ErrorCode}).", ex);
        }
        catch (AmazonServiceException ex)
        {
            throw new SecretSourceException(SecretFetchFailure.Invalid, SecretSourceErrors.InvalidResponse, $"AWS Secrets Manager rejected the request ({ex.ErrorCode}).", ex);
        }
        catch (Exception ex) when (ex is AmazonClientException or HttpRequestException or IOException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new SecretSourceException(SecretFetchFailure.Unreachable, SecretSourceErrors.Unreachable, "AWS Secrets Manager cannot be reached or no AWS credentials are available.", ex);
        }

        if (response.SecretString is { } text)
        {
            return new FetchedSecret(Encoding.UTF8.GetBytes(text), response.VersionId);
        }

        if (response.SecretBinary is { } binary)
        {
            try
            {
                return new FetchedSecret(binary.ToArray(), response.VersionId);
            }
            finally
            {
                if (binary.TryGetBuffer(out var buffer))
                {
                    CryptographicOperations.ZeroMemory(buffer.AsSpan());
                }

                await binary.DisposeAsync().ConfigureAwait(false);
            }
        }

        throw new SecretSourceException(SecretFetchFailure.NotFound, SecretSourceErrors.NotFound, "The AWS secret has no value.");
    }

    public void Dispose()
    {
        foreach (var cached in _clients.Values)
        {
            cached.Client.Dispose();
        }

        _clients.Clear();
    }

    private IAmazonSecretsManager ClientFor(SecretSource source, ISecretSourceCredentials credentials)
    {
        var auth = source.GetString(AuthSetting) ?? AmbientAuth;
        var accessKeyId = auth == KeysAuth ? source.GetString(AccessKeyIdSetting) : null;
        var secretAccessKey = auth == KeysAuth ? credentials.GetString(SecretAccessKeySecret) : null;
        if (auth == KeysAuth && (accessKeyId is null || string.IsNullOrEmpty(secretAccessKey)))
        {
            throw new SecretSourceException(SecretFetchFailure.Denied, SecretSourceErrors.Denied, "The AWS access key of this source is not set.");
        }

        var region = source.GetString(RegionSetting);
        var endpoint = source.GetString(EndpointSetting);
        var role = source.GetString(RoleArnSetting);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', auth, accessKeyId, secretAccessKey, region, endpoint, role))));
        if (_clients.TryGetValue(source.Id, out var cached) && cached.Fingerprint == fingerprint)
        {
            return cached.Client;
        }

        var config = new AmazonSecretsManagerConfig();
        if (endpoint is not null)
        {
            config.ServiceURL = endpoint;
            if (region is not null)
            {
                config.AuthenticationRegion = region;
            }
        }
        else if (region is not null)
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(region);
        }

        AWSCredentials? baseCredentials = auth == KeysAuth ? new BasicAWSCredentials(accessKeyId, secretAccessKey) : null;
        AWSCredentials? effective = baseCredentials;
        if (role is not null)
        {
            effective = new AssumeRoleAWSCredentials(
                baseCredentials ?? DefaultAWSCredentialsIdentityResolver.GetCredentials(),
                role,
                "laganor-" + source.Id,
                new AssumeRoleAWSCredentialsOptions());
        }

        var client = _factory(config, effective);
        _clients[source.Id] = new CachedClient(fingerprint, client);
        if (cached is not null)
        {
            cached.Client.Dispose();
        }

        return client;
    }

    private sealed record CachedClient(string Fingerprint, IAmazonSecretsManager Client);
}
