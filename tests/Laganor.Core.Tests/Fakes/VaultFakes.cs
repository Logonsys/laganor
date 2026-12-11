using Laganor.Core.Platform;
using Laganor.Core.Secrets;

namespace Laganor.Core.Tests.Fakes;

internal sealed class SlotKeyProtector : IVaultKeyProtector
{
    private readonly Lock _gate = new();
    private byte[]? _current;
    private byte[]? _pending;

    public SlotKeyProtector(string id = "test", bool storesKey = true)
    {
        Id = id;
        StoresKey = storesKey;
    }

    public string Id { get; }

    public bool StoresKey { get; }

    public bool IsAvailable => true;

    public int Promotions { get; private set; }

    public int PendingDeletions { get; private set; }

    public static SlotKeyProtector External(string id, VaultKey key)
    {
        var protector = new SlotKeyProtector(id, storesKey: false);
        protector.SetCurrent(key);
        return protector;
    }

    public void SetCurrent(VaultKey key)
    {
        lock (_gate)
        {
            _current = Raw(key);
        }
    }

    public void ClearCurrent()
    {
        lock (_gate)
        {
            _current = null;
        }
    }

    public bool HasKey(VaultKeySlot slot)
    {
        lock (_gate)
        {
            return (slot == VaultKeySlot.Current ? _current : _pending) is not null;
        }
    }

    public VaultKey LoadKey(VaultKeySlot slot)
    {
        lock (_gate)
        {
            var bytes = slot == VaultKeySlot.Current ? _current : _pending;
            return bytes is null
                ? throw new SecretVaultException(SecretVaultErrors.KeyUnavailable, "no key in slot")
                : VaultKey.FromBytes(bytes);
        }
    }

    public void SavePendingKey(VaultKey key)
    {
        if (!StoresKey)
        {
            throw new SecretVaultException(SecretVaultErrors.RotationUnsupported, "external");
        }

        lock (_gate)
        {
            _pending = Raw(key);
        }
    }

    public void PromotePendingKey()
    {
        lock (_gate)
        {
            _current = _pending ?? throw new InvalidOperationException("nothing pending");
            _pending = null;
            Promotions++;
        }
    }

    public void DeletePendingKey()
    {
        lock (_gate)
        {
            if (_pending is not null)
            {
                PendingDeletions++;
            }

            _pending = null;
        }
    }

    public SlotKeyProtector SharingKeysAs(string id)
    {
        var other = new SlotKeyProtector(id, StoresKey);
        lock (_gate)
        {
            other._current = _current;
            other._pending = _pending;
        }

        return other;
    }

    private static byte[] Raw(VaultKey key)
    {
        var raw = new byte[VaultKey.Size];
        key.CopyTo(raw);
        return raw;
    }
}

internal sealed class RecordingHardening : IDataDirectoryHardening
{
    public List<string> Applied { get; } = [];

    public IReadOnlyList<HardeningFinding> CheckFindings { get; set; } = [];

    public List<IReadOnlyCollection<string>?> AppliedPrincipals { get; } = [];

    public List<IReadOnlyCollection<string>?> CheckedPrincipals { get; } = [];

    public List<string> Roots { get; } = [];

    public void CreateRoot(string directory)
    {
        Directory.CreateDirectory(directory);
        lock (Applied)
        {
            Roots.Add(Path.GetFullPath(directory));
        }
    }

    public void Apply(string directory, IReadOnlyCollection<string>? additionalPrincipals = null)
    {
        Directory.CreateDirectory(directory);
        lock (Applied)
        {
            Applied.Add(Path.GetFullPath(directory));
            AppliedPrincipals.Add(additionalPrincipals);
        }
    }

    public HardeningReport Check(string directory, IReadOnlyCollection<string>? additionalPrincipals = null)
    {
        lock (Applied)
        {
            CheckedPrincipals.Add(additionalPrincipals);
        }

        return Directory.Exists(directory)
            ? new HardeningReport(directory, CheckFindings)
            : new HardeningReport(directory, [HardeningFinding.Create(HardeningFindings.PathMissing)]);
    }

    public HardeningReport CheckPrivateFile(string path, IReadOnlyCollection<string>? additionalPrincipals = null)
        => HardeningReport.Hardened(path);

    public FileStream CreatePrivateFile(string path, FileMode mode, FileAccess access, FileShare share)
        => new(path, mode, access, share);
}

internal sealed class FakeEnvironment : IEnvironmentVariables
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    public FakeEnvironment Set(string name, string? value)
    {
        if (value is null)
        {
            _values.Remove(name);
        }
        else
        {
            _values[name] = value;
        }

        return this;
    }

    public string? GetVariable(string name) => _values.GetValueOrDefault(name);
}
