using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Secrets;
using Laganor.Persistence.Settings;

namespace Laganor.Persistence.Configuration;

public static class ConfigurationSplit
{
    public const string ServersSection = "servers";
    public const string PersistenceSectionName = BootstrapConfiguration.PersistenceSection;

    public static IReadOnlyList<string> BootstrapKeys { get; } =
    [
        BootstrapConfiguration.HomeKey,
        .. BootstrapConfiguration.Sections,
    ];

    public static IReadOnlyList<string> BootstrapEnvironmentVariables { get; } =
    [
        AppPaths.HomeEnvironmentVariable,
        EnvironmentVaultKeyProtector.KeyVariable,
        EnvironmentVaultKeyProtector.KeyFileVariable,
        VaultKeyProtectorSelector.ProtectorVariable,
    ];

    public static IReadOnlyList<string> DatabaseSections { get; } =
        [ServersSection, .. SettingsSections.All.Select(s => s.Name)];
}
