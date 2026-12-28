using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Laganor.Core;
using Laganor.Core.Backup;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Chains;
using Laganor.Core.Engines;
using Laganor.Core.Jobs;
using Laganor.Core.Crypto;
using Laganor.Core.Notifications;
using Laganor.Core.Restore;
using Laganor.Core.Secrets;
using Laganor.Core.Staging;
using Laganor.Core.Storage;
using Laganor.Persistence;
using Laganor.Persistence.Initialization;
using Laganor.Persistence.Targets;
using Laganor.Platform;
using Laganor.Storage.S3;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.MsSql;
using Xunit;

namespace Laganor.Engines.SqlServer.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class DirectWriteTests : IAsyncLifetime
{
    private const string AccessKeyId = "laganor-direct";
    private const string Bucket = "laganor-direct";
    private const string TargetId = "direct";
    private const string LockedTargetId = "locked";
    private const string Database = "LaganorDirect";
    private const string AdminSecret = "sql-direct-admin";
    private readonly string _runId = Guid.NewGuid().ToString("N")[..10];
    private readonly string _secretKey = "Sk-" + Guid.NewGuid().ToString("N");
    private readonly string _password;
    private readonly string _root;
    private readonly int _port = FreePort();
    private MsSqlContainer? _sql;
    private IContainer? _minio;
    private ServiceProvider? _provider;
    private byte[] _certificatePem = [];
    private string _thumbprint = "";

    public DirectWriteTests()
    {
        _password = $"Dw-{_runId}-Aa1!";
        _root = Path.Combine(Path.GetTempPath(), "laganor-direct-" + _runId);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private ServiceProvider Services => _provider ?? throw new InvalidOperationException("Not initialised.");

    private Uri Endpoint => new("https:" + new string('/', 2) + "localhost:" + _port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/");

    public async ValueTask InitializeAsync()
    {
        TestcontainersSettings.ResourceReaperEnabled = false;
        var (certificate, key) = CreateCertificate();
        _certificatePem = Encoding.ASCII.GetBytes(certificate);
        Directory.CreateDirectory(Path.Combine(_root, "staging"));
        _sql = SqlServerFixture.RunAsHostUser(new MsSqlBuilder(SqlServerFixture.Image)
            .WithName("laganor-direct-sql-" + _runId)
            .WithLabel(SqlServerFixture.ContainerLabel, "sqlserver-direct")
            .WithPassword(_password)
            .WithPortBinding(_port, _port)
            .WithBindMount(Path.Combine(_root, "staging"), SqlServerFixture.SqlServerStagingDirectory)
            .WithResourceMapping(_certificatePem, FilePath.Of("/var/opt/mssql/security/ca-certificates/laganor-minio.crt"), fileMode: Unix.FileMode644))
            .Build();
        await _sql.StartAsync(Token);
        var sqlId = _sql.Id;
        _minio = new ContainerBuilder(S3EndToEndTests.MinioImage)
            .WithName("laganor-direct-minio-" + _runId)
            .WithLabel(SqlServerFixture.ContainerLabel, "minio-direct")
            .WithEnvironment("MINIO_ROOT_USER", AccessKeyId)
            .WithEnvironment("MINIO_ROOT_PASSWORD", _secretKey)
            .WithResourceMapping(_certificatePem, FilePath.Of("/certs/public.crt"), fileMode: Unix.FileMode644)
            .WithResourceMapping(Encoding.ASCII.GetBytes(key), FilePath.Of("/certs/private.key"), fileMode: Unix.FileMode644)
            .WithCommand("server", "/data", "--address", ":" + _port.ToString(System.Globalization.CultureInfo.InvariantCulture), "--certs-dir", "/certs")
            .WithCreateParameterModifier(parameters => parameters.HostConfig!.NetworkMode = "container:" + sqlId)
            .Build();
        await _minio.StartAsync(Token);
        await CreateBucketsAsync();

        await ExecuteAsync($"CREATE DATABASE [{Database}]; ALTER DATABASE [{Database}] SET RECOVERY FULL;");
        await ExecuteAsync("CREATE TABLE dbo.Items (Id int NOT NULL PRIMARY KEY, Name nvarchar(40) NOT NULL); INSERT dbo.Items VALUES (1, N'one'), (2, N'two');", Database);

        var secrets = new MemorySecrets();
        secrets.SetBytes(AdminSecret, Encoding.UTF8.GetBytes(_password));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new AppPaths(Path.Combine(_root, "home")));
        services.AddSingleton<ISecretStore>(secrets);
        services.AddSingleton<IBackupNotifier, SilentNotifier>();
        services.AddLaganorCore();
        services.AddLaganorPlatform();
        services.AddLaganorPersistence();
        services.AddLaganorSqlServerEngine();
        services.AddLaganorS3Storage();
        _provider = services.BuildServiceProvider();
        await Services.GetRequiredService<IDatabaseInitializer>().InitializeAsync(Token);
        Services.GetRequiredService<IKeyring>().CreateFirstKey();
        var targets = Services.GetRequiredService<IStorageTargetRepository>();
        foreach (var (id, bucket, locked) in new[] { (TargetId, Bucket, false), (LockedTargetId, Bucket + "-locked", true) })
        {
            var settings = new JsonObject
            {
                [S3Settings.EndpointSetting] = Endpoint.ToString(),
                [S3Settings.BucketSetting] = bucket,
                [S3Settings.PrefixSetting] = "laganor",
                [S3Settings.AccessKeyIdSetting] = AccessKeyId,
                [S3Settings.ForcePathStyleSetting] = true,
                [S3Settings.VerifyTlsSetting] = false,
            };
            if (locked)
            {
                settings[S3Settings.ObjectLockModeSetting] = "governance";
                settings[S3Settings.ObjectLockDaysSetting] = 1;
            }

            await targets.CreateAsync(new StorageTarget { Id = id, Name = id, Kind = S3StorageProvider.ProviderKind, Settings = settings }, cancellationToken: Token);
            await targets.SetSecretAsync(id, S3Settings.SecretAccessKeySecret, Encoding.UTF8.GetBytes(_secretKey), cancellationToken: Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_provider is not null)
        {
            await _provider.DisposeAsync();
        }

        if (_minio is not null)
        {
            await _minio.DisposeAsync();
        }

        if (_sql is not null)
        {
            await _sql.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        SqlConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task SqlServerWritesTheBackupStraightToS3AndItRestoresFromThere()
    {
        var server = Profile();
        server.StorageTargets = [TargetId];
        server.DirectWrite = new DirectWriteSettings { TargetId = TargetId, AcknowledgedBy = "admin", AcknowledgedUtc = DateTimeOffset.UtcNow };

        var report = await Services.GetRequiredService<IBackupOrchestrator>().RunAsync(server, cancellationToken: Token);

        Assert.False(report.AnyFailed, report.FailureDetail ?? string.Join("; ", report.Results.Select(r => r.ErrorDetail)));
        var result = Assert.Single(report.Results);
        var copy = Assert.Single(result.Copies);
        Assert.Equal(TargetId, copy.TargetId);
        Assert.EndsWith(".bak", copy.DataObjectKey, StringComparison.Ordinal);
        var artifact = (await Services.GetRequiredService<IBackupCatalog>().ListAsync(new CatalogQuery(), Token)).Single().Artifact;
        Assert.False(artifact.Encrypted);
        Assert.Null(artifact.KeyId);
        using (var admin = AdminClient())
        {
            var data = await admin.GetObjectMetadataAsync(Bucket, "laganor/" + copy.DataObjectKey, Token);
            Assert.Equal(artifact.PlaintextSize, data.ContentLength);
            await admin.GetObjectMetadataAsync(Bucket, "laganor/" + copy.ManifestKey, Token);
        }

        Assert.Equal(0, (int)(await ScalarAsync("SELECT COUNT(*) FROM sys.credentials WHERE name LIKE N's3:%';"))!);
        Assert.Empty(Directory.GetFiles(server.StagingDirectory!, "*", SearchOption.AllDirectories));

        const string restoredName = Database + "_FromS3";
        try
        {
            var restored = await Services.GetRequiredService<IRestoreService>().RestoreAsync(
                new Laganor.Core.Restore.RestoreRequest { SourceServer = server, ArtifactId = result.ArtifactId!, RestoreTarget = server, NewDatabaseName = restoredName },
                cancellationToken: Token);

            Assert.Equal(TargetId, restored.UsedTargetId);
            Assert.Equal("two", await ScalarAsync("SELECT Name FROM dbo.Items WHERE Id = 2;", restoredName));
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await ExecuteAsync($"IF DB_ID(N'{restoredName}') IS NOT NULL BEGIN ALTER DATABASE [{restoredName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{restoredName}]; END;");
        }
    }

    [Fact]
    public async Task AChainWrittenStraightToS3IsRestoredFromThereWithoutDownloadingAnything()
    {
        var server = Profile();
        server.Id = "direct-chain";
        server.StorageTargets = [TargetId];
        server.DirectWrite = new DirectWriteSettings { TargetId = TargetId, AcknowledgedBy = "admin", AcknowledgedUtc = DateTimeOffset.UtcNow };
        var full = new BackupJob { Id = "full", Name = "Full", Kind = BackupKind.Full, Rules = new JobRules { CopyOnly = false } };
        var differential = new BackupJob { Id = "diff", Name = "Differential", Kind = BackupKind.Differential };
        var log = new BackupJob { Id = "log", Name = "Log", Kind = BackupKind.Log };
        server.Jobs = [full, differential, log];
        var orchestrator = Services.GetRequiredService<IBackupOrchestrator>();

        foreach (var (job, row) in new[] { (full, 10), (differential, 11), (log, 12) })
        {
            await ExecuteAsync($"INSERT dbo.Items VALUES ({row}, N'row {row}');", Database);
            var report = await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = job }, cancellationToken: Token);
            Assert.False(report.AnyFailed, report.FailureDetail ?? string.Join("; ", report.Results.Select(r => r.ErrorDetail)));
        }

        var entries = await Services.GetRequiredService<IBackupCatalog>().ListAsync(new CatalogQuery { SourceId = server.Id, Unit = Database }, Token);
        var engine = Services.GetRequiredService<IDatabaseEngineRegistry>().Resolve(server);
        var plan = ChainPlanner.Plan(ChainEntry.Group(entries), engine.Chain)!;
        Assert.Equal([BackupKind.Full, BackupKind.Differential, BackupKind.Log], plan.Steps.Select(s => s.Kind));

        const string restoredName = Database + "_Chain";
        try
        {
            var result = await Services.GetRequiredService<IChainRestoreRunner>().RunAsync(
                new RestoreRunRequest { Target = server, Plan = plan, Database = restoredName, WorkFolder = "url-" + _runId, Check = true },
                cancellationToken: Token);

            Assert.Equal(RestoreTargetCondition.Created, result.Condition);
            Assert.Equal(0, result.DownloadBytes);
            Assert.True(result.CheckResult?.Passed);
            Assert.Equal(3, result.Attempts.Count(a => a.TargetId == TargetId && a.Succeeded));
            Assert.Equal("row 12", await ScalarAsync("SELECT Name FROM dbo.Items WHERE Id = 12;", restoredName));
            Assert.Equal(0, (int)(await ScalarAsync("SELECT COUNT(*) FROM sys.credentials WHERE name LIKE N's3:%';"))!);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await ExecuteAsync($"IF DB_ID(N'{restoredName}') IS NOT NULL BEGIN ALTER DATABASE [{restoredName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{restoredName}]; END;");
        }
    }

    [Fact]
    public async Task ALogWrittenStraightToS3IsFinishedByTheNextRunWhenTheServiceDiedBeforeItsManifest()
    {
        const string Waiting = "LaganorDirectWaiting";
        var server = Profile();
        server.Id = "direct-died";
        server.Databases = new DatabaseSelectionOptions { Mode = DatabaseSelectionMode.ExplicitList, Include = [Waiting] };
        server.StorageTargets = [TargetId];
        server.DirectWrite = new DirectWriteSettings { TargetId = TargetId, AcknowledgedBy = "admin", AcknowledgedUtc = DateTimeOffset.UtcNow };
        var full = new BackupJob { Id = "full", Name = "Full", Kind = BackupKind.Full, Rules = new JobRules { CopyOnly = false } };
        var log = new BackupJob { Id = "log", Name = "Log", Kind = BackupKind.Log };
        server.Jobs = [full, log];
        await ExecuteAsync($"CREATE DATABASE [{Waiting}]; ALTER DATABASE [{Waiting}] SET RECOVERY FULL;");
        var orchestrator = Services.GetRequiredService<IBackupOrchestrator>();
        var first = Assert.Single((await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = full }, cancellationToken: Token)).Results);
        Assert.Equal(BackupStatus.Success, first.Status);

        var started = DateTimeOffset.UtcNow;
        var artifactId = ArtifactKeys.NewArtifactId(started);
        var fileName = BackupFileName.Create(Waiting, started, SqlServerEngine.LogBackupExtension, artifactId);
        var key = ArtifactKeys.DataKey(ArtifactKeys.Folder(server.EffectiveStoragePrefix, Waiting, artifactId), fileName, encrypted: false);
        var target = (await Services.GetRequiredService<IStorageTargetStore>().GetAsync(TargetId, Token))!;
        var staging = new StagingPathMap(server.StagingDirectory!, server.ServerStagingDirectory);
        await Services.GetRequiredService<IDatabaseEngineRegistry>().Resolve(server).Backup.BackupAsync(
            new BackupRequest
            {
                Server = server,
                Database = Waiting,
                Method = new BackupMethod(BackupKind.Log, BackupUnit.Database, SqlServerEngine.LogBackupExtension),
                Staging = staging,
                FileName = fileName,
                Direct = new DirectWriteTarget(Services.GetRequiredService<IStorageProviderRegistry>().DescribeForServerWrite(target)!, key),
            },
            cancellationToken: Token);
        await PendingLogs.SaveAsync(
            staging.AgentDirectory,
            new PendingLog { ArtifactId = artifactId, SourceId = server.Id, EngineId = server.Engine, Unit = Waiting, FileName = fileName, JobId = log.Id, ParentArtifactId = first.ArtifactId, StartedUtc = started, TargetId = TargetId, StoredKey = key });

        var next = Assert.Single((await orchestrator.RunAsync(new BackupRunRequest { Server = server, Job = log }, cancellationToken: Token)).Results);

        Assert.Equal((BackupStatus.Success, ArtifactNames.LogBackup, (string?)null), (next.Status, next.BackupKind, next.ChainCode));
        var entries = await Services.GetRequiredService<IBackupCatalog>().ListAsync(new CatalogQuery { SourceId = server.Id, Unit = Waiting, States = [CopyState.Committed] }, Token);
        var plan = ChainPlanner.Plan(ChainEntry.Group(entries), Services.GetRequiredService<IDatabaseEngineRegistry>().Resolve(server).Chain)!;
        Assert.Equal([first.ArtifactId, artifactId, next.ArtifactId], plan.Steps.Select(s => s.Artifact.ArtifactId));
        Assert.Empty(PendingLogs.Read(staging.AgentDirectory));
        Assert.Equal(0, (int)(await ScalarAsync("SELECT COUNT(*) FROM sys.credentials WHERE name LIKE N's3:%';"))!);
    }

    [Fact]
    public async Task WithoutDirectWritingTheSameBackupIsDownloadedAsBefore()
    {
        var server = Profile();
        server.Id = "direct-then-off";
        server.StorageTargets = [TargetId];
        server.DirectWrite = new DirectWriteSettings { TargetId = TargetId, AcknowledgedBy = "admin", AcknowledgedUtc = DateTimeOffset.UtcNow };
        var report = await Services.GetRequiredService<IBackupOrchestrator>().RunAsync(server, cancellationToken: Token);
        Assert.False(report.AnyFailed, report.FailureDetail ?? string.Join("; ", report.Results.Select(r => r.ErrorDetail)));
        server.DirectWrite = null;
        var entries = await Services.GetRequiredService<IBackupCatalog>().ListAsync(new CatalogQuery { SourceId = server.Id, Unit = Database }, Token);
        var plan = ChainPlanner.Plan(ChainEntry.Group(entries), Services.GetRequiredService<IDatabaseEngineRegistry>().Resolve(server).Chain)!;

        const string restoredName = Database + "_Downloaded";
        try
        {
            var result = await Services.GetRequiredService<IChainRestoreRunner>().RunAsync(
                new RestoreRunRequest { Target = server, Plan = plan, Database = restoredName, WorkFolder = "disk-" + _runId },
                cancellationToken: Token);

            Assert.Equal(RestoreTargetCondition.Created, result.Condition);
            Assert.True(result.DownloadBytes > 0);
            Assert.True(result.StagingRemoved);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await ExecuteAsync($"IF DB_ID(N'{restoredName}') IS NOT NULL BEGIN ALTER DATABASE [{restoredName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{restoredName}]; END;");
        }
    }

    [Fact]
    public async Task ATargetWithObjectLockCannotTakeDirectWritesAndTheRunSaysWhy()
    {
        var server = Profile();
        server.StorageTargets = [LockedTargetId];
        server.DirectWrite = new DirectWriteSettings { TargetId = LockedTargetId, AcknowledgedBy = "admin", AcknowledgedUtc = DateTimeOffset.UtcNow };

        var report = await Services.GetRequiredService<IBackupOrchestrator>().RunAsync(server, cancellationToken: Token);

        Assert.Equal(BackupRunFailure.DirectWriteUnavailable, report.Failure);
        Assert.Empty(report.Results);
    }

    private ServerProfile Profile()
    {
        var profile = new ServerProfile
        {
            Id = "direct",
            Name = "direct",
            StagingDirectory = Path.Combine(_root, "staging"),
            ServerStagingDirectory = SqlServerFixture.SqlServerStagingDirectory,
            Connection = new ConnectionOptions
            {
                Host = _sql!.Hostname,
                Port = _sql.GetMappedPublicPort(SqlServerFixture.SqlServerPort),
                UserName = "sa",
                PasswordSecretName = AdminSecret,
                ConnectTimeoutSeconds = 30,
            },
            Databases = new DatabaseSelectionOptions { Mode = DatabaseSelectionMode.ExplicitList, Include = [Database] },
        };
        new SqlServerSettings { IntegratedSecurity = false, TrustServerCertificate = true }.ApplyTo(profile);
        return profile;
    }

    private string ConnectionString(string database)
        => new SqlConnectionStringBuilder(_sql!.GetConnectionString()) { InitialCatalog = database, TrustServerCertificate = true }.ConnectionString;

    private async Task ExecuteAsync(string sql, string database = "master")
    {
        await using var connection = new SqlConnection(ConnectionString(database));
        await connection.OpenAsync(Token);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync(Token);
    }

    private async Task<object?> ScalarAsync(string sql, string database = "master")
    {
        await using var connection = new SqlConnection(ConnectionString(database));
        await connection.OpenAsync(Token);
        await using var command = new SqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Token);
    }

    private async Task CreateBucketsAsync()
    {
        using var admin = AdminClient();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await admin.PutBucketAsync(new PutBucketRequest { BucketName = Bucket }, Token);
                await admin.PutBucketAsync(new PutBucketRequest { BucketName = Bucket + "-locked", ObjectLockEnabledForBucket = true }, Token);
                return;
            }
            catch (Exception ex) when (attempt < 60 && ex is AmazonServiceException or HttpRequestException or IOException)
            {
                await Task.Delay(500, Token);
            }
        }
    }

    private AmazonS3Client AdminClient()
        => new(
            new BasicAWSCredentials(AccessKeyId, _secretKey),
            new AmazonS3Config
            {
                ServiceURL = Endpoint.GetLeftPart(UriPartial.Authority),
                ForcePathStyle = true,
                AuthenticationRegion = S3Settings.DefaultRegion,
                HttpClientFactory = new PinnedClientFactory(_thumbprint),
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            });

    private (string Certificate, string Key) CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.KeyCertSign, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        _thumbprint = certificate.Thumbprint;
        return (certificate.ExportCertificatePem() + "\n", rsa.ExportPkcs8PrivateKeyPem() + "\n");
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class PinnedClientFactory(string thumbprint) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig)
            => new(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, certificate, _, _) => string.Equals(certificate?.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase),
            });
    }

    private sealed class SilentNotifier : IBackupNotifier
    {
        public Task NotifyAsync(BackupRunReport report, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class MemorySecrets : ISecretStore
    {
        private readonly ConcurrentDictionary<string, byte[]> _values = new(StringComparer.Ordinal);

        public byte[]? GetBytes(string name) => _values.TryGetValue(name, out var value) ? [.. value] : null;

        public void SetBytes(string name, byte[] value) => _values[name] = [.. value];

        public string? GetString(string name) => GetBytes(name) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;

        public void SetString(string name, string value) => SetBytes(name, Encoding.UTF8.GetBytes(value));

        public bool Exists(string name) => _values.ContainsKey(name);

        public void Delete(string name) => _values.TryRemove(name, out _);

        public void Update(string name, SecretTransform transform)
        {
            lock (_values)
            {
                var result = transform(GetBytes(name));
                if (result is null)
                {
                    _values.TryRemove(name, out _);
                }
                else
                {
                    _values[name] = [.. result];
                }
            }
        }

        public void Move(string sourceName, string targetName)
        {
            if (GetBytes(sourceName) is { } value)
            {
                SetBytes(targetName, value);
                Delete(sourceName);
            }
        }

        public IReadOnlyList<string> Names() => [.. _values.Keys];
    }
}
