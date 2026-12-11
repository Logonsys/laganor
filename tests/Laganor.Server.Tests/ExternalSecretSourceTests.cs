using System.Net;
using System.Text;
using System.Text.Json;
using Laganor.Core.Secrets;
using Laganor.Core.Secrets.External;
using Laganor.Server.Identity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class ExternalSecretSourceTests
{
    private const string ExternalPassword = "erp-password-from-the-corporate-vault";
    private const string SourceToken = "token-of-the-corporate-vault-for-tests";

    private static readonly string[] _vaultTarget = ["vault"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(ApiWorld World, CorporateVault Vault)> WorldAsync()
    {
        var vault = new CorporateVault();
        vault.Values["app/erp"] = "{\"user\":\"backup\",\"password\":\"" + ExternalPassword + "\"}";
        var world = await ApiWorld.CreateAsync(configure: services => services.AddSingleton<ISecretSourceProvider>(vault));
        return (world, vault);
    }

    private static async Task<JsonElement> CreateSecretSourceAsync(ApiWorld world)
    {
        using var response = await world.Admin.PostAsync("/api/v1/secret-sources", new
        {
            name = "Corporate vault",
            kind = CorporateVault.ProviderKind,
            settings = new { address = "https:" + "/" + "/vault.corp.example" },
            secrets = new { token = SourceToken },
        });
        var body = await response.Body();
        Assert.True(response.StatusCode == HttpStatusCode.Created, body.ToString());
        return body;
    }

    private static object Reference(string path = "app/erp", string field = "password", string sourceId = "corporate-vault")
        => new { password = new { sourceId, path, field } };

    private static async Task<HttpResponseMessage> SendRawAsync(ApiSession session, string path, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        request.Headers.Add(SessionCookie.CsrfHeader, session.Csrf);
        request.Headers.Add("Cookie", $"{SessionCookie.Name}={session.Cookie}");
        return await session.Client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task ASourcePasswordComesFromTheCorporateVaultAndNeverEntersLaganorsVault()
    {
        var (world, vault) = await WorldAsync();
        await using var owned = world;
        var options = await world.Admin.JsonAsync("/api/v1/secret-source-options");
        Assert.Equal(
            ["aws-secrets-manager", "azure-key-vault", "hashicorp-vault", "google-secret-manager", CorporateVault.ProviderKind],
            options.GetProperty("kinds").EnumerateArray().Select(k => k.GetProperty("kind").GetString()));

        var source = await CreateSecretSourceAsync(world);
        Assert.Equal("corporate-vault", source.GetProperty("id").GetString());
        Assert.True(source.GetProperty("secrets")[0].GetProperty("set").GetBoolean());
        Assert.DoesNotContain(SourceToken, source.ToString(), StringComparison.Ordinal);

        using (var probe = await world.Admin.PostAsync("/api/v1/secret-sources/probe", new { sourceId = "corporate-vault", path = "app/erp", field = "password" }))
        {
            var found = await probe.Body();
            Assert.True(found.GetProperty("found").GetBoolean(), found.ToString());
            Assert.Equal(ExternalPassword.Length, found.GetProperty("length").GetInt32());
            Assert.DoesNotContain(ExternalPassword, found.ToString(), StringComparison.Ordinal);
        }

        using (var probe = await world.Admin.PostAsync("/api/v1/secret-sources/probe", new { sourceId = "corporate-vault", path = "app/none" }))
        {
            var missing = await probe.Body();
            Assert.False(missing.GetProperty("found").GetBoolean());
            Assert.Equal(SecretSourceErrors.NotFound, missing.GetProperty("errorCode").GetString());
        }

        using (var created = await world.Admin.PostAsync("/api/v1/sources", new
        {
            id = "erp",
            name = "ERP",
            engine = Laganor.Core.Tests.Fakes.FakeEngine.GlobalsId,
            connection = new { host = "db.example", port = 5000, userName = "backup" },
            secretReferences = Reference(),
        }))
        {
            var body = await created.Body();
            Assert.True(created.StatusCode == HttpStatusCode.Created, body.ToString());
            var state = body.GetProperty("secrets")[0];
            Assert.True(state.GetProperty("set").GetBoolean());
            Assert.Equal("app/erp", state.GetProperty("reference").GetProperty("path").GetString());
            Assert.Equal("password", state.GetProperty("reference").GetProperty("field").GetString());
        }

        Assert.Equal(ExternalPassword, world.Factory.Service<ISecretStore>().GetString("db-password-erp"));
        Assert.False(world.Factory.Service<VaultSecretStore>().Exists("db-password-erp"));
        Assert.Equal(SourceToken, world.Factory.Service<VaultSecretStore>().GetString("secretsrc-corporate-vault-token"));
        Assert.Equal(SourceToken, vault.TokensSeen.Last());

        await world.CreateTargetAsync(secrets: new Dictionary<string, string> { [Laganor.Storage.Contract.InMemoryStorageProvider.AccessSecretName] = ApiWorld.TargetSecret });
        using (var attach = await world.Admin.PutAsync("/api/v1/sources/erp", new { storageTargets = _vaultTarget }, (await world.Admin.GetAsync("/api/v1/sources/erp")).ETag()))
        {
            Assert.Equal(HttpStatusCode.OK, attach.StatusCode);
        }

        await world.CreateKeyAsync();
        await world.BackupAsync("erp");

        var external = await world.Admin.JsonAsync("/api/v1/external-secrets");
        var entry = Assert.Single(external.EnumerateArray());
        Assert.Equal("source", entry.GetProperty("ownerType").GetString());
        Assert.Equal("erp", entry.GetProperty("ownerId").GetString());
        Assert.True(entry.GetProperty("available").GetBoolean());

        using (var delete = await world.Admin.DeleteAsync("/api/v1/secret-sources/corporate-vault", (await world.Admin.GetAsync("/api/v1/secret-sources/corporate-vault")).ETag()))
        {
            Assert.Equal(HttpStatusCode.BadRequest, delete.StatusCode);
            Assert.Contains(SecretSourceErrors.SourceInUse, (await delete.Body()).ToString(), StringComparison.Ordinal);
        }

        vault.Deny = true;
        using (var refresh = await world.Admin.PostAsync("/api/v1/external-secrets/refresh"))
        {
            var refreshed = Assert.Single((await refresh.Body()).EnumerateArray());
            Assert.False(refreshed.GetProperty("available").GetBoolean());
            Assert.Equal(SecretSourceErrors.Denied, refreshed.GetProperty("errorCode").GetString());
            Assert.False(string.IsNullOrEmpty(refreshed.GetProperty("errorMessage").GetString()));
        }

        Assert.Equal(SecretSourceErrors.Denied, Assert.Throws<SecretVaultException>(() => world.Factory.Service<ISecretStore>().GetString("db-password-erp")).Code);
        using (var typed = await world.Admin.PutAsync("/api/v1/sources/erp", new { password = "Typed-In-Password-1" }, (await world.Admin.GetAsync("/api/v1/sources/erp")).ETag()))
        {
            var body = await typed.Body();
            Assert.Equal(HttpStatusCode.OK, typed.StatusCode);
            Assert.False(body.GetProperty("secrets")[0].TryGetProperty("reference", out _));
        }

        Assert.Equal("Typed-In-Password-1", world.Factory.Service<VaultSecretStore>().GetString("db-password-erp"));
        Assert.Empty((await world.Admin.JsonAsync("/api/v1/external-secrets")).EnumerateArray());

        var actions = (await world.Admin.JsonAsync("/api/v1/audit?limit=200")).GetProperty("items").EnumerateArray().Select(a => a.GetProperty("action").GetString()).ToList();
        Assert.Contains("secret-source.created", actions);
        Assert.Contains("secret-source.probed", actions);
        Assert.Contains("secret-source.refreshed", actions);
    }

    [Fact]
    public async Task ReferencesAreValidatedBeforeAnythingIsStored()
    {
        var (world, _) = await WorldAsync();
        await using var __ = world;
        await CreateSecretSourceAsync(world);

        async Task<string> RefusedAsync(object body)
        {
            using var response = await world.Admin.PostAsync("/api/v1/sources", body);
            var text = (await response.Body()).ToString();
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, text);
            return text;
        }

        object Body(object? references, string? password = null) => new
        {
            id = "erp",
            name = "ERP",
            engine = Laganor.Core.Tests.Fakes.FakeEngine.GlobalsId,
            connection = new { host = "db.example", port = 5000, userName = "backup" },
            password,
            secretReferences = references,
        };

        Assert.Contains("secretReferences.password.sourceId", await RefusedAsync(Body(Reference(sourceId: "nowhere"))), StringComparison.Ordinal);
        Assert.Contains("secretReferences.password.path", await RefusedAsync(Body(Reference(path: "bad\npath"))), StringComparison.Ordinal);
        Assert.Contains("secretReferences.password", await RefusedAsync(Body(Reference(), password: "Typed-In-Password-1")), StringComparison.Ordinal);
        Assert.Contains("secretReferences.other", await RefusedAsync(Body(new { other = new { sourceId = "corporate-vault", path = "app/erp" } })), StringComparison.Ordinal);
        Assert.Empty((await world.Admin.JsonAsync("/api/v1/sources")).EnumerateArray());

        using var insecure = await world.Admin.PostAsync("/api/v1/secret-sources", new
        {
            name = "Plain vault",
            kind = CorporateVault.ProviderKind,
            settings = new { address = "https:" + "/" + "/vault.corp.example", token = "inline" },
        });
        Assert.Equal(HttpStatusCode.BadRequest, insecure.StatusCode);
        Assert.Contains(SecretSourceErrors.SecretValueNotAllowed, (await insecure.Body()).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADraftKeepsTheReferenceAndSavingMovesItWithoutCopyingTheValue()
    {
        var (world, _) = await WorldAsync();
        await using var __ = world;
        await CreateSecretSourceAsync(world);

        using var created = await world.Admin.PostAsync("/api/v1/source-drafts", new
        {
            engine = Laganor.Core.Tests.Fakes.FakeEngine.GlobalsId,
            name = "ERP",
            connection = new { host = "db.example", port = 5000, userName = "backup" },
            signIn = "password",
            secretReferences = Reference(),
        });
        var draft = await created.Body();
        Assert.True(created.StatusCode == HttpStatusCode.Created, draft.ToString());
        Assert.True(draft.GetProperty("passwordSet").GetBoolean());
        Assert.Equal("app/erp", draft.GetProperty("passwordReference").GetProperty("path").GetString());
        var draftId = draft.GetProperty("id").GetString()!;

        using (var test = await world.Admin.PostAsync($"/api/v1/source-drafts/{draftId}/test-connection"))
        {
            Assert.Equal(HttpStatusCode.OK, test.StatusCode);
        }

        using var saved = await world.Admin.PostAsync($"/api/v1/source-drafts/{draftId}/save", new { enable = false });
        var source = await saved.Body();
        Assert.True(saved.StatusCode == HttpStatusCode.Created, source.ToString());
        var id = source.GetProperty("id").GetString()!;

        var secrets = world.Factory.Service<ISecretStore>();
        var references = world.Factory.Service<IExternalSecretReferences>();
        Assert.Equal("app/erp", references.Find("db-password-" + id)?.Path);
        Assert.Null(references.Find("source-draft-" + draftId));
        Assert.False(world.Factory.Service<VaultSecretStore>().Exists("db-password-" + id));
        Assert.Equal(ExternalPassword, secrets.GetString("db-password-" + id));
    }

    [Fact]
    public async Task AnExportCarriesTheSourcesAndReferencesSoARecoveredServerNeedsOnlyTheSourceCredential()
    {
        var (lost, _) = await WorldAsync();
        string configuration;
        await using (lost)
        {
            await CreateSecretSourceAsync(lost);
            using (var created = await lost.Admin.PostAsync("/api/v1/sources", new
            {
                id = "erp",
                name = "ERP",
                engine = Laganor.Core.Tests.Fakes.FakeEngine.GlobalsId,
                connection = new { host = "db.example", port = 5000, userName = "backup" },
                secretReferences = Reference(),
            }))
            {
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            }

            using var export = await lost.Admin.GetAsync("/api/v1/configuration/export");
            configuration = await export.Content.ReadAsStringAsync(Ct);
        }

        using (var document = JsonDocument.Parse(configuration))
        {
            var root = document.RootElement;
            Assert.Equal(7, root.GetProperty("version").GetInt32());
            Assert.Equal("corporate-vault", root.GetProperty("secretSources")[0].GetProperty("id").GetString());
            Assert.Equal("db-password-erp", root.GetProperty("secretReferences")[0].GetProperty("secretName").GetString());
            Assert.Equal(["secretsrc-corporate-vault-token"], root.GetProperty("secretNames").EnumerateArray().Select(n => n.GetString()));
            Assert.DoesNotContain(SourceToken, configuration, StringComparison.Ordinal);
            Assert.DoesNotContain(ExternalPassword, configuration, StringComparison.Ordinal);
        }

        var (clean, _) = await WorldAsync();
        await using (clean)
        {
            using var imported = await SendRawAsync(clean.Admin, "/api/v1/configuration/import", configuration);
            var result = await imported.Body();
            Assert.True(imported.StatusCode == HttpStatusCode.OK, result.ToString());
            var toEnter = Assert.Single(result.GetProperty("secretsToEnter").EnumerateArray());
            Assert.Equal("secret-source", toEnter.GetProperty("ownerType").GetString());

            var recovery = await clean.Admin.JsonAsync("/api/v1/system/recovery");
            var missing = recovery.GetProperty("secrets").EnumerateArray().Where(s => !s.GetProperty("present").GetBoolean()).ToList();
            Assert.Equal("secret-source", Assert.Single(missing).GetProperty("ownerType").GetString());

            using (var update = await clean.Admin.PutAsync(
                       "/api/v1/secret-sources/corporate-vault",
                       new { secrets = new { token = SourceToken } },
                       (await clean.Admin.GetAsync("/api/v1/secret-sources/corporate-vault")).ETag()))
            {
                Assert.Equal(HttpStatusCode.OK, update.StatusCode);
            }

            Assert.Equal(ExternalPassword, clean.Factory.Service<ISecretStore>().GetString("db-password-erp"));
        }
    }

    internal sealed class CorporateVault : ISecretSourceProvider
    {
        public const string ProviderKind = "corp-vault";

        public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

        public List<string> TokensSeen { get; } = [];

        public bool Deny { get; set; }

        public string Kind => ProviderKind;

        public SecretSourceDescription Description { get; } = new()
        {
            DisplayOrder = 90,
            Fields =
            [
                new SecretSourceField("address", SecretSourceFieldKind.Url) { Required = true },
                new SecretSourceField("token", SecretSourceFieldKind.Secret) { Required = true },
            ],
        };

        public IReadOnlyList<SecretSourceDiagnostic> Validate(SecretSource source)
            => SecretSourceAddresses.Check(source.GetString("address"), "address", required: true) is { } problem ? [problem] : [];

        public Task<FetchedSecret> FetchAsync(SecretSource source, string path, ISecretSourceCredentials credentials, CancellationToken cancellationToken = default)
        {
            var token = credentials.GetString("token");
            lock (TokensSeen)
            {
                TokensSeen.Add(token ?? "");
            }

            if (Deny || token != SourceToken)
            {
                throw new SecretSourceException(SecretFetchFailure.Denied, SecretSourceErrors.Denied, "denied");
            }

            return Values.TryGetValue(path, out var value)
                ? Task.FromResult(new FetchedSecret(Encoding.UTF8.GetBytes(value), "7"))
                : throw new SecretSourceException(SecretFetchFailure.NotFound, SecretSourceErrors.NotFound, "none");
        }
    }
}
