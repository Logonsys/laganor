using System.Diagnostics.CodeAnalysis;
using Laganor.Core.Backup;
using Laganor.Core.Diagnostics;

namespace Laganor.Core.Engines;

public interface IDatabaseEngineRegistry
{
    IReadOnlyList<IDatabaseEngine> Engines { get; }

    IReadOnlyList<string> ArtifactExtensions { get; }

    bool TryResolve(string? engineId, [NotNullWhen(true)] out IDatabaseEngine? engine);

    IDatabaseEngine Resolve(string? engineId);
}

public sealed class DatabaseEngineRegistry : IDatabaseEngineRegistry
{
    private readonly Dictionary<string, IDatabaseEngine> _byId = new(StringComparer.OrdinalIgnoreCase);

    public DatabaseEngineRegistry(IEnumerable<IDatabaseEngine> engines)
    {
        ArgumentNullException.ThrowIfNull(engines);

        foreach (var engine in engines)
        {
            Validate(engine);
            if (!_byId.TryAdd(engine.Id, engine))
            {
                throw new ArgumentException($"Database engine '{engine.Id}' is registered more than once.", nameof(engines));
            }
        }

        Engines = [.. _byId.Values.OrderBy(e => e.Id, StringComparer.Ordinal)];
        ArtifactExtensions = [.. Engines.SelectMany(e => e.Capabilities.ArtifactExtensions).Distinct(StringComparer.Ordinal)];
    }

    public IReadOnlyList<IDatabaseEngine> Engines { get; }

    public IReadOnlyList<string> ArtifactExtensions { get; }

    public static bool IsValidEngineId(string? engineId)
        => DiagnosticCode.IsValidSegment(engineId)
           && !string.Equals(engineId, DiagnosticCode.CoreNamespace, StringComparison.Ordinal);

    public bool TryResolve(string? engineId, [NotNullWhen(true)] out IDatabaseEngine? engine)
    {
        engine = null;
        return !string.IsNullOrWhiteSpace(engineId) && _byId.TryGetValue(engineId.Trim(), out engine);
    }

    public IDatabaseEngine Resolve(string? engineId)
        => TryResolve(engineId, out var engine)
            ? engine
            : throw new UnknownEngineException(engineId, [.. Engines.Select(e => e.Id)]);

    private static void Validate(IDatabaseEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);

        if (!IsValidEngineId(engine.Id))
        {
            throw new ArgumentException(
                $"'{engine.Id}' is not a valid engine id: use lower-case letters, digits and inner hyphens, and not '{DiagnosticCode.CoreNamespace}'.");
        }

        var capabilities = engine.Capabilities
            ?? throw new ArgumentException($"Database engine '{engine.Id}' declares no capabilities.");
        if (capabilities.BackupMethods.Count == 0)
        {
            throw new ArgumentException($"Database engine '{engine.Id}' declares no backup methods.");
        }

        foreach (var method in capabilities.BackupMethods)
        {
            if (!BackupFileName.IsValidExtension(method.ArtifactExtension))
            {
                throw new ArgumentException(
                    $"Database engine '{engine.Id}' declares the invalid artifact extension '{method.ArtifactExtension}'.");
            }
        }

        if (capabilities.BackupMethods.Any(m => m.Unit is BackupUnit.Database or BackupUnit.Instance && m.Kind is BackupKind.Differential or BackupKind.Log) && engine.Chain is null)
        {
            throw new ArgumentException(
                $"Database engine '{engine.Id}' declares differential or log backups but exposes no chain rules.");
        }

        if (capabilities.SupportsProvisioning != engine.Provisioner is not null)
        {
            throw new ArgumentException(
                $"Database engine '{engine.Id}' must expose a provisioner exactly when it declares provisioning support.");
        }

        if ((capabilities.Restore is not null) != (engine.Restore is not null))
        {
            throw new ArgumentException(
                $"Database engine '{engine.Id}' must expose a restore service exactly when it declares restore capabilities.");
        }

        if (capabilities.Restore is { PointInTime: true } && engine.Chain is null)
        {
            throw new ArgumentException(
                $"Database engine '{engine.Id}' declares point-in-time restores but exposes no chain rules.");
        }

        if (engine.Catalog is null || engine.Backup is null || engine.Preflight is null)
        {
            throw new ArgumentException($"Database engine '{engine.Id}' must expose a catalog, a backup service and a preflight.");
        }
    }
}
