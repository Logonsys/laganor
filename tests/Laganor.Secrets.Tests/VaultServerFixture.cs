using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace Laganor.Secrets.Tests;

public abstract class VaultServerFixture : IAsyncLifetime
{
    public const int Port = 8200;
    public const string RootToken = "root-token-for-laganor-tests";
    public const string ReaderPolicy = "laganor-reader";

    private IContainer? _container;
    private HttpClient? _client;

    protected abstract string Image { get; }

    protected abstract string Kind { get; }

    protected abstract string Binary { get; }

    protected abstract string TokenVariable { get; }

    public string Address { get; private set; } = "";

    public string RoleId { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        TestcontainersSettings.ResourceReaperEnabled = false;
        _container = new ContainerBuilder(Image)
            .WithName(Containers.Name(Kind))
            .WithLabel(Containers.Label, Kind)
            .WithEnvironment(TokenVariable, RootToken)
            .WithEnvironment("SKIP_SETCAP", "true")
            .WithCommand("server", "-dev", "-dev-listen-address=0.0.0.0:" + Port, "-dev-root-token-id=" + RootToken)
            .WithEntrypoint(Binary)
            .WithPortBinding(Port, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(Port).ForPath("/v1/sys/health")))
            .Build();
        await _container.StartAsync().ConfigureAwait(false);
        Address = Containers.Http("127.0.0.1", _container.GetMappedPublicPort(Port));
        _client = new HttpClient { BaseAddress = new Uri(Address + "/v1/") };
        _client.DefaultRequestHeaders.Add("X-Vault-Token", RootToken);

        await SendAsync(HttpMethod.Post, "sys/mounts/transit", new JsonObject { ["type"] = "transit" }).ConfigureAwait(false);
        await SendAsync(HttpMethod.Post, "transit/keys/laganor", new JsonObject()).ConfigureAwait(false);
        await SendAsync(HttpMethod.Post, "sys/mounts/kv1", new JsonObject { ["type"] = "kv", ["options"] = new JsonObject { ["version"] = "1" } }).ConfigureAwait(false);
        await SendAsync(HttpMethod.Post, "sys/auth/approle", new JsonObject { ["type"] = "approle" }).ConfigureAwait(false);
        await SendAsync(HttpMethod.Put, "sys/policies/acl/" + ReaderPolicy, new JsonObject
        {
            ["policy"] = "path \"secret/data/app/" + "*\" { capabilities = [\"read\"] }\npath \"transit/encrypt/laganor\" { capabilities = [\"update\"] }\npath \"transit/decrypt/laganor\" { capabilities = [\"update\"] }",
        }).ConfigureAwait(false);
        await SendAsync(HttpMethod.Post, "auth/approle/role/laganor", new JsonObject { ["token_policies"] = ReaderPolicy, ["token_ttl"] = "1h" }).ConfigureAwait(false);
        var role = await SendAsync(HttpMethod.Get, "auth/approle/role/laganor/role-id", null).ConfigureAwait(false);
        RoleId = role.GetProperty("data").GetProperty("role_id").GetString()!;
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }

        GC.SuppressFinalize(this);
    }

    public async Task<string> SecretIdAsync()
    {
        var secret = await SendAsync(HttpMethod.Post, "auth/approle/role/laganor/secret-id", new JsonObject()).ConfigureAwait(false);
        return secret.GetProperty("data").GetProperty("secret_id").GetString()!;
    }

    public async Task<string> ReaderTokenAsync()
    {
        var token = await SendAsync(HttpMethod.Post, "auth/token/create", new JsonObject { ["policies"] = new JsonArray(ReaderPolicy), ["ttl"] = "1h" }).ConfigureAwait(false);
        return token.GetProperty("auth").GetProperty("client_token").GetString()!;
    }

    public Task RevokeAsync(string token) => SendAsync(HttpMethod.Post, "auth/token/revoke", new JsonObject { ["token"] = token });

    public Task WriteKv2Async(string path, JsonObject data) => SendAsync(HttpMethod.Post, "secret/data/" + path, new JsonObject { ["data"] = data });

    public Task DestroyLatestAsync(string path) => SendAsync(HttpMethod.Delete, "secret/data/" + path, null);

    public Task WriteKv1Async(string path, JsonObject data) => SendAsync(HttpMethod.Post, "kv1/" + path, data);

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, JsonObject? body)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        using var response = await _client!.SendAsync(request).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Vault setup call {method} {path} failed: {(int)response.StatusCode} {text}");
        }

        return text.Length == 0 ? default : JsonElement.Parse(text);
    }
}

public sealed class OpenBaoFixture : VaultServerFixture
{
    protected override string Image => "openbao/openbao:2.7.3";

    protected override string Kind => "openbao";

    protected override string Binary => "bao";

    protected override string TokenVariable => "BAO_DEV_ROOT_TOKEN_ID";
}

public sealed class HashiCorpVaultFixture : VaultServerFixture
{
    protected override string Image => "hashicorp/vault:2.2.2";

    protected override string Kind => "vault";

    protected override string Binary => "vault";

    protected override string TokenVariable => "VAULT_DEV_ROOT_TOKEN_ID";
}
