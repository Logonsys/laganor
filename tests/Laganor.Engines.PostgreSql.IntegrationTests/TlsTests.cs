using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DotNet.Testcontainers.Builders;
using Laganor.Core.Engines;
using Laganor.Core.Preflight;
using Testcontainers.PostgreSql;
using Xunit;

namespace Laganor.Engines.PostgreSql.IntegrationTests;

public sealed class TlsFixture : PostgreSqlFixture
{
    public const string Database = "laganor_tls";
    private const string RejectPlainScript = "sed -i '1i hostnossl all all all reject' \"$PGDATA/pg_hba.conf\"\n";

    public TlsFixture()
        : base(Postgres19Fixture.Image19)
    {
        Directory.CreateDirectory(CertificateDirectory);
        WriteCertificates();
    }

    public string CertificateDirectory => Path.Combine(RootDirectory, "certs");

    public string CaPath => Path.Combine(CertificateDirectory, "ca.pem");

    public string ForeignCaPath => Path.Combine(CertificateDirectory, "foreign-ca.pem");

    protected override PostgreSqlSslMode DefaultSslMode => PostgreSqlSslMode.Require;

    protected override PostgreSqlBuilder Configure(PostgreSqlBuilder builder)
        => builder
            .WithSsl(Path.Combine(CertificateDirectory, "server.pem"), Path.Combine(CertificateDirectory, "server.key"), CaPath)
            .WithResourceMapping(Encoding.UTF8.GetBytes(RejectPlainScript), FilePath.Of("/docker-entrypoint-initdb.d/00-reject-plain.sh"));

    protected override async Task SeedAsync()
    {
        await ExecuteAsync($"CREATE DATABASE {Database}").ConfigureAwait(false);
        await ExecuteAsync("CREATE TABLE t (id int PRIMARY KEY, v text); INSERT INTO t SELECT g, 'row ' || g FROM generate_series(1, 50) g;", Database)
            .ConfigureAwait(false);
    }

    private void WriteCertificates()
    {
        var now = TimeProvider.System.GetUtcNow();
        using var caKey = RSA.Create(2048);
        using var ca = CreateAuthority("CN=Laganor Test CA", caKey, now);
        using var serverKey = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, includeKeyIdentifier: true, includeIssuerAndSerial: false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        names.AddIpAddress(IPAddress.IPv6Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var server = request.Create(ca, now.AddDays(-1), now.AddDays(30), RandomNumberGenerator.GetBytes(16));

        File.WriteAllText(CaPath, ca.ExportCertificatePem());
        File.WriteAllText(Path.Combine(CertificateDirectory, "server.pem"), server.ExportCertificatePem());
        File.WriteAllText(Path.Combine(CertificateDirectory, "server.key"), serverKey.ExportPkcs8PrivateKeyPem());

        using var foreignKey = RSA.Create(2048);
        using var foreign = CreateAuthority("CN=Someone Else CA", foreignKey, now);
        File.WriteAllText(ForeignCaPath, foreign.ExportCertificatePem());
    }

    private static X509Certificate2 CreateAuthority(string subject, RSA key, DateTimeOffset now)
    {
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));
    }
}

[CollectionDefinition(Name)]
public sealed class TlsGroup : ICollectionFixture<TlsFixture>
{
    public const string Name = "PostgreSqlTls";
}

[Collection(TlsGroup.Name)]
[Trait("Category", "Integration")]
public sealed class TlsTests(TlsFixture fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RequiredTlsConnectsEncryptedButReportsTheUnverifiedCertificate()
    {
        var server = fixture.Profile("it-tls-require", PostgreSqlFixture.AdminUser, PostgreSqlFixture.AdminSecretName, TlsFixture.Database);

        var info = await fixture.Catalog().GetServerInfoAsync(server, cancellationToken: Token);
        var report = await fixture.Preflight().RunAsync(server, cancellationToken: Token);

        Assert.True(info.Ssl);
        Assert.Equal(PostgreSqlPreflightFindings.TlsUnverified, report.Checks.First(c => c.Kind == PostgreSqlPreflightChecks.Tls).Finding);
    }

    [Fact]
    public async Task APlainConnectionIsRejectedByTheServer()
    {
        var server = fixture.Profile("it-tls-off", PostgreSqlFixture.AdminUser, PostgreSqlFixture.AdminSecretName, s => s.SslMode = PostgreSqlSslMode.Disable);

        var test = await fixture.Catalog().TestConnectionAsync(server, cancellationToken: Token);
        var ex = await Assert.ThrowsAsync<EngineOperationException>(() => fixture.BackupAsync(server, TlsFixture.Database, cancellationToken: Token));

        Assert.False(test.Success);
        Assert.Equal(PostgreSqlErrorCodes.ConnectionRejected, ex.Code);
    }

    [Fact]
    public async Task VerifiedTlsCarriesTheDumpAndTheRestoreThroughTheTools()
    {
        fixture.RequireTools();
        var server = fixture.Profile(
            "it-tls-verify",
            PostgreSqlFixture.AdminUser,
            PostgreSqlFixture.AdminSecretName,
            s =>
            {
                s.SslMode = PostgreSqlSslMode.VerifyFull;
                s.RootCertificatePath = fixture.CaPath;
            },
            TlsFixture.Database);
        server.Connection.Host = "localhost";
        var restored = "laganor_tls_copy";

        var report = await fixture.Preflight().RunAsync(server, cancellationToken: Token);
        var artifact = await fixture.BackupAsync(server, TlsFixture.Database, cancellationToken: Token);
        try
        {
            var result = await fixture.BackupService().RestoreDatabaseAsync(fixture.Staged(server, artifact.Path), restored, new PostgreSqlRestoreOptions(), cancellationToken: Token);

            Assert.True(report.Ready, string.Join("; ", report.Checks.Where(c => c.Status == CheckStatus.Error).Select(c => $"{c.Finding} {c.Detail}")));
            Assert.Equal(PostgreSqlPreflightFindings.TlsVerified, report.Checks.First(c => c.Kind == PostgreSqlPreflightChecks.Tls).Finding);
            Assert.True(result.Succeeded);
            Assert.Equal(50L, await fixture.ScalarAsync<long>("SELECT count(*) FROM t", restored));
        }
        finally
        {
            File.Delete(artifact.Path);
            await fixture.DropDatabaseIfExistsAsync(restored);
        }
    }

    [Fact]
    public async Task ACertificateFromAnotherAuthorityIsRefused()
    {
        var server = fixture.Profile(
            "it-tls-foreign",
            PostgreSqlFixture.AdminUser,
            PostgreSqlFixture.AdminSecretName,
            s =>
            {
                s.SslMode = PostgreSqlSslMode.VerifyFull;
                s.RootCertificatePath = fixture.ForeignCaPath;
            });
        server.Connection.Host = "localhost";

        var test = await fixture.Catalog().TestConnectionAsync(server, cancellationToken: Token);
        var ex = await Assert.ThrowsAsync<EngineOperationException>(() => fixture.Catalog().GetServerInfoAsync(server, cancellationToken: Token));

        Assert.False(test.Success);
        Assert.Equal(PostgreSqlErrorCodes.TlsFailed, ex.Code);
    }
}
