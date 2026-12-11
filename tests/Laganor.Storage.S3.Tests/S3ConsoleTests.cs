using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Preflight;
using Laganor.Core.Storage;
using Xunit;

namespace Laganor.Storage.S3.Tests;

public sealed class S3ConsoleTests
{
    private static S3Settings Read(Action<JsonObject>? change = null)
    {
        var json = new JsonObject
        {
            [S3Settings.RegionSetting] = "eu-central-1",
            [S3Settings.BucketSetting] = "corp-laganor-offsite",
            [S3Settings.PrefixSetting] = "backup-01/",
            [S3Settings.AccessKeyIdSetting] = "AKIAEXAMPLE",
        };
        change?.Invoke(json);
        return S3Settings.Read(new StorageTarget { Id = "s3", Kind = "s3", Settings = json }).Settings!;
    }

    [Fact]
    public void TheMinimumPolicyNamesTheBucketAndPrefixAndNothingMore()
    {
        var policy = S3AccessPolicy.Describe(Read());
        var document = JsonNode.Parse(policy.Content)!.AsObject();
        var statements = document["Statement"]!.AsArray();
        Assert.Equal("2012-10-17", document["Version"]!.GetValue<string>());
        Assert.Equal("arn:aws:s3:::corp-laganor-offsite", statements[0]!["Resource"]!.GetValue<string>());
        Assert.Equal("backup-01/" + "*", statements[0]!["Condition"]!["StringLike"]!["s3:prefix"]![0]!.GetValue<string>());
        Assert.Equal("arn:aws:s3:::corp-laganor-offsite/backup-01/" + "*", statements[2]!["Resource"]!.GetValue<string>());
        var actions = statements.SelectMany(s => s!["Action"]!.AsArray().Select(a => a!.GetValue<string>())).ToList();
        Assert.Contains("s3:PutObject", actions);
        Assert.Contains("s3:DeleteObjectVersion", actions);
        Assert.DoesNotContain("s3:PutObjectRetention", actions);
        Assert.DoesNotContain(actions, a => a.Contains('*', StringComparison.Ordinal));
        Assert.DoesNotContain(actions, a => a is "s3:BypassGovernanceRetention" or "s3:PutBucketObjectLockConfiguration" or "s3:DeleteBucket" or "s3:PutBucketPolicy");
        Assert.Equal("application/json", policy.MediaType);
        Assert.Equal("laganor-s3-corp-laganor-offsite-policy.json", policy.FileName);
    }

    [Fact]
    public void ALockedTargetMayAlsoSetRetentionOnNewObjects()
    {
        var policy = S3AccessPolicy.Describe(Read(json =>
        {
            json[S3Settings.ObjectLockModeSetting] = "compliance";
            json[S3Settings.ObjectLockDaysSetting] = 30;
        }));
        Assert.Contains("s3:PutObjectRetention", policy.Content, StringComparison.Ordinal);
        Assert.Contains(S3AccessPolicy.NoteNoBypass, policy.Notes);
    }

    [Theory]
    [InlineData("cn-north-1", "aws-cn")]
    [InlineData("us-gov-west-1", "aws-us-gov")]
    [InlineData("eu-west-1", "aws")]
    public void ThePartitionFollowsTheRegion(string region, string partition)
        => Assert.Equal(partition, S3AccessPolicy.PartitionOf(region));

    [Fact]
    public void TheDescriptionOffersOnlyRealStorageClassesAndTheObjectLockModes()
    {
        var description = new S3StorageProvider(TimeProvider.System).Description;
        Assert.Equal(StorageLockKind.ObjectLock, description.Protection.Kind);
        Assert.Equal(["compliance", "governance"], description.Protection.Modes);
        Assert.Equal(S3Settings.ObjectLockDaysSetting, description.Protection.DaysSetting);
        Assert.All(description.Transfer.StorageClasses.Where(c => c.Length > 0), c => Assert.True(S3Settings.Read(new StorageTarget
        {
            Id = "s3",
            Kind = "s3",
            Settings = new JsonObject
            {
                [S3Settings.RegionSetting] = "eu-central-1",
                [S3Settings.BucketSetting] = "abc",
                [S3Settings.AccessKeyIdSetting] = "a",
                [S3Settings.StorageClassSetting] = c,
            },
        }).Errors.Count == 0));
        Assert.Contains(description.Fields, f => f.Name == S3Settings.SecretAccessKeySecret && f.IsSecret);
        Assert.Contains(description.Fields, f => f.Name == S3Settings.ForcePathStyleSetting && f.Kind == StorageFieldKind.Switch);
    }

    [Fact]
    public void FactsAreReadFromTheBucketReport()
    {
        var facts = S3BackupStorage.Facts(new S3ProbeReport { BucketExists = true, Versioning = "Enabled", ObjectLockEnabled = true, DefaultRetention = "GOVERNANCE 30 days" });
        Assert.Equal(StorageVersioning.On, facts.Versioning);
        Assert.True(facts.LockEnabled);
        Assert.Equal("governance", facts.DefaultRetentionMode);
        Assert.Equal(30, facts.DefaultRetentionDays);
        Assert.Equal(730, S3BackupStorage.Facts(new S3ProbeReport { BucketExists = true, DefaultRetention = "COMPLIANCE 2 years" }).DefaultRetentionDays);
        Assert.Equal(S3Codes.BucketNotFound, S3BackupStorage.Facts(new S3ProbeReport { BucketExists = false }).ErrorCode);
    }

    [Fact]
    public void ALargeBackupIsCountedInParts()
    {
        var plan = S3PartPlan.For(16 * S3PartPlan.MiB, 96L * 1024 * 1024 * 1024);
        var parts = S3BackupStorage.PartsFor(plan, 96L * 1024 * 1024 * 1024);
        Assert.InRange(parts, 1, S3PartPlan.MaxParts);
    }
}

[Collection(MinioTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class MinioPreflightTests(MinioFixture minio)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Task<PreflightReport> RunAsync(JsonObject settings, long? largest = null)
        => StoragePreflight.RunAsync(
            new S3StorageProvider(TimeProvider.System),
            MinioFixture.Target(settings),
            new S3StorageProviderTests.Secrets { [S3Settings.SecretAccessKeySecret] = minio.SecretKey },
            TimeProvider.System,
            new StoragePreflightOptions { LargestBackupBytes = largest },
            cancellationToken: Token);

    [Fact]
    public async Task ThePreflightOfAPlainBucketPassesAndWarnsAboutTheRootKey()
    {
        var bucket = await minio.CreateBucketAsync();
        var report = await RunAsync(minio.Settings(bucket, "console"), largest: 96L * 1024 * 1024 * 1024);
        Assert.Contains(report.Checks, c => c.Kind == StorageCheckKinds.WriteReadDelete && c.Status == CheckStatus.Ok && c.Arguments![StorageCheckArguments.Bytes] == "1048576");
        Assert.Contains(report.Checks, c => c.Kind == StorageCheckKinds.Protection && c.Finding == StorageFindings.ProtectionOff);
        var large = Assert.Single(report.Checks, c => c.Kind == StorageCheckKinds.LargeUploads);
        Assert.Equal(StorageFindings.LargeUploadsFits, large.Finding);
        Assert.Contains(report.Checks, c => c.Kind == StorageCheckKinds.Clock && c.Status == CheckStatus.Ok);
        var permissions = Assert.Single(report.Checks, c => c.Kind == StorageCheckKinds.Permissions);
        Assert.Equal(CheckStatus.Warning, permissions.Status);
        Assert.Contains(S3Findings.ReasonListBuckets, permissions.Arguments![StorageCheckArguments.Reasons], StringComparison.Ordinal);
        Assert.Equal(0, report.Errors);
        Assert.Empty(await minio.OpenUploadsAsync(bucket));
    }

    [Fact]
    public async Task ALockedBucketIsTestedWithAShortLockThatHolds()
    {
        var bucket = await minio.CreateBucketAsync(objectLock: true);
        var settings = minio.Settings(bucket, "locked");
        settings[S3Settings.ObjectLockModeSetting] = "governance";
        settings[S3Settings.ObjectLockDaysSetting] = 1;
        var report = await RunAsync(settings);
        Assert.Contains(report.Checks, c => c.Kind == StorageCheckKinds.Protection && c.Finding == S3Findings.LockEnabled);
        Assert.Contains(report.Checks, c => c.Kind == StorageCheckKinds.LockTest && c.Status == CheckStatus.Ok && c.Finding == StorageFindings.LockHolds);
        Assert.Equal(0, report.Errors);
    }

    [Fact]
    public async Task LockingABucketWithoutObjectLockIsAFailedCheck()
    {
        var settings = minio.Settings(await minio.CreateBucketAsync(), "nolock");
        settings[S3Settings.ObjectLockModeSetting] = "compliance";
        settings[S3Settings.ObjectLockDaysSetting] = 30;
        var report = await RunAsync(settings);
        Assert.Contains(report.Checks, c => c.Status == CheckStatus.Error && (c.Finding == StorageFindings.LockNotEnabled || c.Arguments?.GetValueOrDefault(StorageCheckArguments.Code) == S3Codes.ObjectLockNotEnabled));
    }

    [Fact]
    public async Task TheProtectionFactsComeFromTheRealBucket()
    {
        var bucket = await minio.CreateBucketAsync(objectLock: true, defaultRetentionDays: 3);
        await using var storage = (S3BackupStorage)minio.Create(minio.Settings(bucket));
        var facts = await storage.ReadProtectionAsync(Token);
        Assert.True(facts.Supported);
        Assert.True(facts.LockEnabled);
        Assert.Equal(StorageVersioning.On, facts.Versioning);
        Assert.Equal("governance", facts.DefaultRetentionMode);
        Assert.Equal(3, facts.DefaultRetentionDays);
        var plain = await ((S3BackupStorage)minio.Create(minio.Settings(await minio.CreateBucketAsync()))).ReadProtectionAsync(Token);
        Assert.False(plain.LockEnabled);
        Assert.Equal(StorageVersioning.Off, plain.Versioning);
    }

    [Fact]
    public async Task UploadsCarryTheConfiguredLockAndRetentionWaitsForIt()
    {
        var bucket = await minio.CreateBucketAsync(objectLock: true);
        var settings = minio.Settings(bucket, "applied");
        settings[S3Settings.ObjectLockModeSetting] = "governance";
        settings[S3Settings.ObjectLockDaysSetting] = 1;
        await using var storage = minio.Create(settings);
        var stored = await storage.PutAsync("db/a/data.enc", new MemoryStream([1, 2, 3]), cancellationToken: Token);
        Assert.NotNull(stored.RetainUntilUtc);
        Assert.True(stored.RetainUntilUtc > DateTimeOffset.UtcNow.AddHours(23));
        var refused = await Assert.ThrowsAsync<StorageException>(() => storage.DeleteAsync("db/a/data.enc", Token));
        Assert.Equal(StorageErrorKind.ImmutableRefused, refused.Kind);
        Assert.NotNull(refused.RetainUntilUtc);
    }

    [Fact]
    public void TheSerializedPolicyIsValidJson()
        => Assert.NotNull(JsonDocument.Parse(S3AccessPolicy.Describe(S3Settings.Read(MinioFixture.Target(minio.Settings("abc"))).Settings!).Content));
}
