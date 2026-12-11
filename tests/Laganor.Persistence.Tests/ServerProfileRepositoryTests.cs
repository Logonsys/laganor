using Laganor.Core.Configuration;
using Laganor.Persistence.Profiles;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class ServerProfileRepositoryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryFieldOfAProfileRoundTrips()
    {
        await using var database = await TestDatabase.CreateAsync();
        var profile = Samples.Profile("erp", "ERP Production");
        profile.Enabled = false;
        profile.Connection.Port = null;

        var created = await database.Profiles.CreateAsync(profile, Ct);
        var loaded = (await database.Profiles.GetAsync("erp", Ct))!;

        Assert.Equal(1, created.Version);
        Assert.Equal(TestDatabase.Start, created.CreatedUtc);
        Assert.Equal(TestDatabase.Start, loaded.UpdatedUtc);
        AssertSameProfile(profile, loaded.Profile);
        Assert.Equal("false", loaded.Profile.EngineSettings["integratedsecurity"]);
        Assert.NotSame(profile, loaded.Profile);
    }

    [Fact]
    public async Task ListIsOrderedByDisplayName()
    {
        await using var database = await TestDatabase.CreateAsync();
        await Samples.SaveProfileAsync(database, "zeta", "alpha");
        await Samples.SaveProfileAsync(database, "alpha", "Beta");
        await Samples.SaveProfileAsync(database, "mid", "");

        var list = await database.Profiles.ListAsync(Ct);

        Assert.Equal(["zeta", "alpha", "mid"], list.Select(p => p.Profile.Id));
    }

    [Fact]
    public async Task UpdateBumpsTheVersionAndTheUpdatedTime()
    {
        await using var database = await TestDatabase.CreateAsync();
        var created = await Samples.SaveProfileAsync(database, "erp");
        database.Time.Advance(TimeSpan.FromMinutes(5));
        var changed = created.Profile;
        changed.Window = new Laganor.Core.Jobs.BackupWindow { From = new TimeOnly(21, 0), To = new TimeOnly(5, 0) };
        changed.Objective = new Laganor.Core.Jobs.RecoveryObjective { MaxDataLossMinutes = 15, MaxDowntimeMinutes = 60 };
        changed.PausedUntilUtc = TestDatabase.Start.AddDays(1);
        changed.EngineSettings.Remove("Checksum");

        var updated = await database.Profiles.UpdateAsync(changed, created.Version, Ct);

        Assert.Equal(2, updated.Version);
        Assert.Equal(created.CreatedUtc, updated.CreatedUtc);
        Assert.Equal(TestDatabase.Start.AddMinutes(5), updated.UpdatedUtc);
        var loaded = (await database.Profiles.GetAsync("erp", Ct))!;
        Assert.Equal(new TimeOnly(21, 0), loaded.Profile.Window!.From);
        Assert.Equal(new TimeOnly(5, 0), loaded.Profile.Window.To);
        Assert.Equal(7, loaded.Profile.Window.Days.Count);
        Assert.Equal(15, loaded.Profile.Objective!.MaxDataLossMinutes);
        Assert.Equal(60, loaded.Profile.Objective.MaxDowntimeMinutes);
        Assert.Equal(TestDatabase.Start.AddDays(1), loaded.Profile.PausedUntilUtc);
        Assert.Equal(created.Profile.Jobs.Select(j => j.Id), loaded.Profile.Jobs.Select(j => j.Id));
        Assert.False(loaded.Profile.EngineSettings.ContainsKey("Checksum"));
    }

    [Fact]
    public async Task AStaleVersionIsAConcurrencyConflictAndChangesNothing()
    {
        await using var database = await TestDatabase.CreateAsync();
        var created = await Samples.SaveProfileAsync(database, "erp");
        var firstEditor = created.Profile;
        var secondEditor = created.Profile.Clone();
        firstEditor.Name = "First";
        secondEditor.Name = "Second";
        await database.Profiles.UpdateAsync(firstEditor, created.Version, Ct);

        var ex = await Assert.ThrowsAsync<PersistenceException>(() => database.Profiles.UpdateAsync(secondEditor, created.Version, Ct));

        Assert.Equal(PersistenceErrors.ConcurrencyConflict, ex.Code);
        Assert.Equal("First", (await database.Profiles.GetAsync("erp", Ct))!.Profile.Name);
    }

    [Fact]
    public async Task TheVersionColumnIsAConcurrencyTokenForRacingContexts()
    {
        await using var database = await TestDatabase.CreateAsync();
        await Samples.SaveProfileAsync(database, "erp");
        await using var first = database.CreateContext();
        await using var second = database.CreateContext();
        var a = await first.ServerProfiles.SingleAsync(p => p.Id == "erp", Ct);
        var b = await second.ServerProfiles.SingleAsync(p => p.Id == "erp", Ct);
        a.Name = "A";
        a.Version++;
        b.Name = "B";
        b.Version++;
        await first.SaveChangesAsync(Ct);

        var ex = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync(Ct));

        Assert.Equal(PersistenceErrors.ConcurrencyConflict, Storage.DbErrors.Translate(ex)!.Code);
    }

    [Fact]
    public async Task DeleteNeedsTheCurrentVersion()
    {
        await using var database = await TestDatabase.CreateAsync();
        var created = await Samples.SaveProfileAsync(database, "erp");

        var stale = await Assert.ThrowsAsync<PersistenceException>(() => database.Profiles.DeleteAsync("erp", created.Version + 1, Ct));
        await database.Profiles.DeleteAsync("erp", created.Version, Ct);
        var missing = await Assert.ThrowsAsync<PersistenceException>(() => database.Profiles.DeleteAsync("erp", created.Version, Ct));

        Assert.Equal(PersistenceErrors.ConcurrencyConflict, stale.Code);
        Assert.Equal(PersistenceErrors.NotFound, missing.Code);
        Assert.Null(await database.Profiles.GetAsync("erp", Ct));
    }

    [Fact]
    public async Task UpdatingAMissingProfileIsNotFound()
    {
        await using var database = await TestDatabase.CreateAsync();

        var ex = await Assert.ThrowsAsync<PersistenceException>(() => database.Profiles.UpdateAsync(Samples.Profile("ghost"), 1, Ct));

        Assert.Equal(PersistenceErrors.NotFound, ex.Code);
    }

    [Fact]
    public async Task IdsAreUnique()
    {
        await using var database = await TestDatabase.CreateAsync();
        await Samples.SaveProfileAsync(database, "erp", "One");

        var ex = await Assert.ThrowsAsync<PersistenceException>(() => Samples.SaveProfileAsync(database, "erp", "Two"));

        Assert.Equal(PersistenceErrors.AlreadyExists, ex.Code);
    }

    [Theory]
    [InlineData("Main SQL", "main sql")]
    [InlineData("Main SQL", "  MAIN SQL ")]
    [InlineData("Muhasebe", "MUHASEBE")]
    [InlineData("erp", "")]
    public async Task DisplayNamesAreUniqueIgnoringCase(string first, string second)
    {
        await using var database = await TestDatabase.CreateAsync();
        await Samples.SaveProfileAsync(database, "one", first);
        var other = Samples.Profile(second.Length == 0 ? "erp" : "two", second);

        var ex = await Assert.ThrowsAsync<PersistenceException>(() => database.Profiles.CreateAsync(other, Ct));

        Assert.Equal(PersistenceErrors.DuplicateName, ex.Code);
    }

    [Fact]
    public async Task TheDatabaseEnforcesNameUniquenessEvenWithoutThePreCheck()
    {
        await using var database = await TestDatabase.CreateAsync();
        await Samples.SaveProfileAsync(database, "one", "Same");

        var ex = Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => database.Execute(
            "INSERT INTO server_profiles (id, name, normalized_name, enabled, engine, connection_host, connection_timeout_seconds, database_selection, engine_settings, created_utc, updated_utc, version) "
            + "VALUES ('two', 'same', 'SAME', 1, 'sqlserver', 'h', 15, '{}', '{}', 0, 0, 1)"));

        Assert.Equal(19, ex.SqliteErrorCode);
    }

    [Fact]
    public async Task RenamingToANameThatIsFreeSucceedsAndToATakenNameFails()
    {
        await using var database = await TestDatabase.CreateAsync();
        var one = await Samples.SaveProfileAsync(database, "one", "One");
        await Samples.SaveProfileAsync(database, "two", "Two");

        var renamed = one.Profile;
        renamed.Name = "ONE";
        var kept = await database.Profiles.UpdateAsync(renamed, one.Version, Ct);
        renamed.Name = "two";
        var ex = await Assert.ThrowsAsync<PersistenceException>(() => database.Profiles.UpdateAsync(renamed, kept.Version, Ct));

        Assert.Equal(PersistenceErrors.DuplicateName, ex.Code);
    }

    [Fact]
    public async Task InvalidProfilesAreRejectedWithTypedErrors()
    {
        await using var database = await TestDatabase.CreateAsync();
        var profile = Samples.Profile("Bad_Id");
        profile.Engine = "";
        profile.Connection.Host = " ";
        profile.Connection.Port = 70000;
        profile.Connection.ConnectTimeoutSeconds = 0;
        profile.Connection.PasswordSecretName = "Not A Name";
        profile.Window = new Laganor.Core.Jobs.BackupWindow { Days = [], From = new TimeOnly(1, 0), To = new TimeOnly(1, 0) };
        profile.EngineSettings["AdminPassword"] = "hunter2";
        profile.Databases.Include.Add(" ");

        var ex = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Profiles.CreateAsync(profile, Ct));

        Assert.Equal(PersistenceErrors.ValidationFailed, ex.Code);
        Assert.Equivalent(
            new[]
            {
                new ValidationError("id", ValidationCodes.InvalidFormat),
                new ValidationError("engine", ValidationCodes.InvalidFormat),
                new ValidationError("connection.host", ValidationCodes.Required),
                new ValidationError("connection.port", ValidationCodes.OutOfRange),
                new ValidationError("connection.passwordSecretName", ValidationCodes.InvalidFormat),
                new ValidationError("connection.connectTimeoutSeconds", ValidationCodes.OutOfRange),
                new ValidationError("databases.include", ValidationCodes.InvalidFormat),
                new ValidationError("engineSettings.AdminPassword", ValidationCodes.SecretValueNotAllowed),
                new ValidationError("window", ValidationCodes.InvalidFormat),
            },
            ex.Errors,
            strict: true);
        Assert.DoesNotContain("hunter2", ex.Message, StringComparison.Ordinal);
        Assert.Empty(await database.Profiles.ListAsync(Ct));
    }

    private static void AssertSameProfile(ServerProfile expected, ServerProfile actual)
    {
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.Enabled, actual.Enabled);
        Assert.Equal(expected.Engine, actual.Engine);
        Assert.Equivalent(expected.Connection, actual.Connection, strict: true);
        Assert.Equal(expected.EngineSettings.OrderBy(p => p.Key), actual.EngineSettings.OrderBy(p => p.Key));
        Assert.Equivalent(expected.Databases, actual.Databases, strict: true);
        Assert.Equal(expected.StagingDirectory, actual.StagingDirectory);
        Assert.Equal(expected.ServerStagingDirectory, actual.ServerStagingDirectory);
        Assert.Equal(expected.StoragePrefix, actual.StoragePrefix);
        Assert.Equal(expected.Jobs.Select(j => (j.Id, j.Name, j.Kind, j.Schedule.Cron)), actual.Jobs.Select(j => (j.Id, j.Name, j.Kind, j.Schedule.Cron)));
    }
}
