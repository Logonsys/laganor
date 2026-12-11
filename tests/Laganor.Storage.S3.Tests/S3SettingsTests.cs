using System.Text.Json.Nodes;
using Laganor.Core.Diagnostics;
using Laganor.Core.Storage;
using Xunit;

namespace Laganor.Storage.S3.Tests;

public sealed class S3SettingsTests
{
    public static StorageTarget Target(JsonObject settings) => new()
    {
        Id = "offsite",
        Name = "Offsite",
        Kind = S3StorageProvider.ProviderKind,
        Settings = settings,
    };

    public static JsonObject Minimal() => new()
    {
        [S3Settings.RegionSetting] = "eu-central-1",
        [S3Settings.BucketSetting] = "laganor-backups",
        [S3Settings.AccessKeyIdSetting] = "AKIDEXAMPLE",
    };

    [Fact]
    public void MinimalAwsSettingsAreValidWithSafeDefaults()
    {
        var result = S3Settings.Read(Target(Minimal()));

        Assert.Empty(result.Errors);
        Assert.Empty(result.Warnings);
        var settings = Assert.IsType<S3Settings>(result.Settings);
        Assert.Null(settings.Endpoint);
        Assert.Equal("eu-central-1", settings.Region);
        Assert.Equal("", settings.KeyPrefix);
        Assert.Equal(S3Authentication.AccessKey, settings.Authentication);
        Assert.False(settings.ForcePathStyle);
        Assert.True(settings.VerifyTls);
        Assert.Equal(16 * S3PartPlan.MiB, settings.PartSizeBytes);
        Assert.Equal(4, settings.UploadConcurrency);
        Assert.Equal(TimeSpan.FromSeconds(600), settings.RequestTimeout);
        Assert.Equal(S3ObjectLockMode.None, settings.ObjectLockMode);
        Assert.Null(settings.ObjectLockPeriod);
        Assert.Equal(S3ChecksumMode.Sha256, settings.ChecksumMode);
        Assert.Equal(S3VersionedDelete.AllVersions, settings.VersionedDelete);
        Assert.Equal(S3ServerSideEncryption.None, settings.ServerSideEncryption);
    }

    [Fact]
    public void EveryOptionIsRead()
    {
        var json = new JsonObject
        {
            [S3Settings.EndpointSetting] = "https:" + "/" + "/minio.example.test:9000",
            [S3Settings.RegionSetting] = "local",
            [S3Settings.BucketSetting] = "backups",
            [S3Settings.PrefixSetting] = "laganor/prod",
            [S3Settings.AccessKeyIdSetting] = "laganor",
            [S3Settings.ForcePathStyleSetting] = false,
            [S3Settings.StorageClassSetting] = "STANDARD_IA",
            [S3Settings.ServerSideEncryptionSetting] = "sse-kms",
            [S3Settings.KmsKeyIdSetting] = "alias/laganor",
            [S3Settings.PartSizeMiBSetting] = 64,
            [S3Settings.UploadConcurrencySetting] = 8,
            [S3Settings.RequestTimeoutSecondsSetting] = 120,
            [S3Settings.ObjectLockModeSetting] = "compliance",
            [S3Settings.ObjectLockDaysSetting] = 30,
            [S3Settings.ChecksumModeSetting] = "md5",
            [S3Settings.VersionedDeleteSetting] = "delete-marker",
        };

        var result = S3Settings.Read(Target(json));

        Assert.Empty(result.Errors);
        var settings = result.Settings!;
        Assert.Equal(new Uri("https:" + "/" + "/minio.example.test:9000"), settings.Endpoint);
        Assert.Equal("laganor/prod/", settings.KeyPrefix);
        Assert.False(settings.ForcePathStyle);
        Assert.Equal("STANDARD_IA", settings.StorageClass);
        Assert.Equal(S3ServerSideEncryption.Kms, settings.ServerSideEncryption);
        Assert.Equal("alias/laganor", settings.KmsKeyId);
        Assert.Equal(64 * S3PartPlan.MiB, settings.PartSizeBytes);
        Assert.Equal(8, settings.UploadConcurrency);
        Assert.Equal(TimeSpan.FromMinutes(2), settings.RequestTimeout);
        Assert.Equal(S3ObjectLockMode.Compliance, settings.ObjectLockMode);
        Assert.Equal(TimeSpan.FromDays(30), settings.ObjectLockPeriod);
        Assert.Equal(S3ChecksumMode.Md5, settings.ChecksumMode);
        Assert.Equal(S3VersionedDelete.DeleteMarker, settings.VersionedDelete);
    }

    [Fact]
    public void ACustomEndpointDefaultsToPathStyleAndTheDefaultRegion()
    {
        var json = new JsonObject
        {
            [S3Settings.EndpointSetting] = "https:" + "/" + "/s3.example.test",
            [S3Settings.BucketSetting] = "backups",
            [S3Settings.AccessKeyIdSetting] = "id",
        };

        var settings = S3Settings.Read(Target(json)).Settings!;

        Assert.True(settings.ForcePathStyle);
        Assert.Equal(S3Settings.DefaultRegion, settings.Region);
    }

    public static TheoryData<string, JsonNode?, string> InvalidValues => new()
    {
        { S3Settings.EndpointSetting, "ftp:" + "/" + "/host", S3Codes.SettingInvalid },
        { S3Settings.EndpointSetting, "https:" + "/" + "/user:pw@host", S3Codes.SettingInvalid },
        { S3Settings.EndpointSetting, "https:" + "/" + "/host/path", S3Codes.SettingInvalid },
        { S3Settings.EndpointSetting, "not a url", S3Codes.SettingInvalid },
        { S3Settings.RegionSetting, "EU Central", S3Codes.SettingInvalid },
        { S3Settings.BucketSetting, "Upper", S3Codes.SettingInvalid },
        { S3Settings.BucketSetting, "ab", S3Codes.SettingInvalid },
        { S3Settings.BucketSetting, "a..b", S3Codes.SettingInvalid },
        { S3Settings.BucketSetting, 42, S3Codes.SettingInvalid },
        { S3Settings.PrefixSetting, "/leading", S3Codes.SettingInvalid },
        { S3Settings.PrefixSetting, "a/" + "/b", S3Codes.SettingInvalid },
        { S3Settings.PrefixSetting, "a/../b", S3Codes.SettingInvalid },
        { S3Settings.AuthenticationSetting, "anonymous", S3Codes.SettingInvalid },
        { S3Settings.AccessKeyIdSetting, "has space", S3Codes.SettingInvalid },
        { S3Settings.ForcePathStyleSetting, "yes", S3Codes.SettingInvalid },
        { S3Settings.VerifyTlsSetting, 1, S3Codes.SettingInvalid },
        { S3Settings.StorageClassSetting, "standard", S3Codes.SettingInvalid },
        { S3Settings.ServerSideEncryptionSetting, "aes", S3Codes.SettingInvalid },
        { S3Settings.PartSizeMiBSetting, 4, S3Codes.SettingInvalid },
        { S3Settings.PartSizeMiBSetting, 2001, S3Codes.SettingInvalid },
        { S3Settings.PartSizeMiBSetting, 5.5, S3Codes.SettingInvalid },
        { S3Settings.UploadConcurrencySetting, 0, S3Codes.SettingInvalid },
        { S3Settings.UploadConcurrencySetting, 17, S3Codes.SettingInvalid },
        { S3Settings.RequestTimeoutSecondsSetting, 5, S3Codes.SettingInvalid },
        { S3Settings.ObjectLockModeSetting, "legal-hold", S3Codes.SettingInvalid },
        { S3Settings.ChecksumModeSetting, "crc32", S3Codes.SettingInvalid },
        { S3Settings.VersionedDeleteSetting, "keep", S3Codes.SettingInvalid },
        { "bucketName", "x", S3Codes.UnknownSetting },
    };

    [Theory]
    [MemberData(nameof(InvalidValues))]
    public void InvalidValuesAreReportedAtTheirField(string setting, JsonNode? value, string code)
    {
        var json = Minimal();
        json[setting] = value;

        var result = S3Settings.Read(Target(json));

        Assert.Null(result.Settings);
        Assert.Contains(new StorageDiagnostic(code, $"settings.{setting}"), result.Errors);
    }

    [Fact]
    public void BucketAndRegionAreRequiredForAws()
    {
        var result = S3Settings.Read(Target(new JsonObject { [S3Settings.AccessKeyIdSetting] = "id" }));

        Assert.Contains(new StorageDiagnostic(S3Codes.BucketRequired, "settings.bucket"), result.Errors);
        Assert.Contains(new StorageDiagnostic(S3Codes.RegionRequired, "settings.region"), result.Errors);
    }

    [Fact]
    public void AnAccessKeyIdIsRequiredUnlessAmbientCredentialsAreChosenExplicitly()
    {
        var withoutKey = Minimal();
        withoutKey.Remove(S3Settings.AccessKeyIdSetting);
        var ambient = (JsonObject)withoutKey.DeepClone();
        ambient[S3Settings.AuthenticationSetting] = "ambient";
        var ambientWithKey = (JsonObject)ambient.DeepClone();
        ambientWithKey[S3Settings.AccessKeyIdSetting] = "AKIDEXAMPLE";

        Assert.Contains(new StorageDiagnostic(S3Codes.AccessKeyIdRequired, "settings.accessKeyId"), S3Settings.Read(Target(withoutKey)).Errors);
        Assert.Equal(S3Authentication.Ambient, S3Settings.Read(Target(ambient)).Settings!.Authentication);
        Assert.Contains(new StorageDiagnostic(S3Codes.AccessKeyIdNotAllowed, "settings.accessKeyId"), S3Settings.Read(Target(ambientWithKey)).Errors);
    }

    [Fact]
    public void KmsNeedsAKeyIdAndOtherModesRefuseOne()
    {
        var kms = Minimal();
        kms[S3Settings.ServerSideEncryptionSetting] = "sse-kms";
        var sseS3 = Minimal();
        sseS3[S3Settings.ServerSideEncryptionSetting] = "sse-s3";
        sseS3[S3Settings.KmsKeyIdSetting] = "alias/x";

        Assert.Contains(new StorageDiagnostic(S3Codes.KmsKeyIdRequired, "settings.kmsKeyId"), S3Settings.Read(Target(kms)).Errors);
        Assert.Contains(new StorageDiagnostic(S3Codes.KmsKeyIdNotAllowed, "settings.kmsKeyId"), S3Settings.Read(Target(sseS3)).Errors);
    }

    [Fact]
    public void ObjectLockNeedsDaysAndNoLockRefusesThem()
    {
        var mode = Minimal();
        mode[S3Settings.ObjectLockModeSetting] = "governance";
        var days = Minimal();
        days[S3Settings.ObjectLockDaysSetting] = 7;
        var tooLong = Minimal();
        tooLong[S3Settings.ObjectLockModeSetting] = "governance";
        tooLong[S3Settings.ObjectLockDaysSetting] = S3Settings.MaxObjectLockDays + 1;

        Assert.Contains(new StorageDiagnostic(S3Codes.ObjectLockDaysRequired, "settings.objectLockDays"), S3Settings.Read(Target(mode)).Errors);
        Assert.Contains(new StorageDiagnostic(S3Codes.ObjectLockDaysNotAllowed, "settings.objectLockDays"), S3Settings.Read(Target(days)).Errors);
        Assert.Contains(new StorageDiagnostic(S3Codes.SettingInvalid, "settings.objectLockDays"), S3Settings.Read(Target(tooLong)).Errors);
    }

    [Fact]
    public void DisablingTlsVerificationAndPlainHttpAreWarningsNotErrors()
    {
        var json = Minimal();
        json[S3Settings.VerifyTlsSetting] = false;
        json[S3Settings.EndpointSetting] = "http:" + "/" + "/minio.lan:9000";

        var result = S3Settings.Read(Target(json));

        Assert.Empty(result.Errors);
        Assert.False(result.Settings!.VerifyTls);
        Assert.Equal(
            [
                new StorageDiagnostic(S3Codes.TlsVerificationDisabled, "settings.verifyTls", DiagnosticSeverity.Warning),
                new StorageDiagnostic(S3Codes.EndpointNotEncrypted, "settings.endpoint", DiagnosticSeverity.Warning),
            ],
            result.Warnings);
        Assert.Equal(result.Warnings, S3StorageProvider.Warnings(Target(json)));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("a", "a/")]
    [InlineData("a/b/", "a/b/")]
    [InlineData("/a", null)]
    [InlineData("a/" + "/b", null)]
    public void PrefixesAreNormalizedToEndWithASeparator(string prefix, string? expected)
        => Assert.Equal(expected, S3Settings.NormalizePrefix(prefix));

    [Fact]
    public void SettingNamesAreNotMistakenForSecrets()
    {
        var json = Minimal();
        json[S3Settings.KmsKeyIdSetting] = "alias/x";
        json[S3Settings.ServerSideEncryptionSetting] = "sse-kms";
        json[S3Settings.AuthenticationSetting] = "access-key";

        Assert.Empty(StorageTargetRules.Validate(Target(json)));
        Assert.All(
            [S3Settings.EndpointSetting, S3Settings.AccessKeyIdSetting, S3Settings.AuthenticationSetting, S3Settings.KmsKeyIdSetting, S3Settings.VerifyTlsSetting],
            name => Assert.False(StorageTargetRules.LooksLikeSecretName(name), name));
    }
}
