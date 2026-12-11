using System.Globalization;
using Laganor.Core.Engines;

namespace Laganor.Engines.PostgreSql;

public enum ManagedService
{
    None,
    AmazonRds,
    AzureDatabase,
    CloudSql,
    AlloyDb,
}

public sealed record PostgreSqlServerInfo
{
    public const int MinimumSupportedMajor = 13;
    public const int NewestTestedMajor = 19;
    public const int ReadAllDataSinceMajor = 14;
    public const string ReadAllDataRole = "pg_read_all_data";

    public required int VersionNumber { get; init; }

    public required string Version { get; init; }

    public string VersionDescription { get; init; } = "";

    public bool IsStandby { get; init; }

    public required string CurrentUser { get; init; }

    public bool IsSuperuser { get; init; }

    public bool CanCreateRole { get; init; }

    public bool CanCreateDatabase { get; init; }

    public bool CanReplicate { get; init; }

    public bool BypassesRowLevelSecurity { get; init; }

    public bool CanReadPasswordHashes { get; init; }

    public string HotStandbyFeedback { get; init; } = "";

    public string MaxStandbyStreamingDelay { get; init; } = "";

    public bool Ssl { get; init; }

    public IReadOnlyList<string> MemberOf { get; init; } = [];

    public IReadOnlyList<string> ServiceRoles { get; init; } = [];

    public int Major => VersionNumber / 10000;

    public bool IsSupportedVersion => Major >= MinimumSupportedMajor;

    public bool IsNewerThanTested => Major > NewestTestedMajor;

    public bool ReadsAllData => IsSuperuser || (Major >= ReadAllDataSinceMajor && MemberOf.Contains(ReadAllDataRole, StringComparer.Ordinal));

    public ManagedService ManagedService => ServiceRoles switch
    {
        _ when ServiceRoles.Contains("rds_superuser", StringComparer.Ordinal) => ManagedService.AmazonRds,
        _ when ServiceRoles.Contains("azure_pg_admin", StringComparer.Ordinal) => ManagedService.AzureDatabase,
        _ when ServiceRoles.Contains("cloudsqlsuperuser", StringComparer.Ordinal) => ManagedService.CloudSql,
        _ when ServiceRoles.Contains("alloydbsuperuser", StringComparer.Ordinal) => ManagedService.AlloyDb,
        _ => ManagedService.None,
    };

    public bool StandbyConflictsPossible
        => IsStandby
           && !string.Equals(HotStandbyFeedback, "on", StringComparison.OrdinalIgnoreCase)
           && MaxStandbyStreamingDelay.Trim() != "-1";

    public static string SupportedRange => string.Create(CultureInfo.InvariantCulture, $"{MinimumSupportedMajor}-{NewestTestedMajor}");

    public IReadOnlyList<string> RoleAttributes
    {
        get
        {
            var attributes = new List<string>();
            if (IsSuperuser)
            {
                attributes.Add("superuser");
            }

            if (CanCreateRole)
            {
                attributes.Add("createrole");
            }

            if (CanCreateDatabase)
            {
                attributes.Add("createdb");
            }

            if (CanReplicate)
            {
                attributes.Add("replication");
            }

            if (BypassesRowLevelSecurity)
            {
                attributes.Add("bypassrls");
            }

            return attributes;
        }
    }

    public IReadOnlyList<string> ManagedServiceLimits
    {
        get
        {
            if (ManagedService == ManagedService.None)
            {
                return [];
            }

            var limits = new List<string> { "no-superuser" };
            if (!CanReadPasswordHashes)
            {
                limits.Add("role-passwords-not-readable");
            }

            limits.Add("no-physical-backup");
            return limits;
        }
    }

    public static string ManagedServiceId(ManagedService service) => service switch
    {
        ManagedService.AmazonRds => "amazon-rds",
        ManagedService.AzureDatabase => "azure-database",
        ManagedService.CloudSql => "cloud-sql",
        ManagedService.AlloyDb => "alloydb",
        _ => "none",
    };

    public string Summary
    {
        get
        {
            var role = IsStandby ? "standby" : "primary";
            return ManagedService == ManagedService.None ? role : $"{role}; {ManagedServiceId(ManagedService)}";
        }
    }

    public EngineEnvironment ToEngineEnvironment(string host)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PostgreSqlEnvironmentDetails.ServerVersionNumber] = VersionNumber.ToString(CultureInfo.InvariantCulture),
            [PostgreSqlEnvironmentDetails.IsStandby] = EngineSettingValues.Format(IsStandby),
            [PostgreSqlEnvironmentDetails.RoleAttributes] = string.Join(',', RoleAttributes),
            [PostgreSqlEnvironmentDetails.MemberOf] = string.Join(',', MemberOf),
            [PostgreSqlEnvironmentDetails.ManagedService] = ManagedServiceId(ManagedService),
            [PostgreSqlEnvironmentDetails.PasswordHashesReadable] = EngineSettingValues.Format(CanReadPasswordHashes),
            [PostgreSqlEnvironmentDetails.Ssl] = EngineSettingValues.Format(Ssl),
            [PostgreSqlEnvironmentDetails.HotStandbyFeedback] = HotStandbyFeedback,
            [PostgreSqlEnvironmentDetails.MaxStandbyStreamingDelay] = MaxStandbyStreamingDelay,
        };
        return new EngineEnvironment
        {
            ProductVersion = Version,
            Edition = Summary,
            MachineName = host,
            LoginName = CurrentUser,
            IsAdministrator = IsSuperuser,
            Details = details,
        };
    }
}
