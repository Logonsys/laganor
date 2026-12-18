using Laganor.Core;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Preflight;
using Laganor.Engines.PostgreSql.Tools;
using Xunit;

namespace Laganor.Engines.PostgreSql.Tests;

public sealed class PreflightTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeCatalog _catalog = new();
    private readonly FakeLocator _locator = new();

    public void Dispose() => _temp.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private PostgreSqlPreflight Preflight(LaganorOptions? options = null)
        => new(new StaticOptionsMonitor<LaganorOptions>(options ?? new LaganorOptions()), _catalog, _locator, new AppPaths(_temp.Path));

    private ServerProfile Server()
    {
        var server = Profiles.Server();
        server.StagingDirectory = Path.Combine(_temp.Path, "staging");
        return server;
    }

    [Fact]
    public async Task AHealthyServerPassesEveryCheckInAStableOrder()
    {
        var report = await Preflight().RunAsync(Server(), cancellationToken: Token);

        Assert.True(report.Ready, string.Join("; ", report.Checks.Where(c => c.Status == CheckStatus.Error).Select(c => c.Finding)));
        Assert.Equal(
            [
                PreflightCheckKinds.Connection, PostgreSqlPreflightChecks.Tls, PostgreSqlPreflightChecks.ServerVersion,
                PostgreSqlPreflightChecks.ManagedService, PostgreSqlPreflightChecks.ClientTools, PostgreSqlPreflightChecks.Standby,
                PostgreSqlPreflightChecks.Globals, PreflightCheckKinds.Scope, PreflightCheckKinds.BackupPermission,
                PostgreSqlPreflightChecks.RowLevelSecurity, PostgreSqlPreflightChecks.LargeObjects, PreflightCheckKinds.Staging,
                PreflightCheckKinds.DiskSpace,
            ],
            report.Checks.Select(c => c.Kind));
        Assert.Equal(PostgreSqlPreflightFindings.BackupPermissionReadAllData, Find(report, PreflightCheckKinds.BackupPermission).Finding);
        Assert.Equal("17.10", Find(report, PostgreSqlPreflightChecks.ClientTools).Arguments![PostgreSqlPreflightArguments.ToolVersion]);
        Assert.Equal("false", report.Environment!.Details[PostgreSqlEnvironmentDetails.IsStandby]);
    }

    [Fact]
    public async Task AFailedConnectionStopsThePreflightWithItsCode()
    {
        _catalog.Failure = new EngineOperationException(PostgreSqlErrorCodes.AuthenticationFailed, "password authentication failed");

        var report = await Preflight().RunAsync(Server(), cancellationToken: Token);

        var check = Assert.Single(report.Checks);
        Assert.Equal(PreflightFindings.ConnectionFailed, check.Finding);
        Assert.StartsWith(PostgreSqlErrorCodes.AuthenticationFailed, check.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingOrOldToolsAreErrors()
    {
        _locator.Installed = [];
        var none = await Preflight().RunAsync(Server(), cancellationToken: Token);
        _locator.Installed = [Set(15)];
        var old = await Preflight().RunAsync(Server(), cancellationToken: Token);

        Assert.Equal(PostgreSqlPreflightFindings.ClientToolsNotFound, Find(none, PostgreSqlPreflightChecks.ClientTools).Finding);
        Assert.Equal(PostgreSqlPreflightFindings.ClientToolsTooOld, Find(old, PostgreSqlPreflightChecks.ClientTools).Finding);
        Assert.Equal("16", Find(old, PostgreSqlPreflightChecks.ClientTools).Arguments![PostgreSqlPreflightArguments.RequiredMajor]);
        Assert.False(old.Ready);
    }

    [Fact]
    public async Task UnreadableTablesRowLevelSecurityAndLargeObjectsAreReportedPerDatabase()
    {
        _catalog.Access["app"] = new DatabaseAccess("app")
        {
            UnreadableTables = 2,
            UnreadableSample = "public.secret, public.salary",
            RowLevelSecurityBlocking = 1,
            RowLevelSecuritySample = "public.tenant_rows",
            RowLevelSecurityTables = 1,
            LargeObjects = 3,
            UnreadableLargeObjects = 1,
        };

        var report = await Preflight().RunAsync(Server(), cancellationToken: Token);

        var permission = Find(report, PreflightCheckKinds.BackupPermission);
        Assert.Equal(PostgreSqlPreflightFindings.TablesNotReadable, permission.Finding);
        Assert.Contains("public.secret", permission.Arguments![PostgreSqlPreflightArguments.Tables], StringComparison.Ordinal);
        Assert.Equal(PostgreSqlPreflightFindings.RowLevelSecurityBlocksDump, Find(report, PostgreSqlPreflightChecks.RowLevelSecurity).Finding);
        Assert.Equal(PostgreSqlPreflightFindings.LargeObjectsNotReadable, Find(report, PostgreSqlPreflightChecks.LargeObjects).Finding);
        Assert.Equal(3, report.Errors);
    }

    [Fact]
    public async Task ADatabaseTheRoleCannotConnectToIsAnError()
    {
        _catalog.Access["app"] = new DatabaseAccess("app") { CanConnect = false, ConnectError = "permission denied for database app" };

        var report = await Preflight().RunAsync(Server(), cancellationToken: Token);

        Assert.Equal(PostgreSqlPreflightFindings.DatabaseConnectDenied, Find(report, PreflightCheckKinds.BackupPermission).Finding);
    }

    [Fact]
    public void RowLevelSecurityThatTheRoleBypassesIsFine()
    {
        var run = new PreflightReportBuilder();

        PostgreSqlPreflight.ReportAccess(run, Info() with { BypassesRowLevelSecurity = true }, [new DatabaseAccess("app") { RowLevelSecurityTables = 4 }]);

        Assert.Equal(PostgreSqlPreflightFindings.RowLevelSecurityBypassed, run.Checks.Single(c => c.Kind == PostgreSqlPreflightChecks.RowLevelSecurity).Finding);
    }

    [Theory]
    [InlineData(PostgreSqlSslMode.VerifyFull, true, CheckStatus.Ok, PostgreSqlPreflightFindings.TlsVerified)]
    [InlineData(PostgreSqlSslMode.Require, true, CheckStatus.Warning, PostgreSqlPreflightFindings.TlsUnverified)]
    [InlineData(PostgreSqlSslMode.Prefer, false, CheckStatus.Warning, PostgreSqlPreflightFindings.TlsNotUsed)]
    public void TlsIsJudgedByTheModeAndTheSession(PostgreSqlSslMode mode, bool ssl, CheckStatus status, string finding)
    {
        var run = new PreflightReportBuilder();

        PostgreSqlPreflight.CheckTls(run, new PostgreSqlSettings { SslMode = mode }, Info() with { Ssl = ssl });

        Assert.Equal((status, finding), (run.Checks[0].Status, run.Checks[0].Finding));
    }

    [Theory]
    [InlineData(120023, CheckStatus.Error, PostgreSqlPreflightFindings.ServerVersionUnsupported)]
    [InlineData(130000, CheckStatus.Ok, PostgreSqlPreflightFindings.ServerVersionSupported)]
    [InlineData(190000, CheckStatus.Ok, PostgreSqlPreflightFindings.ServerVersionSupported)]
    [InlineData(200000, CheckStatus.Warning, PostgreSqlPreflightFindings.ServerVersionUntested)]
    public void TheSupportedVersionRangeIs13To19(int version, CheckStatus status, string finding)
    {
        var run = new PreflightReportBuilder();

        PostgreSqlPreflight.CheckVersion(run, Info() with { VersionNumber = version });

        Assert.Equal((status, finding), (run.Checks[0].Status, run.Checks[0].Finding));
        Assert.Equal("13-19", run.Checks[0].Arguments![PostgreSqlPreflightArguments.SupportedRange]);
    }

    [Theory]
    [InlineData("off", "30s", CheckStatus.Warning, PostgreSqlPreflightFindings.StandbyConflictsPossible)]
    [InlineData("on", "30s", CheckStatus.Ok, PostgreSqlPreflightFindings.StandbyProtected)]
    [InlineData("off", "-1", CheckStatus.Ok, PostgreSqlPreflightFindings.StandbyProtected)]
    public void StandbysWarnWhenReplayCanCancelADump(string feedback, string delay, CheckStatus status, string finding)
    {
        var run = new PreflightReportBuilder();

        PostgreSqlPreflight.CheckStandby(run, Info() with { IsStandby = true, HotStandbyFeedback = feedback, MaxStandbyStreamingDelay = delay });

        Assert.Equal((status, finding), (run.Checks[0].Status, run.Checks[0].Finding));
    }

    [Theory]
    [InlineData(RolePasswordMode.Auto, true, CheckStatus.Ok, PostgreSqlPreflightFindings.GlobalsWithRolePasswords)]
    [InlineData(RolePasswordMode.Auto, false, CheckStatus.Warning, PostgreSqlPreflightFindings.GlobalsWithoutRolePasswords)]
    [InlineData(RolePasswordMode.Omit, true, CheckStatus.Warning, PostgreSqlPreflightFindings.GlobalsWithoutRolePasswords)]
    [InlineData(RolePasswordMode.Include, false, CheckStatus.Error, PostgreSqlPreflightFindings.GlobalsWithoutRolePasswords)]
    public void GlobalsWarnWhenRolePasswordsCannotBeRead(RolePasswordMode mode, bool readable, CheckStatus status, string finding)
    {
        var run = new PreflightReportBuilder();

        PostgreSqlPreflight.CheckGlobals(run, new PostgreSqlSettings { RolePasswords = mode }, Info() with { CanReadPasswordHashes = readable }, Profiles.Server());

        Assert.Equal((status, finding), (run.Checks[0].Status, run.Checks[0].Finding));
    }

    [Fact]
    public void NoGlobalsCheckWhenTheGlobalsUnitIsExcluded()
    {
        var run = new PreflightReportBuilder();
        var server = Profiles.Server();
        server.Databases.Exclude.Add(ArtifactNames.GlobalsUnitName);

        PostgreSqlPreflight.CheckGlobals(run, new PostgreSqlSettings(), Info(), server);

        Assert.Empty(run.Checks);
    }

    [Fact]
    public void NoGlobalsCheckWhenGlobalsAreTurnedOff()
    {
        var run = new PreflightReportBuilder();

        PostgreSqlPreflight.CheckGlobals(run, new PostgreSqlSettings { BackupGlobals = false }, Info(), Profiles.Server());

        Assert.Empty(run.Checks);
    }

    [Fact]
    public void ManagedServicesAreDetectedWithTheirLimits()
    {
        var run = new PreflightReportBuilder();
        var rds = Info() with { ServiceRoles = ["rds_superuser"], CanReadPasswordHashes = false };

        PostgreSqlPreflight.CheckManagedService(run, rds);

        Assert.Equal(ManagedService.AmazonRds, rds.ManagedService);
        Assert.Equal(PostgreSqlPreflightFindings.ManagedServiceDetected, run.Checks[0].Finding);
        Assert.Equal("amazon-rds", run.Checks[0].Arguments![PostgreSqlPreflightArguments.ManagedService]);
        Assert.Contains("role-passwords-not-readable", run.Checks[0].Arguments![PostgreSqlPreflightArguments.Limits], StringComparison.Ordinal);
        Assert.Equal(ManagedService.AzureDatabase, (Info() with { ServiceRoles = ["azure_pg_admin"] }).ManagedService);
        Assert.Equal(ManagedService.CloudSql, (Info() with { ServiceRoles = ["cloudsqlsuperuser"] }).ManagedService);
        Assert.Equal(ManagedService.None, Info().ManagedService);
    }

    [Fact]
    public void ServerInfoDescribesTheRoleForTheEnvironment()
    {
        var info = Info() with { IsSuperuser = true, CanCreateRole = true, BypassesRowLevelSecurity = true, IsStandby = true };

        var environment = info.ToEngineEnvironment("db");

        Assert.True(environment.IsAdministrator);
        Assert.Equal("superuser,createrole,bypassrls", environment.Details[PostgreSqlEnvironmentDetails.RoleAttributes]);
        Assert.Equal("true", environment.Details[PostgreSqlEnvironmentDetails.IsStandby]);
        Assert.Equal("standby", environment.Edition);
        Assert.True(info.ReadsAllData);
        Assert.False((Info() with { VersionNumber = 130000, MemberOf = [PostgreSqlServerInfo.ReadAllDataRole] }).ReadsAllData);
    }

    [Theory]
    [InlineData(1000L, false, false, 1, CheckStatus.Ok)]
    [InlineData(999L, false, false, 1, CheckStatus.Error)]
    [InlineData(500L, true, false, 1, CheckStatus.Ok)]
    [InlineData(1499L, false, true, 1, CheckStatus.Error)]
    [InlineData(1500L, false, true, 1, CheckStatus.Ok)]
    [InlineData(1399L, false, false, 2, CheckStatus.Error)]
    [InlineData(1400L, false, false, 2, CheckStatus.Ok)]
    public void DiskSpaceIsEstimatedFromTheLargestDumpsStagedAtOnce(long free, bool dumpCompression, bool laganorCompression, int concurrent, CheckStatus status)
        => Assert.Equal(status, PostgreSqlPreflight.EstimateDiskSpace(free, [400, 1000], dumpCompression, laganorCompression, concurrent).Status);

    private static PreflightCheck Find(PreflightReport report, string kind) => report.Checks.First(c => c.Kind == kind);

    private static PostgreSqlServerInfo Info() => new()
    {
        VersionNumber = 160004,
        Version = "16.4",
        CurrentUser = "backup",
        MemberOf = [PostgreSqlServerInfo.ReadAllDataRole],
        CanReadPasswordHashes = true,
        Ssl = true,
        HotStandbyFeedback = "off",
        MaxStandbyStreamingDelay = "30s",
    };

    private static ClientToolSet Set(int major)
        => new($"/pg/{major}", new ToolVersion(major, 10, $"{major}.10"), ClientToolSource.Configured) { Paths = new Dictionary<ClientTool, string>() };

    private sealed class FakeCatalog : IPostgreSqlCatalog
    {
        public Exception? Failure { get; set; }

        public Dictionary<string, DatabaseAccess> Access { get; } = new(StringComparer.Ordinal);

        public Task<ConnectionTestResult> TestConnectionAsync(ServerProfile server, TransientCredential? credential = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ConnectionTestResult(true, "16.4"));

        public Task<EngineEnvironment> GetEnvironmentAsync(ServerProfile server, TransientCredential? credential = null, CancellationToken cancellationToken = default)
            => Task.FromResult(Info().ToEngineEnvironment("db"));

        public Task<IReadOnlyList<DatabaseInfo>> ListDatabasesAsync(ServerProfile server, TransientCredential? credential = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DatabaseInfo>>([new DatabaseInfo("app", 1024, true, false), new DatabaseInfo("postgres", 512, true, true)]);

        public Task<PostgreSqlServerInfo> GetServerInfoAsync(ServerProfile server, TransientCredential? credential = null, CancellationToken cancellationToken = default)
            => Failure is null ? Task.FromResult(Info()) : Task.FromException<PostgreSqlServerInfo>(Failure);

        public Task<IReadOnlyList<PostgreSqlDatabase>> ListPostgreSqlDatabasesAsync(ServerProfile server, TransientCredential? credential = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PostgreSqlDatabase>>([]);

        public Task<DatabaseAccess> GetDatabaseAccessAsync(ServerProfile server, string database, CancellationToken cancellationToken = default)
            => Task.FromResult(Access.GetValueOrDefault(database) ?? new DatabaseAccess(database));
    }

    private sealed class FakeLocator : IClientToolLocator
    {
        public IReadOnlyList<ClientToolSet> Installed { get; set; } = [Set(17)];

        public Task<IReadOnlyList<ClientToolSet>> DiscoverAsync(IReadOnlyList<string> configuredPaths, CancellationToken cancellationToken = default)
            => Task.FromResult(Installed);

        public Task<ToolSelection> SelectAsync(IReadOnlyList<string> configuredPaths, int requiredMajor, CancellationToken cancellationToken = default)
            => Task.FromResult(ClientToolLocator.Select(Installed, requiredMajor));
    }
}
