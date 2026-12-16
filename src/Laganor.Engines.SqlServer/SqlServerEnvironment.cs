using System.Globalization;
using System.Text.RegularExpressions;
using Laganor.Core.Engines;

namespace Laganor.Engines.SqlServer;

public sealed record SqlServerEnvironment
{
    public const int ExpressEngineEdition = 4;

    public required string MachineName { get; init; }

    public required string Edition { get; init; }

    public int EngineEdition { get; init; }

    public required string ProductVersion { get; init; }

    public required string LoginName { get; init; }

    public bool IsSysAdmin { get; init; }

    public bool MayVerifyBackups { get; init; }

    public string? DefaultDomain { get; init; }

    public string? ServiceAccount { get; init; }

    public string? HostPlatform { get; init; }

    public string? InstanceName { get; init; }

    public string? ClientAddress { get; init; }

    public bool IsClustered { get; init; }

    public string ServiceName => string.IsNullOrWhiteSpace(InstanceName) ? "MSSQLSERVER" : "MSSQL$" + InstanceName.Trim();

    public bool IsExpress => EngineEdition == ExpressEngineEdition;

    public bool IsWeb => Edition.Contains("Web", StringComparison.OrdinalIgnoreCase);

    public int? MajorVersion
        => int.TryParse(ProductVersion.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) ? major : null;

    public bool SupportsBackupCompression => !IsExpress && !IsWeb;

    public bool SupportsBackupEncryption => !IsExpress && !IsWeb;

    public bool SupportsBackupToS3 => MajorVersion is >= SqlServer2022MajorVersion && !IsExpress;

    public const int SqlServer2022MajorVersion = 16;

    public ServerPlatform Platform => HostPlatform switch
    {
        null => ServerPlatform.Unknown,
        _ when HostPlatform.Equals("Linux", StringComparison.OrdinalIgnoreCase) => ServerPlatform.Linux,
        _ when HostPlatform.Equals("Windows", StringComparison.OrdinalIgnoreCase) => ServerPlatform.Windows,
        _ => ServerPlatform.Unknown,
    };

    public bool? InContainer => Platform == ServerPlatform.Linux ? SqlServerProduct.LooksLikeContainerId(MachineName) : Platform == ServerPlatform.Windows ? false : null;

    public EngineEnvironment ToEngineEnvironment()
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SqlServerEnvironmentDetails.EngineEdition] = EngineEdition.ToString(CultureInfo.InvariantCulture),
            [SqlServerEnvironmentDetails.SupportsBackupCompression] = EngineSettingValues.Format(SupportsBackupCompression),
        };
        if (!string.IsNullOrWhiteSpace(DefaultDomain))
        {
            details[SqlServerEnvironmentDetails.DefaultDomain] = DefaultDomain;
        }

        details[EngineEnvironmentDetails.ServiceName] = ServiceName;
        details[EngineEnvironmentDetails.Clustered] = EngineSettingValues.Format(IsClustered);
        if (!string.IsNullOrWhiteSpace(ClientAddress))
        {
            details[EngineEnvironmentDetails.ClientAddress] = ClientAddress.Trim();
        }

        return new EngineEnvironment
        {
            ProductVersion = ProductVersion,
            Edition = Edition,
            MachineName = MachineName,
            LoginName = LoginName,
            IsAdministrator = IsSysAdmin,
            ServiceAccount = ServiceAccount,
            Domain = DefaultDomain,
            Platform = Platform,
            InContainer = InContainer,
            Details = details,
        };
    }
}

public static partial class SqlServerProduct
{
    private static readonly Dictionary<int, string> _years = new()
    {
        [11] = "2012",
        [12] = "2014",
        [13] = "2016",
        [14] = "2017",
        [15] = "2019",
        [16] = "2022",
        [17] = "2025",
    };

    public static string? Name(string? version, string? edition)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var dot = version.IndexOf('.', StringComparison.Ordinal);
        var major = int.TryParse(dot < 0 ? version : version[..dot], NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;
        var name = _years.TryGetValue(major, out var year) ? "SQL Server " + year : "SQL Server";
        var shortEdition = ShortEdition(edition);
        return shortEdition.Length == 0 ? name : name + " " + shortEdition;
    }

    public static string ShortEdition(string? edition)
    {
        if (string.IsNullOrWhiteSpace(edition))
        {
            return "";
        }

        var text = edition;
        var bracket = text.IndexOf('(', StringComparison.Ordinal);
        if (bracket > 0)
        {
            text = text[..bracket];
        }

        text = text.Trim();
        if (text.EndsWith(" Edition", StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^" Edition".Length];
        }

        return text.Trim();
    }

    public static string? RecoveryModel(string? description) => description?.Trim().ToUpperInvariant() switch
    {
        "FULL" => "full",
        "SIMPLE" => "simple",
        "BULK_LOGGED" => "bulk-logged",
        null or "" => null,
        _ => description.Trim().ToLowerInvariant(),
    };

    public static bool LooksLikeContainerId(string? machineName)
        => machineName is not null && ContainerIdPattern().IsMatch(machineName);

    [GeneratedRegex("^[0-9a-f]{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex ContainerIdPattern();
}
