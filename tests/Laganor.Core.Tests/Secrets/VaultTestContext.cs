using System.Buffers.Binary;
using Laganor.Core.Secrets;
using Laganor.Core.Tests.Fakes;

namespace Laganor.Core.Tests.Secrets;

internal sealed class VaultTestContext : IDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();

    public SlotKeyProtector Protector { get; } = new();

    public RecordingHardening Hardening { get; } = new();

    public ManualTimeProvider Time { get; } = new(Start);

    public string DataDirectory => Path.Combine(_temp.Path, "data");

    public string VaultPath => Path.Combine(DataDirectory, AppPaths.VaultFileName);

    public string PreviousPath => VaultPath + VaultSecretStore.PreviousSuffix;

    public string LockPath => VaultPath + VaultSecretStore.LockSuffix;

    public VaultSecretStore CreateStore(IVaultKeyProtector? protector = null, TimeSpan? lockTimeout = null)
        => new(VaultPath, protector ?? Protector, Hardening, Time, lockTimeout ?? TimeSpan.FromSeconds(30));

    public static byte[] Counter(int value)
    {
        var bytes = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    public static int ReadCounter(byte[]? bytes) => bytes is null ? 0 : BinaryPrimitives.ReadInt32BigEndian(bytes);

    public static byte[]? Increment(byte[]? current) => Counter(ReadCounter(current) + 1);

    public void Dispose() => _temp.Dispose();
}
