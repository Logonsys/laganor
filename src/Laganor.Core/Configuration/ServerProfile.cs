using System.Globalization;
using System.Text;
using Laganor.Core.Jobs;

namespace Laganor.Core.Configuration;

public sealed class ServerProfile
{
    public const string FallbackId = "server";

    public const int MaxIdLength = 32;

    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public bool Enabled { get; set; } = true;

    public string Engine { get; set; } = "";

    public ConnectionOptions Connection { get; set; } = new();

    public Dictionary<string, string> EngineSettings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public DatabaseSelectionOptions Databases { get; set; } = new();

    public string? StagingDirectory { get; set; }

    public string? ServerStagingDirectory { get; set; }

    public string? StoragePrefix { get; set; }

    public List<string> StorageTargets { get; set; } = [];

    public List<BackupJob> Jobs { get; set; } = [];

    public BackupWindow? Window { get; set; }

    public RecoveryObjective? Objective { get; set; }

    public DateTimeOffset? PausedUntilUtc { get; set; }

    public Restore.RestoreDrillPlan? Drill { get; set; }

    public DirectWriteSettings? DirectWrite { get; set; }

    public StagingShareSettings? StagingShare { get; set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name;

    public string EffectiveStoragePrefix => string.IsNullOrWhiteSpace(StoragePrefix) ? Id : StoragePrefix.Trim();

    public string DefaultPasswordSecretName => $"db-password-{Id}";

    public ServerProfile Clone() => new()
    {
        Id = Id,
        Name = Name,
        Enabled = Enabled,
        Engine = Engine,
        Connection = Connection.Clone(),
        EngineSettings = new Dictionary<string, string>(EngineSettings, StringComparer.OrdinalIgnoreCase),
        Databases = Databases.Clone(),
        StagingDirectory = StagingDirectory,
        ServerStagingDirectory = ServerStagingDirectory,
        StoragePrefix = StoragePrefix,
        StorageTargets = [.. StorageTargets],
        Jobs = [.. Jobs.Select(j => j.Clone())],
        Window = Window?.Clone(),
        Objective = Objective?.Clone(),
        PausedUntilUtc = PausedUntilUtc,
        Drill = Drill?.Clone(),
        DirectWrite = DirectWrite is null ? null : DirectWrite with { },
        StagingShare = StagingShare is null ? null : StagingShare with { },
    };

    public BackupJob? FindJob(string jobId) => Jobs.FirstOrDefault(j => string.Equals(j.Id, jobId, StringComparison.Ordinal));

    public bool IsPaused(DateTimeOffset nowUtc) => PausedUntilUtc is { } until && until > nowUtc;

    public static bool IsValidId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id[0] == '-' || id[^1] == '-')
        {
            return false;
        }

        foreach (var ch in id)
        {
            if (ch is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    public static string MakeId(string? name, IEnumerable<string> existing)
    {
        ArgumentNullException.ThrowIfNull(existing);

        var taken = new HashSet<string>(existing.Where(e => !string.IsNullOrEmpty(e)), StringComparer.OrdinalIgnoreCase);
        var decomposed = (name ?? "").Trim().Normalize(NormalizationForm.FormKD);

        var sb = new StringBuilder(decomposed.Length);
        foreach (var raw in decomposed)
        {
            if (IsCombiningMark(raw))
            {
                continue;
            }

            var ch = char.ToLowerInvariant(raw);
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                sb.Append(ch);
            }
            else if (sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }
        }

        var baseId = sb.ToString().Trim('-');
        if (baseId.Length > MaxIdLength)
        {
            baseId = baseId[..MaxIdLength].Trim('-');
        }

        if (baseId.Length == 0)
        {
            baseId = FallbackId;
        }

        var id = baseId;
        for (var suffix = 2; taken.Contains(id); suffix++)
        {
            id = string.Create(CultureInfo.InvariantCulture, $"{baseId}-{suffix}");
        }

        return id;
    }

    private static bool IsCombiningMark(char ch)
        => CharUnicodeInfo.GetUnicodeCategory(ch)
            is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
}

public sealed record DirectWriteSettings
{
    public string TargetId { get; init; } = "";

    public string? NativeEncryptionCertificate { get; init; }

    public string AcknowledgedBy { get; init; } = "";

    public DateTimeOffset AcknowledgedUtc { get; init; }

    public const int MaxCertificateNameLength = 128;

    public static bool IsValidCertificateName(string name)
        => !string.IsNullOrWhiteSpace(name) && name.Length <= MaxCertificateNameLength && name.Trim() == name && !name.Any(char.IsControl);
}

public sealed record StagingShareSettings
{
    public const int DefaultPort = 445;
    public const int MaxShareNameLength = 80;

    private static readonly System.Buffers.SearchValues<char> _invalidShareCharacters = System.Buffers.SearchValues.Create("\\/:*?\"<>|");

    public string Host { get; init; } = "";

    public int? Port { get; init; }

    public string Share { get; init; } = "";

    public string ServerRoot { get; init; } = "";

    public string Domain { get; init; } = "";

    public string UserName { get; init; } = "";

    public string PasswordSecretName { get; init; } = "";

    public bool RequireEncryption { get; init; } = true;

    public int EffectivePort => Port ?? DefaultPort;

    public string Address => @"\\" + Host + @"\" + Share;

    public static bool IsValidShareName(string? name)
        => !string.IsNullOrWhiteSpace(name)
           && name.Length <= MaxShareNameLength
           && name.Trim() == name
           && name.AsSpan().IndexOfAny(_invalidShareCharacters) < 0
           && !name.Any(char.IsControl);
}

public static class DirectWriteCodes
{
    public const string TargetNotOnSource = "core.direct-write-target-not-on-source";
    public const string TargetUnsupported = "core.direct-write-target-unsupported";
    public const string EngineUnsupported = "core.direct-write-engine-unsupported";
    public const string ConfirmationMismatch = "core.direct-write-confirmation-mismatch";
}
