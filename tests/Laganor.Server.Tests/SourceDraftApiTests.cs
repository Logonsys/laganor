using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Laganor.Core;
using Laganor.Core.Engines;
using Laganor.Core.Platform;
using Laganor.Core.Preflight;
using Laganor.Core.Secrets;
using Laganor.Core.Staging;
using Laganor.Core.Tests.Fakes;
using Laganor.Persistence.Audit;
using Laganor.Server.Drafts;
using Laganor.Server.Sources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Laganor.Server.Tests;

internal sealed class FixedMachineFacts : IMachineFacts
{
    public MachineFacts Facts { get; set; } = new()
    {
        HostName = "BACKUP-01",
        Domain = "CORP",
        Kind = MachineKind.DomainMember,
        OperatingSystem = HostOperatingSystem.Windows,
        Account = @"NT SERVICE\laganord",
        NetworkAccount = @"CORP\BACKUP-01$",
        IsElevated = true,
    };

    public MachineFacts Describe() => Facts;
}

internal sealed class FixedAccountLookup : IAccountLookup
{
    public bool? Known { get; set; } = true;

    public bool? IsKnown(string account) => Known;
}

internal sealed class NamedHostIdentity(params string[] names) : IHostIdentity
{
    public bool IsThisMachine(string hostName) => names.Contains(hostName, StringComparer.OrdinalIgnoreCase);
}

internal sealed class RecordingStagingExecutor : IStagingFixExecutor
{
    public ConcurrentQueue<IReadOnlyList<StagingStep>> Applied { get; } = new();

    public StagingFixException? Failure { get; set; }

    public Task<StagingFixOutcome> ApplyAsync(IReadOnlyList<StagingStep> steps, CancellationToken cancellationToken = default)
    {
        Applied.Enqueue(steps);
        if (Failure is not null)
        {
            throw Failure;
        }

        return Task.FromResult(new StagingFixOutcome(StagingCommands.Describe(steps), StagingCommands.DescribeUndo(steps), true));
    }
}

internal sealed class DraftWorld : IAsyncDisposable
{
    public const string Password = "draft-password-for-tests-9";

    private DraftWorld(LaganorFactory factory, FakeEngine shared, FakeEngine streaming, ApiSession admin, FixedMachineFacts machine, RecordingStagingExecutor executor, FixedAccountLookup accounts)
    {
        Machine = machine;
        Accounts = accounts;
        Executor = executor;
        Factory = factory;
        Shared = shared;
        Streaming = streaming;
        Admin = admin;
    }

    public LaganorFactory Factory { get; }

    public FakeEngine Shared { get; }

    public FakeEngine Streaming { get; }

    public ApiSession Admin { get; }

    public FixedMachineFacts Machine { get; }

    public RecordingStagingExecutor Executor { get; }

    public FixedAccountLookup Accounts { get; }

    public static async Task<DraftWorld> CreateAsync(params string[] localNames)
    {
        var shared = FakeEngine.ServerWrites();
        shared.DescriptionOverride = new EngineDescription
        {
            DisplayName = "Fake Server",
            DefaultPort = 1433,
            SignInModes = [SignInMode.ServiceAccount, SignInMode.Password],
            SupportsEncryptionChoice = true,
            DatabaseDetail = "sqlserver.recovery-model",
        };
        shared.Environment = new EngineEnvironment
        {
            ProductVersion = "16.0.4135.4",
            Edition = "Standard Edition (64-bit)",
            MachineName = "ERP-SQL-01",
            LoginName = @"CORP\svc-laganor",
            Domain = "CORP",
            Platform = ServerPlatform.Windows,
            InContainer = false,
            ServiceAccount = @"NT Service\MSSQLSERVER",
        };
        shared.ConnectionResult = new ConnectionTestResult(true, "16.0.4135.4", "Standard Edition (64-bit)", Elapsed: TimeSpan.FromMilliseconds(84))
        {
            ProductName = "SQL Server 2022 Standard",
            LoginName = @"CORP\svc-laganor",
        };
        shared.Databases.Add(new DatabaseInfo("Billing", 412L << 30, true, false, "ONLINE") { Detail = "full" });
        shared.Databases.Add(new DatabaseInfo("ReportingTemp", 0, false, false, "OFFLINE") { Detail = "simple" });
        shared.Databases.Add(new DatabaseInfo("master", 8 << 20, true, true, "ONLINE") { Detail = "simple" });
        var streaming = FakeEngine.LogicalDump();
        streaming.Databases.Add(FakeEngine.User("shop"));
        var factory = new LaganorFactory();
        var machine = new FixedMachineFacts();
        var executor = new RecordingStagingExecutor();
        var accounts = new FixedAccountLookup();
        factory.WithServices(services =>
        {
            services.AddSingleton<IDatabaseEngine>(shared);
            services.AddSingleton<IDatabaseEngine>(streaming);
            services.RemoveAll<IMachineFacts>();
            services.AddSingleton<IMachineFacts>(machine);
            services.RemoveAll<IHostIdentity>();
            services.AddSingleton<IHostIdentity>(new NamedHostIdentity(localNames));
            services.RemoveAll<IAccountLookup>();
            services.AddSingleton<IAccountLookup>(accounts);
            services.RemoveAll<IStagingFixExecutor>();
            services.AddSingleton<IStagingFixExecutor>(executor);
            services.RemoveAll<DraftSweeperOptions>();
            services.AddSingleton(new DraftSweeperOptions { FirstRun = TimeSpan.FromHours(1), Interval = TimeSpan.FromHours(1) });
        });
        var admin = await factory.CompleteSetupAsync();
        return new DraftWorld(factory, shared, streaming, admin, machine, executor, accounts);
    }

    public static object Definition(string engine = FakeEngine.ServerWritesId, string? password = Password, string name = "ERP production", object? databases = null) => new
    {
        engine,
        name,
        connection = new { host = "erp-sql-01.corp.local", port = 1433, userName = "backup" },
        signIn = "password",
        encrypt = true,
        acceptUnverifiedCertificate = false,
        databases = databases ?? new { mode = "all-user-databases", exclude = new[] { "ReportingTemp" }, includeSystemDatabases = false },
        password,
    };

    public async Task<JsonElement> CreateDraftAsync(object? definition = null, ApiSession? session = null)
    {
        using var response = await (session ?? Admin).PostAsync("/api/v1/source-drafts", definition ?? Definition());
        var body = await response.Body();
        Assert.True(response.StatusCode == HttpStatusCode.Created, body.ToString());
        return body;
    }

    public async Task<JsonElement> RunChecksAsync(string draftId)
    {
        using var response = await Admin.PostAsync($"/api/v1/source-drafts/{draftId}/preflight");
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
    }
}

public sealed class SourceDraftApiTests
{
    [Fact]
    public async Task EnginesDescribeTheirConnectionFormSoTheConsoleNeedsNoEngineList()
    {
        await using var world = await DraftWorld.CreateAsync();

        var engines = (await world.Admin.JsonAsync("/api/v1/engines")).EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!);

        var sqlServer = engines["sqlserver"];
        Assert.Equal("SQL Server", sqlServer.GetProperty("displayName").GetString());
        Assert.Equal(1433, sqlServer.GetProperty("defaultPort").GetInt32());
        Assert.Equal(["service-account", "password"], sqlServer.GetProperty("signInModes").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal("Recovery model", sqlServer.GetProperty("databaseDetailLabel").GetString());
        Assert.Equal("PostgreSQL", engines["postgresql"].GetProperty("displayName").GetString());
        Assert.Equal(5432, engines["postgresql"].GetProperty("defaultPort").GetInt32());
        Assert.Equal("MariaDB", engines["mariadb"].GetProperty("displayName").GetString());
        Assert.True(engines["mysql"].GetProperty("certificateAuthorityRequiredForVerification").GetBoolean());
    }

    [Fact]
    public async Task ADraftKeepsItsPasswordInTheVaultAndTestsTheUnsavedDefinition()
    {
        await using var world = await DraftWorld.CreateAsync();

        var draft = await world.CreateDraftAsync();
        var id = draft.GetProperty("id").GetString()!;
        var secrets = world.Factory.Service<ISecretStore>();

        Assert.True(draft.GetProperty("passwordSet").GetBoolean());
        Assert.Equal("erp-production", draft.GetProperty("effectiveId").GetString());
        Assert.Equal(DraftWorld.Password, secrets.GetString(SourceDraft.SecretPrefix + id));

        using var test = await world.Admin.PostAsync($"/api/v1/source-drafts/{id}/test-connection");
        var result = await test.Body();
        Assert.True(result.GetProperty("success").GetBoolean(), result.ToString());
        Assert.Equal("SQL Server 2022 Standard", result.GetProperty("productName").GetString());
        Assert.Equal(@"CORP\svc-laganor", result.GetProperty("loginName").GetString());
        Assert.Equal(84, result.GetProperty("elapsedMilliseconds").GetInt64());
        var tested = Assert.Single(world.Shared.Tested);
        Assert.Equal(SourceDraft.SecretPrefix + id, tested.Connection.PasswordSecretName);
        Assert.Equal("erp-sql-01.corp.local", tested.Connection.Host);
        Assert.Equal("true", tested.EngineSettings.GetValueOrDefault("Encrypt", "true"));

        using var deleted = await world.Admin.DeleteAsync($"/api/v1/source-drafts/{id}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.False(secrets.Exists(SourceDraft.SecretPrefix + id));
        using var gone = await world.Admin.GetAsync($"/api/v1/source-drafts/{id}");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [Fact]
    public async Task DatabasesComeWithStateSizeAndTheLocalizedDetail()
    {
        await using var world = await DraftWorld.CreateAsync();
        var id = (await world.CreateDraftAsync()).GetProperty("id").GetString()!;

        var english = await world.Admin.JsonAsync($"/api/v1/source-drafts/{id}/databases");
        using var turkishSession = world.Factory.Anonymous("tr");
        turkishSession.Cookie = world.Admin.Cookie;
        var turkish = await turkishSession.JsonAsync($"/api/v1/source-drafts/{id}/databases");

        Assert.Equal("Recovery model", english.GetProperty("detailLabel").GetString());
        var billing = english.GetProperty("databases").EnumerateArray().First(d => d.GetProperty("name").GetString() == "Billing");
        Assert.Equal("Full", billing.GetProperty("detailText").GetString());
        Assert.Equal(412L << 30, billing.GetProperty("sizeBytes").GetInt64());
        Assert.True(english.GetProperty("databases").EnumerateArray().First(d => d.GetProperty("name").GetString() == "master").GetProperty("system").GetBoolean());
        Assert.Equal("Kurtarma modeli", turkish.GetProperty("detailLabel").GetString());
        Assert.Equal("Tam", turkish.GetProperty("databases").EnumerateArray().First(d => d.GetProperty("name").GetString() == "Billing").GetProperty("detailText").GetString());
    }

    [Fact]
    public async Task SavingAsDisabledMovesThePasswordAndLeavesNoDraftSecretBehind()
    {
        await using var world = await DraftWorld.CreateAsync();
        var id = (await world.CreateDraftAsync()).GetProperty("id").GetString()!;
        var secrets = world.Factory.Service<ISecretStore>();

        using var saved = await world.Admin.PostAsync($"/api/v1/source-drafts/{id}/save", new { enable = false });
        var source = await saved.Body();

        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        Assert.Equal("/api/v1/sources/erp-production", saved.Headers.Location?.OriginalString);
        Assert.False(source.GetProperty("enabled").GetBoolean());
        Assert.Equal("erp-production", source.GetProperty("id").GetString());
        Assert.Equal(DraftWorld.Password, secrets.GetString("db-password-erp-production"));
        Assert.DoesNotContain(secrets.Names(), n => n.StartsWith(SourceDraft.SecretPrefix, StringComparison.Ordinal));
        using var gone = await world.Admin.GetAsync($"/api/v1/source-drafts/{id}");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        var created = Assert.Single(await world.Factory.AuditAsync(), r => r.Action == "source.created");
        Assert.Contains("\"draft\":true", created.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(DraftWorld.Password, created.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASavedSourceIsEditedThroughADraftThatKeepsItsIdEngineJobsAndStoredPassword()
    {
        await using var world = await DraftWorld.CreateAsync();
        var created = (await world.CreateDraftAsync()).GetProperty("id").GetString()!;
        using (var saved = await world.Admin.PostAsync($"/api/v1/source-drafts/{created}/save", new { enable = false }))
        {
            Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        }

        var secrets = world.Factory.Service<ISecretStore>();
        using var missing = await world.Admin.PostAsync("/api/v1/source-drafts", new { fromSourceId = "nothing-here" });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        var draft = await world.CreateDraftAsync(new { fromSourceId = "erp-production" });
        var id = draft.GetProperty("id").GetString()!;
        Assert.Equal(("erp-production", "erp-production", "ERP production", "erp-sql-01.corp.local"), (draft.GetProperty("editsSourceId").GetString(), draft.GetProperty("effectiveId").GetString(), draft.GetProperty("name").GetString(), draft.GetProperty("connection").GetProperty("host").GetString()));
        Assert.False(draft.TryGetProperty("idProblem", out _));
        Assert.Equal((false, true, false), (draft.GetProperty("passwordSet").GetBoolean(), draft.GetProperty("passwordStored").GetBoolean(), draft.GetProperty("sourceEnabled").GetBoolean()));
        Assert.Equal("password", draft.GetProperty("signIn").GetString());

        using (var test = await world.Admin.PostAsync($"/api/v1/source-drafts/{id}/test-connection"))
        {
            Assert.True((await test.Body()).GetProperty("success").GetBoolean());
        }

        Assert.Equal("db-password-erp-production", world.Shared.Tested.Last().Connection.PasswordSecretName);

        using var otherEngine = await world.Admin.PutAsync($"/api/v1/source-drafts/{id}", DraftWorld.Definition(engine: FakeEngine.LogicalDumpId), null);
        Assert.Equal([("engine", "persistence.value-immutable")], await SourceAndTargetApiTests.Fields(otherEngine));
        using var otherId = await world.Admin.PutAsync($"/api/v1/source-drafts/{id}", new { engine = FakeEngine.ServerWritesId, id = "renamed", name = "x", connection = new { host = "h", userName = "u" }, signIn = "password" }, null);
        Assert.Equal([("id", "persistence.value-immutable")], await SourceAndTargetApiTests.Fields(otherId));
        using var fromAgain = await world.Admin.PutAsync($"/api/v1/source-drafts/{id}", new { fromSourceId = "erp-production", engine = FakeEngine.ServerWritesId }, null);
        Assert.Equal(HttpStatusCode.BadRequest, fromAgain.StatusCode);

        using var changed = await world.Admin.PutAsync($"/api/v1/source-drafts/{id}", DraftWorld.Definition(password: "a-new-password-for-erp-12", name: "ERP primary"), null);
        var changedDraft = await changed.Body();
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal(("erp-production", true), (changedDraft.GetProperty("effectiveId").GetString(), changedDraft.GetProperty("passwordSet").GetBoolean()));
        Assert.Equal("db-password-erp-production", secrets.Names().Single(n => n == "db-password-erp-production"));
        Assert.Equal(DraftWorld.Password, secrets.GetString("db-password-erp-production"));

        using var savedChanges = await world.Admin.PostAsync($"/api/v1/source-drafts/{id}/save", new { enable = true });
        var source = await savedChanges.Body();
        Assert.Equal(HttpStatusCode.OK, savedChanges.StatusCode);
        Assert.Equal(("erp-production", "ERP primary", false), (source.GetProperty("id").GetString(), source.GetProperty("name").GetString(), source.GetProperty("enabled").GetBoolean()));
        Assert.Equal("a-new-password-for-erp-12", secrets.GetString("db-password-erp-production"));
        Assert.DoesNotContain(secrets.Names(), n => n.StartsWith(SourceDraft.SecretPrefix, StringComparison.Ordinal));
        Assert.Equal(["full"], (await world.Admin.JsonAsync("/api/v1/sources/erp-production/jobs")).GetProperty("jobs").EnumerateArray().Select(j => j.GetProperty("id").GetString()));
        var updated = Assert.Single(await world.Factory.AuditAsync(), r => r.Action == "source.updated");
        Assert.Contains("\"draft\":true", updated.Detail, StringComparison.Ordinal);
        Assert.Contains("\"passwordChanged\":true", updated.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("a-new-password-for-erp-12", updated.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAcknowledgementInAnEditDraftStaysUntilTheDefinitionChanges()
    {
        await using var world = await DraftWorld.CreateAsync();
        world.Shared.PreflightChecks.Add(new PreflightCheck(PreflightCheckKinds.Schedule, CheckStatus.Warning, PreflightFindings.ScheduleOverlapsOtherServers, new Dictionary<string, string> { [PreflightArguments.Servers] = "CRM" }));
        var created = (await world.CreateDraftAsync()).GetProperty("id").GetString()!;
        using (var saved = await world.Admin.PostAsync($"/api/v1/source-drafts/{created}/save", new { enable = false }))
        {
            Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        }

        var id = (await world.CreateDraftAsync(new { fromSourceId = "erp-production" })).GetProperty("id").GetString()!;
        using (var renamed = await world.Admin.PutAsync($"/api/v1/source-drafts/{id}", DraftWorld.Definition(password: null, name: "ERP primary"), null))
        {
            Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        }

        await world.RunChecksAsync(id);
        using (var acknowledged = await world.Admin.PostAsync($"/api/v1/source-drafts/{id}/acknowledgements", new { kind = PreflightCheckKinds.Schedule, finding = PreflightFindings.ScheduleOverlapsOtherServers }))
        {
            Assert.Equal(HttpStatusCode.OK, acknowledged.StatusCode);
        }

        var again = await world.Admin.JsonAsync($"/api/v1/source-drafts/{id}");
        Assert.Single(again.GetProperty("acknowledgements").EnumerateArray());
        Assert.True(again.GetProperty("checks").GetProperty("current").GetBoolean());
        Assert.True(again.GetProperty("canEnable").GetBoolean());
    }

    [Fact]
    public async Task AnEnabledSourceKeepsRunningOnlyWithCheckedChangesAndAStaleDraftIsRefused()
    {
        await using var world = await DraftWorld.CreateAsync();
        var created = (await world.CreateDraftAsync()).GetProperty("id").GetString()!;
        await world.RunChecksAsync(created);
        using (var saved = await world.Admin.PostAsync($"/api/v1/source-drafts/{created}/save", new { enable = true }))
        {
            Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        }

        var id = (await world.CreateDraftAsync(new { fromSourceId = "erp-production" })).GetProperty("id").GetString()!;
        using var unchecked_ = await world.Admin.PostAsync($"/api/v1/source-drafts/{id}/save", new { });
        Assert.Equal(HttpStatusCode.Conflict, unchecked_.StatusCode);
        Assert.Equal("source-draft.checks-not-run", await unchecked_.Code());

        await world.RunChecksAsync(id);
        using (var current = await world.Admin.GetAsync("/api/v1/sources/erp-production"))
        {
            using var renamed = await world.Admin.PutAsync("/api/v1/sources/erp-production", new { name = "Renamed elsewhere" }, current.ETag());
            Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        }

        using var stale = await world.Admin.PostAsync($"/api/v1/source-drafts/{id}/save", new { });
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);

        var fresh = (await world.CreateDraftAsync(new { fromSourceId = "erp-production" })).GetProperty("id").GetString()!;
        await world.RunChecksAsync(fresh);
        using var saved2 = await world.Admin.PostAsync($"/api/v1/source-drafts/{fresh}/save", new { });
        var source = await saved2.Body();
        Assert.Equal(HttpStatusCode.OK, saved2.StatusCode);
        Assert.Equal(("Renamed elsewhere", true), (source.GetProperty("name").GetString(), source.GetProperty("enabled").GetBoolean()));
    }

    [Fact]
    public async Task EnablingNeedsCurrentChecksWithoutFailuresAndEveryWarningAcknowledged()
    {
        await using var world = await DraftWorld.CreateAsync();
        world.Shared.PreflightChecks.Add(new PreflightCheck(PreflightCheckKinds.Schedule, CheckStatus.Warning, PreflightFindings.ScheduleOverlapsOtherServers, new Dictionary<string, string> { [PreflightArguments.Servers] = "CRM" }));
        var id = (await world.CreateDraftAsync()).GetProperty("id").GetString()!;

        using var early = await world.Admin.PostAsync($"/api/v1/source-drafts/{id}/save", new { enable = true });
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        Assert.Equal("source-draft.checks-not-run", await early.Code());

        var result = await world.RunChecksAsync(id);
        var warning = result.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("finding").GetString() == PreflightFindings.ScheduleOverlapsOtherServers);
        Assert.Equal("Schedule overlap", warning.GetProperty("name").GetString());
        Assert.Equal("The same schedule is used by CRM.", warning.GetProperty("detail").GetString());

        var draft = await world.Admin.JsonAsync($"/api/v1/source-drafts/{id}");
        Assert.False(draft.GetProperty("canEnable").GetBoolean());
        Assert.Equal("source-draft.checks-unacknowledged", draft.GetProperty("enableBlockedBy").GetString());

        using var wrong = await world.Admin.PostAsync($"/api/v1/source-drafts/{id}/acknowledgements", new { kind = PreflightCheckKinds.Connection, finding = PreflightFindings.Connected });
        Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);

        using var acknowledged = await world.Admin.PostAsync($"/api/v1/source-drafts/{id}/acknowledgements", new { kind = PreflightCheckKinds.Schedule, finding = PreflightFindings.ScheduleOverlapsOtherServers });
        Assert.True((await acknowledged.Body()).GetProperty("canEnable").GetBoolean());

        using var saved = await world.Admin.PostAsync($"/api/v1/source-drafts/{id}/save", new { enable = true });
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        Assert.True((await saved.Body()).GetProperty("enabled").GetBoolean());

        var stored = Assert.Single((await world.Admin.JsonAsync("/api/v1/sources/erp-production/acknowledgements")).EnumerateArray());
        Assert.Equal(PreflightFindings.ScheduleOverlapsOtherServers, stored.GetProperty("finding").GetString());
        Assert.Equal("admin", stored.GetProperty("acknowledgedBy").GetString());
        var audit = await world.Factory.AuditAsync();
        Assert.Contains(audit, r => r.Action == "source.check-acknowledged" && r.Outcome == AuditOutcome.Success && r.TargetId == "erp-production");
        Assert.Contains(audit, r => r.Action == "source.check-acknowledged" && r.Outcome == AuditOutcome.Failure);
    }

    [Fact]
    public async Task ChangingTheDefinitionMakesTheChecksOutdatedAndFailuresBlockEnabling()
    {
        await using var world = await DraftWorld.CreateAsync();
        world.Shared.PreflightChecks.Add(new PreflightCheck(PreflightCheckKinds.Scope, CheckStatus.Error, PreflightFindings.ScopeEmpty));
        var id = (await world.CreateDraftAsync()).GetProperty("id").GetString()!;
        await world.RunChecksAsync(id);

        Assert.Equal("source-draft.checks-failed", (await world.Admin.JsonAsync($"/api/v1/source-drafts/{id}")).GetProperty("enableBlockedBy").GetString());

        using var updated = await world.Admin.PutAsync($"/api/v1/source-drafts/{id}", DraftWorld.Definition(password: null, name: "ERP"), null);
        var draft = await updated.Body();
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal("source-draft.checks-outdated", draft.GetProperty("enableBlockedBy").GetString());
        Assert.False(draft.GetProperty("checks").GetProperty("current").GetBoolean());
        Assert.True(draft.GetProperty("passwordSet").GetBoolean());
        Assert.Equal("erp", draft.GetProperty("effectiveId").GetString());
    }

    [Fact]
    public async Task TheIdentifierIsValidatedByTheServerRules()
    {
        await using var world = await DraftWorld.CreateAsync();
        var first = (await world.CreateDraftAsync()).GetProperty("id").GetString()!;
        using var saved = await world.Admin.PostAsync($"/api/v1/source-drafts/{first}/save", new { enable = false });
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);

        var second = await world.CreateDraftAsync();
        Assert.Equal("erp-production-2", second.GetProperty("effectiveId").GetString());
        var id = second.GetProperty("id").GetString()!;

        foreach (var (requested, problem) in new[] { ("ERP_Prod", "persistence.value-invalid-format"), ("erp-production", "persistence.already-exists"), (new string('a', 33), "persistence.value-too-long") })
        {
            using var response = await world.Admin.PutAsync($"/api/v1/source-drafts/{id}", new { engine = FakeEngine.ServerWritesId, name = "ERP production", id = requested, connection = new { host = "h", userName = "u" } }, null);
            var body = await response.Body();
            if (response.StatusCode == HttpStatusCode.OK)
            {
                Assert.Equal(problem, body.GetProperty("idProblem").GetString());
                using var refused = await world.Admin.PostAsync($"/api/v1/source-drafts/{id}/save", new { enable = false });
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            }
            else
            {
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Equal("persistence.value-too-long", body.GetProperty("errors")[0].GetProperty("code").GetString());
            }
        }
    }

    [Fact]
    public async Task ADownloadedScriptDoesNotMakeTheNextDraftTakeTheShareForReady()
    {
        await using var world = await DraftWorld.CreateAsync();
        world.Shared.Environment = world.Shared.Environment with
        {
            Details = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [EngineEnvironmentDetails.ServiceName] = "MSSQLSERVER",
                [EngineEnvironmentDetails.ClientAddress] = "fe80::1c5c:3259:b0a3:3606%9",
            },
        };
        var first = (await world.CreateDraftAsync()).GetProperty("id").GetString()!;
        using (var response = await world.Admin.PostAsync($"/api/v1/source-drafts/{first}/staging-share/script", new { mode = "local-user" }))
        {
            var script = await response.Body();
            Assert.True(response.StatusCode == HttpStatusCode.OK, script.ToString());
            Assert.Contains("$laganorAddress = 'fe80::1c5c:3259:b0a3:3606'", script.GetProperty("script").GetString(), StringComparison.Ordinal);
            Assert.True(script.GetProperty("share").GetProperty("passwordStored").GetBoolean());
        }

        var second = (await world.CreateDraftAsync(DraftWorld.Definition(name: "ERP copy"))).GetProperty("id").GetString()!;
        var staging = await world.Admin.JsonAsync($"/api/v1/source-drafts/{second}/staging");

        Assert.Equal("laganor-staging", staging.GetProperty("suggestedShare").GetProperty("share").GetString());
        Assert.False(staging.GetProperty("suggestedShare").GetProperty("passwordStored").GetBoolean());
    }

    [Fact]
    public async Task StagingFactsDescribeTheDomainMemberScenario()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The test describes a Windows machine whose staging folder is a real folder of this machine.");

        await using var world = await DraftWorld.CreateAsync();
        var id = (await world.CreateDraftAsync()).GetProperty("id").GetString()!;

        var staging = await world.Admin.JsonAsync($"/api/v1/source-drafts/{id}/staging");

        Assert.True(staging.GetProperty("required").GetBoolean());
        Assert.Equal("domain-member", staging.GetProperty("scenario").GetString());
        Assert.Equal("other-machine", staging.GetProperty("location").GetString());
        Assert.Equal("ERP-SQL-01", staging.GetProperty("serverMachine").GetString());
        Assert.Equal(@"NT Service\MSSQLSERVER", staging.GetProperty("writesAs").GetString());
        Assert.Equal(@"CORP\ERP-SQL-01$", staging.GetProperty("seenAs").GetString());
        Assert.Equal("domain-member", staging.GetProperty("agent").GetProperty("kind").GetString());
        Assert.EndsWith(Path.Combine("staging", "erp-production"), staging.GetProperty("defaultStagingDirectory").GetString(), StringComparison.Ordinal);
        Assert.Equal(@"\\backup-01\laganor-staging\erp-production", staging.GetProperty("suggestedServerDirectory").GetString());
    }

    [Fact]
    public async Task TheFixIsShownDownloadedAndAppliedFromOneAuditedPlan()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The test describes a Windows machine whose staging folder is a real folder of this machine.");

        await using var world = await DraftWorld.CreateAsync();
        var id = (await world.CreateDraftAsync()).GetProperty("id").GetString()!;

        var fix = await world.Admin.JsonAsync($"/api/v1/source-drafts/{id}/staging-fix");
        Assert.True(fix.GetProperty("canApply").GetBoolean());
        Assert.Equal("powershell", fix.GetProperty("shell").GetString());
        Assert.Equal(@"CORP\ERP-SQL-01$", fix.GetProperty("summary").GetProperty("values").GetProperty("account").GetString());
        Assert.StartsWith("Laganor will share {sharePath} as {share}", fix.GetProperty("summary").GetProperty("template").GetString(), StringComparison.Ordinal);
        var commands = fix.GetProperty("commands").EnumerateArray().Select(c => c.GetString()!).ToList();
        Assert.Contains(commands, c => c.StartsWith("New-SmbShare -Name 'laganor-staging'", StringComparison.Ordinal));

        using var script = await world.Admin.GetAsync($"/api/v1/source-drafts/{id}/staging-fix/script");
        var text = await script.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Equal("laganor-staging-erp-production.ps1", script.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.StartsWith("#Requires -RunAsAdministrator\r\n", text, StringComparison.Ordinal);
        Assert.Contains(commands[^1], text, StringComparison.Ordinal);

        using var applied = await world.Admin.PostAsync($"/api/v1/source-drafts/{id}/staging-fix/apply");
        var result = await applied.Body();
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        var steps = Assert.Single(world.Executor.Applied);
        Assert.Equal(commands, StagingCommands.Describe(steps));
        Assert.Equal(@"\\backup-01\laganor-staging\erp-production", result.GetProperty("draft").GetProperty("serverStagingDirectory").GetString());

        var record = Assert.Single(await world.Factory.AuditAsync(), r => r.Action == "source.staging-fix-applied");
        Assert.Equal(AuditOutcome.Success, record.Outcome);
        var detail = JsonElement.Parse(record.Detail!);
        Assert.Contains(detail.GetProperty("undo").EnumerateArray(), u => u.GetString()!.StartsWith("Remove-SmbShare", StringComparison.Ordinal));
        Assert.Equal(@"CORP\ERP-SQL-01$", detail.GetProperty("account").GetString());
    }

    [Fact]
    public async Task TheFixOffersTheFolderOnTheDatabaseServerAsAnAlternativeThatOnlyAScriptSetsUp()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The test describes a Windows machine whose staging folder is a real folder of this machine.");

        await using var world = await DraftWorld.CreateAsync();
        var id = (await world.CreateDraftAsync()).GetProperty("id").GetString()!;

        var recommended = await world.Admin.JsonAsync($"/api/v1/source-drafts/{id}/staging-fix");
        var alternative = await world.Admin.JsonAsync($"/api/v1/source-drafts/{id}/staging-fix?layout=server-share");
        using var script = await world.Admin.GetAsync($"/api/v1/source-drafts/{id}/staging-fix/script?part=server&layout=server-share");
        using var applied = await world.Admin.PostAsync($"/api/v1/source-drafts/{id}/staging-fix/apply?layout=server-share");
        using var unknown = await world.Admin.GetAsync($"/api/v1/source-drafts/{id}/staging-fix?layout=elsewhere");

        Assert.Equal("agent-share", recommended.GetProperty("layout").GetString());
        Assert.Equal(["agent-share", "server-share"], recommended.GetProperty("layouts").EnumerateArray().Select(l => l.GetString()));
        Assert.Equal("server-share", alternative.GetProperty("layout").GetString());
        Assert.False(alternative.GetProperty("canApply").GetBoolean());
        Assert.Empty(alternative.GetProperty("commands").EnumerateArray());
        Assert.Equal("erp-sql-01", alternative.GetProperty("serverName").GetString());
        Assert.Contains(alternative.GetProperty("serverCommands").EnumerateArray(), c => c.GetString() == @"New-SmbShare -Name 'laganor-staging' -Path 'C:\LaganorStaging' -ChangeAccess 'CORP\BACKUP-01$' | Out-Null");
        Assert.Equal(@"\\erp-sql-01\laganor-staging\erp-production", alternative.GetProperty("paths").GetProperty("agentDirectory").GetString());
        Assert.Equal(@"C:\LaganorStaging\erp-production", alternative.GetProperty("paths").GetProperty("serverDirectory").GetString());
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Equal("laganor-staging-erp-production-server.ps1", script.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.Equal(HttpStatusCode.Conflict, applied.StatusCode);
        Assert.Equal(StagingFixCodes.NotApplicable, await applied.Code());
        Assert.Empty(world.Executor.Applied);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [Fact]
    public async Task AnAccountThisMachineCannotFindIsShownAndMovesTheFolderToTheDatabaseServer()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The test describes a Windows machine whose staging folder is a real folder of this machine.");

        await using var world = await DraftWorld.CreateAsync();
        world.Accounts.Known = false;
        var id = (await world.CreateDraftAsync()).GetProperty("id").GetString()!;

        var staging = await world.Admin.JsonAsync($"/api/v1/source-drafts/{id}/staging");
        var fix = await world.Admin.JsonAsync($"/api/v1/source-drafts/{id}/staging-fix?layout=agent-share");

        Assert.False(staging.GetProperty("seenAsKnownHere").GetBoolean());
        Assert.Equal(@"\\erp-sql-01\laganor-staging\erp-production", staging.GetProperty("suggestedAgentDirectory").GetString());
        Assert.Equal(@"C:\LaganorStaging\erp-production", staging.GetProperty("suggestedServerDirectory").GetString());
        Assert.Equal("server-share", fix.GetProperty("layout").GetString());
        Assert.Equal(["server-share"], fix.GetProperty("layouts").EnumerateArray().Select(l => l.GetString()));
        Assert.Equal(@"CORP\ERP-SQL-01$", fix.GetProperty("checklist")[0].GetProperty("values").GetProperty("account").GetString());
    }

    [Fact]
    public async Task MissingPrivilegeIsATypedErrorThatPointsToTheScript()
    {
        await using var world = await DraftWorld.CreateAsync();
        world.Executor.Failure = new StagingFixException(StagingFixCodes.PrivilegeRequired, "no rights");
        var id = (await world.CreateDraftAsync()).GetProperty("id").GetString()!;

        using var applied = await world.Admin.PostAsync($"/api/v1/source-drafts/{id}/staging-fix/apply");
        var body = await applied.Body();

        Assert.Equal(HttpStatusCode.Conflict, applied.StatusCode);
        Assert.Equal(StagingFixCodes.PrivilegeRequired, body.GetProperty("code").GetString());
        Assert.Contains("script", body.GetProperty("title").GetString(), StringComparison.Ordinal);
        Assert.Contains(await world.Factory.AuditAsync(), r => r.Action == "source.staging-fix-applied" && r.Outcome == AuditOutcome.Failure);
    }

    [Fact]
    public async Task SameMachineFixGrantsTheServiceAccountWithoutAShare()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The test describes a Windows machine whose staging folder is a real folder of this machine.");

        await using var world = await DraftWorld.CreateAsync("ERP-SQL-01");
        var id = (await world.CreateDraftAsync()).GetProperty("id").GetString()!;

        var fix = await world.Admin.JsonAsync($"/api/v1/source-drafts/{id}/staging-fix");

        Assert.Equal("same-machine", fix.GetProperty("scenario").GetString());
        var command = Assert.Single(fix.GetProperty("commands").EnumerateArray()).GetString()!;
        Assert.StartsWith("& icacls.exe", command, StringComparison.Ordinal);
        Assert.Contains(@"NT Service\MSSQLSERVER:(OI)(CI)M", command, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamingEnginesNeedNoSharedFolder()
    {
        await using var world = await DraftWorld.CreateAsync();
        var id = (await world.CreateDraftAsync(DraftWorld.Definition(FakeEngine.LogicalDumpId))).GetProperty("id").GetString()!;

        var staging = await world.Admin.JsonAsync($"/api/v1/source-drafts/{id}/staging");
        using var fix = await world.Admin.GetAsync($"/api/v1/source-drafts/{id}/staging-fix");

        Assert.False(staging.GetProperty("required").GetBoolean());
        Assert.Equal("not-required", staging.GetProperty("scenario").GetString());
        Assert.Equal(HttpStatusCode.Conflict, fix.StatusCode);
        Assert.Equal("source-draft.staging-not-shared", await fix.Code());
    }

    [Fact]
    public async Task DraftsBelongToTheirCreator()
    {
        await using var world = await DraftWorld.CreateAsync();
        await LaganorFactory.CreateUserAsync(world.Admin, "second", Core.Identity.UserRole.Administrator);
        using var second = await world.Factory.SignInAsync("second", TestPasswords.Other);
        var id = (await world.CreateDraftAsync()).GetProperty("id").GetString()!;

        using var response = await second.GetAsync($"/api/v1/source-drafts/{id}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task ExpiredDraftsAndOrphanedDraftSecretsAreRemoved()
    {
        await using var world = await DraftWorld.CreateAsync();
        var id = (await world.CreateDraftAsync()).GetProperty("id").GetString()!;
        var secrets = world.Factory.Service<ISecretStore>();
        secrets.SetString(SourceDraft.SecretPrefix + "0123456789abcdef01234567", "left over from a crash");
        var sweeper = world.Factory.Service<DraftSweeper>();

        sweeper.Run();
        Assert.False(secrets.Exists(SourceDraft.SecretPrefix + "0123456789abcdef01234567"));
        Assert.True(secrets.Exists(SourceDraft.SecretPrefix + id));

        world.Factory.Time.Advance(DraftStore<SourceDraft>.IdleLifetime + TimeSpan.FromMinutes(1));
        sweeper.Run();
        Assert.False(secrets.Exists(SourceDraft.SecretPrefix + id));
        Assert.Equal(0, world.Factory.Service<SourceDraftStore>().Count);
    }

    [Fact]
    public async Task NoDraftEndpointReturnsOrLogsThePassword()
    {
        await using var world = await DraftWorld.CreateAsync();
        var draft = await world.CreateDraftAsync();
        var id = draft.GetProperty("id").GetString()!;
        var bodies = new List<string> { draft.ToString() };
        foreach (var path in new[] { "", "/databases", "/staging", "/staging-fix" })
        {
            using var response = await world.Admin.GetAsync($"/api/v1/source-drafts/{id}{path}");
            bodies.Add(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        using (var test = await world.Admin.PostAsync($"/api/v1/source-drafts/{id}/test-connection"))
        {
            bodies.Add(await test.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        bodies.Add((await world.RunChecksAsync(id)).ToString());
        using (var saved = await world.Admin.PostAsync($"/api/v1/source-drafts/{id}/save", new { enable = false }))
        {
            bodies.Add(await saved.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        Assert.All(bodies, b => Assert.DoesNotContain(DraftWorld.Password, b, StringComparison.Ordinal));
        Assert.DoesNotContain(DraftWorld.Password, world.Factory.Logs.Everything(), StringComparison.Ordinal);
        Assert.All(await world.Factory.AuditAsync(), r => Assert.DoesNotContain(DraftWorld.Password, r.Detail ?? "", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheMachineFactsNameTheServiceAccount()
    {
        await using var world = await DraftWorld.CreateAsync();

        var machine = await world.Admin.JsonAsync("/api/v1/system/machine");

        Assert.Equal(@"NT SERVICE\laganord", machine.GetProperty("account").GetString());
        Assert.Equal("domain-member", machine.GetProperty("kind").GetString());
        Assert.Equal(@"CORP\BACKUP-01$", machine.GetProperty("networkAccount").GetString());
    }
}
