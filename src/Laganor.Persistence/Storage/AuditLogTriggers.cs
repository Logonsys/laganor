namespace Laganor.Persistence.Storage;

public static class AuditLogTriggers
{
    public const string NoUpdateName = "trg_audit_log_no_update";
    public const string NoDeleteName = "trg_audit_log_no_delete";
    public const string AbortMessage = "audit_log is append-only";

    public const string CreateNoUpdate =
        $"CREATE TRIGGER {NoUpdateName} BEFORE UPDATE ON {LaganorDbContext.AuditLogTable} BEGIN SELECT RAISE(ABORT, '{AbortMessage}'); END;";

    public const string CreateNoDelete =
        $"CREATE TRIGGER {NoDeleteName} BEFORE DELETE ON {LaganorDbContext.AuditLogTable} BEGIN SELECT RAISE(ABORT, '{AbortMessage}'); END;";

    public const string DropNoUpdate = $"DROP TRIGGER IF EXISTS {NoUpdateName};";

    public const string DropNoDelete = $"DROP TRIGGER IF EXISTS {NoDeleteName};";
}
