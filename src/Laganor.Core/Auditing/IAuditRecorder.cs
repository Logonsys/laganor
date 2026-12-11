namespace Laganor.Core.Auditing;

public interface IAuditRecorder
{
    Task RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default);
}

public sealed record AuditEvent(string Action)
{
    public string? ActorId { get; init; }

    public string? ActorName { get; init; }

    public string? TargetType { get; init; }

    public string? TargetId { get; init; }

    public bool Succeeded { get; init; } = true;

    public IReadOnlyDictionary<string, string?> Detail { get; init; } = new Dictionary<string, string?>(StringComparer.Ordinal);
}

public static class AuditActions
{
    public const string StorageTargetCreated = "storage-target.created";
    public const string StorageTargetUpdated = "storage-target.updated";
    public const string StorageTargetDeleted = "storage-target.deleted";
    public const string StorageTargetEnabled = "storage-target.enabled";
    public const string StorageTargetDisabled = "storage-target.disabled";
    public const string NotificationChannelCreated = "notification-channel.created";
    public const string NotificationChannelUpdated = "notification-channel.updated";
    public const string NotificationChannelDeleted = "notification-channel.deleted";
    public const string NotificationChannelEnabled = "notification-channel.enabled";
    public const string NotificationChannelDisabled = "notification-channel.disabled";
    public const string SecretSourceCreated = "secret-source.created";
    public const string SecretSourceUpdated = "secret-source.updated";
    public const string SecretSourceDeleted = "secret-source.deleted";
    public const string SecretReferenceSet = "secret-reference.set";
    public const string SecretReferenceRemoved = "secret-reference.removed";
    public const string CatalogRebuilt = "catalog.rebuilt";
    public const string CatalogSwept = "catalog.swept";
    public const string CatalogOrphanDeleted = "catalog.orphan-deleted";
    public const string RetentionCopyDeleted = "retention.copy-deleted";
    public const string RetentionImmutableRefused = "retention.immutable-refused";
    public const string BackupRefused = "backup.refused";
    public const string CatalogCopyDeleted = "catalog.copy-deleted";
    public const string CatalogCopiesMarked = "catalog.copies-marked";
}

public static class AuditTargetTypes
{
    public const string StorageTarget = "storage-target";
    public const string NotificationChannel = "notification-channel";
    public const string SecretSource = "secret-source";
    public const string BackupCopy = "backup-copy";
    public const string ServerProfile = "server-profile";
}

public sealed class NullAuditRecorder : IAuditRecorder
{
    public Task RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
