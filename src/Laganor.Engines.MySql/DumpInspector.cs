using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Laganor.Engines.MySql;

public sealed record DumpFacts
{
    public bool HeaderRecognized { get; init; }

    public bool Completed { get; init; }

    public string? BinaryLogFile { get; init; }

    public long? BinaryLogPosition { get; init; }

    public string? GtidPurged { get; init; }

    public string? GtidSlavePos { get; init; }

    public IReadOnlyList<string> InsufficientPrivileges { get; init; } = [];
}

public sealed partial class DumpInspector
{
    public const string CompletionMarker = "-- Dump completed";
    public const int MaxCollectedLine = 64 * 1024;
    public const int MaxGtidText = 1024 * 1024;

    private static readonly string[] _headers = ["-- MySQL dump", "-- MariaDB dump"];
    private const int HeaderLines = 3;
    private const string DatabaseLabel = "Database: ";
    private const string CommentOpen = "/" + "*";
    private const string GtidPurgedPrefix = CommentOpen + " SET @@GLOBAL.GTID_PURGED=";
    private const string GtidSlavePosPrefix = "-- SET GLOBAL gtid_slave_pos=";
    private const string InsufficientPrefix = "-- insufficient privileges";

    private readonly StringBuilder _gtid = new();
    private readonly List<byte> _line = [];
    private readonly List<string> _insufficient = [];
    private bool _collecting;
    private bool _skipping;
    private bool _atLineStart = true;
    private bool _gtidOpen;
    private bool _headerSeen;
    private int _nonEmptyLines;
    private bool _lastLineIsMarker;
    private string? _binlogFile;
    private long? _binlogPosition;
    private string? _gtidPurged;
    private string? _gtidSlavePos;

    public DumpFacts Facts => new()
    {
        HeaderRecognized = _headerSeen,
        Completed = _lastLineIsMarker,
        BinaryLogFile = _binlogFile,
        BinaryLogPosition = _binlogPosition,
        GtidPurged = _gtidPurged,
        GtidSlavePos = _gtidSlavePos,
        InsufficientPrivileges = [.. _insufficient],
    };

    public void Observe(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            if (_atLineStart)
            {
                _atLineStart = false;
                var first = data[0];
                _collecting = first is (byte)'-' or (byte)'/' || _gtidOpen;
                _skipping = !_collecting;
                if (first is not ((byte)'\n' or (byte)'\r'))
                {
                    _lastLineIsMarker = false;
                    _nonEmptyLines++;
                }
            }

            var newline = data.IndexOf((byte)'\n');
            var segment = newline < 0 ? data : data[..newline];
            if (_collecting && !_skipping)
            {
                if (_line.Count + segment.Length > MaxCollectedLine)
                {
                    _skipping = true;
                    _line.Clear();
                }
                else
                {
                    _line.AddRange(segment);
                }
            }

            if (newline < 0)
            {
                return;
            }

            EndLine();
            data = data[(newline + 1)..];
        }
    }

    public void Complete()
    {
        if (!_atLineStart)
        {
            EndLine();
        }
    }

    public static async Task<(bool Header, bool Completed)> InspectFileAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        const int window = 64 * 1024;
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            var head = new byte[(int)Math.Min(window, stream.Length)];
            await stream.ReadExactlyAsync(head, cancellationToken).ConfigureAwait(false);
            var headInspector = new DumpInspector();
            headInspector.Observe(head);
            headInspector.Complete();

            var tailLength = (int)Math.Min(window, stream.Length);
            stream.Seek(-tailLength, SeekOrigin.End);
            var tail = new byte[tailLength];
            await stream.ReadExactlyAsync(tail, cancellationToken).ConfigureAwait(false);
            var start = stream.Length > window ? Array.IndexOf(tail, (byte)'\n') + 1 : 0;
            var tailInspector = new DumpInspector();
            tailInspector.Observe(tail.AsSpan(start));
            tailInspector.Complete();
            return (headInspector._headerSeen, tailInspector._lastLineIsMarker);
        }
    }

    public static async Task<string?> ReadSchemaNameAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            var head = new byte[(int)Math.Min(8192, stream.Length)];
            await stream.ReadExactlyAsync(head, cancellationToken).ConfigureAwait(false);
            foreach (var line in Encoding.UTF8.GetString(head).Split('\n').Take(HeaderLines + 3))
            {
                var at = line.IndexOf(DatabaseLabel, StringComparison.Ordinal);
                if (line.StartsWith("-- Host:", StringComparison.Ordinal) && at > 0)
                {
                    var name = line[(at + DatabaseLabel.Length)..].TrimEnd('\r');
                    return name.Length == 0 ? null : name;
                }
            }

            return null;
        }
    }

    private void EndLine()
    {
        var wasCollecting = _collecting && !_skipping;
        _atLineStart = true;
        _collecting = false;
        _skipping = false;
        if (!wasCollecting)
        {
            _line.Clear();
            return;
        }

        var text = Encoding.UTF8.GetString([.. _line]).TrimEnd('\r');
        _line.Clear();
        if (text.Length == 0)
        {
            return;
        }

        if (_nonEmptyLines <= HeaderLines && _headers.Any(h => text.StartsWith(h, StringComparison.Ordinal)))
        {
            _headerSeen = true;
        }

        _lastLineIsMarker = text.StartsWith(CompletionMarker, StringComparison.Ordinal);
        if (_gtidOpen)
        {
            AppendGtid(text);
            return;
        }

        if (text.StartsWith(GtidPurgedPrefix, StringComparison.Ordinal))
        {
            _gtidOpen = true;
            AppendGtid(text[GtidPurgedPrefix.Length..]);
            return;
        }

        if (text.StartsWith(GtidSlavePosPrefix, StringComparison.Ordinal))
        {
            _gtidSlavePos = Unquote(text[GtidSlavePosPrefix.Length..].TrimEnd(';'));
            return;
        }

        if (text.StartsWith(InsufficientPrefix, StringComparison.Ordinal))
        {
            _insufficient.Add(text[2..].Trim());
            return;
        }

        var position = BinaryLogPositionPattern().Match(text);
        if (position.Success && _binlogFile is null)
        {
            _binlogFile = position.Groups["file"].Value.Replace("''", "'", StringComparison.Ordinal);
            _binlogPosition = long.Parse(position.Groups["pos"].Value, CultureInfo.InvariantCulture);
        }
    }

    private void AppendGtid(string text)
    {
        if (_gtid.Length + text.Length > MaxGtidText)
        {
            _gtidOpen = false;
            _gtid.Clear();
            return;
        }

        _gtid.Append(text.Trim());
        var end = _gtid.ToString().IndexOf("';", StringComparison.Ordinal);
        if (end < 0)
        {
            return;
        }

        _gtidOpen = false;
        var value = _gtid.ToString()[..end].TrimStart('\'');
        _gtid.Clear();
        _gtidPurged = value.StartsWith('+') ? value[1..] : value;
    }

    private static string Unquote(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length >= 2 && trimmed[0] == '\'' && trimmed[^1] == '\'' ? trimmed[1..^1] : trimmed;
    }

    [GeneratedRegex(@"^-- CHANGE (?:REPLICATION SOURCE|MASTER) TO (?:SOURCE|MASTER)_LOG_FILE='(?<file>(?:[^']|'')*)', (?:SOURCE|MASTER)_LOG_POS=(?<pos>\d+);", RegexOptions.CultureInvariant)]
    private static partial Regex BinaryLogPositionPattern();
}
