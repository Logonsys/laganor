using System.Diagnostics;
using System.Globalization;
using Laganor.Core.Engines;
using Laganor.Engines.PostgreSql.Tools;
using Xunit;

namespace Laganor.Engines.PostgreSql.Tests;

public sealed class ToolProcessRunnerTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly string _tools;

    public ToolProcessRunnerTests()
    {
        _tools = FakeTools.Install(Path.Combine(_temp.Path, "17"), "17.10");
    }

    public void Dispose() => _temp.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string PgDump => FakeTools.PathOf(_tools, ClientTool.PgDump);

    [Fact]
    public async Task CapturesStandardOutputAndASuccessfulExit()
    {
        var lines = new List<string>();

        var result = await new ToolProcessRunner().RunAsync(
            new ToolInvocation(PgDump, ["--version"]) { StandardOutputLine = lines.Add },
            Token);

        Assert.True(result.Succeeded);
        Assert.Equal(["pg_dump (PostgreSQL) 17.10"], lines);
    }

    [Fact]
    public async Task CapturesStandardErrorAndTheExitCodeOfAFailure()
    {
        var result = await new ToolProcessRunner().RunAsync(
            new ToolInvocation(PgDump, [])
            {
                Environment = new Dictionary<string, string>
                {
                    [FakeTools.ModeVariable] = "fail",
                    ["LAGANOR_FAKE_STDERR"] = "pg_dump: error: connection failed|password authentication failed for user \"x\"",
                    ["LAGANOR_FAKE_EXIT"] = "3",
                },
            },
            Token);

        Assert.False(result.Succeeded);
        Assert.Equal(3, result.ExitCode);
        Assert.Equal(2, result.ErrorLines.Count);
        Assert.Equal(PostgreSqlErrorCodes.AuthenticationFailed, ToolFailures.ToException("pg_dump", result).Code);
    }

    [Fact]
    public async Task InheritedPostgreSqlVariablesAreRemovedAndTheInvocationEnvironmentIsApplied()
    {
        var lines = new List<string>();
        var invocation = new ToolInvocation(PgDump, ["a", "b c"])
        {
            WorkingDirectory = _temp.Path,
            Environment = new Dictionary<string, string> { [FakeTools.ModeVariable] = "env", ["PGSERVICE"] = "laganor" },
            StandardOutputLine = lines.Add,
        };
        var info = ToolProcessRunner.CreateStartInfo(invocation with { Environment = new Dictionary<string, string>() });
        Assert.DoesNotContain(info.Environment.Keys, k => k.StartsWith("PG", StringComparison.OrdinalIgnoreCase));

        Environment.SetEnvironmentVariable("PGPASSWORD_LAGANOR_TEST", "leak");
        try
        {
            var result = await new ToolProcessRunner().RunAsync(invocation, Token);
            Assert.True(result.Succeeded);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PGPASSWORD_LAGANOR_TEST", null);
        }

        Assert.Contains("PGSERVICE=laganor", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("PGPASSWORD", StringComparison.Ordinal));
        Assert.Contains("ARGS=a b c", lines);
        Assert.Contains(lines, l => l.StartsWith("CWD=", StringComparison.Ordinal)
                                    && Path.GetFullPath(l[4..]).TrimEnd(Path.DirectorySeparatorChar) == Path.GetFullPath(_temp.Path).TrimEnd(Path.DirectorySeparatorChar));
    }

    [Fact]
    public async Task ATimeoutStopsTheProcessTreeAndIsReported()
    {
        var pidFile = Path.Combine(_temp.Path, "child.pid");
        int? parent = null;

        var result = await new ToolProcessRunner().RunAsync(
            new ToolInvocation(PgDump, [])
            {
                Environment = new Dictionary<string, string> { [FakeTools.ModeVariable] = "hang", ["LAGANOR_FAKE_PIDFILE"] = pidFile },
                Timeout = TimeSpan.FromSeconds(3),
                Started = pid => parent = pid,
            },
            Token);

        Assert.True(result.TimedOut);
        Assert.Equal(PostgreSqlErrorCodes.ToolTimeout, ToolFailures.ToException("pg_dump", result).Code);
        AssertExited(parent!.Value);
        AssertExited(ReadPid(pidFile));
    }

    [Fact]
    public async Task CancellationStopsTheProcessTreeAndThrows()
    {
        var pidFile = Path.Combine(_temp.Path, "child.pid");
        int? parent = null;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var run = new ToolProcessRunner().RunAsync(
            new ToolInvocation(PgDump, [])
            {
                Environment = new Dictionary<string, string> { [FakeTools.ModeVariable] = "hang", ["LAGANOR_FAKE_PIDFILE"] = pidFile },
                Started = pid => parent = pid,
            },
            cancel.Token);
        await WaitForAsync(() => File.Exists(pidFile) && new FileInfo(pidFile).Length > 0);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        AssertExited(parent!.Value);
        AssertExited(ReadPid(pidFile));
    }

    [Fact]
    public async Task TheProgressWatcherRunsWhileTheToolRuns()
    {
        var file = Path.Combine(_temp.Path, "out.dump");
        var sizes = new List<long>();

        var result = await new ToolProcessRunner().RunAsync(
            new ToolInvocation(PgDump, ["--file=" + file])
            {
                Environment = new Dictionary<string, string> { [FakeTools.ModeVariable] = "write", ["LAGANOR_FAKE_CHUNKS"] = "5" },
                WhileRunning = async token =>
                {
                    while (!token.IsCancellationRequested)
                    {
                        await Task.Delay(100, token);
                        if (File.Exists(file))
                        {
                            lock (sizes)
                            {
                                sizes.Add(new FileInfo(file).Length);
                            }
                        }
                    }
                },
            },
            Token);

        Assert.True(result.Succeeded);
        Assert.Equal(5000, new FileInfo(file).Length);
        lock (sizes)
        {
            Assert.NotEmpty(sizes);
        }
    }

    [Fact]
    public async Task AMissingExecutableIsReportedAsMissingClientTools()
    {
        var ex = await Assert.ThrowsAsync<EngineOperationException>(() =>
            new ToolProcessRunner().RunAsync(new ToolInvocation(Path.Combine(_temp.Path, "no-such-tool"), []), Token));

        Assert.Equal(PostgreSqlErrorCodes.ClientToolsNotFound, ex.Code);
    }

    private static int ReadPid(string file) => int.Parse(File.ReadAllText(file), CultureInfo.InvariantCulture);

    private static void AssertExited(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            Assert.True(process.WaitForExit(TimeSpan.FromSeconds(10)), $"Process {pid} is still running.");
        }
        catch (ArgumentException)
        {
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 2400 && !condition(); i++)
        {
            await Task.Delay(50, Token);
        }

        Assert.True(condition());
    }
}
