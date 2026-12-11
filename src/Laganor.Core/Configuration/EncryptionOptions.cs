using Laganor.Core.Crypto;

namespace Laganor.Core.Configuration;

public sealed class EncryptionOptions
{
    public const int DefaultEscrowReconfirmMonths = 6;
    public const int DefaultRotationIntervalMonths = 12;
    public const int MaxMonths = 120;

    public bool Enabled { get; set; } = true;

    public int ChunkSize { get; set; } = BackupCipher.DefaultChunkSize;

    public bool EscrowWarning { get; set; } = true;

    public bool EscrowReconfirm { get; set; }

    public int EscrowReconfirmMonths { get; set; } = DefaultEscrowReconfirmMonths;

    public bool RotationEnabled { get; set; }

    public int RotationIntervalMonths { get; set; } = DefaultRotationIntervalMonths;
}
