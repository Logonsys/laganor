using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Laganor.Core.Storage;
using Xunit;

namespace Laganor.Storage.GoogleDrive.Tests;

public sealed class GoogleDriveBehaviourTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task UsesTheConfiguredFolderInTheDriveRootOnlyAndMergesDuplicateFolders()
    {
        var drive = new FakeDrive();
        var elsewhere = drive.AddFolder("Elsewhere", "root");
        var stray = drive.AddFolder("Laganor", elsewhere.Id);
        drive.AddFile("old.bak", stray.Id, [1]);
        var first = drive.AddFolder("Laganor", "root", created: 1);
        var second = drive.AddFolder("Laganor", "root", created: 2);
        drive.AddFile("a.bak", first.Id, [1, 2]);
        drive.AddFile("b.bak", second.Id, [3]);
        await using var storage = GoogleDriveFakeContractTests.Create(drive, new JsonObject { ["account"] = "my-drive", ["clientId"] = "client-1", ["folder"] = "Laganor" });

        var keys = await Keys(storage, "");
        await storage.PutAsync("c.bak", new MemoryStream([9]), cancellationToken: Token);

        Assert.Equal(["a.bak", "b.bak"], keys);
        Assert.Equal(first.Id, drive.Live.Single(i => i.Name == "c.bak").Parents[0]);
        Assert.Null(await storage.StatAsync("old.bak", Token));
    }

    [Fact]
    public async Task ReadsTheNewestOfTwoFilesWithTheSameName()
    {
        var drive = new FakeDrive();
        var folder = drive.AddFolder("Laganor", "root");
        drive.AddFile("x.bak", folder.Id, [1], created: 50);
        drive.AddFile("x.bak", folder.Id, [2, 2], created: 60);
        await using var storage = GoogleDriveFakeContractTests.Create(drive, new JsonObject { ["account"] = "my-drive", ["clientId"] = "client-1", ["folder"] = "Laganor" });

        var stat = await storage.StatAsync("x.bak", Token);

        Assert.Equal(2, stat!.SizeBytes);
        Assert.Single(await Keys(storage, ""));
    }

    [Fact]
    public async Task TrashModeMovesDeletedBackupsToTheTrash()
    {
        var drive = new FakeDrive();
        await using var storage = GoogleDriveFakeContractTests.Create(drive, new JsonObject { ["account"] = "my-drive", ["clientId"] = "client-1", ["deleteMode"] = "trash" });
        await storage.PutAsync("db/full.bak", new MemoryStream([1, 2, 3]), cancellationToken: Token);

        Assert.True(await storage.DeleteAsync("db/full.bak", Token));

        Assert.Equal("full.bak", Assert.Single(drive.Trashed).Name);
        Assert.Null(await storage.StatAsync("db/full.bak", Token));
    }

    [Fact]
    public async Task ProbeNamesTheMissingDeleteRightInASharedDrive()
    {
        var drive = new FakeDrive { DriveId = "0AShared", ForbidPermanentDelete = true };
        await using var storage = GoogleDriveFakeContractTests.Create(
            drive,
            new JsonObject { ["account"] = "shared-drive", ["sharedDriveId"] = "0AShared" },
            new Dictionary<string, string> { ["service-account-key"] = ServiceAccountJson(out _) });

        var result = await storage.ProbeAsync(Token);

        Assert.True(result.CanWrite);
        Assert.False(result.CanDelete);
        Assert.Equal(GoogleDriveCodes.CannotDelete, result.ErrorCode);
        Assert.Null(result.FreeBytes);
    }

    [Fact]
    public async Task ProbeReportsAMissingSharedDrive()
    {
        var drive = new FakeDrive { DriveId = "0AOther" };
        await using var storage = GoogleDriveFakeContractTests.Create(
            drive,
            new JsonObject { ["account"] = "shared-drive", ["sharedDriveId"] = "0AMissing" },
            new Dictionary<string, string> { ["service-account-key"] = ServiceAccountJson(out _) });

        var result = await storage.ProbeAsync(Token);

        Assert.Equal(GoogleDriveCodes.SharedDriveNotFound, result.ErrorCode);
    }

    [Fact]
    public async Task ProbeReportsFreeSpaceAndLeavesNothingBehind()
    {
        var drive = new FakeDrive { QuotaLimit = 10_000_000 };
        await using var storage = GoogleDriveFakeContractTests.Create(drive);

        var result = await storage.ProbeAsync(Token);

        Assert.True(result.Succeeded, result.ErrorCode);
        Assert.Equal(10_000_000, result.FreeBytes);
        Assert.DoesNotContain(drive.Live, i => i.MimeType != FakeDrive.Folder);
    }

    [Fact]
    public async Task AnUploadThatDriveStoredDifferentlyIsRemovedAndFails()
    {
        var drive = new FakeDrive { CorruptUploads = true };
        await using var storage = GoogleDriveFakeContractTests.Create(drive);

        var failure = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("x.bak", new MemoryStream([1, 2, 3]), cancellationToken: Token));

        Assert.Equal(StorageErrorCodes.IntegrityMismatch, failure.Code);
        Assert.DoesNotContain(drive.Live, i => i.Name == "x.bak");
    }

    [Fact]
    public async Task AnExpiredAuthorizationSaysToConnectTheAccountAgain()
    {
        var drive = new FakeDrive { RefreshToken = "another" };
        await using var storage = GoogleDriveFakeContractTests.Create(drive);

        var result = await storage.ProbeAsync(Token);

        Assert.Equal(GoogleDriveCodes.AuthorizationExpired, result.ErrorCode);
        Assert.True(result.Reachable);
    }

    [Fact]
    public async Task AnUnconnectedAccountFailsAtFirstUseWithItsOwnCode()
    {
        await using var storage = GoogleDriveFakeContractTests.Create(new FakeDrive(), secrets: []);

        var result = await storage.ProbeAsync(Token);

        Assert.Equal(GoogleDriveCodes.NotAuthorized, result.ErrorCode);
    }

    [Fact]
    public async Task RateLimitsAreRetriedAndAFullDriveIsNot()
    {
        var drive = new FakeDrive();
        var limited = 2;
        drive.Intercept = request => request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/drive/v3/files" && Interlocked.Decrement(ref limited) >= 0
            ? FakeDrive.Error(HttpStatusCode.Forbidden, "userRateLimitExceeded")
            : null;
        await using var storage = GoogleDriveFakeContractTests.Create(drive);

        Assert.Empty(await Keys(storage, ""));

        drive.Intercept = request => request.RequestUri!.AbsolutePath == "/upload/drive/v3/files" ? FakeDrive.Error(HttpStatusCode.Forbidden, "storageQuotaExceeded") : null;
        var failure = await Assert.ThrowsAsync<StorageException>(() => storage.PutAsync("x.bak", new MemoryStream([1]), cancellationToken: Token));
        Assert.Equal(GoogleDriveCodes.QuotaExceeded, failure.Code);
        Assert.Equal(StorageErrorKind.Permanent, failure.Kind);
    }

    [Theory]
    [InlineData(403, "storageQuotaExceeded", "The user's Drive storage quota has been exceeded.", GoogleDriveCodes.QuotaExceeded)]
    [InlineData(403, "storageQuotaExceeded", "Service Accounts do not have storage quota.", GoogleDriveCodes.ServiceAccountNoQuota)]
    [InlineData(403, "uploadLimitExceeded", "", GoogleDriveCodes.DailyUploadLimit)]
    [InlineData(403, "insufficientFilePermissions", "", GoogleDriveCodes.AccessDenied)]
    [InlineData(403, "accessNotConfigured", "", GoogleDriveCodes.AccessDenied)]
    [InlineData(429, null, "", GoogleDriveCodes.RateLimited)]
    [InlineData(503, null, "", GoogleDriveCodes.RateLimited)]
    [InlineData(400, null, "", GoogleDriveCodes.RequestFailed)]
    public void MapsDriveErrorsToCodes(int status, string? reason, string message, string code)
        => Assert.Equal(code, GoogleDriveApi.MapError((HttpStatusCode)status, reason, DriveOperation.Write, message).Code);

    [Fact]
    public void MapsAMissingDeleteRightOnlyForDeletes()
        => Assert.Equal(GoogleDriveCodes.CannotDelete, GoogleDriveApi.MapError(HttpStatusCode.Forbidden, "insufficientFilePermissions", DriveOperation.Delete, "").Code);

    [Fact]
    public void AuthorizationAddressAsksForOfflineFileAccessWithPkce()
    {
        var provider = new GoogleDriveStorageProvider(TimeProvider.System, new HttpClient(new FakeDrive()));
        var target = Target(new JsonObject { ["account"] = "my-drive", ["clientId"] = "client-1" });

        var noSecret = Assert.Throws<StorageException>(() => provider.BuildAuthorizationUri(target, new GoogleDriveFakeContractTests.Secrets([]), new StorageAuthorizationRequest("x", "s", "c")));
        Assert.Equal(GoogleDriveCodes.ClientSecretRequired, noSecret.Code);
        var uri = provider.BuildAuthorizationUri(target, new GoogleDriveFakeContractTests.Secrets(new() { ["client-secret"] = "secret-1" }), new StorageAuthorizationRequest("http:" + "/" + "/localhost:8482/api/v1/storage/google-drive/callback", "state-1", "challenge-1"));
        var query = uri.Query.TrimStart('?').Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));

        Assert.Equal("accounts.google.com", uri.Host);
        Assert.Equal("client-1", query["client_id"]);
        Assert.Equal(GoogleEndpoints.DriveFileScope, query["scope"]);
        Assert.Equal("offline", query["access_type"]);
        Assert.Equal("consent", query["prompt"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("challenge-1", query["code_challenge"]);
        Assert.Equal("state-1", query["state"]);
        Assert.True(provider.NeedsAuthorization(target));
        Assert.False(provider.NeedsAuthorization(Target(new JsonObject { ["account"] = "shared-drive", ["sharedDriveId"] = "0AShared" })));
    }

    [Fact]
    public async Task RedeemingTheCodeReturnsTheRefreshTokenAndTheAccount()
    {
        var drive = new FakeDrive { Email = "emre@example.test" };
        var provider = new GoogleDriveStorageProvider(TimeProvider.System, new HttpClient(drive));
        var target = Target(new JsonObject { ["account"] = "my-drive", ["clientId"] = "client-1" });

        var grant = await provider.RedeemAsync(target, new GoogleDriveFakeContractTests.Secrets(new() { ["client-secret"] = "secret-1" }), "code-1", "http:" + "/" + "/localhost/cb", "verifier-1", Token);

        Assert.Equal(GoogleDriveSettings.RefreshTokenSecret, grant.SecretName);
        Assert.Equal("refresh-issued", grant.SecretValue);
        Assert.Equal("emre@example.test", grant.Settings[GoogleDriveSettings.AuthorizedAccountSetting]);
        var request = drive.TokenRequests.First(r => r["grant_type"] == "authorization_code");
        Assert.Equal("verifier-1", request["code_verifier"]);
        Assert.Equal("secret-1", request["client_secret"]);
        Assert.Equal("code-1", request["code"]);
    }

    [Fact]
    public async Task ServiceAccountSignsAnAssertionGoogleCanVerify()
    {
        var drive = new FakeDrive { DriveId = "0AShared" };
        var json = ServiceAccountJson(out var rsa);
        using (rsa)
        {
            await using var storage = GoogleDriveFakeContractTests.Create(drive, new JsonObject { ["account"] = "shared-drive", ["sharedDriveId"] = "0AShared" }, new() { ["service-account-key"] = json });

            await storage.PutAsync("x.bak", new MemoryStream([1]), cancellationToken: Token);

            var assertion = drive.TokenRequests.Single()["assertion"].Split('.');
            var claims = JsonNode.Parse(Decode(assertion[1]))!;
            Assert.Equal("backup@project.iam.gserviceaccount.com", claims["iss"]!.GetValue<string>());
            Assert.Equal(GoogleEndpoints.DriveScope, claims["scope"]!.GetValue<string>());
            Assert.Equal(GoogleEndpoints.Token, claims["aud"]!.GetValue<string>());
            Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes(assertion[0] + "." + assertion[1]), Decode(assertion[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            Assert.Equal("0AShared", drive.Live.Single(i => i.Name == "Laganor").Parents[0]);
        }
    }

    [Fact]
    public void AServiceAccountKeyIsCheckedAndNeverPrinted()
    {
        var json = ServiceAccountJson(out var rsa);
        rsa.Dispose();

        var key = ServiceAccountKey.Parse(json);

        Assert.NotNull(key);
        Assert.DoesNotContain("PRIVATE", key.ToString(), StringComparison.Ordinal);
        Assert.Null(ServiceAccountKey.Parse("""{"type":"authorized_user"}"""));
        Assert.Null(ServiceAccountKey.Parse("""{"type":"service_account","client_email":"a@b","private_key":"not a key"}"""));
        Assert.Null(ServiceAccountKey.Parse("not json"));
    }

    [Fact]
    public async Task ChecksWarnAboutAFolderSharedWithAnyone()
    {
        var drive = new FakeDrive();
        await using var storage = GoogleDriveFakeContractTests.Create(drive);
        await storage.PutAsync("x.bak", new MemoryStream([1]), cancellationToken: Token);
        drive.AddPermission(drive.Live.Single(i => i.Name == "tests").Id, "anyone");
        var report = new Laganor.Core.Preflight.PreflightReportBuilder();
        var probe = await storage.ProbeAsync(Token);

        await ((IStorageInspector)storage).InspectAsync(new StorageInspectionContext(Target(new JsonObject()), probe), report, Token);

        var permissions = report.Checks.Single(c => c.Kind == StorageCheckKinds.Permissions);
        Assert.Contains(GoogleDriveCodes.ReasonAnyone, permissions.Arguments![StorageCheckArguments.Reasons], StringComparison.Ordinal);
    }

    private static StorageTarget Target(JsonObject settings) => new() { Id = "drive", Kind = GoogleDriveStorageProvider.ProviderKind, Settings = settings };

    private static async Task<List<string>> Keys(IBackupStorage storage, string prefix)
    {
        var keys = new List<string>();
        await foreach (var item in storage.ListAsync(prefix, Token))
        {
            keys.Add(item.Key);
        }

        return keys;
    }

    private static string ServiceAccountJson(out RSA rsa)
    {
        rsa = RSA.Create(2048);
        return new JsonObject
        {
            ["type"] = "service_account",
            ["client_email"] = "backup@project.iam.gserviceaccount.com",
            ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(),
        }.ToJsonString();
    }

    private static byte[] Decode(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '='));
    }
}
