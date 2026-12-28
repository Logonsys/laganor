using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Laganor.Engines.SqlServer;

internal readonly record struct SqlErrorInfo(int Number, string Message);

internal static partial class SqlErrors
{
    public const int PercentProcessed = 3211;
    public const int CompressionNotSupported = 1844;
    public const int BackupHasNoChecksum = 3187;
    public const int Timeout = -2;
    public const int CheckNotPermitted = 7983;
    public const byte ConnectionEndingClass = 20;

    private static readonly int[] _permissionErrors = [262, 229, 300, 916, 911];
    private static readonly int[] _removalPermissionErrors = [3701, 5011];
    private static readonly int[] _deviceErrors = [3201, 3202, 3203, 3271, 3634];

    public static IReadOnlyList<SqlErrorInfo> Describe(SqlException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return [.. exception.Errors.Cast<SqlError>().Select(e => new SqlErrorInfo(e.Number, e.Message))];
    }

    public static bool Contains(SqlException exception, int number)
        => exception.Errors.Cast<SqlError>().Any(e => e.Number == number);

    public static bool EndsConnection(Exception exception)
        => exception is SqlException sql && (sql.Class >= ConnectionEndingClass || sql.Errors.Cast<SqlError>().Any(e => e.Class >= ConnectionEndingClass));

    public static bool IsPermissionError(IEnumerable<SqlErrorInfo> errors)
        => errors.Any(e => _permissionErrors.Contains(e.Number));

    public static bool IsRemovalRefused(IEnumerable<SqlErrorInfo> errors)
        => errors.Any(e => _removalPermissionErrors.Contains(e.Number) || _permissionErrors.Contains(e.Number));

    public static bool TryParsePercent(int number, string? message, out int percent)
    {
        percent = 0;
        if (number != PercentProcessed || string.IsNullOrEmpty(message))
        {
            return false;
        }

        var match = LeadingNumber().Match(message);
        if (!match.Success || !int.TryParse(match.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            return false;
        }

        percent = Math.Clamp(value, 0, 100);
        return true;
    }

    public static SqlErrorInfo PrimaryDeviceError(IReadOnlyList<SqlErrorInfo> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (errors.Count == 0)
        {
            return new SqlErrorInfo(0, "");
        }

        foreach (var error in errors)
        {
            if (_deviceErrors.Contains(error.Number) && OperatingSystemError(error.Message) != 0)
            {
                return error;
            }
        }

        return errors.FirstOrDefault(e => _deviceErrors.Contains(e.Number), errors[0]);
    }

    public static int OperatingSystemError(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return 0;
        }

        var match = OperatingSystemErrorPattern().Match(message);
        return match.Success && int.TryParse(match.Groups["code"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var code)
            ? code
            : 0;
    }

    [GeneratedRegex(@"\d{1,3}", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingNumber();

    [GeneratedRegex(@"error\s+'?(?<code>\d{1,5})\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OperatingSystemErrorPattern();
}
