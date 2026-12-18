using System.Security.Cryptography;
using System.Text;
using Laganor.Core.Configuration;
using Laganor.Core.Updates;
using Xunit;

namespace Laganor.Core.Tests.Updates;

public sealed class ReleaseFeedTests : IDisposable
{
    private static readonly string Releases = string.Join("/", "https:", string.Empty, "github.com", "logonsys", "laganor", "releases");

    private static readonly string Document = $$"""
        {"schema":1,"product":"laganor","version":"1.4.0","published":"2026-12-20T10:00:00Z","security":true,
         "notes":"{{Releases}}/tag/v1.4.0",
         "files":[{"name":"laganor-1.4.0-win-x64.msi","sha256":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef","url":"{{Releases}}/download/v1.4.0/laganor-1.4.0-win-x64.msi"}]}
        """;

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ECDsa _other = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    [Fact]
    public void ASignedAnnouncementIsRead()
    {
        var bytes = Encoding.UTF8.GetBytes(Document);

        var announcement = ReleaseFeed.Read(bytes, Sign(_key, bytes), [Pem(_other), Pem(_key)]);

        Assert.Equal("1.4.0", announcement.Version.ToString());
        Assert.Equal(new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero), announcement.Published);
        Assert.True(announcement.Security);
        Assert.Equal(new Uri(Releases + "/tag/v1.4.0"), announcement.Notes);
        var file = Assert.Single(announcement.Files);
        Assert.Equal("laganor-1.4.0-win-x64.msi", file.Name);
        Assert.Equal(64, file.Sha256.Length);
    }

    [Fact]
    public void AnAnnouncementSignedByAnotherKeyOrChangedAfterSigningIsRefusedBeforeItIsParsed()
    {
        var bytes = Encoding.UTF8.GetBytes(Document);
        var changed = Encoding.UTF8.GetBytes(Document.Replace("1.4.0", "9.9.9", StringComparison.Ordinal));
        var garbage = Encoding.UTF8.GetBytes("not json at all");

        Assert.Equal(ReleaseFeedErrors.SignatureInvalid, Assert.Throws<ReleaseFeedException>(() => ReleaseFeed.Read(bytes, Sign(_other, bytes), [Pem(_key)])).Code);
        Assert.Equal(ReleaseFeedErrors.SignatureInvalid, Assert.Throws<ReleaseFeedException>(() => ReleaseFeed.Read(changed, Sign(_key, bytes), [Pem(_key)])).Code);
        Assert.Equal(ReleaseFeedErrors.SignatureInvalid, Assert.Throws<ReleaseFeedException>(() => ReleaseFeed.Read(garbage, [1, 2, 3], [Pem(_key)])).Code);
        Assert.Equal(ReleaseFeedErrors.NoKey, Assert.Throws<ReleaseFeedException>(() => ReleaseFeed.Read(bytes, Sign(_key, bytes), [])).Code);
        Assert.Equal(ReleaseFeedErrors.TooLarge, Assert.Throws<ReleaseFeedException>(() => ReleaseFeed.Read(new byte[ReleaseFeed.MaxDocumentBytes + 1], Sign(_key, bytes), [Pem(_key)])).Code);
    }

    [Theory]
    [InlineData("\"schema\":1", "\"schema\":2")]
    [InlineData("\"product\":\"laganor\"", "\"product\":\"other\"")]
    [InlineData("\"version\":\"1.4.0\"", "\"version\":\"1.4\"")]
    [InlineData("\"security\":true", "\"security\":\"yes\"")]
    [InlineData("\"notes\":\"https:", "\"notes\":\"http:")]
    [InlineData("\"name\":\"laganor-1.4.0-win-x64.msi\"", "\"name\":\"../laganor.msi\"")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "0123")]
    [InlineData("\"url\":\"https:", "\"url\":\"ftp:")]
    public void ASignedAnnouncementWithAnInvalidFieldIsRefused(string field, string replacement)
    {
        var bytes = Encoding.UTF8.GetBytes(Document.Replace(field, replacement, StringComparison.Ordinal));

        var refused = Assert.Throws<ReleaseFeedException>(() => ReleaseFeed.Read(bytes, Sign(_key, bytes), [Pem(_key)]));

        Assert.Equal(ReleaseFeedErrors.DocumentInvalid, refused.Code);
    }

    [Theory]
    [InlineData("1.3.0", "1.3.1", -1)]
    [InlineData("1.3.1-dev", "1.3.1", -1)]
    [InlineData("1.3.1-dev+abc123", "1.3.1-dev", 0)]
    [InlineData("1.10.0", "1.9.9", 1)]
    [InlineData("2.0.0-alpha", "2.0.0-alpha.1", -1)]
    [InlineData("2.0.0-alpha.1", "2.0.0-alpha.beta", -1)]
    [InlineData("2.0.0-beta.2", "2.0.0-beta.11", -1)]
    [InlineData("2.0.0-rc.1", "2.0.0", -1)]
    public void VersionsAreOrderedBySemanticVersioning(string left, string right, int expected)
    {
        Assert.True(ReleaseVersion.TryParse(left, out var a));
        Assert.True(ReleaseVersion.TryParse(right, out var b));

        Assert.Equal(expected, Math.Sign(a.CompareTo(b)));
        Assert.Equal(-expected, Math.Sign(b.CompareTo(a)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1.3")]
    [InlineData("1.3.0.1")]
    [InlineData("01.3.0")]
    [InlineData("1.3.0-")]
    [InlineData("1.3.0-dev..1")]
    [InlineData(" 1.3.0")]
    [InlineData("v1.3.0")]
    public void AnythingElseIsNotAVersion(string text)
        => Assert.False(ReleaseVersion.TryParse(text, out _));

    [Theory]
    [InlineData("https", "github.com/logonsys/laganor/releases/latest/download/release.json", true)]
    [InlineData("https", "mirror.example:8443/laganor/release.json", true)]
    [InlineData("http", "mirror.example/release.json", false)]
    [InlineData("https", "user:secret@mirror.example/release.json", false)]
    [InlineData("https", "mirror.example/release.json?x=1", false)]
    [InlineData(null, "mirror.example/release.json", false)]
    [InlineData(null, "", false)]
    public void TheFeedIsAnHttpsAddressWithoutCredentials(string? scheme, string rest, bool valid)
        => Assert.Equal(valid, UpdateOptions.IsValidFeed(scheme is null ? rest : scheme + Uri.SchemeDelimiter + rest));

    [Fact]
    public void TheSignatureIsReadBesideTheFeed()
        => Assert.Equal(
            new Uri(Releases + "/latest/download/release.json.sig"),
            UpdateOptions.SignatureOf(new Uri(UpdateOptions.DefaultFeed)));

    [Fact]
    public void TheBuiltInKeysAreAnActiveAndASpareP256Key()
    {
        var keys = ReleaseKeys.Trusted.Select(pem =>
        {
            using var key = ECDsa.Create();
            key.ImportFromPem(pem);
            Assert.Equal(256, key.KeySize);
            return Convert.ToHexString(key.ExportSubjectPublicKeyInfo());
        }).ToList();

        Assert.Equal([ReleaseKeys.Active, ReleaseKeys.Spare], ReleaseKeys.Trusted);
        Assert.Equal(2, keys.Distinct(StringComparer.Ordinal).Count());
    }

    public void Dispose()
    {
        _key.Dispose();
        _other.Dispose();
    }

    private static byte[] Sign(ECDsa key, byte[] data) => key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

    private static string Pem(ECDsa key) => key.ExportSubjectPublicKeyInfoPem();
}
