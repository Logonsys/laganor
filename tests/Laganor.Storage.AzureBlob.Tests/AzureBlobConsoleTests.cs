using System.Text.Json.Nodes;
using Azure.Storage.Sas;
using Laganor.Core.Preflight;
using Laganor.Core.Storage;
using Xunit;

namespace Laganor.Storage.AzureBlob.Tests;

public sealed class AzureBlobConsoleTests
{
    private static AzureBlobSettings Read(string authentication, Action<JsonObject>? change = null)
    {
        var json = new JsonObject
        {
            [AzureBlobSettings.AccountNameSetting] = "corpbackups",
            [AzureBlobSettings.ContainerSetting] = "laganor",
            [AzureBlobSettings.AuthenticationSetting] = authentication,
        };
        if (authentication is "client-secret" or "workload-identity")
        {
            json[AzureBlobSettings.TenantIdSetting] = "00000000-0000-0000-0000-000000000001";
            json[AzureBlobSettings.ClientIdSetting] = "00000000-0000-0000-0000-000000000002";
        }

        change?.Invoke(json);
        return AzureBlobSettings.Parse(json, out _)!;
    }

    [Fact]
    public void ASasPolicyGrantsExactlyTheContainerPermissionsLaganorUses()
    {
        var policy = AzureBlobAccessPolicy.Describe(Read("sas"));
        Assert.Contains("--name \"laganor\"", policy.Content, StringComparison.Ordinal);
        Assert.Contains("--permissions racwdxl ", policy.Content, StringComparison.Ordinal);
        Assert.Contains("--https-only", policy.Content, StringComparison.Ordinal);
        Assert.Equal("corpbackups/laganor", policy.Scope);
        Assert.Contains(AzureBlobAccessPolicy.NoteSas, policy.Notes);
    }

    [Fact]
    public void AnAccountKeyIsAdvisedAgainstAndImmutabilityAddsTheSetPolicyPermission()
    {
        var policy = AzureBlobAccessPolicy.Describe(Read("shared-key", json =>
        {
            json[AzureBlobSettings.ImmutabilitySetting] = "locked";
            json[AzureBlobSettings.ImmutabilityDaysSetting] = 30;
        }));
        Assert.Contains("--permissions racwdxli ", policy.Content, StringComparison.Ordinal);
        Assert.Contains(AzureBlobAccessPolicy.NoteAccountKey, policy.Notes);
        Assert.Contains(AzureBlobAccessPolicy.NoteImmutability, policy.Notes);
    }

    [Fact]
    public void AnEntraSignInGetsARoleOnTheContainerOnly()
    {
        var policy = AzureBlobAccessPolicy.Describe(Read("client-secret"));
        Assert.Contains("az role assignment create", policy.Content, StringComparison.Ordinal);
        Assert.Contains("/storageAccounts/corpbackups/blobServices/default/containers/laganor\"", policy.Content, StringComparison.Ordinal);
        Assert.Contains(AzureBlobAccessPolicy.RoleName, policy.Content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sv=2023-11-03&sr=c&sp=racwdl&sig=x", false, new string[0])]
    [InlineData("?sv=2023-11-03&ss=b&srt=sco&sp=racwdl&sig=x", false, new[] { AzureBlobFindings.ReasonAccountSas })]
    [InlineData("sv=2023-11-03&sr=c&sp=racwdlyt&sig=x", false, new[] { AzureBlobFindings.ReasonSasExtra })]
    [InlineData("sv=2023-11-03&sr=c&sp=racwdli&sig=x", true, new string[0])]
    [InlineData("sv=2023-11-03&sr=c&sp=racwdli&sig=x", false, new[] { AzureBlobFindings.ReasonSasExtra })]
    public void ASasTokenIsReadForBroaderRightsThanNeeded(string token, bool immutability, string[] reasons)
        => Assert.Equal(reasons, AzureSasToken.BroadReasons(token, immutability));

    [Fact]
    public void TheDescriptionOffersTheRealTiersAndImmutabilityModes()
    {
        var description = new AzureBlobStorageProvider(TimeProvider.System).Description;
        Assert.Equal(StorageLockKind.ImmutabilityPolicy, description.Protection.Kind);
        Assert.Equal(["locked", "unlocked"], description.Protection.Modes);
        Assert.Equal(["", "hot", "cool", "cold"], description.Transfer.StorageClasses);
        Assert.Contains(description.Fields, f => f.Name == AzureBlobClients.SasTokenSecret && f.VisibleWhen == "authentication=sas");
    }

    [Fact]
    public void BlocksAreCountedForTheLargestBackup()
        => Assert.Equal(12_288, AzureBlobBackupStorage.BlocksFor(8L * 1024 * 1024, 96L * 1024 * 1024 * 1024));
}

[Collection(AzuriteTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class AzuritePreflightTests(AzuriteFixture azurite)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ThePreflightAgainstAzuriteChecksBlocksClockAndTheAccountKey()
    {
        var container = await azurite.CreateContainerAsync();
        var report = await StoragePreflight.RunAsync(
            new AzureBlobStorageProvider(TimeProvider.System),
            new StorageTarget { Id = "azurite", Name = "Azurite", Kind = AzureBlobStorageProvider.ProviderKind, Settings = azurite.Settings(container) },
            AzuriteFixture.SharedKeySecrets(),
            TimeProvider.System,
            new StoragePreflightOptions { LargestBackupBytes = 10L * 1024 * 1024 * 1024 },
            cancellationToken: Token);
        Assert.Contains(report.Checks, c => c.Kind == StorageCheckKinds.WriteReadDelete && c.Status == CheckStatus.Ok);
        Assert.Contains(report.Checks, c => c.Kind == StorageCheckKinds.LargeUploads && c.Finding == StorageFindings.LargeUploadsFits);
        Assert.Contains(report.Checks, c => c.Kind == StorageCheckKinds.Clock && c.Status == CheckStatus.Ok);
        Assert.Contains(report.Checks, c => c.Kind == StorageCheckKinds.Protection && c.Finding == StorageFindings.ProtectionOff);
        var permissions = Assert.Single(report.Checks, c => c.Kind == StorageCheckKinds.Permissions);
        Assert.Equal(CheckStatus.Warning, permissions.Status);
        Assert.Equal(AzureBlobFindings.ReasonAccountKey, permissions.Arguments![StorageCheckArguments.Reasons]);
        Assert.Equal(0, report.Errors);
    }

    [Fact]
    public async Task AContainerSasLimitedToTheNeededRightsRaisesNoPermissionWarning()
    {
        var container = await azurite.CreateContainerAsync();
        var sas = AzuriteFixture.ContainerSas(container, BlobContainerSasPermissions.Read | BlobContainerSasPermissions.Add | BlobContainerSasPermissions.Create
            | BlobContainerSasPermissions.Write | BlobContainerSasPermissions.Delete | BlobContainerSasPermissions.DeleteBlobVersion | BlobContainerSasPermissions.List);
        var report = await StoragePreflight.RunAsync(
            new AzureBlobStorageProvider(TimeProvider.System),
            new StorageTarget { Id = "azurite", Name = "Azurite", Kind = AzureBlobStorageProvider.ProviderKind, Settings = azurite.Settings(container, "sas") },
            new TestSecrets().With(AzureBlobClients.SasTokenSecret, sas),
            TimeProvider.System,
            cancellationToken: Token);
        Assert.Contains(report.Checks, c => c.Kind == StorageCheckKinds.Permissions && c.Status == CheckStatus.Ok);
    }

    [Fact]
    public async Task TheProbeWritesAMebibyteAndReportsTheClock()
    {
        await using var storage = AzuriteFixture.Storage(azurite.Settings(await azurite.CreateContainerAsync()));
        var probe = await storage.ProbeAsync(Token);
        Assert.True(probe.Succeeded, probe.ErrorCode);
        Assert.Equal(AzureBlobBackupStorage.ProbeSize, probe.ProbeBytes);
        Assert.NotNull(probe.ClockSkew);
        var facts = await storage.ReadProtectionAsync(Token);
        Assert.True(facts.Supported);
        Assert.True(facts.Reachable);
    }
}
