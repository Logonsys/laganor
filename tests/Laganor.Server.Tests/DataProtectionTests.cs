using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class DataProtectionTests
{
    [Fact]
    public async Task DataProtectionKeysAreNeverWrittenToDisk()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();

        var provider = factory.Service<IDataProtectionProvider>();

        Assert.IsType<EphemeralDataProtectionProvider>(provider);
    }
}
