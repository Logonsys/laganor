using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Scheduling;
using Laganor.Core.Secrets;
using Laganor.Persistence.Storage;

namespace Laganor.Persistence.Settings;

public static class SettingsSections
{
    public const int MaxRetentionDays = 36500;
    public const int MaxKeepLast = 10000;

    public static SettingsSection<BackupOptions> Backup { get; } = new(
        "backup", 1, o => o.Backup, (o, v) => o.Backup = v, ValidateBackup);

    public static SettingsSection<EncryptionOptions> Encryption { get; } = new(
        "encryption", 1, o => o.Encryption, (o, v) => o.Encryption = v, ValidateEncryption);

    public static SettingsSection<ScheduleOptions> Schedule { get; } = new(
        "schedule", 1, o => o.Schedule, (o, v) => o.Schedule = v, ValidateSchedule);

    public static SettingsSection<RetentionOptions> Retention { get; } = new(
        "retention", 1, o => o.Retention, (o, v) => o.Retention = v, ValidateRetention);

    public static SettingsSection<HistoryOptions> History { get; } = new(
        "history", 1, o => o.History, (o, v) => o.History = v, ValidateHistory);

    public static SettingsSection<SecurityOptions> Security { get; } = new(
        "security", 1, o => o.Security, (o, v) => o.Security = v, ValidateSecurity);

    public static SettingsSection<ClockOptions> Clock { get; } = new(
        "clock", 1, o => o.Clock, (o, v) => o.Clock = v, ValidateClock);

    public static SettingsSection<UpdateOptions> Updates { get; } = new(
        "updates", 1, o => o.Updates, (o, v) => o.Updates = v, ValidateUpdates);

    public static SettingsSection<HeartbeatOptions> Heartbeat { get; } = new(
        "heartbeat", 1, o => o.Heartbeat, (o, v) => o.Heartbeat = v, ValidateHeartbeat);

    public static SettingsSection<MailServerOptions> MailServer { get; } = new(
        "mailServer", 1, o => o.MailServer, (o, v) => o.MailServer = v, ValidateMailServer);

    public static SettingsSection<SsoOptions> Sso { get; } = new(
        "sso", 1, o => o.Sso, (o, v) => o.Sso = v, ValidateSso);

    public static IReadOnlyList<SettingsSection> All { get; } = [Backup, Encryption, Schedule, Retention, History, Security, Clock, Heartbeat, MailServer, Sso, Updates];

    public static SettingsSection? Find(string name)
        => All.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));

    private static List<ValidationError> ValidateBackup(BackupOptions value)
    {
        var errors = new List<ValidationError>();
        Validation.MaxLength(errors, "backup.stagingDirectory", value.StagingDirectory, ServerProfileLimits.MaxPathLength);
        return errors;
    }

    private static List<ValidationError> ValidateEncryption(EncryptionOptions value)
    {
        var errors = new List<ValidationError>();
        if (!BackupCipher.IsValidChunkSize(value.ChunkSize))
        {
            errors.Add(new ValidationError("encryption.chunkSize", ValidationCodes.OutOfRange));
        }

        Validation.Range(errors, "encryption.escrowReconfirmMonths", value.EscrowReconfirmMonths, 1, EncryptionOptions.MaxMonths);
        Validation.Range(errors, "encryption.rotationIntervalMonths", value.RotationIntervalMonths, 1, EncryptionOptions.MaxMonths);
        return errors;
    }

    private static List<ValidationError> ValidateSchedule(ScheduleOptions value)
    {
        var errors = new List<ValidationError>();
        if (!ScheduleHelper.IsValid(value.Cron) || value.Cron.Length > ServerProfileLimits.MaxCronLength)
        {
            errors.Add(new ValidationError("schedule.cron", ValidationCodes.InvalidFormat));
        }

        if (string.IsNullOrWhiteSpace(value.TimeZone) || !ScheduleHelper.TryResolveTimeZone(value.TimeZone, out _))
        {
            errors.Add(new ValidationError("schedule.timeZone", ValidationCodes.InvalidFormat));
        }

        Validation.Range(errors, "schedule.maxConcurrentRuns", value.MaxConcurrentRuns, 1, ScheduleOptions.MaxConcurrencyLimit);
        Validation.Range(errors, "schedule.maxConcurrentRunsPerSource", value.MaxConcurrentRunsPerSource, 1, ScheduleOptions.MaxConcurrencyLimit);

        return errors;
    }

    private static List<ValidationError> ValidateRetention(RetentionOptions value)
    {
        var errors = new List<ValidationError>();
        Validation.Range(errors, "retention.localDays", value.LocalDays, 0, MaxRetentionDays);
        Validation.Range(errors, "retention.remoteDays", value.RemoteDays, 0, MaxRetentionDays);
        Validation.Range(errors, "retention.keepLastPerDatabase", value.KeepLastPerDatabase, 0, MaxKeepLast);
        return errors;
    }

    private static List<ValidationError> ValidateHistory(HistoryOptions value)
    {
        var errors = new List<ValidationError>();
        Validation.Range(errors, "history.retentionDays", value.RetentionDays, 1, MaxRetentionDays);
        return errors;
    }

    private static List<ValidationError> ValidateMailServer(MailServerOptions value)
    {
        var errors = new List<ValidationError>();
        var host = value.Host?.Trim();
        if (!string.IsNullOrEmpty(host) && (host.Length > MailServerOptions.MaxHostLength || Uri.CheckHostName(host) == UriHostNameType.Unknown))
        {
            errors.Add(new ValidationError("mailServer.host", ValidationCodes.InvalidFormat));
        }

        Validation.Range(errors, "mailServer.port", value.Port, 1, 65535);
        if (!MailServerOptions.SecurityModes.Contains(value.Security, StringComparer.Ordinal))
        {
            errors.Add(new ValidationError("mailServer.security", ValidationCodes.InvalidFormat));
        }

        Validation.MaxLength(errors, "mailServer.user", value.User, MailServerOptions.MaxAddressLength);
        var from = value.From?.Trim();
        if (!string.IsNullOrEmpty(from) && (from.Length > MailServerOptions.MaxAddressLength || !System.Net.Mail.MailAddress.TryCreate(from, out _) || from.Any(char.IsControl)))
        {
            errors.Add(new ValidationError("mailServer.from", ValidationCodes.InvalidFormat));
        }

        if (string.IsNullOrEmpty(host) != string.IsNullOrEmpty(from))
        {
            errors.Add(new ValidationError(string.IsNullOrEmpty(host) ? "mailServer.host" : "mailServer.from", ValidationCodes.Required));
        }

        if (value.Security == MailServerOptions.SecurityNone && !string.IsNullOrWhiteSpace(value.User))
        {
            errors.Add(new ValidationError("mailServer.security", ValidationCodes.InvalidFormat));
        }

        return errors;
    }

    private static List<ValidationError> ValidateClock(ClockOptions value)
    {
        var errors = new List<ValidationError>();
        if (!ClockOptions.TryParseServer(value.Server, out _, out _))
        {
            errors.Add(new ValidationError("clock.server", ValidationCodes.InvalidFormat));
        }

        return errors;
    }

    private static List<ValidationError> ValidateUpdates(UpdateOptions value)
    {
        var errors = new List<ValidationError>();
        if (!UpdateOptions.IsValidFeed(value.Feed))
        {
            errors.Add(new ValidationError("updates.feed", ValidationCodes.InvalidFormat));
        }

        return errors;
    }

    private static List<ValidationError> ValidateHeartbeat(HeartbeatOptions value)
    {
        var errors = new List<ValidationError>();
        Validation.Range(errors, "heartbeat.intervalMinutes", value.IntervalMinutes, HeartbeatOptions.MinIntervalMinutes, HeartbeatOptions.MaxIntervalMinutes);
        return errors;
    }

    private static List<ValidationError> ValidateSso(SsoOptions value)
    {
        var errors = new List<ValidationError>();
        Validation.MaxLength(errors, "sso.displayName", value.DisplayName, 80);
        Validation.MaxLength(errors, "sso.issuer", value.Issuer, 512);
        Validation.MaxLength(errors, "sso.clientId", value.ClientId, 256);
        Validation.MaxLength(errors, "sso.scopes", value.Scopes, 512);
        foreach (var (field, claim) in new[] { ("sso.userNameClaim", value.UserNameClaim), ("sso.displayNameClaim", value.DisplayNameClaim), ("sso.groupsClaim", value.GroupsClaim) })
        {
            Validation.MaxLength(errors, field, claim, 128);
            if (!string.IsNullOrEmpty(claim) && claim.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                errors.Add(new ValidationError(field, ValidationCodes.InvalidFormat));
            }
        }

        if (!string.IsNullOrEmpty(value.Issuer) && SsoIssuer.Problem(value.Issuer) is { } issuerProblem)
        {
            errors.Add(new ValidationError("sso.issuer", issuerProblem));
        }

        if (!value.Scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("openid", StringComparer.Ordinal))
        {
            errors.Add(new ValidationError("sso.scopes", SsoValidationCodes.OpenIdScopeMissing));
        }

        if (!SsoRoleSources.All.Contains(value.RoleSource, StringComparer.Ordinal))
        {
            errors.Add(new ValidationError("sso.roleSource", ValidationCodes.InvalidFormat));
        }

        if (!SsoPasswordSignIn.All.Contains(value.PasswordSignIn, StringComparer.Ordinal))
        {
            errors.Add(new ValidationError("sso.passwordSignIn", ValidationCodes.InvalidFormat));
        }

        if (value.RoleMappings.Count > SsoOptions.MaxRoleMappings)
        {
            errors.Add(new ValidationError("sso.roleMappings", ValidationCodes.OutOfRange));
        }

        for (var i = 0; i < value.RoleMappings.Count; i++)
        {
            var mapping = value.RoleMappings[i];
            if (string.IsNullOrWhiteSpace(mapping.Group) || mapping.Group.Length > 256)
            {
                errors.Add(new ValidationError($"sso.roleMappings[{i}].group", ValidationCodes.Required));
            }

            if (!Enum.IsDefined(mapping.Role))
            {
                errors.Add(new ValidationError($"sso.roleMappings[{i}].role", ValidationCodes.InvalidFormat));
            }
        }

        if (value.RoleMappings.GroupBy(m => m.Group, StringComparer.Ordinal).Any(g => g.Count() > 1))
        {
            errors.Add(new ValidationError("sso.roleMappings", SsoValidationCodes.DuplicateGroup));
        }

        if (value.Enabled)
        {
            Validation.Required(errors, "sso.displayName", value.DisplayName);
            Validation.Required(errors, "sso.issuer", value.Issuer);
            Validation.Required(errors, "sso.clientId", value.ClientId);
            Validation.Required(errors, "sso.userNameClaim", value.UserNameClaim);
            if (value.RoleSource == SsoRoleSources.Provider && value.RoleMappings.Count == 0)
            {
                errors.Add(new ValidationError("sso.roleMappings", SsoValidationCodes.RoleMappingRequired));
            }

            if (value.RoleSource == SsoRoleSources.Laganor && value.DefaultRole is null && value.RoleMappings.Count == 0)
            {
                errors.Add(new ValidationError("sso.defaultRole", ValidationCodes.Required));
            }
        }

        return errors;
    }

    private static List<ValidationError> ValidateSecurity(SecurityOptions value)
    {
        var errors = new List<ValidationError>();
        Validation.Range(errors, "security.sessionIdleTimeoutMinutes", value.SessionIdleTimeoutMinutes, 1, 24 * 60);
        Validation.Range(errors, "security.sessionAbsoluteTimeoutMinutes", value.SessionAbsoluteTimeoutMinutes, 5, 30 * 24 * 60);
        if (value.SessionAbsoluteTimeoutMinutes < value.SessionIdleTimeoutMinutes)
        {
            errors.Add(new ValidationError("security.sessionAbsoluteTimeoutMinutes", ValidationCodes.OutOfRange));
        }

        Validation.Range(errors, "security.lockoutThreshold", value.LockoutThreshold, 3, 100);
        Validation.Range(errors, "security.lockoutBaseSeconds", value.LockoutBaseSeconds, 1, 3600);
        Validation.Range(errors, "security.lockoutMaxSeconds", value.LockoutMaxSeconds, 1, 24 * 3600);
        if (value.LockoutMaxSeconds < value.LockoutBaseSeconds)
        {
            errors.Add(new ValidationError("security.lockoutMaxSeconds", ValidationCodes.OutOfRange));
        }

        Validation.Range(errors, "security.minimumPasswordLength", value.MinimumPasswordLength, Core.Identity.PasswordPolicy.MinLength, Core.Identity.PasswordPolicy.MaxLength);
        if (value.ApiTokenMaxLifetimeDays is { } days)
        {
            Validation.Range(errors, "security.apiTokenMaxLifetimeDays", days, 1, SecurityOptions.MaxApiTokenLifetimeDays);
        }

        return errors;
    }
}

internal static class Validation
{
    public static void MaxLength(List<ValidationError> errors, string field, string? value, int max)
    {
        if (value is not null && value.Length > max)
        {
            errors.Add(new ValidationError(field, ValidationCodes.TooLong));
        }
    }

    public static void Range(List<ValidationError> errors, string field, long value, long min, long max)
    {
        if (value < min || value > max)
        {
            errors.Add(new ValidationError(field, ValidationCodes.OutOfRange));
        }
    }

    public static void Required(List<ValidationError> errors, string field, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add(new ValidationError(field, ValidationCodes.Required));
        }
    }

    public static void ThrowIfAny(IReadOnlyList<ValidationError> errors)
    {
        if (errors.Count > 0)
        {
            throw new PersistenceValidationException(errors);
        }
    }
}
