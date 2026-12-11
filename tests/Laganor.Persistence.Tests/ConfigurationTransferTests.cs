using System.Text;
using System.Text.Json;
using Laganor.Core.Configuration;
using Laganor.Persistence.Settings;
using Laganor.Persistence.Transfer;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class ConfigurationTransferTests
{
    private const string Password = "do-not-export-this-password";
    private const string TargetSecret = "do-not-export-this-target-secret";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ExportThenImportIntoAnEmptyDatabaseRoundTrips()
    {
        await using var source = await TestDatabase.CreateAsync();
        await Populate(source);
        using var exported = new MemoryStream();
        await source.Transfer.ExportAsync(exported, Ct);

        await using var target = await TestDatabase.CreateAsync();
        exported.Position = 0;
        await target.Transfer.ImportAsync(exported, Ct);

        var before = await source.Transfer.ExportAsync(Ct);
        var after = await target.Transfer.ExportAsync(Ct);
        Assert.Equal(Normalize(before), Normalize(after));
        Assert.Equal(["erp", "shop"], target.Options.CurrentValue.Servers.Select(s => s.Id).Order());
        Assert.Equal(12, target.Options.CurrentValue.Retention.RemoteDays);
        Assert.Equal("Europe/Istanbul", target.Options.CurrentValue.Schedule.TimeZone);
        Assert.All((await target.Profiles.ListAsync(Ct)), p => Assert.Equal(1, p.Version));
        Assert.Equal(["nas"], (await target.Targets.ListAsync(Ct)).Select(t => t.Id));
        Assert.Equal(["nas"], (await target.Profiles.GetAsync("erp", Ct))!.Profile.StorageTargets);
        Assert.Null(target.Secrets.GetBytes("storage-nas-access-secret"));
        var drill = (await target.Profiles.GetAsync("erp", Ct))!.Profile.Drill;
        Assert.True(drill!.Enabled);
        Assert.Equal(Laganor.Core.Restore.DrillSelection.All, drill.Selection);
        Assert.Equal(2, drill.MaxHours);
    }

    [Fact]
    public async Task AVersionOneDocumentWithoutStorageTargetsStillImports()
    {
        await using var database = await TestDatabase.CreateAsync();
        const string json = "{\"format\":\"laganor-configuration\",\"version\":1,\"servers\":[{\"id\":\"erp\",\"name\":\"ERP\",\"engine\":\"sqlserver\",\"connection\":{\"host\":\"db\",\"connectTimeoutSeconds\":15}}]}";

        await database.Transfer.ImportAsync(new MemoryStream(Encoding.UTF8.GetBytes(json)), Ct);

        Assert.Empty(await database.Targets.ListAsync(Ct));
        Assert.Empty((await database.Profiles.GetAsync("erp", Ct))!.Profile.StorageTargets);
    }

    [Fact]
    public async Task ImportRefusesADatabaseThatAlreadyHasStorageTargets()
    {
        await using var source = await TestDatabase.CreateAsync();
        await Populate(source);
        var document = await source.Transfer.ExportAsync(Ct);
        await using var target = await TestDatabase.CreateAsync();
        await target.Targets.CreateAsync(Laganor.Storage.Contract.InMemoryStorageProvider.Target("other"), cancellationToken: Ct);

        var ex = await Assert.ThrowsAsync<PersistenceException>(() => target.Transfer.ImportAsync(document, Ct));

        Assert.Equal(PersistenceErrors.ImportTargetNotEmpty, ex.Code);
    }

    [Fact]
    public async Task InvalidAndDuplicateStorageTargetsImportNothing()
    {
        await using var source = await TestDatabase.CreateAsync();
        await Populate(source);
        var document = await source.Transfer.ExportAsync(Ct);
        document.StorageTargets.Add(StorageTargetDocument.From(Laganor.Storage.Contract.InMemoryStorageProvider.Target("nas")));
        document.StorageTargets.Add(new StorageTargetDocument { Id = "s3", Name = "S3", Kind = "s3" });
        await using var target = await TestDatabase.CreateAsync();

        var ex = await Assert.ThrowsAsync<PersistenceValidationException>(() => target.Transfer.ImportAsync(document, Ct));

        Assert.Contains(new ValidationError("storageTargets[1].id", ValidationCodes.Duplicate), ex.Errors);
        Assert.Contains(new ValidationError("storageTargets[2].kind", Core.Storage.StorageErrorCodes.UnknownProvider), ex.Errors);
        Assert.Empty(await target.Profiles.ListAsync(Ct));
        Assert.Empty(await target.Targets.ListAsync(Ct));
    }

    [Fact]
    public async Task TheExportIsAVersionedDocumentWithoutSecrets()
    {
        await using var database = await TestDatabase.CreateAsync();
        await Populate(database);
        using var exported = new MemoryStream();

        await database.Transfer.ExportAsync(exported, Ct);
        var json = Encoding.UTF8.GetString(exported.ToArray());
        using var document = JsonDocument.Parse(json);

        Assert.Equal("laganor-configuration", document.RootElement.GetProperty("format").GetString());
        Assert.Equal(7, document.RootElement.GetProperty("version").GetInt32());
        var erpJobs = document.RootElement.GetProperty("servers").EnumerateArray().Single(s => s.GetProperty("id").GetString() == "erp").GetProperty("jobs");
        Assert.Equal("full", erpJobs[0].GetProperty("id").GetString());
        Assert.Equal("nas", document.RootElement.GetProperty("storageTargets")[0].GetProperty("id").GetString());
        Assert.DoesNotContain(TargetSecret, json, StringComparison.Ordinal);
        Assert.Equal(2, document.RootElement.GetProperty("servers").GetArrayLength());
        Assert.Equal(SettingsSections.All.Select(s => s.Name).Order(), document.RootElement.GetProperty("settings").EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(1, document.RootElement.GetProperty("settings").GetProperty("retention").GetProperty("schemaVersion").GetInt32());
        Assert.DoesNotContain(Password, json, StringComparison.Ordinal);
        Assert.Contains("db-password-erp", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImportReplacesSettingsWrittenBySetupButRefusesAnInstallationWithSources()
    {
        await using var source = await TestDatabase.CreateAsync();
        await Populate(source);
        var document = await source.Transfer.ExportAsync(Ct);
        await using var target = await TestDatabase.CreateAsync();
        await target.Settings.UpdateAsync(SettingsSections.History, new HistoryOptions { RetentionDays = 11 }, 0, Ct);
        Assert.True(await target.Transfer.IsEmptyAsync(Ct));

        await target.Transfer.ImportAsync(document, Ct);

        var history = await target.Settings.GetAsync(SettingsSections.History, Ct);
        Assert.Equal(HistoryOptions.DefaultRetentionDays, history.Value.RetentionDays);
        Assert.Equal(2, history.Version);
        Assert.False(await target.Transfer.IsEmptyAsync(Ct));
        var ex = await Assert.ThrowsAsync<PersistenceException>(() => target.Transfer.ImportAsync(document, Ct));
        Assert.Equal(PersistenceErrors.ImportTargetNotEmpty, ex.Code);
    }

    [Fact]
    public async Task TheSecretNamesOfTheLastImportAreKeptAndAnOlderDocumentClearsThem()
    {
        await using var database = await TestDatabase.CreateAsync();
        var named = new ConfigurationDocument { SecretNames = ["db-password-erp", "storage-nas-password", "db-password-erp"] };

        await database.Transfer.ImportAsync(named, Ct);
        Assert.Equal(["db-password-erp", "storage-nas-password"], (await database.Transfer.ImportedSecretNamesAsync(Ct)).Order());

        await database.Transfer.ImportAsync(new ConfigurationDocument { Version = 4 }, Ct);
        Assert.Empty(await database.Transfer.ImportedSecretNamesAsync(Ct));
    }

    [Fact]
    public async Task AnInvalidDocumentImportsNothing()
    {
        await using var source = await TestDatabase.CreateAsync();
        await Populate(source);
        var document = await source.Transfer.ExportAsync(Ct);
        document.Servers[1].Id = "Not Valid";
        document.Servers.Add(ServerProfileDocument.From(Samples.Profile("erp", "Other")));
        await using var target = await TestDatabase.CreateAsync();

        var ex = await Assert.ThrowsAsync<PersistenceValidationException>(() => target.Transfer.ImportAsync(document, Ct));

        Assert.Contains(new ValidationError("servers[1].id", ValidationCodes.InvalidFormat), ex.Errors);
        Assert.Contains(new ValidationError("servers[2].id", ValidationCodes.Duplicate), ex.Errors);
        Assert.Empty(await target.Profiles.ListAsync(Ct));
        Assert.Equal(0, target.Scalar("SELECT COUNT(*) FROM settings"));
    }

    [Theory]
    [InlineData("{\"format\":\"something-else\",\"version\":1}", PersistenceErrors.ImportDocumentInvalid)]
    [InlineData("{\"format\":\"laganor-configuration\",\"version\":8}", PersistenceErrors.ImportVersionUnsupported)]
    [InlineData("{\"format\":\"laganor-configuration\",\"version\":0}", PersistenceErrors.ImportVersionUnsupported)]
    [InlineData("{\"format\":\"laganor-configuration\",\"version\":1,\"settings\":{\"retention\":{\"schemaVersion\":9,\"value\":{}}}}", PersistenceErrors.ImportVersionUnsupported)]
    [InlineData("{\"format\":\"laganor-configuration\",\"version\":1,\"settings\":{\"mystery\":{\"schemaVersion\":1,\"value\":{}}}}", PersistenceErrors.ImportDocumentInvalid)]
    [InlineData("{\"format\":\"laganor-configuration\",\"version\":1,\"unexpected\":true}", PersistenceErrors.ImportDocumentInvalid)]
    [InlineData("not json", PersistenceErrors.ImportDocumentInvalid)]
    public async Task MalformedDocumentsAreRejectedWithTypedErrors(string json, string code)
    {
        await using var database = await TestDatabase.CreateAsync();

        var ex = await Assert.ThrowsAsync<PersistenceException>(
            () => database.Transfer.ImportAsync(new MemoryStream(Encoding.UTF8.GetBytes(json)), Ct));

        Assert.Equal(code, ex.Code);
    }

    private static async Task Populate(TestDatabase database)
    {
        database.Secrets.SetString("db-password-erp", Password);
        await database.Targets.CreateAsync(Laganor.Storage.Contract.InMemoryStorageProvider.Target("nas"), cancellationToken: Ct);
        await database.Targets.SetSecretAsync("nas", Laganor.Storage.Contract.InMemoryStorageProvider.AccessSecretName, Encoding.UTF8.GetBytes(TargetSecret), cancellationToken: Ct);
        var erp = Samples.Profile("erp", "ERP");
        erp.StorageTargets = ["nas"];
        erp.Drill = new Laganor.Core.Restore.RestoreDrillPlan { Enabled = true, Selection = Laganor.Core.Restore.DrillSelection.All, MaxHours = 2 };
        await database.Profiles.CreateAsync(erp, Ct);
        var shop = Samples.Profile("shop", "");
        shop.Databases = new DatabaseSelectionOptions();
        shop.EngineSettings.Clear();
        shop.Jobs = [];
        await database.Profiles.CreateAsync(shop, Ct);
        await database.Settings.UpdateAsync(SettingsSections.Retention, new RetentionOptions { RemoteDays = 12 }, 0, Ct);
        await database.Settings.UpdateAsync(SettingsSections.Schedule, new ScheduleOptions { TimeZone = "Europe/Istanbul" }, 0, Ct);
    }

    private static string Normalize(ConfigurationDocument document)
    {
        document.ExportedUtc = default;
        document.SecretNames = null;
        return JsonSerializer.Serialize(document);
    }
}
