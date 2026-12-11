using Laganor.Core.Configuration;

namespace Laganor.Core.Crypto;

public enum EscrowStanding
{
    Confirmed,
    NotConfirmed,
    ConfirmationDue,
}

public static class KeyLifecycle
{
    public static DateTimeOffset? NextRotation(EncryptionOptions options, DateTimeOffset? activeCreatedUtc)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.RotationEnabled || activeCreatedUtc is not { } created)
        {
            return null;
        }

        return created.ToUniversalTime().AddMonths(Math.Clamp(options.RotationIntervalMonths, 1, EncryptionOptions.MaxMonths));
    }

    public static bool RotationDue(EncryptionOptions options, DateTimeOffset? activeCreatedUtc, DateTimeOffset now)
        => NextRotation(options, activeCreatedUtc) is { } next && next <= now;

    public static DateTimeOffset? ConfirmationDueUtc(EncryptionOptions options, DateTimeOffset? confirmedUtc)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.EscrowReconfirm || confirmedUtc is not { } confirmed)
        {
            return null;
        }

        return confirmed.ToUniversalTime().AddMonths(Math.Clamp(options.EscrowReconfirmMonths, 1, EncryptionOptions.MaxMonths));
    }

    public static EscrowStanding Standing(EncryptionOptions options, DateTimeOffset? confirmedUtc, DateTimeOffset now)
    {
        if (confirmedUtc is null)
        {
            return EscrowStanding.NotConfirmed;
        }

        return ConfirmationDueUtc(options, confirmedUtc) is { } due && due <= now ? EscrowStanding.ConfirmationDue : EscrowStanding.Confirmed;
    }
}
