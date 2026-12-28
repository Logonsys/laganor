using Laganor.Core.Configuration;
using Laganor.Core.Secrets;

namespace Laganor.Core.Staging;

public sealed class StagingShares
{
    public const int MaxAttempts = 5;
    private const int BufferSize = 4 * 1024 * 1024;

    private readonly IStagingShareConnector? _connector;
    private readonly ISecretStore? _secrets;
    private readonly TimeProvider _time;

    public StagingShares(IEnumerable<IStagingShareConnector> connectors, TimeProvider time, ISecretStore? secrets = null)
    {
        ArgumentNullException.ThrowIfNull(connectors);
        _connector = connectors.FirstOrDefault();
        _secrets = secrets;
        _time = time;
    }

    public bool IsAvailable => _connector is not null;

    public Task<IStagingShareSession> OpenAsync(StagingShareSettings share, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(share);
        var password = _secrets?.GetString(share.PasswordSecretName)
            ?? throw new StagingShareException(StagingShareCodes.PasswordMissing, $"The password secret '{share.PasswordSecretName}' of the staging share does not exist.");
        return OpenAsync(share, password, cancellationToken);
    }

    public Task<IStagingShareSession> OpenAsync(StagingShareSettings share, string password, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(share);
        if (_connector is null)
        {
            throw new StagingShareException(StagingShareCodes.Unavailable, "No staging share client is available.");
        }

        var endpoint = new StagingShareEndpoint(share.Host.Trim(), share.EffectivePort, share.Share.Trim(), share.Domain.Trim(), share.UserName.Trim(), password, share.RequireEncryption);
        return _connector.ConnectAsync(endpoint, cancellationToken);
    }

    public async Task<long> FetchAsync(StagingShareSettings share, string remotePath, string localPath, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(share);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(localPath))!);
        Internal.FileCleanup.TryDelete(localPath);
        long done = 0;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var session = await OpenAsync(share, cancellationToken).ConfigureAwait(false);
                await using (session.ConfigureAwait(false))
                {
                    var entry = await session.GetAsync(remotePath, cancellationToken).ConfigureAwait(false)
                        ?? throw new StagingShareException(StagingShareCodes.FileMissing, $"The file '{remotePath}' is not on the staging share.");
                    if (done > entry.Length)
                    {
                        done = 0;
                    }

                    var source = await session.OpenReadAsync(remotePath, done, cancellationToken).ConfigureAwait(false);
                    await using (source.ConfigureAwait(false))
                    {
                        var target = new FileStream(localPath, done == 0 ? FileMode.Create : FileMode.Open, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
                        await using (target.ConfigureAwait(false))
                        {
                            target.Position = done;
                            done = await CopyAsync(source, target, done, progress, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    if (done != entry.Length)
                    {
                        throw new StagingShareException(StagingShareCodes.Interrupted, $"Only {done} of {entry.Length} bytes of '{remotePath}' arrived.");
                    }

                    return done;
                }
            }
            catch (Exception exception) when (attempt < MaxAttempts && IsTransient(exception) && !cancellationToken.IsCancellationRequested)
            {
                done = File.Exists(localPath) ? new FileInfo(localPath).Length : 0;
                await Task.Delay(Backoff(attempt), _time, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task SendAsync(StagingShareSettings share, string localPath, string remotePath, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(share);
        var length = new FileInfo(localPath).Length;
        long done = 0;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var session = await OpenAsync(share, cancellationToken).ConfigureAwait(false);
                await using (session.ConfigureAwait(false))
                {
                    var folder = Folder(remotePath);
                    if (folder.Length > 0)
                    {
                        await session.CreateFolderAsync(folder, cancellationToken).ConfigureAwait(false);
                    }

                    if (done > 0)
                    {
                        var existing = await session.GetAsync(remotePath, cancellationToken).ConfigureAwait(false);
                        done = existing is null ? 0 : Math.Min(existing.Length, done);
                    }

                    var source = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await using (source.ConfigureAwait(false))
                    {
                        source.Position = done;
                        var target = await session.OpenWriteAsync(remotePath, done, cancellationToken).ConfigureAwait(false);
                        await using (target.ConfigureAwait(false))
                        {
                            done = await CopyAsync(source, target, done, progress, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    var written = await session.GetAsync(remotePath, cancellationToken).ConfigureAwait(false);
                    if (written?.Length != length)
                    {
                        throw new StagingShareException(StagingShareCodes.Interrupted, $"The staging share holds {written?.Length ?? 0} of {length} bytes of '{remotePath}'.");
                    }

                    return;
                }
            }
            catch (Exception exception) when (attempt < MaxAttempts && IsTransient(exception) && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(Backoff(attempt), _time, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public Task<bool> TryDeleteAsync(StagingShareSettings share, string remotePath, CancellationToken cancellationToken)
        => TryAsync(share, session => session.DeleteAsync(remotePath, cancellationToken), cancellationToken);

    public Task<bool> TryDeleteEmptyFolderAsync(StagingShareSettings share, string remotePath, CancellationToken cancellationToken)
        => TryAsync(
            share,
            async session => await session.GetAsync(remotePath, cancellationToken).ConfigureAwait(false) is { IsFolder: true }
                && (await session.ListAsync(remotePath, cancellationToken).ConfigureAwait(false)).Count == 0
                && await session.DeleteFolderAsync(remotePath, cancellationToken).ConfigureAwait(false),
            cancellationToken);

    private async Task<bool> TryAsync(StagingShareSettings share, Func<IStagingShareSession, Task<bool>> action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(share);
        try
        {
            var session = await OpenAsync(share, cancellationToken).ConfigureAwait(false);
            await using (session.ConfigureAwait(false))
            {
                return await action(session).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is StagingShareException or IOException or TimeoutException)
        {
            return false;
        }
    }

    public static string Folder(string remotePath)
    {
        var index = remotePath.LastIndexOfAny([StagingPathMap.WindowsSeparator, StagingPathMap.UnixSeparator]);
        return index <= 0 ? "" : remotePath[..index];
    }

    private static async Task<long> CopyAsync(Stream source, Stream target, long done, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        var buffer = new byte[BufferSize];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                await target.FlushAsync(cancellationToken).ConfigureAwait(false);
                return done;
            }

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            done += read;
            progress?.Report(done);
        }
    }

    private static bool IsTransient(Exception exception) => exception switch
    {
        StagingShareException share => share.IsTransient,
        IOException or TimeoutException => true,
        _ => false,
    };

    private static TimeSpan Backoff(int attempt) => TimeSpan.FromSeconds(Math.Min(30, 1 << attempt));
}
