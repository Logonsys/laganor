using System.Text.Json.Nodes;
using Laganor.Core.Configuration;
using Laganor.Core.Identity;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Identity;
using Laganor.Server.Hosting;
using Laganor.Server.Identity;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Api;

public static class RateLimitPolicies
{
    public const string Authentication = "laganor.authentication";
    public const string PasswordCheck = "laganor.password-check";
}

public static class AuthEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        var auth = api.MapGroup("/auth");
        auth.MapPost("/sign-in", SignInAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitPolicies.Authentication)
            .WithMetadata(CsrfExempt.Instance)
            .Returns<SignInResponse>("SignIn")
            .Produces<SecondFactorChallengeDto>(StatusCodes.Status202Accepted);
        auth.MapPost("/sign-in/second-factor", SecondStepAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitPolicies.Authentication)
            .WithMetadata(CsrfExempt.Instance)
            .Returns<SignInResponse>("CompleteSignInSecondFactor");
        auth.MapPut("/me/language", SetLanguageAsync)
            .RequireAuthorization()
            .Returns<UserDto>("SetCurrentUserLanguage")
            .WithMetadata(AllowedWhileRestricted.Instance);
        auth.MapGet("/second-factor", SecondFactorStatusAsync)
            .RequireAuthorization(Policies.Session)
            .Returns<SecondFactorStatusDto>("GetSecondFactor")
            .WithMetadata(AllowedWhileRestricted.Instance);
        auth.MapPost("/second-factor/enrolment", StartEnrolmentAsync)
            .RequireAuthorization(Policies.Session)
            .RequireRateLimiting(RateLimitPolicies.Authentication)
            .Returns<SecondFactorEnrolmentDto>("StartSecondFactorEnrolment")
            .WithMetadata(AllowedWhileRestricted.Instance);
        auth.MapPost("/second-factor/enrolment/confirm", ConfirmEnrolmentAsync)
            .RequireAuthorization(Policies.Session)
            .RequireRateLimiting(RateLimitPolicies.Authentication)
            .Returns<RecoveryCodesDto>("ConfirmSecondFactorEnrolment")
            .WithMetadata(AllowedWhileRestricted.Instance);
        auth.MapPost("/second-factor/disable", DisableSecondFactorAsync)
            .RequireAuthorization(Policies.Session)
            .RequireRateLimiting(RateLimitPolicies.Authentication)
            .ReturnsNothing("DisableSecondFactor");
        auth.MapPost("/sign-out", SignOutAsync)
            .RequireAuthorization(Policies.Session)
            .Returns<SignOutDto>("SignOut")
            .WithMetadata(AllowedWhileRestricted.Instance);
        auth.MapGet("/me", MeAsync)
            .RequireAuthorization()
            .Returns<MeDto>("GetCurrentUser")
            .WithMetadata(AllowedWhileRestricted.Instance);
        auth.MapPost("/change-password", ChangePasswordAsync)
            .RequireAuthorization(Policies.Session)
            .RequireRateLimiting(RateLimitPolicies.Authentication)
            .Returns<SignInResponse>("ChangePassword")
            .WithMetadata(AllowedWhileRestricted.Instance);
    }


    private static async Task<IResult> SignInAsync(HttpContext context, SignInRequest? body, SignInService signIn)
    {
        if (body?.UserName is not { Length: > 0 } userName || body.Password is not { Length: > 0 } password)
        {
            var errors = new List<(string, string)>();
            if (body?.UserName is not { Length: > 0 })
            {
                errors.Add(("userName", Persistence.ValidationCodes.Required));
            }

            if (body?.Password is not { Length: > 0 })
            {
                errors.Add(("password", Persistence.ValidationCodes.Required));
            }

            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
        }

        if (password.Length > PasswordPolicy.MaxLength * 4)
        {
            throw ApiException.Validation("password", IdentityCodes.PasswordTooLong);
        }

        var attempt = await signIn.SignInAsync(context, userName, password).ConfigureAwait(false);
        if (attempt is null)
        {
            return ApiProblems.Result(context, StatusCodes.Status401Unauthorized, ApiCodes.InvalidCredentials);
        }

        if (attempt.Outcome is { } outcome)
        {
            return TypedResults.Ok(new SignInResponse(UserDto.From(outcome.User), outcome.CsrfToken));
        }

        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Json(new SecondFactorChallengeDto(attempt.Challenge!, attempt.ChallengeExpiresUtc!.Value), ApiJson.Options, statusCode: StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> SecondStepAsync(HttpContext context, SecondFactorSignInRequest? body, SignInService signIn)
    {
        var request = EndpointSupport.Require(body);
        var errors = new List<(string, string)>();
        if (string.IsNullOrEmpty(request.Challenge))
        {
            errors.Add(("challenge", Persistence.ValidationCodes.Required));
        }

        if (string.IsNullOrEmpty(request.Code) == string.IsNullOrEmpty(request.RecoveryCode))
        {
            errors.Add((string.IsNullOrEmpty(request.Code) ? "code" : "recoveryCode", Persistence.ValidationCodes.Required));
        }

        if ((request.Code?.Length ?? 0) > 32 || (request.RecoveryCode?.Length ?? 0) > 64)
        {
            errors.Add(("code", IdentityCodes.SecondFactorCodeInvalid));
        }

        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
        }

        var outcome = await signIn.CompleteSecondFactorAsync(context, request.Challenge, request.Code, request.RecoveryCode).ConfigureAwait(false);
        return outcome is null
            ? ApiProblems.Result(context, StatusCodes.Status401Unauthorized, ApiCodes.InvalidCredentials)
            : TypedResults.Ok(new SignInResponse(UserDto.From(outcome.User), outcome.CsrfToken));
    }

    private static async Task<IResult> SetLanguageAsync(HttpContext context, LanguageRequest? body, IUserStore users, AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        if (!UserLanguages.IsValid(request.Language))
        {
            throw ApiException.Validation("language", Persistence.ValidationCodes.InvalidFormat);
        }

        var userId = context.User.RequireUserId();
        var updated = await UserEndpoints.AuditedAsync(
                context,
                audit,
                AuditActions.LanguageChanged,
                AuditActions.UserTarget,
                userId,
                () => users.SetLanguageAsync(userId, request.Language, context.RequestAborted),
                u => new JsonObject { ["language"] = u.Language })
            .ConfigureAwait(false);
        ETags.Set(context.Response, updated.Version);
        return TypedResults.Ok(UserDto.From(updated));
    }

    private static async Task<IResult> SecondFactorStatusAsync(HttpContext context, ISecondFactorStore store)
    {
        var state = await store.GetAsync(context.User.RequireUserId(), context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(new SecondFactorStatusDto(state.Enabled, state.EnabledUtc, state.Enabled ? state.RecoveryCodesRemaining : 0));
    }

    private static async Task<IResult> StartEnrolmentAsync(HttpContext context, IUserStore users, SecondFactorService factors)
    {
        var user = await users.GetAsync(context.User.RequireUserId(), context.RequestAborted).ConfigureAwait(false)
            ?? throw new ApiException(StatusCodes.Status401Unauthorized, ApiCodes.AuthenticationRequired);
        if (user.SecondFactorEnabled)
        {
            throw new ApiException(StatusCodes.Status409Conflict, ApiCodes.SecondFactorAlreadyEnabled);
        }

        if (user.SignsInWithSso)
        {
            throw new ApiException(StatusCodes.Status409Conflict, ApiCodes.UserSignsInWithSso);
        }

        var enrolment = factors.Start(user, Environment.MachineName.ToLowerInvariant());
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(new SecondFactorEnrolmentDto(enrolment.Secret, enrolment.Issuer, enrolment.AccountName, enrolment.Digits, enrolment.PeriodSeconds, enrolment.Algorithm));
    }

    private static async Task<IResult> ConfirmEnrolmentAsync(HttpContext context, SecondFactorCodeRequest? body, IUserStore users, SecondFactorService factors, AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        var user = await users.GetAsync(context.User.RequireUserId(), context.RequestAborted).ConfigureAwait(false)
            ?? throw new ApiException(StatusCodes.Status401Unauthorized, ApiCodes.AuthenticationRequired);
        if (user.SecondFactorEnabled)
        {
            throw new ApiException(StatusCodes.Status409Conflict, ApiCodes.SecondFactorAlreadyEnabled);
        }

        var codes = await factors.ConfirmAsync(user, request.Code, context.RequestAborted).ConfigureAwait(false);
        if (codes is null)
        {
            await audit.WriteAsync(context, AuditActions.SecondFactorEnrolled, AuditOutcome.Failure, context.User.Actor(), AuditActions.UserTarget, user.Id, new JsonObject { ["error"] = IdentityCodes.SecondFactorCodeInvalid })
                .ConfigureAwait(false);
            throw ApiException.Validation("code", IdentityCodes.SecondFactorCodeInvalid);
        }

        await audit.WriteAsync(context, AuditActions.SecondFactorEnrolled, AuditOutcome.Success, context.User.Actor(), AuditActions.UserTarget, user.Id, new JsonObject { ["recoveryCodes"] = codes.Count })
            .ConfigureAwait(false);
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(new RecoveryCodesDto(codes));
    }

    private static async Task<IResult> DisableSecondFactorAsync(
        HttpContext context,
        DisableSecondFactorRequest? body,
        IUserStore users,
        IPasswordHasher hasher,
        SignInService signIn,
        SecondFactorService factors,
        AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        var credential = await users.GetCredentialAsync(context.User.RequireUserId(), context.RequestAborted).ConfigureAwait(false)
            ?? throw new ApiException(StatusCodes.Status401Unauthorized, ApiCodes.AuthenticationRequired);
        if (!credential.User.SecondFactorEnabled)
        {
            throw new ApiException(StatusCodes.Status409Conflict, ApiCodes.SecondFactorNotEnabled);
        }

        var current = request.CurrentPassword ?? "";
        if (current.Length > PasswordPolicy.MaxLength * 4 || hasher.Verify(current, credential.PasswordHash) == PasswordVerification.Failed)
        {
            await signIn.RecordFailureAsync(context, credential.User, "wrong-current-password").ConfigureAwait(false);
            await audit.WriteAsync(context, AuditActions.SecondFactorDisabled, AuditOutcome.Failure, context.User.Actor(), AuditActions.UserTarget, credential.User.Id, new JsonObject { ["error"] = ApiCodes.CurrentPasswordInvalid })
                .ConfigureAwait(false);
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.CurrentPasswordInvalid);
        }

        var useRecovery = !string.IsNullOrEmpty(request.RecoveryCode);
        var accepted = useRecovery
            ? await factors.UseRecoveryCodeAsync(credential.User.Id, request.RecoveryCode, context.RequestAborted).ConfigureAwait(false)
            : await factors.VerifyCodeAsync(credential.User.Id, request.Code, context.RequestAborted).ConfigureAwait(false);
        if (!accepted)
        {
            await signIn.RecordFailureAsync(context, credential.User, "wrong-second-factor").ConfigureAwait(false);
            await audit.WriteAsync(context, AuditActions.SecondFactorFailed, AuditOutcome.Failure, context.User.Actor(), AuditActions.UserTarget, credential.User.Id, new JsonObject { ["method"] = useRecovery ? "recovery-code" : "totp", ["purpose"] = "disable" })
                .ConfigureAwait(false);
            throw ApiException.Validation(useRecovery ? "recoveryCode" : "code", IdentityCodes.SecondFactorCodeInvalid);
        }

        await factors.RemoveAsync(credential.User.Id, null, context.RequestAborted).ConfigureAwait(false);
        await audit.WriteAsync(context, AuditActions.SecondFactorDisabled, AuditOutcome.Success, context.User.Actor(), AuditActions.UserTarget, credential.User.Id)
            .ConfigureAwait(false);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> SignOutAsync(HttpContext context, ISessionStore sessions, IUserStore users, SsoService sso, AuditWriter audit)
    {
        var user = await users.GetAsync(context.User.RequireUserId(), context.RequestAborted).ConfigureAwait(false);
        var providerSignOut = user is null ? null : await sso.ProviderSignOutUrlAsync(context, user).ConfigureAwait(false);
        if (context.User.SessionIdOf() is { } sessionId)
        {
            await sessions.DeleteAsync(sessionId, context.RequestAborted).ConfigureAwait(false);
        }

        SessionCookie.Clear(context.Response);
        await audit.WriteAsync(context, AuditActions.SignOut, AuditOutcome.Success, context.User.Actor(), AuditActions.SessionTarget, context.User.SessionIdOf())
            .ConfigureAwait(false);
        return TypedResults.Ok(new SignOutDto { ProviderSignOutUrl = providerSignOut });
    }

    private static async Task<IResult> MeAsync(HttpContext context, IUserStore users)
    {
        var user = await users.GetAsync(context.User.RequireUserId(), context.RequestAborted).ConfigureAwait(false)
            ?? throw new ApiException(StatusCodes.Status401Unauthorized, ApiCodes.AuthenticationRequired);
        var csrf = context.User.IsSession() ? context.Items[SessionCookie.CsrfItemKey] as string : null;
        return TypedResults.Ok(new MeDto(
            UserDto.From(user),
            context.User.Role() ?? UserRole.Viewer,
            context.User.IsSession() ? LaganorClaims.SessionMethod : LaganorClaims.TokenMethod,
            csrf)
        {
            Restriction = context.User.RestrictionOf(),
        });
    }

    private static async Task<IResult> ChangePasswordAsync(
        HttpContext context,
        ChangePasswordRequest? body,
        IUserStore users,
        ISessionStore sessions,
        IPasswordHasher hasher,
        SignInService signIn,
        AuditWriter audit,
        IOptionsMonitor<LaganorOptions> options)
    {
        var request = body ?? throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.RequestBodyInvalid);
        var ct = context.RequestAborted;
        var credential = await users.GetCredentialAsync(context.User.RequireUserId(), ct).ConfigureAwait(false)
            ?? throw new ApiException(StatusCodes.Status401Unauthorized, ApiCodes.AuthenticationRequired);
        if (credential.User.SignsInWithSso)
        {
            throw new ApiException(StatusCodes.Status409Conflict, ApiCodes.UserSignsInWithSso);
        }

        var current = request.CurrentPassword ?? "";
        if (current.Length > PasswordPolicy.MaxLength * 4 || hasher.Verify(current, credential.PasswordHash) == PasswordVerification.Failed)
        {
            await signIn.RecordFailureAsync(context, credential.User, "wrong-current-password").ConfigureAwait(false);
            await audit.WriteAsync(context, AuditActions.PasswordChanged, AuditOutcome.Failure, context.User.Actor(), AuditActions.UserTarget, credential.User.Id)
                .ConfigureAwait(false);
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.CurrentPasswordInvalid);
        }

        if (PasswordPolicy.Check(request.NewPassword, credential.User.UserName, options.CurrentValue.Security.MinimumPasswordLength) is { } error)
        {
            throw ApiException.Validation("newPassword", error);
        }

        var updated = await users.SetPasswordAsync(credential.User.Id, hasher.Hash(request.NewPassword!), null, ct).ConfigureAwait(false);
        var revoked = await sessions.DeleteForUserAsync(updated.Id, null, ct).ConfigureAwait(false);
        var outcome = await signIn.StartSessionAsync(context, updated).ConfigureAwait(false);
        await audit.WriteAsync(
                context,
                AuditActions.PasswordChanged,
                AuditOutcome.Success,
                context.User.Actor(),
                AuditActions.UserTarget,
                updated.Id,
                new JsonObject { ["sessionsRevoked"] = revoked })
            .ConfigureAwait(false);
        return TypedResults.Ok(new SignInResponse(UserDto.From(updated), outcome.CsrfToken));
    }
}
