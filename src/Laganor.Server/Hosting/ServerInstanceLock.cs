using Laganor.Core;

namespace Laganor.Server.Hosting;

public sealed class ServerInstanceLock : IDisposable
{
    public const string FileName = "server.lock";

    private readonly string _path;
    private readonly string _root;
    private readonly Lock _gate = new();
    private FileStream? _stream;

    public ServerInstanceLock(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _path = Path.Combine(paths.LocksDirectory, FileName);
        _root = paths.RootDirectory;
    }

    public string LockPath => _path;

    public bool IsHeld
    {
        get
        {
            lock (_gate)
            {
                return _stream is not null;
            }
        }
    }

    public void Acquire()
    {
        lock (_gate)
        {
            if (_stream is not null)
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            try
            {
                _stream = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            }
            catch (IOException ex)
            {
                throw new StartupException(
                    StartupStage.DataDirectory,
                    ServerErrors.DataDirectoryInUse,
                    $"Another Laganor server already uses the data directory {_root}; stop it before starting this one.",
                    ex);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _stream?.Dispose();
            _stream = null;
        }
    }
}
