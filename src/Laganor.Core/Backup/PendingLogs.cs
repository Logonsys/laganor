using System.Text.Json;
using Laganor.Core.Engines;
using Laganor.Core.Internal;

namespace Laganor.Core.Backup;

public sealed record PendingLog
{
    public required string ArtifactId { get; init; }

    public required string SourceId { get; init; }

    public required string EngineId { get; init; }

    public required string Unit { get; init; }

    public BackupUnit UnitKind { get; init; } = BackupUnit.Database;

    public required string FileName { get; init; }

    public string? JobId { get; init; }

    public string? ParentArtifactId { get; init; }

    public DateTimeOffset StartedUtc { get; init; }

    public DateTimeOffset? TakenUtc { get; init; }

    public bool Compression { get; init; }

    public string? TargetId { get; init; }

    public string? StoredKey { get; init; }

    public BackupArtifact? Artifact { get; init; }

    public long? DecodedSize { get; init; }
}

public static class PendingLogs
{
    public const string Suffix = ".pending.json";

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string PathOf(string directory, string fileName) => Path.Combine(directory, fileName + Suffix);

    public static async Task SaveAsync(string directory, PendingLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        Directory.CreateDirectory(directory);
        var path = PathOf(directory, log.FileName);
        var temporary = path + ".tmp";
        var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            await JsonSerializer.SerializeAsync(stream, log, _json).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }

    public static bool Delete(string directory, string fileName) => FileCleanup.TryDelete(PathOf(directory, fileName));

    public static IReadOnlyList<PendingLog> Read(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var logs = new List<PendingLog>();
        foreach (var path in Directory.EnumerateFiles(directory, "*" + Suffix))
        {
            try
            {
                if (JsonSerializer.Deserialize<PendingLog>(File.ReadAllBytes(path), _json) is { } log
                    && string.Equals(Path.GetFileName(path), log.FileName + Suffix, StringComparison.Ordinal))
                {
                    logs.Add(log);
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                _ = ex;
            }
        }

        return [.. logs.OrderBy(l => l.StartedUtc).ThenBy(l => l.ArtifactId, StringComparer.Ordinal)];
    }
}
