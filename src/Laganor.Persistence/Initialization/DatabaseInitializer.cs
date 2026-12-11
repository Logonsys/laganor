using System.Globalization;
using Laganor.Core.Platform;
using Laganor.Persistence.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Initialization;

public sealed record DatabaseStatus(
    string DatabasePath,
    bool Exists,
    IReadOnlyList<string> AppliedMigrations,
    IReadOnlyList<string> PendingMigrations,
    IReadOnlyList<string> UnknownMigrations)
{
    public bool IsNewerThanCode => UnknownMigrations.Count > 0;

    public bool IsCurrent => Exists && PendingMigrations.Count == 0 && UnknownMigrations.Count == 0;
}

public sealed record DatabaseInitializationResult(
    string DatabasePath,
    bool Created,
    IReadOnlyList<string> AppliedMigrations,
    string? SafetyCopyPath);

public interface IDatabaseInitializer
{
    Task<DatabaseStatus> GetStatusAsync(CancellationToken cancellationToken = default);

    Task<DatabaseInitializationResult> InitializeAsync(CancellationToken cancellationToken = default);
}

public sealed class DatabaseVersionException : PersistenceException
{
    public DatabaseVersionException()
        : this([])
    {
    }

    public DatabaseVersionException(string message)
        : base(PersistenceErrors.DatabaseNewerThanCode, message)
    {
        UnknownMigrations = [];
    }

    public DatabaseVersionException(string message, Exception innerException)
        : base(PersistenceErrors.DatabaseNewerThanCode, message, innerException)
    {
        UnknownMigrations = [];
    }

    public DatabaseVersionException(IReadOnlyList<string> unknownMigrations)
        : base(
            PersistenceErrors.DatabaseNewerThanCode,
            $"The Laganor database was migrated by a newer version of Laganor ({string.Join(", ", unknownMigrations)}); upgrade Laganor or restore an older database copy.")
    {
        UnknownMigrations = unknownMigrations;
    }

    public IReadOnlyList<string> UnknownMigrations { get; }
}

public sealed class DatabaseInitializer : IDatabaseInitializer
{
    public const string SafetyCopyMarker = ".pre-migration-";
    public const string SafetyCopyTimestampFormat = "yyyyMMdd'T'HHmmssfff'Z'";

    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly DatabaseLocation _location;
    private readonly IDataDirectoryHardening _hardening;
    private readonly TimeProvider _time;

    public DatabaseInitializer(
        IDbContextFactory<LaganorDbContext> contexts,
        DatabaseLocation location,
        IDataDirectoryHardening hardening,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(hardening);
        ArgumentNullException.ThrowIfNull(time);

        _contexts = contexts;
        _location = location;
        _hardening = hardening;
        _time = time;
    }

    public async Task<DatabaseStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_location.DatabasePath))
        {
            return new DatabaseStatus(_location.DatabasePath, Exists: false, [], [.. KnownMigrations()], []);
        }

        var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            return await StatusAsync(db, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<DatabaseInitializationResult> InitializeAsync(CancellationToken cancellationToken = default)
    {
        var path = _location.DatabasePath;
        EnsureDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException("The database path has no directory."));
        var created = !File.Exists(path);
        if (created)
        {
            using (_hardening.CreatePrivateFile(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
            }
        }

        var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            var status = await StatusAsync(db, cancellationToken).ConfigureAwait(false);
            if (status.IsNewerThanCode)
            {
                throw new DatabaseVersionException(status.UnknownMigrations);
            }

            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = WAL;", cancellationToken).ConfigureAwait(false);

            string? safetyCopy = null;
            if (status.PendingMigrations.Count > 0 && status.AppliedMigrations.Count > 0)
            {
                safetyCopy = CreateSafetyCopy(path, status.AppliedMigrations[^1]);
            }

            if (status.PendingMigrations.Count > 0)
            {
                await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
            }

            return new DatabaseInitializationResult(path, created, status.PendingMigrations, safetyCopy);
        }
    }

    private static async Task<DatabaseStatus> StatusAsync(LaganorDbContext db, CancellationToken cancellationToken)
    {
        var known = db.Database.GetMigrations().ToList();
        var applied = (await db.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false)).ToList();
        var unknown = applied.Except(known, StringComparer.Ordinal).ToList();
        var pending = known.Except(applied, StringComparer.Ordinal).ToList();
        return new DatabaseStatus(db.Database.GetDbConnection().DataSource, Exists: true, applied, pending, unknown);
    }

    private IEnumerable<string> KnownMigrations()
    {
        using var db = _contexts.CreateDbContext();
        return [.. db.Database.GetMigrations()];
    }

    private void EnsureDirectory(string directory)
    {
        if (Directory.Exists(directory))
        {
            return;
        }

        if (Path.GetDirectoryName(Path.GetFullPath(directory)) is { } parent)
        {
            Directory.CreateDirectory(parent);
        }

        _hardening.Apply(directory);
    }

    private string CreateSafetyCopy(string path, string lastAppliedMigration)
    {
        var stamp = _time.GetUtcNow().UtcDateTime.ToString(SafetyCopyTimestampFormat, CultureInfo.InvariantCulture);
        var copy = path + SafetyCopyMarker + stamp;
        using (_hardening.CreatePrivateFile(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
        }

        try
        {
            using var source = new SqliteConnection(SqliteConnectionSetup.ConnectionString(path, TimeSpan.FromSeconds(30)));
            using var destination = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = copy,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
            }.ToString());
            source.Open();
            destination.Open();
            source.BackupDatabase(destination);
            using var command = destination.CreateCommand();
            command.CommandText = "PRAGMA journal_mode = DELETE;";
            command.ExecuteNonQuery();
        }
        catch (SqliteException ex)
        {
            throw new PersistenceException(
                $"The safety copy of the Laganor database before migrating from {lastAppliedMigration} could not be written to {copy}.",
                ex);
        }

        return copy;
    }
}

public sealed class DatabaseLocation
{
    public DatabaseLocation(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        DatabasePath = Path.GetFullPath(databasePath);
    }

    public string DatabasePath { get; }
}
