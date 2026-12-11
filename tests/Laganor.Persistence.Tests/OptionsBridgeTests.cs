using Laganor.Core.Configuration;
using Laganor.Persistence.Configuration;
using Laganor.Persistence.Settings;
using Laganor.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class OptionsBridgeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheCoreOptionsMonitorIsTheDatabaseBackedOne()
    {
        await using var database = await TestDatabase.CreateAsync();

        var monitor = database.Provider.GetRequiredService<IOptionsMonitor<LaganorOptions>>();

        Assert.Same(database.Options, monitor);
        Assert.Empty(monitor.CurrentValue.Servers);
        Assert.Equal(400, monitor.CurrentValue.History.RetentionDays);
        Assert.Same(monitor.CurrentValue, monitor.Get(Options.DefaultName));
    }

    [Fact]
    public async Task WritesThroughTheRepositoriesNotifyListenersWithTheNewValues()
    {
        await using var database = await TestDatabase.CreateAsync();
        var monitor = database.Provider.GetRequiredService<IOptionsMonitor<LaganorOptions>>();
        _ = monitor.CurrentValue;
        var seen = new List<LaganorOptions>();
        using var registration = monitor.OnChange((options, _) => seen.Add(options));

        var created = await Samples.SaveProfileAsync(database, "erp", "ERP");
        await database.Settings.UpdateAsync(SettingsSections.Schedule, new ScheduleOptions { Cron = "0 0 1 * * ?", TimeZone = "UTC" }, 0, Ct);
        var renamed = created.Profile;
        renamed.Name = "ERP Prod";
        await database.Profiles.UpdateAsync(renamed, created.Version, Ct);
        await database.Profiles.DeleteAsync("erp", created.Version + 1, Ct);

        Assert.Equal(4, seen.Count);
        Assert.Equal("ERP", Assert.Single(seen[0].Servers).Name);
        Assert.Equal("0 0 1 * * ?", seen[1].Schedule.Cron);
        Assert.Equal("ERP Prod", Assert.Single(seen[2].Servers).Name);
        Assert.Empty(seen[3].Servers);
        Assert.Same(seen[3], monitor.CurrentValue);
        Assert.Equal("0 0 1 * * ?", monitor.CurrentValue.Schedule.Cron);
    }

    [Fact]
    public async Task RejectedWritesDoNotNotify()
    {
        await using var database = await TestDatabase.CreateAsync();
        var seen = 0;
        using var registration = database.Options.OnChange((_, _) => seen++);
        await Samples.SaveProfileAsync(database, "erp");

        await Assert.ThrowsAsync<PersistenceException>(() => Samples.SaveProfileAsync(database, "erp"));
        await Assert.ThrowsAsync<PersistenceValidationException>(
            () => database.Settings.UpdateAsync(SettingsSections.History, new HistoryOptions { RetentionDays = -1 }, 0, Ct));

        Assert.Equal(1, seen);
    }

    [Fact]
    public async Task ADisposedRegistrationIsNotCalledAgain()
    {
        await using var database = await TestDatabase.CreateAsync();
        var seen = 0;
        var registration = database.Options.OnChange((_, _) => seen++);
        await Samples.SaveProfileAsync(database, "one");

        registration!.Dispose();
        await Samples.SaveProfileAsync(database, "two");

        Assert.Equal(1, seen);
        Assert.Equal(2, database.Options.CurrentValue.Servers.Count);
    }

    [Fact]
    public async Task ValuesSurviveARestart()
    {
        var database = await TestDatabase.CreateAsync();
        await using (database)
        {
            await Samples.SaveProfileAsync(database, "erp", "ERP");
            await database.Settings.UpdateAsync(SettingsSections.Retention, new RetentionOptions { RemoteDays = 99 }, 0, Ct);
            await database.Provider.DisposeAsync();

            await using var restarted = database.Reopen();
            await restarted.Initializer.InitializeAsync(Ct);
            var options = restarted.Provider.GetRequiredService<IOptionsMonitor<LaganorOptions>>().CurrentValue;

            Assert.Equal("ERP", Assert.Single(options.Servers).Name);
            Assert.Equal(99, options.Retention.RemoteDays);
            Assert.Equal("ERP", options.FindServer("erp")!.DisplayName);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OptionsConfiguredInCodeOrFilesDoNotOverrideTheDatabase(bool configureFirst)
    {
        await using var database = await TestDatabase.CreateAsync();
        var services = new ServiceCollection();
        services.AddSingleton(database.Paths);
        services.AddSingleton<TimeProvider>(database.Time);
        services.AddSingleton<Core.Secrets.ISecretStore>(database.Secrets);
        services.AddLaganorPlatform();
        if (configureFirst)
        {
            ConfigureFromFile(services);
            services.AddLaganorPersistence();
        }
        else
        {
            services.AddLaganorPersistence();
            ConfigureFromFile(services);
        }

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptionsMonitor<LaganorOptions>>().CurrentValue;

        Assert.Single(services, d => d.ServiceType == typeof(IOptionsMonitor<LaganorOptions>));
        Assert.Empty(options.Servers);
        Assert.Equal(new RetentionOptions().LocalDays, options.Retention.LocalDays);
        Assert.Empty(provider.GetRequiredService<IOptions<LaganorOptions>>().Value.Servers);
    }

    private static void ConfigureFromFile(IServiceCollection services)
        => services.Configure<LaganorOptions>(o =>
        {
            o.Servers.Add(Samples.Profile("from-file"));
            o.Retention.LocalDays = 77;
        });

    [Fact]
    public async Task IOptionsResolvesTheCurrentDatabaseValue()
    {
        await using var database = await TestDatabase.CreateAsync();
        await Samples.SaveProfileAsync(database, "erp");

        var options = database.Provider.GetRequiredService<IOptions<LaganorOptions>>().Value;

        Assert.Equal("erp", Assert.Single(options.Servers).Id);
    }

    [Fact]
    public void TheBootstrapAndDatabaseSplitIsDisjointAndCoversEveryOptionsSection()
    {
        var bootstrap = ConfigurationSplit.BootstrapKeys.Select(k => k.ToUpperInvariant()).ToHashSet();
        var stored = ConfigurationSplit.DatabaseSections.Select(k => k.ToUpperInvariant()).ToHashSet();
        var optionSections = typeof(LaganorOptions).GetProperties()
            .Where(p => p.CanWrite)
            .Select(p => p.Name.ToUpperInvariant())
            .ToHashSet();

        Assert.Empty(bootstrap.Intersect(stored));
        Assert.Equal(optionSections.Order(), stored.Order());
        Assert.Contains("SECRETS", bootstrap);
        Assert.Contains("LAGANOR_HOME", ConfigurationSplit.BootstrapEnvironmentVariables);
    }
}
