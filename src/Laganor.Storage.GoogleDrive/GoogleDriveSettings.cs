using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Storage;

namespace Laganor.Storage.GoogleDrive;

public enum GoogleDriveAccount
{
    MyDrive,
    SharedDrive,
}

public enum GoogleDriveDeleteMode
{
    Delete,
    Trash,
}

public static class GoogleDriveCodes
{
    public const string UnknownSetting = "google-drive.unknown-setting";
    public const string SettingInvalid = "google-drive.setting-invalid";
    public const string ClientIdRequired = "google-drive.client-id-required";
    public const string ClientSecretRequired = "google-drive.client-secret-required";
    public const string SharedDriveRequired = "google-drive.shared-drive-required";
    public const string FolderInvalid = "google-drive.folder-invalid";
    public const string NotAuthorized = "google-drive.not-authorized";
    public const string AuthorizationExpired = "google-drive.authorization-expired";
    public const string ClientInvalid = "google-drive.client-invalid";
    public const string ServiceAccountKeyInvalid = "google-drive.service-account-key-invalid";
    public const string ServiceAccountRefused = "google-drive.service-account-refused";
    public const string SharedDriveNotFound = "google-drive.shared-drive-not-found";
    public const string AccessDenied = "google-drive.access-denied";
    public const string CannotDelete = "google-drive.cannot-delete";
    public const string QuotaExceeded = "google-drive.quota-exceeded";
    public const string ServiceAccountNoQuota = "google-drive.service-account-no-quota";
    public const string DailyUploadLimit = "google-drive.daily-upload-limit";
    public const string RateLimited = "google-drive.rate-limited";
    public const string Unreachable = "google-drive.unreachable";
    public const string RequestFailed = "google-drive.request-failed";
    public const string UnsupportedKey = "google-drive.unsupported-key";
    public const string FolderShared = "google-drive.folder-shared";
    public const string ReasonAnyone = "google-drive.reason-anyone";
    public const string ReasonDomain = "google-drive.reason-domain";
    public const string NotePolicyMyDrive = "google-drive.policy-my-drive";
    public const string NotePolicySharedDrive = "google-drive.policy-shared-drive";
}

public sealed record GoogleDriveSettings
{
    public const string AccountSetting = "account";
    public const string ClientIdSetting = "clientId";
    public const string SharedDriveIdSetting = "sharedDriveId";
    public const string FolderSetting = "folder";
    public const string DeleteModeSetting = "deleteMode";
    public const string AuthorizedAccountSetting = "authorizedAccount";

    public const string ClientSecret = "client-secret";
    public const string RefreshTokenSecret = "refresh-token";
    public const string ServiceAccountKeySecret = "service-account-key";

    public const string DefaultFolder = "Laganor";
    public const int MaxFolderLength = 512;
    public const int MaxClientIdLength = 256;
    public const int MaxSharedDriveIdLength = 128;
    public const int MaxAccountLength = 320;

    private static readonly string[] _known =
    [
        AccountSetting, ClientIdSetting, SharedDriveIdSetting, FolderSetting, DeleteModeSetting, AuthorizedAccountSetting,
    ];

    private static readonly Dictionary<string, GoogleDriveAccount> _accounts = new(StringComparer.Ordinal)
    {
        ["my-drive"] = GoogleDriveAccount.MyDrive,
        ["shared-drive"] = GoogleDriveAccount.SharedDrive,
    };

    private static readonly Dictionary<string, GoogleDriveDeleteMode> _deleteModes = new(StringComparer.Ordinal)
    {
        ["delete"] = GoogleDriveDeleteMode.Delete,
        ["trash"] = GoogleDriveDeleteMode.Trash,
    };

    public GoogleDriveAccount Account { get; init; }

    public string? ClientId { get; init; }

    public string? SharedDriveId { get; init; }

    public IReadOnlyList<string> Folder { get; init; } = [DefaultFolder];

    public GoogleDriveDeleteMode DeleteMode { get; init; }

    public string? AuthorizedAccount { get; init; }

    public static IReadOnlyList<string> AccountNames => [.. _accounts.Keys];

    public static IReadOnlyList<string> DeleteModeNames => [.. _deleteModes.Keys];

    public static GoogleDriveSettings? Parse(JsonObject settings, out IReadOnlyList<StorageDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var errors = new List<StorageDiagnostic>();
        void Fail(string code, string name)
        {
            var field = "settings." + name;
            if (!errors.Any(e => e.Field == field))
            {
                errors.Add(new StorageDiagnostic(code, field));
            }
        }

        foreach (var (name, _) in settings)
        {
            if (!_known.Contains(name, StringComparer.Ordinal))
            {
                Fail(GoogleDriveCodes.UnknownSetting, name);
            }
        }

        var account = Choice(settings, AccountSetting, _accounts, GoogleDriveAccount.MyDrive, Fail);
        var deleteMode = Choice(settings, DeleteModeSetting, _deleteModes, GoogleDriveDeleteMode.Delete, Fail);
        var clientId = Text(settings, ClientIdSetting, Fail);
        if (clientId is not null && (clientId.Length > MaxClientIdLength || clientId.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))))
        {
            Fail(GoogleDriveCodes.SettingInvalid, ClientIdSetting);
        }

        var sharedDriveId = Text(settings, SharedDriveIdSetting, Fail);
        if (sharedDriveId is not null && (sharedDriveId.Length > MaxSharedDriveIdLength || !sharedDriveId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        {
            Fail(GoogleDriveCodes.SettingInvalid, SharedDriveIdSetting);
        }

        if (account == GoogleDriveAccount.MyDrive && clientId is null)
        {
            Fail(GoogleDriveCodes.ClientIdRequired, ClientIdSetting);
        }

        if (account == GoogleDriveAccount.SharedDrive && sharedDriveId is null)
        {
            Fail(GoogleDriveCodes.SharedDriveRequired, SharedDriveIdSetting);
        }

        IReadOnlyList<string> folder = [DefaultFolder];
        if (Text(settings, FolderSetting, Fail) is { } folderText)
        {
            if (NormalizeFolder(folderText) is { } segments)
            {
                folder = segments;
            }
            else
            {
                Fail(GoogleDriveCodes.FolderInvalid, FolderSetting);
            }
        }

        var authorized = Text(settings, AuthorizedAccountSetting, Fail);
        if (authorized is not null && (authorized.Length > MaxAccountLength || authorized.Any(char.IsControl)))
        {
            Fail(GoogleDriveCodes.SettingInvalid, AuthorizedAccountSetting);
        }

        diagnostics = errors;
        if (errors.Count > 0)
        {
            return null;
        }

        return new GoogleDriveSettings
        {
            Account = account,
            ClientId = clientId,
            SharedDriveId = account == GoogleDriveAccount.SharedDrive ? sharedDriveId : null,
            Folder = folder,
            DeleteMode = deleteMode,
            AuthorizedAccount = authorized,
        };
    }

    public static IReadOnlyList<string>? NormalizeFolder(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (folder.Length > MaxFolderLength || folder.Contains('\\', StringComparison.Ordinal) || folder.Any(char.IsControl))
        {
            return null;
        }

        var segments = folder.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0
            || segments.Any(s => s is "." or ".." || s.Length > StorageKey.MaxSegmentLength || s.StartsWith(GoogleDriveBackupStorage.InternalPrefix, StringComparison.Ordinal)))
        {
            return null;
        }

        return segments;
    }

    private static T Choice<T>(JsonObject settings, string name, Dictionary<string, T> choices, T fallback, Action<string, string> fail)
        where T : struct
    {
        if (Text(settings, name, fail) is not { } text)
        {
            return fallback;
        }

        if (choices.TryGetValue(text, out var parsed))
        {
            return parsed;
        }

        fail(GoogleDriveCodes.SettingInvalid, name);
        return fallback;
    }

    private static string? Text(JsonObject settings, string name, Action<string, string> fail)
    {
        if (!settings.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>() is { } text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            if (text.Trim() == text)
            {
                return text;
            }
        }

        fail(GoogleDriveCodes.SettingInvalid, name);
        return null;
    }
}
