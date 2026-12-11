using System.Security.Cryptography;
using Amazon;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using Amazon.Runtime;
using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Microsoft.Extensions.Options;

namespace Laganor.Secrets.Aws;

public sealed class AwsKmsOptions
{
    public const string SectionName = "Secrets:AwsKms";

    public string? KeyId { get; set; }

    public string? Region { get; set; }

    public string? ServiceUrl { get; set; }
}

public sealed class AwsKmsVaultKeyProtector : WrappedVaultKeyProtector
{
    public const string ContextKey = "laganor";
    public const string ContextValue = "vault-key";

    private readonly AwsKmsOptions _options;
    private readonly Lazy<IAmazonKeyManagementService> _client;

    public AwsKmsVaultKeyProtector(
        AppPaths paths,
        IDataDirectoryHardening hardening,
        TimeProvider time,
        IOptions<SecretVaultOptions> vault,
        IOptions<AwsKmsOptions> options)
        : this(paths, hardening, time, vault, options, null)
    {
    }

    internal AwsKmsVaultKeyProtector(
        AppPaths paths,
        IDataDirectoryHardening hardening,
        TimeProvider time,
        IOptions<SecretVaultOptions> vault,
        IOptions<AwsKmsOptions> options,
        IAmazonKeyManagementService? client)
        : base(paths, hardening, time, (vault ?? throw new ArgumentNullException(nameof(vault))).Value.KeyCacheDuration)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _client = new Lazy<IAmazonKeyManagementService>(() => client ?? CreateClient(_options));
    }

    public override string Id => VaultProtectorIds.AwsKms;

    public override bool IsAvailable => !string.IsNullOrWhiteSpace(_options.KeyId);

    public override string KeyReference => _options.KeyId?.Trim() ?? "";

    protected override byte[] Wrap(ReadOnlySpan<byte> key)
    {
        var copy = key.ToArray();
        try
        {
            using var plaintext = new MemoryStream(copy, writable: false);
            var response = Run(() => _client.Value.EncryptAsync(new EncryptRequest
            {
                KeyId = KeyReference,
                Plaintext = plaintext,
                EncryptionContext = Context(),
            }));
            return response.CiphertextBlob.ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
        }
    }

    protected override byte[] Unwrap(byte[] blob, string keyReference)
    {
        using var ciphertext = new MemoryStream(blob, writable: false);
        var response = Run(() => _client.Value.DecryptAsync(new DecryptRequest
        {
            KeyId = keyReference,
            CiphertextBlob = ciphertext,
            EncryptionContext = Context(),
        }));
        using var plain = response.Plaintext;
        var bytes = plain.ToArray();
        if (plain.TryGetBuffer(out var buffer))
        {
            CryptographicOperations.ZeroMemory(buffer.AsSpan());
        }

        return bytes;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _client.IsValueCreated)
        {
            _client.Value.Dispose();
        }

        base.Dispose(disposing);
    }

    internal static AmazonKeyManagementServiceConfig ConfigFor(AwsKmsOptions options)
    {
        var config = new AmazonKeyManagementServiceConfig();
        if (!string.IsNullOrWhiteSpace(options.ServiceUrl))
        {
            config.ServiceURL = options.ServiceUrl.Trim();
            if (!string.IsNullOrWhiteSpace(options.Region))
            {
                config.AuthenticationRegion = options.Region.Trim();
            }
        }
        else if (!string.IsNullOrWhiteSpace(options.Region))
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(options.Region.Trim());
        }

        return config;
    }

    private static AmazonKeyManagementServiceClient CreateClient(AwsKmsOptions options) => new(ConfigFor(options));

    private static Dictionary<string, string> Context() => new(StringComparer.Ordinal) { [ContextKey] = ContextValue };

    private TResponse Run<TResponse>(Func<Task<TResponse>> call)
    {
        try
        {
            return Task.Run(call).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is InvalidCiphertextException or IncorrectKeyException)
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyUnwrapFailed,
                $"AWS KMS refused to unwrap the vault key with '{KeyReference}'; the wrapped key was altered or belongs to another key.",
                ex);
        }
        catch (AmazonServiceException ex)
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyUnavailable,
                $"AWS KMS refused the request for '{KeyReference}' ({ex.ErrorCode}).",
                ex);
        }
        catch (Exception ex) when (ex is AmazonClientException or HttpRequestException or IOException)
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyUnavailable,
                $"AWS KMS cannot be reached or no AWS credentials are available ({ex.GetType().Name}).",
                ex);
        }
    }
}
