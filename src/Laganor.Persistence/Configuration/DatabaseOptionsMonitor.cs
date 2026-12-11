using Laganor.Core.Configuration;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Settings;
using Laganor.Persistence.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Laganor.Persistence.Configuration;

public sealed class DatabaseOptionsMonitor : IOptionsMonitor<LaganorOptions>, IDisposable
{
    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _reload = new(1, 1);
    private readonly List<Listener> _listeners = [];
    private LaganorOptions? _current;
    private long _generation;

    public DatabaseOptionsMonitor(IDbContextFactory<LaganorDbContext> contexts)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        _contexts = contexts;
    }

    public LaganorOptions CurrentValue
    {
        get
        {
            lock (_gate)
            {
                if (_current is not null)
                {
                    return _current;
                }
            }

            var loaded = DbErrors.Guard(LoadSynchronously);
            lock (_gate)
            {
                _current ??= loaded;
                return _current;
            }
        }
    }

    public long Generation
    {
        get
        {
            lock (_gate)
            {
                return _generation;
            }
        }
    }

    public LaganorOptions Get(string? name) => CurrentValue;

    public void Dispose() => _reload.Dispose();

    public IDisposable? OnChange(Action<LaganorOptions, string?> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);

        var registration = new Listener(this, listener);
        lock (_gate)
        {
            _listeners.Add(registration);
        }

        return registration;
    }

    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        await _reload.WaitAsync(cancellationToken).ConfigureAwait(false);
        LaganorOptions loaded;
        Listener[] listeners;
        try
        {
            loaded = await DbErrors.Guard(() => LoadAsync(cancellationToken)).ConfigureAwait(false);
            lock (_gate)
            {
                _current = loaded;
                _generation++;
                listeners = [.. _listeners];
            }
        }
        finally
        {
            _reload.Release();
        }

        foreach (var listener in listeners)
        {
            listener.Invoke(loaded);
        }
    }

    internal void Invalidate()
    {
        lock (_gate)
        {
            _current = null;
        }
    }

    internal async Task NotifyChangedAsync()
    {
        try
        {
            await ReloadAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (PersistenceException)
        {
            Invalidate();
        }
    }

    private LaganorOptions LoadSynchronously()
    {
        using var db = _contexts.CreateDbContext();
        var profiles = db.ServerProfiles.AsNoTracking().OrderBy(p => p.NormalizedName).ThenBy(p => p.Id).ToList();
        var settings = db.Settings.AsNoTracking().ToList();
        var jobs = db.BackupJobs.AsNoTracking().ToList();
        return Build(profiles, settings, jobs);
    }

    private async Task<LaganorOptions> LoadAsync(CancellationToken cancellationToken)
    {
        var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            var profiles = await db.ServerProfiles.AsNoTracking()
                .OrderBy(p => p.NormalizedName)
                .ThenBy(p => p.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var settings = await db.Settings.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            var jobs = await db.BackupJobs.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            return Build(profiles, settings, jobs);
        }
    }

    private static LaganorOptions Build(List<ServerProfileEntity> profiles, List<SettingEntity> settings, List<BackupJobEntity> jobs)
    {
        var bySource = jobs.ToLookup(j => j.SourceId, StringComparer.Ordinal);
        var options = new LaganorOptions
        {
            Servers = [.. profiles.Select(p => ServerProfileMapping.ToProfile(p, bySource[p.Id]))],
        };

        foreach (var row in settings)
        {
            if (SettingsSections.Find(row.Section) is { } section)
            {
                section.ApplyTo(options, section.ReadDocument(row.Document, row.SchemaVersion));
            }
        }

        return options;
    }

    private void Remove(Listener listener)
    {
        lock (_gate)
        {
            _listeners.Remove(listener);
        }
    }

    private sealed class Listener(DatabaseOptionsMonitor owner, Action<LaganorOptions, string?> callback) : IDisposable
    {
        public void Invoke(LaganorOptions options) => callback(options, Options.DefaultName);

        public void Dispose() => owner.Remove(this);
    }
}
