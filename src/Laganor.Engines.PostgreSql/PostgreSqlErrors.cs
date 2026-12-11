using System.Net.Sockets;
using System.Security.Authentication;
using Laganor.Core.Engines;
using Npgsql;

namespace Laganor.Engines.PostgreSql;

public static class PostgreSqlErrors
{
    public const string InvalidPassword = "28P01";
    public const string InvalidAuthorization = "28000";
    public const string InvalidCatalogName = "3D000";
    public const string InsufficientPrivilege = "42501";
    public const string DuplicateDatabase = "42P04";
    public const string DuplicateObject = "42710";
    public const string LockNotAvailable = "55P03";
    public const string SerializationFailure = "40001";
    public const string InvalidParameterValue = "22023";

    public static string CodeOf(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            EngineOperationException engine => engine.Code,
            PostgresException postgres => CodeOf(postgres.SqlState, postgres.MessageText),
            _ when Find<AuthenticationException>(exception) is not null => PostgreSqlErrorCodes.TlsFailed,
            NpgsqlException npgsql when npgsql.Message.Contains("SSL", StringComparison.OrdinalIgnoreCase) => PostgreSqlErrorCodes.TlsFailed,
            _ when Find<SocketException>(exception) is not null || Find<TimeoutException>(exception) is not null => PostgreSqlErrorCodes.ConnectionFailed,
            NpgsqlException => PostgreSqlErrorCodes.ConnectionFailed,
            _ => PostgreSqlErrorCodes.ToolFailed,
        };
    }

    public static string CodeOf(string? sqlState, string? message) => sqlState switch
    {
        InvalidPassword => PostgreSqlErrorCodes.AuthenticationFailed,
        InvalidAuthorization when message?.Contains("pg_hba.conf", StringComparison.OrdinalIgnoreCase) == true => PostgreSqlErrorCodes.ConnectionRejected,
        InvalidAuthorization => PostgreSqlErrorCodes.AuthenticationFailed,
        InvalidCatalogName => PostgreSqlErrorCodes.DatabaseNotFound,
        InsufficientPrivilege => PostgreSqlErrorCodes.PermissionDenied,
        LockNotAvailable => PostgreSqlErrorCodes.LockTimeout,
        _ => PostgreSqlErrorCodes.ToolFailed,
    };

    public static Exception Translate(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            EngineOperationException => exception,
            OperationCanceledException => exception,
            ArgumentException => exception,
            PostgresException or NpgsqlException or SocketException or TimeoutException or AuthenticationException or IOException
                => new EngineOperationException(CodeOf(exception), exception.Message, exception),
            _ => exception,
        };
    }

    private static T? Find<T>(Exception exception)
        where T : Exception
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is T match)
            {
                return match;
            }
        }

        return null;
    }
}
