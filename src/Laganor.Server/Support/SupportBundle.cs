using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core;
using Laganor.Persistence.Audit;
using Laganor.Persistence.History;
using Laganor.Persistence.Transfer;
using Laganor.Server.Api;
using Laganor.Server.Hosting;
using Laganor.Server.Logging;

namespace Laganor.Server.Support;

public sealed record SupportBundleFile(Stream Content, string FileName, IReadOnlyList<string> Entries, bool LogsTruncated);

public sealed class SupportBundle
{
    public const string ContentType = "application/zip";
    public const string FilePrefix = "support-";
    public const long MaxLogBytes = 64L * 1024 * 1024;
    public const int RunLimit = 200;
    public const int AuditLimit = 500;

    private static readonly JsonSerializerOptions _indented = new(ApiJson.Options) { WriteIndented = true };

    private readonly SystemInfoReader _info;
    private readonly IConfigurationTransfer _transfer;
    private readonly IRunHistoryStore _history;
    private readonly IAuditLog _audit;
    private readonly BootstrapSettings _bootstrap;
    private readonly TimeProvider _time;

    public SupportBundle(SystemInfoReader info, IConfigurationTransfer transfer, IRunHistoryStore history, IAuditLog audit, BootstrapSettings bootstrap, TimeProvider time)
    {
        _info = info;
        _transfer = transfer;
        _history = history;
        _audit = audit;
        _bootstrap = bootstrap;
        _time = time;
    }

    public long LogLimit { get; init; } = MaxLogBytes;

    public async Task<SupportBundleFile> CreateAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var paths = _bootstrap.Paths;
        Directory.CreateDirectory(paths.TemporaryDirectory);
        var path = Path.Combine(paths.TemporaryDirectory, FilePrefix + Guid.NewGuid().ToString("N") + ".zip");
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        try
        {
            var entries = new List<string>();
            var truncated = false;
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
            {
                var info = await _info.ReadAsync(cancellationToken).ConfigureAwait(false);
                Add(zip, entries, "system.json", JsonSerializer.SerializeToUtf8Bytes(info, _indented));

                using (var configuration = new MemoryStream())
                {
                    await _transfer.ExportAsync(configuration, cancellationToken).ConfigureAwait(false);
                    Add(zip, entries, "configuration.json", configuration.ToArray());
                }

                var runs = await _history.QueryAsync(new RunHistoryQuery { Limit = RunLimit }, cancellationToken).ConfigureAwait(false);
                Add(zip, entries, "runs.json", Redacted(JsonSerializer.SerializeToNode(runs.Items.Select(RunDto.From).ToList(), ApiJson.Options)));

                var records = await _audit.QueryAsync(new AuditQuery { Limit = AuditLimit }, cancellationToken).ConfigureAwait(false);
                var verification = await _audit.VerifyAsync(cancellationToken).ConfigureAwait(false);
                var audit = new JsonObject
                {
                    ["intact"] = verification.IsIntact,
                    ["recordsVerified"] = verification.RecordsVerified,
                    ["brokenAtSequence"] = verification.BrokenAtSequence,
                    ["records"] = new JsonArray(
                    [
                        .. records.Items.Select(r => (JsonNode)new JsonObject
                        {
                            ["sequence"] = r.Sequence,
                            ["occurredUtc"] = r.OccurredUtc.ToString("O", CultureInfo.InvariantCulture),
                            ["action"] = r.Action,
                            ["outcome"] = r.Outcome.ToString().ToLowerInvariant(),
                            ["targetType"] = r.TargetType,
                            ["targetId"] = r.TargetId,
                            ["detail"] = r.Detail,
                        }),
                    ]),
                };
                Add(zip, entries, "audit.json", Redacted(audit));

                truncated = await AddLogsAsync(zip, entries, paths.LogsDirectory, cancellationToken).ConfigureAwait(false);

                var manifest = new JsonObject
                {
                    ["format"] = "laganor-support-bundle",
                    ["version"] = 1,
                    ["createdUtc"] = now.ToString("O", CultureInfo.InvariantCulture),
                    ["productVersion"] = ProductInfo.Version,
                    ["logsTruncated"] = truncated,
                    ["files"] = new JsonArray([.. entries.Select(e => (JsonNode)JsonValue.Create(e)!)]),
                };
                Add(zip, entries, "manifest.json", Encoding.UTF8.GetBytes(manifest.ToJsonString(_indented)));
            }

            await file.FlushAsync(cancellationToken).ConfigureAwait(false);
            file.Position = 0;
            var name = "laganor-support-" + now.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".zip";
            return new SupportBundleFile(file, name, entries, truncated);
        }
        catch
        {
            await file.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static void RedactStrings(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject item:
                foreach (var (key, value) in item.ToList())
                {
                    if (value is JsonValue text && text.TryGetValue<string>(out var content))
                    {
                        item[key] = LogRedactor.Redact(content);
                    }
                    else
                    {
                        RedactStrings(value);
                    }
                }

                break;
            case JsonArray list:
                for (var i = 0; i < list.Count; i++)
                {
                    if (list[i] is JsonValue text && text.TryGetValue<string>(out var content))
                    {
                        list[i] = LogRedactor.Redact(content);
                    }
                    else
                    {
                        RedactStrings(list[i]);
                    }
                }

                break;
            default:
                break;
        }
    }

    private static byte[] Redacted(JsonNode? node)
    {
        RedactStrings(node);
        return Encoding.UTF8.GetBytes(node?.ToJsonString(_indented) ?? "null");
    }

    private static void Add(ZipArchive zip, List<string> entries, string name, byte[] content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using (var stream = entry.Open())
        {
            stream.Write(content);
        }

        entries.Add(name);
    }

    private async Task<bool> AddLogsAsync(ZipArchive zip, List<string> entries, string directory, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(directory))
        {
            return false;
        }

        var remaining = LogLimit;
        var truncated = false;
        foreach (var log in new DirectoryInfo(directory).EnumerateFiles("*.log").OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name, StringComparer.Ordinal))
        {
            if (remaining <= 0)
            {
                truncated = true;
                break;
            }

            try
            {
                var source = new FileStream(log.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using (source.ConfigureAwait(false))
                {
                    var length = source.Length;
                    if (length > remaining)
                    {
                        truncated = true;
                        source.Position = length - remaining;
                        length = remaining;
                    }

                    var name = "logs/" + log.Name;
                    var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                    var target = entry.Open();
                    await using (target.ConfigureAwait(false))
                    {
                        var buffer = new byte[81920];
                        var left = length;
                        while (left > 0)
                        {
                            var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), cancellationToken).ConfigureAwait(false);
                            if (read == 0)
                            {
                                break;
                            }

                            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                            left -= read;
                        }
                    }

                    entries.Add(name);
                    remaining -= length;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                truncated = true;
            }
        }

        return truncated;
    }
}
