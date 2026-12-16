using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Laganor.Core.Engines;
using Laganor.Server.Sources;

namespace Laganor.Server.Api;

public sealed class DraftProvisionRequest
{
    public bool? IntegratedAuthentication { get; set; }

    public string? AdminUserName { get; set; }

    public string? AdminPassword { get; set; }

    public string? LoginName { get; set; }
}

public sealed record DraftProvisionResultDto(bool Success, bool LoginCreated, string LoginName, IReadOnlyList<string> Granted, IReadOnlyList<ProvisionFailureDto> Failed, SourceDraftDto Draft);

public static class DraftProvisionEndpoints
{
    public const string DefaultLogin = "laganor_backup";
    public const string LoginExists = "source.provision-login-exists";
    private const int PasswordLength = 32;
    private const string Upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const string Lower = "abcdefghijkmnopqrstuvwxyz";
    private const string Digits = "23456789";
    private const string Symbols = "-_.!#%+=";

    public static void Map(RouteGroupBuilder drafts)
    {
        ArgumentNullException.ThrowIfNull(drafts);
        drafts.MapPost("/{id}/provision", ProvisionAsync).Returns<DraftProvisionResultDto>("ProvisionSourceDraftLogin");
    }

    public static string NewLoginPassword()
    {
        while (true)
        {
            var password = RandomNumberGenerator.GetString(Upper + Lower + Digits + Symbols, PasswordLength);
            if (password.Any(Upper.Contains) && password.Any(Lower.Contains) && password.Any(Digits.Contains) && password.Any(Symbols.Contains))
            {
                return password;
            }
        }
    }

    private static async Task<IResult> ProvisionAsync(HttpContext context, string id, DraftProvisionRequest? body, DraftServices services)
    {
        var request = EndpointSupport.Require(body);
        var draft = SourceDraftEndpoints.RequireDraft(context, id, services);
        var engine = services.Engines.Resolve(draft.Profile.Engine);
        var provisioner = engine.RequireProvisioner();
        var integrated = request.IntegratedAuthentication ?? false;
        if (!integrated && string.IsNullOrWhiteSpace(request.AdminUserName))
        {
            throw ApiException.Validation("adminUserName", Laganor.Persistence.ValidationCodes.Required);
        }

        var loginName = string.IsNullOrWhiteSpace(request.LoginName)
            ? string.IsNullOrWhiteSpace(draft.Profile.Connection.UserName) ? DefaultLogin : draft.Profile.Connection.UserName.Trim()
            : request.LoginName.Trim();
        var credential = integrated ? TransientCredential.Integrated() : TransientCredential.WithPassword(request.AdminUserName!.Trim(), request.AdminPassword ?? "");
        var profile = await SourceDraftEndpoints.ProfileForRunAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
        var databases = (await engine.Catalog.ListSelectedDatabasesAsync(profile, credential, context.RequestAborted).ConfigureAwait(false))
            .Where(d => d.IsOnline)
            .Select(d => d.Name)
            .ToList();
        var password = NewLoginPassword();
        var result = await EndpointSupport.AuditedAsync(
                context,
                services.Audit,
                "source.provisioned",
                SourceEndpoints.TargetType,
                profile.Id,
                () => provisioner.EnsureBackupLoginAsync(profile, credential, new BackupLoginRequest(loginName, false, password), databases, context.RequestAborted),
                r => new JsonObject { ["loginCreated"] = r.LoginCreated, ["granted"] = r.Granted.Count, ["failed"] = r.Failed.Count, ["draft"] = true })
            .ConfigureAwait(false);

        if (!result.LoginCreated && !draft.PasswordSet && !string.Equals(draft.Profile.Connection.UserName, loginName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiException(StatusCodes.Status409Conflict, LoginExists);
        }

        draft.Choices = draft.Choices with { SignIn = SignInMode.Password };
        draft.Profile.EngineSettings = new Dictionary<string, string>(SourceDraftEndpoints.MergedSettings(draft.Profile, engine, engine.ConnectionSettings(draft.Choices)), StringComparer.OrdinalIgnoreCase);
        draft.Profile.Connection.UserName = loginName;
        if (result.LoginCreated)
        {
            services.Drafts.SetPassword(draft, password);
        }

        draft.Preflight = null;
        draft.Revision++;
        var dto = await SourceDraftEndpoints.DraftDtoAsync(draft, services, context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(new DraftProvisionResultDto(
            result.Success,
            result.LoginCreated,
            loginName,
            result.Granted,
            [.. result.Failed.Select(f => new ProvisionFailureDto(f.Database, f.ErrorDetail))],
            dto));
    }
}
