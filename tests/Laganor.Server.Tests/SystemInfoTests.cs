using System.Net;
using Laganor.Core.Configuration;
using Laganor.Persistence.Profiles;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class SystemInfoTests
{
    [Fact]
    public async Task SystemInfoReportsVersionChecksTlsAndNextFireTimes()
    {
        await using var factory = new LaganorFactory().With("Server:Tls:Mode", "self-signed");
        using var admin = await factory.CompleteSetupAsync();
        await factory.Service<IServerProfileRepository>().CreateAsync(
            new ServerProfile
            {
                Id = "erp",
                Name = "ERP",
                Engine = "sqlserver",
                Jobs = [Laganor.Core.Jobs.BackupJob.ImplicitFull("0 0 2 * * ?")],
                Connection = new ConnectionOptions { Host = "erp.example", ConnectTimeoutSeconds = 15 },
            },
            TestContext.Current.CancellationToken);
        factory.Time.Advance(TimeSpan.FromMinutes(3));

        JsonElementWaiter? jobs = null;
        await LaganorFactory.WaitForAsync(async () =>
        {
            var info = await admin.JsonAsync("/api/v1/system/info");
            jobs = new JsonElementWaiter(info);
            return info.GetProperty("scheduler").GetProperty("jobs").GetArrayLength() == 1;
        });

        var body = jobs!.Value;
        Assert.Equal("Laganor", body.GetProperty("product").GetString());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("version").GetString()));
        Assert.True(body.GetProperty("uptimeSeconds").GetInt64() >= 180);
        Assert.Equal("Console", body.GetProperty("runMode").GetString());
        var job = body.GetProperty("scheduler").GetProperty("jobs")[0];
        Assert.Equal("erp", job.GetProperty("serverId").GetString());
        Assert.Equal("full", job.GetProperty("jobId").GetString());
        Assert.True(job.GetProperty("nextFireUtc").GetDateTimeOffset() > factory.Time.GetUtcNow());
        var certificate = body.GetProperty("network").GetProperty("certificate");
        Assert.Equal("self-signed", certificate.GetProperty("source").GetString());
        Assert.Matches("^([0-9A-F]{2}:){31}[0-9A-F]{2}$", certificate.GetProperty("fingerprintSha256").GetString());
        Assert.Equal("self-signed", body.GetProperty("network").GetProperty("tlsMode").GetString());
        Assert.False(body.GetProperty("network").GetProperty("reachableFromNetwork").GetBoolean());
        Assert.Contains(factory.Logs.Events, e => e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture).Contains(certificate.GetProperty("fingerprintSha256").GetString()!, StringComparison.Ordinal));
        Assert.DoesNotContain("password", body.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TheOpenApiDocumentIsServedToAdministrators()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();

        using var response = await admin.GetAsync("/api/v1/openapi.json");
        var document = await response.Body();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Laganor API", document.GetProperty("info").GetProperty("title").GetString());
        var paths = document.GetProperty("paths");
        foreach (var path in new[] { "/api/v1/auth/sign-in", "/api/v1/users/{id}", "/api/v1/tokens", "/api/v1/system/info", "/api/v1/setup" })
        {
            Assert.True(paths.TryGetProperty(path, out _), path);
        }
    }

    private sealed record JsonElementWaiter(System.Text.Json.JsonElement Value);
}
