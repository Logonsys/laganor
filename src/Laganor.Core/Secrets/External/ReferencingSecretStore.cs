using System.Security.Cryptography;
using System.Text;

namespace Laganor.Core.Secrets.External;

public interface IExternalSecretReferences
{
    ExternalSecretReference? Find(string secretName);

    void SetReference(ExternalSecretReference reference);
}

public sealed class ReferencingSecretStore : ISecretStore, IExternalSecretReferences
{
    private static readonly UTF8Encoding _strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly ISecretStore _vault;
    private readonly IExternalSecretDirectory _directory;
    private readonly Func<ExternalSecretResolver> _resolver;

    public ReferencingSecretStore(ISecretStore vault, IExternalSecretDirectory directory, Func<ExternalSecretResolver> resolver)
    {
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(resolver);
        _vault = vault;
        _directory = directory;
        _resolver = resolver;
    }

    public byte[]? GetBytes(string name)
    {
        SecretNames.Validate(name);
        return Find(name) is { } reference ? _resolver().Resolve(reference) : _vault.GetBytes(name);
    }

    public string? GetString(string name)
    {
        var bytes = GetBytes(name);
        if (bytes is null)
        {
            return null;
        }

        try
        {
            return _strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("The secret is not valid UTF-8 text.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public void SetBytes(string name, byte[] value)
    {
        SecretNames.Validate(name);
        _vault.SetBytes(name, value);
        ReleaseReference(name);
    }

    public void SetString(string name, string value)
    {
        SecretNames.Validate(name);
        _vault.SetString(name, value);
        ReleaseReference(name);
    }

    public bool Exists(string name)
    {
        SecretNames.Validate(name);
        return Find(name) is not null || _vault.Exists(name);
    }

    public void Delete(string name)
    {
        SecretNames.Validate(name);
        ReleaseReference(name);
        _vault.Delete(name);
    }

    public void Update(string name, SecretTransform transform)
    {
        RequireNotReferenced(name);
        _vault.Update(name, transform);
    }

    public void Move(string sourceName, string targetName)
    {
        SecretNames.Validate(sourceName);
        SecretNames.Validate(targetName);
        if (string.Equals(sourceName, targetName, StringComparison.Ordinal))
        {
            return;
        }

        if (Find(sourceName) is not null && ExternalSecretNames.CanReference(targetName))
        {
            _vault.Delete(targetName);
            _directory.MoveReference(sourceName, targetName);
            if (_directory.FindReference(targetName) is { } moved)
            {
                _resolver().Rename(sourceName, targetName, moved);
            }
            else
            {
                _resolver().Forget(sourceName);
                _resolver().Forget(targetName);
            }

            return;
        }

        if (_vault.Exists(sourceName))
        {
            _vault.Move(sourceName, targetName);
            ReleaseReference(targetName);
        }
    }

    public IReadOnlyList<string> Names()
        => [.. _vault.Names().Union(_directory.References().Select(r => r.SecretName), StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    public bool IsReferenced(string name) => Find(name) is not null;

    public void SetReference(ExternalSecretReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        SecretNames.Validate(reference.SecretName);
        if (!ExternalSecretNames.CanReference(reference.SecretName))
        {
            throw new SecretVaultException(SecretSourceErrors.ReadOnly, $"The secret '{reference.SecretName}' belongs to Laganor itself and cannot come from an external source.");
        }

        _directory.SetReference(reference);
        _resolver().Forget(reference.SecretName);
        _vault.Delete(reference.SecretName);
    }

    public ExternalSecretReference? Find(string secretName)
    {
        ArgumentNullException.ThrowIfNull(secretName);
        return ExternalSecretNames.CanReference(secretName) ? _directory.FindReference(secretName) : null;
    }

    private void ReleaseReference(string name)
    {
        if (ExternalSecretNames.CanReference(name) && _directory.RemoveReference(name))
        {
            _resolver().Forget(name);
        }
    }

    private void RequireNotReferenced(string name)
    {
        SecretNames.Validate(name);
        if (Find(name) is not null)
        {
            throw new SecretVaultException(
                SecretSourceErrors.ReadOnly,
                $"The secret '{name}' comes from an external source; change the reference instead of the value.");
        }
    }
}
