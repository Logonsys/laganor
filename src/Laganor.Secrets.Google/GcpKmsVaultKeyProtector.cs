using Google.Cloud.Kms.V1;
using Google.Protobuf;
using Grpc.Core;
using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Microsoft.Extensions.Options;

namespace Laganor.Secrets.Google;

public sealed class GcpKmsOptions
{
    public const string SectionName = "Secrets:GcpKms";

    public string? KeyName { get; set; }
}

public sealed class GcpKmsVaultKeyProtector : WrappedVaultKeyProtector
{
    private static readonly ByteString _associatedData = ByteString.CopyFromUtf8("Laganor vault key v1");

    private readonly GcpKmsOptions _options;
    private readonly Lazy<KeyManagementServiceClient> _client;

    public GcpKmsVaultKeyProtector(
        AppPaths paths,
        IDataDirectoryHardening hardening,
        TimeProvider time,
        IOptions<SecretVaultOptions> vault,
        IOptions<GcpKmsOptions> options)
        : this(paths, hardening, time, vault, options, null)
    {
    }

    internal GcpKmsVaultKeyProtector(
        AppPaths paths,
        IDataDirectoryHardening hardening,
        TimeProvider time,
        IOptions<SecretVaultOptions> vault,
        IOptions<GcpKmsOptions> options,
        KeyManagementServiceClient? client)
        : base(paths, hardening, time, (vault ?? throw new ArgumentNullException(nameof(vault))).Value.KeyCacheDuration)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _client = new Lazy<KeyManagementServiceClient>(() => client ?? KeyManagementServiceClient.Create());
    }

    public override string Id => VaultProtectorIds.GcpKms;

    public override bool IsAvailable => CryptoKeyName.TryParse(_options.KeyName?.Trim() ?? "", out _);

    public override string KeyReference => _options.KeyName?.Trim() ?? "";

    protected override byte[] Wrap(ReadOnlySpan<byte> key)
    {
        var request = new EncryptRequest
        {
            Name = KeyReference,
            Plaintext = ByteString.CopyFrom(key),
            AdditionalAuthenticatedData = _associatedData,
        };
        var response = Run(() => _client.Value.EncryptAsync(request));
        return response.Ciphertext.ToByteArray();
    }

    protected override byte[] Unwrap(byte[] blob, string keyReference)
    {
        var response = Run(() => _client.Value.DecryptAsync(new DecryptRequest
        {
            Name = keyReference,
            Ciphertext = ByteString.CopyFrom(blob),
            AdditionalAuthenticatedData = _associatedData,
        }));
        return response.Plaintext.ToByteArray();
    }

    private TResponse Run<TResponse>(Func<Task<TResponse>> call)
    {
        try
        {
            return Task.Run(call).GetAwaiter().GetResult();
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.InvalidArgument)
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyUnwrapFailed,
                $"Google Cloud KMS refused the wrapped vault key for '{KeyReference}'; it was altered or belongs to another key.",
                ex);
        }
        catch (RpcException ex)
        {
            throw new SecretVaultException(SecretVaultErrors.KeyUnavailable, $"Google Cloud KMS refused the request for '{KeyReference}' ({ex.StatusCode}).", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new SecretVaultException(SecretVaultErrors.KeyUnavailable, "No Google Cloud credentials are available on this host.", ex);
        }
    }
}
