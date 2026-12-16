using Laganor.Server.Api;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class KeyFileLocationTests
{
    [Fact]
    public void AKeyFileIsBesideTheVaultOnlyInsideTheDataFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "laganor-data");

        Assert.True(KeyReports.IsInside(root, Path.Combine(root, "private", "vault.key")));
        Assert.False(KeyReports.IsInside(root, Path.Combine(Path.GetTempPath(), "laganor-data-other", "vault.key")));
        Assert.False(KeyReports.IsInside(root, Path.Combine(Path.GetTempPath(), "secrets", "vault.key")));
        Assert.False(KeyReports.IsInside(root, Path.Combine(root, "..", "vault.key")));
    }
}
