namespace Laganor.Engines.SqlServer;

public sealed record DatabaseBackupAccess(string Database, bool CanBackup);
