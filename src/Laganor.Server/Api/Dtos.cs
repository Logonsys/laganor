using Laganor.Core.Identity;
using Laganor.Persistence.Identity;
using Laganor.Server.Identity;

namespace Laganor.Server.Api;

public sealed record UserDto(
    string Id,
    string UserName,
    string DisplayName,
    UserRole Role,
    bool Enabled,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    DateTimeOffset? PasswordChangedUtc,
    DateTimeOffset? LastSignInUtc,
    int FailedSignInCount,
    DateTimeOffset? LockedOutUntilUtc,
    string? Language,
    bool SecondFactorEnabled,
    long Version)
{
    public bool ConsoleSignIn { get; init; } = true;

    public bool PasswordChangeRequired { get; init; }

    public string? LastSignInAddress { get; init; }

    public int? ActiveSessions { get; init; }

    public string SignIn { get; init; } = LaganorClaims.PasswordSignIn;

    public static UserDto From(StoredUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return new UserDto(
            user.Id,
            user.UserName,
            user.DisplayName,
            user.Role,
            user.Enabled,
            user.CreatedUtc,
            user.UpdatedUtc,
            user.PasswordChangedUtc,
            user.LastSignInUtc,
            user.FailedSignInCount,
            user.LockoutUntilUtc,
            user.Language,
            user.SecondFactorEnabled,
            user.Version)
        {
            ConsoleSignIn = user.ConsoleSignIn,
            PasswordChangeRequired = user.PasswordChangeRequired,
            LastSignInAddress = user.LastSignInAddress,
            SignIn = user.SignsInWithSso ? LaganorClaims.SsoMethod : LaganorClaims.PasswordSignIn,
        };
    }
}

public sealed record SessionDto(
    string Id,
    string UserId,
    DateTimeOffset CreatedUtc,
    DateTimeOffset LastSeenUtc,
    string? SourceAddress,
    string? UserAgent,
    bool Current)
{
    public static SessionDto From(StoredSession session, string? currentSessionId)
    {
        ArgumentNullException.ThrowIfNull(session);
        return new SessionDto(
            session.Id,
            session.UserId,
            session.CreatedUtc,
            session.LastSeenUtc,
            session.SourceAddress,
            session.UserAgent,
            session.Id == currentSessionId)
        {
            Browser = UserAgents.Browser(session.UserAgent),
            Platform = UserAgents.Platform(session.UserAgent),
        };
    }

    public string? UserName { get; init; }

    public string? Browser { get; init; }

    public string? Platform { get; init; }
}

public sealed record ApiTokenDto(
    string Id,
    string UserId,
    string Name,
    string Prefix,
    UserRole Role,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? ExpiresUtc,
    DateTimeOffset? LastUsedUtc,
    string? LastUsedAddress,
    DateTimeOffset? RevokedUtc)
{
    public static ApiTokenDto From(StoredApiToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return new ApiTokenDto(
            token.Id,
            token.UserId,
            token.Name,
            token.DisplayPrefix,
            token.Role,
            token.CreatedUtc,
            token.ExpiresUtc,
            token.LastUsedUtc,
            token.LastUsedAddress,
            token.RevokedUtc);
    }

    public string? OwnerName { get; init; }

    public DateTimeOffset? LifetimeEndUtc { get; init; }
}

public sealed record CreatedApiTokenDto(string Token, ApiTokenDto Details);

public sealed record EndedSessionsDto(int Ended);

public sealed record MeDto(UserDto User, UserRole EffectiveRole, string AuthenticationMethod, string? CsrfToken)
{
    public string? Restriction { get; init; }
}

public sealed record SignInResponse(UserDto User, string CsrfToken);

public sealed record SecondFactorChallengeDto(string Challenge, DateTimeOffset ExpiresUtc);

public sealed record SecondFactorStatusDto(bool Enabled, DateTimeOffset? EnabledUtc, int RecoveryCodesRemaining);

public sealed record SecondFactorEnrolmentDto(string Secret, string Issuer, string AccountName, int Digits, int PeriodSeconds, string Algorithm);

public sealed record RecoveryCodesDto(IReadOnlyList<string> Codes);

public sealed record HealthDto(string Status);

public sealed class SetupRequest
{
    public string? Token { get; set; }

    public string? UserName { get; set; }

    public string? DisplayName { get; set; }

    public string? Password { get; set; }

    public bool? AuthenticatorRequested { get; set; }
}

public sealed class SecondFactorSignInRequest
{
    public string? Challenge { get; set; }

    public string? Code { get; set; }

    public string? RecoveryCode { get; set; }
}

public sealed class SecondFactorCodeRequest
{
    public string? Code { get; set; }
}

public sealed class DisableSecondFactorRequest
{
    public string? CurrentPassword { get; set; }

    public string? Code { get; set; }

    public string? RecoveryCode { get; set; }
}

public sealed class LanguageRequest
{
    public string? Language { get; set; }
}

public sealed class SignInRequest
{
    public string? UserName { get; set; }

    public string? Password { get; set; }
}

public sealed class ChangePasswordRequest
{
    public string? CurrentPassword { get; set; }

    public string? NewPassword { get; set; }
}

public sealed class CreateUserRequest
{
    public string? UserName { get; set; }

    public string? DisplayName { get; set; }

    public UserRole? Role { get; set; }

    public string? Password { get; set; }

    public bool? Enabled { get; set; }

    public bool? ConsoleSignIn { get; set; }

    public bool? PasswordChangeRequired { get; set; }
}

public sealed class UpdateUserRequest
{
    public string? DisplayName { get; set; }
}

public sealed class SetRoleRequest
{
    public UserRole? Role { get; set; }
}

public sealed class ResetPasswordRequest
{
    public string? NewPassword { get; set; }

    public bool? ChangeRequired { get; set; }
}

public sealed class UserPasswordCheckRequest
{
    public string? UserName { get; set; }

    public string? Password { get; set; }
}

public sealed class CreateTokenRequest
{
    public string? Name { get; set; }

    public UserRole? Role { get; set; }

    public DateTimeOffset? ExpiresUtc { get; set; }

    public string? OwnerId { get; set; }
}
