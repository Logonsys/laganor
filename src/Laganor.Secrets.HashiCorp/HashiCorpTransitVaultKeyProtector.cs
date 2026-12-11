using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Laganor.Core;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Microsoft.Extensions.Options;

namespace Laganor.Secrets.HashiCorp;

public sealed class HashiCorpTransitOptions
{
    public const string SectionName = "Secrets:HashiCorpTransit";
    public const string DefaultMount = "transit";
    public const string DefaultAuthMount = "approle";
    public const string TokenVariable = "VAULT_TOKEN";

    public string? Address { get; set; }

    public string? Namespace { get; set; }

    public string? Mount { get; set; }

    public string? KeyName { get; set; }

    public string? TokenFile { get; set; }

    public string? AuthMount { get; set; }

    public string? RoleId { get; set; }

    public string? SecretIdFile { get; set; }

    public string? CaFile { get; set; }
}

public sealed class HashiCorpTransitVaultKeyProtector : WrappedVaultKeyProtector
{
    private const int MaxCredentialFileSize = 64 * 1024;

    private static readonly UTF8Encoding _strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly HashiCorpTransitOptions _options;
    private readonly IEnvironmentVariables _environment;
    private readonly TimeProvider _time;
    private readonly Lock _clientGate = new();
    private VaultHttpClient? _client;

    public HashiCorpTransitVaultKeyProtector(
        AppPaths paths,
        IDataDirectoryHardening hardening,
        TimeProvider time,
        IEnvironmentVariables environment,
        IOptions<SecretVaultOptions> vault,
        IOptions<HashiCorpTransitOptions> options)
        : base(paths, hardening, time, (vault ?? throw new ArgumentNullException(nameof(vault))).Value.KeyCacheDuration)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _environment = environment;
        _time = time;
    }

    public override string Id => VaultProtectorIds.HashiCorpTransit;

    public override bool IsAvailable => !string.IsNullOrWhiteSpace(_options.Address) && !string.IsNullOrWhiteSpace(_options.KeyName);

    public override string KeyReference => (_options.Mount ?? HashiCorpTransitOptions.DefaultMount).Trim('/') + "/" + _options.KeyName?.Trim();

    protected override byte[] Wrap(ReadOnlySpan<byte> key)
    {
        var (mount, name) = Split(KeyReference);
        var response = Call("encrypt", mount, name, new JsonObject { ["plaintext"] = Convert.ToBase64String(key) });
        if (!response.TryGetProperty("data", out var data) || !data.TryGetProperty("ciphertext", out var ciphertext) || ciphertext.GetString() is not { Length: > 0 } text)
        {
            throw new SecretVaultException(SecretVaultErrors.KeyUnavailable, "Vault Transit returned no ciphertext.");
        }

        return Encoding.ASCII.GetBytes(text);
    }

    protected override byte[] Unwrap(byte[] blob, string keyReference)
    {
        var (mount, name) = Split(keyReference);
        var response = Call("decrypt", mount, name, new JsonObject { ["ciphertext"] = Encoding.ASCII.GetString(blob) });
        if (!response.TryGetProperty("data", out var data) || !data.TryGetProperty("plaintext", out var plaintext) || plaintext.GetString() is not { Length: > 0 } text)
        {
            throw new SecretVaultException(SecretVaultErrors.KeyUnwrapFailed, "Vault Transit returned no plaintext.");
        }

        try
        {
            return Convert.FromBase64String(text);
        }
        catch (FormatException ex)
        {
            throw new SecretVaultException(SecretVaultErrors.KeyMalformed, "Vault Transit returned a plaintext that is not base64.", ex);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_clientGate)
            {
                _client?.Dispose();
                _client = null;
            }
        }

        base.Dispose(disposing);
    }

    private System.Text.Json.JsonElement Call(string operation, string mount, string name, JsonObject body)
    {
        var client = Client();
        try
        {
            return Task.Run(() => client.SendAsync(
                    HttpMethod.Post,
                    VaultHttpClient.Encode(mount) + "/" + operation + "/" + Uri.EscapeDataString(name),
                    body,
                    CancellationToken.None))
                .GetAwaiter()
                .GetResult();
        }
        catch (VaultRequestException ex) when (ex.Failure == VaultFailure.Rejected && operation == "decrypt")
        {
            throw new SecretVaultException(
                SecretVaultErrors.KeyUnwrapFailed,
                $"Vault Transit refused to decrypt the vault key with '{mount}/{name}'; the wrapped key was altered or belongs to another key.",
                ex);
        }
        catch (VaultRequestException ex)
        {
            throw new SecretVaultException(SecretVaultErrors.KeyUnavailable, $"Vault Transit could not {operation} the vault key with '{mount}/{name}': {ex.Message}", ex);
        }
    }

    private VaultHttpClient Client()
    {
        lock (_clientGate)
        {
            if (_client is not null)
            {
                return _client;
            }

            if (!Uri.TryCreate(_options.Address?.Trim(), UriKind.Absolute, out var address)
                || (address.Scheme != Uri.UriSchemeHttps && !(address.Scheme == Uri.UriSchemeHttp && address.IsLoopback)))
            {
                throw new SecretVaultException(
                    SecretVaultErrors.KeyUnavailable,
                    "Secrets:HashiCorpTransit:Address must be an https address (http only on this machine).");
            }

            var ca = string.IsNullOrWhiteSpace(_options.CaFile) ? null : ReadText(_options.CaFile, "CaFile");
            _client = new VaultHttpClient(address, Trimmed(_options.Namespace), ca, Authentication(), _time);
            return _client;
        }
    }

    private VaultAuth Authentication()
    {
        if (!string.IsNullOrWhiteSpace(_options.TokenFile))
        {
            return new VaultAuth.Token(ReadText(_options.TokenFile, "TokenFile").Trim());
        }

        if (!string.IsNullOrWhiteSpace(_options.RoleId))
        {
            if (string.IsNullOrWhiteSpace(_options.SecretIdFile))
            {
                throw new SecretVaultException(SecretVaultErrors.KeyUnavailable, "Secrets:HashiCorpTransit:RoleId needs Secrets:HashiCorpTransit:SecretIdFile.");
            }

            return new VaultAuth.AppRole(
                Trimmed(_options.AuthMount) ?? HashiCorpTransitOptions.DefaultAuthMount,
                _options.RoleId.Trim(),
                ReadText(_options.SecretIdFile, "SecretIdFile").Trim());
        }

        if (_environment.GetVariable(HashiCorpTransitOptions.TokenVariable) is { Length: > 0 } token)
        {
            return new VaultAuth.Token(token.Trim());
        }

        throw new SecretVaultException(
            SecretVaultErrors.KeyUnavailable,
            "The hashicorp-transit protector has no Vault credentials; set Secrets:HashiCorpTransit:TokenFile, RoleId with SecretIdFile, or VAULT_TOKEN.");
    }

    private static string ReadText(string path, string setting)
    {
        var bytes = KeyMaterialFiles.Read(path.Trim(), MaxCredentialFileSize);
        try
        {
            return _strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new SecretVaultException(SecretVaultErrors.KeyMalformed, $"The file named by Secrets:HashiCorpTransit:{setting} is not text.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static (string Mount, string Name) Split(string reference)
    {
        var cut = reference.LastIndexOf('/');
        if (cut <= 0 || cut == reference.Length - 1)
        {
            throw new SecretVaultException(SecretVaultErrors.KeyMalformed, $"'{reference}' is not a Transit key reference (mount/key).");
        }

        return (reference[..cut], reference[(cut + 1)..]);
    }

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim().Trim('/');
}
