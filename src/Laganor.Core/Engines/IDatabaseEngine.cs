using Laganor.Core.Configuration;
using Laganor.Core.Preflight;

namespace Laganor.Core.Engines;

public interface IDatabaseEngine
{
    string Id { get; }

    EngineCapabilities Capabilities { get; }

    IEngineCatalog Catalog { get; }

    IEngineBackup Backup { get; }

    IEnginePreflight Preflight { get; }

    IEngineProvisioner? Provisioner { get; }

    Chains.IEngineChain? Chain => null;

    Restore.IEngineRestore? Restore => null;

    IReadOnlyList<SettingDescriptor> Settings => [];

    EngineDescription Description => new() { DisplayName = Id };

    IReadOnlyDictionary<string, string> ConnectionSettings(ConnectionChoices choices) => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    ConnectionChoices ConnectionChoicesFrom(ServerProfile profile) => new();
}

public interface IEnginePreflight
{
    Task<PreflightReport> RunAsync(
        ServerProfile server,
        IProgress<PreflightCheck>? progress = null,
        CancellationToken cancellationToken = default);
}
