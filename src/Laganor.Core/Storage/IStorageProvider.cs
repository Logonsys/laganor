using Laganor.Core.Configuration;
using Laganor.Core.Diagnostics;

namespace Laganor.Core.Storage;

public interface IStorageProvider
{
    string Kind { get; }

    StorageCapabilities Capabilities { get; }

    IReadOnlyList<string> SecretNames { get; }

    IReadOnlyList<SettingDescriptor> Settings => [];

    StorageProviderDescription Description => StorageProviderDescription.Basic(this);

    IReadOnlyList<StorageDiagnostic> Validate(StorageTarget target);

    IBackupStorage Create(StorageTarget target, IStorageSecretSource secrets);

    StorageReadCost ReadCostOf(StorageTarget target) => StorageReadCost.Network;

    ObjectStoreLocation? DescribeForServerWrite(StorageTarget target, IStorageSecretSource secrets) => null;
}

public sealed record ObjectStoreLocation(Uri Endpoint, string Bucket, string Region, string KeyPrefix, string AccessKeyId)
{
    public required string SecretAccessKey { get; init; }

    public string ObjectPath(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return KeyPrefix.Length == 0 ? key : KeyPrefix.TrimEnd('/') + "/" + key;
    }

    public override string ToString() => $"{Endpoint.Host}:{Endpoint.Port}/{Bucket}";
}

public enum StorageReadCost
{
    Local,
    Network,
    Metered,
    Offline,
}

public sealed record StorageDiagnostic(string Code, string? Field = null, DiagnosticSeverity Severity = DiagnosticSeverity.Error)
{
    public bool IsError => Severity == DiagnosticSeverity.Error;
}

public interface IStorageSecretSource
{
    byte[]? GetBytes(string name);

    string? GetString(string name);
}

public interface IStorageTargetStore
{
    Task<IReadOnlyList<StorageTarget>> ListAsync(CancellationToken cancellationToken = default);

    Task<StorageTarget?> GetAsync(string id, CancellationToken cancellationToken = default);
}
