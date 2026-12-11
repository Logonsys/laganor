using Laganor.Core.Configuration;

namespace Laganor.Core.Retention;

public interface IRetentionService
{
    Task<RetentionReport> ApplyAsync(ServerProfile server, CancellationToken cancellationToken = default);

    Task<RetentionReport> ApplyToTargetAsync(ServerProfile server, string targetId, CancellationToken cancellationToken = default);
}
