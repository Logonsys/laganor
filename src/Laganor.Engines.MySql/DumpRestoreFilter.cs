using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace Laganor.Engines.MySql;

public sealed record RestoreFilterOptions(bool StripDefiners, bool DisableEvents, string? OriginalSchema = null);

public sealed partial class DumpRestoreFilter
{
    public const int MaxRewrittenLine = 1024 * 1024;
    public const int BufferSize = 256 * 1024;

    private static readonly byte[] _insert = "INSERT "u8.ToArray();
    private static readonly byte[][] _droppedPrefixes =
    [
        "SET @@SESSION.SQL_LOG_BIN"u8.ToArray(),
        "SET @MYSQLDUMP_TEMP_LOG_BIN"u8.ToArray(),
        "SET @@GLOBAL.GTID_PURGED"u8.ToArray(),
    ];

    private readonly RestoreFilterOptions _options;
    private readonly Regex? _schemaReference;
    private readonly byte[] _schemaMarker = [];
    private readonly List<byte> _line = [];
    private bool _passThrough;
    private bool _droppingStatement;

    public DumpRestoreFilter(RestoreFilterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        if (!string.IsNullOrEmpty(options.OriginalSchema))
        {
            var quoted = "`" + options.OriginalSchema.Replace("`", "``", StringComparison.Ordinal) + "`";
            var plain = PlainIdentifier().IsMatch(options.OriginalSchema) ? "|" + Regex.Escape(options.OriginalSchema) : "";
            _schemaReference = new Regex(
                @"(?<![\w$`.])(?:" + Regex.Escape(quoted) + plain + @")\.(?=[`\w$])",
                RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(5));
            _schemaMarker = Encoding.UTF8.GetBytes(options.OriginalSchema);
        }
    }

    public int DefinersRemoved { get; private set; }

    public int EventsDisabled { get; private set; }

    public int StatementsDropped { get; private set; }

    public int SchemaReferencesRewritten { get; private set; }

    public async Task CopyAsync(Stream source, Stream destination, IProgress<long>? bytesRead, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        var output = new MemoryStream();
        long total = 0;
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(0, BufferSize), cancellationToken).ConfigureAwait(false)) > 0)
            {
                output.SetLength(0);
                Process(buffer.AsSpan(0, read), output);
                await destination.WriteAsync(output.GetBuffer().AsMemory(0, (int)output.Length), cancellationToken).ConfigureAwait(false);
                total += read;
                bytesRead?.Report(total);
            }

            output.SetLength(0);
            Flush(output);
            await destination.WriteAsync(output.GetBuffer().AsMemory(0, (int)output.Length), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public string Transform(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var output = new MemoryStream();
        Process(Encoding.UTF8.GetBytes(text), output);
        Flush(output);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    internal void Process(ReadOnlySpan<byte> data, Stream output)
    {
        while (!data.IsEmpty)
        {
            var newline = data.IndexOf((byte)'\n');
            var segment = newline < 0 ? data : data[..(newline + 1)];
            if (_passThrough)
            {
                output.Write(segment);
            }
            else if (_line.Count + segment.Length > MaxRewrittenLine)
            {
                output.Write([.. _line]);
                output.Write(segment);
                _line.Clear();
                _passThrough = true;
            }
            else
            {
                _line.AddRange(segment);
            }

            if (newline < 0)
            {
                return;
            }

            if (!_passThrough)
            {
                EmitLine(output);
            }

            _passThrough = false;
            data = data[(newline + 1)..];
        }
    }

    internal void Flush(Stream output)
    {
        if (_line.Count > 0)
        {
            EmitLine(output);
        }

        _passThrough = false;
    }

    private void EmitLine(Stream output)
    {
        var line = _line.ToArray();
        _line.Clear();
        output.Write(RewriteLine(line));
    }

    private byte[] RewriteLine(byte[] line)
    {
        var span = line.AsSpan();
        if (_droppingStatement)
        {
            _droppingStatement = !EndsStatement(span);
            return NewlineOf(span);
        }

        if (span.StartsWith(_insert))
        {
            return line;
        }

        foreach (var prefix in _droppedPrefixes)
        {
            if (span.StartsWith(prefix))
            {
                StatementsDropped++;
                _droppingStatement = !EndsStatement(span);
                return NewlineOf(span);
            }
        }

        var hasDefiner = _options.StripDefiners && span.IndexOf("DEFINER"u8) >= 0;
        var hasEvent = _options.DisableEvents && span.IndexOf(" EVENT "u8) >= 0 && span.IndexOf("ON SCHEDULE"u8) >= 0;
        var hasReference = _schemaReference is not null && span.IndexOf(_schemaMarker) >= 0;
        if (!hasDefiner && !hasEvent && !hasReference)
        {
            return line;
        }

        var text = Encoding.UTF8.GetString(line);
        if (hasDefiner)
        {
            var before = text;
            text = DefinerClause().Replace(text, "");
            if (!string.Equals(before, text, StringComparison.Ordinal))
            {
                DefinersRemoved++;
            }
        }

        if (hasEvent)
        {
            var before = text;
            text = EventStatus().Replace(text, "${prefix}DISABLE");
            if (!string.Equals(before, text, StringComparison.Ordinal))
            {
                EventsDisabled++;
            }
        }

        if (hasReference)
        {
            var before = text;
            text = _schemaReference!.Replace(text, "");
            if (!string.Equals(before, text, StringComparison.Ordinal))
            {
                SchemaReferencesRewritten++;
            }
        }

        return Encoding.UTF8.GetBytes(text);
    }

    private static bool EndsStatement(ReadOnlySpan<byte> line) => line.TrimEnd("\r\n "u8).EndsWith(";"u8);

    private static byte[] NewlineOf(ReadOnlySpan<byte> line)
        => line.EndsWith("\r\n"u8) ? "\r\n"u8.ToArray() : line.EndsWith("\n"u8) ? "\n"u8.ToArray() : [];

    [GeneratedRegex(@"DEFINER\s*=\s*(?:CURRENT_USER(?:\(\))?|(?:`(?:[^`]|``)*`|'(?:[^'\\]|\\.|'')*'|[\w$.\-]+)(?:\s*@\s*(?:`(?:[^`]|``)*`|'(?:[^'\\]|\\.|'')*'|[\w$.%:\-]+))?)", RegexOptions.CultureInvariant)]
    private static partial Regex DefinerClause();

    [GeneratedRegex(@"^[A-Za-z0-9_$]+$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainIdentifier();

    [GeneratedRegex(@"(?<prefix>ON COMPLETION (?:NOT )?PRESERVE )(?:ENABLE|DISABLE ON SLAVE|DISABLE ON REPLICA)\b", RegexOptions.CultureInvariant)]
    private static partial Regex EventStatus();
}
