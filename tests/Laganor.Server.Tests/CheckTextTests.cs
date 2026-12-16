using System.Globalization;
using System.Reflection;
using Laganor.Core.Preflight;
using Laganor.Engines.MySql;
using Laganor.Engines.PostgreSql;
using Laganor.Engines.SqlServer;
using Laganor.Server.Api;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class CheckTextTests
{
    private static readonly CultureInfo _english = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo _turkish = CultureInfo.GetCultureInfo("tr");

    private static IEnumerable<string> Constants(Type type)
        => type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!);

    public static TheoryData<string, string> Kinds()
    {
        var data = new TheoryData<string, string>();
        foreach (var kind in Constants(typeof(PreflightCheckKinds)).Concat(Constants(typeof(SqlServerPreflightChecks))))
        {
            data.Add(kind, "SQL Server");
        }

        foreach (var kind in Constants(typeof(PostgreSqlPreflightChecks)))
        {
            data.Add(kind, "PostgreSQL");
        }

        foreach (var name in Constants(typeof(MySqlCheckNames)))
        {
            data.Add(EngineFlavor.MySql.Code(name), "MySQL");
            data.Add(EngineFlavor.MariaDb.Code(name), "MariaDB");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void EveryCheckKindHasANameInBothLanguages(string kind, string engine)
    {
        var english = CheckText.Name(kind, null, engine, _english);
        var turkish = CheckText.Name(kind, null, engine, _turkish);

        Assert.NotEqual(kind, english);
        Assert.NotEqual(kind, turkish);
        Assert.DoesNotContain("{", english, StringComparison.Ordinal);
        Assert.DoesNotContain("{", turkish, StringComparison.Ordinal);
    }

    [Fact]
    public void TheEngineNameIsFilledIntoTheCheckName()
        => Assert.Equal("SQL Server can write to the staging folder", CheckText.Name(PreflightCheckKinds.ServerWriteAccess, "sqlserver", "SQL Server", _english));

    [Fact]
    public void DetailsAreFilledWithArgumentsAndFormattedSizes()
    {
        var detail = CheckText.Detail(
            PreflightFindings.DiskSpaceOk,
            "sqlserver",
            new Dictionary<string, string> { ["freeBytes"] = "126701535232", ["requiredBytes"] = "279172874240", ["retentionDays"] = "3", ["agentPath"] = "D:\\x" },
            "SQL Server",
            _english);

        Assert.Equal("118\u00A0GiB free; about 260\u00A0GiB needed when backups are kept 3 days on this machine.", detail);
    }

    [Fact]
    public void ACountOfOneUsesTheSingularText()
    {
        var one = CheckText.Detail(
            PreflightFindings.DiskSpaceOk,
            "sqlserver",
            new Dictionary<string, string> { ["freeBytes"] = "1024", ["requiredBytes"] = "2048", ["retentionDays"] = "1", ["agentPath"] = "D:\\x" },
            "SQL Server",
            _english);
        var scope = CheckText.Detail(PreflightFindings.ScopeOk, "sqlserver", new Dictionary<string, string> { ["databaseCount"] = "1", ["totalBytes"] = "1048576" }, "SQL Server", _english);
        var many = CheckText.Detail(PreflightFindings.ScopeOk, "sqlserver", new Dictionary<string, string> { ["databaseCount"] = "11", ["totalBytes"] = "1048576" }, "SQL Server", _english);

        Assert.Equal("1\u00A0KiB free; about 2\u00A0KiB needed when backups are kept 1 day on this machine.", one);
        Assert.Equal("1 database, 1\u00A0MiB in total.", scope);
        Assert.Equal("11 databases, 1\u00A0MiB in total.", many);
    }

    [Fact]
    public void AMissingArgumentFallsBackToTheMessage()
    {
        var detail = CheckText.Detail(PreflightFindings.ServerWriteAccessDenied, "sqlserver", new Dictionary<string, string> { ["serverPath"] = "\\\\backup-01\\x" }, "SQL Server", _english);

        Assert.Equal("The database server was denied access to the staging directory.", detail);
    }

    [Fact]
    public void InAContainerAStagingFolderThatCannotBeWrittenNeedsAMount()
    {
        var check = new PreflightCheck(PreflightCheckKinds.Staging, CheckStatus.Error, PreflightFindings.StagingNotWritable, new Dictionary<string, string> { [PreflightArguments.AgentPath] = "/mnt/laganor-staging/erp" });
        var container = new Dictionary<string, string> { [PreflightArguments.AgentKind] = PreflightArguments.AgentInContainer };
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = _english;
        try
        {
            var inContainer = SourceEndpoints.CheckDto(check, "sqlserver", "SQL Server", container);
            var onHost = SourceEndpoints.CheckDto(check, "sqlserver", "SQL Server");

            Assert.Contains("compose.override.yaml", inContainer.Fix, StringComparison.Ordinal);
            Assert.Contains("/mnt/laganor-staging/erp", inContainer.Fix, StringComparison.Ordinal);
            Assert.Equal("Give the Laganor service account write access to the staging directory.", onHost.Fix);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
