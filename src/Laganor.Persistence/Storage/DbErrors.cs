using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Storage;

internal static class DbErrors
{
    public const int SqliteError = 1;
    public const int SqliteBusy = 5;
    public const int SqliteLocked = 6;
    public const int SqliteCantOpen = 14;
    public const int SqliteConstraint = 19;
    public const int SqliteConstraintPrimaryKey = 1555;
    public const int SqliteConstraintUnique = 2067;

    public static SqliteException? FindSqlite(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqlite)
            {
                return sqlite;
            }
        }

        return null;
    }

    public static bool IsUniqueViolation(Exception exception)
        => FindSqlite(exception) is { SqliteErrorCode: SqliteConstraint } sqlite
           && sqlite.SqliteExtendedErrorCode is SqliteConstraintUnique or SqliteConstraintPrimaryKey;

    public static bool IsUniqueViolationOn(Exception exception, string table, string column)
        => IsUniqueViolation(exception)
           && FindSqlite(exception)!.Message.Contains($"{table}.{column}", StringComparison.Ordinal);

    public static PersistenceException? Translate(Exception exception)
    {
        if (exception is PersistenceException)
        {
            return null;
        }

        if (exception is DbUpdateConcurrencyException)
        {
            return new PersistenceException(
                PersistenceErrors.ConcurrencyConflict,
                "The record was changed or deleted by someone else.",
                exception);
        }

        var sqlite = FindSqlite(exception);
        if (sqlite is null)
        {
            return null;
        }

        return sqlite.SqliteErrorCode switch
        {
            SqliteBusy or SqliteLocked => new PersistenceException(
                PersistenceErrors.DatabaseBusy,
                "The Laganor database stayed locked by another writer for longer than the busy timeout.",
                exception),
            SqliteCantOpen => new PersistenceException(
                PersistenceErrors.DatabaseNotInitialized,
                "The Laganor database does not exist; run the database initializer first.",
                exception),
            SqliteError when sqlite.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) => new PersistenceException(
                PersistenceErrors.DatabaseNotInitialized,
                "The Laganor database has no schema; run the database initializer first.",
                exception),
            _ => null,
        };
    }

    public static async Task<T> Guard<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (Exception ex) when (Translate(ex) is { } translated)
        {
            throw translated;
        }
    }

    public static async Task Guard(Func<Task> operation)
    {
        try
        {
            await operation().ConfigureAwait(false);
        }
        catch (Exception ex) when (Translate(ex) is { } translated)
        {
            throw translated;
        }
    }

    public static T Guard<T>(Func<T> operation)
    {
        try
        {
            return operation();
        }
        catch (Exception ex) when (Translate(ex) is { } translated)
        {
            throw translated;
        }
    }
}
