using System.Text;
using System.Text.Json.Nodes;
using Amazon.Runtime;
using Laganor.Core.Diagnostics;
using Laganor.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Laganor.Storage.S3.Tests;

public sealed class S3StorageProviderTests
{
    private readonly S3StorageProvider _provider = new(TimeProvider.System);

    [Fact]
    public void TheProviderDeclaresItsKindSecretsAndCapabilities()
    {
        Assert.Equal("s3", _provider.Kind);
        Assert.Equal(["secret-access-key", "session-token"], _provider.SecretNames);
        Assert.True(StorageProviderRegistry.IsValidKind(_provider.Kind));
        Assert.All(_provider.SecretNames, name => Assert.True(StorageSecretNames.IsValidSecretKey(name)));
        Assert.True(_provider.Capabilities.AtomicPublish);
        Assert.False(_provider.Capabilities.ReportsChecksum);
        Assert.Equal(S3PartPlan.MaxObjectSize, _provider.Capabilities.MaxObjectSizeBytes);
    }

    [Fact]
    public void ValidationReturnsErrorsAndWarningsWithTheirSeverityInTheProviderNamespace()
    {
        var json = S3SettingsTests.Minimal();
        json[S3Settings.VerifyTlsSetting] = false;
        json["unknown"] = 1;

        var diagnostics = _provider.Validate(S3SettingsTests.Target(json));

        Assert.Equal(
            [
                new StorageDiagnostic(S3Codes.UnknownSetting, "settings.unknown"),
                new StorageDiagnostic(S3Codes.TlsVerificationDisabled, "settings.verifyTls", DiagnosticSeverity.Warning),
            ],
            diagnostics);
        Assert.All(diagnostics, d => Assert.True(StorageDiagnostics.IsProviderCode("s3", d.Code)));
    }

    [Fact]
    public void CreatingWithoutTheSecretAccessKeyFailsAsAuthentication()
    {
        var ex = Assert.Throws<StorageException>(() => _provider.Create(S3SettingsTests.Target(S3SettingsTests.Minimal()), new Secrets()));

        Assert.Equal(StorageErrorKind.Authentication, ex.Kind);
        Assert.Equal(StorageErrorCodes.SecretMissing, ex.Code);
    }

    [Fact]
    public void CreatingWithInvalidSettingsFailsWithTheFirstCode()
    {
        var json = S3SettingsTests.Minimal();
        json.Remove(S3Settings.BucketSetting);

        var ex = Assert.Throws<StorageException>(() => _provider.Create(S3SettingsTests.Target(json), new Secrets()));

        Assert.Equal(S3Codes.BucketRequired, ex.Code);
    }

    [Fact]
    public async Task AmbientCredentialsNeedNoSecretAndTheSessionTokenIsOptional()
    {
        var ambient = S3SettingsTests.Minimal();
        ambient.Remove(S3Settings.AccessKeyIdSetting);
        ambient[S3Settings.AuthenticationSetting] = "ambient";
        var secrets = new Secrets { [S3Settings.SecretAccessKeySecret] = "secret", [S3Settings.SessionTokenSecret] = "token" };

        var fromAmbient = _provider.Create(S3SettingsTests.Target(ambient), new Secrets());
        var withToken = _provider.Create(S3SettingsTests.Target(S3SettingsTests.Minimal()), secrets);

        await using (fromAmbient)
        await using (withToken)
        {
            Assert.IsType<S3BackupStorage>(fromAmbient);
            Assert.Equal("laganor-backups", ((S3BackupStorage)withToken).Options.Bucket);
        }
    }

    [Fact]
    public async Task DisablingTlsVerificationIsLoggedAsAWarningWithoutSecrets()
    {
        var json = S3SettingsTests.Minimal();
        json[S3Settings.VerifyTlsSetting] = false;
        using var logs = new ListLoggerProvider();
        var provider = new S3StorageProvider(TimeProvider.System, logs);

        var storage = provider.Create(S3SettingsTests.Target(json), new Secrets { [S3Settings.SecretAccessKeySecret] = S3ErrorsTests.SecretKey });
        await storage.DisposeAsync();

        var line = Assert.Single(logs.Lines, l => l.Contains(S3Codes.TlsVerificationDisabled, StringComparison.Ordinal));
        Assert.StartsWith("Warning", line, StringComparison.Ordinal);
        Assert.DoesNotContain(logs.Lines, l => l.Contains(S3ErrorsTests.SecretKey, StringComparison.Ordinal));
    }

    [Fact]
    public void TheClientConfigurationFollowsTheSettings()
    {
        var json = new JsonObject
        {
            [S3Settings.EndpointSetting] = "http:" + "/" + "/minio.lan:9000/",
            [S3Settings.RegionSetting] = "garage",
            [S3Settings.BucketSetting] = "backups",
            [S3Settings.AccessKeyIdSetting] = "id",
            [S3Settings.RequestTimeoutSecondsSetting] = 90,
        };
        var settings = S3Settings.Read(S3SettingsTests.Target(json)).Settings!;

        var config = S3StorageProvider.CreateConfig(settings, null);
        var aws = S3StorageProvider.CreateConfig(S3Settings.Read(S3SettingsTests.Target(S3SettingsTests.Minimal())).Settings!, null);

        Assert.True(config.ForcePathStyle);
        Assert.Equal("garage", config.AuthenticationRegion);
        Assert.StartsWith("http:" + "/" + "/minio.lan:9000", config.ServiceURL, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromSeconds(90), config.Timeout);
        Assert.Equal(RequestChecksumCalculation.WHEN_REQUIRED, config.RequestChecksumCalculation);
        Assert.Equal(ResponseChecksumValidation.WHEN_REQUIRED, config.ResponseChecksumValidation);
        Assert.Equal("eu-central-1", aws.RegionEndpoint.SystemName);
        Assert.False(aws.ForcePathStyle);
    }

    [Fact]
    public void RegistrationAddsTheProviderToTheRegistry()
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddLaganorS3Storage();
        using var provider = services.BuildServiceProvider();

        var registered = provider.GetServices<IStorageProvider>();

        Assert.Contains(registered, p => p is S3StorageProvider);
    }

    [Fact]
    public void OnlyAnHttpsAccessKeyTargetWithoutObjectLockCanBeWrittenByTheDatabaseServer()
    {
        ObjectStoreLocation? Describe(Action<System.Text.Json.Nodes.JsonObject> change, string secret = "secret")
        {
            var json = S3SettingsTests.Minimal();
            json[S3Settings.AccessKeyIdSetting] = "AKIA";
            json[S3Settings.EndpointSetting] = "https:" + new string('/', 2) + "minio.lan:9000";
            json[S3Settings.PrefixSetting] = "backups";
            change(json);
            return _provider.DescribeForServerWrite(S3SettingsTests.Target(json), new Secrets { [S3Settings.SecretAccessKeySecret] = secret });
        }

        var location = Describe(_ => { });
        Assert.NotNull(location);
        Assert.Equal(("minio.lan", 9000, "backups/x/y.bak"), (location.Endpoint.Host, location.Endpoint.Port, location.ObjectPath("x/y.bak")));
        Assert.Equal("minio.lan:9000/" + location.Bucket, location.ToString());
        Assert.DoesNotContain("secret", location.ToString(), StringComparison.Ordinal);
        Assert.Null(Describe(j => j[S3Settings.EndpointSetting] = "http:" + new string('/', 2) + "minio.lan:9000"));
        Assert.Null(Describe(j => j[S3Settings.AuthenticationSetting] = "ambient"));
        Assert.Null(Describe(j => { j[S3Settings.ObjectLockModeSetting] = "governance"; j[S3Settings.ObjectLockDaysSetting] = 1; }));
        Assert.Null(Describe(_ => { }, secret: "has:colon"));
        Assert.Null(Describe(_ => { }, secret: ""));
        Assert.Equal("s3.eu-central-1.amazonaws.com", Describe(j => j.Remove(S3Settings.EndpointSetting))!.Endpoint.Host);
    }

    internal sealed class Secrets : Dictionary<string, string>, IStorageSecretSource
    {
        public Secrets()
            : base(StringComparer.Ordinal)
        {
        }

        public byte[]? GetBytes(string name) => TryGetValue(name, out var value) ? Encoding.UTF8.GetBytes(value) : null;

        public string? GetString(string name) => TryGetValue(name, out var value) ? value : null;
    }
}

internal sealed class ListLoggerProvider : ILoggerFactory
{
    private readonly List<string> _lines = [];

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (_lines)
            {
                return [.. _lines];
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => new ListLogger(this);

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }

    private void Add(string line)
    {
        lock (_lines)
        {
            _lines.Add(line);
        }
    }

    private sealed class ListLogger(ListLoggerProvider owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => owner.Add($"{logLevel} {formatter(state, exception)} {exception}");
    }
}
