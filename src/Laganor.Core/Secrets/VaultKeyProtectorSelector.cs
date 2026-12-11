using Laganor.Core.Platform;
using Microsoft.Extensions.Options;

namespace Laganor.Core.Secrets;

public sealed class VaultKeyProtectorSelector
{
    public const string ProtectorVariable = "LAGANOR_VAULT_PROTECTOR";

    private readonly Dictionary<string, IVaultKeyProtector> _protectors;
    private readonly IOptions<SecretVaultOptions> _options;
    private readonly IEnvironmentVariables _environment;

    public VaultKeyProtectorSelector(
        IEnumerable<IVaultKeyProtector> protectors,
        IOptions<SecretVaultOptions> options,
        IEnvironmentVariables environment)
    {
        ArgumentNullException.ThrowIfNull(protectors);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(environment);

        _protectors = new Dictionary<string, IVaultKeyProtector>(StringComparer.Ordinal);
        foreach (var protector in protectors)
        {
            if (!VaultProtectorIds.IsValid(protector.Id) || protector.Id == VaultProtectorIds.Auto)
            {
                throw new ArgumentException($"'{protector.Id}' is not a valid vault key protector id.", nameof(protectors));
            }

            if (!_protectors.TryAdd(protector.Id, protector))
            {
                throw new ArgumentException($"More than one vault key protector has the id '{protector.Id}'.", nameof(protectors));
            }
        }

        _options = options;
        _environment = environment;
    }

    public IReadOnlyCollection<string> RegisteredIds => _protectors.Keys;

    public string RequestedId
    {
        get
        {
            var fromEnvironment = _environment.GetVariable(ProtectorVariable);
            var requested = string.IsNullOrWhiteSpace(fromEnvironment) ? _options.Value.Protector : fromEnvironment;
            return string.IsNullOrWhiteSpace(requested) ? VaultProtectorIds.Auto : requested.Trim().ToLowerInvariant();
        }
    }

    public IVaultKeyProtector Select()
    {
        var requested = RequestedId;
        if (requested == VaultProtectorIds.Auto)
        {
            foreach (var id in VaultProtectorIds.AutoOrder)
            {
                if (_protectors.TryGetValue(id, out var candidate) && candidate.IsAvailable)
                {
                    return candidate;
                }
            }

            throw new SecretVaultException(
                SecretVaultErrors.ProtectorUnavailable,
                "No vault key protector is available on this host; register the platform services or configure the env protector.");
        }

        if (_protectors.TryGetValue(requested, out var protector))
        {
            return protector;
        }

        if (VaultProtectorIds.All.Contains(requested, StringComparer.Ordinal))
        {
            throw new SecretVaultException(
                SecretVaultErrors.ProtectorUnavailable,
                $"The vault key protector '{requested}' is not available on this host.");
        }

        throw new SecretVaultException(
            SecretVaultErrors.UnknownProtector,
            $"'{requested}' is not a known vault key protector; use auto, {string.Join(", ", VaultProtectorIds.All)}.");
    }
}
