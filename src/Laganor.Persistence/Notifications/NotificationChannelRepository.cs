using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Auditing;
using Laganor.Core.Notifications;
using Laganor.Core.Secrets;
using Laganor.Core.Secrets.External;
using Laganor.Persistence.Settings;
using Laganor.Persistence.Storage;
using Laganor.Persistence.Targets;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Notifications;

public sealed record StoredNotificationChannel(NotificationChannel Channel, long Version, DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc);

public interface INotificationChannelRepository : INotificationChannelStore
{
    Task<IReadOnlyList<StoredNotificationChannel>> ListStoredAsync(CancellationToken cancellationToken = default);

    Task<StoredNotificationChannel?> GetStoredAsync(string id, CancellationToken cancellationToken = default);

    Task<StoredNotificationChannel> CreateAsync(
        NotificationChannel channel,
        IReadOnlyDictionary<string, string>? secrets = null,
        string? actorName = null,
        CancellationToken cancellationToken = default);

    Task<StoredNotificationChannel> UpdateAsync(
        NotificationChannel channel,
        long expectedVersion,
        IReadOnlyDictionary<string, string>? secrets = null,
        string? actorName = null,
        CancellationToken cancellationToken = default);

    Task<StoredNotificationChannel> SetEnabledAsync(
        string id,
        bool enabled,
        long expectedVersion,
        string? actorName = null,
        CancellationToken cancellationToken = default);

    Task DeleteAsync(string id, long expectedVersion, string? actorName = null, CancellationToken cancellationToken = default);

    IReadOnlyList<string> StoredSecrets(NotificationChannel channel);

    IReadOnlyList<string> SecretFields(NotificationChannel channel);

    ExternalSecretReference? ReferenceOf(NotificationChannel channel, string field);
}

public sealed class NotificationChannelRepository : INotificationChannelRepository
{
    public const int MaxSecretLength = 4096;

    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly INotificationProviderRegistry _providers;
    private readonly ISecretStore _secrets;
    private readonly IAuditRecorder _audit;
    private readonly TimeProvider _time;

    public NotificationChannelRepository(
        IDbContextFactory<LaganorDbContext> contexts,
        INotificationProviderRegistry providers,
        ISecretStore secrets,
        IAuditRecorder audit,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(time);
        _contexts = contexts;
        _providers = providers;
        _secrets = secrets;
        _audit = audit;
        _time = time;
    }

    public async Task<IReadOnlyList<NotificationChannel>> ListAsync(CancellationToken cancellationToken = default)
        => [.. (await ListStoredAsync(cancellationToken).ConfigureAwait(false)).Select(s => s.Channel)];

    public async Task<NotificationChannel?> GetAsync(string id, CancellationToken cancellationToken = default)
        => (await GetStoredAsync(id, cancellationToken).ConfigureAwait(false))?.Channel;

    public Task<IReadOnlyList<StoredNotificationChannel>> ListStoredAsync(CancellationToken cancellationToken = default)
        => DbErrors.Guard<IReadOnlyList<StoredNotificationChannel>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var rows = await db.NotificationChannels.AsNoTracking().OrderBy(c => c.NormalizedName).ToListAsync(cancellationToken).ConfigureAwait(false);
                return [.. rows.Select(ToStored)];
            }
        });

    public Task<StoredNotificationChannel?> GetStoredAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var row = await db.NotificationChannels.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
                return row is null ? null : ToStored(row);
            }
        });
    }

    public async Task<StoredNotificationChannel> CreateAsync(
        NotificationChannel channel,
        IReadOnlyDictionary<string, string>? secrets = null,
        string? actorName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var given = secrets ?? new Dictionary<string, string>(StringComparer.Ordinal);
        Validation.ThrowIfAny([.. Validate(channel), .. ValidateSecrets(channel, given, StoredSecrets(channel))]);

        var stored = await DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var now = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
                var entity = new NotificationChannelEntity { CreatedUtc = now, UpdatedUtc = now, Version = 1 };
                CopyTo(channel, entity);
                if (await db.NotificationChannels.AnyAsync(c => c.Id == entity.Id, cancellationToken).ConfigureAwait(false))
                {
                    throw AlreadyExists(entity.Id);
                }

                await EnsureUniqueNameAsync(db, entity, cancellationToken).ConfigureAwait(false);
                db.NotificationChannels.Add(entity);
                await SaveAsync(db, entity, cancellationToken).ConfigureAwait(false);
                return ToStored(entity);
            }
        }).ConfigureAwait(false);

        StoreSecrets(stored.Channel, given);
        await RecordAsync(AuditActions.NotificationChannelCreated, stored.Channel, actorName, given.Keys, cancellationToken).ConfigureAwait(false);
        return stored;
    }

    public async Task<StoredNotificationChannel> UpdateAsync(
        NotificationChannel channel,
        long expectedVersion,
        IReadOnlyDictionary<string, string>? secrets = null,
        string? actorName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var given = secrets ?? new Dictionary<string, string>(StringComparer.Ordinal);
        Validation.ThrowIfAny([.. Validate(channel), .. ValidateSecrets(channel, given, StoredSecrets(channel))]);

        bool? enabledChange = null;
        var stored = await DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = await LoadForWriteAsync(db, channel.Id, expectedVersion, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(entity.Kind, channel.Kind, StringComparison.Ordinal))
                {
                    throw new PersistenceValidationException([new ValidationError("kind", ValidationCodes.Immutable)]);
                }

                if (entity.Enabled != channel.Enabled)
                {
                    enabledChange = channel.Enabled;
                }

                CopyTo(channel, entity);
                entity.UpdatedUtc = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
                entity.Version = expectedVersion + 1;
                await EnsureUniqueNameAsync(db, entity, cancellationToken).ConfigureAwait(false);
                await SaveAsync(db, entity, cancellationToken).ConfigureAwait(false);
                return ToStored(entity);
            }
        }).ConfigureAwait(false);

        StoreSecrets(stored.Channel, given);
        await RecordAsync(AuditActions.NotificationChannelUpdated, stored.Channel, actorName, given.Keys, cancellationToken).ConfigureAwait(false);
        if (enabledChange is { } enabled)
        {
            await RecordAsync(
                    enabled ? AuditActions.NotificationChannelEnabled : AuditActions.NotificationChannelDisabled,
                    stored.Channel,
                    actorName,
                    [],
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return stored;
    }

    public async Task<StoredNotificationChannel> SetEnabledAsync(
        string id,
        bool enabled,
        long expectedVersion,
        string? actorName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        var stored = await DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = await LoadForWriteAsync(db, id, expectedVersion, cancellationToken).ConfigureAwait(false);
                entity.Enabled = enabled;
                entity.UpdatedUtc = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
                entity.Version = expectedVersion + 1;
                await SaveAsync(db, entity, cancellationToken).ConfigureAwait(false);
                return ToStored(entity);
            }
        }).ConfigureAwait(false);

        await RecordAsync(
                enabled ? AuditActions.NotificationChannelEnabled : AuditActions.NotificationChannelDisabled,
                stored.Channel,
                actorName,
                [],
                cancellationToken)
            .ConfigureAwait(false);
        return stored;
    }

    public async Task DeleteAsync(string id, long expectedVersion, string? actorName = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        var deleted = await DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = await LoadForWriteAsync(db, id, expectedVersion, cancellationToken).ConfigureAwait(false);
                var channel = ToChannel(entity);
                db.NotificationChannels.Remove(entity);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return channel;
            }
        }).ConfigureAwait(false);

        foreach (var name in SecretFields(deleted))
        {
            _secrets.Delete(NotificationSecretNames.For(deleted.Id, name));
        }

        await RecordAsync(AuditActions.NotificationChannelDeleted, deleted, actorName, [], cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<string> StoredSecrets(NotificationChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return [.. SecretFields(channel).Where(name => _secrets.Exists(NotificationSecretNames.For(channel.Id, name)))];
    }

    public ExternalSecretReference? ReferenceOf(NotificationChannel channel, string field)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(field);
        return (_secrets as IExternalSecretReferences)?.Find(NotificationSecretNames.For(channel.Id, field));
    }

    public IReadOnlyList<string> SecretFields(NotificationChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return _providers.TryResolve(channel.Kind, out var provider) ? provider.SecretNames : [];
    }

    private List<ValidationError> Validate(NotificationChannel channel)
        => [.. _providers.Validate(channel).Select(d => new ValidationError(d.Field ?? "channel", d.Code))];

    private List<ValidationError> ValidateSecrets(NotificationChannel channel, IReadOnlyDictionary<string, string> given, IReadOnlyList<string> existing)
    {
        var errors = new List<ValidationError>();
        if (!_providers.TryResolve(channel.Kind, out var provider))
        {
            return errors;
        }

        foreach (var (name, value) in given)
        {
            var field = "secrets." + name;
            if (!provider.SecretNames.Contains(name, StringComparer.Ordinal))
            {
                errors.Add(new ValidationError(field, NotificationErrors.SettingInvalid));
            }
            else if (string.IsNullOrEmpty(value) || value.Length > MaxSecretLength || value.Any(char.IsControl))
            {
                errors.Add(new ValidationError(field, string.IsNullOrEmpty(value) ? NotificationErrors.SettingRequired : NotificationErrors.SettingInvalid));
            }
            else if (provider.ValidateSecret(channel, name, value) is { } problem)
            {
                errors.Add(new ValidationError(field, problem.Code));
            }
        }

        foreach (var required in provider.Description.Fields.Where(f => f.IsSecret && f.Required))
        {
            if (!given.ContainsKey(required.Name) && !existing.Contains(required.Name, StringComparer.Ordinal))
            {
                errors.Add(new ValidationError("secrets." + required.Name, NotificationErrors.SettingRequired));
            }
        }

        return errors;
    }

    private void StoreSecrets(NotificationChannel channel, IReadOnlyDictionary<string, string> given)
    {
        foreach (var (name, value) in given)
        {
            _secrets.SetString(NotificationSecretNames.For(channel.Id, name), value);
        }
    }

    private static async Task<NotificationChannelEntity> LoadForWriteAsync(
        LaganorDbContext db,
        string id,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        var entity = await db.NotificationChannels.SingleOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false)
            ?? throw new PersistenceException(PersistenceErrors.NotFound, $"Notification channel '{id}' does not exist.");
        if (entity.Version != expectedVersion)
        {
            throw new PersistenceException(
                PersistenceErrors.ConcurrencyConflict,
                $"Notification channel '{id}' was changed by someone else (expected version {expectedVersion}, found {entity.Version}).");
        }

        return entity;
    }

    private static async Task EnsureUniqueNameAsync(LaganorDbContext db, NotificationChannelEntity entity, CancellationToken cancellationToken)
    {
        if (await db.NotificationChannels.AnyAsync(c => c.NormalizedName == entity.NormalizedName && c.Id != entity.Id, cancellationToken)
                .ConfigureAwait(false))
        {
            throw DuplicateName(entity.Id);
        }
    }

    private static async Task SaveAsync(LaganorDbContext db, NotificationChannelEntity entity, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolationOn(ex, LaganorDbContext.NotificationChannelsTable, "normalized_name"))
        {
            throw DuplicateName(entity.Id, ex);
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolationOn(ex, LaganorDbContext.NotificationChannelsTable, "id"))
        {
            throw AlreadyExists(entity.Id, ex);
        }
    }

    private async Task RecordAsync(string action, NotificationChannel channel, string? actorName, IEnumerable<string> secretsChanged, CancellationToken cancellationToken)
    {
        var detail = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["kind"] = channel.Kind,
            ["name"] = channel.Name,
            ["enabled"] = channel.Enabled ? "true" : "false",
        };
        var changed = string.Join(",", secretsChanged.Order(StringComparer.Ordinal));
        if (changed.Length > 0)
        {
            detail["secretsChanged"] = changed;
        }

        await _audit.RecordAsync(
                new AuditEvent(action)
                {
                    ActorName = actorName,
                    TargetType = AuditTargetTypes.NotificationChannel,
                    TargetId = channel.Id,
                    Detail = detail,
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal static void CopyTo(NotificationChannel channel, NotificationChannelEntity entity)
    {
        entity.Id = channel.Id;
        entity.Name = channel.Name.Trim();
        entity.NormalizedName = StorageTargetMapping.NormalizeName(channel.DisplayName);
        entity.Kind = channel.Kind;
        entity.Settings = channel.Settings.ToJsonString();
        entity.Enabled = channel.Enabled;
        entity.Language = channel.Language;
        entity.Events = JsonSerializer.Serialize(channel.Events);
        entity.SourceIds = channel.SourceIds is null ? null : JsonSerializer.Serialize(channel.SourceIds);
    }

    internal static NotificationChannel ToChannel(NotificationChannelEntity entity) => new()
    {
        Id = entity.Id,
        Name = entity.Name,
        Kind = entity.Kind,
        Settings = JsonNode.Parse(entity.Settings) as JsonObject ?? [],
        Enabled = entity.Enabled,
        Language = entity.Language,
        Events = JsonSerializer.Deserialize<List<string>>(entity.Events) ?? [],
        SourceIds = entity.SourceIds is null ? null : JsonSerializer.Deserialize<List<string>>(entity.SourceIds),
    };

    private static StoredNotificationChannel ToStored(NotificationChannelEntity entity)
        => new(ToChannel(entity), entity.Version, entity.CreatedUtc, entity.UpdatedUtc);

    private static PersistenceException AlreadyExists(string id, Exception? inner = null)
        => new(PersistenceErrors.AlreadyExists, $"A notification channel with id '{id}' already exists.", inner);

    private static PersistenceException DuplicateName(string id, Exception? inner = null)
        => new(PersistenceErrors.DuplicateName, $"Another notification channel already uses the display name of '{id}'.", inner);
}
