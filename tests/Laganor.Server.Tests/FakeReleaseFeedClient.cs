using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Laganor.Server.Updates;

namespace Laganor.Server.Tests;

internal sealed class FakeReleaseFeedClient : IReleaseFeedClient, IDisposable
{
    public const string InstalledVersion = "1.3.0";

    private static readonly string Releases = string.Join("/", "https:", string.Empty, "github.com", "logonsys", "laganor", "releases");

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private int _calls;

    public FakeReleaseFeedClient() => Announce(InstalledVersion);

    public string PublicKey => _key.ExportSubjectPublicKeyInfoPem();

    public byte[] Document { get; private set; } = [];

    public byte[] Signature { get; private set; } = [];

    public bool Unreachable { get; set; }

    public int Calls => Volatile.Read(ref _calls);

    public Uri? LastFeed { get; private set; }

    public void Announce(string version, bool security = false)
    {
        var json = string.Create(CultureInfo.InvariantCulture, $$"""
            {"schema":1,"product":"laganor","version":"{{version}}","published":"2026-12-20T10:00:00Z","security":{{(security ? "true" : "false")}},
             "notes":"{{Releases}}/tag/v{{version}}",
             "files":[{"name":"laganor-{{version}}-win-x64.msi","sha256":"{{new string('a', 64)}}","url":"{{Releases}}/download/v{{version}}/laganor-{{version}}-win-x64.msi"}]}
            """);
        Document = Encoding.UTF8.GetBytes(json);
        Signature = _key.SignData(Document, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }

    public void Tamper(string version)
        => Document = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Document).Replace($"\"version\":\"{InstalledVersion}\"", $"\"version\":\"{version}\"", StringComparison.Ordinal));

    public Task<(byte[] Document, byte[] Signature)> DownloadAsync(Uri feed, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        LastFeed = feed;
        return Unreachable
            ? Task.FromException<(byte[], byte[])>(new HttpRequestException("unreachable for tests"))
            : Task.FromResult((Document, Signature));
    }

    public void Dispose() => _key.Dispose();
}
