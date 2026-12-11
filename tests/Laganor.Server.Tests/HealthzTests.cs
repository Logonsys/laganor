using System.Net;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class HealthzTests
{
    [Fact]
    public async Task HealthzReportsOnlyTheStatusEvenDuringSetup()
    {
        await using var factory = new LaganorFactory();
        using var client = factory.RawClient();

        using var response = await client.GetAsync(new Uri("/healthz", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"status\":\"ok\"}", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }
}
