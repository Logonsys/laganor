using Laganor.Core.Secrets;
using Laganor.Server.Api;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class StagingShareNameTests
{
    [Fact]
    public void EachMachineAndShareGetsItsOwnVaultEntry()
    {
        var first = StagingShareEndpoints.SecretNameFor("sql01", "laganor-staging");
        var second = StagingShareEndpoints.SecretNameFor("sql01-laganor", "staging");
        var again = StagingShareEndpoints.SecretNameFor(" SQL01 ", "Laganor-Staging");
        var longName = StagingShareEndpoints.SecretNameFor(new string('a', 200), "share");
        var otherLong = StagingShareEndpoints.SecretNameFor(new string('a', 200) + "b", "share");

        Assert.NotEqual(first, second);
        Assert.Equal(first, again);
        Assert.StartsWith("staging-share-sql01-laganor-staging-", first, StringComparison.Ordinal);
        Assert.NotEqual(longName, otherLong);
        Assert.All(new[] { first, second, longName, otherLong }, name => Assert.True(SecretNames.IsValid(name), name));
    }
}
