using System.Net;
using Laganor.Core.Identity;
using Xunit;

namespace Laganor.Server.Tests;

public enum Caller
{
    Anonymous,
    Viewer,
    Operator,
    Administrator,
    AdministratorToken,
    ViewerToken,
}

public enum Requirement
{
    Anonymous,
    Viewer,
    Operator,
    Administrator,
    Session,
    AdministratorSession,
}

public sealed class MatrixFixture : IAsyncLifetime
{
    internal LaganorFactory Factory { get; } = new();

    internal string AdminToken { get; private set; } = "";

    internal string ViewerToken { get; private set; } = "";

    internal string ViewerId { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        using var admin = await Factory.CompleteSetupAsync();
        ViewerId = await LaganorFactory.CreateUserAsync(admin, "viewer", UserRole.Viewer);
        await LaganorFactory.CreateUserAsync(admin, "operator", UserRole.Operator);
        AdminToken = await AuthenticationTests.CreateTokenAsync(admin, "matrix-admin");
        using var viewer = await Factory.SignInAsync("viewer", TestPasswords.Other);
        ViewerToken = await AuthenticationTests.CreateTokenAsync(viewer, "matrix-viewer");
    }

    public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
}

public sealed class AuthorizationMatrixTests : IClassFixture<MatrixFixture>
{
    private static readonly (string Method, string Path, Requirement Requirement)[] _endpoints =
    [
        ("GET", "/healthz", Requirement.Anonymous),
        ("GET", "/metrics", Requirement.Viewer),
        ("GET", "/api/v1/setup", Requirement.Anonymous),
        ("POST", "/api/v1/setup", Requirement.Anonymous),
        ("POST", "/api/v1/auth/sign-in", Requirement.Anonymous),
        ("GET", "/api/v1/auth/sign-in-options", Requirement.Anonymous),
        ("GET", "/api/v1/auth/sso/start", Requirement.Anonymous),
        ("GET", "/api/v1/auth/sso/callback", Requirement.Anonymous),
        ("GET", "/api/v1/storage/google-drive/callback", Requirement.Anonymous),
        ("POST", "/api/v1/auth/sign-out", Requirement.Session),
        ("GET", "/api/v1/auth/me", Requirement.Viewer),
        ("POST", "/api/v1/auth/change-password", Requirement.Session),
        ("GET", "/api/v1/system/info", Requirement.Viewer),
        ("GET", "/api/v1/users", Requirement.Administrator),
        ("POST", "/api/v1/users", Requirement.Administrator),
        ("GET", "/api/v1/users/{viewer}", Requirement.Administrator),
        ("PATCH", "/api/v1/users/{viewer}", Requirement.Administrator),
        ("DELETE", "/api/v1/users/missing", Requirement.Administrator),
        ("POST", "/api/v1/users/missing/enable", Requirement.Administrator),
        ("POST", "/api/v1/users/missing/disable", Requirement.Administrator),
        ("PUT", "/api/v1/users/missing/role", Requirement.Administrator),
        ("POST", "/api/v1/users/missing/reset-password", Requirement.Administrator),
        ("POST", "/api/v1/users/missing/unlock", Requirement.Administrator),
        ("GET", "/api/v1/users/{viewer}/sessions", Requirement.Administrator),
        ("GET", "/api/v1/users/{viewer}/tokens", Requirement.Administrator),
        ("GET", "/api/v1/sessions", Requirement.Viewer),
        ("DELETE", "/api/v1/sessions/missing", Requirement.Viewer),
        ("GET", "/api/v1/tokens", Requirement.Viewer),
        ("POST", "/api/v1/tokens", Requirement.Session),
        ("DELETE", "/api/v1/tokens/missing", Requirement.Viewer),
        ("GET", "/api/v1/openapi.json", Requirement.Administrator),
        ("GET", "/api/v1/engines", Requirement.Viewer),
        ("GET", "/api/v1/storage-kinds", Requirement.Viewer),
        ("GET", "/api/v1/settings", Requirement.Viewer),
        ("GET", "/api/v1/sources", Requirement.Viewer),
        ("GET", "/api/v1/sources/missing", Requirement.Viewer),
        ("GET", "/api/v1/storage-targets", Requirement.Viewer),
        ("GET", "/api/v1/storage-targets/missing", Requirement.Viewer),
        ("GET", "/api/v1/operations", Requirement.Viewer),
        ("GET", "/api/v1/operations/missing", Requirement.Viewer),
        ("GET", "/api/v1/operations/missing/events", Requirement.Viewer),
        ("GET", "/api/v1/runs", Requirement.Viewer),
        ("GET", "/api/v1/runs/1", Requirement.Viewer),
        ("GET", "/api/v1/catalog/artifacts", Requirement.Viewer),
        ("GET", "/api/v1/catalog/artifacts/missing", Requirement.Viewer),
        ("GET", "/api/v1/catalog/artifacts/missing/context", Requirement.Viewer),
        ("GET", "/api/v1/overview", Requirement.Viewer),
        ("GET", "/api/v1/overview/statistics", Requirement.Viewer),
        ("GET", "/api/v1/settings/schedule", Requirement.Viewer),
        ("PUT", "/api/v1/settings/schedule", Requirement.Administrator),
        ("GET", "/api/v1/settings/retention", Requirement.Viewer),
        ("PUT", "/api/v1/settings/retention", Requirement.Administrator),
        ("GET", "/api/v1/settings/backup", Requirement.Viewer),
        ("PUT", "/api/v1/settings/backup", Requirement.Administrator),
        ("GET", "/api/v1/settings/encryption", Requirement.Viewer),
        ("PUT", "/api/v1/settings/encryption", Requirement.Administrator),
        ("GET", "/api/v1/notification-options", Requirement.Viewer),
        ("GET", "/api/v1/notification-deliveries", Requirement.Viewer),
        ("GET", "/api/v1/notification-channels", Requirement.Viewer),
        ("POST", "/api/v1/notification-channels", Requirement.Administrator),
        ("GET", "/api/v1/notification-channels/missing", Requirement.Viewer),
        ("PUT", "/api/v1/notification-channels/missing", Requirement.Administrator),
        ("DELETE", "/api/v1/notification-channels/missing", Requirement.Administrator),
        ("POST", "/api/v1/notification-channels/missing/enable", Requirement.Administrator),
        ("POST", "/api/v1/notification-channels/missing/disable", Requirement.Administrator),
        ("POST", "/api/v1/notification-channels/missing/test", Requirement.Administrator),
        ("GET", "/api/v1/secret-source-options", Requirement.Viewer),
        ("GET", "/api/v1/secret-sources", Requirement.Viewer),
        ("POST", "/api/v1/secret-sources", Requirement.Administrator),
        ("POST", "/api/v1/secret-sources/probe", Requirement.Administrator),
        ("GET", "/api/v1/secret-sources/missing", Requirement.Viewer),
        ("PUT", "/api/v1/secret-sources/missing", Requirement.Administrator),
        ("DELETE", "/api/v1/secret-sources/missing", Requirement.Administrator),
        ("GET", "/api/v1/external-secrets", Requirement.Viewer),
        ("POST", "/api/v1/external-secrets/refresh", Requirement.Administrator),
        ("GET", "/api/v1/settings/history", Requirement.Viewer),
        ("PUT", "/api/v1/settings/history", Requirement.Administrator),
        ("GET", "/api/v1/settings/security", Requirement.Viewer),
        ("GET", "/api/v1/settings/sso", Requirement.Administrator),
        ("PUT", "/api/v1/settings/sso", Requirement.Administrator),
        ("POST", "/api/v1/settings/sso/test", Requirement.Administrator),
        ("PUT", "/api/v1/settings/security", Requirement.Administrator),
        ("POST", "/api/v1/sources/test-connection", Requirement.Operator),
        ("POST", "/api/v1/sources/missing/test-connection", Requirement.Operator),
        ("GET", "/api/v1/sources/missing/units", Requirement.Operator),
        ("GET", "/api/v1/sources/missing/protection", Requirement.Viewer),
        ("GET", "/api/v1/sources/missing/backups", Requirement.Viewer),
        ("GET", "/api/v1/sources/missing/runs/1", Requirement.Viewer),
        ("GET", "/api/v1/sources/missing/checks", Requirement.Viewer),
        ("POST", "/api/v1/sources/missing/checks/acknowledgements", Requirement.Administrator),
        ("POST", "/api/v1/sources/missing/preflight", Requirement.Operator),
        ("POST", "/api/v1/sources/missing/runs", Requirement.Operator),
        ("POST", "/api/v1/storage-targets/validate", Requirement.Operator),
        ("POST", "/api/v1/storage-targets/missing/validate", Requirement.Operator),
        ("POST", "/api/v1/storage-targets/missing/probe", Requirement.Operator),
        ("POST", "/api/v1/operations/missing/cancel", Requirement.Operator),
        ("POST", "/api/v1/catalog/artifacts/missing/copies/missing/verify", Requirement.Operator),
        ("POST", "/api/v1/catalog/artifacts/missing/copies/missing", Requirement.Operator),
        ("POST", "/api/v1/catalog/targets/missing/sweep", Requirement.Operator),
        ("POST", "/api/v1/restores", Requirement.Operator),
        ("GET", "/api/v1/audit", Requirement.Operator),
        ("POST", "/api/v1/sources", Requirement.Administrator),
        ("PUT", "/api/v1/sources/missing", Requirement.Administrator),
        ("DELETE", "/api/v1/sources/missing", Requirement.Administrator),
        ("POST", "/api/v1/sources/missing/enable", Requirement.Administrator),
        ("POST", "/api/v1/sources/missing/disable", Requirement.Administrator),
        ("POST", "/api/v1/sources/missing/provision", Requirement.Administrator),
        ("POST", "/api/v1/storage-targets", Requirement.Administrator),
        ("PUT", "/api/v1/storage-targets/missing", Requirement.Administrator),
        ("DELETE", "/api/v1/storage-targets/missing", Requirement.Administrator),
        ("POST", "/api/v1/storage-targets/missing/enable", Requirement.Administrator),
        ("POST", "/api/v1/storage-targets/missing/disable", Requirement.Administrator),
        ("GET", "/api/v1/keys", Requirement.Administrator),
        ("POST", "/api/v1/keys/rotate", Requirement.Administrator),
        ("POST", "/api/v1/keys/import", Requirement.Administrator),
        ("POST", "/api/v1/keys/missing/escrow/confirm", Requirement.Administrator),
        ("DELETE", "/api/v1/catalog/artifacts/missing", Requirement.Administrator),
        ("PUT", "/api/v1/catalog/artifacts/missing/hold", Requirement.Administrator),
        ("POST", "/api/v1/catalog/artifacts/missing/download", Requirement.Administrator),
        ("GET", "/api/v1/catalog/downloads/missing", Requirement.Administrator),
        ("DELETE", "/api/v1/catalog/artifacts/missing/hold", Requirement.Administrator),
        ("DELETE", "/api/v1/catalog/artifacts/missing/copies/missing", Requirement.Administrator),
        ("POST", "/api/v1/catalog/targets/missing/retention", Requirement.Administrator),
        ("POST", "/api/v1/catalog/targets/missing/rebuild", Requirement.Administrator),
        ("POST", "/api/v1/restores/globals", Requirement.Administrator),
        ("GET", "/api/v1/audit/verification", Requirement.Administrator),
        ("GET", "/api/v1/configuration/export", Requirement.Administrator),
        ("POST", "/api/v1/configuration/import", Requirement.Administrator),
        ("POST", "/api/v1/system/support-bundle", Requirement.Administrator),
        ("GET", "/api/v1/system/recovery", Requirement.Administrator),
        ("POST", "/api/v1/keys/missing/escrow", Requirement.AdministratorSession),
        ("POST", "/api/v1/setup/token-check", Requirement.Anonymous),
        ("POST", "/api/v1/setup/password-check", Requirement.Anonymous),
        ("GET", "/api/v1/setup/progress", Requirement.Administrator),
        ("PUT", "/api/v1/setup/escrow-skip", Requirement.AdministratorSession),
        ("PUT", "/api/v1/setup/authenticator", Requirement.AdministratorSession),
        ("POST", "/api/v1/setup/finish", Requirement.AdministratorSession),
        ("POST", "/api/v1/auth/sign-in/second-factor", Requirement.Anonymous),
        ("PUT", "/api/v1/auth/me/language", Requirement.Viewer),
        ("GET", "/api/v1/auth/second-factor", Requirement.Session),
        ("POST", "/api/v1/auth/second-factor/enrolment", Requirement.Session),
        ("POST", "/api/v1/auth/second-factor/enrolment/confirm", Requirement.Session),
        ("POST", "/api/v1/auth/second-factor/disable", Requirement.Session),
        ("POST", "/api/v1/users/missing/second-factor/reset", Requirement.Administrator),
        ("GET", "/api/v1/system/clock", Requirement.Viewer),
        ("GET", "/api/v1/system/updates", Requirement.Viewer),
        ("POST", "/api/v1/system/updates/check", Requirement.Administrator),
        ("GET", "/api/v1/system/time-zones", Requirement.Viewer),
        ("GET", "/api/v1/system/network", Requirement.Administrator),
        ("POST", "/api/v1/system/network/preview", Requirement.AdministratorSession),
        ("PUT", "/api/v1/system/network", Requirement.AdministratorSession),
        ("GET", "/api/v1/settings/clock", Requirement.Viewer),
        ("PUT", "/api/v1/settings/clock", Requirement.Administrator),
        ("GET", "/api/v1/settings/updates", Requirement.Viewer),
        ("PUT", "/api/v1/settings/updates", Requirement.Administrator),
        ("GET", "/api/v1/settings/heartbeat", Requirement.Viewer),
        ("PUT", "/api/v1/settings/heartbeat", Requirement.Administrator),
        ("GET", "/api/v1/system/heartbeat", Requirement.Viewer),
        ("PUT", "/api/v1/system/heartbeat/address", Requirement.Administrator),
        ("DELETE", "/api/v1/system/heartbeat/address", Requirement.Administrator),
        ("POST", "/api/v1/system/heartbeat/test", Requirement.Administrator),
        ("GET", "/api/v1/settings/mailServer", Requirement.Viewer),
        ("PUT", "/api/v1/settings/mailServer", Requirement.Administrator),
        ("GET", "/api/v1/system/mail-server", Requirement.Viewer),
        ("PUT", "/api/v1/system/mail-server/password", Requirement.Administrator),
        ("DELETE", "/api/v1/system/mail-server/password", Requirement.Administrator),
        ("POST", "/api/v1/system/mail-server/test", Requirement.Administrator),
        ("GET", "/api/v1/system/machine", Requirement.Administrator),
        ("GET", "/api/v1/sources/missing/acknowledgements", Requirement.Viewer),
        ("POST", "/api/v1/source-drafts", Requirement.Administrator),
        ("GET", "/api/v1/source-drafts/missing", Requirement.Administrator),
        ("PUT", "/api/v1/source-drafts/missing", Requirement.Administrator),
        ("DELETE", "/api/v1/source-drafts/missing", Requirement.Administrator),
        ("POST", "/api/v1/source-drafts/missing/test-connection", Requirement.Administrator),
        ("GET", "/api/v1/source-drafts/missing/databases", Requirement.Administrator),
        ("GET", "/api/v1/source-drafts/missing/staging", Requirement.Administrator),
        ("POST", "/api/v1/source-drafts/missing/preflight", Requirement.Administrator),
        ("POST", "/api/v1/source-drafts/missing/acknowledgements", Requirement.Administrator),
        ("GET", "/api/v1/source-drafts/missing/staging-fix", Requirement.Administrator),
        ("GET", "/api/v1/source-drafts/missing/staging-fix/script", Requirement.Administrator),
        ("POST", "/api/v1/source-drafts/missing/staging-fix/apply", Requirement.AdministratorSession),
        ("POST", "/api/v1/source-drafts/missing/staging-fix/report", Requirement.Administrator),
        ("POST", "/api/v1/source-drafts/missing/staging-share/test", Requirement.Administrator),
        ("POST", "/api/v1/source-drafts/missing/staging-share/script", Requirement.Administrator),
        ("POST", "/api/v1/source-drafts/missing/provision", Requirement.Administrator),
        ("POST", "/api/v1/source-drafts/missing/save", Requirement.Administrator),
        ("GET", "/api/v1/storage-targets/missing/acknowledgements", Requirement.Viewer),
        ("POST", "/api/v1/storage-target-drafts", Requirement.Administrator),
        ("GET", "/api/v1/storage-target-drafts/missing", Requirement.Administrator),
        ("PUT", "/api/v1/storage-target-drafts/missing", Requirement.Administrator),
        ("DELETE", "/api/v1/storage-target-drafts/missing", Requirement.Administrator),
        ("POST", "/api/v1/storage-target-drafts/missing/host-key", Requirement.Administrator),
        ("POST", "/api/v1/storage-target-drafts/missing/authorization", Requirement.Administrator),
        ("GET", "/api/v1/storage-targets/missing/access-policy", Requirement.Administrator),
        ("POST", "/api/v1/storage-target-drafts/missing/test-connection", Requirement.Administrator),
        ("GET", "/api/v1/storage-target-drafts/missing/protection", Requirement.Administrator),
        ("GET", "/api/v1/storage-target-drafts/missing/access-policy", Requirement.Administrator),
        ("POST", "/api/v1/storage-target-drafts/missing/preflight", Requirement.Administrator),
        ("PUT", "/api/v1/storage-target-drafts/missing/acknowledgement", Requirement.Administrator),
        ("POST", "/api/v1/storage-target-drafts/missing/save", Requirement.Administrator),
        ("GET", "/api/v1/sources/missing/jobs", Requirement.Viewer),
        ("POST", "/api/v1/sources/missing/jobs", Requirement.Administrator),
        ("GET", "/api/v1/sources/missing/jobs/missing", Requirement.Viewer),
        ("PUT", "/api/v1/sources/missing/jobs/missing", Requirement.Administrator),
        ("DELETE", "/api/v1/sources/missing/jobs/missing", Requirement.Administrator),
        ("POST", "/api/v1/sources/missing/jobs/missing/enable", Requirement.Administrator),
        ("POST", "/api/v1/sources/missing/jobs/missing/disable", Requirement.Administrator),
        ("POST", "/api/v1/sources/missing/jobs/missing/runs", Requirement.Operator),
        ("GET", "/api/v1/sources/missing/job-options", Requirement.Viewer),
        ("GET", "/api/v1/sources/missing/schedule-plan", Requirement.Viewer),
        ("POST", "/api/v1/sources/missing/schedule-plan/evaluate", Requirement.Viewer),
        ("PUT", "/api/v1/sources/missing/objective", Requirement.Administrator),
        ("PUT", "/api/v1/sources/missing/backup-window", Requirement.Administrator),
        ("DELETE", "/api/v1/sources/missing/backup-window", Requirement.Administrator),
        ("POST", "/api/v1/sources/missing/pause", Requirement.Administrator),
        ("DELETE", "/api/v1/sources/missing/pause", Requirement.Administrator),
        ("POST", "/api/v1/schedules/preview", Requirement.Viewer),
        ("GET", "/api/v1/sources/missing/chains", Requirement.Viewer),
        ("GET", "/api/v1/sources/missing/chains/missing/restore-plan", Requirement.Viewer),
        ("GET", "/api/v1/sources/missing/restore/options", Requirement.Operator),
        ("GET", "/api/v1/sources/missing/restore/timeline", Requirement.Operator),
        ("POST", "/api/v1/sources/missing/restore/evaluate", Requirement.Operator),
        ("POST", "/api/v1/sources/missing/restores", Requirement.Operator),
        ("GET", "/api/v1/sources/missing/restores", Requirement.Viewer),
        ("GET", "/api/v1/sources/missing/drill", Requirement.Viewer),
        ("PUT", "/api/v1/sources/missing/drill", Requirement.Administrator),
        ("PUT", "/api/v1/sources/missing/direct-write", Requirement.Administrator),
        ("DELETE", "/api/v1/sources/missing/direct-write", Requirement.Administrator),
        ("POST", "/api/v1/sources/missing/drills", Requirement.Operator),
        ("GET", "/api/v1/sources/missing/drills", Requirement.Viewer),
        ("GET", "/api/v1/sources/missing/drills/1", Requirement.Viewer),
        ("GET", "/api/v1/keys/summary", Requirement.Administrator),
        ("GET", "/api/v1/keys/reference/encryption-format.md", Requirement.Administrator),
        ("DELETE", "/api/v1/keys/missing", Requirement.Administrator),
        ("DELETE", "/api/v1/users/missing/sessions", Requirement.Administrator),
        ("POST", "/api/v1/users/password-check", Requirement.Administrator),
        ("GET", "/api/v1/administration/roles", Requirement.Administrator),
        ("GET", "/api/v1/administration/sessions", Requirement.Administrator),
        ("GET", "/api/v1/administration/tokens", Requirement.Administrator),
        ("POST", "/api/v1/administration/sign-in-rules/impact", Requirement.Administrator),
    ];

    public static IReadOnlyList<(string Method, string Path, Requirement Requirement)> Endpoints => _endpoints;

    private readonly MatrixFixture _fixture;

    public AuthorizationMatrixTests(MatrixFixture fixture)
    {
        _fixture = fixture;
    }

    public static TheoryData<string, string, Requirement, Caller> Cases()
    {
        var data = new TheoryData<string, string, Requirement, Caller>();
        foreach (var (method, path, requirement) in _endpoints)
        {
            foreach (var caller in Enum.GetValues<Caller>())
            {
                data.Add(method, path, requirement, caller);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task EveryEndpointEnforcesItsPolicyForEveryCaller(string method, string path, Requirement requirement, Caller caller)
    {
        using var session = await SessionFor(caller);
        using var response = await session.SendAsync(new HttpMethod(method), path.Replace("{viewer}", _fixture.ViewerId, StringComparison.Ordinal), null, null);
        var expected = Expected(requirement, caller);

        if (expected is { } status)
        {
            Assert.True(response.StatusCode == status, $"{method} {path} as {caller}: expected {(int)status}, got {(int)response.StatusCode}");
            Assert.Equal(status == HttpStatusCode.Unauthorized ? "auth.authentication-required" : "auth.forbidden", await response.Code());
        }
        else
        {
            Assert.True(
                response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden),
                $"{method} {path} as {caller}: expected access, got {(int)response.StatusCode}");
        }
    }

    private static HttpStatusCode? Expected(Requirement requirement, Caller caller)
    {
        if (requirement == Requirement.Anonymous)
        {
            return null;
        }

        if (caller == Caller.Anonymous)
        {
            return HttpStatusCode.Unauthorized;
        }

        var role = caller switch
        {
            Caller.Viewer or Caller.ViewerToken => UserRole.Viewer,
            Caller.Operator => UserRole.Operator,
            _ => UserRole.Administrator,
        };
        var isToken = caller is Caller.AdministratorToken or Caller.ViewerToken;
        return requirement switch
        {
            Requirement.Session when isToken => HttpStatusCode.Forbidden,
            Requirement.AdministratorSession when isToken || role != UserRole.Administrator => HttpStatusCode.Forbidden,
            Requirement.Administrator when role != UserRole.Administrator => HttpStatusCode.Forbidden,
            Requirement.Operator when role == UserRole.Viewer => HttpStatusCode.Forbidden,
            _ => null,
        };
    }

    private async Task<ApiSession> SessionFor(Caller caller) => caller switch
    {
        Caller.Anonymous => _fixture.Factory.Anonymous(),
        Caller.Viewer => await _fixture.Factory.SignInAsync("viewer", TestPasswords.Other),
        Caller.Operator => await _fixture.Factory.SignInAsync("operator", TestPasswords.Other),
        Caller.Administrator => await _fixture.Factory.SignInAsync("admin", TestPasswords.Admin),
        Caller.AdministratorToken => ApiSession.WithToken(_fixture.Factory.RawClient(), _fixture.AdminToken),
        _ => ApiSession.WithToken(_fixture.Factory.RawClient(), _fixture.ViewerToken),
    };
}
