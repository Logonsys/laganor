using Laganor.Core.Identity;

namespace Laganor.Core.Configuration;

public sealed class SecurityOptions
{
    public const int DefaultSessionIdleTimeoutMinutes = 30;
    public const int DefaultSessionAbsoluteTimeoutMinutes = 12 * 60;
    public const int DefaultLockoutThreshold = 5;
    public const int DefaultLockoutBaseSeconds = 60;
    public const int DefaultLockoutMaxSeconds = 15 * 60;
    public const int MaxApiTokenLifetimeDays = 3650;

    public int SessionIdleTimeoutMinutes { get; set; } = DefaultSessionIdleTimeoutMinutes;

    public int SessionAbsoluteTimeoutMinutes { get; set; } = DefaultSessionAbsoluteTimeoutMinutes;

    public int LockoutThreshold { get; set; } = DefaultLockoutThreshold;

    public int LockoutBaseSeconds { get; set; } = DefaultLockoutBaseSeconds;

    public int LockoutMaxSeconds { get; set; } = DefaultLockoutMaxSeconds;

    public bool RequireSecondFactor { get; set; }

    public int MinimumPasswordLength { get; set; } = PasswordPolicy.MinLength;

    public int? ApiTokenMaxLifetimeDays { get; set; }

    public TimeSpan? LockoutFor(int failedAttempts)
    {
        if (LockoutThreshold <= 0 || failedAttempts < LockoutThreshold)
        {
            return null;
        }

        var level = Math.Min((failedAttempts / LockoutThreshold) - 1, 30);
        var seconds = Math.Min((double)LockoutBaseSeconds * Math.Pow(2, level), LockoutMaxSeconds);
        return TimeSpan.FromSeconds(seconds);
    }

    public DateTimeOffset? TokenLifetimeEnd(DateTimeOffset createdUtc)
        => ApiTokenMaxLifetimeDays is { } days ? createdUtc.AddDays(days) : null;
}
