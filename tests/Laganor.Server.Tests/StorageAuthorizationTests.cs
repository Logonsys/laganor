using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Laganor.Core.Configuration;
using Laganor.Core.Storage;
using Laganor.Persistence.Audit;
using Laganor.Server.Api;
using Laganor.Storage.Contract;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Laganor.Server.Tests;

internal sealed class AuthorizingStorageProvider : IStorageProvider, IStorageAuthorizer
{
    public const string ProviderKind = "oauth-fake";

    public string? LastChallenge { get; private set; }

    public string Kind => ProviderKind;

    public string AuthorizationSecret => "refresh-token";

    public StorageCapabilities Capabilities => InMemoryStorageProvider.DefaultCapabilities;

    public IReadOnlyList<string> SecretNames => ["refresh-token"];

    public IReadOnlyList<SettingDescriptor> Settings => [new("clientId", SettingType.Text), new("authorizedAccount", SettingType.Text)];

    public IReadOnlyList<StorageDiagnostic> Validate(StorageTarget target) => [];

    public IBackupStorage Create(StorageTarget target, IStorageSecretSource secrets) => new InMemoryBackupStorage();

    public bool NeedsAuthorization(StorageTarget target) => true;

    public Uri BuildAuthorizationUri(StorageTarget target, IStorageSecretSource secrets, StorageAuthorizationRequest request)
    {
        LastChallenge = request.CodeChallenge;
        return new Uri("https:" + "/" + "/provider.test/authorize?state=" + Uri.EscapeDataString(request.State) + "&redirect_uri=" + Uri.EscapeDataString(request.RedirectUri));
    }

    public Task<StorageAuthorizationGrant> RedeemAsync(StorageTarget target, IStorageSecretSource secrets, string code, string redirectUri, string codeVerifier, CancellationToken cancellationToken = default)
    {
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        if (code == "bad" || challenge != LastChallenge || !redirectUri.EndsWith("/api/v1/storage/oauth-fake/callback", StringComparison.Ordinal))
        {
            throw new StorageException(StorageErrorKind.Authentication, StorageAuthorizationCodes.Failed, "refused");
        }

        return Task.FromResult(new StorageAuthorizationGrant("refresh-token", "rt-" + code)
        {
            Settings = new Dictionary<string, string> { ["authorizedAccount"] = "owner@example.test" },
        });
    }
}

public sealed class StorageAuthorizationTests : IAsyncLifetime
{
    private readonly AuthorizingStorageProvider _provider = new();
    private LaganorFactory _factory = null!;
    private ApiSession _admin = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = new LaganorFactory();
        _factory.WithServices(services => services.AddSingleton<IStorageProvider>(_provider));
        _admin = await _factory.CompleteSetupAsync();
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task ConnectingAnAccountStoresTheGrantInTheDraftAndReturnsToTheWizard()
    {
        var draft = await CreateDraftAsync();
        var redirect = draft.GetProperty("authorization").GetProperty("redirectUri").GetString();
        Assert.False(draft.GetProperty("authorization").GetProperty("connected").GetBoolean());
        var (url, binding) = await StartAsync(draft.GetProperty("id").GetString()!);

        var location = await CallbackAsync(Query(url, "state"), binding, code: "good");

        Assert.Equal("https:" + "/" + "/localhost/api/v1/storage/oauth-fake/callback", redirect);
        Assert.Equal(redirect, Query(url, "redirect_uri"));
        Assert.Equal("/add-target?draft=" + draft.GetProperty("id").GetString() + "&authorization=connected", location);
        var after = await _admin.JsonAsync("/api/v1/storage-target-drafts/" + draft.GetProperty("id").GetString());
        Assert.Equal("owner@example.test", after.GetProperty("settings").GetProperty("authorizedAccount").GetString());
        Assert.Contains(after.GetProperty("secrets").EnumerateArray(), s => s.GetProperty("name").GetString() == "refresh-token" && s.GetProperty("set").GetBoolean());
        Assert.True(after.GetProperty("authorization").GetProperty("connected").GetBoolean());
        Assert.False(after.GetProperty("authorization").TryGetProperty("failure", out _));
        Assert.True(after.GetProperty("revision").GetInt64() > draft.GetProperty("revision").GetInt64());
        var audit = await _factory.AuditAsync();
        var record = Assert.Single(audit, r => r.Action == StorageAuthorizationEndpoints.AuthorizedAction);
        Assert.Equal(AuditOutcome.Success, record.Outcome);
        Assert.Equal("admin", record.Actor.Name);
        Assert.DoesNotContain("rt-good", record.Detail ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheAnswerIsAcceptedOnlyOnceAndOnlyWithTheBindingCookieOfTheBrowserThatStartedIt()
    {
        var draft = await CreateDraftAsync();
        var (url, binding) = await StartAsync(draft.GetProperty("id").GetString()!);
        var state = Query(url, "state");

        var withoutCookie = await CallbackAsync(state, "wrong-binding", code: "good");
        var replay = await CallbackAsync(state, binding, code: "good");

        Assert.Equal("/storage-targets?authorization-error=" + StorageAuthorizationCodes.StateInvalid, withoutCookie);
        Assert.Equal("/storage-targets?authorization-error=" + StorageAuthorizationCodes.StateInvalid, replay);
        var after = await _admin.JsonAsync("/api/v1/storage-target-drafts/" + draft.GetProperty("id").GetString());
        Assert.DoesNotContain(after.GetProperty("secrets").EnumerateArray(), s => s.GetProperty("set").GetBoolean());
    }

    [Fact]
    public async Task ARefusalAtTheProviderAndAFailedRedemptionReturnWithTheirCodes()
    {
        var draft = await CreateDraftAsync();
        var id = draft.GetProperty("id").GetString()!;
        var (first, firstBinding) = await StartAsync(id);
        var refused = await CallbackAsync(Query(first, "state"), firstBinding, code: null, error: "access_denied");
        var (second, secondBinding) = await StartAsync(id);
        var failed = await CallbackAsync(Query(second, "state"), secondBinding, code: "bad");

        Assert.Equal("/add-target?draft=" + id + "&authorization-error=" + StorageAuthorizationCodes.Refused, refused);
        Assert.Equal("/add-target?draft=" + id + "&authorization-error=" + StorageAuthorizationCodes.Failed, failed);
        var after = await _admin.JsonAsync("/api/v1/storage-target-drafts/" + id);
        Assert.Equal(StorageAuthorizationCodes.Failed, after.GetProperty("authorization").GetProperty("failure").GetProperty("code").GetString());
        Assert.False(string.IsNullOrEmpty(after.GetProperty("authorization").GetProperty("failure").GetProperty("fix").GetString()));
        var audit = await _factory.AuditAsync();
        Assert.Equal(2, audit.Count(r => r.Action == StorageAuthorizationEndpoints.AuthorizedAction && r.Outcome == AuditOutcome.Failure));
    }

    [Fact]
    public async Task ADraftOfASavedTargetReturnsToItsEditPage()
    {
        var created = await CreateDraftAsync();
        var (url, binding) = await StartAsync(created.GetProperty("id").GetString()!);
        await CallbackAsync(Query(url, "state"), binding, code: "good");
        using var saved = await _admin.PostAsync("/api/v1/storage-target-drafts/" + created.GetProperty("id").GetString() + "/save", new { enable = false });
        Assert.True(saved.IsSuccessStatusCode, (await saved.Body()).ToString());
        using var edit = await _admin.PostAsync("/api/v1/storage-target-drafts", new { fromTargetId = "drive" });
        var draft = await edit.Body();
        var (again, againBinding) = await StartAsync(draft.GetProperty("id").GetString()!);

        var location = await CallbackAsync(Query(again, "state"), againBinding, code: "good");

        Assert.Equal("/storage-targets/drive/edit?draft=" + draft.GetProperty("id").GetString() + "&authorization=connected", location);
        Assert.True(draft.GetProperty("authorization").GetProperty("connected").GetBoolean());
    }

    [Fact]
    public async Task AKindWithoutAccountsCannotStartAConnection()
    {
        using var create = await _admin.PostAsync("/api/v1/storage-target-drafts", new { kind = "filesystem", name = "Folder", settings = new { root = Path.GetTempPath() } });
        var draft = await create.Body();

        using var start = await _admin.PostAsync("/api/v1/storage-target-drafts/" + draft.GetProperty("id").GetString() + "/authorization");

        Assert.Equal(HttpStatusCode.Conflict, start.StatusCode);
        Assert.Equal(StorageAuthorizationCodes.NotSupported, (await start.Body()).GetProperty("code").GetString());
        Assert.False(draft.TryGetProperty("authorization", out _));
    }

    private async Task<JsonElement> CreateDraftAsync()
    {
        using var response = await _admin.PostAsync("/api/v1/storage-target-drafts", new
        {
            kind = AuthorizingStorageProvider.ProviderKind,
            name = "Drive",
            id = "drive",
            settings = new { clientId = "client-1" },
            retention = new { keepDaily = 7, keepWeekly = 0, keepMonthly = 0, keepYearly = 0 },
        });
        var body = await response.Body();
        Assert.True(response.StatusCode == HttpStatusCode.Created, body.ToString());
        return body;
    }

    private async Task<(string Url, string Binding)> StartAsync(string draftId)
    {
        using var start = await _admin.PostAsync("/api/v1/storage-target-drafts/" + draftId + "/authorization");
        var body = await start.Body();
        Assert.True(start.StatusCode == HttpStatusCode.OK, body.ToString());
        var cookie = start.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(StorageAuthorizations.BindingCookie + "=", StringComparison.Ordinal));
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        return (body.GetProperty("authorizationUrl").GetString()!, cookie[(StorageAuthorizations.BindingCookie.Length + 1)..].Split(';')[0]);
    }

    private async Task<string> CallbackAsync(string state, string binding, string? code, string? error = null)
    {
        var session = _factory.Anonymous();
        var query = "state=" + Uri.EscapeDataString(state) + (code is null ? "" : "&code=" + code) + (error is null ? "" : "&error=" + error);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/storage/oauth-fake/callback?" + query);
        request.Headers.Add("Cookie", StorageAuthorizations.BindingCookie + "=" + binding);
        using var response = await session.Client.SendAsync(request, Token);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return response.Headers.Location!.ToString();
    }

    private static string Query(string url, string name)
        => Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(url).Query)[name].ToString();
}
