using System.Globalization;
using Laganor.Core;
using Laganor.Core.Notifications;

namespace Laganor.Notifications;

public sealed class NotificationRenderer
{
    public const int MaxUnitLines = 40;
    private static readonly string[] _sizeUnits = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];

    private readonly IFailureTextSource? _failures;
    private readonly string _serverName;

    public NotificationRenderer(IFailureTextSource? failures = null, string? serverName = null)
    {
        _failures = failures;
        _serverName = string.IsNullOrWhiteSpace(serverName) ? Environment.MachineName : serverName;
    }

    public NotificationMessage Render(NotificationEvent notification, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentNullException.ThrowIfNull(culture);
        var subject = NotificationText.Get("subject." + notification.Kind, culture, SubjectOf(notification));
        var lines = new List<NotificationLine> { new(NotificationText.Get("label.server", culture), _serverName) };
        Add(lines, "label.source", notification.SourceName, culture);
        Add(lines, "label.database", notification.Database, culture);
        Add(lines, "label.restoredTo", DestinationText(notification), culture);
        Add(lines, "label.job", notification.JobName, culture);
        Add(lines, "label.scheduled", TimeText(notification.ScheduledUtc), culture);
        Add(lines, "label.started", notification.StartedUtc?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture), culture);
        Add(lines, "label.duration", notification.Duration is { } duration ? DurationText(duration) : null, culture);
        Add(lines, "label.trigger", TriggerText(notification, culture), culture);
        Add(lines, "label.size", notification.SizeBytes is > 0 ? SizeText(notification.SizeBytes.Value, culture) : null, culture);
        if (notification.Kind == NotificationEventKinds.BackupOverdue)
        {
            Add(lines, "label.lastSuccess", TimeText(notification.LastSuccessUtc) ?? NotificationText.Get("value.never", culture), culture);
            Add(lines, "label.threshold", notification.Threshold is { } threshold ? DurationText(threshold) : null, culture);
        }

        Add(lines, "label.reason", ReasonText(notification.FailureCode, notification.EngineId, culture), culture);

        var units = notification.Units
            .OrderBy(u => u.Outcome is NotificationOutcomes.Succeeded or NotificationOutcomes.Skipped)
            .Take(MaxUnitLines)
            .Select(u => new NotificationUnitLine(u.Name, u.Outcome, UnitText(u, notification.EngineId, culture)))
            .ToList();
        if (notification.Units.Count > MaxUnitLines)
        {
            var more = notification.Units.Count - MaxUnitLines;
            units.Add(new NotificationUnitLine(NotificationText.Plural("units.more", more, culture, more), NotificationOutcomes.Succeeded, ""));
        }

        return new NotificationMessage(notification, subject, SummaryOf(notification, culture))
        {
            ServerName = _serverName,
            Culture = culture,
            Lines = lines,
            Units = units,
            UnitsHeading = units.Count > 0 ? NotificationText.Get("units.heading", culture) : null,
            Footer = NotificationText.Get("footer", culture, ProductInfo.Version, _serverName),
        };
    }

    public static string SizeText(long bytes, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        double value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < _sizeUnits.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        var digits = unit == 0 || value >= 100 ? 0 : value >= 10 ? 1 : 2;
        return value.ToString("N" + digits.ToString(CultureInfo.InvariantCulture), culture) + "\u00a0" + _sizeUnits[unit];
    }

    public static string DurationText(TimeSpan duration)
    {
        var total = duration < TimeSpan.Zero ? TimeSpan.Zero : duration;
        return string.Create(CultureInfo.InvariantCulture, $"{(int)total.TotalHours:00}:{total.Minutes:00}:{total.Seconds:00}");
    }

    private static string? TimeText(DateTimeOffset? value)
        => value?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private string SubjectOf(NotificationEvent notification) => notification.Kind switch
    {
        NotificationEventKinds.Test => _serverName,
        NotificationEventKinds.BackupMissed or NotificationEventKinds.BackupOverdue when notification.JobName is not null
            => notification.JobName + ", " + (notification.SourceName ?? notification.SourceId),
        NotificationEventKinds.RestoreSucceeded or NotificationEventKinds.RestorePartial or NotificationEventKinds.RestoreFailed
            => notification.Database is null ? notification.SourceName ?? "" : notification.Database + ", " + notification.SourceName,
        _ => notification.SourceName ?? notification.SourceId ?? "",
    };

    private static string SummaryOf(NotificationEvent notification, CultureInfo culture)
    {
        var total = notification.Units.Count;
        var skipped = notification.Units.Count(u => u.Outcome == NotificationOutcomes.Skipped);
        var stored = notification.Units.Count(u => u.Outcome == NotificationOutcomes.Succeeded);
        var notStored = total - stored - skipped;
        return notification.Kind switch
        {
            NotificationEventKinds.BackupSucceeded when total > 0 && stored == 0 => NotificationText.Get("summary.backup.skipped", culture),
            NotificationEventKinds.BackupSucceeded when skipped > 0 => NotificationText.Get("summary.backup.succeeded.skipped", culture, stored, skipped),
            NotificationEventKinds.BackupSucceeded => NotificationText.Plural("summary.backup.succeeded", total, culture, total),
            NotificationEventKinds.BackupPartial when notStored == 0 => NotificationText.Get("summary.backup.retention", culture),
            NotificationEventKinds.BackupPartial => NotificationText.Get("summary.backup.partial", culture, notStored, total),
            NotificationEventKinds.BackupFailed when total == 0 => NotificationText.Get("summary.backup.failed.run", culture),
            NotificationEventKinds.BackupFailed => NotificationText.Get("summary.backup.failed", culture),
            _ => NotificationText.Get("summary." + notification.Kind, culture),
        };
    }

    private static string? DestinationText(NotificationEvent notification)
    {
        if (notification.DestinationDatabase is null)
        {
            return null;
        }

        return notification.DestinationSource is null
            ? notification.DestinationDatabase
            : notification.DestinationDatabase + " (" + notification.DestinationSource + ")";
    }

    private static string? TriggerText(NotificationEvent notification, CultureInfo culture)
    {
        if (notification.Trigger is null)
        {
            return notification.StartedBy;
        }

        return notification.Trigger == "manual" && !string.IsNullOrWhiteSpace(notification.StartedBy)
            ? notification.StartedBy
            : NotificationText.Find("trigger." + notification.Trigger, culture) ?? notification.Trigger;
    }

    private string? ReasonText(string? code, string? engineId, CultureInfo culture)
    {
        if (code is null)
        {
            return null;
        }

        var text = _failures?.Describe(code, engineId, culture);
        return text is null ? code : NotificationText.Get("reason.withCode", culture, text, code);
    }

    private string UnitText(NotificationUnit unit, string? engineId, CultureInfo culture)
    {
        var parts = new List<string>();
        if (unit.BackupKind is not null)
        {
            parts.Add(NotificationText.Find("kind." + unit.BackupKind, culture) ?? unit.BackupKind);
        }

        parts.Add(NotificationText.Find("unit." + unit.Outcome, culture) ?? unit.Outcome);
        if (unit.SizeBytes is > 0)
        {
            parts.Add(SizeText(unit.SizeBytes.Value, culture));
        }

        var text = string.Join(", ", parts);
        return ReasonText(unit.FailureCode, engineId, culture) is { } reason ? text + ": " + reason : text;
    }

    private static void Add(List<NotificationLine> lines, string label, string? value, CultureInfo culture)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            lines.Add(new NotificationLine(NotificationText.Get(label, culture), value));
        }
    }
}
