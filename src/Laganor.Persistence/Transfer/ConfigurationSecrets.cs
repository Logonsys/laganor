using Laganor.Core.Configuration;
using Laganor.Core.Notifications;
using Laganor.Core.Secrets.External;
using Laganor.Core.Storage;

namespace Laganor.Persistence.Transfer;

public sealed record OwnedSecret(string OwnerType, string OwnerId, string OwnerName, string OwnerKind, string Field, string SecretName);

public sealed record ConfigurationImportResult(int Sources, int StorageTargets, int NotificationChannels, IReadOnlyList<OwnedSecret>? SecretsToEnter);

public static class ConfigurationSecrets
{
    public const string Source = "source";
    public const string StorageTarget = "storage-target";
    public const string NotificationChannel = "notification-channel";
    public const string SecretSource = "secret-source";
    public const string SingleSignOn = "sso";
    public const string ClientSecretField = "client-secret";
    public const string PasswordField = "password";

    public static string PasswordSecretNameOf(ServerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return string.IsNullOrWhiteSpace(profile.Connection.PasswordSecretName) ? profile.DefaultPasswordSecretName : profile.Connection.PasswordSecretName.Trim();
    }

    public static IReadOnlyList<OwnedSecret> References(
        IEnumerable<ServerProfile> profiles,
        IEnumerable<StorageTarget> targets,
        IEnumerable<NotificationChannel> channels,
        IStorageProviderRegistry providers,
        INotificationProviderRegistry notifications,
        IEnumerable<SecretSource>? secretSources = null,
        ISecretSourceProviderRegistry? secretProviders = null,
        SsoOptions? sso = null)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(notifications);
        var references = new List<OwnedSecret>();
        foreach (var profile in profiles.OrderBy(p => p.Id, StringComparer.Ordinal))
        {
            references.Add(new OwnedSecret(Source, profile.Id, profile.DisplayName, profile.Engine, PasswordField, PasswordSecretNameOf(profile)));
        }

        foreach (var target in targets.OrderBy(t => t.Id, StringComparer.Ordinal))
        {
            if (providers.TryResolve(target.Kind, out var provider))
            {
                references.AddRange(provider.SecretNames.Select(n => new OwnedSecret(StorageTarget, target.Id, target.DisplayName, target.Kind, n, StorageSecretNames.For(target.Id, n))));
            }
        }

        foreach (var channel in channels.OrderBy(c => c.Id, StringComparer.Ordinal))
        {
            if (notifications.TryResolve(channel.Kind, out var provider))
            {
                references.AddRange(provider.SecretNames.Select(n => new OwnedSecret(NotificationChannel, channel.Id, channel.DisplayName, channel.Kind, n, NotificationSecretNames.For(channel.Id, n))));
            }
        }

        if (secretSources is not null && secretProviders is not null)
        {
            foreach (var source in secretSources.OrderBy(s => s.Id, StringComparer.Ordinal))
            {
                if (secretProviders.TryResolve(source.Kind, out var provider))
                {
                    references.AddRange(provider.SecretNames.Select(n => new OwnedSecret(SecretSource, source.Id, source.DisplayName, source.Kind, n, SecretSourceSecretNames.For(source.Id, n))));
                }
            }
        }

        if (sso is not null && !string.IsNullOrWhiteSpace(sso.ClientId))
        {
            references.Add(new OwnedSecret(SingleSignOn, SingleSignOn, sso.DisplayName, "oidc", ClientSecretField, SsoOptions.ClientSecretName));
        }

        return references;
    }
}
