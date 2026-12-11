using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Laganor.Core.Configuration;
using Laganor.Core.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Laganor.Storage.S3;

public sealed partial class S3StorageProvider : IStorageProvider, IStorageAccessPolicySource
{
    public const string ProviderKind = "s3";

    private readonly TimeProvider _time;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _logger;

    public S3StorageProvider(TimeProvider time, ILoggerFactory? loggers = null)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
        _loggers = loggers ?? NullLoggerFactory.Instance;
        _logger = _loggers.CreateLogger<S3StorageProvider>();
    }

    public string Kind => ProviderKind;

    public StorageReadCost ReadCostOf(StorageTarget target) => StorageReadCost.Metered;

    public StorageCapabilities Capabilities { get; } = S3BackupStorage.CapabilitiesFor(S3Settings.DefaultPartSizeMiB * S3PartPlan.MiB, null);

    public IReadOnlyList<string> SecretNames { get; } = [S3Settings.SecretAccessKeySecret, S3Settings.SessionTokenSecret];

    public IReadOnlyList<SettingDescriptor> Settings { get; } = S3Settings.Descriptors();

    public StorageProviderDescription Description { get; } = new()
    {
        DisplayOrder = 20,
        Fields =
        [
            new StorageField(S3Settings.EndpointSetting, StorageFieldKind.Url),
            new StorageField(S3Settings.RegionSetting, StorageFieldKind.Text) { Default = S3Settings.DefaultRegion },
            new StorageField(S3Settings.BucketSetting, StorageFieldKind.Text) { Required = true },
            new StorageField(S3Settings.PrefixSetting, StorageFieldKind.Text),
            new StorageField(S3Settings.AccessKeyIdSetting, StorageFieldKind.Text) { Required = true },
            new StorageField(S3Settings.SecretAccessKeySecret, StorageFieldKind.Secret) { Required = true },
            new StorageField(S3Settings.VerifyTlsSetting, StorageFieldKind.Switch) { Default = "true" },
            new StorageField(S3Settings.ForcePathStyleSetting, StorageFieldKind.Switch) { Default = "false" },
        ],
        Protection = new StorageProtectionDescription
        {
            Kind = StorageLockKind.ObjectLock,
            ModeSetting = S3Settings.ObjectLockModeSetting,
            Modes = ["compliance", "governance"],
            DaysSetting = S3Settings.ObjectLockDaysSetting,
            MaxDays = S3Settings.MaxObjectLockDays,
            SuggestedDays = [30, 14, 90, 365],
        },
        Transfer = new StorageTransferDescription
        {
            ParallelUploadsSetting = S3Settings.UploadConcurrencySetting,
            ParallelUploadChoices = [4, 1, 8],
            DefaultParallelUploads = S3Settings.DefaultUploadConcurrency,
            StorageClassSetting = S3Settings.StorageClassSetting,
            StorageClasses = ["", "STANDARD_IA", "INTELLIGENT_TIERING", "ONEZONE_IA", "GLACIER_IR"],
        },
    };

    public StorageAccessPolicy DescribeAccess(StorageTarget target, StorageAccessContext context)
    {
        ArgumentNullException.ThrowIfNull(target);
        var read = S3Settings.Read(target);
        if (read.Settings is not { } settings)
        {
            var first = read.Errors[0];
            throw new StorageException(StorageErrorKind.Permanent, first.Code, $"Storage target '{target.Id}' has invalid S3 settings ({first.Code} at {first.Field}).");
        }

        return S3AccessPolicy.Describe(settings);
    }

    public IReadOnlyList<StorageDiagnostic> Validate(StorageTarget target)
    {
        var read = S3Settings.Read(target);
        return [.. read.Errors, .. read.Warnings];
    }

    public static IReadOnlyList<StorageDiagnostic> Warnings(StorageTarget target) => S3Settings.Read(target).Warnings;

    public ObjectStoreLocation? DescribeForServerWrite(StorageTarget target, IStorageSecretSource secrets)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(secrets);
        if (S3Settings.Read(target).Settings is not { } settings
            || settings.Authentication != S3Authentication.AccessKey
            || string.IsNullOrWhiteSpace(settings.AccessKeyId)
            || settings.ObjectLockMode != S3ObjectLockMode.None
            || settings.AccessKeyId.Contains(':', StringComparison.Ordinal)
            || secrets.GetString(S3Settings.SecretAccessKeySecret) is not { Length: > 0 } secret
            || secret.Contains(':', StringComparison.Ordinal))
        {
            return null;
        }

        var endpoint = settings.Endpoint ?? new Uri("https:" + new string('/', 2) + "s3." + settings.Region + ".amazonaws.com");
        return endpoint.Scheme == Uri.UriSchemeHttps
            ? new ObjectStoreLocation(endpoint, settings.Bucket, settings.Region, settings.KeyPrefix, settings.AccessKeyId) { SecretAccessKey = secret }
            : null;
    }

    public IBackupStorage Create(StorageTarget target, IStorageSecretSource secrets)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(secrets);
        var read = S3Settings.Read(target);
        if (read.Settings is not { } settings)
        {
            var first = read.Errors[0];
            throw new StorageException(StorageErrorKind.Permanent, first.Code, $"Storage target '{target.Id}' has invalid S3 settings ({first.Code} at {first.Field}).");
        }

        foreach (var warning in read.Warnings)
        {
            LogSettingWarning(target.Id, warning.Code, warning.Field ?? "");
        }

        AWSCredentials? credentials = null;
        string? secretKey = null;
        string? sessionToken = null;
        if (settings.Authentication == S3Authentication.AccessKey)
        {
            secretKey = secrets.GetString(S3Settings.SecretAccessKeySecret);
            if (string.IsNullOrEmpty(secretKey))
            {
                throw new StorageException(
                    StorageErrorKind.Authentication,
                    StorageErrorCodes.SecretMissing,
                    $"Storage target '{target.Id}' has no secret access key in the vault ({S3Settings.SecretAccessKeySecret}).");
            }

            sessionToken = secrets.GetString(S3Settings.SessionTokenSecret);
            credentials = string.IsNullOrEmpty(sessionToken)
                ? new BasicAWSCredentials(settings.AccessKeyId, secretKey)
                : new SessionAWSCredentials(settings.AccessKeyId, secretKey, sessionToken);
        }

        var clock = new S3ClockObserver(_time);
        var factory = new S3HttpClientFactory(settings.VerifyTls, settings.RequestTimeout, clock);
        var client = CreateClient(settings, credentials, factory);
        return new S3BackupStorage(
            client,
            S3StorageOptions.From(settings),
            _time,
            _loggers.CreateLogger<S3BackupStorage>(),
            new S3Redactor(secretKey, sessionToken, settings.AccessKeyId),
            clock,
            factory);
    }

    internal static AmazonS3Config CreateConfig(S3Settings settings, HttpClientFactory? factory)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var config = new AmazonS3Config
        {
            ForcePathStyle = settings.ForcePathStyle,
            Timeout = settings.RequestTimeout,
            MaxErrorRetry = 3,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            HttpClientFactory = factory,
        };
        if (settings.Endpoint is { } endpoint)
        {
            config.ServiceURL = endpoint.GetLeftPart(UriPartial.Authority);
            config.AuthenticationRegion = settings.Region;
            config.UseHttp = endpoint.Scheme == Uri.UriSchemeHttp;
        }
        else
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(settings.Region);
        }

        return config;
    }

    private static AmazonS3Client CreateClient(S3Settings settings, AWSCredentials? credentials, HttpClientFactory factory)
    {
        var config = CreateConfig(settings, factory);
        return credentials is null ? new AmazonS3Client(config) : new AmazonS3Client(credentials, config);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Storage target {Target} has an S3 setting that weakens security: {Code} at {Field}.")]
    private partial void LogSettingWarning(string target, string code, string field);
}
