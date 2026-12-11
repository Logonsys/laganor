using System.Net;
using System.Net.Sockets;
using Laganor.Core;
using Laganor.Core.Crypto;
using Laganor.Core.Platform;
using Laganor.Platform;
using Laganor.Server.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class StartupTests
{
    [Fact]
    public async Task VersionPrintsTheProductVersionAndStartsNothing()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await LaganorServer.RunAsync([LaganorServer.VersionArgument], error, null, output);

        Assert.Equal(0, exitCode);
        Assert.Equal(Laganor.Core.ProductInfo.Name + " " + Laganor.Core.ProductInfo.Version, output.ToString().Trim());
        Assert.Equal("", error.ToString());
    }

    [Fact]
    public async Task TheStartupSequencePreparesTheDataDirectoryVaultDatabaseAndKeyringStateInOrder()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();

        var info = await admin.JsonAsync("/api/v1/system/info");
        var paths = new AppPaths(factory.Home);
        var messages = factory.Logs.Events.Select(e => e.MessageTemplate.Text).ToList();
        int IndexOf(string fragment) => messages.FindIndex(m => m.Contains(fragment, StringComparison.Ordinal));

        Assert.True(Directory.Exists(paths.StagingDirectory));
        Assert.True(File.Exists(paths.VaultPath));
        Assert.True(File.Exists(paths.DatabasePath));
        Assert.NotEmpty(Directory.GetFiles(paths.LogsDirectory));
        Assert.True(factory.Service<IDataDirectoryHardening>().Check(paths.PrivateDirectory).IsHardened);
        Assert.Equal("keyfile", info.GetProperty("vault").GetProperty("protector").GetString());
        Assert.True(info.GetProperty("database").GetProperty("current").GetBoolean());
        Assert.Equal(0, info.GetProperty("database").GetProperty("pendingMigrations").GetInt32());
        Assert.False(info.GetProperty("keyring").GetProperty("present").GetBoolean());
        Assert.False(info.GetProperty("setupRequired").GetBoolean());
        Assert.Equal("running", info.GetProperty("scheduler").GetProperty("state").GetString());
        Assert.True(info.GetProperty("dataDirectory").GetProperty("private").GetProperty("ok").GetBoolean());
        Assert.True(IndexOf("starting") < IndexOf("Created the secret vault"));
        Assert.True(IndexOf("Created the secret vault") < IndexOf("Applied database migrations"));
        Assert.True(IndexOf("Applied database migrations") < IndexOf("keyring has no active key"));
        Assert.True(IndexOf("keyring has no active key") < IndexOf("is not set up"));
        Assert.True(IndexOf("is not set up") < IndexOf("Listening on"));

        factory.Service<IKeyring>().CreateFirstKey();
        var withKey = await admin.JsonAsync("/api/v1/system/info");
        Assert.True(withKey.GetProperty("keyring").GetProperty("present").GetBoolean());
    }

    [Fact]
    public async Task AnUnknownBootstrapKeyStopsStartWithExitCodeTwo()
    {
        using var home = new TempHome();
        Directory.CreateDirectory(home.Path);
        await File.WriteAllTextAsync(Path.Combine(home.Path, "laganor.json"), "{ \"Server\": { \"Listn\": [\"127.0.0.1:1\"] } }", TestContext.Current.CancellationToken);

        var (exitCode, error) = await RunAsync(home.Path);

        Assert.Equal(ServerExitCodes.Bootstrap, exitCode);
        Assert.Contains("core.bootstrap-unknown-key", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MalformedBootstrapJsonStopsStartWithExitCodeTwo()
    {
        using var home = new TempHome();
        Directory.CreateDirectory(home.Path);
        await File.WriteAllTextAsync(Path.Combine(home.Path, "laganor.json"), "{ \"Server\": ", TestContext.Current.CancellationToken);

        var (exitCode, error) = await RunAsync(home.Path);

        Assert.Equal(ServerExitCodes.Bootstrap, exitCode);
        Assert.Contains("core.bootstrap-file-invalid", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlainHttpOnANetworkAddressWithoutAProxyIsRefused()
    {
        using var home = new TempHome();

        var (exitCode, error) = await RunAsync(home.Path, "--Server:Tls:Mode=none", "--Server:Listen:0=0.0.0.0:0");

        Assert.Equal(ServerExitCodes.Bootstrap, exitCode);
        Assert.Contains("server.tls-none-not-allowed", error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(home.Path, "private")));
    }

    [Fact]
    public async Task ASecondServerOnTheSameDataDirectoryStopsWithExitCodeThreeAndTheFirstKeepsRunning()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var held = factory.Service<ServerInstanceLock>();
        Assert.True(held.IsHeld);

        var (exitCode, error) = await RunAsync(factory.Home);

        Assert.Equal(ServerExitCodes.DataDirectory, exitCode);
        Assert.Contains(ServerErrors.DataDirectoryInUse, error, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/system/info")).StatusCode);

        held.Dispose();
        using var again = new ServerInstanceLock(new AppPaths(factory.Home));
        again.Acquire();
        Assert.True(again.IsHeld);
    }

    [Fact]
    public async Task APrivateDirectoryOwnedBySomeoneElseStopsStartWithExitCodeThree()
    {
        using var home = new TempHome();

        var (exitCode, error) = await RunAsync(home.Path, [], services =>
        {
            var real = new ServiceCollection().AddLaganorPlatform().BuildServiceProvider().GetRequiredService<IDataDirectoryHardening>();
            services.RemoveAll<IDataDirectoryHardening>();
            services.AddSingleton<IDataDirectoryHardening>(new ForeignOwnerHardening(real));
        });

        Assert.Equal(ServerExitCodes.DataDirectory, exitCode);
        Assert.Contains(DataDirectoryErrors.ForeignOwner, error, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(home.Path, "private", "secrets.vault")));
    }

    [Fact]
    public async Task AnUnavailableVaultKeyStopsStartWithExitCodeFour()
    {
        using var home = new TempHome();

        var (exitCode, error) = await RunAsync(home.Path, "--Secrets:Protector=env");

        Assert.Equal(ServerExitCodes.Vault, exitCode);
        Assert.Contains("core.vault-key-unavailable", error, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(home.Path, "private", "laganor.db")));
    }

    [Fact]
    public async Task ADatabaseFromANewerVersionStopsStartWithExitCodeFive()
    {
        using var home = new TempHome();
        await using (var first = new LaganorFactory(home))
        {
            _ = first.Services;
        }

        SqliteConnection.ClearAllPools();
        using (var connection = new SqliteConnection($"Data Source={Path.Combine(home.Private, "laganor.db")};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ('29991231000000_Future', '99.0.0');";
            command.ExecuteNonQuery();
        }

        var (exitCode, error) = await RunAsync(home.Path, "--Server:Tls:Mode=none");

        Assert.Equal(ServerExitCodes.Database, exitCode);
        Assert.Contains("persistence.database-newer-than-code", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMissingProvidedCertificateStopsStartWithExitCodeEight()
    {
        using var home = new TempHome();

        var (exitCode, error) = await RunAsync(home.Path, "--Server:Tls:Mode=provided", $"--Server:Tls:CertificatePath={Path.Combine(home.Path, "missing.pem")}");

        Assert.Equal(ServerExitCodes.Tls, exitCode);
        Assert.Contains("server.tls-certificate-missing", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AListenAddressInUseStopsStartWithExitCodeTen()
    {
        using var home = new TempHome();
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var port = ((IPEndPoint)blocker.LocalEndpoint).Port;

        var (exitCode, error) = await RunAsync(home.Path, "--Server:Tls:Mode=none", $"--Server:Listen:0=127.0.0.1:{port}");

        Assert.Equal(ServerExitCodes.Listener, exitCode);
        Assert.Contains("server.listen-failed", error, StringComparison.Ordinal);
    }

    private static Task<(int ExitCode, string Error)> RunAsync(string home, params string[] extra)
        => RunAsync(home, extra, null);

    private static async Task<(int ExitCode, string Error)> RunAsync(string home, string[] extra, Action<IServiceCollection>? services)
    {
        using var error = new StringWriter();
        var exitCode = await LaganorServer.RunAsync(KestrelHost.Arguments(home, extra), error, builder =>
        {
            KestrelHost.Quiet(builder);
            services?.Invoke(builder.Services);
        });
        return (exitCode, error.ToString());
    }

    private sealed class ForeignOwnerHardening(IDataDirectoryHardening inner) : IDataDirectoryHardening
    {
        public void CreateRoot(string directory) => inner.CreateRoot(directory);

        public void Apply(string directory, IReadOnlyCollection<string>? additionalPrincipals = null)
        {
            inner.Apply(directory, additionalPrincipals);
        }

        public HardeningReport Check(string directory, IReadOnlyCollection<string>? additionalPrincipals = null)
        {
            var report = inner.Check(directory, additionalPrincipals);
            return Path.GetFileName(directory) == AppPaths.PrivateDirectoryName
                ? report with { Findings = [.. report.Findings, HardeningFinding.Create(HardeningFindings.WrongOwner, (HardeningFindings.PathArgument, directory), (HardeningFindings.OwnerArgument, "EVIL\\mallory"))] }
                : report;
        }

        public HardeningReport CheckPrivateFile(string path, IReadOnlyCollection<string>? additionalPrincipals = null) => inner.CheckPrivateFile(path, additionalPrincipals);

        public FileStream CreatePrivateFile(string path, FileMode mode, FileAccess access, FileShare share) => inner.CreatePrivateFile(path, mode, access, share);
    }
}
