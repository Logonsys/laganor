using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Microsoft.Extensions.Options;

namespace Laganor.Core.Preflight;

public sealed class ServerPreflight : IServerPreflight
{
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly IDatabaseEngineRegistry _engines;

    public ServerPreflight(IOptionsMonitor<LaganorOptions> options, IDatabaseEngineRegistry engines)
    {
        _options = options;
        _engines = engines;
    }

    public async Task<PreflightReport> RunAsync(
        ServerProfile server,
        IProgress<PreflightCheck>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);

        if (!_engines.TryResolve(server.Engine, out var engine))
        {
            var unknown = new PreflightReportBuilder(progress);
            unknown.Add(
                PreflightCheckKinds.Engine,
                CheckStatus.Error,
                PreflightFindings.UnknownEngine,
                new Dictionary<string, string> { [PreflightArguments.Engine] = server.Engine },
                new UnknownEngineException(server.Engine, [.. _engines.Engines.Select(e => e.Id)]).Message);
            return unknown.Build(null);
        }

        var report = await engine.Preflight.RunAsync(server, progress, cancellationToken).ConfigureAwait(false);

        var schedule = new PreflightReportBuilder(progress);
        CheckSchedule(schedule, _options.CurrentValue, server);
        return schedule.Checks.Count == 0 ? report : report with { Checks = [.. report.Checks, .. schedule.Checks] };
    }

    private static void CheckSchedule(PreflightReportBuilder run, LaganorOptions options, ServerProfile server)
    {
        if (!options.Schedule.Enabled || !server.Enabled)
        {
            return;
        }

        var zone = Scheduling.ScheduleHelper.TryResolveTimeZone(options.Schedule.TimeZone, out var resolved) ? resolved : TimeZoneInfo.Utc;
        var now = DateTimeOffset.UnixEpoch.AddYears(56);
        var starts = FullStarts(options, server, zone, now);
        var cron = string.Join(PreflightArguments.Separator, options.JobsFor(server).Where(j => j.Enabled && j.Kind == BackupKind.Full).Select(j => Jobs.JobScheduleText.Canonical(j.Schedule)));
        var overlapping = options.Servers
            .Where(s => s.Enabled
                        && !string.Equals(s.Id, server.Id, StringComparison.OrdinalIgnoreCase)
                        && FullStarts(options, s, zone, now).Overlaps(starts))
            .Select(s => s.DisplayName)
            .ToList();
        if (overlapping.Count > 0)
        {
            run.Add(PreflightCheckKinds.Schedule, CheckStatus.Warning, PreflightFindings.ScheduleOverlapsOtherServers,
                new Dictionary<string, string> { [PreflightArguments.Servers] = string.Join(PreflightArguments.Separator, overlapping) });
        }
        else
        {
            run.Add(PreflightCheckKinds.Schedule, CheckStatus.Ok, PreflightFindings.ScheduleNoOverlap,
                new Dictionary<string, string> { [PreflightArguments.Schedule] = cron });
        }
    }

    private static HashSet<DateTimeOffset> FullStarts(LaganorOptions options, ServerProfile server, TimeZoneInfo zone, DateTimeOffset from)
        => [.. options.JobsFor(server)
            .Where(j => j.Enabled && j.Kind == BackupKind.Full)
            .SelectMany(j => Jobs.JobScheduleEvaluator.Between(j.Schedule, zone, from, from.AddDays(7)))];
}
