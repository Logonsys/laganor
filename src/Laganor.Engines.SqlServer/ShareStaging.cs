using Laganor.Core.Engines;
using Laganor.Core.Staging;

namespace Laganor.Engines.SqlServer;

internal static class ShareStaging
{
    public static StagingShares Required(StagingShares? shares)
        => shares is { IsAvailable: true }
            ? shares
            : throw new EngineOperationException(StagingShareCodes.Unavailable, "This source uses a staging share, but no share client is available.");

    public static async Task EnsureFolderAsync(StagingShares? shares, StagingPathMap map, CancellationToken cancellationToken)
    {
        if (map.Share is not { } share)
        {
            return;
        }

        await Run(async () =>
        {
            var session = await Required(shares).OpenAsync(share, cancellationToken).ConfigureAwait(false);
            await using (session.ConfigureAwait(false))
            {
                if (map.ShareFolder.Length > 0)
                {
                    await session.CreateFolderAsync(map.ShareFolder, cancellationToken).ConfigureAwait(false);
                }
            }
        }).ConfigureAwait(false);
    }

    public static Task FetchAsync(StagingShares? shares, StagingPathMap map, string fileName, string agentPath, IProgress<long>? progress, CancellationToken cancellationToken)
        => Run(() => Required(shares).FetchAsync(map.Share!, map.SharePath(fileName), agentPath, progress, cancellationToken));

    public static async Task EnsureOnShareAsync(StagingShares? shares, StagingPathMap map, string agentPath, CancellationToken cancellationToken)
    {
        if (map.Share is not { } share)
        {
            return;
        }

        var remote = map.ToSharePath(agentPath);
        var length = new FileInfo(agentPath).Length;
        await Run(async () =>
        {
            var available = Required(shares);
            var session = await available.OpenAsync(share, cancellationToken).ConfigureAwait(false);
            await using (session.ConfigureAwait(false))
            {
                if (await session.GetAsync(remote, cancellationToken).ConfigureAwait(false) is { IsFolder: false } existing && existing.Length == length)
                {
                    return;
                }
            }

            await available.SendAsync(share, agentPath, remote, null, cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    public static async Task RemoveAsync(StagingShares? shares, StagingPathMap map, string agentPath)
    {
        if (map.Share is not { } share || shares is not { IsAvailable: true })
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await shares.TryDeleteAsync(share, map.ToSharePath(agentPath), timeout.Token).ConfigureAwait(false);
    }

    public static async Task RemoveRunFolderAsync(StagingShares? shares, StagingPathMap map, string agentPath)
    {
        if (map.Share is not { } share || shares is not { IsAvailable: true })
        {
            return;
        }

        var folder = StagingShares.Folder(map.ToSharePath(agentPath));
        if (folder.Length == 0 || string.Equals(folder, map.ShareFolder, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await shares.TryDeleteEmptyFolderAsync(share, folder, timeout.Token).ConfigureAwait(false);
    }

    private static async Task Run(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (StagingShareException exception)
        {
            throw new EngineOperationException(exception.Code, exception.Message, exception);
        }
    }
}
