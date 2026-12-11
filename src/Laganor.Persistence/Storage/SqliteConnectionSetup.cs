using System.Data.Common;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Laganor.Persistence.Storage;

internal static class SqliteConnectionSetup
{
    public const string Synchronous = "FULL";

    public static string ConnectionString(string databasePath, TimeSpan busyTimeout, bool create = false)
        => new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            ForeignKeys = true,
            Pooling = true,
            DefaultTimeout = CommandTimeoutSeconds(busyTimeout),
        }.ToString();

    public static void Configure(DbContextOptionsBuilder builder, string databasePath, TimeSpan busyTimeout)
    {
        builder.UseSqlite(
            ConnectionString(databasePath, busyTimeout),
            sqlite => sqlite.CommandTimeout(CommandTimeoutSeconds(busyTimeout)));
        builder.AddInterceptors(new PragmaInterceptor(busyTimeout));
    }

    public static int CommandTimeoutSeconds(TimeSpan busyTimeout)
        => Math.Max(1, (int)Math.Ceiling(busyTimeout.TotalSeconds));

    public static string PragmaText(TimeSpan busyTimeout)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"PRAGMA busy_timeout = {(long)busyTimeout.TotalMilliseconds}; PRAGMA synchronous = {Synchronous};");

    private sealed class PragmaInterceptor(TimeSpan busyTimeout) : DbConnectionInterceptor
    {
        private readonly string _pragmas = PragmaText(busyTimeout);

        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            using var command = connection.CreateCommand();
            command.CommandText = _pragmas;
            command.ExecuteNonQuery();
        }

        public override async Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = _pragmas;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
