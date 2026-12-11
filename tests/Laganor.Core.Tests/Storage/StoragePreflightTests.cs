using Laganor.Core.Configuration;
using Laganor.Core.Preflight;
using Laganor.Core.Storage;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Core.Tests.Storage;

public sealed class StoragePreflightTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static StorageTarget Target() => new() { Id = "t", Name = "t", Kind = "probe" };

    private static Task<PreflightReport> RunAsync(IStorageProvider provider, StoragePreflightOptions? options = null, List<PreflightCheck>? seen = null)
        => StoragePreflight.RunAsync(provider, Target(), new NoSecrets(), TimeProvider.System, options, seen is null ? null : new Collect(seen), Token);

    [Fact]
    public async Task AHealthyTargetPassesTheCommonChecksAndReportsEachCheckAsItRuns()
    {
        var seen = new List<PreflightCheck>();
        var report = await RunAsync(new Provider(new StorageProbeResult { Reachable = true, CanWrite = true, CanRead = true, CanDelete = true, ProbeBytes = 1024 * 1024, FreeBytes = 10_000 }), seen: seen);

        Assert.Equal(
            [StorageCheckKinds.Endpoint, StorageCheckKinds.SignIn, StorageCheckKinds.WriteReadDelete, StorageCheckKinds.FreeSpace, StorageCheckKinds.Protection],
            report.Checks.Select(c => c.Kind));
        Assert.All(report.Checks, c => Assert.Equal(CheckStatus.Ok, c.Status));
        Assert.Equal("1048576", report.Checks[2].Arguments![StorageCheckArguments.Bytes]);
        Assert.Equal(report.Checks.Count, seen.Count);
    }

    [Fact]
    public async Task AnUnreachableServiceSkipsTheRest()
    {
        var report = await RunAsync(new Provider(StorageProbeResult.Failed(StorageErrorCodes.Unavailable, "refused")));
        Assert.Equal(CheckStatus.Error, report.Checks[0].Status);
        Assert.Equal(StorageFindings.EndpointUnreachable, report.Checks[0].Finding);
        Assert.Equal(StorageErrorCodes.Unavailable, report.Checks[0].Arguments![StorageCheckArguments.Code]);
        Assert.All(report.Checks.Skip(1), c => Assert.Equal(CheckStatus.Skipped, c.Status));
    }

    [Fact]
    public async Task RefusedCredentialsAreASignInFailure()
    {
        var report = await RunAsync(new Provider(StorageProbeResult.Failed(StorageErrorCodes.AccessDenied, "denied", reachable: true)));
        Assert.Contains(report.Checks, c => c.Kind == StorageCheckKinds.SignIn && c.Status == CheckStatus.Error && c.Finding == StorageFindings.SignInFailed);
        Assert.True(StoragePreflight.IsSignInFailure("sftp.host-key-mismatch"));
        Assert.True(StoragePreflight.IsSignInFailure("sftp.authentication-failed"));
        Assert.False(StoragePreflight.IsSignInFailure("s3.bucket-not-found"));
    }

    [Fact]
    public async Task AMissingSecretFailsBeforeAnyRequest()
    {
        var report = await RunAsync(new Provider(null, new StorageException(StorageErrorKind.Authentication, StorageErrorCodes.SecretMissing, "no secret")));
        var check = Assert.Single(report.Checks);
        Assert.Equal(StorageCheckKinds.SignIn, check.Kind);
        Assert.Equal(StorageErrorCodes.SecretMissing, check.Arguments![StorageCheckArguments.Code]);
    }

    [Fact]
    public async Task LittleFreeSpaceForTheLargestBackupIsAWarning()
    {
        var report = await RunAsync(
            new Provider(new StorageProbeResult { Reachable = true, CanWrite = true, CanRead = true, CanDelete = true, FreeBytes = 1000 }),
            new StoragePreflightOptions { LargestBackupBytes = 800 });
        var free = Assert.Single(report.Checks, c => c.Kind == StorageCheckKinds.FreeSpace);
        Assert.Equal(CheckStatus.Warning, free.Status);
        Assert.Equal("800", free.Arguments![StorageCheckArguments.LargestBytes]);
    }

    [Fact]
    public void TheClockCheckFailsAboveTheLimit()
    {
        var report = new PreflightReportBuilder();
        StoragePreflight.AddClock(report, TimeSpan.FromSeconds(-0.4), TimeSpan.FromMinutes(15));
        StoragePreflight.AddClock(report, TimeSpan.FromMinutes(16), TimeSpan.FromMinutes(15));
        StoragePreflight.AddClock(report, null, TimeSpan.FromMinutes(15));
        Assert.Equal([CheckStatus.Ok, CheckStatus.Error], report.Checks.Select(c => c.Status));
        Assert.Equal("0.4", report.Checks[0].Arguments![StorageCheckArguments.SkewSeconds]);
    }

    [Fact]
    public void BroadPermissionsAreAWarningWithTheirReasons()
    {
        var report = new PreflightReportBuilder();
        StoragePreflight.AddPermissions(report, "s3", ["s3.reason-list-buckets", "s3.reason-bucket-acl"]);
        StoragePreflight.AddPermissions(report, "s3", []);
        Assert.Equal(CheckStatus.Warning, report.Checks[0].Status);
        Assert.Equal("s3.permissions-broad", report.Checks[0].Finding);
        Assert.Equal("s3.reason-list-buckets, s3.reason-bucket-acl", report.Checks[0].Arguments![StorageCheckArguments.Reasons]);
        Assert.Equal(StorageFindings.PermissionsOk, report.Checks[1].Finding);
    }

    [Fact]
    public void TheDefaultDescriptionIsBuiltFromSettingsAndSecrets()
    {
        var description = ((IStorageProvider)new Provider(null)).Description;
        Assert.Contains(description.Fields, f => f.Name == "root" && f.Kind == StorageFieldKind.Path && f.Required);
        Assert.Contains(description.Fields, f => f.Name == "token" && f.IsSecret);
        Assert.True(new StorageField("x", StorageFieldKind.Text) { VisibleWhen = "mode=a|b" }.IsVisible(_ => "b"));
        Assert.False(new StorageField("x", StorageFieldKind.Text) { VisibleWhen = "mode=a|b" }.IsVisible(_ => "c"));
    }

    private sealed class Provider(StorageProbeResult? probe, StorageException? createFailure = null) : IStorageProvider
    {
        public string Kind => "probe";

        public StorageCapabilities Capabilities => StorageCapabilities.Minimal;

        public IReadOnlyList<string> SecretNames => ["token"];

        public IReadOnlyList<SettingDescriptor> Settings => [new("root", SettingType.Path) { Required = true }];

        public IReadOnlyList<StorageDiagnostic> Validate(StorageTarget target) => [];

        public IBackupStorage Create(StorageTarget target, IStorageSecretSource secrets)
        {
            if (createFailure is not null)
            {
                throw createFailure;
            }

            return new ProbeStorage(probe!);
        }
    }

    private sealed class ProbeStorage(StorageProbeResult probe) : IBackupStorage
    {
        private readonly InMemoryBackupStorage _inner = new();

        public StorageCapabilities Capabilities => _inner.Capabilities;

        public Task<StoredObject> PutAsync(string key, Stream content, StoragePutOptions? options = null, CancellationToken cancellationToken = default)
            => _inner.PutAsync(key, content, options, cancellationToken);

        public Task<Stream> OpenReadAsync(string key, long offset = 0, CancellationToken cancellationToken = default) => _inner.OpenReadAsync(key, offset, cancellationToken);

        public Task<StoredObject?> StatAsync(string key, CancellationToken cancellationToken = default) => _inner.StatAsync(key, cancellationToken);

        public IAsyncEnumerable<StoredObject> ListAsync(string prefix, CancellationToken cancellationToken = default) => _inner.ListAsync(prefix, cancellationToken);

        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => _inner.DeleteAsync(key, cancellationToken);

        public Task<StorageProbeResult> ProbeAsync(CancellationToken cancellationToken = default) => Task.FromResult(probe);

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class NoSecrets : IStorageSecretSource
    {
        public byte[]? GetBytes(string name) => null;

        public string? GetString(string name) => null;
    }

    private sealed class Collect(List<PreflightCheck> seen) : IProgress<PreflightCheck>
    {
        public void Report(PreflightCheck value) => seen.Add(value);
    }
}
