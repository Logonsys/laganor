using System.Net;
using Laganor.Core.Identity;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class UserManagementTests
{
    [Fact]
    public async Task UsersAreCreatedListedAndReadWithETags()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();

        using var created = await admin.PostAsync("/api/v1/users", new { userName = "\u00d6mer.K", displayName = "\u00d6mer K.", role = "operator", password = TestPasswords.Other });
        var id = (await created.Body()).GetProperty("id").GetString();
        using var duplicate = await admin.PostAsync("/api/v1/users", new { userName = "\u00f6mer.k", role = "viewer", password = TestPasswords.Other });
        using var invalid = await admin.PostAsync("/api/v1/users", new { userName = "has space", role = "boss", password = "\u00d6mer.K" });
        using var unknownField = await admin.PostAsync("/api/v1/users", new { userName = "x", role = "viewer", password = TestPasswords.Other, isAdmin = true });
        var page = await admin.JsonAsync("/api/v1/users?offset=0&limit=1");
        using var badPage = await admin.GetAsync("/api/v1/users?limit=501");
        using var single = await admin.GetAsync($"/api/v1/users/{id}");
        using var missing = await admin.GetAsync("/api/v1/users/does-not-exist");

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("\"1\"", created.ETag());
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("identity.user-name-taken", await duplicate.Code());
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unknownField.StatusCode);
        Assert.Equal("api.request-body-invalid", await unknownField.Code());
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        Assert.Equal(1, page.GetProperty("items").GetArrayLength());
        Assert.Equal("api.paging-invalid", await badPage.Code());
        Assert.Equal(HttpStatusCode.OK, single.StatusCode);
        Assert.Equal("\"1\"", single.ETag());
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("api.not-found", await missing.Code());
    }

    [Fact]
    public async Task ChangesNeedAMatchingIfMatchHeader()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var id = await LaganorFactory.CreateUserAsync(admin, "paula", UserRole.Viewer);

        using var withoutHeader = await admin.PatchAsync($"/api/v1/users/{id}", new { displayName = "Paula" }, null);
        using var stale = await admin.PatchAsync($"/api/v1/users/{id}", new { displayName = "Paula" }, "\"7\"");
        using var updated = await admin.PatchAsync($"/api/v1/users/{id}", new { displayName = "Paula" }, "\"1\"");
        using var replay = await admin.PatchAsync($"/api/v1/users/{id}", new { displayName = "Paula 2" }, "\"1\"");
        using var role = await admin.PutAsync($"/api/v1/users/{id}/role", new { role = "operator" }, updated.ETag());

        Assert.Equal(HttpStatusCode.PreconditionRequired, withoutHeader.StatusCode);
        Assert.Equal("api.precondition-required", await withoutHeader.Code());
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal("\"2\"", updated.ETag());
        Assert.Equal(HttpStatusCode.PreconditionFailed, replay.StatusCode);
        Assert.Equal("api.precondition-failed", await replay.Code());
        Assert.Equal(HttpStatusCode.OK, role.StatusCode);
        Assert.Equal("operator", (await role.Body()).GetProperty("role").GetString());
    }

    [Fact]
    public async Task TheLastEnabledAdministratorCannotBeDeletedDisabledOrDemoted()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var me = await admin.JsonAsync("/api/v1/auth/me");
        var adminId = me.GetProperty("user").GetProperty("id").GetString();
        var etag = "\"" + me.GetProperty("user").GetProperty("version").GetInt64() + "\"";

        using var delete = await admin.DeleteAsync($"/api/v1/users/{adminId}", etag);
        using var disable = await admin.PostAsync($"/api/v1/users/{adminId}/disable", null, etag);
        using var demote = await admin.PutAsync($"/api/v1/users/{adminId}/role", new { role = "viewer" }, etag);
        var secondId = await LaganorFactory.CreateUserAsync(admin, "deputy", UserRole.Administrator);
        using var demoteNow = await admin.PutAsync($"/api/v1/users/{adminId}/role", new { role = "operator" }, etag);
        using var deputy = await factory.SignInAsync("deputy", TestPasswords.Other);
        using var deputyMe = await deputy.GetAsync($"/api/v1/users/{secondId}");
        using var deputyDisablesSelf = await deputy.PostAsync($"/api/v1/users/{secondId}/disable", null, deputyMe.ETag());

        Assert.All(new[] { delete, disable, demote }, r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        Assert.Equal("identity.last-administrator", await delete.Code());
        Assert.Equal(HttpStatusCode.OK, demoteNow.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, deputyDisablesSelf.StatusCode);
        using var adminNow = await admin.GetAsync("/api/v1/users");
        Assert.Equal(HttpStatusCode.Forbidden, adminNow.StatusCode);
        var audit = await factory.AuditAsync();
        Assert.Contains(audit, a => a.Action == "user.deleted" && a.Outcome == Persistence.Audit.AuditOutcome.Failure && a.Detail!.Contains("identity.last-administrator", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AdministratorsResetPasswordsAndTheUsersSessionsEnd()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var id = await LaganorFactory.CreateUserAsync(admin, "rita", UserRole.Operator);
        using var rita = await factory.SignInAsync("rita", TestPasswords.Other);
        using var current = await admin.GetAsync($"/api/v1/users/{id}");

        using var weak = await admin.PostAsync($"/api/v1/users/{id}/reset-password", new { newPassword = "rita" }, current.ETag());
        using var reset = await admin.PostAsync($"/api/v1/users/{id}/reset-password", new { newPassword = "brand-new-password-3" }, current.ETag());
        using var ritaAfter = await rita.GetAsync("/api/v1/auth/me");

        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, ritaAfter.StatusCode);
        (await factory.SignInAsync("rita", "brand-new-password-3")).Dispose();
    }

    [Fact]
    public async Task RoleChangesTakeEffectOnTheNextRequest()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var id = await LaganorFactory.CreateUserAsync(admin, "promoted", UserRole.Viewer);
        using var user = await factory.SignInAsync("promoted", TestPasswords.Other);

        using var before = await user.GetAsync("/api/v1/users");
        using var current = await admin.GetAsync($"/api/v1/users/{id}");
        using var promote = await admin.PutAsync($"/api/v1/users/{id}/role", new { role = "administrator" }, current.ETag());
        using var after = await user.GetAsync("/api/v1/users");

        Assert.Equal(HttpStatusCode.Forbidden, before.StatusCode);
        Assert.Equal(HttpStatusCode.OK, promote.StatusCode);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
    }

    [Fact]
    public async Task DeletingAUserRemovesItsSessionsAndTokens()
    {
        await using var factory = new LaganorFactory();
        using var admin = await factory.CompleteSetupAsync();
        var id = await LaganorFactory.CreateUserAsync(admin, "temp", UserRole.Operator);
        using var temp = await factory.SignInAsync("temp", TestPasswords.Other);
        var token = await AuthenticationTests.CreateTokenAsync(temp, "temp-token");
        using var current = await admin.GetAsync($"/api/v1/users/{id}");

        using var delete = await admin.DeleteAsync($"/api/v1/users/{id}", current.ETag());
        using var session = await temp.GetAsync("/api/v1/auth/me");
        using var bearer = ApiSession.WithToken(factory.RawClient(), token);
        using var viaToken = await bearer.GetAsync("/api/v1/auth/me");

        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, session.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, viaToken.StatusCode);
    }
}
