using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Laganor.Core.Secrets.External;

namespace Laganor.Secrets.HashiCorp;

public sealed class HashiCorpKvProvider : ISecretSourceProvider, IDisposable
{
    public const string ProviderKind = "hashicorp-vault";
    public const string AddressSetting = "address";
    public const string NamespaceSetting = "namespace";
    public const string MountSetting = "mount";
    public const string KvVersionSetting = "kvVersion";
    public const string AuthSetting = "auth";
    public const string AuthMountSetting = "authMount";
    public const string RoleIdSetting = "roleId";
    public const string CaCertificateSetting = "caCertificate";
    public const string TokenSecret = "token";
    public const string SecretIdSecret = "secretId";
    public const string TokenAuth = "token";
    public const string AppRoleAuth = "approle";
    public const string DefaultMount = "secret";
    public const string DefaultAuthMount = "approle";
    public const string KvVersion2 = "2";
    public const string KvVersion1 = "1";

    private readonly ConcurrentDictionary<string, CachedClient> _clients = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    public HashiCorpKvProvider(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    public string Kind => ProviderKind;

    public SecretSourceDescription Description { get; } = new()
    {
        DisplayOrder = 30,
        FieldRequired = true,
        Fields =
        [
            new SecretSourceField(AddressSetting, SecretSourceFieldKind.Url) { Required = true },
            new SecretSourceField(MountSetting, SecretSourceFieldKind.Text) { Default = DefaultMount },
            new SecretSourceField(KvVersionSetting, SecretSourceFieldKind.Choice) { Default = KvVersion2, Choices = [KvVersion2, KvVersion1] },
            new SecretSourceField(AuthSetting, SecretSourceFieldKind.Choice) { Default = TokenAuth, Choices = [TokenAuth, AppRoleAuth] },
            new SecretSourceField(TokenSecret, SecretSourceFieldKind.Secret) { Required = true, VisibleWhen = AuthSetting + "=" + TokenAuth },
            new SecretSourceField(RoleIdSetting, SecretSourceFieldKind.Text) { Required = true, VisibleWhen = AuthSetting + "=" + AppRoleAuth },
            new SecretSourceField(SecretIdSecret, SecretSourceFieldKind.Secret) { Required = true, VisibleWhen = AuthSetting + "=" + AppRoleAuth },
            new SecretSourceField(AuthMountSetting, SecretSourceFieldKind.Text) { Default = DefaultAuthMount, Advanced = true, VisibleWhen = AuthSetting + "=" + AppRoleAuth },
            new SecretSourceField(NamespaceSetting, SecretSourceFieldKind.Text) { Advanced = true },
            new SecretSourceField(CaCertificateSetting, SecretSourceFieldKind.Certificate) { Advanced = true },
        ],
    };

    public IReadOnlyList<SecretSourceDiagnostic> Validate(SecretSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var problems = new List<SecretSourceDiagnostic>();
        if (SecretSourceAddresses.Check(source.GetString(AddressSetting), AddressSetting, required: true) is { } address)
        {
            problems.Add(address);
        }

        foreach (var setting in new[] { MountSetting, AuthMountSetting, NamespaceSetting })
        {
            if (source.GetString(setting) is { } value && (value.Length > 256 || value.Any(c => char.IsControl(c) || c == '?' || c == '#')))
            {
                problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SettingInvalid, setting));
            }
        }

        if (source.GetString(CaCertificateSetting) is { } pem && !LooksLikeCertificate(pem))
        {
            problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SettingInvalid, CaCertificateSetting));
        }

        return problems;
    }

    public SecretSourceDiagnostic? ValidatePath(string path)
        => path.Split('/').Any(segment => segment is "." or "..") || path.Contains('?', StringComparison.Ordinal) || path.Contains('#', StringComparison.Ordinal)
            ? new SecretSourceDiagnostic(SecretSourceErrors.PathInvalid)
            : null;

    public async Task<FetchedSecret> FetchAsync(SecretSource source, string path, ISecretSourceCredentials credentials, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(credentials);
        var client = ClientFor(source, credentials);
        var mount = VaultHttpClient.Encode(Setting(source, MountSetting) ?? DefaultMount);
        var version2 = (Setting(source, KvVersionSetting) ?? KvVersion2) == KvVersion2;
        var route = version2 ? mount + "/data/" + VaultHttpClient.Encode(path) : mount + "/" + VaultHttpClient.Encode(path);
        JsonElement response;
        try
        {
            response = await client.SendAsync(HttpMethod.Get, route, null, cancellationToken).ConfigureAwait(false);
        }
        catch (VaultRequestException ex)
        {
            throw Translate(ex);
        }

        if (!response.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            throw new SecretSourceException(SecretFetchFailure.Invalid, SecretSourceErrors.InvalidResponse, "Vault returned no data for this secret.");
        }

        string? version = null;
        if (version2)
        {
            if (data.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object
                && metadata.TryGetProperty("version", out var number) && number.TryGetInt64(out var value))
            {
                version = value.ToString(CultureInfo.InvariantCulture);
            }

            if (!data.TryGetProperty("data", out data) || data.ValueKind != JsonValueKind.Object)
            {
                throw new SecretSourceException(SecretFetchFailure.NotFound, SecretSourceErrors.NotFound, "The secret version in Vault is deleted or destroyed.");
            }
        }

        return new FetchedSecret(Encoding.UTF8.GetBytes(data.GetRawText()), version);
    }

    public void Dispose()
    {
        foreach (var cached in _clients.Values)
        {
            cached.Client.Dispose();
        }

        _clients.Clear();
    }

    internal static SecretSourceException Translate(VaultRequestException ex) => ex.Failure switch
    {
        VaultFailure.Denied => new SecretSourceException(SecretFetchFailure.Denied, SecretSourceErrors.Denied, ex.Message, ex),
        VaultFailure.NotFound => new SecretSourceException(SecretFetchFailure.NotFound, SecretSourceErrors.NotFound, ex.Message, ex),
        VaultFailure.Unreachable => new SecretSourceException(SecretFetchFailure.Unreachable, SecretSourceErrors.Unreachable, ex.Message, ex),
        _ => new SecretSourceException(SecretFetchFailure.Invalid, SecretSourceErrors.InvalidResponse, ex.Message, ex),
    };

    private VaultHttpClient ClientFor(SecretSource source, ISecretSourceCredentials credentials)
    {
        if (!SecretSourceAddresses.TryParse(source.GetString(AddressSetting), out var address) || !SecretSourceAddresses.IsSecure(address))
        {
            throw new SecretSourceException(SecretFetchFailure.Invalid, SecretSourceErrors.InsecureAddress, "The Vault address must use https (http only on this machine).");
        }

        var auth = Setting(source, AuthSetting) ?? TokenAuth;
        VaultAuth credential;
        if (auth == AppRoleAuth)
        {
            var roleId = source.GetString(RoleIdSetting);
            var secretId = credentials.GetString(SecretIdSecret);
            if (roleId is null || string.IsNullOrEmpty(secretId))
            {
                throw new SecretSourceException(SecretFetchFailure.Denied, SecretSourceErrors.Denied, "The AppRole credentials of this source are not set.");
            }

            credential = new VaultAuth.AppRole(Setting(source, AuthMountSetting) ?? DefaultAuthMount, roleId, secretId);
        }
        else
        {
            var token = credentials.GetString(TokenSecret);
            if (string.IsNullOrEmpty(token))
            {
                throw new SecretSourceException(SecretFetchFailure.Denied, SecretSourceErrors.Denied, "The Vault token of this source is not set.");
            }

            credential = new VaultAuth.Token(token);
        }

        var ns = source.GetString(NamespaceSetting);
        var ca = source.GetString(CaCertificateSetting);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', address.AbsoluteUri, ns, ca, credential.Fingerprint))));
        if (_clients.TryGetValue(source.Id, out var cached) && cached.Fingerprint == fingerprint)
        {
            return cached.Client;
        }

        VaultHttpClient client;
        try
        {
            client = new VaultHttpClient(address, ns, ca, credential, _time);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            throw new SecretSourceException(SecretFetchFailure.Invalid, SecretSourceErrors.SettingInvalid, "The CA certificate of this source cannot be read.", ex);
        }

        _clients[source.Id] = new CachedClient(fingerprint, client);
        cached?.Client.Dispose();
        return client;
    }

    private string? Setting(SecretSource source, string name) => SecretSourceProviderRegistry.Setting(this, source, name);

    private static bool LooksLikeCertificate(string pem)
        => pem.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal) && pem.Length <= 64 * 1024;

    private sealed record CachedClient(string Fingerprint, VaultHttpClient Client);
}
