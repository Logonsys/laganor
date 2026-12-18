using Laganor.Core.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;

namespace Laganor.Server.Identity;

public static class RoleFloors
{
    public const UserRole ReplaceRestore = UserRole.Administrator;
    public const UserRole WholeAuditLog = UserRole.Administrator;

    public static bool MayReplace(this System.Security.Claims.ClaimsPrincipal principal)
        => principal.Role() is { } role && role.Includes(ReplaceRestore);

    public static bool SeesWholeAuditLog(this System.Security.Claims.ClaimsPrincipal principal)
        => principal.Role() is { } role && role.Includes(WholeAuditLog);
}

public enum CapabilityAnswer
{
    Yes,
    No,
    Partly,
    OwnActions,
}

public sealed record CapabilityRow(string Id, IReadOnlyList<string> Operations)
{
    public UserRole? Floor { get; init; }

    public bool OwnActionsBelowWholeLog { get; init; }
}

public sealed record CapabilityResult(string Id, IReadOnlyDictionary<UserRole, CapabilityAnswer> Answers, IReadOnlyList<string> Operations);

public static class RoleCapabilities
{
    public static IReadOnlyList<CapabilityRow> Rows { get; } =
    [
        new("see",
        [
            "ListSources", "GetSource", "GetSourceProtection", "ListSourceBackups", "GetSourceRun", "GetSourceChecks", "ListSourceCheckAcknowledgements",
            "ListStorageTargets", "GetStorageTarget", "ListStorageTargetCheckAcknowledgements", "ListRuns", "GetRun", "ListOperations", "GetOperation",
            "StreamOperationEvents", "ListArtifacts", "GetArtifact", "GetArtifactContext", "GetOverview", "GetOverviewStatistics", "GetNotificationOptions", "ListNotificationChannels", "GetNotificationChannel", "ListNotificationDeliveries", "GetSecretSourceOptions", "ListSecretSources", "GetSecretSource", "ListExternalSecrets", "ListEngines", "ListStorageKinds", "ListSettingsSections",
            "GetScheduleSettings", "GetRetentionSettings", "GetBackupSettings", "GetEncryptionSettings", "GetHistorySettings",
            "GetSecuritySettings", "GetClockSettings", "GetUpdatesSettings", "GetHeartbeatSettings", "GetHeartbeat", "GetMailServerSettings", "GetMailServer", "GetMetrics", "ListJobs", "GetJob", "GetJobOptions", "GetSchedulePlan", "EvaluateSchedulePlan", "PreviewSchedule",
            "ListSourceChains", "GetRestorePlan", "ListSourceRestores", "GetDrillPlan", "ListDrills", "GetDrillReport", "GetSystemInfo", "GetClock", "GetUpdates", "ListTimeZones",
        ]),
        new("run",
        [
            "StartRun", "RunJobNow", "StartSourcePreflight", "TestSourceConnection", "TestUnsavedSourceConnection", "ListSourceUnits", "ValidateStorageTarget",
            "ValidateUnsavedStorageTarget", "StartStorageProbe", "StartCopyVerification", "StartArtifactCopy", "StartConsistencySweep", "CancelOperation",
        ]),
        new("restore-new", ["GetRestoreOptions", "GetRestoreTimeline", "EvaluateRestore", "StartSourceRestore", "StartRestore", "StartDrill"]),
        new("restore-replace", ["StartSourceRestore", "StartGlobalsRestore"]) { Floor = ReplaceFloor },
        new("configure",
        [
            "CreateSource", "UpdateSource", "DeleteSource", "EnableSource", "DisableSource", "ProvisionSourceLogin", "AcknowledgeSourceCheck",
            "CreateStorageTarget", "UpdateStorageTarget", "DeleteStorageTarget", "EnableStorageTarget", "DisableStorageTarget", "CreateJob", "UpdateJob",
            "DeleteJob", "EnableJob", "DisableJob", "SetSourceObjective", "SetDrillPlan", "EnableDirectWrite", "DisableDirectWrite", "SetSourceBackupWindow", "ClearSourceBackupWindow", "PauseSource", "ResumeSource",
            "CreateSourceDraft", "GetSourceDraft", "UpdateSourceDraft", "DeleteSourceDraft", "TestSourceDraftConnection", "ListSourceDraftDatabases",
            "GetSourceDraftStaging", "StartSourceDraftPreflight", "AcknowledgeSourceDraftCheck", "GetSourceDraftStagingFix", "DownloadSourceDraftStagingScript",
            "ApplySourceDraftStagingFix", "ReportSourceDraftStagingFix", "TestSourceDraftStagingShare", "CreateSourceDraftStagingShareScript", "ProvisionSourceDraftLogin", "SaveSourceDraft", "CreateStorageTargetDraft", "GetStorageTargetDraft", "UpdateStorageTargetDraft",
            "DeleteStorageTargetDraft", "ScanStorageTargetDraftHostKey", "GetStorageTargetAccessPolicy", "StartStorageTargetDraftAuthorization", "TestStorageTargetDraftConnection", "GetStorageTargetDraftProtection",
            "GetStorageTargetDraftAccessPolicy", "StartStorageTargetDraftPreflight", "AcknowledgeStorageTargetDraftChecks", "SaveStorageTargetDraft",
        ]),
        new("settings",
        [
            "UpdateScheduleSettings", "UpdateRetentionSettings", "UpdateBackupSettings", "UpdateEncryptionSettings", "UpdateHistorySettings", "UpdateClockSettings", "UpdateUpdatesSettings", "CheckUpdates", "UpdateHeartbeatSettings", "SetHeartbeatAddress", "ClearHeartbeatAddress", "TestHeartbeat", "UpdateMailServerSettings", "SetMailServerPassword", "ClearMailServerPassword", "TestMailServer", "CreateNotificationChannel", "UpdateNotificationChannel", "DeleteNotificationChannel",
            "EnableNotificationChannel", "DisableNotificationChannel", "TestNotificationChannel", "CreateSecretSource", "UpdateSecretSource", "DeleteSecretSource", "ProbeExternalSecret", "RefreshExternalSecrets", "GetMachineFacts", "GetNetworkConfiguration", "PreviewNetworkConfiguration",
            "UpdateNetworkConfiguration", "ExportConfiguration", "ImportConfiguration", "CreateSupportBundle", "GetRecoveryState", "StartRetention", "StartCatalogRebuild",
        ]),
        new("delete-early", ["DeleteArtifact", "DeleteArtifactCopy", "HoldArtifact", "ReleaseArtifact", "PrepareArtifactDownload", "DownloadPreparedArtifact"]),
        new("keys",
        [
            "ListKeys", "GetKeySummary", "RotateKey", "ExportKeyEscrow", "ConfirmKeyEscrow", "ImportKeyEscrow", "DeleteKey", "DownloadKeyReference",
        ]),
        new("users",
        [
            "ListUsers", "CreateUser", "GetUser", "UpdateUser", "DeleteUser", "EnableUser", "DisableUser", "SetUserRole", "ResetUserPassword", "UnlockUser",
            "ResetUserSecondFactor", "ListUserSessions", "ListUserTokens", "EndUserSessions", "CheckUserPassword", "ListAllSessions", "ListAllTokens",
            "GetRoleCapabilities", "EvaluateSignInRules", "UpdateSecuritySettings", "GetSsoSettings", "UpdateSsoSettings", "TestSsoSettings",
        ]),
        new("audit", ["ListAuditRecords", "VerifyAuditChain"]) { OwnActionsBelowWholeLog = true },
        new("own-account",
        [
            "GetCurrentUser", "SignOut", "ChangePassword", "GetSecondFactor", "StartSecondFactorEnrolment", "ConfirmSecondFactorEnrolment",
            "DisableSecondFactor", "SetCurrentUserLanguage", "ListOwnSessions", "RevokeSession", "ListOwnTokens", "CreateToken", "RevokeToken",
        ]),
    ];

    public static IReadOnlyList<string> NotShown { get; } =
    [
        "Health", "SignIn", "CompleteSignInSecondFactor", "GetSignInOptions", "StartSingleSignOn", "CompleteSingleSignOn", "CompleteStorageTargetAuthorization", "GetSetupStatus", "CompleteSetup", "CheckSetupToken", "CheckSetupPassword", "GetSetupProgress",
        "SetSetupEscrowSkipped", "SetSetupAuthenticatorRequested", "FinishSetup",
    ];

    private const UserRole ReplaceFloor = RoleFloors.ReplaceRestore;

    public static UserRole? MinimumRole(Endpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            return null;
        }

        var minimum = UserRole.Viewer;
        foreach (var data in endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>())
        {
            var required = data.Policy switch
            {
                Policies.Operate => UserRole.Operator,
                Policies.Administer => UserRole.Administrator,
                _ => UserRole.Viewer,
            };
            if (required > minimum)
            {
                minimum = required;
            }
        }

        return minimum;
    }

    public static IReadOnlyDictionary<string, UserRole?> OperationRoles(EndpointDataSource endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var result = new Dictionary<string, UserRole?>(StringComparer.Ordinal);
        foreach (var endpoint in endpoints.Endpoints)
        {
            if (endpoint.Metadata.GetMetadata<IEndpointNameMetadata>() is { } name)
            {
                result[name.EndpointName] = MinimumRole(endpoint);
            }
        }

        return result;
    }

    public static IReadOnlyList<CapabilityResult> Evaluate(IReadOnlyDictionary<string, UserRole?> operationRoles)
    {
        ArgumentNullException.ThrowIfNull(operationRoles);
        var results = new List<CapabilityResult>();
        foreach (var row in Rows)
        {
            var required = row.Operations
                .Select(o => operationRoles.TryGetValue(o, out var role) ? role ?? UserRole.Viewer : UserRole.Administrator)
                .ToList();
            if (row.Floor is { } floor)
            {
                required.Add(floor);
            }

            var answers = new Dictionary<UserRole, CapabilityAnswer>();
            foreach (var role in UserRoles.All)
            {
                var allowed = required.Count(r => role.Includes(r));
                var answer = row.Floor is { } needed && !role.Includes(needed)
                    ? CapabilityAnswer.No
                    : allowed == required.Count ? CapabilityAnswer.Yes : allowed == 0 ? CapabilityAnswer.No : CapabilityAnswer.Partly;
                if (row.OwnActionsBelowWholeLog && answer != CapabilityAnswer.No && !role.Includes(RoleFloors.WholeAuditLog))
                {
                    answer = CapabilityAnswer.OwnActions;
                }

                answers[role] = answer;
            }

            results.Add(new CapabilityResult(row.Id, answers, row.Operations));
        }

        return results;
    }
}
