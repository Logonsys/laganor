using Laganor.Core.Configuration;

namespace Laganor.Core.Preflight;

public interface IServerPreflight
{
    Task<PreflightReport> RunAsync(
        ServerProfile server,
        IProgress<PreflightCheck>? progress = null,
        CancellationToken cancellationToken = default);
}
