using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Xunit;

namespace Laganor.Engines.SqlServer.IntegrationTests;

[Collection(SqlServerTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class CatalogTests(SqlServerFixture fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ConnectionTestAndEnvironmentDescribeTheServer()
    {
        var catalog = fixture.Catalog();

        var test = await catalog.TestConnectionAsync(fixture.AdminProfile(), cancellationToken: Token);
        var environment = await catalog.GetSqlServerEnvironmentAsync(fixture.AdminProfile(), cancellationToken: Token);
        var neutral = await catalog.GetEnvironmentAsync(fixture.AdminProfile(), cancellationToken: Token);

        Assert.True(test.Success, test.ErrorDetail);
        Assert.StartsWith("16.", test.ProductVersion, StringComparison.Ordinal);
        Assert.Contains("Developer", test.Edition, StringComparison.Ordinal);
        Assert.True(test.Elapsed > TimeSpan.Zero);

        Assert.Equal("sa", environment.LoginName);
        Assert.True(environment.IsSysAdmin);
        Assert.Equal(test.ProductVersion, environment.ProductVersion);
        Assert.Equal(3, environment.EngineEdition);
        Assert.True(environment.SupportsBackupCompression);
        Assert.False(string.IsNullOrWhiteSpace(environment.MachineName));
        Assert.Equal(environment.ProductVersion, neutral.ProductVersion);
        Assert.True(neutral.IsAdministrator);
        Assert.Equal("3", neutral.Details[SqlServerEnvironmentDetails.EngineEdition]);
    }

    [Fact]
    public async Task WrongPasswordFailsWithoutLeakingIt()
    {
        const string wrong = "Not-The-Password-123!";

        var test = await fixture.Catalog().TestConnectionAsync(
            fixture.AdminProfile(), TransientCredential.WithPassword("sa", wrong), Token);

        Assert.False(test.Success);
        Assert.NotNull(test.ErrorDetail);
        Assert.DoesNotContain(wrong, test.ErrorDetail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenedConnectionDoesNotKeepThePasswordInItsConnectionString()
    {
        await using var connection = await fixture.Connections.OpenAsync(fixture.AdminProfile(), cancellationToken: Token);

        Assert.DoesNotContain(fixture.AdminPassword, connection.ConnectionString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListingHonoursEverySelectionMode()
    {
        var catalog = fixture.Catalog();
        var server = fixture.AdminProfile();

        var all = await catalog.ListDatabasesAsync(server, cancellationToken: Token);
        Assert.DoesNotContain(all, d => d.Name == "tempdb");
        Assert.Contains(all, d => d.Name == "master" && d.IsSystem);
        Assert.Contains(all, d => d.Name == SqlServerFixture.WeirdDatabase && !d.IsSystem && d.IsOnline && d.SizeBytes > 0);
        Assert.Equal(["master", "model", "msdb"], all.SkipWhile(d => !d.IsSystem).Select(d => d.Name));

        var userOnly = await catalog.ListSelectedDatabasesAsync(server, Token);
        Assert.Contains(userOnly, d => d.Name == SqlServerFixture.SmallDatabase);
        Assert.DoesNotContain(userOnly, d => d.IsSystem);

        server.Databases = new DatabaseSelectionOptions { IncludeSystemDatabases = true, Exclude = [SqlServerFixture.OtherDatabase] };
        var withSystem = await catalog.ListSelectedDatabasesAsync(server, Token);
        Assert.Contains(withSystem, d => d.Name == "msdb");
        Assert.DoesNotContain(withSystem, d => d.Name == SqlServerFixture.OtherDatabase || d.Name == "tempdb");

        server.Databases = new DatabaseSelectionOptions
        {
            Mode = DatabaseSelectionMode.ExplicitList,
            Include = ["laganorsmall", "master", "DoesNotExist"],
        };
        var explicitList = await catalog.ListSelectedDatabasesAsync(server, Token);
        Assert.Equal([SqlServerFixture.SmallDatabase, "master"], explicitList.Select(d => d.Name));
    }
}
