using Laganor.Persistence.Configuration;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Settings;

public interface ISettingsRepository
{
    Task<VersionedValue<T>> GetAsync<T>(SettingsSection<T> section, CancellationToken cancellationToken = default)
        where T : class, new();

    Task<VersionedValue<T>> UpdateAsync<T>(
        SettingsSection<T> section,
        T value,
        long expectedVersion,
        CancellationToken cancellationToken = default)
        where T : class, new();
}

public sealed class SettingsRepository : ISettingsRepository
{
    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly DatabaseOptionsMonitor _options;
    private readonly TimeProvider _time;

    public SettingsRepository(IDbContextFactory<LaganorDbContext> contexts, DatabaseOptionsMonitor options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);

        _contexts = contexts;
        _options = options;
        _time = time;
    }

    public Task<VersionedValue<T>> GetAsync<T>(SettingsSection<T> section, CancellationToken cancellationToken = default)
        where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(section);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var row = await db.Settings.AsNoTracking()
                    .SingleOrDefaultAsync(s => s.Section == section.Name, cancellationToken)
                    .ConfigureAwait(false);
                return row is null
                    ? new VersionedValue<T>(new T(), 0, null)
                    : new VersionedValue<T>(section.Read(row.Document, row.SchemaVersion), row.Version, row.UpdatedUtc);
            }
        });
    }

    public async Task<VersionedValue<T>> UpdateAsync<T>(
        SettingsSection<T> section,
        T value,
        long expectedVersion,
        CancellationToken cancellationToken = default)
        where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(section);
        ArgumentNullException.ThrowIfNull(value);
        Validation.ThrowIfAny(section.ValidateValue(value));

        var stored = await DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var row = await db.Settings.SingleOrDefaultAsync(s => s.Section == section.Name, cancellationToken)
                    .ConfigureAwait(false);
                var current = row?.Version ?? 0;
                if (current != expectedVersion)
                {
                    throw Conflict(section.Name, expectedVersion, current);
                }

                if (row is null)
                {
                    row = new SettingEntity { Section = section.Name };
                    db.Settings.Add(row);
                }

                row.SchemaVersion = section.SchemaVersion;
                row.Document = section.WriteDocument(value);
                row.UpdatedUtc = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
                row.Version = expectedVersion + 1;
                try
                {
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
                {
                    throw new PersistenceException(
                        PersistenceErrors.ConcurrencyConflict,
                        $"The settings section '{section.Name}' was created by someone else at the same time.",
                        ex);
                }

                return new VersionedValue<T>(section.Clone(value), row.Version, row.UpdatedUtc);
            }
        }).ConfigureAwait(false);

        await _options.NotifyChangedAsync().ConfigureAwait(false);
        return stored;
    }

    private static PersistenceException Conflict(string section, long expected, long actual)
        => new(
            PersistenceErrors.ConcurrencyConflict,
            $"The settings section '{section}' was changed by someone else (expected version {expected}, found {actual}).");
}
