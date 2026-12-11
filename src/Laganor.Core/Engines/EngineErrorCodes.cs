namespace Laganor.Core.Engines;

public static class EngineErrorCodes
{
    public const string Unspecified = "core.unspecified";
    public const string UnknownEngine = "core.unknown-engine";
    public const string CapabilityNotSupported = "core.capability-not-supported";
    public const string InvalidSetting = "core.invalid-engine-setting";
    public const string PasswordUnavailable = "core.password-unavailable";
    public const string StagingFileNotVisible = "core.staging-file-not-visible";
    public const string ProvisioningPasswordRequired = "core.provisioning-password-required";
    public const string BackupKindNotDeclared = "core.backup-kind-not-declared";
}
