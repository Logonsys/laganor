using System.Net;
using System.Text.Json.Nodes;
using Laganor.Core;
using Laganor.Core.Crypto;
using Laganor.Core.Identity;
using Laganor.Core.Scheduling;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Identity;
using Laganor.Persistence.Keys;
using Laganor.Persistence.Settings;
using Laganor.Server.Hosting;
using Laganor.Server.Identity;
using Laganor.Server.Network;

namespace Laganor.Server.Api;

public sealed record SetupStatusDto(bool SetupRequired, bool SetupFinished, string? TokenFile, bool TokenFileAbsolute, string TokenCommand, string Version, string HostName);

public sealed record PasswordCheckDto(int Length, int MinLength, string? Code, bool Compromised);

public sealed record SetupStepDto(int Number, string Name, string State);

public sealed record SetupProgressDto(
    bool Finished,
    DateTimeOffset? FinishedUtc,
    string? FinishedBy,
    string Administrator,
    bool AuthenticatorRequested,
    string TimeZone,
    bool TimeZoneSaved,
    string MachineTimeZone,
    string? KeyId,
    string? KeyOrigin,
    bool EscrowExported,
    bool EscrowConfirmed,
    bool EscrowSkipped,
    bool NetworkConfirmed,
    string ConsoleUrl,
    IReadOnlyList<SetupStepDto> Steps,
    IReadOnlyList<int> OpenSteps,
    bool CanFinish,
    long Version);

public sealed class SetupTokenRequest
{
    public string? Token { get; set; }
}

public sealed class PasswordCheckRequest
{
    public string? Token { get; set; }

    public string? UserName { get; set; }

    public string? Password { get; set; }
}

public sealed class EscrowSkipRequest
{
    public bool? Skipped { get; set; }
}

public sealed class AuthenticatorRequest
{
    public bool? Requested { get; set; }
}

public sealed record SetupFacts(
    bool AdministratorExists,
    bool TimeZoneSaved,
    bool KeyActive,
    bool EscrowConfirmed,
    bool EscrowSkipped,
    bool NetworkConfirmed,
    bool Finished);

public static class SetupStepStates
{
    public const string Done = "done";
    public const string Open = "open";
    public const string NotStarted = "not-started";
}

public static class SetupSteps
{
    public const int Count = 7;

    public static IReadOnlyList<string> Names { get; } = ["token", "administrator", "language-and-time", "key", "escrow", "network", "finish"];

    public static IReadOnlyList<SetupStepDto> Derive(SetupFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var done = new[]
        {
            facts.AdministratorExists,
            facts.AdministratorExists,
            facts.TimeZoneSaved,
            facts.KeyActive,
            facts.KeyActive && (facts.EscrowConfirmed || facts.EscrowSkipped),
            facts.NetworkConfirmed,
            facts.Finished,
        };
        var steps = new List<SetupStepDto>(Count);
        var openAssigned = false;
        for (var i = 0; i < Count; i++)
        {
            string state;
            if (done[i])
            {
                state = SetupStepStates.Done;
            }
            else if (!openAssigned)
            {
                state = SetupStepStates.Open;
                openAssigned = true;
            }
            else
            {
                state = SetupStepStates.NotStarted;
            }

            steps.Add(new SetupStepDto(i + 1, Names[i], state));
        }

        return steps;
    }

    public static IReadOnlyList<int> OpenRequired(IReadOnlyList<SetupStepDto> steps)
        => [.. steps.Where(s => s.Number < Count && s.State != SetupStepStates.Done).Select(s => s.Number)];
}

public static class SetupEndpoints
{
    public const string TokenCommand = "laganor local setup-token";
    public const string StepsOpen = "setup.steps-open";

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        api.MapGet("/setup", Status)
            .AllowAnonymous()
            .Returns<SetupStatusDto>("GetSetupStatus");
        api.MapPost("/setup", SetupAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitPolicies.Authentication)
            .WithMetadata(CsrfExempt.Instance)
            .Returns<UserDto>("CompleteSetup", StatusCodes.Status201Created);
        api.MapPost("/setup/token-check", TokenCheckAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitPolicies.Authentication)
            .WithMetadata(CsrfExempt.Instance)
            .ReturnsNothing("CheckSetupToken");
        api.MapPost("/setup/password-check", PasswordCheckAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitPolicies.PasswordCheck)
            .WithMetadata(CsrfExempt.Instance)
            .Returns<PasswordCheckDto>("CheckSetupPassword");

        var progress = api.MapGroup("/setup").RequireAuthorization(Policies.Administer);
        progress.MapGet("/progress", GetProgressAsync).Returns<SetupProgressDto>("GetSetupProgress");
        progress.MapPut("/escrow-skip", EscrowSkipAsync).RequireAuthorization(Policies.Session).Returns<SetupProgressDto>("SetSetupEscrowSkipped");
        progress.MapPut("/authenticator", AuthenticatorAsync).RequireAuthorization(Policies.Session).Returns<SetupProgressDto>("SetSetupAuthenticatorRequested");
        progress.MapPost("/finish", FinishAsync).RequireAuthorization(Policies.Session).Returns<SetupProgressDto>("FinishSetup");
    }

    public static SetupStatusDto Status(HttpContext context, ServerState state, SetupTokenFile tokens, AppPaths paths, SetupFinishedFlag finished)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(finished);
        if (!state.SetupRequired)
        {
            return new SetupStatusDto(false, finished.Finished, null, false, TokenCommand, ProductInfo.Version, Environment.MachineName);
        }

        var local = context.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote);
        var path = local ? tokens.FilePath : Path.GetRelativePath(Path.GetFullPath(paths.RootDirectory), tokens.FilePath);
        return new SetupStatusDto(true, false, path, local, TokenCommand, ProductInfo.Version, Environment.MachineName);
    }

    private static async Task<IResult> SetupAsync(HttpContext context, SetupRequest? body, SetupService setup)
    {
        var request = body ?? throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.RequestBodyInvalid);
        var user = await setup.CompleteAsync(context, request.Token, request.UserName, request.DisplayName, request.Password, request.AuthenticatorRequested ?? false)
            .ConfigureAwait(false);
        ETags.Set(context.Response, user.Version);
        return TypedResults.Created($"/api/v1/users/{user.Id}", UserDto.From(user));
    }

    private static async Task<IResult> TokenCheckAsync(HttpContext context, SetupTokenRequest? body, SetupService setup)
    {
        var request = EndpointSupport.Require(body);
        if (!await setup.CheckTokenAsync(context, request.Token, "token-check").ConfigureAwait(false))
        {
            throw new ApiException(StatusCodes.Status403Forbidden, ApiCodes.SetupTokenInvalid);
        }

        return TypedResults.NoContent();
    }

    private static async Task<IResult> PasswordCheckAsync(HttpContext context, PasswordCheckRequest? body, SetupService setup)
    {
        var request = EndpointSupport.Require(body);
        if (!await setup.CheckTokenAsync(context, request.Token, "password-check").ConfigureAwait(false))
        {
            throw new ApiException(StatusCodes.Status403Forbidden, ApiCodes.SetupTokenInvalid);
        }

        var evaluation = PasswordPolicy.Evaluate(request.Password, request.UserName);
        return TypedResults.Ok(new PasswordCheckDto(evaluation.Length, evaluation.MinLength, evaluation.Code, evaluation.Compromised));
    }

    public static async Task<SetupProgressDto> BuildProgressAsync(HttpContext context, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(services);
        var ct = context.RequestAborted;
        var setupState = await services.GetRequiredService<ISetupStateStore>().GetAsync(ct).ConfigureAwait(false);
        var schedule = await services.GetRequiredService<ISettingsRepository>().GetAsync(SettingsSections.Schedule, ct).ConfigureAwait(false);
        var keyring = services.GetRequiredService<IKeyring>();
        var active = keyring.List().FirstOrDefault(k => k.State == MasterKeyState.Active);
        var activeId = active?.Id.ToString();
        var escrow = activeId is null
            ? null
            : (await services.GetRequiredService<IKeyEscrowStore>().ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(e => e.KeyId == activeId);
        string? origin = null;
        if (activeId is not null)
        {
            var imports = await services.GetRequiredService<IAuditLog>()
                .QueryAsync(new AuditQuery { Action = "key.imported", Limit = 500 }, ct)
                .ConfigureAwait(false);
            origin = imports.Items.Any(r => r.Outcome == AuditOutcome.Success && r.Detail is { } detail && detail.Contains(activeId, StringComparison.Ordinal))
                ? "imported"
                : "new";
        }

        var facts = new SetupFacts(
            true,
            schedule.Version > 0,
            active is not null,
            escrow?.Confirmed ?? false,
            setupState.EscrowSkipped,
            setupState.NetworkConfirmed,
            setupState.Finished);
        var steps = SetupSteps.Derive(facts);
        var open = SetupSteps.OpenRequired(steps);
        var runtime = services.GetRequiredService<NetworkRuntime>();
        return new SetupProgressDto(
            setupState.Finished,
            setupState.FinishedUtc,
            setupState.FinishedBy,
            context.User.UserName() ?? "",
            setupState.AuthenticatorRequested,
            schedule.Value.TimeZone,
            schedule.Version > 0,
            ScheduleHelper.IanaIdOf(TimeZoneInfo.Local),
            activeId,
            origin,
            escrow?.ExportedUtc is not null,
            escrow?.Confirmed ?? false,
            setupState.EscrowSkipped,
            setupState.NetworkConfirmed,
            NetworkService.UrlOf(runtime.Current),
            steps,
            open,
            open.Count == 0 && !setupState.Finished,
            setupState.Version);
    }

    private static Task<IResult> GetProgressAsync(HttpContext context, IServiceProvider services)
        => ProgressAsync(context);

    private static async Task<IResult> ProgressAsync(HttpContext context)
    {
        var progress = await BuildProgressAsync(context, context.RequestServices).ConfigureAwait(false);
        ETags.Set(context.Response, progress.Version);
        return TypedResults.Ok(progress);
    }

    private static async Task<IResult> EscrowSkipAsync(HttpContext context, EscrowSkipRequest? body, ISetupStateStore store, AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        if (request.Skipped is not { } skipped)
        {
            throw ApiException.Validation("skipped", Persistence.ValidationCodes.Required);
        }

        var version = ETags.RequireIfMatch(context.Request);
        await EndpointSupport.AuditedAsync(
                context,
                audit,
                AuditActions.SetupEscrowSkipped,
                "setup",
                null,
                () => store.SetEscrowSkippedAsync(skipped, context.User.Actor().Name, version, context.RequestAborted),
                _ => new JsonObject { ["skipped"] = skipped })
            .ConfigureAwait(false);
        return await ProgressAsync(context).ConfigureAwait(false);
    }

    private static async Task<IResult> AuthenticatorAsync(HttpContext context, AuthenticatorRequest? body, ISetupStateStore store)
    {
        var request = EndpointSupport.Require(body);
        if (request.Requested is not { } requested)
        {
            throw ApiException.Validation("requested", Persistence.ValidationCodes.Required);
        }

        var version = ETags.RequireIfMatch(context.Request);
        await store.SetAuthenticatorRequestedAsync(requested, version, context.RequestAborted).ConfigureAwait(false);
        return await ProgressAsync(context).ConfigureAwait(false);
    }

    private static async Task<IResult> FinishAsync(HttpContext context, ISetupStateStore store, AuditWriter audit, SetupFinishedFlag finished)
    {
        var version = ETags.RequireIfMatch(context.Request);
        var progress = await BuildProgressAsync(context, context.RequestServices).ConfigureAwait(false);
        if (progress.Finished)
        {
            throw new ApiException(StatusCodes.Status409Conflict, IdentityErrors.SetupAlreadyFinished);
        }

        if (!progress.CanFinish)
        {
            await EndpointSupport.AuditAsync(context, audit, AuditActions.SetupFinished, "setup", null, new JsonObject { ["error"] = StepsOpen }, AuditOutcome.Failure)
                .ConfigureAwait(false);
            throw new ApiException(StatusCodes.Status409Conflict, StepsOpen);
        }

        await EndpointSupport.AuditedAsync(
                context,
                audit,
                AuditActions.SetupFinished,
                "setup",
                null,
                () => store.FinishAsync(context.User.Actor().Name, version, context.RequestAborted),
                s => new JsonObject { ["escrowSkipped"] = s.EscrowSkipped })
            .ConfigureAwait(false);
        finished.Finished = true;
        return await ProgressAsync(context).ConfigureAwait(false);
    }
}

public sealed class SetupFinishedFlag
{
    private int _finished;

    public bool Finished
    {
        get => Volatile.Read(ref _finished) == 1;
        set => Volatile.Write(ref _finished, value ? 1 : 0);
    }
}
