using System.Text.Json.Nodes;
using Laganor.Core.Storage;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Storage.GoogleDrive.Tests;

public static class RealDrive
{
    public const string TokenFileVariable = "LAGANOR_TEST_GOOGLE_DRIVE_TOKEN_FILE";
    public const string ServiceAccountFileVariable = "LAGANOR_TEST_GOOGLE_SERVICE_ACCOUNT_FILE";
    public const string SharedDriveVariable = "LAGANOR_TEST_GOOGLE_SHARED_DRIVE_ID";

    public static (JsonObject Settings, Dictionary<string, string> Secrets) MyDrive(string folder)
    {
        var path = Environment.GetEnvironmentVariable(TokenFileVariable);
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            Assert.Skip($"Set {TokenFileVariable} to the file written by tools/google-drive-test-token to run this test against a real Google Drive.");
        }

        var token = JsonNode.Parse(File.ReadAllText(path))!;
        return (
            new JsonObject { ["account"] = "my-drive", ["clientId"] = token["client_id"]!.GetValue<string>(), ["folder"] = folder },
            new Dictionary<string, string>
            {
                [GoogleDriveSettings.ClientSecret] = token["client_secret"]!.GetValue<string>(),
                [GoogleDriveSettings.RefreshTokenSecret] = token["refresh_token"]!.GetValue<string>(),
            });
    }

    public static (JsonObject Settings, Dictionary<string, string> Secrets) SharedDrive(string folder)
    {
        var path = Environment.GetEnvironmentVariable(ServiceAccountFileVariable);
        var drive = Environment.GetEnvironmentVariable(SharedDriveVariable);
        if (string.IsNullOrEmpty(path) || !File.Exists(path) || string.IsNullOrEmpty(drive))
        {
            Assert.Skip($"Set {ServiceAccountFileVariable} and {SharedDriveVariable} (a shared drive in Google Workspace where the service account is a Manager) to run this test.");
        }

        return (
            new JsonObject { ["account"] = "shared-drive", ["sharedDriveId"] = drive, ["folder"] = folder },
            new Dictionary<string, string> { [GoogleDriveSettings.ServiceAccountKeySecret] = File.ReadAllText(path) });
    }

    public static IBackupStorage Create(JsonObject settings, Dictionary<string, string> secrets)
        => new GoogleDriveStorageProvider(TimeProvider.System).Create(
            new StorageTarget { Id = "drive-test", Kind = GoogleDriveStorageProvider.ProviderKind, Settings = settings },
            new GoogleDriveFakeContractTests.Secrets(secrets));

    public static async Task RemoveAsync(IBackupStorage storage)
        => await ((GoogleDriveBackupStorage)storage).RemoveFolderAsync(CancellationToken.None);
}

[Trait("Category", "Integration")]
public sealed class GoogleDriveMyDriveContractTests : StorageContractTests
{
    private JsonObject? _settings;
    private Dictionary<string, string>? _secrets;

    protected override int LargeObjectSize => (9 * 1024 * 1024) + 12345;

    protected override Task<IBackupStorage> CreateStorageAsync()
    {
        (_settings, _secrets) = RealDrive.MyDrive("Laganor-tests/" + Guid.NewGuid().ToString("N"));
        return Task.FromResult(RealDrive.Create(_settings, _secrets));
    }

    protected override async Task DisposeStorageAsync()
    {
        if (_settings is not null)
        {
            await using var cleanup = RealDrive.Create(_settings, _secrets!);
            await RealDrive.RemoveAsync(cleanup);
        }
    }
}

[Trait("Category", "Integration")]
public sealed class GoogleDriveSharedDriveContractTests : StorageContractTests
{
    private JsonObject? _settings;
    private Dictionary<string, string>? _secrets;

    protected override Task<IBackupStorage> CreateStorageAsync()
    {
        (_settings, _secrets) = RealDrive.SharedDrive("Laganor-tests/" + Guid.NewGuid().ToString("N"));
        return Task.FromResult(RealDrive.Create(_settings, _secrets));
    }

    protected override async Task DisposeStorageAsync()
    {
        if (_settings is not null)
        {
            await using var cleanup = RealDrive.Create(_settings, _secrets!);
            await RealDrive.RemoveAsync(cleanup);
        }
    }
}

[Trait("Category", "Integration")]
public sealed class GoogleDriveRealAccountTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ABackupWrittenByOneConnectionIsReadByAFreshOneWithTheSameChecksum()
    {
        var (settings, secrets) = RealDrive.MyDrive("Laganor-tests/" + Guid.NewGuid().ToString("N"));
        var data = TestData.Bytes(3_000_000, seed: 77);
        StoredObject stored;
        await using (var writer = RealDrive.Create(settings, secrets))
        {
            stored = await writer.PutAsync("source/db/full.lgb", new NonSeekableStream(data, maxRead: 65536), cancellationToken: Token);
        }

        await using var reader = RealDrive.Create(settings, secrets);
        try
        {
            var stat = await reader.StatAsync("source/db/full.lgb", Token);
            var stream = await reader.OpenReadAsync("source/db/full.lgb", 0, Token);
            await using (stream)
            {
                Assert.Equal(data, await TestData.ReadAllAsync(stream, Token));
            }

            Assert.Equal(data.Length, stat!.SizeBytes);
            Assert.True(stored.Checksum!.Matches(stat.Checksum), "Google Drive reported a different SHA-256 than Laganor computed.");
            var probe = await reader.ProbeAsync(Token);
            Assert.True(probe.Succeeded, $"{probe.ErrorCode} {probe.Detail}");
            Assert.NotNull(probe.FreeBytes);
        }
        finally
        {
            await RealDrive.RemoveAsync(reader);
        }
    }

    [Fact]
    public async Task AWrongRefreshTokenSaysToConnectTheAccountAgain()
    {
        var (settings, secrets) = RealDrive.MyDrive("Laganor-tests/" + Guid.NewGuid().ToString("N"));
        secrets[GoogleDriveSettings.RefreshTokenSecret] = "invalid-" + Guid.NewGuid().ToString("N");
        await using var storage = RealDrive.Create(settings, secrets);

        var probe = await storage.ProbeAsync(Token);

        Assert.Equal(GoogleDriveCodes.AuthorizationExpired, probe.ErrorCode);
    }
}
