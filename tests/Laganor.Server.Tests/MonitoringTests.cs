using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Laganor.Core.Platform;
using Laganor.Platform.Hosting;
using Laganor.Server.Hosting;
using Laganor.Server.Logging;
using Laganor.Server.Monitoring;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Serilog.Events;
using Serilog.Parsing;
using Xunit;

namespace Laganor.Server.Tests;

public sealed partial class MonitoringTests
{
    private const string Secret = "Sup3r-S3cret-Passw0rd";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LogEvent Event(LogEventLevel level, string message, Exception? exception = null, int? eventId = null, string? context = "Laganor.Tests")
    {
        var properties = new List<LogEventProperty>();
        if (context is not null)
        {
            properties.Add(new LogEventProperty("SourceContext", new ScalarValue(context)));
        }

        if (eventId is { } id)
        {
            properties.Add(new LogEventProperty("EventId", new StructureValue([new LogEventProperty("Id", new ScalarValue(id))])));
        }

        return new LogEvent(new DateTimeOffset(2026, 12, 4, 2, 15, 30, 250, TimeSpan.FromHours(3)), level, exception, new MessageTemplateParser().Parse(message), properties);
    }

    private static LoggingSettings Load(params (string Key, string Value)[] values)
        => LoggingSettings.Load(new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build());

    [Fact]
    public void TheMetricTextFollowsThePrometheusExpositionFormat()
    {
        var text = PrometheusText.Write(
        [
            new MetricFamily("laganor_sources", "Sources by \\ state\nand more.").Add(2, ("state", "enabled")).Add(0, ("state", "paused")),
            new MetricFamily("laganor_empty", "Never written."),
            new MetricFamily("laganor_runs", "Runs.", MetricType.Counter).Add(1.5, ("source", "a\"b\\c\nd"), ("job", "full")),
            new MetricFamily("laganor_plain", "No labels.").Add(1764814530.25),
        ]);

        Assert.Equal(
            "# HELP laganor_sources Sources by \\\\ state\\nand more.\n# TYPE laganor_sources gauge\nlaganor_sources{state=\"enabled\"} 2\nlaganor_sources{state=\"paused\"} 0\n"
            + "# HELP laganor_runs Runs.\n# TYPE laganor_runs counter\nlaganor_runs{source=\"a\\\"b\\\\c\\nd\",job=\"full\"} 1.5\n"
            + "# HELP laganor_plain No labels.\n# TYPE laganor_plain gauge\nlaganor_plain 1764814530.25\n",
            text);
        Assert.Equal(("NaN", "+Inf", "-Inf"), (PrometheusText.Number(double.NaN), PrometheusText.Number(double.PositiveInfinity), PrometheusText.Number(double.NegativeInfinity)));
    }

    [Fact]
    public void ASyslogMessageFollowsRfc5424WithUtcTimePriorityAndOneLine()
    {
        var failure = new InvalidOperationException("first line\nsecond line");
        var text = Encoding.UTF8.GetString(SyslogMessage.Format(Event(LogEventLevel.Error, "Backup of {Source} failed\nbadly", failure, 7401), 3, "backup 01.example", 4242));

        Assert.StartsWith("<27>1 2026-12-03T23:15:30.250Z backup01.example laganord 4242 7401 - Laganor.Tests: Backup of {Source} failed badly | System.InvalidOperationException: first line | second line", text, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', text);
        Assert.StartsWith("<134>1 ", Encoding.UTF8.GetString(SyslogMessage.Format(Event(LogEventLevel.Information, "x", context: null), 16, "", 1)), StringComparison.Ordinal);
        Assert.Contains(" - laganord 1 - - x", Encoding.UTF8.GetString(SyslogMessage.Format(Event(LogEventLevel.Information, "x", context: null), 16, "", 1)), StringComparison.Ordinal);
        Assert.Equal((2, 3, 4, 6, 7, 7), (SyslogMessage.Severity(LogEventLevel.Fatal), SyslogMessage.Severity(LogEventLevel.Error), SyslogMessage.Severity(LogEventLevel.Warning), SyslogMessage.Severity(LogEventLevel.Information), SyslogMessage.Severity(LogEventLevel.Debug), SyslogMessage.Severity(LogEventLevel.Verbose)));
        Assert.Equal((3, 16, 23, null), (SyslogMessage.FacilityOf("daemon"), SyslogMessage.FacilityOf("LOCAL0"), SyslogMessage.FacilityOf("local7"), SyslogMessage.FacilityOf("printer")));
    }

    [Fact]
    public void ALongSyslogMessageIsCutAtACharacterBoundaryAndTcpFramesCarryTheirLength()
    {
        var bytes = Encoding.UTF8.GetBytes("ab\u00e7\u011f");

        Assert.Equal("ab\u00e7", Encoding.UTF8.GetString(SyslogMessage.Truncate(bytes, 5)));
        Assert.Equal("ab\u00e7", Encoding.UTF8.GetString(SyslogMessage.Truncate(bytes, 4)));
        Assert.Equal("ab", Encoding.UTF8.GetString(SyslogMessage.Truncate(bytes, 3)));
        Assert.Same(bytes, SyslogMessage.Truncate(bytes, 6));
        Assert.True(SyslogMessage.Format(Event(LogEventLevel.Warning, new string('x', 20000)), 3, "h", 1).Length <= SyslogMessage.MaxBytes);
        Assert.Equal("6 ab\u00e7\u011f", Encoding.UTF8.GetString(SyslogMessage.Frame(bytes)));
    }

    [Fact]
    public void TheLogTargetSettingsAreReadAndRefusedWithTheirKey()
    {
        var defaults = Load();
        Assert.Equal((null, LogEventLevel.Warning, null, 514, SyslogProtocol.Udp, 3, LogEventLevel.Information), (defaults.EventLogEnabled, defaults.EventLogLevel, defaults.SyslogHost, defaults.SyslogPort, defaults.SyslogProtocol, defaults.SyslogFacility, defaults.SyslogLevel));

        var set = Load(
            ("Logging:EventLog:Enabled", "true"),
            ("Logging:EventLog:Level", "error"),
            ("Logging:Syslog:Host", " logs.example "),
            ("Logging:Syslog:Port", "6514"),
            ("Logging:Syslog:Protocol", "TCP"),
            ("Logging:Syslog:Facility", "local3"),
            ("Logging:Syslog:Level", "Warning"));
        Assert.Equal((true, LogEventLevel.Error, "logs.example", 6514, SyslogProtocol.Tcp, 19, LogEventLevel.Warning), (set.EventLogEnabled, set.EventLogLevel, set.SyslogHost, set.SyslogPort, set.SyslogProtocol, set.SyslogFacility, set.SyslogLevel));

        foreach (var (key, value) in new[]
                 {
                     ("Logging:EventLog:Enabled", "yes"), ("Logging:EventLog:Level", "loud"), ("Logging:Syslog:Host", "not a host"),
                     ("Logging:Syslog:Port", "0"), ("Logging:Syslog:Protocol", "tls"), ("Logging:Syslog:Facility", "printer"), ("Logging:Syslog:Level", "7"),
                 })
        {
            var error = Assert.Throws<StartupException>(() => Load((key, value)));
            Assert.Equal(ServerErrors.BootstrapValueInvalid, error.Code);
            Assert.Contains(key, error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheSyslogTargetSendsRedactedEventsFromItsLevelUpOverUdp()
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;
        var pipeline = new LogPipeline(
            new LoggingSettings { ConsoleFormat = ConsoleLogFormat.Off, FileEnabled = false, SyslogHost = "127.0.0.1", SyslogPort = port, SyslogLevel = LogEventLevel.Warning },
            HostRunMode.Console);
        using (var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(pipeline.CreateProvider())))
        {
            var logger = factory.CreateLogger("Laganor.Tests.Syslog");
            LogQuiet(logger);
            LogLoud(logger, Secret);
        }

        var datagram = Encoding.UTF8.GetString((await receiver.ReceiveAsync(Ct)).Buffer);
        pipeline.Dispose();

        Assert.Matches(@"^<28>1 \d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z \S+ laganord \d+ 9002 - Laganor\.Tests\.Syslog: The password is ", datagram);
        Assert.DoesNotContain(Secret, datagram, StringComparison.Ordinal);
        Assert.Contains(LogRedactor.Mask, datagram, StringComparison.Ordinal);
        Assert.Equal(0, receiver.Available);
    }

    [Fact]
    public async Task TheSyslogTargetFramesMessagesOverTcpAndReportsAReceiverThatIsDownWithoutBlocking()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using (var sink = new SyslogSink("127.0.0.1", port, SyslogProtocol.Tcp, 16, LogEventLevel.Information, "backup-01"))
        {
            sink.Emit(Event(LogEventLevel.Information, "first"));
            sink.Emit(Event(LogEventLevel.Debug, "below the level"));
            sink.Emit(Event(LogEventLevel.Error, "second"));
            using var client = await listener.AcceptTcpClientAsync(Ct);
            var stream = client.GetStream();
            var received = new StringBuilder();
            var buffer = new byte[4096];
            while (!received.ToString().Contains("second", StringComparison.Ordinal))
            {
                var read = await stream.ReadAsync(buffer, Ct);
                Assert.True(read > 0, "The connection closed before both messages arrived.");
                received.Append(Encoding.UTF8.GetString(buffer, 0, read));
            }

            var text = received.ToString();
            var first = Regex.Match(text, @"^(\d+) (<134>1 .*? backup-01 laganord \d+ - - Laganor\.Tests: first)");
            Assert.True(first.Success, text);
            Assert.Equal(int.Parse(first.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), Encoding.UTF8.GetByteCount(first.Groups[2].Value));
            Assert.Contains("<131>1 ", text, StringComparison.Ordinal);
            Assert.DoesNotContain("below the level", text, StringComparison.Ordinal);
            Assert.Equal(0, sink.Failures);
        }

        listener.Stop();
        using var down = new SyslogSink("127.0.0.1", port, SyslogProtocol.Tcp, 16, LogEventLevel.Information);
        down.Emit(Event(LogEventLevel.Information, "nobody listens"));
        await LaganorFactory.WaitForAsync(() => Task.FromResult(down.Failures > 0));
    }

    [Fact]
    public void TheSystemEventLogGetsEventsFromItsLevelUpWithSeverityEventIdAndException()
    {
        var log = new FakeEventLog();
        var sink = new EventLogSink(log, LogEventLevel.Warning);

        sink.Emit(Event(LogEventLevel.Information, "started"));
        sink.Emit(Event(LogEventLevel.Warning, "Job {JobId} missed its start", eventId: 417));
        sink.Emit(Event(LogEventLevel.Fatal, "stopped", new IOException("disk full"), context: null));
        log.IsAvailable = false;
        sink.Emit(Event(LogEventLevel.Error, "not written"));

        Assert.Equal(2, log.Entries.Count);
        Assert.Equal((SystemEventSeverity.Warning, 417, "Laganor.Tests: Job {JobId} missed its start"), log.Entries[0]);
        Assert.Equal((SystemEventSeverity.Error, 0), (log.Entries[1].Severity, log.Entries[1].EventId));
        Assert.StartsWith("stopped" + Environment.NewLine + "System.IO.IOException: disk full", log.Entries[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheEventLogIsUsedByDefaultOnlyWhenRunningAsAWindowsService()
    {
        var log = new FakeEventLog();
        using var console = new LogPipeline(new LoggingSettings { ConsoleFormat = ConsoleLogFormat.Off, FileEnabled = false }, HostRunMode.Console, null, log);
        using var service = new LogPipeline(new LoggingSettings { ConsoleFormat = ConsoleLogFormat.Off, FileEnabled = false }, HostRunMode.WindowsService, null, log);
        using var forced = new LogPipeline(new LoggingSettings { ConsoleFormat = ConsoleLogFormat.Off, FileEnabled = false, EventLogEnabled = true }, HostRunMode.Console, null, log);
        using var refused = new LogPipeline(new LoggingSettings { ConsoleFormat = ConsoleLogFormat.Off, FileEnabled = false, EventLogEnabled = false }, HostRunMode.WindowsService, null, log);

        Assert.Equal((false, true, true, false), (console.EventLogActive, service.EventLogActive, forced.EventLogActive, refused.EventLogActive));
        using (var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(service.CreateProvider())))
        {
            LogLoud(factory.CreateLogger("Laganor.Tests.EventLog"), Secret);
        }

        var entry = Assert.Single(log.Entries);
        Assert.Equal((SystemEventSeverity.Warning, 9002), (entry.Severity, entry.EventId));
        Assert.DoesNotContain(Secret, entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheMetricsEndpointReportsSourcesJobsTargetsAndAlarmsInThePrometheusFormat()
    {
        await using var world = await JobWorld.CreateAsync();
        using (var current = await world.Admin.GetAsync("/api/v1/sources/erp/jobs/full"))
        {
            using var updated = await world.Admin.PutAsync("/api/v1/sources/erp/jobs/full", new { alertAfterMinutes = 60 }, current.ETag());
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        }

        using var before = await world.Admin.GetAsync("/metrics");
        var empty = await before.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        Assert.Equal("text/plain; version=0.0.4; charset=utf-8", before.Content.Headers.ContentType?.ToString());
        Assert.Contains("laganor_sources{state=\"enabled\"} 1\n", empty, StringComparison.Ordinal);
        Assert.Contains("laganor_job_enabled{source=\"erp\",job=\"full\",kind=\"full\"} 1\n", empty, StringComparison.Ordinal);
        Assert.Contains("laganor_job_overdue{source=\"erp\",job=\"full\",kind=\"full\"} 0\n", empty, StringComparison.Ordinal);
        Assert.DoesNotContain("laganor_job_last_success_timestamp_seconds", empty, StringComparison.Ordinal);
        Assert.DoesNotContain("laganor_source_last_run_failed", empty, StringComparison.Ordinal);
        Assert.Contains("laganor_heartbeat_state{state=\"disabled\"} 1\n", empty, StringComparison.Ordinal);
        Assert.Matches(@"laganor_build_info\{version=""[^""]+""\} 1\n", empty);
        Assert.Matches(@"laganor_encryption_key_age_seconds \d", empty);

        var finished = await world.RunJobAsync("full");
        Assert.True(finished.GetProperty("state").GetString() == "succeeded", finished.ToString());
        var token = await AuthenticationTests.CreateTokenAsync(world.Admin, "prometheus");
        using var scraper = ApiSession.WithToken(world.Factory.RawClient(), token);
        using var after = await scraper.GetAsync("/metrics");
        var text = await after.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        Assert.Contains("# TYPE laganor_job_last_success_timestamp_seconds gauge\n", text, StringComparison.Ordinal);
        var success = Regex.Match(text, @"laganor_job_last_success_timestamp_seconds\{source=""erp"",job=""full"",kind=""full""\} (\d+(\.\d+)?)\n");
        Assert.True(success.Success, text);
        var now = world.Factory.Time.GetUtcNow().ToUnixTimeSeconds();
        Assert.InRange(double.Parse(success.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), now - 60, now + 1);
        Assert.Contains("laganor_source_last_run_failed{source=\"erp\"} 0\n", text, StringComparison.Ordinal);
        Assert.Matches(@"laganor_job_last_run_duration_seconds\{source=""erp"",job=""full"",kind=""full""\} \d", text);
        Assert.Matches(@"laganor_job_next_run_timestamp_seconds\{source=""erp"",job=""full"",kind=""full""\} \d", text);
        Assert.Matches(@"laganor_storage_target_copies\{target=""vault"",kind=""[a-z-]+"",state=""committed""\} [1-9]", text);
        Assert.Matches(@"laganor_storage_target_stored_bytes\{target=""vault"",kind=""[a-z-]+""\} [1-9]", text);
        Assert.Matches(@"laganor_source_backups\{source=""erp""\} [1-9]", text);
        Assert.All(text.Split('\n', StringSplitOptions.RemoveEmptyEntries), line => Assert.Matches(@"^(# (HELP|TYPE) laganor_[a-z_]+ .+|laganor_[a-z_]+(\{[^}]*\})? -?[0-9.eE+-]+)$", line));

        world.Factory.Time.Advance(TimeSpan.FromHours(2));
        using var later = await scraper.GetAsync("/metrics");
        Assert.Contains("laganor_job_overdue{source=\"erp\",job=\"full\",kind=\"full\"} 1\n", await later.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        using var anonymous = world.Factory.RawClient();
        using var refused = await anonymous.GetAsync(new Uri("/metrics", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    [LoggerMessage(EventId = 9001, Level = LogLevel.Information, Message = "Nothing to see")]
    private static partial void LogQuiet(ILogger logger);

    [LoggerMessage(EventId = 9002, Level = LogLevel.Warning, Message = "The password is {Password}")]
    private static partial void LogLoud(ILogger logger, string password);

    private sealed class FakeEventLog : ISystemEventLog
    {
        public List<(SystemEventSeverity Severity, int EventId, string Message)> Entries { get; } = [];

        public bool IsAvailable { get; set; } = true;

        public void Write(SystemEventSeverity severity, int eventId, string message) => Entries.Add((severity, eventId, message));
    }
}
