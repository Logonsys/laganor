using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Cli;
using Laganor.Cli.Remote;
using Laganor.Core.Platform;
using Laganor.Core.Staging;
using Laganor.Platform.Credentials;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class CliTests : IAsyncLifetime
{
    private const string AdminPassword = TestPasswords.Admin;
    private const string ViewerPassword = TestPasswords.Other;

    private readonly TempHome _home = new();
    private readonly string _work = Path.Combine(Path.GetTempPath(), "laganor-cli-tests", Guid.NewGuid().ToString("N"));
    private KestrelHost _server = null!;
    private string _caFile = "";
    private string _address = "";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_work);
        _server = await KestrelHost.StartAsync(_home.Path);
        var (certificate, _) = await _server.HandshakeAsync();
        using (certificate)
        {
            _caFile = Write("server.pem", certificate.ExportCertificatePem());
        }

        _address = "https:" + "/" + "/localhost:" + _server.Address.Port;
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        _home.Dispose();
        try
        {
            Directory.Delete(_work, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task AnAdministratorSetsUpTheServerSignsInAndWorksOnlyThroughTheCli()
    {
        var anonymous = Environment(("LAGANOR_SERVER", _address), ("LAGANOR_CA_FILE", _caFile));
        var status = await RunAsync(["setup", "status", "--json"], anonymous);
        Assert.Equal(0, status.ExitCode);
        Assert.True(JsonNode.Parse(status.Output)!["setupRequired"]!.GetValue<bool>());

        var token = Write("setup-token", File.ReadAllText(Path.Combine(_home.Path, "private", "setup-token")).Trim() + "\n");
        var password = Write("admin-password", AdminPassword + "\n");
        var setup = await RunAsync(["setup", "complete", "--set", "userName=admin", "--set", "displayName=Administrator", "--secret", "token=" + token, "--secret", "password=" + password], anonymous);
        Assert.True(setup.ExitCode == 0, setup.All);

        var session = await RunAsync(["login", "--server", _address, "--ca-file", _caFile, "--user", "admin"], Environment(), passwords: [AdminPassword]);
        Assert.True(session.ExitCode == 0, session.All);
        Assert.Contains("admin (administrator)", session.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(AdminPassword, File.ReadAllText(Path.Combine(_work, "cli", CliProfiles.FileName)), StringComparison.Ordinal);

        var created = await RunAsync(["account", "create-token", "--set", "name=automation", "--json"], Environment());
        Assert.True(created.ExitCode == 0, created.All);
        var apiToken = (string)JsonNode.Parse(created.Output)!["token"]!;
        var tokenFile = Write("api-token", apiToken);
        Assert.Equal(0, (await RunAsync(["logout"], Environment())).ExitCode);

        var signedIn = await RunAsync(["login", "--server", _address, "--ca-file", _caFile, "--token-file", tokenFile], Environment());
        Assert.True(signedIn.ExitCode == 0, signedIn.All);
        Assert.Contains("API token", signedIn.Output, StringComparison.Ordinal);
        foreach (var file in Directory.GetFiles(Path.Combine(_work, "cli")).Where(path => !path.EndsWith(UserCredentialStore.FileSuffix, StringComparison.Ordinal)))
        {
            Assert.DoesNotContain(apiToken, File.ReadAllText(file), StringComparison.Ordinal);
        }

        var me = await RunAsync(["status"], Environment());
        Assert.Contains("administrator", me.Output, StringComparison.Ordinal);

        var viewerPassword = Write("viewer-password", ViewerPassword);
        var user = await RunAsync(["users", "create", "--set", "userName=victor", "--set", "role=viewer", "--secret", "password=" + viewerPassword, "--json"], Environment());
        Assert.True(user.ExitCode == 0, user.All);
        var userId = (string)JsonNode.Parse(user.Output)!["id"]!;
        var list = await RunAsync(["users", "list"], Environment());
        Assert.Contains("victor", list.Output, StringComparison.Ordinal);
        Assert.Contains("userName", list.Output.Split('\n')[0], StringComparison.Ordinal);

        var disabled = await RunAsync(["users", "disable", userId], Environment());
        Assert.True(disabled.ExitCode == 0, disabled.All);
        var shown = await RunAsync(["users", "get", userId, "--json"], Environment());
        Assert.False(JsonNode.Parse(shown.Output)!["enabled"]!.GetValue<bool>());
        var stale = await RunAsync(["users", "enable", userId, "--if-match", "\"1\""], Environment());
        Assert.Equal(ExitCodes.Conflict, stale.ExitCode);

        var leaked = await RunAsync(["users", "create", "--set", "userName=mallory", "--set", "password=Not-On-The-Command-Line-1"], Environment());
        Assert.Equal(ExitCodes.Usage, leaked.ExitCode);
        Assert.DoesNotContain("Not-On-The-Command-Line-1", leaked.All, StringComparison.Ordinal);
        Assert.Contains("--secret password", leaked.Error, StringComparison.Ordinal);

        var missing = await RunAsync(["users", "get", "nobody"], Environment(), language: "tr");
        Assert.Equal(ExitCodes.NotFound, missing.ExitCode);
        Assert.Contains("kod:", missing.Error, StringComparison.Ordinal);

        var personOnly = await RunAsync(["account", "create-token", "--set", "name=second"], Environment());
        Assert.Equal(ExitCodes.Forbidden, personOnly.ExitCode);

        var metrics = await RunAsync(["system", "metrics"], Environment());
        Assert.True(metrics.ExitCode == 0, metrics.All);
        Assert.Contains("laganor_", metrics.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALongOperationIsWaitedForAndItsResultDecidesTheExitCode()
    {
        var tokenFile = await AdministratorTokenAsync();
        var environment = Environment(("LAGANOR_SERVER", _address), ("LAGANOR_CA_FILE", _caFile), ("LAGANOR_TOKEN_FILE", tokenFile));
        var root = Path.Combine(_work, "nas");
        Directory.CreateDirectory(root);
        var definition = Write("target.json", JsonSerializer.Serialize(new
        {
            id = "nas",
            kind = "filesystem",
            name = "NAS",
            settings = new Dictionary<string, object> { ["root"] = root, ["verifyReadBack"] = false },
            retention = new { keepDaily = 7, keepWeekly = 0, keepMonthly = 0, keepYearly = 0 },
        }));
        var created = await RunAsync(["storage-targets", "create", "--body", definition], environment);
        Assert.True(created.ExitCode == 0, created.All);

        var probe = await RunAsync(["storage-targets", "probe", "nas", "--wait"], environment);
        Assert.True(probe.ExitCode == 0, probe.All);
        Assert.Contains("succeeded", probe.Output, StringComparison.Ordinal);

        Directory.Delete(root, recursive: true);
        File.WriteAllText(root, "not a folder");
        var broken = await RunAsync(["storage-targets", "probe", "nas", "--wait"], environment);
        Assert.Equal(ExitCodes.OperationFailed, broken.ExitCode);
        Assert.Contains("failed", broken.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryCommandHasHelpInBothLanguages()
    {
        foreach (var language in new[] { "en", "tr" })
        {
            foreach (var command in CliOperations.All)
            {
                var help = await RunAsync([command.Group, command.Action, "--help"], Environment(), language: language);
                Assert.True(help.ExitCode == 0, command.Command + ": " + help.All);
                Assert.Contains("laganor " + command.Group + " " + command.Action, help.Output, StringComparison.Ordinal);
            }

            foreach (var group in CliOperations.Groups)
            {
                var help = await RunAsync([group.Name], Environment(), language: language);
                Assert.True(help.ExitCode == 0, group.Name + ": " + help.All);
            }
        }
    }

    [Fact]
    public async Task StagingApplyRunsOnlyStepsBuiltOnThisMachineAfterConfirmationAndReportsThem()
    {
        var steps = StagingApplyCommand.Steps(JsonNode.Parse("""[{"kind":"create-folder","shell":"powershell","path":"C:\\Laganor\\staging"},{"kind":"share-folder","shell":"powershell","path":"C:\\Laganor\\staging","account":"SQL\\svc","shareName":"laganor-staging"}]""") as JsonArray);
        Assert.Equal([StagingStepKind.CreateFolder, StagingStepKind.ShareFolder], steps.Select(s => s.Kind));

        var unknown = await Assert.ThrowsAsync<CliFailure>(() => Task.FromResult(StagingApplyCommand.Steps(JsonNode.Parse("""[{"kind":"run-anything","shell":"powershell","path":"x"}]""") as JsonArray)));
        Assert.Equal(ExitCodes.Conflict, unknown.ExitCode);

        var injected = new StagingStep(StagingStepKind.CreateFolder, StagingShell.PowerShell, "C:\\x\"; Remove-Item C:\\ -Recurse; \"");
        Assert.Throws<StagingFixException>(() => StagingCommands.Validate(injected));

        var tokenFile = await AdministratorTokenAsync();
        var environment = Environment(("LAGANOR_SERVER", _address), ("LAGANOR_CA_FILE", _caFile), ("LAGANOR_TOKEN_FILE", tokenFile));
        var missing = await RunAsync(["local", "staging", "apply", "--draft", "no-such-draft", "--yes"], environment);
        Assert.Equal(ExitCodes.NotFound, missing.ExitCode);
    }

    [Fact]
    public async Task StagingApplyRunsThePlanOfTheDraftOnTheServerMachineOnlyAfterConfirmation()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The draft describes a Windows machine whose staging folder is a real folder of this machine.");

        await using var world = await DraftWorld.CreateAsync();
        var id = (await world.CreateDraftAsync()).GetProperty("id").GetString()!;
        var fix = await world.Admin.JsonAsync($"/api/v1/source-drafts/{id}/staging-fix");
        var commands = fix.GetProperty("commands").EnumerateArray().Select(c => c.GetString()!).ToList();
        using var created = await world.Admin.PostAsync("/api/v1/tokens", new { name = "cli" });
        var token = (await created.Body()).GetProperty("token").GetString()!;
        using var handler = world.Factory.Server.CreateHandler();
        var platform = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton<IMachineFacts>(world.Machine)
            .AddSingleton<IStagingFixExecutor>(world.Executor)
            .BuildServiceProvider();
        var environment = Environment(("LAGANOR_SERVER", "http:" + "/" + "/localhost"), ("LAGANOR_TOKEN", token));

        var declined = await RunAsync(["local", "staging", "apply", "--draft", id], environment, input: "no\n", handler: handler, platform: platform);
        Assert.Equal(ExitCodes.OperationCancelled, declined.ExitCode);
        Assert.Empty(world.Executor.Applied);
        foreach (var command in commands)
        {
            Assert.Contains(command, declined.Output, StringComparison.Ordinal);
        }

        var applied = await RunAsync(["local", "staging", "apply", "--draft", id], environment, input: "yes\n", handler: handler, platform: platform);
        Assert.True(applied.ExitCode == 0, applied.All);
        Assert.Equal(commands, StagingCommands.Describe(Assert.Single(world.Executor.Applied)));
        var draft = await world.Admin.JsonAsync($"/api/v1/source-drafts/{id}");
        Assert.Equal(@"\\backup-01\laganor-staging\erp-production", draft.GetProperty("serverStagingDirectory").GetString());
        var record = Assert.Single(await world.Factory.AuditAsync(), r => r.Action == "source.staging-fix-applied");
        Assert.Equal("cli", JsonElement.Parse(record.Detail!).GetProperty("appliedBy").GetString());

        world.Machine.Facts = world.Machine.Facts with { HostName = "OTHER-01" };
        var elsewhere = await RunAsync(["local", "staging", "apply", "--draft", id, "--yes"], environment, handler: handler, platform: new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton<IMachineFacts>(new FixedMachineFacts())
            .AddSingleton<IStagingFixExecutor>(world.Executor)
            .BuildServiceProvider());
        Assert.Equal(ExitCodes.Conflict, elsewhere.ExitCode);
        Assert.Single(world.Executor.Applied);
    }

    private async Task<string> AdministratorTokenAsync()
    {
        using var client = _server.Client();
        var setupToken = File.ReadAllText(Path.Combine(_home.Path, "private", "setup-token")).Trim();
        using (var setup = await client.PostAsJsonAsync("/api/v1/setup", new { token = setupToken, userName = "admin", displayName = "Administrator", password = AdminPassword }, Ct))
        {
            Assert.Equal(System.Net.HttpStatusCode.Created, setup.StatusCode);
        }

        var session = await RunAsync(["login", "--server", _address, "--ca-file", _caFile, "--user", "admin", "--profile", "person"], Environment(), passwords: [AdminPassword]);
        Assert.True(session.ExitCode == 0, session.All);
        var created = await RunAsync(["account", "create-token", "--set", "name=automation", "--json", "--profile", "person"], Environment());
        Assert.True(created.ExitCode == 0, created.All);
        return Write("token-" + Guid.NewGuid().ToString("N"), (string)JsonNode.Parse(created.Output)!["token"]!);
    }

    private string Write(string name, string content)
    {
        var path = Path.Combine(_work, name);
        File.WriteAllText(path, content);
        return path;
    }

    private Hashtable Environment(params (string Name, string Value)[] values)
    {
        var environment = new Hashtable { ["LAGANOR_CLI_HOME"] = Path.Combine(_work, "cli") };
        foreach (var (name, value) in values)
        {
            environment[name] = value;
        }

        return environment;
    }

    private static async Task<CliRun> RunAsync(string[] arguments, Hashtable environment, string language = "en", string[]? passwords = null, string? input = null, HttpMessageHandler? handler = null, IServiceProvider? platform = null)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var application = new CliApplication(output, error, new QueuedPasswords(passwords ?? []), _ => null)
        {
            Variables = environment,
            Input = new StringReader(input ?? ""),
            Handler = handler,
            Platform = platform,
        };
        var exitCode = await application.RunAsync([.. arguments, "--lang", language], Ct);
        return new CliRun(exitCode, output.ToString(), error.ToString());
    }

    private sealed record CliRun(int ExitCode, string Output, string Error)
    {
        public string All => Output + Error;
    }

    private sealed class QueuedPasswords(string[] values) : IPassphraseReader
    {
        private readonly Queue<string> _values = new(values);

        public string Read(string prompt) => _values.Count > 0 ? _values.Dequeue() : "";
    }
}
