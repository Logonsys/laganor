using Laganor.Core.Configuration;
using Laganor.Core.Notifications;
using Laganor.Core.Secrets.External;
using Laganor.Core.Storage;
using Laganor.Persistence.Secrets;
using Laganor.Persistence.Targets;
using Laganor.Persistence.Transfer;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Api;

public sealed class ConfigurationOwners(
    IOptionsMonitor<LaganorOptions> options,
    IStorageTargetRepository targets,
    INotificationChannelStore channels,
    IStorageProviderRegistry providers,
    INotificationProviderRegistry notifications,
    ISecretSourceRepository secretSources,
    ISecretSourceProviderRegistry secretProviders)
{
    public async Task<IReadOnlyList<OwnedSecret>> ListAsync(CancellationToken cancellationToken)
    {
        var stored = (await targets.ListStoredAsync(cancellationToken).ConfigureAwait(false)).Select(t => t.Target);
        return ConfigurationSecrets.References(
            options.CurrentValue.Servers,
            stored,
            await channels.ListAsync(cancellationToken).ConfigureAwait(false),
            providers,
            notifications,
            (await secretSources.ListStoredAsync(cancellationToken).ConfigureAwait(false)).Select(s => s.Source),
            secretProviders,
            options.CurrentValue.Sso);
    }
}
