using Laganor.Core.Staging;

namespace Laganor.Core.Configuration;

public sealed class LaganorOptions
{
    public const string SectionName = "Laganor";

    public List<ServerProfile> Servers { get; set; } = [];

    public BackupOptions Backup { get; set; } = new();

    public EncryptionOptions Encryption { get; set; } = new();

    public ScheduleOptions Schedule { get; set; } = new();

    public RetentionOptions Retention { get; set; } = new();

    public HistoryOptions History { get; set; } = new();

    public SecurityOptions Security { get; set; } = new();

    public ClockOptions Clock { get; set; } = new();

    public UpdateOptions Updates { get; set; } = new();

    public HeartbeatOptions Heartbeat { get; set; } = new();

    public MailServerOptions MailServer { get; set; } = new();

    public SsoOptions Sso { get; set; } = new();

    public ServerProfile? FindServer(string idOrName)
        => Servers.FirstOrDefault(s => string.Equals(s.Id, idOrName, StringComparison.OrdinalIgnoreCase))
           ?? Servers.FirstOrDefault(s => string.Equals(s.Name, idOrName, StringComparison.OrdinalIgnoreCase));

    public string StagingFor(ServerProfile server, AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(paths);

        if (!string.IsNullOrWhiteSpace(server.StagingDirectory))
        {
            return server.StagingDirectory;
        }

        var root = string.IsNullOrWhiteSpace(Backup.StagingDirectory) ? paths.StagingDirectory : Backup.StagingDirectory;
        return Path.Combine(root, server.Id);
    }

    public StagingPathMap StagingMapFor(ServerProfile server, AppPaths paths, bool sharedStaging = true)
    {
        ArgumentNullException.ThrowIfNull(server);
        return new StagingPathMap(StagingFor(server, paths), sharedStaging ? server.ServerStagingDirectory : null, sharedStaging ? server.StagingShare : null);
    }

    public IReadOnlyList<Jobs.BackupJob> JobsFor(ServerProfile server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return server.Jobs.Count > 0 ? server.Jobs : [Jobs.BackupJob.ImplicitFull(Schedule.Cron)];
    }
}
