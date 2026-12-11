namespace Laganor.Core.Secrets;

public sealed class SecretVaultOptions
{
    public const string SectionName = "Secrets";

    public const int DefaultKeyCacheMinutes = 60;
    public const int MaxKeyCacheMinutes = 1440;

    public static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(30);

    public string Protector { get; set; } = VaultProtectorIds.Auto;

    public string? KeyFile { get; set; }

    public TimeSpan LockTimeout { get; set; } = DefaultLockTimeout;

    public List<string> PrivateDirectoryAccounts { get; set; } = [];

    public int KeyCacheMinutes { get; set; } = DefaultKeyCacheMinutes;

    public TimeSpan KeyCacheDuration => TimeSpan.FromMinutes(Math.Clamp(KeyCacheMinutes, 0, MaxKeyCacheMinutes));
}
