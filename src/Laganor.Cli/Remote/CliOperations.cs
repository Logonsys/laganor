namespace Laganor.Cli.Remote;

internal sealed record CliOperation(string Group, string Action, string OperationId)
{
    public string Command => Group + " " + Action;

    public string TextKey => "Cmd." + Group + "." + Action;
}

internal sealed record CliOperationGroup(string Name)
{
    public string TextKey => "Group." + Name;
}

internal static class CliOperations
{
    public static IReadOnlyList<CliOperationGroup> Groups { get; } =
    [
        new("sources"),
        new("jobs"),
        new("source-drafts"),
        new("storage-targets"),
        new("target-drafts"),
        new("catalog"),
        new("restores"),
        new("operations"),
        new("runs"),
        new("overview"),
        new("keys"),
        new("notifications"),
        new("secret-sources"),
        new("users"),
        new("account"),
        new("administration"),
        new("settings"),
        new("audit"),
        new("configuration"),
        new("network"),
        new("system"),
        new("setup"),
        new("engines"),
        new("schedules"),
    ];

    public static IReadOnlyDictionary<string, string> Implemented { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["SignIn"] = "login --user",
        ["CompleteSignInSecondFactor"] = "login --user",
        ["SignOut"] = "logout",
        ["ReportSourceDraftStagingFix"] = "local staging apply",
    };

    public static IReadOnlySet<string> BrowserOnly { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "StartSingleSignOn",
        "CompleteSingleSignOn",
        "StartStorageTargetDraftAuthorization",
        "CompleteStorageTargetAuthorization",
    };

    public static IReadOnlySet<string> SessionOnly { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "GetSecondFactor", "StartSecondFactorEnrolment", "ConfirmSecondFactorEnrolment", "DisableSecondFactor", "ChangePassword",
        "ExportKeyEscrow", "CreateToken", "SetSetupEscrowSkipped", "SetSetupAuthenticatorRequested", "FinishSetup",
        "ApplySourceDraftStagingFix", "PreviewNetworkConfiguration", "UpdateNetworkConfiguration",
    };

    public static IReadOnlyList<CliOperation> All { get; } =
    [
        new("sources", "list", "ListSources"),
        new("sources", "get", "GetSource"),
        new("sources", "create", "CreateSource"),
        new("sources", "update", "UpdateSource"),
        new("sources", "delete", "DeleteSource"),
        new("sources", "enable", "EnableSource"),
        new("sources", "disable", "DisableSource"),
        new("sources", "test-connection", "TestSourceConnection"),
        new("sources", "test-unsaved", "TestUnsavedSourceConnection"),
        new("sources", "units", "ListSourceUnits"),
        new("sources", "check", "StartSourcePreflight"),
        new("sources", "checks", "GetSourceChecks"),
        new("sources", "acknowledge", "AcknowledgeSourceCheck"),
        new("sources", "acknowledgements", "ListSourceCheckAcknowledgements"),
        new("sources", "provision-login", "ProvisionSourceLogin"),
        new("sources", "backup", "StartRun"),
        new("sources", "run", "GetSourceRun"),
        new("sources", "protection", "GetSourceProtection"),
        new("sources", "backups", "ListSourceBackups"),
        new("sources", "job-options", "GetJobOptions"),
        new("sources", "schedule-plan", "GetSchedulePlan"),
        new("sources", "evaluate-schedule", "EvaluateSchedulePlan"),
        new("sources", "set-objective", "SetSourceObjective"),
        new("sources", "set-window", "SetSourceBackupWindow"),
        new("sources", "clear-window", "ClearSourceBackupWindow"),
        new("sources", "pause", "PauseSource"),
        new("sources", "resume", "ResumeSource"),
        new("sources", "chains", "ListSourceChains"),
        new("sources", "restore-plan", "GetRestorePlan"),
        new("sources", "restore-options", "GetRestoreOptions"),
        new("sources", "restore-timeline", "GetRestoreTimeline"),
        new("sources", "evaluate-restore", "EvaluateRestore"),
        new("sources", "restore", "StartSourceRestore"),
        new("sources", "restores", "ListSourceRestores"),
        new("sources", "drill-plan", "GetDrillPlan"),
        new("sources", "set-drill-plan", "SetDrillPlan"),
        new("sources", "enable-direct-write", "EnableDirectWrite"),
        new("sources", "disable-direct-write", "DisableDirectWrite"),
        new("sources", "drill", "StartDrill"),
        new("sources", "drills", "ListDrills"),
        new("sources", "drill-report", "GetDrillReport"),
        new("jobs", "list", "ListJobs"),
        new("jobs", "get", "GetJob"),
        new("jobs", "create", "CreateJob"),
        new("jobs", "update", "UpdateJob"),
        new("jobs", "delete", "DeleteJob"),
        new("jobs", "enable", "EnableJob"),
        new("jobs", "disable", "DisableJob"),
        new("jobs", "run", "RunJobNow"),
        new("source-drafts", "create", "CreateSourceDraft"),
        new("source-drafts", "get", "GetSourceDraft"),
        new("source-drafts", "update", "UpdateSourceDraft"),
        new("source-drafts", "delete", "DeleteSourceDraft"),
        new("source-drafts", "test-connection", "TestSourceDraftConnection"),
        new("source-drafts", "databases", "ListSourceDraftDatabases"),
        new("source-drafts", "staging", "GetSourceDraftStaging"),
        new("source-drafts", "check", "StartSourceDraftPreflight"),
        new("source-drafts", "acknowledge", "AcknowledgeSourceDraftCheck"),
        new("source-drafts", "staging-fix", "GetSourceDraftStagingFix"),
        new("source-drafts", "staging-script", "DownloadSourceDraftStagingScript"),
        new("source-drafts", "apply-staging-fix", "ApplySourceDraftStagingFix"),
        new("source-drafts", "test-staging-share", "TestSourceDraftStagingShare"),
        new("source-drafts", "staging-share-script", "CreateSourceDraftStagingShareScript"),
        new("source-drafts", "provision", "ProvisionSourceDraftLogin"),
        new("source-drafts", "save", "SaveSourceDraft"),
        new("storage-targets", "list", "ListStorageTargets"),
        new("storage-targets", "kinds", "ListStorageKinds"),
        new("storage-targets", "get", "GetStorageTarget"),
        new("storage-targets", "create", "CreateStorageTarget"),
        new("storage-targets", "update", "UpdateStorageTarget"),
        new("storage-targets", "delete", "DeleteStorageTarget"),
        new("storage-targets", "enable", "EnableStorageTarget"),
        new("storage-targets", "disable", "DisableStorageTarget"),
        new("storage-targets", "validate", "ValidateStorageTarget"),
        new("storage-targets", "validate-unsaved", "ValidateUnsavedStorageTarget"),
        new("storage-targets", "probe", "StartStorageProbe"),
        new("storage-targets", "access-policy", "GetStorageTargetAccessPolicy"),
        new("storage-targets", "acknowledgements", "ListStorageTargetCheckAcknowledgements"),
        new("target-drafts", "create", "CreateStorageTargetDraft"),
        new("target-drafts", "get", "GetStorageTargetDraft"),
        new("target-drafts", "update", "UpdateStorageTargetDraft"),
        new("target-drafts", "delete", "DeleteStorageTargetDraft"),
        new("target-drafts", "scan-host-key", "ScanStorageTargetDraftHostKey"),
        new("target-drafts", "test-connection", "TestStorageTargetDraftConnection"),
        new("target-drafts", "protection", "GetStorageTargetDraftProtection"),
        new("target-drafts", "access-policy", "GetStorageTargetDraftAccessPolicy"),
        new("target-drafts", "check", "StartStorageTargetDraftPreflight"),
        new("target-drafts", "acknowledge", "AcknowledgeStorageTargetDraftChecks"),
        new("target-drafts", "save", "SaveStorageTargetDraft"),
        new("catalog", "list", "ListArtifacts"),
        new("catalog", "get", "GetArtifact"),
        new("catalog", "context", "GetArtifactContext"),
        new("catalog", "delete", "DeleteArtifact"),
        new("catalog", "hold", "HoldArtifact"),
        new("catalog", "release", "ReleaseArtifact"),
        new("catalog", "copy", "StartArtifactCopy"),
        new("catalog", "delete-copy", "DeleteArtifactCopy"),
        new("catalog", "verify-copy", "StartCopyVerification"),
        new("catalog", "prepare-download", "PrepareArtifactDownload"),
        new("catalog", "download", "DownloadPreparedArtifact"),
        new("catalog", "retention", "StartRetention"),
        new("catalog", "sweep", "StartConsistencySweep"),
        new("catalog", "rebuild", "StartCatalogRebuild"),
        new("restores", "start", "StartRestore"),
        new("restores", "globals", "StartGlobalsRestore"),
        new("operations", "list", "ListOperations"),
        new("operations", "get", "GetOperation"),
        new("operations", "events", "StreamOperationEvents"),
        new("operations", "cancel", "CancelOperation"),
        new("runs", "list", "ListRuns"),
        new("runs", "get", "GetRun"),
        new("overview", "show", "GetOverview"),
        new("overview", "statistics", "GetOverviewStatistics"),
        new("keys", "list", "ListKeys"),
        new("keys", "summary", "GetKeySummary"),
        new("keys", "reference", "DownloadKeyReference"),
        new("keys", "rotate", "RotateKey"),
        new("keys", "export-escrow", "ExportKeyEscrow"),
        new("keys", "confirm-escrow", "ConfirmKeyEscrow"),
        new("keys", "import", "ImportKeyEscrow"),
        new("keys", "delete", "DeleteKey"),
        new("notifications", "options", "GetNotificationOptions"),
        new("notifications", "list", "ListNotificationChannels"),
        new("notifications", "get", "GetNotificationChannel"),
        new("notifications", "create", "CreateNotificationChannel"),
        new("notifications", "update", "UpdateNotificationChannel"),
        new("notifications", "delete", "DeleteNotificationChannel"),
        new("notifications", "enable", "EnableNotificationChannel"),
        new("notifications", "disable", "DisableNotificationChannel"),
        new("notifications", "test", "TestNotificationChannel"),
        new("notifications", "deliveries", "ListNotificationDeliveries"),
        new("secret-sources", "options", "GetSecretSourceOptions"),
        new("secret-sources", "list", "ListSecretSources"),
        new("secret-sources", "get", "GetSecretSource"),
        new("secret-sources", "create", "CreateSecretSource"),
        new("secret-sources", "update", "UpdateSecretSource"),
        new("secret-sources", "delete", "DeleteSecretSource"),
        new("secret-sources", "probe", "ProbeExternalSecret"),
        new("secret-sources", "secrets", "ListExternalSecrets"),
        new("secret-sources", "refresh", "RefreshExternalSecrets"),
        new("users", "list", "ListUsers"),
        new("users", "get", "GetUser"),
        new("users", "create", "CreateUser"),
        new("users", "update", "UpdateUser"),
        new("users", "delete", "DeleteUser"),
        new("users", "enable", "EnableUser"),
        new("users", "disable", "DisableUser"),
        new("users", "set-role", "SetUserRole"),
        new("users", "reset-password", "ResetUserPassword"),
        new("users", "unlock", "UnlockUser"),
        new("users", "reset-second-factor", "ResetUserSecondFactor"),
        new("users", "sessions", "ListUserSessions"),
        new("users", "end-sessions", "EndUserSessions"),
        new("users", "tokens", "ListUserTokens"),
        new("users", "check-password", "CheckUserPassword"),
        new("account", "show", "GetCurrentUser"),
        new("account", "set-language", "SetCurrentUserLanguage"),
        new("account", "change-password", "ChangePassword"),
        new("account", "sessions", "ListOwnSessions"),
        new("account", "revoke-session", "RevokeSession"),
        new("account", "tokens", "ListOwnTokens"),
        new("account", "create-token", "CreateToken"),
        new("account", "revoke-token", "RevokeToken"),
        new("account", "second-factor", "GetSecondFactor"),
        new("account", "enrol-second-factor", "StartSecondFactorEnrolment"),
        new("account", "confirm-second-factor", "ConfirmSecondFactorEnrolment"),
        new("account", "disable-second-factor", "DisableSecondFactor"),
        new("administration", "roles", "GetRoleCapabilities"),
        new("administration", "sessions", "ListAllSessions"),
        new("administration", "tokens", "ListAllTokens"),
        new("administration", "sign-in-rules-impact", "EvaluateSignInRules"),
        new("settings", "list", "ListSettingsSections"),
        new("settings", "schedule", "GetScheduleSettings"),
        new("settings", "set-schedule", "UpdateScheduleSettings"),
        new("settings", "retention", "GetRetentionSettings"),
        new("settings", "set-retention", "UpdateRetentionSettings"),
        new("settings", "backup", "GetBackupSettings"),
        new("settings", "set-backup", "UpdateBackupSettings"),
        new("settings", "encryption", "GetEncryptionSettings"),
        new("settings", "set-encryption", "UpdateEncryptionSettings"),
        new("settings", "history", "GetHistorySettings"),
        new("settings", "set-history", "UpdateHistorySettings"),
        new("settings", "security", "GetSecuritySettings"),
        new("settings", "set-security", "UpdateSecuritySettings"),
        new("settings", "clock", "GetClockSettings"),
        new("settings", "set-clock", "UpdateClockSettings"),
        new("settings", "heartbeat", "GetHeartbeatSettings"),
        new("settings", "set-heartbeat", "UpdateHeartbeatSettings"),
        new("settings", "mail-server", "GetMailServerSettings"),
        new("settings", "set-mail-server", "UpdateMailServerSettings"),
        new("settings", "sso", "GetSsoSettings"),
        new("settings", "set-sso", "UpdateSsoSettings"),
        new("settings", "test-sso", "TestSsoSettings"),
        new("audit", "list", "ListAuditRecords"),
        new("audit", "verify", "VerifyAuditChain"),
        new("configuration", "export", "ExportConfiguration"),
        new("configuration", "import", "ImportConfiguration"),
        new("network", "get", "GetNetworkConfiguration"),
        new("network", "preview", "PreviewNetworkConfiguration"),
        new("network", "update", "UpdateNetworkConfiguration"),
        new("system", "info", "GetSystemInfo"),
        new("system", "sign-in-options", "GetSignInOptions"),
        new("system", "health", "Health"),
        new("system", "metrics", "GetMetrics"),
        new("system", "clock", "GetClock"),
        new("system", "machine", "GetMachineFacts"),
        new("system", "time-zones", "ListTimeZones"),
        new("system", "recovery", "GetRecoveryState"),
        new("system", "support-bundle", "CreateSupportBundle"),
        new("system", "heartbeat", "GetHeartbeat"),
        new("system", "set-heartbeat-address", "SetHeartbeatAddress"),
        new("system", "clear-heartbeat-address", "ClearHeartbeatAddress"),
        new("system", "test-heartbeat", "TestHeartbeat"),
        new("system", "mail-server", "GetMailServer"),
        new("system", "set-mail-server-password", "SetMailServerPassword"),
        new("system", "clear-mail-server-password", "ClearMailServerPassword"),
        new("system", "test-mail-server", "TestMailServer"),
        new("setup", "status", "GetSetupStatus"),
        new("setup", "check-token", "CheckSetupToken"),
        new("setup", "check-password", "CheckSetupPassword"),
        new("setup", "complete", "CompleteSetup"),
        new("setup", "progress", "GetSetupProgress"),
        new("setup", "skip-escrow", "SetSetupEscrowSkipped"),
        new("setup", "request-authenticator", "SetSetupAuthenticatorRequested"),
        new("setup", "finish", "FinishSetup"),
        new("engines", "list", "ListEngines"),
        new("schedules", "preview", "PreviewSchedule"),
    ];

    public static CliOperationGroup? Group(string name) => Groups.FirstOrDefault(g => g.Name == name);

    public static CliOperation? Find(string group, string action) => All.FirstOrDefault(o => o.Group == group && o.Action == action);

    private static readonly Dictionary<string, string> _subjects = new(StringComparer.Ordinal)
    {
        ["storage-targets"] = "target",
        ["storage-target-drafts"] = "draft",
        ["source-drafts"] = "draft",
        ["notification-channels"] = "channel",
        ["secret-sources"] = "source",
        ["artifacts"] = "artifact",
    };

    public static string ArgumentName(string path, string parameter)
    {
        switch (parameter)
        {
            case "runId":
                return "run";
            case "jobId":
                return "job";
            case "targetId":
                return "target";
            case "downloadId":
                return "download";
            case not "id":
                return parameter;
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var index = Array.IndexOf(segments, "{id}");
        var collection = index > 0 ? segments[index - 1] : "item";
        return _subjects.TryGetValue(collection, out var subject) ? subject : collection.TrimEnd('s');
    }
}
