using System.Text.Json.Nodes;
using Laganor.Core.Configuration;

namespace Laganor.Core.Storage;

public sealed class StorageTarget
{
    public const int MaxIdLength = 32;
    public const int MaxNameLength = 128;
    public const int MaxKindLength = 32;
    public const long MinBandwidthLimitBytesPerSecond = 1024;

    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string Kind { get; set; } = "";

    public JsonObject Settings { get; set; } = [];

    public bool Enabled { get; set; } = true;

    public StorageRetentionPolicy? Retention { get; set; }

    public long? BandwidthLimitBytesPerSecond { get; set; }

    public BandwidthWindow? BandwidthWindow { get; set; }

    public StorageRetryOptions Retry { get; set; } = new();

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name;

    public static bool IsValidId(string? id) => id is not null && ServerProfile.IsValidId(id) && id.Length <= MaxIdLength;

    public StorageTarget Clone() => new()
    {
        Id = Id,
        Name = Name,
        Kind = Kind,
        Settings = (JsonObject)Settings.DeepClone(),
        Enabled = Enabled,
        Retention = Retention?.Clone(),
        BandwidthLimitBytesPerSecond = BandwidthLimitBytesPerSecond,
        BandwidthWindow = BandwidthWindow?.Clone(),
        Retry = Retry.Clone(),
    };

    public string? GetString(string setting)
        => Settings.TryGetPropertyValue(setting, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    public bool? GetBoolean(string setting)
        => Settings.TryGetPropertyValue(setting, out var node) && node is JsonValue value && value.TryGetValue<bool>(out var flag)
            ? flag
            : null;

    public long? GetInt64(string setting)
        => Settings.TryGetPropertyValue(setting, out var node) && node is JsonValue value && value.TryGetValue<long>(out var number)
            ? number
            : null;
}

public sealed class StorageRetentionPolicy
{
    public const int MaxKeepDaily = 3650;
    public const int MaxKeepPerDay = 1440;
    public const int MaxKeepWeekly = 520;
    public const int MaxKeepMonthly = 1200;
    public const int MaxKeepYearly = 100;

    public int Days { get; set; } = 14;

    public int KeepLastPerUnit { get; set; } = 7;

    public int? KeepDaily { get; set; }

    public int? KeepPerDay { get; set; }

    public int? KeepWeekly { get; set; }

    public int? KeepMonthly { get; set; }

    public int? KeepYearly { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsTiered => KeepDaily is not null || KeepWeekly is not null || KeepMonthly is not null || KeepYearly is not null;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => IsTiered
        ? KeepDaily is null or (>= 0 and <= MaxKeepDaily)
          && KeepPerDay is null or (>= 1 and <= MaxKeepPerDay)
          && KeepWeekly is null or (>= 0 and <= MaxKeepWeekly)
          && KeepMonthly is null or (>= 0 and <= MaxKeepMonthly)
          && KeepYearly is null or (>= 0 and <= MaxKeepYearly)
          && (KeepDaily ?? 0) + (KeepWeekly ?? 0) + (KeepMonthly ?? 0) + (KeepYearly ?? 0) > 0
        : Days >= 0 && KeepLastPerUnit >= 0;

    public static StorageRetentionPolicy Tiered(int daily, int weekly, int monthly, int yearly, int perDay = 1) => new()
    {
        KeepDaily = daily,
        KeepPerDay = perDay,
        KeepWeekly = weekly,
        KeepMonthly = monthly,
        KeepYearly = yearly,
    };

    public StorageRetentionPolicy Clone() => (StorageRetentionPolicy)MemberwiseClone();

    public static StorageRetentionPolicy From(RetentionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new StorageRetentionPolicy { Days = options.RemoteDays, KeepLastPerUnit = options.KeepLastPerDatabase };
    }
}

public sealed class StorageRetryOptions
{
    public const int MaxAttemptsLimit = 20;

    public int MaxAttempts { get; set; } = 4;

    public TimeSpan InitialDelay { get; set; } = TimeSpan.FromSeconds(2);

    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromMinutes(1);

    public StorageRetryOptions Clone() => (StorageRetryOptions)MemberwiseClone();

    public TimeSpan DelayBefore(int nextAttempt, double jitter)
    {
        var exponent = Math.Clamp(nextAttempt - 2, 0, 30);
        var ceiling = Math.Min(InitialDelay.TotalMilliseconds * Math.Pow(2, exponent), MaxDelay.TotalMilliseconds);
        var half = ceiling / 2;
        return TimeSpan.FromMilliseconds(half + (half * Math.Clamp(jitter, 0, 1)));
    }
}
