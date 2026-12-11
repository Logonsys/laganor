using System.Diagnostics;
using System.Runtime.Versioning;
using Laganor.Core.Platform;
using Laganor.Platform.Windows;
using Xunit;

namespace Laganor.Platform.Tests;

[SupportedOSPlatform("windows")]
public sealed class WindowsEventLogTests
{
    [Fact]
    public void AnEntryWrittenToTheWindowsEventLogCanBeReadBackWithItsSeverityAndEventId()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The Windows Event Log exists only on Windows.");
        var log = new WindowsEventLog();
        Assert.SkipUnless(log.IsAvailable, "The event source Laganor is not registered and this account may not register it; an administrator or the installer registers it once.");
        var marker = "laganor-test-" + Guid.NewGuid().ToString("N");

        log.Write(SystemEventSeverity.Warning, 7401, "Event log test " + marker + " " + new string('x', WindowsEventLog.MaxMessageLength));

        using var application = new EventLog(WindowsEventLog.LogName);
        EventLogEntry? found = null;
        for (var index = application.Entries.Count - 1; index >= 0 && index >= application.Entries.Count - 200 && found is null; index--)
        {
            var entry = application.Entries[index];
            if (entry.Source == WindowsEventLog.SourceName && entry.Message.Contains(marker, StringComparison.Ordinal))
            {
                found = entry;
            }
        }

        Assert.NotNull(found);
        Assert.Equal((EventLogEntryType.Warning, 7401L), (found.EntryType, found.InstanceId));
        Assert.True(found.Message.Length <= WindowsEventLog.MaxMessageLength);
    }

    [Fact]
    public void OtherSystemsHaveNoSystemEventLog()
    {
        var log = new NoSystemEventLog();

        log.Write(SystemEventSeverity.Error, 1, "ignored");

        Assert.False(log.IsAvailable);
    }
}
