using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Laganor.Core.Backup;
using Laganor.Core.Chains;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Laganor.Engines.SqlServer.IntegrationTests;

[Collection(SqlServerTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class InterruptedLogTests(SqlServerFixture fixture) : IAsyncLifetime
{
    private readonly string _database = "LaganorCut_" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<BackupArtifact> _reported = [];
    private readonly List<string> _files = [];
    private CuttingProxy _proxy = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _proxy = new CuttingProxy(fixture.ServerHost, fixture.ServerPort);
        await fixture.ExecuteAsync($"CREATE DATABASE [{_database}]; ALTER DATABASE [{_database}] SET RECOVERY FULL;");
        await fixture.ExecuteAsync("CREATE TABLE dbo.Items (Id int NOT NULL PRIMARY KEY); INSERT dbo.Items VALUES (1);", _database);
    }

    public async ValueTask DisposeAsync()
    {
        await _proxy.DisposeAsync();
        await fixture.DropDatabaseIfExistsAsync(_database);
        foreach (var file in _files)
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task ALogThatSqlServerFinishedAfterTheConnectionBrokeIsStillTaken()
    {
        var full = await FullAsync();
        var request = LogRequest();

        var running = Through(() => _proxy.HoldAnswers()).BackupAsync(request, null, Token);
        await WaitUntilFinishedAsync(request);
        _proxy.Cut();
        var artifact = await running;

        Assert.True(File.Exists(artifact.Path));
        Assert.True(artifact.Metadata.ContainsKey(SqlServerChainMetadata.LastLsn));
        Assert.False(artifact.OnServer);
        Assert.True(Assert.Single(_reported).OnServer);
        await AssertChainContinuesAsync(full, artifact);
    }

    [Fact]
    public async Task ALogWhoseFateIsUnknownIsCollectedOnceTheServerAnswersAgain()
    {
        var full = await FullAsync();
        var request = LogRequest();

        var running = Through(() => _proxy.HoldAnswers()).BackupAsync(request, null, Token);
        await WaitUntilFinishedAsync(request);
        _proxy.Refuse();
        await Assert.ThrowsAnyAsync<Exception>(() => running);

        var known = Assert.Single(_reported);
        Assert.True(known.Unconfirmed);
        Assert.True(File.Exists(request.AgentPath));
        await Assert.ThrowsAnyAsync<Exception>(() => Through(null).CollectAsync(request, known, Token));
        Assert.True(File.Exists(request.AgentPath));

        _proxy.Accept();
        var artifact = await Through(null).CollectAsync(request, known, Token);

        Assert.NotNull(artifact);
        Assert.Equal((false, false), (artifact.OnServer, artifact.Unconfirmed));
        await AssertChainContinuesAsync(full, artifact);
    }

    [Fact]
    public async Task ALogThatSqlServerNeverTookIsNotInventedAndItsFileGoes()
    {
        var full = await FullAsync();
        var request = LogRequest();
        await File.WriteAllTextAsync(request.AgentPath, "half a backup", Token);

        Assert.Null(await fixture.BackupService().CollectAsync(request, null, Token));
        Assert.False(File.Exists(request.AgentPath));

        var known = new BackupArtifact(request.AgentPath) { OnServer = true };
        var failure = await Assert.ThrowsAsync<EngineOperationException>(() => fixture.BackupService().CollectAsync(request, known, Token));
        Assert.Equal(SqlServerChainCodes.MetadataUnavailable, failure.Code);
        await AssertChainContinuesAsync(full, null);
    }

    [Fact]
    public async Task TheBackupLoginMayAskForAnInterruptedLogToo()
    {
        await fixture.EnsureBackupLoginAsync(Token);
        var request = LogRequest() with { Server = fixture.BackupLoginProfile(SqlServerFixture.SmallDatabase), Database = SqlServerFixture.SmallDatabase };

        Assert.Null(await fixture.BackupService().CollectAsync(request, null, Token));
    }

    [Fact]
    public async Task AStoppedLogThatSqlServerRolledBackLeavesNothingBehind()
    {
        var full = await FullAsync();
        var request = LogRequest();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Through(cts.Cancel).BackupAsync(request, null, cts.Token));

        if (_reported.Count == 0)
        {
            Assert.False(File.Exists(request.AgentPath));
            await AssertChainContinuesAsync(full, null);
        }
        else
        {
            var artifact = await fixture.BackupService().CollectAsync(request, Assert.Single(_reported), Token);
            await AssertChainContinuesAsync(full, artifact);
        }
    }

    private async Task<ChainArtifact> FullAsync()
    {
        var started = DateTimeOffset.UtcNow;
        var artifact = await fixture.BackupService().BackupAsync(
            LogRequest() with
            {
                Method = new BackupMethod(BackupKind.Full, BackupUnit.Database, SqlServerEngine.BackupExtension),
                FileName = FileName(SqlServerEngine.BackupExtension),
                CopyOnly = false,
                Taken = null,
            },
            null,
            Token);
        await fixture.ExecuteAsync("INSERT dbo.Items VALUES (2);", _database, Token);
        return new ChainArtifact("full", BackupKind.Full, false, started, DateTimeOffset.UtcNow, artifact.Metadata);
    }

    private async Task AssertChainContinuesAsync(ChainArtifact full, BackupArtifact? log)
    {
        var server = fixture.AdminProfile(_database);
        var chain = new SqlServerChain(fixture.Connections, NullLogger<SqlServerChain>.Instance);
        var candidates = new List<ChainCandidate> { new(full, true) };
        if (log is not null)
        {
            var link = new ChainArtifact("log", BackupKind.Log, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, log.Metadata);
            Assert.Equal(LogFit.Continues, chain.FitLog(full, link));
            candidates.Insert(0, new ChainCandidate(link, true));
        }

        var check = await chain.CheckAsync(new ChainCheckRequest { Server = server, Database = _database, Kind = BackupKind.Log, Candidates = candidates }, Token);
        Assert.True(check.Intact, check.BreakCode);
        Assert.Equal(log is null ? "full" : "log", check.ParentArtifactId);
    }

    private SqlServerBackupService Through(Action? onStart) => new(fixture.Connections, new StartsLogger(onStart));

    private string FileName(string extension)
    {
        var name = _database + "_" + Guid.NewGuid().ToString("N")[..8] + extension;
        _files.Add(Path.Combine(fixture.AgentStagingDirectory, name));
        return name;
    }

    private BackupRequest LogRequest()
    {
        var server = fixture.AdminProfile(_database);
        server.Connection.Host = "127.0.0.1";
        server.Connection.Port = _proxy.Port;
        server.Connection.ConnectTimeoutSeconds = 5;
        return new BackupRequest
        {
            Server = server,
            Database = _database,
            Method = new BackupMethod(BackupKind.Log, BackupUnit.Database, SqlServerEngine.LogBackupExtension),
            Staging = fixture.StagingMap(server),
            FileName = FileName(SqlServerEngine.LogBackupExtension),
            Compression = true,
            Taken = artifact =>
            {
                _reported.Add(artifact);
                return Task.CompletedTask;
            },
        };
    }

    private async Task WaitUntilFinishedAsync(BackupRequest request)
    {
        var path = request.Staging.ServerPath(request.FileName).Replace("'", "''", StringComparison.Ordinal);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while ((int)(await fixture.ScalarAsync($"SELECT COUNT(*) FROM msdb.dbo.backupmediafamily WHERE physical_device_name = N'{path}';", cancellationToken: Token))! == 0)
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "SQL Server did not finish the log backup in time.");
            await Task.Delay(100, Token);
        }
    }

    private sealed class StartsLogger(Action? onStart) : ILogger<SqlServerBackupService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name == "LogBackupStarting")
            {
                onStart?.Invoke();
            }
        }
    }

    private sealed class CuttingProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentBag<TcpClient> _open = [];
        private readonly string _host;
        private readonly int _serverPort;
        private readonly Task _accepting;
        private volatile bool _holding;
        private volatile bool _refusing;

        public CuttingProxy(string host, int serverPort)
        {
            _host = host;
            _serverPort = serverPort;
            _listener.Start();
            _accepting = AcceptAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public void HoldAnswers() => _holding = true;

        public void Accept() => _refusing = false;

        public void Refuse()
        {
            _refusing = true;
            Cut();
        }

        public void Cut()
        {
            foreach (var client in _open)
            {
                client.Dispose();
            }

            _holding = false;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            Cut();
            _listener.Stop();
            await _accepting;
            _stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    if (_refusing)
                    {
                        client.Dispose();
                        continue;
                    }

                    var server = new TcpClient();
                    await server.ConnectAsync(_host, _serverPort, _stop.Token);
                    _open.Add(client);
                    _open.Add(server);
                    _ = PumpAsync(client, server, answers: false);
                    _ = PumpAsync(server, client, answers: true);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }

        private async Task PumpAsync(TcpClient from, TcpClient to, bool answers)
        {
            var buffer = new byte[16 * 1024];
            try
            {
                int read;
                while ((read = await from.GetStream().ReadAsync(buffer, _stop.Token)) > 0)
                {
                    if (!answers || !_holding)
                    {
                        await to.GetStream().WriteAsync(buffer.AsMemory(0, read), _stop.Token);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException or SocketException)
            {
            }
        }
    }
}
