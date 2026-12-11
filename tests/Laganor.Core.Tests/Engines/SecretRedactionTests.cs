using Laganor.Core.Engines;
using Xunit;

namespace Laganor.Core.Tests.Engines;

public sealed class SecretRedactionTests
{
    [Fact]
    public void TransientCredentialNeverPrintsThePassword()
    {
        var credential = TransientCredential.WithPassword("backup", "s3cret!");

        Assert.Equal("s3cret!", credential.Password);
        Assert.DoesNotContain("s3cret!", credential.ToString(), StringComparison.Ordinal);
        Assert.Contains("backup", credential.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void IntegratedCredentialHasNoUserOrPassword()
    {
        var credential = TransientCredential.Integrated();

        Assert.True(credential.IntegratedAuthentication);
        Assert.Null(credential.UserName);
        Assert.Null(credential.Password);
    }

    [Fact]
    public void PasswordCredentialRequiresAUserName()
        => Assert.Throws<ArgumentException>(() => TransientCredential.WithPassword(" ", "x"));

    [Fact]
    public void BackupLoginRequestNeverPrintsThePassword()
    {
        var request = new BackupLoginRequest("laganor_backup", false, "s3cret!");

        Assert.DoesNotContain("s3cret!", request.ToString(), StringComparison.Ordinal);
        Assert.Contains("laganor_backup", request.ToString(), StringComparison.Ordinal);
    }
}
