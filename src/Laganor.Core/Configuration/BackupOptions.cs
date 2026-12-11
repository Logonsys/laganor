namespace Laganor.Core.Configuration;

public sealed class BackupOptions
{
    public string? StagingDirectory { get; set; }

    public bool Compression { get; set; } = true;

    public bool VerifyAfterBackup { get; set; } = true;
}
