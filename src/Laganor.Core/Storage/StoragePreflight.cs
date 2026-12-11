using System.Globalization;
using Laganor.Core.Diagnostics;
using Laganor.Core.Preflight;

namespace Laganor.Core.Storage;

public enum StorageVersioning
{
    Unknown,
    Off,
    On,
    Suspended,
}

public sealed record StorageProtectionFacts
{
    public static StorageProtectionFacts NotSupported { get; } = new();

    public bool Supported { get; init; }

    public bool Reachable { get; init; }

    public StorageVersioning Versioning { get; init; }

    public bool? LockEnabled { get; init; }

    public string? DefaultRetentionMode { get; init; }

    public int? DefaultRetentionDays { get; init; }

    public bool? ContainerPolicy { get; init; }

    public bool? LegalHold { get; init; }

    public string? ErrorCode { get; init; }
}

public sealed record StorageInspectionContext(StorageTarget Target, StorageProbeResult Probe)
{
    public long? LargestBackupBytes { get; init; }

    public TimeProvider Time { get; init; } = TimeProvider.System;
}

public interface IStorageInspector
{
    Task<StorageProtectionFacts> ReadProtectionAsync(CancellationToken cancellationToken = default);

    Task InspectAsync(StorageInspectionContext context, PreflightReportBuilder report, CancellationToken cancellationToken = default);
}

public static class StorageCheckKinds
{
    public const string Endpoint = "storage.endpoint";
    public const string SignIn = "storage.sign-in";
    public const string WriteReadDelete = "storage.write-read-delete";
    public const string FreeSpace = "storage.free-space";
    public const string LargeUploads = "storage.large-uploads";
    public const string Protection = "storage.protection";
    public const string LockTest = "storage.lock-test";
    public const string Clock = "storage.clock";
    public const string Permissions = "storage.permissions";
    public const string HostKey = "storage.host-key";
    public const string ExistingCopies = "storage.existing-copies";
}

public static class StorageFindings
{
    public const string EndpointReachable = "storage.endpoint-reachable";
    public const string ExistingCopiesFound = "storage.existing-copies-found";
    public const string ExistingCopiesPartial = "storage.existing-copies-partial";
    public const string ExistingCopiesMissing = "storage.existing-copies-missing";
    public const string EndpointUnreachable = "storage.endpoint-unreachable";
    public const string SignedIn = "storage.signed-in";
    public const string SignInFailed = "storage.sign-in-failed";
    public const string SignInSkipped = "storage.sign-in-skipped";
    public const string RoundTripOk = "storage.round-trip-ok";
    public const string RoundTripFailed = "storage.round-trip-failed";
    public const string RoundTripSkipped = "storage.round-trip-skipped";
    public const string FreeSpaceOk = "storage.free-space-ok";
    public const string FreeSpaceLow = "storage.free-space-low";
    public const string ClockOk = "storage.clock-ok";
    public const string ClockSkewed = "storage.clock-skewed";
    public const string PermissionsOk = "storage.permissions-ok";
    public const string PermissionsBroad = "storage.permissions-broad";
    public const string ProtectionOff = "storage.protection-off";
    public const string ProtectionNotSupported = "storage.protection-not-supported";
    public const string LockHolds = "storage.lock-holds";
    public const string LockNotHeld = "storage.lock-not-held";
    public const string LockNotEnabled = "storage.lock-not-enabled";
    public const string LargeUploadsOk = "storage.large-uploads-ok";
    public const string LargeUploadsFits = "storage.large-uploads-fits";
    public const string LargeUploadsFailed = "storage.large-uploads-failed";
    public const string LargeUploadsTooLarge = "storage.large-uploads-too-large";
    public const string HostKeyPinned = "storage.host-key-pinned";
    public const string ChecksSkipped = "storage.checks-skipped";
}

public static class StorageCheckArguments
{
    public const string Bytes = "probeBytes";
    public const string ElapsedMilliseconds = "elapsedMilliseconds";
    public const string FreeBytes = "freeBytes";
    public const string LargestBytes = "largestBytes";
    public const string Parts = "parts";
    public const string MaxParts = "maxParts";
    public const string PartBytes = "partBytes";
    public const string SkewSeconds = "skewSeconds";
    public const string LimitMinutes = "limitMinutes";
    public const string Code = "code";
    public const string Reasons = "reasons";
    public const string Fingerprint = "fingerprint";
    public const string Algorithm = "algorithm";
    public const string Identity = "identity";
    public const string Endpoint = "endpoint";
    public const string LockSeconds = "lockSeconds";
    public const string Mode = "mode";
}

public sealed class StoragePreflightOptions
{
    public long? LargestBackupBytes { get; init; }
}

public static class StoragePreflight
{
    private static readonly string[] _signInCodes =
    [
        StorageErrorCodes.AuthenticationFailed, StorageErrorCodes.AccessDenied, StorageErrorCodes.SecretMissing,
    ];

    private static readonly string[] _signInNames =
    [
        "authentication-failed", "credentials-unavailable", "host-key-mismatch", "host-key-not-pinned", "private-key-invalid", "access-denied",
    ];

    public static async Task<PreflightReport> RunAsync(
        IStorageProvider provider,
        StorageTarget target,
        IStorageSecretSource secrets,
        TimeProvider time,
        StoragePreflightOptions? options = null,
        IProgress<PreflightCheck>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(time);
        var report = new PreflightReportBuilder(progress);
        IBackupStorage storage;
        try
        {
            storage = provider.Create(target, secrets);
        }
        catch (StorageException ex)
        {
            report.Add(StorageCheckKinds.SignIn, CheckStatus.Error, StorageFindings.SignInFailed, Code(ex.Code), ex.Message);
            return report.Build(null);
        }

        await using (storage.ConfigureAwait(false))
        {
            var started = time.GetTimestamp();
            StorageProbeResult probe;
            try
            {
                probe = await storage.ProbeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                var failure = StorageException.Classify(ex);
                probe = StorageProbeResult.Failed(failure.Code, failure.Message);
            }

            var elapsed = time.GetElapsedTime(started);
            if (!probe.Reachable)
            {
                report.Add(StorageCheckKinds.Endpoint, CheckStatus.Error, StorageFindings.EndpointUnreachable, Code(probe.ErrorCode), probe.Detail);
                report.Add(StorageCheckKinds.SignIn, CheckStatus.Skipped, StorageFindings.SignInSkipped);
                report.Add(StorageCheckKinds.WriteReadDelete, CheckStatus.Skipped, StorageFindings.RoundTripSkipped);
                return report.Build(null);
            }

            report.Add(StorageCheckKinds.Endpoint, CheckStatus.Ok, StorageFindings.EndpointReachable);
            var signInFailed = !probe.CanWrite && IsSignInFailure(probe.ErrorCode);
            if (signInFailed)
            {
                report.Add(StorageCheckKinds.SignIn, CheckStatus.Error, StorageFindings.SignInFailed, Code(probe.ErrorCode), probe.Detail);
                report.Add(StorageCheckKinds.WriteReadDelete, CheckStatus.Skipped, StorageFindings.RoundTripSkipped);
                return report.Build(null);
            }

            report.Add(StorageCheckKinds.SignIn, CheckStatus.Ok, StorageFindings.SignedIn);
            var roundTrip = probe.CanWrite && probe.CanRead && probe.CanDelete;
            if (roundTrip)
            {
                report.Add(
                    StorageCheckKinds.WriteReadDelete,
                    CheckStatus.Ok,
                    StorageFindings.RoundTripOk,
                    new Dictionary<string, string>
                    {
                        [StorageCheckArguments.Bytes] = Invariant(probe.ProbeBytes),
                        [StorageCheckArguments.ElapsedMilliseconds] = Invariant((long)elapsed.TotalMilliseconds),
                    });
            }
            else
            {
                report.Add(StorageCheckKinds.WriteReadDelete, CheckStatus.Error, StorageFindings.RoundTripFailed, Code(probe.ErrorCode ?? StorageErrorCodes.ProbeFailed), probe.Detail);
            }

            if (probe.FreeBytes is { } free)
            {
                var low = options?.LargestBackupBytes is { } largest && free < largest * 2;
                var arguments = new Dictionary<string, string> { [StorageCheckArguments.FreeBytes] = Invariant(free) };
                if (options?.LargestBackupBytes is { } size)
                {
                    arguments[StorageCheckArguments.LargestBytes] = Invariant(size);
                }

                report.Add(StorageCheckKinds.FreeSpace, low ? CheckStatus.Warning : CheckStatus.Ok, low ? StorageFindings.FreeSpaceLow : StorageFindings.FreeSpaceOk, arguments);
            }

            if (storage is IStorageInspector inspector)
            {
                var context = new StorageInspectionContext(target, probe) { LargestBackupBytes = options?.LargestBackupBytes, Time = time };
                try
                {
                    await inspector.InspectAsync(context, report, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    var failure = StorageException.Classify(ex);
                    report.Add(StorageCheckKinds.Permissions, CheckStatus.Skipped, StorageFindings.ChecksSkipped, Code(failure.Code), failure.Message);
                }
            }
            else
            {
                report.Add(StorageCheckKinds.Protection, CheckStatus.Ok, StorageFindings.ProtectionNotSupported);
            }
        }

        return report.Build(null);
    }

    public static void AddClock(PreflightReportBuilder report, TimeSpan? skew, TimeSpan limit)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (skew is not { } value)
        {
            return;
        }

        var arguments = new Dictionary<string, string>
        {
            [StorageCheckArguments.SkewSeconds] = value.Duration().TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture),
            [StorageCheckArguments.LimitMinutes] = Invariant((long)limit.TotalMinutes),
        };
        var skewed = value.Duration() > limit;
        report.Add(StorageCheckKinds.Clock, skewed ? CheckStatus.Error : CheckStatus.Ok, skewed ? StorageFindings.ClockSkewed : StorageFindings.ClockOk, arguments);
    }

    public static void AddPermissions(PreflightReportBuilder report, string kind, IReadOnlyCollection<string> broadReasons, string? broadFinding = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(broadReasons);
        if (broadReasons.Count == 0)
        {
            report.Add(StorageCheckKinds.Permissions, CheckStatus.Ok, StorageFindings.PermissionsOk);
            return;
        }

        report.Add(
            StorageCheckKinds.Permissions,
            CheckStatus.Warning,
            broadFinding ?? $"{kind}.permissions-broad",
            new Dictionary<string, string> { [StorageCheckArguments.Reasons] = string.Join(PreflightArguments.Separator, broadReasons) });
    }

    public static bool IsSignInFailure(string? code)
        => code is not null
           && (_signInCodes.Contains(code, StringComparer.Ordinal)
               || (DiagnosticCode.IsValid(code) && _signInNames.Contains(code[(code.IndexOf('.', StringComparison.Ordinal) + 1)..], StringComparer.Ordinal)));

    public static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);

    public static Dictionary<string, string>? Code(string? code)
        => code is null ? null : new Dictionary<string, string> { [StorageCheckArguments.Code] = code };
}
