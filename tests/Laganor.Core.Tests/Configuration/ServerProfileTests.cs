using Laganor.Core.Configuration;
using Xunit;

namespace Laganor.Core.Tests.Configuration;

public sealed class ServerProfileTests
{
    [Theory]
    [InlineData("Head Office ERP", "head-office-erp")]
    [InlineData("  --SQL01\\PROD--  ", "sql01-prod")]
    [InlineData("Caf\u00E9 M\u00FCnchen", "cafe-munchen")]
    [InlineData("Gro\u00DFe Stra\u00DFe", "gro-e-stra-e")]
    [InlineData("\uFB01nance \uFF33\uFF31\uFF2C", "finance-sql")]
    [InlineData("\u00C5ngstr\u00F6m", "angstrom")]
    public void MakeIdNormalizesAnyLanguageToAsciiSlug(string name, string expected)
        => Assert.Equal(expected, ServerProfile.MakeId(name, []));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\u65E5\u672C\u8A9E")]
    [InlineData("!!!")]
    public void MakeIdFallsBackWhenNothingUsableRemains(string? name)
        => Assert.Equal(ServerProfile.FallbackId, ServerProfile.MakeId(name, []));

    [Fact]
    public void MakeIdAddsSuffixUntilUnique()
        => Assert.Equal("erp-3", ServerProfile.MakeId("ERP", ["erp", "ERP-2", ""]));

    [Fact]
    public void MakeIdTruncatesLongNames()
    {
        var id = ServerProfile.MakeId(new string('a', 31) + " bbbb", []);

        Assert.Equal(new string('a', 31), id);
        Assert.True(id.Length <= ServerProfile.MaxIdLength);
    }

    [Fact]
    public void MakeIdResultsAreValidIds()
    {
        foreach (var name in new[] { "x", "Caf\u00E9", "--", "a  b", new string('z', 100) })
        {
            Assert.True(ServerProfile.IsValidId(ServerProfile.MakeId(name, [])));
        }
    }

    [Theory]
    [InlineData("erp", true)]
    [InlineData("erp-2", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("-erp", false)]
    [InlineData("erp-", false)]
    [InlineData("Erp", false)]
    [InlineData("e.rp", false)]
    public void IsValidId(string? id, bool expected) => Assert.Equal(expected, ServerProfile.IsValidId(id));

    [Fact]
    public void CloneIsDeep()
    {
        var original = new ServerProfile
        {
            Id = "erp",
            Name = "ERP",
            Enabled = false,
            Engine = "some-engine",
            StagingDirectory = "/stage",
            ServerStagingDirectory = @"D:\stage",
            StoragePrefix = "erp-prefix",
            Jobs = [Laganor.Core.Jobs.BackupJob.ImplicitFull("0 0 1 * * ?")],
            Window = new Laganor.Core.Jobs.BackupWindow(),
            Objective = new Laganor.Core.Jobs.RecoveryObjective { MaxDataLossMinutes = 15 },
            PausedUntilUtc = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero),
            Connection = new ConnectionOptions { Host = "db01", Port = 5432, UserName = "backup" },
            EngineSettings = new Dictionary<string, string> { ["Mode"] = "fast" },
            Databases = new DatabaseSelectionOptions { Mode = DatabaseSelectionMode.ExplicitList, Include = ["A"], Exclude = ["B"] },
        };

        var clone = original.Clone();
        clone.Connection.Host = "changed";
        clone.EngineSettings["Mode"] = "slow";
        clone.Databases.Include.Add("C");
        clone.Databases.Exclude.Clear();
        clone.Jobs[0].Schedule.Cron = "0 0 2 * * ?";
        clone.Window!.Days.Clear();
        clone.Objective!.MaxDataLossMinutes = 30;

        Assert.Equal("db01", original.Connection.Host);
        Assert.Equal("fast", original.EngineSettings["Mode"]);
        Assert.Equal(["A"], original.Databases.Include);
        Assert.Equal(["B"], original.Databases.Exclude);
        Assert.Equal("erp", clone.Id);
        Assert.Equal("ERP", clone.Name);
        Assert.Equal("some-engine", clone.Engine);
        Assert.False(clone.Enabled);
        Assert.Equal("/stage", clone.StagingDirectory);
        Assert.Equal(@"D:\stage", clone.ServerStagingDirectory);
        Assert.Equal("erp-prefix", clone.StoragePrefix);
        Assert.Equal("0 0 1 * * ?", original.Jobs[0].Schedule.Cron);
        Assert.Equal(7, original.Window!.Days.Count);
        Assert.Equal(15, original.Objective!.MaxDataLossMinutes);
        Assert.Equal(original.PausedUntilUtc, clone.PausedUntilUtc);
        Assert.Equal("backup", clone.Connection.UserName);
        Assert.Equal(5432, clone.Connection.Port);
        Assert.Equal("slow", clone.EngineSettings["MODE"]);
        Assert.Equal(DatabaseSelectionMode.ExplicitList, clone.Databases.Mode);
    }

    [Fact]
    public void DerivedNamesFallBackToId()
    {
        var server = new ServerProfile { Id = "erp" };

        Assert.Equal("erp", server.DisplayName);
        Assert.Equal("erp", server.EffectiveStoragePrefix);
        Assert.Equal("db-password-erp", server.DefaultPasswordSecretName);

        server.Name = "ERP";
        server.StoragePrefix = " backups/erp ";
        Assert.Equal("ERP", server.DisplayName);
        Assert.Equal("backups/erp", server.EffectiveStoragePrefix);
    }

    [Fact]
    public void NewProfilesNameNoEngineAndCarryNoEngineSettings()
    {
        var server = new ServerProfile();

        Assert.Equal("", server.Engine);
        Assert.Empty(server.EngineSettings);
        Assert.Equal("localhost", server.Connection.Host);
        Assert.Null(server.Connection.Port);
        Assert.Null(server.ServerStagingDirectory);
    }
}
