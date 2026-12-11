using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;
using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Microsoft.Extensions.Options;

namespace Laganor.Secrets.Azure;

public sealed class AzureKeyVaultOptions
{
    public const string SectionName = "Secrets:AzureKeyVault";
    public const string DefaultAlgorithm = "RSA-OAEP-256";

    public string? KeyId { get; set; }

    public string? Algorithm { get; set; }
}

public sealed class AzureKeyVaultVaultKeyProtector : WrappedVaultKeyProtector
{
    private readonly AzureKeyVaultOptions _options;
    private readonly Func<Uri, CryptographyClient> _clients;
    private readonly Func<Uri, KeyClient> _keys;

    public AzureKeyVaultVaultKeyProtector(
        AppPaths paths,
        IDataDirectoryHardening hardening,
        TimeProvider time,
        IOptions<SecretVaultOptions> vault,
        IOptions<AzureKeyVaultOptions> options)
        : this(paths, hardening, time, vault, options, null, null, null)
    {
    }

    internal AzureKeyVaultVaultKeyProtector(
        AppPaths paths,
        IDataDirectoryHardening hardening,
        TimeProvider time,
        IOptions<SecretVaultOptions> vault,
        IOptions<AzureKeyVaultOptions> options,
        TokenCredential? credential,
        Func<CryptographyClientOptions>? cryptographyOptions,
        Func<KeyClientOptions>? keyOptions)
        : base(paths, hardening, time, (vault ?? throw new ArgumentNullException(nameof(vault))).Value.KeyCacheDuration)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        var shared = new Lazy<TokenCredential>(() => credential ?? new DefaultAzureCredential(new DefaultAzureCredentialOptions
        {
            AuthorityHost = AzureKeyVaultAuthority.For(KeyUri() ?? new Uri("https:" + "/" + "/vault.azure.net")),
        }));
        _clients = key => new CryptographyClient(key, shared.Value, cryptographyOptions?.Invoke() ?? new CryptographyClientOptions());
        _keys = vaultUri => new KeyClient(vaultUri, shared.Value, keyOptions?.Invoke() ?? new KeyClientOptions());
    }

    public override string Id => VaultProtectorIds.AzureKeyVault;

    public override bool IsAvailable => KeyUri() is not null;

    public override string KeyReference => KeyUri()?.AbsoluteUri ?? "";

    private KeyWrapAlgorithm Algorithm => new(string.IsNullOrWhiteSpace(_options.Algorithm) ? AzureKeyVaultOptions.DefaultAlgorithm : _options.Algorithm.Trim());

    protected override byte[] Wrap(ReadOnlySpan<byte> key)
    {
        var uri = KeyUri() ?? throw new SecretVaultException(SecretVaultErrors.KeyUnavailable, "Secrets:AzureKeyVault:KeyId is not an https key identifier.");
        var plain = key.ToArray();
        try
        {
            var versioned = Versioned(uri);
            var result = Run(() => _clients(versioned).WrapKeyAsync(Algorithm, plain, CancellationToken.None));
            return Envelope.Pack(result.KeyId, result.Algorithm.ToString(), result.EncryptedKey);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain);
        }
    }

    protected override byte[] Unwrap(byte[] blob, string keyReference)
    {
        var (keyId, algorithm, encrypted) = Envelope.Unpack(blob);
        var result = Run(() => _clients(new Uri(keyId)).UnwrapKeyAsync(new KeyWrapAlgorithm(algorithm), encrypted, CancellationToken.None));
        return result.Key;
    }

    private Uri Versioned(Uri key)
    {
        var segments = key.AbsolutePath.Trim('/').Split('/');
        if (segments.Length >= 3)
        {
            return key;
        }

        var vaultUri = new Uri(key.GetLeftPart(UriPartial.Authority));
        var current = Run(async () => (await _keys(vaultUri).GetKeyAsync(segments[1], cancellationToken: CancellationToken.None).ConfigureAwait(false)).Value);
        return current.Id;
    }

    private Uri? KeyUri()
        => Uri.TryCreate(_options.KeyId?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.AbsolutePath.StartsWith("/keys/", StringComparison.Ordinal)
            ? uri
            : null;

    private static TResult Run<TResult>(Func<Task<TResult>> call)
    {
        try
        {
            return Task.Run(call).GetAwaiter().GetResult();
        }
        catch (RequestFailedException ex) when (ex.Status is 400)
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyUnwrapFailed,
                $"Azure Key Vault refused the wrapped vault key ({ex.ErrorCode}); it was altered or belongs to another key.",
                ex);
        }
        catch (RequestFailedException ex)
        {
            throw new SecretVaultException(SecretVaultErrors.KeyUnavailable, $"Azure Key Vault refused the request ({ex.Status}, {ex.ErrorCode}).", ex);
        }
        catch (AuthenticationFailedException ex)
        {
            throw new SecretVaultException(SecretVaultErrors.KeyUnavailable, "No Microsoft Entra ID credential is available for Azure Key Vault.", ex);
        }
    }

    internal static class Envelope
    {
        public static byte[] Pack(string keyId, string algorithm, byte[] encrypted)
        {
            var keyBytes = System.Text.Encoding.UTF8.GetBytes(keyId);
            var algorithmBytes = System.Text.Encoding.ASCII.GetBytes(algorithm);
            var content = new byte[2 + keyBytes.Length + 1 + algorithmBytes.Length + encrypted.Length];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(content, (ushort)keyBytes.Length);
            keyBytes.CopyTo(content, 2);
            content[2 + keyBytes.Length] = (byte)algorithmBytes.Length;
            algorithmBytes.CopyTo(content, 3 + keyBytes.Length);
            encrypted.CopyTo(content, 3 + keyBytes.Length + algorithmBytes.Length);
            return content;
        }

        public static (string KeyId, string Algorithm, byte[] Encrypted) Unpack(byte[] content)
        {
            if (content.Length < 4)
            {
                throw new SecretVaultException(SecretVaultErrors.KeyMalformed, "The Azure Key Vault envelope of the vault key is truncated.");
            }

            var keyLength = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(content);
            if (content.Length < 3 + keyLength)
            {
                throw new SecretVaultException(SecretVaultErrors.KeyMalformed, "The Azure Key Vault envelope of the vault key is truncated.");
            }

            var algorithmLength = content[2 + keyLength];
            var encryptedOffset = 3 + keyLength + algorithmLength;
            if (content.Length <= encryptedOffset)
            {
                throw new SecretVaultException(SecretVaultErrors.KeyMalformed, "The Azure Key Vault envelope of the vault key is truncated.");
            }

            return (
                System.Text.Encoding.UTF8.GetString(content, 2, keyLength),
                System.Text.Encoding.ASCII.GetString(content, 3 + keyLength, algorithmLength),
                content[encryptedOffset..]);
        }
    }
}

public static class AzureKeyVaultAuthority
{
    public static Uri For(Uri vault)
    {
        ArgumentNullException.ThrowIfNull(vault);
        if (vault.Host.EndsWith(".vault.azure.cn", StringComparison.OrdinalIgnoreCase))
        {
            return AzureAuthorityHosts.AzureChina;
        }

        return vault.Host.EndsWith(".vault.usgovcloudapi.net", StringComparison.OrdinalIgnoreCase)
            ? AzureAuthorityHosts.AzureGovernment
            : AzureAuthorityHosts.AzurePublicCloud;
    }
}
