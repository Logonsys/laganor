using System.Text;
using Laganor.Platform.Credentials;
using Xunit;

namespace Laganor.Platform.Tests;

public sealed class UserCredentialStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "laganor-credentials", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void AStoredCredentialIsReadBackButNeverLiesOnDiskInPlainText()
    {
        var store = new UserCredentialStore(new FakeEnvironment().Set(UserCredentialStore.DirectoryVariable, _directory));
        var secret = Encoding.UTF8.GetBytes("lgn_live_token_that_must_not_leak_0123456789");

        store.Save("profile-default", secret);

        var file = Path.Combine(_directory, "profile-default" + UserCredentialStore.FileSuffix);
        Assert.Equal(_directory, store.Location);
        Assert.Equal(secret, store.Load("profile-default"));
        if (OperatingSystem.IsWindows())
        {
            Assert.DoesNotContain("lgn_live_token", Encoding.UTF8.GetString(File.ReadAllBytes(file)), StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_directory));
        }

        Assert.Empty(Directory.GetFiles(_directory, "*.tmp-*"));
        Assert.True(store.Delete("profile-default"));
        Assert.Null(store.Load("profile-default"));
        Assert.False(store.Delete("profile-default"));
    }

    [Fact]
    public void ACredentialFileOthersCanReadIsRefused()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "File modes are a Unix concept; on Windows the credential is protected with DPAPI for the current user.");

        var store = new UserCredentialStore(new FakeEnvironment().Set(UserCredentialStore.DirectoryVariable, _directory));
        store.Save("profile-default", "token"u8);
        var file = Path.Combine(_directory, "profile-default" + UserCredentialStore.FileSuffix);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
        }

        Assert.Throws<UnauthorizedAccessException>(() => store.Load("profile-default"));
    }

    [Fact]
    public void ACredentialProtectedForAnotherWindowsAccountCannotBeRead()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI exists only on Windows.");

        var store = new UserCredentialStore(new FakeEnvironment().Set(UserCredentialStore.DirectoryVariable, _directory));
        store.Save("profile-default", "token"u8);
        var file = Path.Combine(_directory, "profile-default" + UserCredentialStore.FileSuffix);
        var bytes = File.ReadAllBytes(file);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(file, bytes);

        Assert.Throws<InvalidDataException>(() => store.Load("profile-default"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../escape")]
    [InlineData("Profile")]
    public void NamesThatCouldLeaveTheDirectoryAreRefused(string name)
    {
        var store = new UserCredentialStore(new FakeEnvironment().Set(UserCredentialStore.DirectoryVariable, _directory));
        Assert.Throws<ArgumentException>(() => store.Save(name, "x"u8));
    }
}
