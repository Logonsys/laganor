using System.Diagnostics;
using System.Globalization;
using Laganor.Core.Catalog;
using Laganor.Core.Engines;
using Laganor.Core.Preflight;
using MySqlConnector;
using Xunit;

namespace Laganor.Engines.MySql.IntegrationTests;

[Trait("Category", "Integration")]
public abstract class EngineIntegrationTests<TFixture>(TFixture fixture)
    where TFixture : ServerFixture
{
    protected TFixture Fixture { get; } = fixture;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string Code(string name) => Fixture.Flavor.Code(name);

    private string Key(string name) => Fixture.Flavor.Key(name);

    private static string NewName(string prefix) => $"{prefix}_{Guid.NewGuid().ToString("N")[..8]}";

    [Fact]
    public async Task ConnectionTestReportsProductVersionAndServerState()
    {
        var engine = Fixture.Engine();

        var test = await engine.Catalog.TestConnectionAsync(Fixture.Profile(), cancellationToken: Token);
        var environment = await engine.Catalog.GetEnvironmentAsync(Fixture.Profile(), cancellationToken: Token);

        Assert.True(test.Success, test.ErrorDetail);
        Assert.Equal(Fixture.Flavor.IsMariaDb ? "MariaDB" : "MySQL", test.Edition);
        Assert.StartsWith(Fixture.Version.ToString()[..3], test.ProductVersion, StringComparison.Ordinal);
        Assert.Equal("true", environment.Details[Key("binaryLog")]);
        Assert.Equal("false", environment.Details[Key("readOnly")]);
        Assert.Equal("false", environment.Details[Key("replica")]);
        Assert.Equal(Fixture.HasTls, environment.Details[Key("tls")] != "off");
        Assert.StartsWith("root@", environment.LoginName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CatalogListsSchemasWithTheirDetailsAndFlagsSystemSchemas()
    {
        var engine = Fixture.Engine();

        var schemas = await engine.MySqlCatalog.ListSchemasAsync(Fixture.Profile(), cancellationToken: Token);
        var units = await engine.Catalog.ListDatabasesAsync(Fixture.Profile(), cancellationToken: Token);

        var shop = schemas.Single(s => s.Name == SampleSchema.Name);
        Assert.Equal("utf8mb4", shop.CharacterSet);
        Assert.Equal("utf8mb4_unicode_ci", shop.Collation);
        Assert.Equal(2, shop.TableCount);
        Assert.Equal(["InnoDB"], shop.StorageEngines);
        Assert.False(shop.IsSystem);
        Assert.True(schemas.Single(s => s.Name == "mysql").IsSystem);
        Assert.True(units.Single(u => u.Name == "information_schema").IsSystem);
        Assert.DoesNotContain(units, u => u.Unit == BackupUnit.Globals);
    }

    [Fact]
    public async Task ASchemaRoundTripsWithDataAndEveryKindOfObject()
    {
        await Fixture.RequireToolsAsync();
        var server = Fixture.Profile();
        var engine = Fixture.Engine();
        var restored = NewName("lg_restored");
        var bytes = new List<long>();

        var artifact = await Fixture.BackupAsync(server, SampleSchema.Name, new SyncProgress<long>(bytes.Add), engine, Token);
        try
        {
            Assert.True(File.Exists(artifact.Path));
            Assert.Equal(new FileInfo(artifact.Path).Length, bytes[^1]);
            Assert.Equal("schema-dump", artifact.Metadata[Key(MySqlMetadataNames.ArtifactKind)]);
            Assert.Equal("utf8mb4_unicode_ci", artifact.Metadata[Key(MySqlMetadataNames.Collation)]);
            Assert.Equal("true", artifact.Metadata[Key(MySqlMetadataNames.SnapshotConsistent)]);
            Assert.Equal("single-transaction", artifact.Metadata[Key(MySqlMetadataNames.Consistency)]);
            Assert.Contains(SampleSchema.CustomerName, await File.ReadAllTextAsync(artifact.Path, Token), StringComparison.Ordinal);

            await engine.Backup.VerifyAsync(Fixture.Staged(server, artifact), Token);
            await engine.Backup.RestoreAsNewDatabaseAsync(Fixture.Staged(server, artifact), restored, cancellationToken: Token);

            await SampleSchema.AssertEquivalentAsync(Fixture, SampleSchema.Name, restored);
        }
        finally
        {
            File.Delete(artifact.Path);
            await Fixture.DropSchemaAsync(restored);
        }
    }

    [Fact]
    public async Task TheEngineRestoreLoadsANewSchemaReplacesAnExistingOneAndChecksIt()
    {
        await Fixture.RequireToolsAsync();
        var server = Fixture.Profile();
        var engine = Fixture.Engine();
        var restore = engine.MySqlRestore;
        var copy = NewName("lg_copy");
        var replaced = NewName("lg_replaced");
        var artifact = await Fixture.BackupAsync(server, SampleSchema.Name, engine: engine, cancellationToken: Token);
        try
        {
            var step = new Core.Chains.ChainRestoreStep(artifact.Path, new Core.Chains.ChainArtifact("a", BackupKind.Full, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, artifact.Metadata));
            var facts = await restore.InspectAsync(new Core.Restore.RestoreTargetQuery { Server = server, Database = copy }, Token);
            Assert.True(facts is { Reachable: true, DatabaseExists: false, CanRestore: true });

            await restore.RestoreAsync(new Core.Restore.EngineRestoreRequest { Server = server, Staging = Fixture.Staging, Steps = [step], Database = copy }, cancellationToken: Token);
            await SampleSchema.AssertEquivalentAsync(Fixture, SampleSchema.Name, copy);
            Assert.True((await restore.CheckAsync(server, copy, Token)).Passed);

            await Fixture.ExecuteAsync($"CREATE DATABASE {MySqlStatements.QuoteIdentifier(replaced)}");
            await Fixture.ExecuteAsync("CREATE TABLE marker (id int)", replaced);
            await restore.RestoreAsync(new Core.Restore.EngineRestoreRequest { Server = server, Staging = Fixture.Staging, Steps = [step], Database = replaced, Mode = Core.Restore.RestoreMode.Replace }, cancellationToken: Token);
            await SampleSchema.AssertEquivalentAsync(Fixture, SampleSchema.Name, replaced);
            Assert.Equal(0L, Convert.ToInt64(await Fixture.ScalarAsync($"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{replaced}' AND TABLE_NAME = 'marker'"), CultureInfo.InvariantCulture));
            Assert.Equal(0L, Convert.ToInt64(await Fixture.ScalarAsync($"SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME LIKE '{MySqlEngineRestore.ReplacePrefix}%'"), CultureInfo.InvariantCulture));
            Assert.Equal(Code(MySqlErrorNames.RestoreNameReserved), restore.ValidateName("mysql"));

            await restore.DropAsync(server, copy, Token);
            Assert.False(await restore.ExistsAsync(server, copy, Token));
        }
        finally
        {
            File.Delete(artifact.Path);
            await Fixture.DropSchemaAsync(copy);
            await Fixture.DropSchemaAsync(replaced);
        }
    }

    [Fact]
    public async Task RestoringIntoAnExistingSchemaIsRefused()
    {
        await Fixture.RequireToolsAsync();
        var server = Fixture.Profile();
        var engine = Fixture.Engine();
        var artifact = await Fixture.BackupAsync(server, SampleSchema.Name, engine: engine, cancellationToken: Token);
        try
        {
            var error = await Assert.ThrowsAsync<Core.Restore.RestoreException>(() =>
                engine.Backup.RestoreAsNewDatabaseAsync(Fixture.Staged(server, artifact), SampleSchema.Name, cancellationToken: Token));

            Assert.Equal(Core.Restore.RestoreFailures.TargetDatabaseExists, error.Failure);
        }
        finally
        {
            File.Delete(artifact.Path);
        }
    }

    [Fact]
    public async Task TrialLoadVerifiesTheDumpInAScratchSchemaAndDropsIt()
    {
        await Fixture.RequireToolsAsync();
        var server = Fixture.Profile();
        server.EngineSettings[MySqlSettings.TrialLoadKey] = "true";
        var engine = Fixture.Engine();
        var artifact = await Fixture.BackupAsync(server, SampleSchema.Name, engine: engine, cancellationToken: Token);
        try
        {
            await engine.Backup.VerifyAsync(Fixture.Staged(server, artifact), Token);

            Assert.Equal(0L, Convert.ToInt64(
                await Fixture.ScalarAsync($"SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME LIKE '{MySqlBackupService.ScratchPrefix}%'"),
                CultureInfo.InvariantCulture));
        }
        finally
        {
            File.Delete(artifact.Path);
        }
    }

    [Fact]
    public async Task ATruncatedDumpIsDetected()
    {
        await Fixture.RequireToolsAsync();
        var server = Fixture.Profile();
        var engine = Fixture.Engine();
        var artifact = await Fixture.BackupAsync(server, SampleSchema.Name, engine: engine, cancellationToken: Token);
        try
        {
            var length = new FileInfo(artifact.Path).Length;
            using (var stream = new FileStream(artifact.Path, FileMode.Open))
            {
                stream.SetLength(length - 200);
            }

            var error = await Assert.ThrowsAsync<EngineOperationException>(() => engine.Backup.VerifyAsync(Fixture.Staged(server, artifact), Token));

            Assert.Equal(Code(MySqlErrorNames.DumpIncomplete), error.Code);
        }
        finally
        {
            File.Delete(artifact.Path);
        }
    }

    [Fact]
    public async Task AccountsAndGrantsAreBackedUpAndRestoredOnlyOnRequest()
    {
        await Fixture.RequireToolsAsync();
        var role = NewName("lg_role");
        var user = NewName("lg_user");
        var password = "Pw-" + Guid.NewGuid().ToString("N")[..8];
        var server = Fixture.Profile();
        server.EngineSettings[MySqlSettings.BackupGlobalsKey] = "true";
        var engine = Fixture.Engine();
        var roleAccount = Fixture.Flavor.IsMariaDb ? MySqlStatements.QuoteIdentifier(role) : MySqlStatements.Account(role, "%");
        var userAccount = MySqlStatements.Account(user, "%");
        await Fixture.ExecuteAsync($"CREATE ROLE {roleAccount}");
        await Fixture.ExecuteAsync($"GRANT SELECT ON {SampleSchema.Name}.* TO {roleAccount}");
        await Fixture.ExecuteAsync($"CREATE USER {userAccount} IDENTIFIED BY {MySqlStatements.QuoteString(password)}");
        await Fixture.ExecuteAsync($"GRANT {roleAccount} TO {userAccount}");
        await Fixture.ExecuteAsync($"GRANT INSERT ON {SampleSchema.Name}.customers TO {userAccount}");
        await Fixture.ExecuteAsync(Fixture.Flavor.IsMariaDb ? $"SET DEFAULT ROLE {roleAccount} FOR {userAccount}" : $"SET DEFAULT ROLE ALL TO {userAccount}");

        var units = await engine.Catalog.ListSelectedDatabasesAsync(server, Token);
        Assert.Contains(units, u => u.Unit == BackupUnit.Globals && u.Name == ArtifactNames.GlobalsUnitName);

        var artifact = await Fixture.BackupAsync(server, ArtifactNames.GlobalsUnitName, engine: engine, cancellationToken: Token);
        try
        {
            Assert.Equal("accounts", artifact.Metadata[Key(MySqlMetadataNames.ArtifactKind)]);
            await engine.Backup.VerifyAsync(Fixture.Staged(server, artifact), Token);
            var schemaRestore = await Assert.ThrowsAsync<EngineOperationException>(() =>
                engine.Backup.RestoreAsNewDatabaseAsync(Fixture.Staged(server, artifact), NewName("lg_x"), cancellationToken: Token));
            Assert.Equal(Code(MySqlErrorNames.GlobalsRestoreIsSeparate), schemaRestore.Code);

            await Fixture.ExecuteAsync($"DROP USER {userAccount}");
            await Fixture.ExecuteAsync($"DROP ROLE {roleAccount}");

            var result = await engine.MySqlBackup.RestoreAccountsAsync(Fixture.Staged(server, artifact), new AccountsRestoreOptions(), Token);

            Assert.True(result.Success, string.Join("; ", result.Failed.Select(f => $"{f.Account}: {f.Error}")));
            Assert.Contains($"{user}@%", result.Created);
            Assert.Contains(Fixture.Flavor.IsMariaDb ? role : $"{role}@%", result.Created);
            Assert.Contains("root@%", result.Skipped);
            var grants = string.Join("\n", (await Fixture.RowsAsync($"SHOW GRANTS FOR {userAccount}")).Select(r => (string)r[0]!));
            Assert.Contains("INSERT", grants, StringComparison.Ordinal);
            Assert.Contains(role, grants, StringComparison.Ordinal);

            var userProfile = Fixture.Profile(user, "user-secret-" + user);
            Fixture.Secrets.SetString("user-secret-" + user, password);
            var test = await engine.Catalog.TestConnectionAsync(userProfile, cancellationToken: Token);
            Assert.True(test.Success, test.ErrorDetail);

            var again = await engine.MySqlBackup.RestoreAccountsAsync(Fixture.Staged(server, artifact), new AccountsRestoreOptions { ExistingAccounts = ExistingAccountHandling.Fail, OnlyAccounts = [$"{user}@%"] }, Token);
            Assert.Equal(Code(MySqlErrorNames.AccountExists), Assert.Single(again.Failed).Error);
        }
        finally
        {
            File.Delete(artifact.Path);
            await Fixture.ExecuteAsync($"DROP USER IF EXISTS {userAccount}");
            await Fixture.ExecuteAsync(Fixture.Flavor.IsMariaDb ? $"DROP ROLE IF EXISTS {roleAccount}" : $"DROP ROLE IF EXISTS {roleAccount}");
        }
    }

    [Fact]
    public async Task AnAccountWithoutEnoughPrivilegesIsCaughtByPreflightAndFailsTheBackupWithACode()
    {
        await Fixture.RequireToolsAsync();
        var user = NewName("lg_weak");
        await Fixture.CreateUserAsync(user, "Weak-pw1", $"SELECT ON {SampleSchema.Name}.*");
        Fixture.Secrets.SetString("weak-" + user, "Weak-pw1");
        var server = Fixture.Profile(user, "weak-" + user, schemas: SampleSchema.Name);
        var engine = Fixture.Engine();
        try
        {
            var report = await engine.Preflight.RunAsync(server, cancellationToken: Token);
            var permission = report.Checks.Single(c => c.Kind == PreflightCheckKinds.BackupPermission);
            Assert.Equal(CheckStatus.Error, permission.Status);
            Assert.Equal(Code(MySqlFindingNames.PrivilegeMissing), permission.Finding);
            Assert.Contains("TRIGGER", permission.Arguments![MySqlArgumentNames.Privileges], StringComparison.Ordinal);
            Assert.Contains("EVENT", permission.Arguments[MySqlArgumentNames.Privileges], StringComparison.Ordinal);
            Assert.False(report.Ready);
            Assert.NotNull(MySqlText.Fix(permission.Finding));

            var error = await Assert.ThrowsAsync<EngineOperationException>(() => Fixture.BackupAsync(server, SampleSchema.Name, engine: engine, cancellationToken: Token));

            Assert.Equal(Code(MySqlErrorNames.PrivilegeMissing), error.Code);
            Assert.Empty(Directory.EnumerateFiles(Fixture.StagingDirectory, "lg_shop-*"));
        }
        finally
        {
            await Fixture.ExecuteAsync($"DROP USER IF EXISTS {MySqlStatements.Account(user, "%")}");
        }
    }

    [Fact]
    public async Task AProvisionedLeastPrivilegeAccountPassesPreflightAndBacksUp()
    {
        await Fixture.RequireToolsAsync();
        var user = NewName("lg_prov");
        var password = "Prov\"-pw'1 #" + Guid.NewGuid().ToString("N")[..6];
        var engine = Fixture.Engine();
        try
        {
            var provision = await engine.Provisioner!.EnsureBackupLoginAsync(
                Fixture.Profile(),
                TransientCredential.WithPassword("root", Fixture.RootPassword),
                new BackupLoginRequest(user, IsIntegratedAccount: false, password),
                [SampleSchema.Name],
                Token);
            Assert.True(provision.Success, string.Join("; ", provision.Failed.Select(f => f.ErrorDetail)));
            Assert.True(provision.LoginCreated);
            Assert.Equal([SampleSchema.Name], provision.Granted);

            Fixture.Secrets.SetString("prov-" + user, password);
            var server = Fixture.Profile(user, "prov-" + user, schemas: SampleSchema.Name);
            var report = await engine.Preflight.RunAsync(server, cancellationToken: Token);

            Assert.True(report.Ready, string.Join("; ", report.Checks.Where(c => c.Status == CheckStatus.Error).Select(c => $"{c.Kind} {c.Finding} {c.Detail}")));
            Assert.Equal(CheckStatus.Ok, report.Checks.Single(c => c.Kind == Code(MySqlCheckNames.Routines)).Status);
            var artifact = await Fixture.BackupAsync(server, SampleSchema.Name, engine: engine, cancellationToken: Token);
            Assert.True(artifact.Metadata.ContainsKey(Key(MySqlMetadataNames.BinaryLogFile)));
            File.Delete(artifact.Path);

            var second = await engine.Provisioner.EnsureBackupLoginAsync(
                Fixture.Profile(),
                TransientCredential.WithPassword("root", Fixture.RootPassword),
                new BackupLoginRequest(user, IsIntegratedAccount: false, password),
                [SampleSchema.Name],
                Token);
            Assert.False(second.LoginCreated);
        }
        finally
        {
            await Fixture.ExecuteAsync($"DROP USER IF EXISTS {MySqlStatements.Account(user, "%")}");
        }
    }

    [Fact]
    public async Task NonTransactionalTablesAreDetectedAndCanBeLocked()
    {
        await Fixture.RequireToolsAsync();
        var schema = NewName("lg_legacy");
        var engineName = Fixture.Flavor.IsMariaDb ? "Aria" : "MyISAM";
        await Fixture.ExecuteAsync($"CREATE DATABASE {schema}");
        await Fixture.ExecuteAsync($"CREATE TABLE {schema}.{SampleSchema.LegacyTable} (id INT PRIMARY KEY, msg VARCHAR(20)) ENGINE={engineName}");
        await Fixture.ExecuteAsync($"INSERT INTO {schema}.{SampleSchema.LegacyTable} VALUES (1, 'x')");
        var server = Fixture.Profile(schemas: schema);
        var engine = Fixture.Engine();
        try
        {
            var report = await engine.Preflight.RunAsync(server, cancellationToken: Token);
            var consistency = report.Checks.Single(c => c.Kind == Code(MySqlCheckNames.Consistency));
            Assert.Equal(CheckStatus.Warning, consistency.Status);
            Assert.Equal(Code(MySqlFindingNames.NonTransactionalTables), consistency.Finding);
            Assert.Contains($"{SampleSchema.LegacyTable} ({engineName})", consistency.Arguments![MySqlArgumentNames.Tables], StringComparison.Ordinal);

            var unlocked = await Fixture.BackupAsync(server, schema, engine: engine, cancellationToken: Token);
            Assert.Equal("false", unlocked.Metadata[Key(MySqlMetadataNames.SnapshotConsistent)]);
            Assert.Equal($"{SampleSchema.LegacyTable}:{engineName}", unlocked.Metadata[Key(MySqlMetadataNames.NonTransactionalTables)]);
            File.Delete(unlocked.Path);

            server.EngineSettings[MySqlSettings.ConsistencyKey] = "lock-tables";
            var lockedReport = await engine.Preflight.RunAsync(server, cancellationToken: Token);
            Assert.Equal(CheckStatus.Ok, lockedReport.Checks.Single(c => c.Kind == Code(MySqlCheckNames.Consistency)).Status);
            var locked = await Fixture.BackupAsync(server, schema, engine: engine, cancellationToken: Token);
            Assert.Equal("true", locked.Metadata[Key(MySqlMetadataNames.SnapshotConsistent)]);
            Assert.Equal("lock-tables", locked.Metadata[Key(MySqlMetadataNames.Consistency)]);
            File.Delete(locked.Path);
        }
        finally
        {
            await Fixture.DropSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task AConfiguredEngineThatDoesNotMatchTheServerIsRefused()
    {
        var otherEngine = Fixture.Flavor.IsMariaDb ? MySqlEngine.EngineId : MariaDbEngine.EngineId;
        var other = Fixture.Flavor.IsMariaDb ? EngineFlavor.MySql : EngineFlavor.MariaDb;
        var server = Fixture.Profile(engine: otherEngine);
        var services = new MySqlEngineServices(
            Fixture.Connections,
            ServerFixture.SharedLocator,
            new ClientOptionFileFactory(Fixture.Paths, TimeProvider.System, Fixture.Hardening),
            new StaticOptionsMonitor<Core.Configuration.LaganorOptions>(new()),
            Fixture.Paths,
            TimeProvider.System);
        MySqlFamilyEngine engine = other.IsMariaDb ? new MariaDbEngine(services) : new MySqlEngine(services);

        var test = await engine.Catalog.TestConnectionAsync(server, cancellationToken: Token);
        var list = await Assert.ThrowsAsync<EngineOperationException>(() => engine.Catalog.ListDatabasesAsync(server, cancellationToken: Token));
        var report = await engine.Preflight.RunAsync(server, cancellationToken: Token);

        Assert.False(test.Success);
        Assert.StartsWith(other.Code(MySqlErrorNames.ServerProductMismatch), test.ErrorDetail, StringComparison.Ordinal);
        Assert.Equal(other.Code(MySqlErrorNames.ServerProductMismatch), list.Code);
        Assert.Contains(report.Checks, c => c.Status == CheckStatus.Error && c.Finding == other.Code(MySqlFindingNames.ProductMismatch));
        Assert.False(report.Ready);
    }

    [Fact]
    public async Task ToolsOfTheOtherProductAreRefused()
    {
        var root = ServerFixture.ToolsDirectory;
        var otherFolder = root is null ? null : Path.Combine(root, Fixture.Flavor.IsMariaDb ? "mysql" : "mariadb");
        if (otherFolder is null || !Directory.Exists(otherFolder))
        {
            Assert.Skip($"Needs {ServerFixture.ToolsVariable} with a 'mysql' and a 'mariadb' folder holding each product's client tools.");
        }

        var locator = new ClientToolLocator(() => "", _ => []);
        var server = Fixture.Profile();
        server.EngineSettings[MySqlSettings.ClientToolsDirectoryKey] = otherFolder;
        var engine = Fixture.Engine(locator);

        var error = await Assert.ThrowsAsync<EngineOperationException>(() => Fixture.BackupAsync(server, SampleSchema.Name, engine: engine, cancellationToken: Token));
        var report = await engine.Preflight.RunAsync(server, cancellationToken: Token);

        Assert.Equal(Code(MySqlErrorNames.ToolWrongProduct), error.Code);
        Assert.Contains(report.Checks, c => c.Kind == Code(MySqlCheckNames.DumpTool) && c.Status == CheckStatus.Error && c.Finding == Code(MySqlFindingNames.ToolWrongProduct));
    }

    [Fact]
    public async Task CancellationKillsTheToolAndLeavesNoPartialFile()
    {
        await Fixture.RequireToolsAsync();
        var server = Fixture.Profile(schemas: SampleSchema.Name);
        server.EngineSettings[MySqlSettings.ConsistencyKey] = "lock-tables";
        var engine = Fixture.Engine();
        var locker = await Fixture.OpenRootAsync();
        await using (locker)
        {
            await new MySqlCommand($"LOCK TABLES {SampleSchema.Name}.customers WRITE", locker).ExecuteNonQueryAsync(Token);
            var tool = (await ServerFixture.SharedLocator.LocateAsync(Fixture.Flavor, ToolKind.Dump, ServerFixture.ToolsDirectory, Fixture.Version, Token)).Tool!;
            var processName = Path.GetFileNameWithoutExtension(tool.Path);
            var before = Process.GetProcessesByName(processName).Length;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var started = new TaskCompletionSource();
            var backup = Fixture.BackupAsync(server, SampleSchema.Name, new SyncProgress<long>(_ => started.TrySetResult()), engine, cancel.Token);

            await Task.WhenAny(started.Task, Task.Delay(TimeSpan.FromSeconds(5), Token));
            await Task.Delay(500, Token);
            Assert.False(backup.IsCompleted);
            await cancel.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backup);
            await WaitUntilAsync(() => Process.GetProcessesByName(processName).Length <= before);
            Assert.Empty(Directory.EnumerateFiles(Fixture.StagingDirectory, "lg_shop-*"));
            await new MySqlCommand("UNLOCK TABLES", locker).ExecuteNonQueryAsync(Token);
        }
    }

    [Fact]
    public async Task ARunTimeoutStopsTheTool()
    {
        await Fixture.RequireToolsAsync();
        var server = Fixture.Profile(schemas: SampleSchema.Name);
        server.EngineSettings[MySqlSettings.ConsistencyKey] = "lock-tables";
        var engine = Fixture.Engine();
        engine.MySqlBackup.RunTimeoutOverride = TimeSpan.FromSeconds(3);
        var locker = await Fixture.OpenRootAsync();
        await using (locker)
        {
            await new MySqlCommand($"LOCK TABLES {SampleSchema.Name}.customers WRITE", locker).ExecuteNonQueryAsync(Token);

            var error = await Assert.ThrowsAsync<EngineOperationException>(() => Fixture.BackupAsync(server, SampleSchema.Name, engine: engine, cancellationToken: Token));

            Assert.Equal(Code(MySqlErrorNames.ToolTimeout), error.Code);
            Assert.Empty(Directory.EnumerateFiles(Fixture.StagingDirectory, "lg_shop-*"));
            await new MySqlCommand("UNLOCK TABLES", locker).ExecuteNonQueryAsync(Token);
        }
    }

    [Fact]
    public async Task AWrongPasswordIsReportedAsAuthenticationFailure()
    {
        Fixture.Secrets.SetString("wrong", "not-the-password");
        var server = Fixture.Profile(secret: "wrong");
        var engine = Fixture.Engine();

        var test = await engine.Catalog.TestConnectionAsync(server, cancellationToken: Token);
        var error = await Assert.ThrowsAsync<EngineOperationException>(() => Fixture.BackupAsync(server, SampleSchema.Name, engine: engine, cancellationToken: Token));
        var report = await engine.Preflight.RunAsync(server, cancellationToken: Token);

        Assert.False(test.Success);
        Assert.Equal(Code(MySqlErrorNames.AuthenticationFailed), error.Code);
        Assert.DoesNotContain("not-the-password", error.Message, StringComparison.Ordinal);
        Assert.Equal(CheckStatus.Error, Assert.Single(report.Checks).Status);
    }

    [Fact]
    public async Task TlsCanBeRequired()
    {
        var server = Fixture.Profile(schemas: SampleSchema.Name);
        server.EngineSettings[MySqlSettings.TlsModeKey] = "required";
        var engine = Fixture.Engine();

        if (!Fixture.HasTls)
        {
            var refused = await Assert.ThrowsAsync<EngineOperationException>(() => engine.Catalog.GetEnvironmentAsync(server, cancellationToken: Token));
            Assert.Equal(Code(MySqlErrorNames.TlsFailed), refused.Code);
            return;
        }

        var user = NewName("lg_tls");
        await Fixture.CreateUserAsync(user, "Tls-pw1", $"SELECT, SHOW VIEW, TRIGGER, EVENT, LOCK TABLES ON {SampleSchema.Name}.*");
        await Fixture.ExecuteAsync($"ALTER USER {MySqlStatements.Account(user, "%")} REQUIRE SSL");
        Fixture.Secrets.SetString("tls-" + user, "Tls-pw1");
        try
        {
            var tlsServer = Fixture.Profile(user, "tls-" + user, schemas: SampleSchema.Name);
            tlsServer.EngineSettings[MySqlSettings.TlsModeKey] = "required";
            var plain = Fixture.Profile(user, "tls-" + user, schemas: SampleSchema.Name);
            plain.EngineSettings[MySqlSettings.TlsModeKey] = "none";

            var environment = await engine.Catalog.GetEnvironmentAsync(tlsServer, cancellationToken: Token);
            Assert.StartsWith("TLS", environment.Details[Key("tls")], StringComparison.Ordinal);
            Assert.False((await engine.Catalog.TestConnectionAsync(plain, cancellationToken: Token)).Success);

            await Fixture.RequireToolsAsync();
            var artifact = await Fixture.BackupAsync(tlsServer, SampleSchema.Name, engine: engine, cancellationToken: Token);
            File.Delete(artifact.Path);
            var refused = await Assert.ThrowsAsync<EngineOperationException>(() => Fixture.BackupAsync(plain, SampleSchema.Name, engine: engine, cancellationToken: Token));
            Assert.Contains(refused.Code, new[] { Code(MySqlErrorNames.AuthenticationFailed), Code(MySqlErrorNames.TlsFailed) });
        }
        finally
        {
            await Fixture.ExecuteAsync($"DROP USER IF EXISTS {MySqlStatements.Account(user, "%")}");
        }
    }

    [Fact]
    public async Task TheBinaryLogPositionOfTheSnapshotIsRecorded()
    {
        await Fixture.RequireToolsAsync();
        var server = Fixture.Profile();
        var engine = Fixture.Engine();
        var status = await Fixture.RowsAsync(Fixture.Flavor.IsMariaDb ? "SHOW BINLOG STATUS" : Fixture.Version < new ServerVersion(8, 2, 0) ? "SHOW MASTER STATUS" : "SHOW BINARY LOG STATUS");

        var artifact = await Fixture.BackupAsync(server, SampleSchema.Name, engine: engine, cancellationToken: Token);
        File.Delete(artifact.Path);
        var toolVersion = (await ServerFixture.SharedLocator.LocateAsync(Fixture.Flavor, ToolKind.Dump, ServerFixture.ToolsDirectory, Fixture.Version, Token)).Tool!.Version;
        var exact = Fixture.Flavor.IsMariaDb
                    || (toolVersion >= BinaryLogCapture.BinaryLogStatusSyntaxSince) == (Fixture.Version >= BinaryLogCapture.BinaryLogStatusSyntaxSince);

        Assert.Equal(exact ? BinaryLogPositionSources.Snapshot : BinaryLogPositionSources.BeforeSnapshot, artifact.Metadata[Key(MySqlMetadataNames.BinaryLogPositionSource)]);
        Assert.Equal((string)status[0][0]!, artifact.Metadata[Key(MySqlMetadataNames.BinaryLogFile)]);
        Assert.True(long.Parse(artifact.Metadata[Key(MySqlMetadataNames.BinaryLogPosition)], CultureInfo.InvariantCulture) >= Convert.ToInt64(status[0][1], CultureInfo.InvariantCulture));
        if (Fixture.Flavor.IsMariaDb)
        {
            Assert.True(artifact.Metadata.ContainsKey(Key(MySqlMetadataNames.GtidBinlogPos)));
        }
        else if (Fixture.Version >= new ServerVersion(8, 0, 32) && Fixture is MySqlNewestFixture)
        {
            Assert.Contains(":1-", artifact.Metadata[Key(MySqlMetadataNames.GtidExecuted)], StringComparison.Ordinal);
        }

        var user = NewName("lg_pos");
        var grant = Fixture.Flavor.IsMariaDb ? "BINLOG MONITOR ON *.*" : "REPLICATION CLIENT ON *.*";
        await Fixture.CreateUserAsync(user, "Pos-pw1", $"SELECT, SHOW VIEW, TRIGGER, EVENT ON {SampleSchema.Name}.*", grant);
        Fixture.Secrets.SetString("pos-" + user, "Pos-pw1");
        try
        {
            var limited = await Fixture.BackupAsync(Fixture.Profile(user, "pos-" + user), SampleSchema.Name, engine: engine, cancellationToken: Token);
            File.Delete(limited.Path);

            Assert.Equal(
                Fixture.Flavor.IsMariaDb ? BinaryLogPositionSources.Snapshot : BinaryLogPositionSources.BeforeSnapshot,
                limited.Metadata[Key(MySqlMetadataNames.BinaryLogPositionSource)]);
        }
        finally
        {
            await Fixture.ExecuteAsync($"DROP USER IF EXISTS {MySqlStatements.Account(user, "%")}");
        }
    }

    private async Task<BackupArtifact> LogBackupAsync(Core.Configuration.ServerProfile server, string schema, Core.Chains.ChainArtifact parent, MySqlFamilyEngine engine)
        => await engine.Backup.BackupAsync(
            new BackupRequest
            {
                Server = server,
                Database = schema,
                Method = new BackupMethod(BackupKind.Log, BackupUnit.Database, BinaryLogNames.ArchiveExtension),
                Staging = Fixture.Staging,
                FileName = $"{schema}-{Guid.NewGuid():N}{BinaryLogNames.ArchiveExtension}",
                Parent = parent,
            },
            cancellationToken: Token);

    private static Core.Chains.ChainArtifact Link(string id, BackupKind kind, BackupArtifact artifact)
        => new(id, kind, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, artifact.Metadata);

    private async Task<long> ServerSecondsAsync()
        => Convert.ToInt64(await Fixture.ScalarAsync("SELECT UNIX_TIMESTAMP()"), CultureInfo.InvariantCulture);

    private async Task<long> NextSecondAsync(long after)
    {
        long now;
        do
        {
            await Task.Delay(100, Token);
            now = await ServerSecondsAsync();
        }
        while (now <= after);
        return now;
    }

    private async Task<List<int>> IdsAsync(string schema)
        => [.. (await Fixture.RowsAsync("SELECT id FROM t ORDER BY id", schema)).Select(r => Convert.ToInt32(r[0], CultureInfo.InvariantCulture))];

    [Fact]
    public async Task BinaryLogBackupsRestoreOneDatabaseToTheChosenSecondUnderAnotherName()
    {
        await Fixture.RequireToolsAsync();
        var server = Fixture.Profile();
        var engine = Fixture.Engine();
        var schema = NewName("lg_pitr");
        var other = NewName("lg_other");
        var copy = NewName("lg_pitr_copy");
        var latest = NewName("lg_pitr_latest");
        var files = new List<string>();
        await Fixture.ExecuteAsync($"CREATE DATABASE {MySqlStatements.QuoteIdentifier(schema)}");
        await Fixture.ExecuteAsync($"CREATE DATABASE {MySqlStatements.QuoteIdentifier(other)}");
        try
        {
            await Fixture.ExecuteAsync("CREATE TABLE t (id int PRIMARY KEY, note varchar(40))", schema);
            await Fixture.ExecuteAsync("CREATE TABLE t (id int PRIMARY KEY)", other);
            await Fixture.ExecuteAsync("INSERT INTO t VALUES (1, 'before the full backup')", schema);
            var full = await Fixture.BackupAsync(server, schema, engine: engine, cancellationToken: Token);
            files.Add(full.Path);
            var fullLink = Link("full", BackupKind.Full, full);
            if (MySqlBackupService.EndOf(fullLink, Fixture.Flavor) is null)
            {
                var refused = await Assert.ThrowsAsync<EngineOperationException>(() => LogBackupAsync(server, schema, fullLink, engine));
                Assert.Equal(Code(MySqlErrorNames.BinaryLogPositionNotExact), refused.Code);
                return;
            }

            await Fixture.ExecuteAsync("INSERT INTO t VALUES (2, 'before the point')", schema);
            await Fixture.ExecuteAsync("INSERT INTO t VALUES (20)", other);
            var point = await NextSecondAsync(await ServerSecondsAsync());
            await NextSecondAsync(point);
            await Fixture.ExecuteAsync("INSERT INTO t VALUES (3, 'after the point')", schema);
            var first = await LogBackupAsync(server, schema, fullLink, engine);
            files.Add(first.Path);
            await engine.Backup.VerifyAsync(Fixture.Staged(server, first), Token);
            await Fixture.ExecuteAsync("UPDATE t SET note = 'changed later' WHERE id = 1", schema);
            await Fixture.ExecuteAsync("INSERT INTO t VALUES (4, 'in the second log')", schema);
            var firstLink = Link("log1", BackupKind.Log, first);
            var second = await LogBackupAsync(server, schema, firstLink, engine);
            files.Add(second.Path);
            Assert.Equal(Core.Chains.LogFit.Continues, engine.MySqlChain.FitLog(fullLink, firstLink));
            Assert.Equal(Core.Chains.LogFit.Continues, engine.MySqlChain.FitLog(firstLink, Link("log2", BackupKind.Log, second)));
            var check = await engine.MySqlChain.CheckAsync(
                new Core.Chains.ChainCheckRequest
                {
                    Server = server,
                    Database = schema,
                    Kind = BackupKind.Log,
                    Candidates = [new(Link("log2", BackupKind.Log, second), true), new(firstLink, true), new(fullLink, true)],
                },
                Token);
            Assert.True(check.Intact);
            Assert.Equal("log2", check.ParentArtifactId);

            var steps = new List<Core.Chains.ChainRestoreStep>
            {
                new(full.Path, fullLink),
                new(first.Path, firstLink),
                new(second.Path, Link("log2", BackupKind.Log, second)),
            };
            await engine.MySqlRestore.RestoreAsync(
                new Core.Restore.EngineRestoreRequest { Server = server, Staging = Fixture.Staging, Steps = steps, Database = copy, StopAtUtc = DateTimeOffset.FromUnixTimeSeconds(point) },
                cancellationToken: Token);
            await engine.MySqlRestore.RestoreAsync(
                new Core.Restore.EngineRestoreRequest { Server = server, Staging = Fixture.Staging, Steps = steps, Database = latest },
                cancellationToken: Token);

            var atPoint = await IdsAsync(copy);
            var noteAtPoint = (string)(await Fixture.RowsAsync("SELECT note FROM t WHERE id = 1", copy))[0][0]!;
            var atEnd = await IdsAsync(latest);
            var noteAtEnd = (string)(await Fixture.RowsAsync("SELECT note FROM t WHERE id = 1", latest))[0][0]!;
            var original = await IdsAsync(schema);
            var untouched = (await Fixture.RowsAsync("SELECT id FROM t", other)).Select(r => Convert.ToInt32(r[0], CultureInfo.InvariantCulture)).ToList();
            Assert.Equal([1, 2], atPoint);
            Assert.Equal("before the full backup", noteAtPoint);
            Assert.Equal([1, 2, 3, 4], atEnd);
            Assert.Equal("changed later", noteAtEnd);
            Assert.Equal([1, 2, 3, 4], original);
            Assert.Equal([20], untouched);
        }
        finally
        {
            foreach (var file in files)
            {
                File.Delete(file);
            }

            await Fixture.DropSchemaAsync(schema);
            await Fixture.DropSchemaAsync(other);
            await Fixture.DropSchemaAsync(copy);
            await Fixture.DropSchemaAsync(latest);
        }
    }

    [Fact]
    public async Task ABinaryLogTheServerAlreadyPurgedBreaksTheChain()
    {
        await Fixture.RequireToolsAsync();
        var server = Fixture.Profile();
        var engine = Fixture.Engine();
        var schema = NewName("lg_purge");
        await Fixture.ExecuteAsync($"CREATE DATABASE {MySqlStatements.QuoteIdentifier(schema)}");
        try
        {
            var gone = new Core.Chains.ChainArtifact(
                "full",
                BackupKind.Full,
                false,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [Key(MySqlMetadataNames.BinaryLogFile)] = "binlog.000000",
                    [Key(MySqlMetadataNames.BinaryLogPosition)] = "4",
                    [Key(MySqlMetadataNames.BinaryLogPositionSource)] = BinaryLogPositionSources.Snapshot,
                });

            var check = await engine.MySqlChain.CheckAsync(
                new Core.Chains.ChainCheckRequest { Server = server, Database = schema, Kind = BackupKind.Log, Candidates = [new(gone, true)] },
                Token);
            var refused = await Assert.ThrowsAsync<EngineOperationException>(() => LogBackupAsync(server, schema, gone, engine));

            Assert.Equal(Code(MySqlErrorNames.BinaryLogPurged), check.BreakCode);
            Assert.Equal(Code(MySqlErrorNames.BinaryLogPurged), refused.Code);
        }
        finally
        {
            await Fixture.DropSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task ASchemaWithANonAsciiNameIsBackedUpOrRefusedWithTheArgumentCode()
    {
        await Fixture.RequireToolsAsync();
        var schema = "lg_\u00e7\u015f\u011f_" + Guid.NewGuid().ToString("N")[..6];
        var restored = NewName("lg_unicode_copy");
        await SampleSchema.CreateAsync(Fixture, schema);
        var server = Fixture.Profile(schemas: schema);
        var engine = Fixture.Engine();
        try
        {
            BackupArtifact artifact;
            try
            {
                artifact = await Fixture.BackupAsync(server, schema, engine: engine, cancellationToken: Token);
            }
            catch (EngineOperationException ex) when (ex.Code == Code(MySqlErrorNames.ToolArgumentsNotUnicode))
            {
                var report = await engine.Preflight.RunAsync(server, cancellationToken: Token);
                Assert.Contains(report.Checks, c => c.Finding == Code(MySqlFindingNames.ToolArgumentsNotUnicode) && c.Status == CheckStatus.Error);
                return;
            }

            await engine.Backup.RestoreAsNewDatabaseAsync(Fixture.Staged(server, artifact), restored, cancellationToken: Token);
            File.Delete(artifact.Path);
            await SampleSchema.AssertEquivalentAsync(Fixture, schema, restored);
        }
        finally
        {
            await Fixture.DropSchemaAsync(schema);
            await Fixture.DropSchemaAsync(restored);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 1200 && !condition(); i++)
        {
            await Task.Delay(100, Token);
        }

        Assert.True(condition());
    }
}

public sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

[Collection(MySqlOldestGroup.Name)]
public sealed class MySqlOldestEngineTests(MySqlOldestFixture fixture) : EngineIntegrationTests<MySqlOldestFixture>(fixture);

[Collection(MySqlNewestGroup.Name)]
public sealed class MySqlNewestEngineTests(MySqlNewestFixture fixture) : EngineIntegrationTests<MySqlNewestFixture>(fixture);

[Collection(MariaDbOldestGroup.Name)]
public sealed class MariaDbOldestEngineTests(MariaDbOldestFixture fixture) : EngineIntegrationTests<MariaDbOldestFixture>(fixture);

[Collection(MariaDbNewestGroup.Name)]
public sealed class MariaDbNewestEngineTests(MariaDbNewestFixture fixture) : EngineIntegrationTests<MariaDbNewestFixture>(fixture);
