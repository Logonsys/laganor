using Laganor.Core;
using Laganor.Core.Backup;

namespace Laganor.Server.Operations;

public sealed class TemporaryFileCleanup : IHostedService
{
    private static readonly string[] _prefixes = [PreparedDownloads.FilePrefix, ArtifactCopier.FilePrefix];
    private readonly AppPaths _paths;

    public TemporaryFileCleanup(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Directory.Exists(_paths.TemporaryDirectory))
        {
            foreach (var file in _prefixes.SelectMany(prefix => Directory.EnumerateFiles(_paths.TemporaryDirectory, prefix + "*")))
            {
                PreparedDownloads.Delete(file);
            }
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
