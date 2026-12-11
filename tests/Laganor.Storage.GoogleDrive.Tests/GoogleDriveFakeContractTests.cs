using System.Text.Json.Nodes;
using Laganor.Core.Storage;
using Laganor.Storage.Contract;

namespace Laganor.Storage.GoogleDrive.Tests;

public sealed class GoogleDriveFakeContractTests : StorageContractTests
{
    internal static IBackupStorage Create(FakeDrive drive, JsonObject? settings = null, Dictionary<string, string>? secrets = null)
    {
        var provider = new GoogleDriveStorageProvider(TimeProvider.System, new HttpClient(drive)) { ChunkSize = GoogleDriveBackupStorage.ChunkMultiple, RetryDelay = TimeSpan.Zero };
        var target = new StorageTarget
        {
            Id = "drive",
            Kind = GoogleDriveStorageProvider.ProviderKind,
            Settings = settings ?? new JsonObject { ["account"] = "my-drive", ["clientId"] = "client-1", ["folder"] = "Laganor/tests" },
        };
        return provider.Create(target, new Secrets(secrets ?? new Dictionary<string, string> { ["refresh-token"] = "refresh-1", ["client-secret"] = "secret-1" }));
    }

    protected override Task<IBackupStorage> CreateStorageAsync() => Task.FromResult(Create(new FakeDrive()));

    internal sealed class Secrets(Dictionary<string, string> values) : IStorageSecretSource
    {
        public byte[]? GetBytes(string name) => values.TryGetValue(name, out var value) ? System.Text.Encoding.UTF8.GetBytes(value) : null;

        public string? GetString(string name) => values.GetValueOrDefault(name);
    }
}
