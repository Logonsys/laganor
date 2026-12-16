using Laganor.Core.Configuration;
using Laganor.Core.Staging;
using Laganor.Core.Secrets;
using Laganor.Core.Storage;
using Laganor.Persistence.Settings;
using Laganor.Persistence.Storage;

namespace Laganor.Persistence.Profiles;

public static class ServerProfileValidator
{
    public static IReadOnlyList<ValidationError> Validate(ServerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var errors = new List<ValidationError>();
        if (!ServerProfile.IsValidId(profile.Id) || profile.Id.Length > ServerProfile.MaxIdLength)
        {
            errors.Add(new ValidationError("id", ValidationCodes.InvalidFormat));
        }

        if (profile.Name is null)
        {
            errors.Add(new ValidationError("name", ValidationCodes.Required));
        }
        else
        {
            Validation.MaxLength(errors, "name", profile.Name.Trim(), ServerProfileLimits.MaxNameLength);
        }

        if (string.IsNullOrEmpty(profile.Engine)
            || profile.Engine.Length > ServerProfileLimits.MaxEngineLength
            || !ServerProfile.IsValidId(profile.Engine))
        {
            errors.Add(new ValidationError("engine", ValidationCodes.InvalidFormat));
        }

        ValidateConnection(profile.Connection, errors);
        ValidateDatabases(profile.Databases, errors);
        ValidateEngineSettings(profile.EngineSettings, errors);
        Validation.MaxLength(errors, "stagingDirectory", profile.StagingDirectory, ServerProfileLimits.MaxPathLength);
        Validation.MaxLength(errors, "serverStagingDirectory", profile.ServerStagingDirectory, ServerProfileLimits.MaxPathLength);
        Validation.MaxLength(errors, "storagePrefix", profile.StoragePrefix, ServerProfileLimits.MaxStoragePrefixLength);
        if (!string.IsNullOrWhiteSpace(profile.StoragePrefix)
            && !StorageKey.IsValid(profile.StoragePrefix.Trim().Trim(StorageKey.Separator)))
        {
            errors.Add(new ValidationError("storagePrefix", ValidationCodes.InvalidFormat));
        }

        ValidateStorageTargets(profile.StorageTargets, errors);
        if (profile.Window is { } window && !window.IsValid)
        {
            errors.Add(new ValidationError("window", ValidationCodes.InvalidFormat));
        }

        if (profile.Drill is { } drill)
        {
            errors.AddRange(drill.Validate().Select(field => new ValidationError("drill." + field, ValidationCodes.InvalidFormat)));
            if (drill.TargetSourceId is { } target && !ServerProfile.IsValidId(target))
            {
                errors.Add(new ValidationError("drill.targetSourceId", ValidationCodes.InvalidFormat));
            }
        }

        if (profile.DirectWrite is { } direct)
        {
            if (profile.StorageTargets.Count > 0 && !profile.StorageTargets.Contains(direct.TargetId, StringComparer.Ordinal))
            {
                errors.Add(new ValidationError("directWrite.targetId", DirectWriteCodes.TargetNotOnSource));
            }

            if (direct.NativeEncryptionCertificate is { } certificate && !DirectWriteSettings.IsValidCertificateName(certificate))
            {
                errors.Add(new ValidationError("directWrite.nativeEncryptionCertificate", ValidationCodes.InvalidFormat));
            }

            if (string.IsNullOrWhiteSpace(direct.AcknowledgedBy))
            {
                errors.Add(new ValidationError("directWrite.acknowledgedBy", ValidationCodes.Required));
            }
        }

        if (profile.StagingShare is { } share)
        {
            ValidateStagingShare(profile, share, errors);
        }

        if (profile.Objective is { } objective)
        {
            if (objective.MaxDataLossMinutes is { } loss)
            {
                Validation.Range(errors, "objective.maxDataLossMinutes", loss, 1, Core.Jobs.RecoveryObjective.MaxMinutes);
            }

            if (objective.MaxDowntimeMinutes is { } downtime)
            {
                Validation.Range(errors, "objective.maxDowntimeMinutes", downtime, 1, Core.Jobs.RecoveryObjective.MaxMinutes);
            }
        }

        return errors;
    }

    private static void ValidateStorageTargets(List<string>? targets, List<ValidationError> errors)
    {
        if (targets is null)
        {
            errors.Add(new ValidationError("storageTargets", ValidationCodes.Required));
            return;
        }

        if (targets.Count > ServerProfileLimits.MaxStorageTargets)
        {
            errors.Add(new ValidationError("storageTargets", ValidationCodes.TooMany));
        }

        if (targets.Any(t => !StorageTarget.IsValidId(t)))
        {
            errors.Add(new ValidationError("storageTargets", ValidationCodes.InvalidFormat));
        }

        if (targets.Distinct(StringComparer.Ordinal).Count() != targets.Count)
        {
            errors.Add(new ValidationError("storageTargets", ValidationCodes.Duplicate));
        }
    }

    private static void ValidateConnection(ConnectionOptions? connection, List<ValidationError> errors)
    {
        if (connection is null)
        {
            errors.Add(new ValidationError("connection", ValidationCodes.Required));
            return;
        }

        Validation.Required(errors, "connection.host", connection.Host);
        Validation.MaxLength(errors, "connection.host", connection.Host?.Trim(), ServerProfileLimits.MaxHostLength);
        if (connection.Port is { } port)
        {
            Validation.Range(errors, "connection.port", port, 1, 65535);
        }

        Validation.MaxLength(errors, "connection.userName", connection.UserName, ServerProfileLimits.MaxUserNameLength);
        if (connection.PasswordSecretName is not null && !SecretNames.IsValid(connection.PasswordSecretName))
        {
            errors.Add(new ValidationError("connection.passwordSecretName", ValidationCodes.InvalidFormat));
        }

        Validation.Range(
            errors,
            "connection.connectTimeoutSeconds",
            connection.ConnectTimeoutSeconds,
            ServerProfileLimits.MinConnectTimeoutSeconds,
            ServerProfileLimits.MaxConnectTimeoutSeconds);
    }

    private static void ValidateStagingShare(ServerProfile profile, StagingShareSettings share, List<ValidationError> errors)
    {
        Validation.Required(errors, "stagingShare.host", share.Host);
        Validation.MaxLength(errors, "stagingShare.host", share.Host?.Trim(), ServerProfileLimits.MaxHostLength);
        if (share.Port is { } port)
        {
            Validation.Range(errors, "stagingShare.port", port, 1, 65535);
        }

        if (!StagingShareSettings.IsValidShareName(share.Share))
        {
            errors.Add(new ValidationError("stagingShare.share", ValidationCodes.InvalidFormat));
        }

        Validation.Required(errors, "stagingShare.serverRoot", share.ServerRoot);
        Validation.MaxLength(errors, "stagingShare.serverRoot", share.ServerRoot, ServerProfileLimits.MaxPathLength);
        Validation.MaxLength(errors, "stagingShare.domain", share.Domain, ServerProfileLimits.MaxUserNameLength);
        Validation.Required(errors, "stagingShare.userName", share.UserName);
        Validation.MaxLength(errors, "stagingShare.userName", share.UserName, ServerProfileLimits.MaxUserNameLength);
        if (!SecretNames.IsValid(share.PasswordSecretName))
        {
            errors.Add(new ValidationError("stagingShare.passwordSecretName", ValidationCodes.InvalidFormat));
        }

        if (string.IsNullOrWhiteSpace(profile.ServerStagingDirectory))
        {
            errors.Add(new ValidationError("serverStagingDirectory", ValidationCodes.Required));
        }
        else if (!string.IsNullOrWhiteSpace(share.ServerRoot) && StagingPathMap.ShareFolderOf(share.ServerRoot, profile.ServerStagingDirectory) is null)
        {
            errors.Add(new ValidationError("serverStagingDirectory", StagingShareCodes.FolderOutside));
        }
    }

    private static void ValidateDatabases(DatabaseSelectionOptions? databases, List<ValidationError> errors)
    {
        if (databases is null)
        {
            errors.Add(new ValidationError("databases", ValidationCodes.Required));
            return;
        }

        if (!Enum.IsDefined(databases.Mode))
        {
            errors.Add(new ValidationError("databases.mode", ValidationCodes.InvalidFormat));
        }

        foreach (var (field, names) in new[] { ("databases.include", databases.Include), ("databases.exclude", databases.Exclude) })
        {
            if (names is null || names.Count > ServerProfileLimits.MaxDatabaseNames)
            {
                errors.Add(new ValidationError(field, ValidationCodes.TooMany));
            }
            else if (names.Any(n => string.IsNullOrWhiteSpace(n) || n.Length > ServerProfileLimits.MaxDatabaseNameLength))
            {
                errors.Add(new ValidationError(field, ValidationCodes.InvalidFormat));
            }
        }
    }

    private static void ValidateEngineSettings(Dictionary<string, string>? settings, List<ValidationError> errors)
    {
        if (settings is null)
        {
            errors.Add(new ValidationError("engineSettings", ValidationCodes.Required));
            return;
        }

        if (settings.Count > ServerProfileLimits.MaxEngineSettings)
        {
            errors.Add(new ValidationError("engineSettings", ValidationCodes.TooMany));
        }

        foreach (var (key, value) in settings)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > ServerProfileLimits.MaxEngineSettingKeyLength)
            {
                errors.Add(new ValidationError("engineSettings", ValidationCodes.InvalidFormat));
                break;
            }

            if (SecretLikeNames.LooksLikeSecretValue(key))
            {
                errors.Add(new ValidationError($"engineSettings.{key}", ValidationCodes.SecretValueNotAllowed));
            }

            if (value is null || value.Length > ServerProfileLimits.MaxEngineSettingValueLength)
            {
                errors.Add(new ValidationError($"engineSettings.{key}", ValidationCodes.TooLong));
            }
        }
    }
}
