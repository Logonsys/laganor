using Laganor.Core.Backup;
using Laganor.Server.Api;

namespace Laganor.Server.Operations;

public sealed class BackupProgressTracker
{
    public static readonly TimeSpan MinimumInterval = TimeSpan.FromSeconds(1);

    private const double BackingUpShare = 0.6;
    private const double UploadStart = 0.65;
    private const double RunShare = 95;

    private readonly TimeProvider _time;
    private readonly Dictionary<string, int> _targets = new(StringComparer.Ordinal);
    private BackupProgressDto? _last;
    private long _lastTimestamp;
    private int _runPercent;
    private int _index;
    private int _total;
    private double _unitFraction;

    public BackupProgressTracker(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    public int RunPercent => _runPercent;

    public BackupProgressDto? Next(BackupProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        if (progress.Phase == BackupPhase.Queued)
        {
            _total = Math.Max(_total, progress.Total);
            return null;
        }

        if (progress.Index > 0 && progress.Index != _index)
        {
            _index = progress.Index;
            _targets.Clear();
            _unitFraction = 0;
        }

        _total = Math.Max(_total, progress.Total);
        var firstOfTarget = false;
        if (progress.TargetId is { } target && progress.Percent is { } copyPercent)
        {
            firstOfTarget = !_targets.ContainsKey(target);
            _targets[target] = Math.Clamp(copyPercent, 0, 100);
        }

        _runPercent = Math.Max(_runPercent, Estimate(progress));
        var dto = new BackupProgressDto(
            progress.Phase,
            progress.Database.Length == 0 ? null : progress.Database,
            progress.Index,
            progress.Total,
            progress.SizeBytes,
            progress.TransferredBytes,
            progress.Percent,
            progress.Code,
            progress.TargetId,
            _runPercent)
        {
            JobId = progress.JobId,
            JobName = progress.JobName,
            Kind = progress.Kind,
            Attempt = progress.Attempt,
            Detail = progress.Code is BackupProgressCode.ChainBroken or BackupProgressCode.Retrying or BackupProgressCode.StopAfterReached ? progress.Detail : null,
        };
        if (!firstOfTarget && !ShouldEmit(dto))
        {
            return null;
        }

        _last = dto;
        _lastTimestamp = _time.GetTimestamp();
        return dto;
    }

    private int Estimate(BackupProgress progress)
    {
        switch (progress.Phase)
        {
            case BackupPhase.Discovering:
                return 0;
            case BackupPhase.Retention:
                return 96;
            case BackupPhase.Finished:
                return 100;
        }

        if (_total <= 0 || _index <= 0)
        {
            return _runPercent;
        }

        var fraction = progress.Phase switch
        {
            BackupPhase.BackingUp => BackingUpShare * (progress.Percent is { } percent ? Math.Clamp(percent, 0, 100) / 100.0 : 0),
            BackupPhase.Verifying => BackingUpShare,
            BackupPhase.Hashing => 0.62,
            BackupPhase.Encrypting => UploadStart,
            BackupPhase.Uploading => UploadStart + ((1 - UploadStart) * (_targets.Count == 0 ? 0 : _targets.Values.Average() / 100.0)),
            BackupPhase.Done or BackupPhase.Failed => 1,
            _ => _unitFraction,
        };
        _unitFraction = Math.Max(_unitFraction, fraction);
        return (int)Math.Floor(((_index - 1) + _unitFraction) / _total * RunShare);
    }

    private bool ShouldEmit(BackupProgressDto next)
    {
        if (_last is not { } last)
        {
            return true;
        }

        if (next.Code != BackupProgressCode.None
            || next.Phase != last.Phase
            || !string.Equals(next.Unit, last.Unit, StringComparison.Ordinal)
            || next.RunPercent != last.RunPercent)
        {
            return true;
        }

        return _time.GetElapsedTime(_lastTimestamp) >= MinimumInterval;
    }
}
