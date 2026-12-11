using Laganor.Core.Engines;
using Laganor.Core.Preflight;
using Laganor.Core.Storage;
using Xunit;

namespace Laganor.Engines.SqlServer.Tests;

public sealed class DirectWriteTests
{
    private static readonly ObjectStoreLocation _location = new(new Uri("https:" + new string('/', 2) + "minio.lan:9000"), "backups", "us-east-1", "laganor", "AKIA") { SecretAccessKey = "secret" };

    private static SqlServerEnvironment Server(string edition, string version, int engineEdition = 3) => new()
    {
        MachineName = "sql01",
        Edition = edition,
        EngineEdition = engineEdition,
        ProductVersion = version,
        LoginName = "backup",
    };

    [Theory]
    [InlineData("Enterprise Edition (64-bit)", "16.0.4135.4", 3, true, true, true)]
    [InlineData("Developer Edition (64-bit)", "16.0.1000.6", 3, true, true, true)]
    [InlineData("Standard Edition (64-bit)", "16.0.1000.6", 2, true, true, true)]
    [InlineData("Web Edition (64-bit)", "16.0.1000.6", 2, false, false, true)]
    [InlineData("Express Edition (64-bit)", "16.0.1000.6", 4, false, false, false)]
    [InlineData("Enterprise Edition (64-bit)", "15.0.4385.2", 3, true, true, false)]
    public void TheEditionAndVersionDecideTheBackupFeatures(string edition, string version, int engineEdition, bool compression, bool encryption, bool s3)
    {
        var server = Server(edition, version, engineEdition);

        Assert.Equal((compression, encryption, s3), (server.SupportsBackupCompression, server.SupportsBackupEncryption, server.SupportsBackupToS3));
    }

    [Fact]
    public void ThePreflightNeverCallsDirectWritingSafeAndStopsOnAMissingFeature()
    {
        var databases = new[] { new DatabaseInfo("Sales", 1L << 30, IsOnline: true, IsSystem: false), new DatabaseInfo("Archive", 300L << 30, IsOnline: true, IsSystem: false) };
        var small = databases[..1];
        var enterprise = Server("Enterprise Edition (64-bit)", "16.0.4135.4");

        Assert.Equal((CheckStatus.Warning, SqlServerPreflightFindings.DirectWriteUnencrypted, null), SqlServerPreflight.DirectWriteFinding(enterprise, null, false, small, compression: true));
        Assert.Equal((CheckStatus.Warning, SqlServerPreflightFindings.DirectWriteNativeEncryption, "BackupCert"), SqlServerPreflight.DirectWriteFinding(enterprise, "BackupCert", true, small, compression: true));
        Assert.Equal((CheckStatus.Error, SqlServerDirectWriteCodes.CertificateMissing, "BackupCert"), SqlServerPreflight.DirectWriteFinding(enterprise, "BackupCert", false, small, compression: true));
        Assert.Equal((CheckStatus.Warning, SqlServerDirectWriteCodes.TooLarge, "Archive"), SqlServerPreflight.DirectWriteFinding(enterprise, null, false, databases, compression: true));
        Assert.Equal(SqlServerDirectWriteCodes.ExpressUnsupported, SqlServerPreflight.DirectWriteFinding(Server("Express Edition (64-bit)", "16.0.1", 4), null, false, small, true).Finding);
        Assert.Equal(SqlServerDirectWriteCodes.NeedsSqlServer2022, SqlServerPreflight.DirectWriteFinding(Server("Standard Edition (64-bit)", "15.0.1", 2), null, false, small, true).Finding);
        Assert.Equal(SqlServerDirectWriteCodes.EncryptionUnavailable, SqlServerPreflight.DirectWriteFinding(Server("Web Edition (64-bit)", "16.0.1", 2), "BackupCert", true, small, true).Finding);
    }

    [Fact]
    public void TheUrlStatementOnlyRaisesTheTransferSizeTogetherWithCompression()
    {
        var compressed = SqlStatements.BackupToUrl(BackupKind.Full, copyOnly: true, checksum: true, compression: true, certificate: "Backup]Cert");
        var plain = SqlStatements.BackupToUrl(BackupKind.Differential, copyOnly: true, checksum: false, compression: false, certificate: null);
        var log = SqlStatements.BackupToUrl(BackupKind.Log, copyOnly: true, checksum: true, compression: false, certificate: null);

        Assert.Equal("BACKUP DATABASE @database TO URL = @path WITH FORMAT, INIT, STATS = 5, COPY_ONLY, CHECKSUM, COMPRESSION, MAXTRANSFERSIZE = 20971520, ENCRYPTION (ALGORITHM = AES_256, SERVER CERTIFICATE = [Backup]]Cert]);", compressed);
        Assert.Equal("BACKUP DATABASE @database TO URL = @path WITH DIFFERENTIAL, FORMAT, INIT, STATS = 5;", plain);
        Assert.StartsWith("BACKUP LOG @database TO URL = @path WITH FORMAT", log, StringComparison.Ordinal);
        Assert.DoesNotContain("COPY_ONLY", log, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCredentialIsNamedAfterTheBackupFolderAndFallsBackToTheBucketWhenTooLong()
    {
        var url = SqlServerBackupService.S3Url(_location, "erp/Sales/20261210/Sales full.bak");
        var longUrl = SqlServerBackupService.S3Url(_location, new string('a', 120) + "/x.bak");

        Assert.Equal("s3:" + new string('/', 2) + "minio.lan:9000/backups/laganor/erp/Sales/20261210/Sales%20full.bak", url);
        Assert.Equal("s3:" + new string('/', 2) + "minio.lan:9000/backups/laganor/erp/Sales/20261210", SqlServerBackupService.CredentialNameFor(_location, url));
        Assert.Equal("s3:" + new string('/', 2) + "minio.lan:9000/backups", SqlServerBackupService.CredentialNameFor(_location, longUrl));
        Assert.Equal(200_000L * 1024 * 1024, SqlServerBackupService.MaxUrlBackupBytes(compression: true));
        Assert.Equal(100_000L * 1024 * 1024, SqlServerBackupService.MaxUrlBackupBytes(compression: false));
    }

    [Fact]
    public void TheCreateCredentialStatementQuotesTheNameAndSecret()
        => Assert.Equal(
            "CREATE CREDENTIAL [a]]b] WITH IDENTITY = N'S3 Access Key', SECRET = N'AK:it''s';",
            SqlStatements.CreateCredential("a]b", "S3 Access Key", "AK:it's"));
}
