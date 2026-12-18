using System.Net;
using System.Text.Json;
using Laganor.Core.Configuration;
using Laganor.Core.Platform;
using Laganor.Core.Preflight;
using Laganor.Core.Secrets;
using Laganor.Core.Storage;
using Laganor.Server.Drafts;
using Laganor.Server.Targets;
using Laganor.Storage.Contract;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Laganor.Server.Tests;

internal sealed class WarningStorageProvider : IStorageProvider
{
    public const string ProviderKind = "warning";

    public string Kind => ProviderKind;

    public StorageCapabilities Capabilities => InMemoryStorageProvider.DefaultCapabilities;

    public IReadOnlyList<string> SecretNames => ["token"];

    public IReadOnlyList<SettingDescriptor> Settings => [new("bucket", SettingType.Text)];

    public IReadOnlyList<StorageDiagnostic> Validate(StorageTarget target) => [];

    public IBackupStorage Create(StorageTarget target, IStorageSecretSource secrets)
        => new WarningStorage(secrets.GetString("token"));

    private sealed class WarningStorage(string? token) : IBackupStorage, IStorageInspector
    {
        private readonly InMemoryBackupStorage _inner = new();

        public StorageCapabilities Capabilities => _inner.Capabilities;

        public Task<StoredObject> PutAsync(string key, Stream content, StoragePutOptions? options = null, CancellationToken cancellationToken = default)
            => _inner.PutAsync(key, content, options, cancellationToken);

        public Task<Stream> OpenReadAsync(string key, long offset = 0, CancellationToken cancellationToken = default) => _inner.OpenReadAsync(key, offset, cancellationToken);

        public Task<StoredObject?> StatAsync(string key, CancellationToken cancellationToken = default) => _inner.StatAsync(key, cancellationToken);

        public IAsyncEnumerable<StoredObject> ListAsync(string prefix, CancellationToken cancellationToken = default) => _inner.ListAsync(prefix, cancellationToken);

        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => _inner.DeleteAsync(key, cancellationToken);

        public Task<StorageProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(token == "right"
                ? new StorageProbeResult { Reachable = true, CanWrite = true, CanRead = true, CanDelete = true, ProbeBytes = 1024 * 1024 }
                : StorageProbeResult.Failed(StorageErrorCodes.AuthenticationFailed, "refused", reachable: true));

        public ValueTask DisposeAsync() => _inner.DisposeAsync();

        public Task<StorageProtectionFacts> ReadProtectionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new StorageProtectionFacts { Supported = true, Reachable = true, Versioning = StorageVersioning.On, LockEnabled = true });

        public Task InspectAsync(StorageInspectionContext context, PreflightReportBuilder report, CancellationToken cancellationToken = default)
        {
            StoragePreflight.AddPermissions(report, "s3", ["s3.reason-list-buckets"], "s3.permissions-broad");
            return Task.CompletedTask;
        }
    }
}

internal sealed class TargetWorld : IAsyncDisposable
{
    private TargetWorld(LaganorFactory factory, ApiSession admin, string folder)
    {
        Factory = factory;
        Admin = admin;
        Folder = folder;
    }

    public LaganorFactory Factory { get; }

    public ApiSession Admin { get; }

    public string Folder { get; }

    public static async Task<TargetWorld> CreateAsync()
    {
        var factory = new LaganorFactory();
        factory.WithServices(services =>
        {
            services.AddSingleton<IStorageProvider>(new WarningStorageProvider());
            services.RemoveAll<IMachineFacts>();
            services.AddSingleton<IMachineFacts>(new FixedMachineFacts());
            services.RemoveAll<DraftSweeperOptions>();
            services.AddSingleton(new DraftSweeperOptions { FirstRun = TimeSpan.FromHours(1), Interval = TimeSpan.FromHours(1) });
        });
        var admin = await factory.CompleteSetupAsync();
        var folder = Path.Combine(Path.GetTempPath(), "laganor-tests", "targets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return new TargetWorld(factory, admin, folder);
    }

    public static object FolderDefinition(string root, string name = "NAS share", object? retention = null) => new
    {
        kind = "filesystem",
        name,
        settings = new Dictionary<string, object> { ["root"] = root, ["verifyReadBack"] = false },
        retention = retention ?? new { keepDaily = 7, keepWeekly = 5, keepMonthly = 12, keepYearly = 0 },
        bandwidthLimitBytesPerSecond = 40_000_000,
        bandwidthWindow = new { days = new[] { "monday", "tuesday", "wednesday", "thursday", "friday" }, from = "08:00", to = "18:00" },
        retry = new { maxAttempts = 6, initialDelaySeconds = 2, maxDelaySeconds = 60 },
    };

    public static object Warning(string token = "right", string name = "Warned") => new
    {
        kind = WarningStorageProvider.ProviderKind,
        name,
        settings = new Dictionary<string, object> { ["bucket"] = "b" },
        secrets = new Dictionary<string, string> { ["token"] = token },
        retention = new { keepDaily = 7, keepWeekly = 0, keepMonthly = 0, keepYearly = 0 },
    };

    public async Task<JsonElement> CreateDraftAsync(object definition)
    {
        using var response = await Admin.PostAsync("/api/v1/storage-target-drafts", definition);
        var body = await response.Body();
        Assert.True(response.StatusCode == HttpStatusCode.Created, body.ToString());
        return body;
    }

    public async Task<JsonElement> RunChecksAsync(string draftId)
    {
        using var response = await Admin.PostAsync($"/api/v1/storage-target-drafts/{draftId}/preflight");
        var operation = await response.Body();
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        JsonElement result = default;
        await LaganorFactory.WaitForAsync(async () =>
        {
            result = await Admin.JsonAsync("/api/v1/operations/" + operation.GetProperty("id").GetString());
            return result.GetProperty("state").GetString() != "running";
        });
        Assert.Equal("succeeded", result.GetProperty("state").GetString());
        return result.GetProperty("result");
    }

    public async ValueTask DisposeAsync()
    {
        Admin.Dispose();
        await Factory.DisposeAsync();
        try
        {
            Directory.Delete(Folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

public sealed class TargetDraftApiTests
{
    private static readonly string[] MondayOnly = ["monday"];

    [Fact]
    public async Task StorageKindsDescribeTheirFormsSoTheConsoleNeedsNoKindList()
    {
        await using var world = await TargetWorld.CreateAsync();

        var kinds = (await world.Admin.JsonAsync("/api/v1/storage-kinds")).EnumerateArray().ToList();
        var ordered = kinds.Select(k => k.GetProperty("kind").GetString()).Where(k => k is "filesystem" or "s3" or "azure-blob" or "sftp").ToList();
        Assert.Equal(["filesystem", "s3", "azure-blob", "sftp"], ordered);
        var s3 = kinds.Single(k => k.GetProperty("kind").GetString() == "s3").GetProperty("description");
        Assert.Equal("S3 compatible", s3.GetProperty("displayName").GetString());
        var secret = s3.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == "secret-access-key");
        Assert.Equal("Secret access key", secret.GetProperty("label").GetString());
        Assert.True(secret.GetProperty("secret").GetBoolean());
        Assert.Equal("object-lock", s3.GetProperty("protection").GetProperty("kind").GetString());
        Assert.Equal("Lock every backup written here (S3 Object Lock)", s3.GetProperty("protection").GetProperty("label").GetString());
        Assert.Equal(["Standard", "Standard-IA", "Intelligent-Tiering", "One Zone-IA", "Glacier Instant Retrieval"], s3.GetProperty("transfer").GetProperty("storageClasses").EnumerateArray().Select(c => c.GetProperty("label").GetString()));
        var sftp = kinds.Single(k => k.GetProperty("kind").GetString() == "sftp").GetProperty("description");
        Assert.True(sftp.GetProperty("verifiesHostKey").GetBoolean());
        Assert.Equal("none", sftp.GetProperty("protection").GetProperty("kind").GetString());
        Assert.NotNull(sftp.GetProperty("protection").GetProperty("alternative").GetString());

        world.Admin.Client.DefaultRequestHeaders.AcceptLanguage.Clear();
        world.Admin.Client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("tr");
        var localized = (await world.Admin.JsonAsync("/api/v1/storage-kinds")).EnumerateArray().Single(k => k.GetProperty("kind").GetString() == "filesystem");
        Assert.Equal("Klas\u00f6r veya a\u011f payla\u015f\u0131m\u0131", localized.GetProperty("description").GetProperty("displayName").GetString());
    }

    [Fact]
    public async Task ADraftKeepsItsSecretsInTheVaultNeverReturnsThemAndDeletingRemovesThem()
    {
        await using var world = await TargetWorld.CreateAsync();
        var draft = await world.CreateDraftAsync(new
        {
            kind = "s3",
            name = "Offsite S3",
            settings = new Dictionary<string, object> { ["region"] = "eu-central-1", ["bucket"] = "corp-laganor-offsite", ["prefix"] = "backup-01/", ["accessKeyId"] = "AKIAEXAMPLE" },
            secrets = new Dictionary<string, string> { ["secret-access-key"] = "very-secret-value-1" },
        });
        var id = draft.GetProperty("id").GetString()!;
        Assert.Equal("offsite-s3", draft.GetProperty("effectiveId").GetString());
        Assert.DoesNotContain("very-secret-value-1", draft.ToString(), StringComparison.Ordinal);
        Assert.Contains(draft.GetProperty("secrets").EnumerateArray(), s => s.GetProperty("name").GetString() == "secret-access-key" && s.GetProperty("set").GetBoolean());
        var vault = world.Factory.Service<ISecretStore>();
        Assert.Equal("very-secret-value-1", vault.GetString($"{TargetDraft.SecretPrefix}{id}-secret-access-key"));

        var fetched = await world.Admin.JsonAsync($"/api/v1/storage-target-drafts/{id}");
        Assert.DoesNotContain("very-secret-value-1", fetched.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(await world.Factory.AuditAsync(), r => (r.Detail ?? "").Contains("very-secret-value-1", StringComparison.Ordinal));

        using var policy = await world.Admin.GetAsync($"/api/v1/storage-target-drafts/{id}/access-policy");
        var body = await policy.Body();
        Assert.Equal("application/json", body.GetProperty("mediaType").GetString());
        Assert.Contains("arn:aws:s3:::corp-laganor-offsite/backup-01/" + "*", body.GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.NotEmpty(body.GetProperty("notes").EnumerateArray());

        using var deleted = await world.Admin.DeleteAsync($"/api/v1/storage-target-drafts/{id}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.DoesNotContain(vault.Names(), n => n.StartsWith(TargetDraft.SecretPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChangingTheKindForgetsSecretsTheNewKindDoesNotUse()
    {
        await using var world = await TargetWorld.CreateAsync();
        var draft = await world.CreateDraftAsync(TargetWorld.Warning());
        var id = draft.GetProperty("id").GetString()!;
        using var changed = await world.Admin.PutAsync($"/api/v1/storage-target-drafts/{id}", TargetWorld.FolderDefinition(world.Folder), null);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.DoesNotContain(world.Factory.Service<ISecretStore>().Names(), n => n.StartsWith(TargetDraft.SecretPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task InvalidDefinitionsAreRefusedField()
    {
        await using var world = await TargetWorld.CreateAsync();
        using var secret = await world.Admin.PostAsync("/api/v1/storage-target-drafts", new { kind = "s3", secrets = new Dictionary<string, string> { ["password"] = "x" } });
        Assert.Equal(HttpStatusCode.BadRequest, secret.StatusCode);
        Assert.Contains("api.secret-unknown", (await secret.Body()).ToString(), StringComparison.Ordinal);
        using var retention = await world.Admin.PostAsync("/api/v1/storage-target-drafts", new { kind = "filesystem", retention = new { keepDaily = 0, keepWeekly = 0, keepMonthly = 0, keepYearly = 0 } });
        Assert.Equal(HttpStatusCode.BadRequest, retention.StatusCode);
        using var window = await world.Admin.PostAsync("/api/v1/storage-target-drafts", new { kind = "filesystem", bandwidthLimitBytesPerSecond = 1_000_000, bandwidthWindow = new { days = MondayOnly, from = "8", to = "18:00" } });
        Assert.Equal(HttpStatusCode.BadRequest, window.StatusCode);
        Assert.Contains("bandwidthWindow.from", (await window.Body()).ToString(), StringComparison.Ordinal);
        using var unknown = await world.Admin.PostAsync("/api/v1/storage-target-drafts", new { kind = "tape" });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal(0, world.Factory.Service<TargetDraftStore>().Count);
    }

    [Fact]
    public async Task TheBackupsPerDayOfTheDailyRowTravelWithTheRuleAndAreRefusedOutOfRange()
    {
        await using var world = await TargetWorld.CreateAsync();
        var draft = await world.CreateDraftAsync(TargetWorld.FolderDefinition(world.Folder, retention: new { keepDaily = 7, keepPerDay = 3 }));

        var retention = draft.GetProperty("retention");
        Assert.Equal(7, retention.GetProperty("keepDaily").GetInt32());
        Assert.Equal(3, retention.GetProperty("keepPerDay").GetInt32());
        Assert.Equal(0, retention.GetProperty("keepWeekly").GetInt32());

        var plain = await world.CreateDraftAsync(TargetWorld.FolderDefinition(world.Folder, "Plain"));
        Assert.Equal(1, plain.GetProperty("retention").GetProperty("keepPerDay").GetInt32());

        using var none = await world.Admin.PostAsync("/api/v1/storage-target-drafts", new { kind = "filesystem", retention = new { keepDaily = 7, keepPerDay = 0 } });
        Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
        Assert.Contains("retention.keepPerDay", (await none.Body()).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFolderTargetIsTestedCheckedAndSavedWithItsTransferAndRetention()
    {
        await using var world = await TargetWorld.CreateAsync();
        var draft = await world.CreateDraftAsync(TargetWorld.FolderDefinition(world.Folder));
        var id = draft.GetProperty("id").GetString()!;
        Assert.Equal("target-draft.checks-not-run", draft.GetProperty("enableBlockedBy").GetString());

        using var test = await world.Admin.PostAsync($"/api/v1/storage-target-drafts/{id}/test-connection");
        var tested = await test.Body();
        Assert.True(tested.GetProperty("success").GetBoolean(), tested.ToString());
        Assert.Equal(1024 * 1024, tested.GetProperty("probeBytes").GetInt64());
        Assert.Empty(Directory.EnumerateFileSystemEntries(world.Folder));

        var protection = await world.Admin.JsonAsync($"/api/v1/storage-target-drafts/{id}/protection");
        Assert.False(protection.GetProperty("supported").GetBoolean());
        using var hostKey = await world.Admin.PostAsync($"/api/v1/storage-target-drafts/{id}/host-key");
        Assert.Equal("target-draft.host-key-not-supported", await hostKey.Code());

        var checks = await world.RunChecksAsync(id);
        var names = checks.GetProperty("checks").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
        Assert.Contains("Write, read back, delete", names);
        Assert.Contains("Protection against deletion", names);
        var roundTrip = checks.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("kind").GetString() == StorageCheckKinds.WriteReadDelete);
        Assert.StartsWith("1\u00A0MiB test object", roundTrip.GetProperty("detail").GetString(), StringComparison.Ordinal);

        using var saved = await world.Admin.PostAsync($"/api/v1/storage-target-drafts/{id}/save", new { enable = false });
        var target = await saved.Body();
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        Assert.Equal("nas-share", target.GetProperty("id").GetString());
        Assert.False(target.GetProperty("enabled").GetBoolean());
        Assert.Equal(7, target.GetProperty("retention").GetProperty("keepDaily").GetInt32());
        Assert.Equal(12, target.GetProperty("retention").GetProperty("keepMonthly").GetInt32());
        Assert.Equal(40_000_000, target.GetProperty("bandwidthLimitBytesPerSecond").GetInt64());
        Assert.Equal("08:00", target.GetProperty("bandwidthWindow").GetProperty("from").GetString());
        Assert.Equal(5, target.GetProperty("bandwidthWindow").GetProperty("days").GetArrayLength());
        Assert.Equal(6, target.GetProperty("retry").GetProperty("maxAttempts").GetInt32());

        var audit = await world.Factory.AuditAsync();
        Assert.Contains(audit, r => r.Action == "storage-target.created");
        Assert.Contains(audit, r => r.Action == "storage-target.saved-from-draft");
        using var gone = await world.Admin.GetAsync($"/api/v1/storage-target-drafts/{id}");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [Fact]
    public async Task EnablingNeedsAcknowledgedWarningsAndTheAcknowledgementIsStoredAndAudited()
    {
        await using var world = await TargetWorld.CreateAsync();
        var draft = await world.CreateDraftAsync(TargetWorld.Warning());
        var id = draft.GetProperty("id").GetString()!;
        using var early = await world.Admin.PutAsync($"/api/v1/storage-target-drafts/{id}/acknowledgement", new { acknowledged = true }, null);
        Assert.Equal("target-draft.nothing-to-acknowledge", await early.Code());

        var checks = await world.RunChecksAsync(id);
        var warning = checks.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("status").GetString() == "warning");
        Assert.Equal("This key can also list every bucket of the account. A key with such rights usually may also change the lock settings of the bucket or delete the bucket.", warning.GetProperty("detail").GetString());
        Assert.NotNull(warning.GetProperty("fix").GetString());
        var current = await world.Admin.JsonAsync($"/api/v1/storage-target-drafts/{id}");
        Assert.Equal("target-draft.checks-unacknowledged", current.GetProperty("enableBlockedBy").GetString());
        using var refused = await world.Admin.PostAsync($"/api/v1/storage-target-drafts/{id}/save", new { enable = true });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);

        using var acknowledged = await world.Admin.PutAsync($"/api/v1/storage-target-drafts/{id}/acknowledgement", new { acknowledged = true }, null);
        var after = await acknowledged.Body();
        Assert.True(after.GetProperty("acknowledged").GetBoolean());
        Assert.True(after.GetProperty("canEnable").GetBoolean());

        using var saved = await world.Admin.PostAsync($"/api/v1/storage-target-drafts/{id}/save", new { enable = true });
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        var target = await saved.Body();
        Assert.True(target.GetProperty("enabled").GetBoolean());
        Assert.Contains(target.GetProperty("secrets").EnumerateArray(), s => s.GetProperty("set").GetBoolean());
        Assert.Equal("right", world.Factory.Service<ISecretStore>().GetString(StorageSecretNames.For("warned", "token")));
        var stored = (await world.Admin.JsonAsync("/api/v1/storage-targets/warned/acknowledgements")).EnumerateArray().Single();
        Assert.Equal("s3.permissions-broad", stored.GetProperty("finding").GetString());
        Assert.Contains(await world.Factory.AuditAsync(), r => r.Action == "storage-target.check-acknowledged" && (r.Detail ?? "").Contains("s3.permissions-broad", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChangingTheDraftOutdatesTheChecksAndItsAcknowledgement()
    {
        await using var world = await TargetWorld.CreateAsync();
        var id = (await world.CreateDraftAsync(TargetWorld.Warning())).GetProperty("id").GetString()!;
        await world.RunChecksAsync(id);
        using var acknowledged = await world.Admin.PutAsync($"/api/v1/storage-target-drafts/{id}/acknowledgement", new { acknowledged = true }, null);
        using var changed = await world.Admin.PutAsync($"/api/v1/storage-target-drafts/{id}", TargetWorld.Warning(name: "Renamed"), null);
        var body = await changed.Body();
        Assert.False(body.GetProperty("checks").GetProperty("current").GetBoolean());
        Assert.False(body.GetProperty("canEnable").GetBoolean());
        Assert.Equal("target-draft.checks-outdated", body.GetProperty("enableBlockedBy").GetString());
    }

    [Fact]
    public async Task AFailedSignInIsAFailedCheckThatBlocksEnabling()
    {
        await using var world = await TargetWorld.CreateAsync();
        var id = (await world.CreateDraftAsync(TargetWorld.Warning(token: "wrong"))).GetProperty("id").GetString()!;
        using var test = await world.Admin.PostAsync($"/api/v1/storage-target-drafts/{id}/test-connection");
        var tested = await test.Body();
        Assert.False(tested.GetProperty("success").GetBoolean());
        Assert.Equal("storage.authentication-failed", tested.GetProperty("diagnostic").GetProperty("code").GetString());
        var checks = await world.RunChecksAsync(id);
        Assert.Contains(checks.GetProperty("checks").EnumerateArray(), c => c.GetProperty("kind").GetString() == StorageCheckKinds.SignIn && c.GetProperty("status").GetString() == "error");
        var draft = await world.Admin.JsonAsync($"/api/v1/storage-target-drafts/{id}");
        Assert.Equal("target-draft.checks-failed", draft.GetProperty("enableBlockedBy").GetString());
    }

    [Fact]
    public async Task ExpiredDraftsAndOrphanedDraftSecretsAreSwept()
    {
        await using var world = await TargetWorld.CreateAsync();
        var vault = world.Factory.Service<ISecretStore>();
        vault.SetString(TargetDraft.SecretPrefix + new string('a', DraftStore<TargetDraft>.DraftIdLength) + "-token", "left behind");
        await world.CreateDraftAsync(TargetWorld.Warning());
        Assert.Equal(2, vault.Names().Count(n => n.StartsWith(TargetDraft.SecretPrefix, StringComparison.Ordinal)));

        world.Factory.Service<DraftSweeper>().Run();
        Assert.Single(vault.Names(), n => n.StartsWith(TargetDraft.SecretPrefix, StringComparison.Ordinal));
        world.Factory.Time.Advance(DraftStore<TargetDraft>.IdleLifetime + TimeSpan.FromMinutes(1));
        world.Factory.Service<DraftSweeper>().Run();
        Assert.DoesNotContain(vault.Names(), n => n.StartsWith(TargetDraft.SecretPrefix, StringComparison.Ordinal));
        Assert.Equal(0, world.Factory.Service<TargetDraftStore>().Count);
    }

    [Fact]
    public async Task ADraftBelongsToTheUserWhoCreatedIt()
    {
        await using var world = await TargetWorld.CreateAsync();
        var id = (await world.CreateDraftAsync(TargetWorld.FolderDefinition(world.Folder))).GetProperty("id").GetString()!;
        await LaganorFactory.CreateUserAsync(world.Admin, "second", Laganor.Core.Identity.UserRole.Administrator);
        using var other = await world.Factory.SignInAsync("second", TestPasswords.Other);
        using var response = await other.GetAsync($"/api/v1/storage-target-drafts/{id}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
