using System.Text;
using System.Text.RegularExpressions;
using Serilog.Events;
using Serilog.Parsing;

namespace Laganor.Server.Logging;

public static partial class LogRedactor
{
    public const string Mask = "[redacted]";

    private static readonly string[] _sensitiveNameMarkers =
    [
        "password",
        "passwd",
        "pwd",
        "passphrase",
        "secret",
        "token",
        "credential",
        "connectionstring",
        "apikey",
        "privatekey",
        "authorization",
        "cookie",
        "csrf",
    ];

    private static readonly MessageTemplateParser _parser = new();

    public static bool IsSensitiveName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        var compact = name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        if (compact.EndsWith("key", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return _sensitiveNameMarkers.Any(m => compact.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    public static string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return text;
        }

        var result = PrivateKeyBlock().Replace(text, Mask);
        result = UrlCredentials().Replace(result, m => $"{m.Groups["scheme"].Value}{m.Groups["user"].Value}:{Mask}@");
        result = AuthorizationValue().Replace(result, m => $"{m.Groups["scheme"].Value} {Mask}");
        result = KeyValueSecret().Replace(result, m => $"{m.Groups["key"].Value}{m.Groups["keyquote"].Value}{m.Groups["sep"].Value}{m.Groups["quote"].Value}{Mask}");
        result = LaganorToken().Replace(result, Mask);
        return result;
    }

    public static LogEvent Redact(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);

        var properties = logEvent.Properties.Select(p => new LogEventProperty(p.Key, RedactValue(p.Key, p.Value)));
        var templateText = logEvent.MessageTemplate.Text;
        var redactedTemplate = Redact(templateText);
        var template = ReferenceEquals(redactedTemplate, templateText) || redactedTemplate == templateText
            ? logEvent.MessageTemplate
            : _parser.Parse(redactedTemplate);
        return new LogEvent(
            logEvent.Timestamp,
            logEvent.Level,
            Redact(logEvent.Exception),
            template,
            properties,
            logEvent.TraceId ?? default,
            logEvent.SpanId ?? default);
    }

    public static Exception? Redact(Exception? exception)
    {
        if (exception is null or RedactedException)
        {
            return exception;
        }

        var inner = Redact(exception.InnerException);
        return new RedactedException(
            exception.GetType().FullName ?? exception.GetType().Name,
            Redact(exception.Message),
            exception.StackTrace is { } stack ? Redact(stack) : null,
            inner);
    }

    private static LogEventPropertyValue RedactValue(string? name, LogEventPropertyValue value)
    {
        switch (value)
        {
            case ScalarValue { Value: null }:
                return value;
            case ScalarValue scalar when IsSensitiveName(name):
                return new ScalarValue(Mask);
            case ScalarValue { Value: string text }:
                return new ScalarValue(Redact(text));
            case ScalarValue { Value: byte[] } when IsSensitiveName(name):
                return new ScalarValue(Mask);
            case ScalarValue scalar:
                return scalar.Value is IFormattable or bool or char or Guid ? scalar : new ScalarValue(Redact(scalar.Value.ToString() ?? ""));
            case SequenceValue sequence:
                return new SequenceValue(sequence.Elements.Select(e => RedactValue(name, e)));
            case StructureValue structure:
                return new StructureValue(
                    structure.Properties.Select(p => new LogEventProperty(p.Name, RedactValue(p.Name, p.Value))),
                    structure.TypeTag);
            case DictionaryValue dictionary:
                return new DictionaryValue(dictionary.Elements.Select(e => new KeyValuePair<ScalarValue, LogEventPropertyValue>(
                    e.Key,
                    RedactValue(e.Key.Value?.ToString(), e.Value))));
            default:
                return IsSensitiveName(name) ? new ScalarValue(Mask) : value;
        }
    }

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?(-----END [A-Z0-9 ]*PRIVATE KEY-----|$)", RegexOptions.CultureInvariant)]
    private static partial Regex PrivateKeyBlock();

    [GeneratedRegex(@"(?<scheme>[a-zA-Z][a-zA-Z0-9+.-]*:/{2})(?<user>[^:/@\s]+):(?<password>[^@/\s]+)@", RegexOptions.CultureInvariant)]
    private static partial Regex UrlCredentials();

    [GeneratedRegex(@"\b(?<scheme>Bearer|Basic|Digest)\s+[A-Za-z0-9._~+/=-]+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex AuthorizationValue();

    [GeneratedRegex(
        @"(?<key>\b[\w.-]*(password|passwd|pwd|passphrase|secret|token|api[-_ ]?key|access[-_ ]?key|account[-_ ]?key|private[-_ ]?key|credential|connection[-_ ]?string)[\w.-]*)(?<keyquote>[""']?)(?<sep>\s*[=:]\s*)(?<quote>[""']?)(?!line\s)(?<value>[^;,""'\s&}]+)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex KeyValueSecret();

    [GeneratedRegex(@"\blg[ns]_[A-Za-z0-9_-]{8,}", RegexOptions.CultureInvariant)]
    private static partial Regex LaganorToken();
}

public sealed class RedactedException : Exception
{
    private readonly string _typeName;
    private readonly string? _stackTrace;

    public RedactedException()
        : this("System.Exception", "", null, null)
    {
    }

    public RedactedException(string message)
        : this("System.Exception", message, null, null)
    {
    }

    public RedactedException(string message, Exception innerException)
        : this("System.Exception", message, null, innerException)
    {
    }

    public RedactedException(string typeName, string message, string? stackTrace, Exception? innerException)
        : base(message, innerException)
    {
        _typeName = typeName;
        _stackTrace = stackTrace;
    }

    public string OriginalTypeName => _typeName;

    public override string? StackTrace => _stackTrace;

    public override string ToString()
    {
        var builder = new StringBuilder();
        builder.Append(_typeName).Append(": ").Append(Message);
        if (InnerException is not null)
        {
            builder.Append(" ---> ").Append(InnerException).AppendLine().Append("   --- End of inner exception stack trace ---");
        }

        if (_stackTrace is not null)
        {
            builder.AppendLine().Append(_stackTrace);
        }

        return builder.ToString();
    }
}
