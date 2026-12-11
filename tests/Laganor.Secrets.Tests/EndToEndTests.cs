using System.Text.Json.Nodes;
using DotNet.Testcontainers.Configurations;
using Laganor.Core.Configuration;
using Laganor.Core.Secrets;
using Laganor.Core.Secrets.External;
using Laganor.Engines.PostgreSql;
using Laganor.Secrets.HashiCorp;
using Testcontainers.PostgreSql;
using Xunit;

namespace Laganor.Secrets.Tests;

[Trait("Category", "Integration")]
public sealed class EndToEndTests(OpenBaoFixture bao) : IClassFixture<OpenBaoFixture>
{
    private const string DatabaseUser = "laganor_backup";
    private const string DatabasePassword = "Pg-Password-From-OpenBao-7";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ThePostgreSqlEngineSignsInWithThePasswordThatComesFromOpenBao()
    {
        TestcontainersSettings.ResourceReaperEnabled = false;
        await using var postgres = new PostgreSqlBuilder("postgres:19.0-alpine")
            .WithName(Containers.Name("pg"))
            .WithLabel(Containers.Label, "postgresql")
            .WithUsername(DatabaseUser)
            .WithPassword(DatabasePassword)
            .Build();
        await postgres.StartAsync(Ct);

        var path = "app/pg-" + Guid.NewGuid().ToString("N")[..8];
        await bao.WriteKv2Async(path, new JsonObject { ["username"] = DatabaseUser, ["password"] = DatabasePassword });
        var source = new SecretSource
        {
            Id = "corp-bao",
            Name = "Corporate OpenBao",
            Kind = HashiCorpKvProvider.ProviderKind,
            Settings = new JsonObject { [HashiCorpKvProvider.AddressSetting] = bao.Address },
            RefreshMinutes = 15,
        };
        var directory = new OneSource(source);
        var vault = new MemorySecrets();
        vault.SetString(SecretSourceSecretNames.For(source.Id, HashiCorpKvProvider.TokenSecret), await bao.ReaderTokenAsync());
        using var provider = new HashiCorpKvProvider(TimeProvider.System);
        using var resolver = new ExternalSecretResolver(directory, new SecretSourceProviderRegistry([provider]), vault, TimeProvider.System);
        var secrets = new ReferencingSecretStore(vault, directory, () => resolver);
        secrets.SetReference(new ExternalSecretReference("db-password-erp", source.Id, path, "password"));

        var profile = new ServerProfile
        {
            Id = "erp",
            Name = "ERP",
            Engine = PostgreSqlEngine.EngineId,
            Connection = new ConnectionOptions
            {
                Host = postgres.Hostname,
                Port = postgres.GetMappedPublicPort(5432),
                UserName = DatabaseUser,
                PasswordSecretName = "db-password-erp",
                ConnectTimeoutSeconds = 30,
            },
        };
        new PostgreSqlSettings { SslMode = PostgreSqlSslMode.Disable }.ApplyTo(profile);

        await using (var connection = await new PostgreSqlConnectionFactory(secrets).OpenAsync(profile, cancellationToken: Ct))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT current_user";
            Assert.Equal(DatabaseUser, await command.ExecuteScalarAsync(Ct));
        }

        Assert.False(vault.Exists("db-password-erp"));
        Assert.True(resolver.Statuses().Single().Available);

        await bao.WriteKv2Async(path, new JsonObject { ["password"] = "Some-Other-Password-8" });
        await resolver.RefreshAsync(directory.FindReference("db-password-erp")!, force: true, Ct);
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => new PostgreSqlConnectionFactory(secrets).OpenAsync(profile, cancellationToken: Ct));
        Assert.DoesNotContain("Some-Other-Password-8", refused.ToString(), StringComparison.Ordinal);
    }
}
