using Laganor.Core.Catalog;
using Laganor.Core.Storage;
using Laganor.Storage.Contract;
using Xunit;

namespace Laganor.Core.Tests.Storage;

public sealed class InMemoryStorageContractTests : StorageContractTests
{
    protected override Task<IBackupStorage> CreateStorageAsync()
        => Task.FromResult<IBackupStorage>(new InMemoryBackupStorage());
}

public sealed class StorageKeyTests
{
    [Theory]
    [InlineData("a")]
    [InlineData("erp/Sales/20260101T000000000Z-0a1b2c3d/Sales_20260101_000000Z.bak.enc")]
    [InlineData(".hidden/x")]
    [InlineData("with space/and-dash_and.dot")]
    [InlineData("caf\u00E9/\u00FCml\u00E4ut")]
    public void ValidKeysAreAccepted(string key)
    {
        Assert.True(StorageKey.IsValid(key));
        Assert.Equal(key, StorageKey.Validate(key));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/abs")]
    [InlineData("a/")]
    [InlineData("a/" + "/b")]
    [InlineData("..")]
    [InlineData("a/../b")]
    [InlineData("./a")]
    [InlineData("a\\b")]
    [InlineData("c:/windows")]
    [InlineData("tab\there")]
    [InlineData("line\nfeed")]
    [InlineData("del\u007Fchar")]
    [InlineData("bidi\u2028separator")]
    public void InvalidKeysAreRefusedWithACode(string key)
    {
        Assert.False(StorageKey.IsValid(key));
        var ex = Assert.Throws<StorageException>(() => StorageKey.Validate(key));
        Assert.Equal(StorageErrorCodes.InvalidKey, ex.Code);
        Assert.Equal(StorageErrorKind.Permanent, ex.Kind);
    }

    [Fact]
    public void LengthLimitsAreEnforcedInUtf8Bytes()
    {
        Assert.True(StorageKey.IsValid(new string('a', 255)));
        Assert.False(StorageKey.IsValid(new string('a', 256)));
        Assert.False(StorageKey.IsValid(new string('\u00E9', 128)));
        Assert.False(StorageKey.IsValid(string.Join('/', Enumerable.Repeat(new string('a', 200), 6))));
    }

    [Fact]
    public void KeysMustBeInNormalizationFormC()
    {
        Assert.False(StorageKey.IsValid("cafe\u0301"));
        Assert.True(StorageKey.IsValid("caf\u00E9"));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("erp/", true)]
    [InlineData("erp/Sa", true)]
    [InlineData("/erp", false)]
    [InlineData("erp/" + "/", false)]
    [InlineData("../", false)]
    public void PrefixesAreValidated(string prefix, bool valid) => Assert.Equal(valid, StorageKey.IsValidPrefix(prefix));

    [Theory]
    [InlineData("Sales", "Sales")]
    [InlineData("a/b\\c:d", "a_b_c_d")]
    [InlineData("trailing. ", "trailing__")]
    [InlineData("CON", "_CON")]
    [InlineData("lpt1.txt", "_lpt1.txt")]
    [InlineData("", "_")]
    [InlineData("tab\tname", "tab_name")]
    public void SegmentsAreSanitizedPortably(string unit, string expected)
    {
        var sanitized = StorageKey.SanitizeSegment(unit);

        Assert.Equal(expected, sanitized);
        Assert.True(StorageKey.IsValid(sanitized));
        Assert.True(StorageKey.IsPortableSegment(sanitized));
    }

    [Fact]
    public void ArtifactIdsSortByTimeAndAreValidKeys()
    {
        var earlier = ArtifactKeys.NewArtifactId(new DateTimeOffset(2026, 1, 2, 3, 4, 5, 678, TimeSpan.Zero));
        var later = ArtifactKeys.NewArtifactId(new DateTimeOffset(2026, 1, 2, 3, 4, 5, 679, TimeSpan.FromHours(3)).AddHours(3));

        Assert.StartsWith("20260102T030405678Z-", earlier, StringComparison.Ordinal);
        Assert.True(ArtifactKeys.IsValidArtifactId(earlier));
        Assert.True(string.CompareOrdinal(earlier, later) < 0);
        Assert.False(ArtifactKeys.IsValidArtifactId("../x"));
    }

    [Fact]
    public void TheKeyLayoutPutsEveryArtifactInItsOwnFolder()
    {
        var folder = ArtifactKeys.Folder("/prefix/erp/", "CON", "20260102T030405678Z-0a1b2c3d");

        Assert.Equal("prefix/erp/_CON/20260102T030405678Z-0a1b2c3d", folder);
        Assert.Equal(folder + "/CON_x.bak.enc", ArtifactKeys.DataKey(folder, "CON_x.bak", encrypted: true));
        Assert.Equal(folder + "/manifest.json.enc", ArtifactKeys.ManifestKey(folder, encrypted: true));
        Assert.Equal(folder + "/manifest.json", ArtifactKeys.ManifestKey(folder, encrypted: false));
        Assert.True(ArtifactKeys.IsManifestKey(folder + "/manifest.json.enc", out var encrypted));
        Assert.True(encrypted);
        Assert.False(ArtifactKeys.IsManifestKey(folder + "/data.bak", out _));
        Assert.Throws<StorageException>(() => ArtifactKeys.Folder("a/../b", "Sales", "20260102T030405678Z-0a1b2c3d"));
    }

    [Fact]
    public void ErrorsAreClassifiedForRetryDecisions()
    {
        Assert.Equal(StorageErrorKind.Transient, StorageException.Classify(new IOException("x")).Kind);
        Assert.Equal(StorageErrorKind.Transient, StorageException.Classify(new TimeoutException()).Kind);
        Assert.Equal(StorageErrorKind.Transient, StorageException.Classify(new HttpRequestException()).Kind);
        Assert.Equal(StorageErrorKind.NotFound, StorageException.Classify(new FileNotFoundException()).Kind);
        Assert.Equal(StorageErrorKind.Authentication, StorageException.Classify(new UnauthorizedAccessException()).Kind);
        Assert.Equal(StorageErrorKind.Permanent, StorageException.Classify(new InvalidOperationException()).Kind);
        var own = new StorageException(StorageErrorKind.ImmutableRefused, StorageErrorCodes.ObjectImmutable, "locked");
        Assert.Same(own, StorageException.Classify(own));
    }
}
