using Laganor.Platform.Hosting;

namespace Laganor.Server.Hosting;

public sealed class ServerState
{
    private int _setupRequired = 1;
    private int _keyringPresent;
    private int _started;

    public ServerState(HostRunMode runMode)
    {
        RunMode = runMode;
    }

    public HostRunMode RunMode { get; }

    public DateTimeOffset? StartedUtc { get; private set; }

    public bool SetupRequired
    {
        get => Volatile.Read(ref _setupRequired) == 1;
        set => Volatile.Write(ref _setupRequired, value ? 1 : 0);
    }

    public bool KeyringPresent
    {
        get => Volatile.Read(ref _keyringPresent) == 1;
        set => Volatile.Write(ref _keyringPresent, value ? 1 : 0);
    }

    public bool StartupCompleted => Volatile.Read(ref _started) == 1;

    public void MarkStarted(DateTimeOffset startedUtc)
    {
        StartedUtc = startedUtc;
        Volatile.Write(ref _started, 1);
    }
}
