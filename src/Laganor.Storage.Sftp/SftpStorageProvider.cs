using System.Text;
using Laganor.Core.Configuration;
using Laganor.Core.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Laganor.Storage.Sftp;

public sealed class SftpStorageProvider : IStorageProvider, IStorageAccessPolicySource, IStorageHostKeyScanner
{
    public const string ProviderKind = "sftp";
    public const string NotePolicy = "sftp.policy-server";

    private readonly TimeProvider _time;

    public SftpStorageProvider(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    public string Kind => ProviderKind;

    public StorageCapabilities Capabilities { get; } = SftpBackupStorage.CapabilitiesFor();

    public IReadOnlyList<string> SecretNames { get; } = [SftpSettings.PasswordSecret, SftpSettings.PrivateKeySecret, SftpSettings.PassphraseSecret];

    public IReadOnlyList<SettingDescriptor> Settings { get; } =
    [
        new(SftpSettings.HostSetting, SettingType.Text) { Required = true },
        new(SftpSettings.PortSetting, SettingType.WholeNumber) { Default = "22", Minimum = 1, Maximum = 65535 },
        new(SftpSettings.UserNameSetting, SettingType.Text) { Required = true },
        new(SftpSettings.AuthenticationSetting, SettingType.Choice) { Default = "password", AllowedValues = SftpSettings.AuthenticationNames },
        new(SftpSettings.RootSetting, SettingType.Path) { Required = true },
        new(SftpSettings.HostKeyFingerprintSetting, SettingType.Text) { Required = true },
        new(SftpSettings.ConnectTimeoutSecondsSetting, SettingType.WholeNumber)
        {
            Default = "30",
            Minimum = SftpSettings.MinConnectTimeoutSeconds,
            Maximum = SftpSettings.MaxConnectTimeoutSeconds,
        },
    ];

    public StorageProviderDescription Description { get; } = new()
    {
        DisplayOrder = 40,
        VerifiesHostKey = true,
        Fields =
        [
            new StorageField(SftpSettings.HostSetting, StorageFieldKind.Text) { Required = true },
            new StorageField(SftpSettings.PortSetting, StorageFieldKind.Number) { Default = "22" },
            new StorageField(SftpSettings.UserNameSetting, StorageFieldKind.Text) { Required = true },
            new StorageField(SftpSettings.AuthenticationSetting, StorageFieldKind.Choice)
            {
                Default = "password",
                Choices = SftpSettings.AuthenticationNames,
                Monospace = false,
            },
            new StorageField(SftpSettings.PasswordSecret, StorageFieldKind.Secret) { Required = true, VisibleWhen = "authentication=password" },
            new StorageField(SftpSettings.PrivateKeySecret, StorageFieldKind.SecretText) { Required = true, VisibleWhen = "authentication=private-key" },
            new StorageField(SftpSettings.PassphraseSecret, StorageFieldKind.Secret) { VisibleWhen = "authentication=private-key" },
            new StorageField(SftpSettings.RootSetting, StorageFieldKind.Path) { Required = true },
            new StorageField(SftpSettings.HostKeyFingerprintSetting, StorageFieldKind.HostKey) { Required = true },
        ],
    };

    public IReadOnlyList<StorageDiagnostic> Validate(StorageTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        SftpSettings.Parse(target.Settings, out var diagnostics);
        return diagnostics;
    }

    public IBackupStorage Create(StorageTarget target, IStorageSecretSource secrets)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(secrets);
        var settings = SftpSettings.Parse(target.Settings, out var diagnostics)
            ?? throw new StorageException(
                StorageErrorKind.Permanent,
                diagnostics[0].Code,
                $"Storage target '{target.Id}' has invalid SFTP settings ({diagnostics[0].Code} at {diagnostics[0].Field}).");
        return new SftpBackupStorage(settings, new SftpCredentials(settings, secrets), _time);
    }

    public async Task<HostKeyInfo> ScanHostKeyAsync(StorageTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        var settings = SftpSettings.Parse(target.Settings, out var diagnostics, requirePinnedKey: false)
            ?? throw new StorageException(
                StorageErrorKind.Permanent,
                diagnostics[0].Code,
                $"Storage target '{target.Id}' has invalid SFTP settings ({diagnostics[0].Code} at {diagnostics[0].Field}).");
        return await SftpConnector.ScanAsync(settings, cancellationToken).ConfigureAwait(false);
    }

    public StorageAccessPolicy DescribeAccess(StorageTarget target, StorageAccessContext context)
    {
        ArgumentNullException.ThrowIfNull(target);
        var settings = SftpSettings.Parse(target.Settings, out var diagnostics, requirePinnedKey: false)
            ?? throw new StorageException(StorageErrorKind.Permanent, diagnostics[0].Code, $"Storage target '{target.Id}' has invalid SFTP settings.");
        return Describe(settings);
    }

    public static StorageAccessPolicy Describe(SftpSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var user = PosixQuote(settings.UserName);
        var text = new StringBuilder()
            .Append("install -d -m 0700 -o ").Append(user).Append(' ').Append(PosixQuote(settings.Root)).Append('\n')
            .Append('\n')
            .Append("Match User ").Append(settings.UserName).Append('\n')
            .Append("    ForceCommand internal-sftp\n")
            .Append("    AllowTcpForwarding no\n")
            .Append("    AllowAgentForwarding no\n")
            .Append("    PermitTunnel no\n")
            .Append("    X11Forwarding no\n");
        return new StorageAccessPolicy("text/plain", $"laganor-sftp-{settings.Host}-access.txt", text.ToString())
        {
            Scope = $"{settings.UserName}@{settings.Host}:{settings.Root}",
            Notes = [NotePolicy],
        };
    }

    private static string PosixQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLaganorSftpStorage(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        Laganor.Core.ServiceCollectionExtensions.AddStorageProvider<SftpStorageProvider>(services);
        return services;
    }
}
