using System.Text.Json.Nodes;
using Laganor.Core.Auditing;
using Laganor.Core.Secrets;
using Laganor.Core.Secrets.External;
using Laganor.Persistence.Settings;
using Laganor.Persistence.Storage;
using Laganor.Persistence.Targets;
using Microsoft.EntityFrameworkCore;

namespace Laganor.Persistence.Secrets;

public sealed record StoredSecretSource(SecretSource Source, long Version, DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc);

public interface ISecretSourceRepository : IExternalSecretDirectory
{
    Task<IReadOnlyList<StoredSecretSource>> ListStoredAsync(CancellationToken cancellationToken = default);

    Task<StoredSecretSource?> GetStoredAsync(string id, CancellationToken cancellationToken = default);

    Task<StoredSecretSource> CreateAsync(
        SecretSource source,
        IReadOnlyDictionary<string, string>? secrets = null,
        string? actorName = null,
        CancellationToken cancellationToken = default);

    Task<StoredSecretSource> UpdateAsync(
        SecretSource source,
        long expectedVersion,
        IReadOnlyDictionary<string, string>? secrets = null,
        string? actorName = null,
        CancellationToken cancellationToken = default);

    Task DeleteAsync(string id, long expectedVersion, string? actorName = null, CancellationToken cancellationToken = default);

    IReadOnlyList<string> StoredSecrets(SecretSource source);

    IReadOnlyList<string> SecretFields(SecretSource source);

    string? StoredCredential(string sourceId, string field);

    IReadOnlyList<SecretSourceDiagnostic> ValidateSecrets(SecretSource source, IReadOnlyDictionary<string, string> given, IReadOnlyList<string> existing);

    void Reload();
}

public sealed class SecretSourceRepository : ISecretSourceRepository
{
    public const int MaxSecretLength = 16 * 1024;

    private readonly IDbContextFactory<LaganorDbContext> _contexts;
    private readonly ISecretSourceProviderRegistry _providers;
    private readonly ISecretStore _vault;
    private readonly Func<IAuditRecorder> _audit;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private Snapshot? _snapshot;

    public SecretSourceRepository(
        IDbContextFactory<LaganorDbContext> contexts,
        ISecretSourceProviderRegistry providers,
        ISecretStore vault,
        Func<IAuditRecorder> audit,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(time);
        _contexts = contexts;
        _providers = providers;
        _vault = vault;
        _audit = audit;
        _time = time;
    }

    public ExternalSecretReference? FindReference(string secretName)
    {
        ArgumentNullException.ThrowIfNull(secretName);
        return Current().References.GetValueOrDefault(secretName);
    }

    public SecretSource? FindSource(string sourceId)
    {
        ArgumentNullException.ThrowIfNull(sourceId);
        return Current().Sources.GetValueOrDefault(sourceId)?.Clone();
    }

    public IReadOnlyList<ExternalSecretReference> References() => [.. Current().References.Values.OrderBy(r => r.SecretName, StringComparer.Ordinal)];

    public void SetReference(ExternalSecretReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        SecretNames.Validate(reference.SecretName);
        Validation.ThrowIfAny(ValidateReference(reference));
        DbErrors.Guard(() =>
        {
            using var db = _contexts.CreateDbContext();
            if (!db.SecretSources.Any(s => s.Id == reference.SourceId))
            {
                throw new PersistenceValidationException([new ValidationError("sourceId", SecretSourceErrors.SourceUnknown)]);
            }

            var now = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
            var entity = db.SecretReferences.SingleOrDefault(r => r.SecretName == reference.SecretName);
            if (entity is null)
            {
                db.SecretReferences.Add(new SecretReferenceEntity
                {
                    SecretName = reference.SecretName,
                    SourceId = reference.SourceId,
                    Path = reference.Path,
                    Field = reference.Field,
                    UpdatedUtc = now,
                    Version = 1,
                });
            }
            else
            {
                entity.SourceId = reference.SourceId;
                entity.Path = reference.Path;
                entity.Field = reference.Field;
                entity.UpdatedUtc = now;
                entity.Version++;
            }

            db.SaveChanges();
            return true;
        });
        Reload();
    }

    public bool RemoveReference(string secretName)
    {
        ArgumentNullException.ThrowIfNull(secretName);
        if (!Current().References.ContainsKey(secretName))
        {
            return false;
        }

        var removed = DbErrors.Guard(() =>
        {
            using var db = _contexts.CreateDbContext();
            return db.SecretReferences.Where(r => r.SecretName == secretName).ExecuteDelete() > 0;
        });
        Reload();
        return removed;
    }

    public bool MoveReference(string fromSecretName, string toSecretName)
    {
        ArgumentNullException.ThrowIfNull(fromSecretName);
        ArgumentNullException.ThrowIfNull(toSecretName);
        SecretNames.Validate(toSecretName);
        var moved = DbErrors.Guard(() =>
        {
            using var db = _contexts.CreateDbContext();
            var entity = db.SecretReferences.AsNoTracking().SingleOrDefault(r => r.SecretName == fromSecretName);
            if (entity is null)
            {
                return false;
            }

            db.SecretReferences.Where(r => r.SecretName == toSecretName || r.SecretName == fromSecretName).ExecuteDelete();
            db.SecretReferences.Add(new SecretReferenceEntity
            {
                SecretName = toSecretName,
                SourceId = entity.SourceId,
                Path = entity.Path,
                Field = entity.Field,
                UpdatedUtc = UtcMillisecondsConverter.Truncate(_time.GetUtcNow()),
                Version = 1,
            });
            db.SaveChanges();
            return true;
        });
        Reload();
        return moved;
    }

    public void Reload()
    {
        var loaded = Load();
        lock (_gate)
        {
            _snapshot = loaded;
        }
    }

    public Task<IReadOnlyList<StoredSecretSource>> ListStoredAsync(CancellationToken cancellationToken = default)
        => DbErrors.Guard<IReadOnlyList<StoredSecretSource>>(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var rows = await db.SecretSources.AsNoTracking().OrderBy(s => s.NormalizedName).ToListAsync(cancellationToken).ConfigureAwait(false);
                return [.. rows.Select(ToStored)];
            }
        });

    public Task<StoredSecretSource?> GetStoredAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        return DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var row = await db.SecretSources.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false);
                return row is null ? null : ToStored(row);
            }
        });
    }

    public async Task<StoredSecretSource> CreateAsync(
        SecretSource source,
        IReadOnlyDictionary<string, string>? secrets = null,
        string? actorName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var given = secrets ?? new Dictionary<string, string>(StringComparer.Ordinal);
        Validation.ThrowIfAny([.. Validate(source), .. Errors(ValidateSecrets(source, given, existing: []))]);

        var stored = await DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var now = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
                var entity = new SecretSourceEntity { CreatedUtc = now, UpdatedUtc = now, Version = 1 };
                CopyTo(source, entity);
                if (await db.SecretSources.AnyAsync(s => s.Id == entity.Id, cancellationToken).ConfigureAwait(false))
                {
                    throw AlreadyExists(entity.Id);
                }

                await EnsureUniqueNameAsync(db, entity, cancellationToken).ConfigureAwait(false);
                db.SecretSources.Add(entity);
                await SaveAsync(db, entity, cancellationToken).ConfigureAwait(false);
                return ToStored(entity);
            }
        }).ConfigureAwait(false);

        StoreSecrets(stored.Source, given);
        Reload();
        await RecordAsync(AuditActions.SecretSourceCreated, stored.Source, actorName, given.Keys, cancellationToken).ConfigureAwait(false);
        return stored;
    }

    public async Task<StoredSecretSource> UpdateAsync(
        SecretSource source,
        long expectedVersion,
        IReadOnlyDictionary<string, string>? secrets = null,
        string? actorName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var given = secrets ?? new Dictionary<string, string>(StringComparer.Ordinal);
        Validation.ThrowIfAny([.. Validate(source), .. Errors(ValidateSecrets(source, given, StoredSecrets(source)))]);

        var stored = await DbErrors.Guard(async () =>
        {
            var db = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var entity = await LoadForWriteAsync(db, source.Id, expectedVersion, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(entity.Kind, source.Kind, StringComparison.Ordinal))
                {
                    throw new PersistenceValidationException([new ValidationError("kind", ValidationCodes.Immutable)]);
                }

                CopyTo(source, entity);
                entity.UpdatedUtc = UtcMillisecondsConverter.Truncate(_time.GetUtcNow());
                entity.Version = expectedVersion + 1;
                await EnsureUniqueNameAsync(db, entity, cancellationToken).ConfigureAwait(false);
                await SaveAsync(db, entity, cancellationToken).ConfigureAwait(false);
                return ToStored(entity);
            }
        }).ConfigureAwait(false);

        StoreSecrets(stored.Source, given);
        Reload();
        await RecordAsync(AuditActions.SecretSourceUpdated, stored.Source, actorName, given.Keys, cancellationToken).ConfigureAwait(false);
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
                if (await db.SecretReferences.AnyAsync(r => r.SourceId == id, cancellationToken).ConfigureAwait(false))
                {
                    throw new PersistenceValidationException([new ValidationError("id", SecretSourceErrors.SourceInUse)]);
                }

                var source = ToSource(entity);
                db.SecretSources.Remove(entity);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return source;
            }
        }).ConfigureAwait(false);

        foreach (var name in SecretFields(deleted))
        {
            _vault.Delete(SecretSourceSecretNames.For(deleted.Id, name));
        }

        Reload();
        await RecordAsync(AuditActions.SecretSourceDeleted, deleted, actorName, [], cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<string> StoredSecrets(SecretSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return [.. SecretFields(source).Where(name => _vault.Exists(SecretSourceSecretNames.For(source.Id, name)))];
    }

    public string? StoredCredential(string sourceId, string field)
    {
        ArgumentNullException.ThrowIfNull(sourceId);
        ArgumentNullException.ThrowIfNull(field);
        return _vault.GetString(SecretSourceSecretNames.For(sourceId, field));
    }

    public IReadOnlyList<string> SecretFields(SecretSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return _providers.TryResolve(source.Kind, out var provider) ? provider.SecretNames : [];
    }

    public IReadOnlyList<SecretSourceDiagnostic> ValidateSecrets(SecretSource source, IReadOnlyDictionary<string, string> given, IReadOnlyList<string> existing)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(given);
        ArgumentNullException.ThrowIfNull(existing);
        var problems = new List<SecretSourceDiagnostic>();
        if (!_providers.TryResolve(source.Kind, out var provider))
        {
            return problems;
        }

        foreach (var (name, value) in given)
        {
            var field = provider.Description.Fields.FirstOrDefault(f => f.IsSecret && string.Equals(f.Name, name, StringComparison.Ordinal));
            if (field is null)
            {
                problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SettingInvalid, "secrets." + name));
            }
            else if (string.IsNullOrEmpty(value) || value.Length > MaxSecretLength
                     || (field.Kind == SecretSourceFieldKind.Secret && value.Any(char.IsControl)))
            {
                problems.Add(new SecretSourceDiagnostic(string.IsNullOrEmpty(value) ? SecretSourceErrors.SettingRequired : SecretSourceErrors.SettingInvalid, "secrets." + name));
            }
        }

        foreach (var required in provider.Description.Fields.Where(f => f.IsSecret && f.Required && f.IsVisible(n => SecretSourceProviderRegistry.Setting(provider, source, n))))
        {
            if (!given.ContainsKey(required.Name) && !existing.Contains(required.Name, StringComparer.Ordinal))
            {
                problems.Add(new SecretSourceDiagnostic(SecretSourceErrors.SettingRequired, "secrets." + required.Name));
            }
        }

        return problems;
    }

    private List<ValidationError> ValidateReference(ExternalSecretReference reference)
    {
        var errors = new List<ValidationError>();
        if (!SecretSource.IsValidId(reference.SourceId))
        {
            errors.Add(new ValidationError("sourceId", SecretSourceErrors.SourceUnknown));
        }

        if (!ExternalSecretReference.IsValidPath(reference.Path))
        {
            errors.Add(new ValidationError("path", SecretSourceErrors.PathInvalid));
        }
        else if (Current().Sources.GetValueOrDefault(reference.SourceId) is { } source
                 && _providers.TryResolve(source.Kind, out var provider)
                 && provider.ValidatePath(reference.Path) is { } problem)
        {
            errors.Add(new ValidationError("path", problem.Code));
        }

        if (!ExternalSecretReference.IsValidField(reference.Field))
        {
            errors.Add(new ValidationError("field", SecretSourceErrors.SettingInvalid));
        }

        return errors;
    }

    private List<ValidationError> Validate(SecretSource source) => Errors(_providers.Validate(source));

    private static List<ValidationError> Errors(IEnumerable<SecretSourceDiagnostic> diagnostics)
        => [.. diagnostics.Select(d => new ValidationError(d.Field ?? "source", d.Code))];

    private void StoreSecrets(SecretSource source, IReadOnlyDictionary<string, string> given)
    {
        foreach (var (name, value) in given)
        {
            _vault.SetString(SecretSourceSecretNames.For(source.Id, name), value);
        }
    }

    private Snapshot Current()
    {
        lock (_gate)
        {
            if (_snapshot is { } current)
            {
                return current;
            }
        }

        var loaded = Load();
        lock (_gate)
        {
            return _snapshot ??= loaded;
        }
    }

    private Snapshot Load()
        => DbErrors.Guard(() =>
        {
            using var db = _contexts.CreateDbContext();
            var sources = db.SecretSources.AsNoTracking().ToList().Select(ToSource).ToDictionary(s => s.Id, StringComparer.Ordinal);
            var references = db.SecretReferences.AsNoTracking().ToList()
                .Select(r => new ExternalSecretReference(r.SecretName, r.SourceId, r.Path, r.Field))
                .ToDictionary(r => r.SecretName, StringComparer.Ordinal);
            return new Snapshot(sources, references);
        });

    private static async Task<SecretSourceEntity> LoadForWriteAsync(LaganorDbContext db, string id, long expectedVersion, CancellationToken cancellationToken)
    {
        var entity = await db.SecretSources.SingleOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false)
            ?? throw new PersistenceException(PersistenceErrors.NotFound, $"Secret source '{id}' does not exist.");
        if (entity.Version != expectedVersion)
        {
            throw new PersistenceException(
                PersistenceErrors.ConcurrencyConflict,
                $"Secret source '{id}' was changed by someone else (expected version {expectedVersion}, found {entity.Version}).");
        }

        return entity;
    }

    private static async Task EnsureUniqueNameAsync(LaganorDbContext db, SecretSourceEntity entity, CancellationToken cancellationToken)
    {
        if (await db.SecretSources.AnyAsync(s => s.NormalizedName == entity.NormalizedName && s.Id != entity.Id, cancellationToken).ConfigureAwait(false))
        {
            throw DuplicateName(entity.Id);
        }
    }

    private static async Task SaveAsync(LaganorDbContext db, SecretSourceEntity entity, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolationOn(ex, LaganorDbContext.SecretSourcesTable, "normalized_name"))
        {
            throw DuplicateName(entity.Id, ex);
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolationOn(ex, LaganorDbContext.SecretSourcesTable, "id"))
        {
            throw AlreadyExists(entity.Id, ex);
        }
    }

    private async Task RecordAsync(string action, SecretSource source, string? actorName, IEnumerable<string> secretsChanged, CancellationToken cancellationToken)
    {
        var detail = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["kind"] = source.Kind,
            ["name"] = source.Name,
            ["enabled"] = source.Enabled ? "true" : "false",
        };
        var changed = string.Join(",", secretsChanged.Order(StringComparer.Ordinal));
        if (changed.Length > 0)
        {
            detail["secretsChanged"] = changed;
        }

        await _audit().RecordAsync(
                new AuditEvent(action)
                {
                    ActorName = actorName,
                    TargetType = AuditTargetTypes.SecretSource,
                    TargetId = source.Id,
                    Detail = detail,
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal static void CopyTo(SecretSource source, SecretSourceEntity entity)
    {
        entity.Id = source.Id;
        entity.Name = source.Name.Trim();
        entity.NormalizedName = StorageTargetMapping.NormalizeName(source.DisplayName);
        entity.Kind = source.Kind;
        entity.Settings = source.Settings.ToJsonString();
        entity.Enabled = source.Enabled;
        entity.RefreshMinutes = source.RefreshMinutes;
        entity.MaxStaleHours = source.MaxStaleHours;
    }

    internal static SecretSource ToSource(SecretSourceEntity entity) => new()
    {
        Id = entity.Id,
        Name = entity.Name,
        Kind = entity.Kind,
        Settings = JsonNode.Parse(entity.Settings) as JsonObject ?? [],
        Enabled = entity.Enabled,
        RefreshMinutes = entity.RefreshMinutes,
        MaxStaleHours = entity.MaxStaleHours,
    };

    private static StoredSecretSource ToStored(SecretSourceEntity entity)
        => new(ToSource(entity), entity.Version, entity.CreatedUtc, entity.UpdatedUtc);

    private static PersistenceException AlreadyExists(string id, Exception? inner = null)
        => new(PersistenceErrors.AlreadyExists, $"A secret source with id '{id}' already exists.", inner);

    private static PersistenceException DuplicateName(string id, Exception? inner = null)
        => new(PersistenceErrors.DuplicateName, $"Another secret source already uses the display name of '{id}'.", inner);

    private sealed record Snapshot(Dictionary<string, SecretSource> Sources, Dictionary<string, ExternalSecretReference> References);
}
