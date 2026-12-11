using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Secrets;

public sealed class WrappedVaultKeyProtectorTests : IDisposable
{
    private static readonly DateTimeOffset _start = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();
    private readonly ManualTimeProvider _time = new(_start);
    private readonly RecordingHardening _hardening = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void AVaultCreatedWithAManagedKeyOpensAgainAndTheWrappedKeyNamesTheKey()
    {
        var paths = new AppPaths(_temp.Path);
        using var kms = new FakeKmsProtector(paths, _hardening, _time, TimeSpan.Zero);
        var store = new VaultSecretStore(paths.VaultPath, kms, _hardening, _time, TimeSpan.FromSeconds(5));
        store.Initialize();
        store.SetString("db-password-crm", "Value-1");

        using var reopened = new FakeKmsProtector(paths, _hardening, _time, TimeSpan.Zero);
        var again = new VaultSecretStore(paths.VaultPath, reopened, _hardening, _time, TimeSpan.FromSeconds(5));

        Assert.Equal("Value-1", again.GetString("db-password-crm"));
        Assert.Equal(FakeKmsProtector.KeyName, reopened.RecordedKeyReference(VaultKeySlot.Current));
        Assert.True(File.Exists(paths.VaultPath + ".fake-kms"));
        Assert.Equal(1, kms.Wraps);
        Assert.True(reopened.Unwraps > 0);
    }

    [Fact]
    public void TheUnwrappedKeyIsReusedOnlyForTheConfiguredTime()
    {
        var paths = new AppPaths(_temp.Path);
        using var kms = new FakeKmsProtector(paths, _hardening, _time, TimeSpan.FromMinutes(60));
        var store = new VaultSecretStore(paths.VaultPath, kms, _hardening, _time, TimeSpan.FromSeconds(5));
        store.Initialize();
        store.SetString("db-password-crm", "Value-1");
        var before = kms.Unwraps;

        store.GetString("db-password-crm");
        store.GetString("db-password-crm");
        Assert.Equal(before, kms.Unwraps);

        _time.Advance(TimeSpan.FromMinutes(61));
        store.GetString("db-password-crm");
        Assert.Equal(before + 1, kms.Unwraps);
    }

    [Fact]
    public void WhenTheKeyServiceRefusesTheVaultStaysClosedAndNothingFallsBack()
    {
        var paths = new AppPaths(_temp.Path);
        using var kms = new FakeKmsProtector(paths, _hardening, _time, TimeSpan.Zero);
        var store = new VaultSecretStore(paths.VaultPath, kms, _hardening, _time, TimeSpan.FromSeconds(5));
        store.Initialize();
        store.SetString("db-password-crm", "Value-1");

        kms.Refuse = true;

        var error = Assert.Throws<SecretVaultException>(() => store.GetString("db-password-crm"));
        Assert.Equal(SecretVaultErrors.KeyUnavailable, error.Code);
        Assert.Equal(SecretVaultErrors.KeyUnavailable, store.GetStatus().ErrorCode);
    }

    [Fact]
    public void RevokingTheKeyTakesEffectWhenTheCachedKeyExpires()
    {
        var paths = new AppPaths(_temp.Path);
        using var kms = new FakeKmsProtector(paths, _hardening, _time, TimeSpan.FromMinutes(15));
        var store = new VaultSecretStore(paths.VaultPath, kms, _hardening, _time, TimeSpan.FromSeconds(5));
        store.Initialize();
        store.SetString("db-password-crm", "Value-1");

        kms.Refuse = true;
        Assert.Equal("Value-1", store.GetString("db-password-crm"));

        _time.Advance(TimeSpan.FromMinutes(16));
        Assert.Throws<SecretVaultException>(() => store.GetString("db-password-crm"));
    }

    [Fact]
    public void RotationWrapsANewKeyAndTheOldWrappedKeyNoLongerOpensTheVault()
    {
        var paths = new AppPaths(_temp.Path);
        using var kms = new FakeKmsProtector(paths, _hardening, _time, TimeSpan.Zero);
        var store = new VaultSecretStore(paths.VaultPath, kms, _hardening, _time, TimeSpan.FromSeconds(5));
        store.Initialize();
        store.SetString("db-password-crm", "Value-1");
        var oldWrapped = File.ReadAllBytes(kms.BlobPath);
        var oldId = store.GetStatus().VaultKeyId;

        store.RotateKey();

        Assert.NotEqual(oldId, store.GetStatus().VaultKeyId);
        Assert.Equal("Value-1", store.GetString("db-password-crm"));
        Assert.False(File.Exists(kms.PendingBlobPath));
        File.WriteAllBytes(kms.BlobPath, oldWrapped);
        Assert.Equal(SecretVaultErrors.WrongKey, store.GetStatus().ErrorCode);
    }

    [Fact]
    public void AWrappedKeyFromAnotherProtectorOrWithAlteredBytesIsRefused()
    {
        var paths = new AppPaths(_temp.Path);
        using var kms = new FakeKmsProtector(paths, _hardening, _time, TimeSpan.Zero);
        var store = new VaultSecretStore(paths.VaultPath, kms, _hardening, _time, TimeSpan.FromSeconds(5));
        store.Initialize();

        var foreign = WrappedVaultKeyProtector.Serialize("other-kms", "key", [1, 2, 3]);
        File.WriteAllBytes(kms.BlobPath, foreign);
        Assert.Equal(SecretVaultErrors.KeyMalformed, Assert.Throws<SecretVaultException>(() => kms.LoadKey(VaultKeySlot.Current)).Code);

        var truncated = WrappedVaultKeyProtector.Serialize(kms.Id, "key", [1, 2, 3])[..^2];
        File.WriteAllBytes(kms.BlobPath, truncated);
        Assert.Equal(SecretVaultErrors.KeyMalformed, Assert.Throws<SecretVaultException>(() => kms.LoadKey(VaultKeySlot.Current)).Code);
    }

    [Fact]
    public void TheWrappedFileLayoutRoundTripsAndRejectsEveryBrokenField()
    {
        var content = WrappedVaultKeyProtector.Serialize("aws-kms", "arn:aws:kms:eu-west-1:1:key/k", [9, 8, 7]);
        var parsed = WrappedVaultKeyProtector.ParseContent("aws-kms", content);
        Assert.Equal("arn:aws:kms:eu-west-1:1:key/k", parsed.KeyReference);
        Assert.Equal([9, 8, 7], parsed.Blob);
        Assert.True(content.AsSpan(0, 4).SequenceEqual("LGVW"u8));

        var version = (byte[])content.Clone();
        version[4] = 2;
        Assert.Throws<NotSupportedException>(() => WrappedVaultKeyProtector.ParseContent("aws-kms", version));
        Assert.Throws<InvalidOperationException>(() => WrappedVaultKeyProtector.ParseContent("gcp-kms", content));
        Assert.Throws<FormatException>(() => WrappedVaultKeyProtector.ParseContent("aws-kms", content.AsSpan(0, content.Length - 1)));
        Assert.Throws<FormatException>(() => WrappedVaultKeyProtector.ParseContent("aws-kms", [.. content, 0]));
        Assert.Throws<ArgumentException>(() => WrappedVaultKeyProtector.Serialize("aws-kms", "", [1]));
    }

    [Fact]
    public void AnUnconfiguredProtectorRefusesToWrap()
    {
        var paths = new AppPaths(_temp.Path);
        using var kms = new FakeKmsProtector(paths, _hardening, _time, TimeSpan.Zero) { Configured = false };
        using var key = VaultKey.Generate();

        Assert.Equal(SecretVaultErrors.KeyUnavailable, Assert.Throws<SecretVaultException>(() => kms.SavePendingKey(key)).Code);
        Assert.Equal(0, kms.Wraps);
    }

    private sealed class FakeKmsProtector(AppPaths paths, IDataDirectoryHardening hardening, TimeProvider time, TimeSpan cache)
        : WrappedVaultKeyProtector(paths, hardening, time, cache)
    {
        public const string KeyName = "projects/p/locations/l/keyRings/r/cryptoKeys/k";

        private static readonly byte[] _sharedPad = Enumerable.Range(0, VaultKey.Size).Select(i => (byte)(i * 7 + 3)).ToArray();

        public bool Refuse { get; set; }

        public bool Configured { get; init; } = true;

        public int Wraps { get; private set; }

        public int Unwraps { get; private set; }

        public override string Id => "fake-kms";

        public override bool IsAvailable => Configured;

        public override string KeyReference => KeyName;

        protected override byte[] Wrap(ReadOnlySpan<byte> key)
        {
            if (Refuse)
            {
                throw new HttpRequestException("refused");
            }

            Wraps++;
            var output = new byte[key.Length + 1];
            output[0] = 0x5a;
            for (var i = 0; i < key.Length; i++)
            {
                output[i + 1] = (byte)(key[i] ^ _sharedPad[i]);
            }

            return output;
        }

        protected override byte[] Unwrap(byte[] blob, string keyReference)
        {
            if (Refuse)
            {
                throw new HttpRequestException("refused");
            }

            Assert.Equal(KeyName, keyReference);
            Unwraps++;
            if (blob.Length != VaultKey.Size + 1 || blob[0] != 0x5a)
            {
                throw new SecretVaultException(SecretVaultErrors.KeyUnwrapFailed, "bad blob");
            }

            var output = new byte[VaultKey.Size];
            for (var i = 0; i < output.Length; i++)
            {
                output[i] = (byte)(blob[i + 1] ^ _sharedPad[i]);
            }

            return output;
        }
    }
}
