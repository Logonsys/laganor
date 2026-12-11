using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Laganor.Core.Secrets.External;

namespace Laganor.Secrets.Azure;

public sealed class AzureKeyVaultSecretsProvider : ISecretSourceProvider
{
    public const string ProviderKind = "azure-key-vault";
    public const string VaultUrlSetting = "vaultUrl";
    public const string AuthSetting = "auth";
    public const string TenantIdSetting = "tenantId";
    public const string ClientIdSetting = "clientId";
    public const string ClientSecretSecret = "clientSecret";
    public const string ManagedIdentityAuth = "managed-identity";
    public const string WorkloadIdentityAuth = "workload-identity";
    public const string ClientSecretAuth = "client-secret";

    private readonly ConcurrentDictionary<string, CachedClient> _clients = new(StringComparer.Ordinal);
    private readonly Func<Uri, TokenCredential, SecretClient> _factory;

    public AzureKeyVaultSecretsProvider()
        : this(null)
    {
    }

    internal AzureKeyVaultSecretsProvider(Func<Uri, TokenCredential, SecretClient>? factory)
    {
        _factory = factory ?? ((vault, credential) => new SecretClient(vault, credential, new SecretClientOptions()));
    }

    internal Func<SecretSource, ISecretSourceCredentials, TokenCredential>? CredentialOverride { get; set; }

    public string Kind => ProviderKind;

    public SecretSourceDescription Description { get; } = new()
    {
        DisplayOrder = 20,
        PathHasVersion = true,
        Fields =
        [
            new SecretSourceField(VaultUrlSetting, SecretSourceFieldKind.Url) { Required = true },
            new SecretSourceField(AuthSetting, SecretSourceFieldKind.Choice)
            {
                Default = ManagedIdentityAuth,
                Choices = [ManagedIdentityAuth, WorkloadIdentityAuth, ClientSecretAuth],
            },
            new SecretSourceField(TenantIdSetting, SecretSourceFieldKind.Text) { Required = true, VisibleWhen = AuthSetting + "=" + WorkloadIdentityAuth + "|" + ClientSecretAuth },
            new SecretSourceField(ClientIdSetting, SecretSourceFieldKind.Text) { VisibleWhen = AuthSetting + "=" + ManagedIdentityAuth + "|" + WorkloadIdentityAuth + "|" + ClientSecretAuth },
            new SecretSourceField(ClientSecretSecret, SecretSourceFieldKind.Secret) { Required = true, VisibleWhen = AuthSetting + "=" + ClientSecretAuth },
        ],
    };

    public IReadOnlyList<SecretSourceDiagnostic> Validate(SecretSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var problems = new List<SecretSourceDiagnostic>();
        var url = source.GetString(VaultUrlSetting);
        if (SecretSourceAddresses.Check(url, VaultUrlSetting, required: true) is { } address)
        {
            problems.Add(address);
        }
        else if (SecretSourceAddresses.TryParse(url, out var parsed) && parsed.AbsolutePath.Trim('/').Length > 0)
        {
            problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SettingInvalid, VaultUrlSetting));
        }

        var auth = source.GetString(AuthSetting) ?? ManagedIdentityAuth;
        if (auth == ClientSecretAuth && source.GetString(ClientIdSetting) is null)
        {
            problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SettingRequired, ClientIdSetting));
        }

        foreach (var setting in new[] { TenantIdSetting, ClientIdSetting })
        {
            if (source.GetString(setting) is { } value && !Guid.TryParse(value, out _) && !(setting == TenantIdSetting && value.Contains('.', StringComparison.Ordinal)))
            {
                problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SettingInvalid, setting));
            }
        }

        return problems;
    }

    public SecretSourceDiagnostic? ValidatePath(string path)
    {
        var parts = path.Split('/');
        return parts.Length is 1 or 2 && parts.All(p => p.Length is > 0 and <= 127 && p.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            ? null
            : new SecretSourceDiagnostic(SecretSourceErrors.PathInvalid);
    }

    public async Task<FetchedSecret> FetchAsync(SecretSource source, string path, ISecretSourceCredentials credentials, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(credentials);
        var client = ClientFor(source, credentials);
        var cut = path.IndexOf('/', StringComparison.Ordinal);
        var name = cut < 0 ? path : path[..cut];
        var version = cut < 0 ? null : path[(cut + 1)..];
        try
        {
            var response = await client.GetSecretAsync(name, version, cancellationToken).ConfigureAwait(false);
            var secret = response.Value;
            if (secret.Properties.Enabled == false)
            {
                throw new SecretSourceException(SecretFetchFailure.NotFound, SecretSourceErrors.NotFound, "The Azure Key Vault secret is disabled.");
            }

            return new FetchedSecret(Encoding.UTF8.GetBytes(secret.Value ?? ""), secret.Properties.Version);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            throw new SecretSourceException(SecretFetchFailure.NotFound, SecretSourceErrors.NotFound, "Azure Key Vault has no such secret.", ex);
        }
        catch (RequestFailedException ex) when (ex.Status is 401 or 403)
        {
            throw new SecretSourceException(SecretFetchFailure.Denied, SecretSourceErrors.Denied, $"Azure Key Vault refused access ({ex.ErrorCode}).", ex);
        }
        catch (RequestFailedException ex) when (ex.Status is 0 or 429 or >= 500)
        {
            throw new SecretSourceException(SecretFetchFailure.Unreachable, SecretSourceErrors.Unreachable, $"Azure Key Vault is not available ({ex.Status}).", ex);
        }
        catch (RequestFailedException ex)
        {
            throw new SecretSourceException(SecretFetchFailure.Invalid, SecretSourceErrors.InvalidResponse, $"Azure Key Vault rejected the request ({ex.Status}, {ex.ErrorCode}).", ex);
        }
        catch (CredentialUnavailableException ex)
        {
            throw new SecretSourceException(SecretFetchFailure.Unreachable, SecretSourceErrors.Unreachable, "No Microsoft Entra ID credential is available on this host.", ex);
        }
        catch (AuthenticationFailedException ex)
        {
            throw new SecretSourceException(SecretFetchFailure.Denied, SecretSourceErrors.Denied, "Microsoft Entra ID refused the credentials of this source.", ex);
        }
    }

    private SecretClient ClientFor(SecretSource source, ISecretSourceCredentials credentials)
    {
        if (!SecretSourceAddresses.TryParse(source.GetString(VaultUrlSetting), out var vault) || !SecretSourceAddresses.IsSecure(vault))
        {
            throw new SecretSourceException(SecretFetchFailure.Invalid, SecretSourceErrors.InsecureAddress, "The vault address must use https.");
        }

        var auth = source.GetString(AuthSetting) ?? ManagedIdentityAuth;
        var tenant = source.GetString(TenantIdSetting);
        var clientId = source.GetString(ClientIdSetting);
        var secret = auth == ClientSecretAuth ? credentials.GetString(ClientSecretSecret) : null;
        if (auth == ClientSecretAuth && (tenant is null || clientId is null || string.IsNullOrEmpty(secret)))
        {
            throw new SecretSourceException(SecretFetchFailure.Denied, SecretSourceErrors.Denied, "The client secret credentials of this source are not complete.");
        }

        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', vault.AbsoluteUri, auth, tenant, clientId, secret))));
        if (_clients.TryGetValue(source.Id, out var cached) && cached.Fingerprint == fingerprint)
        {
            return cached.Client;
        }

        var authority = AzureKeyVaultAuthority.For(vault);
        TokenCredential credential = CredentialOverride is { } overridden
            ? overridden(source, credentials)
            : auth switch
            {
                WorkloadIdentityAuth => new WorkloadIdentityCredential(new WorkloadIdentityCredentialOptions { TenantId = tenant, ClientId = clientId, AuthorityHost = authority }),
                ClientSecretAuth => new ClientSecretCredential(tenant, clientId, secret, new ClientSecretCredentialOptions { AuthorityHost = authority }),
                _ => new ManagedIdentityCredential(new ManagedIdentityCredentialOptions(
                    clientId is null ? ManagedIdentityId.SystemAssigned : ManagedIdentityId.FromUserAssignedClientId(clientId))),
            };
        var client = _factory(vault, credential);
        _clients[source.Id] = new CachedClient(fingerprint, client);
        return client;
    }

    private sealed record CachedClient(string Fingerprint, SecretClient Client);
}
