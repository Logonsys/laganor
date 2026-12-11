using System.Collections.Concurrent;
using System.Text;
using Laganor.Core.Backup;
using Laganor.Core.Configuration;
using Laganor.Core.History;
using Laganor.Core.Notifications;
using Laganor.Core.Retention;
using Laganor.Core.Secrets;

namespace Laganor.Core.Tests.Fakes;

internal sealed class InMemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, byte[]> _values = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public int Writes { get; private set; }

    public byte[]? GetBytes(string name)
    {
        lock (_gate)
        {
            return _values.TryGetValue(name, out var value) ? [.. value] : null;
        }
    }

    public void SetBytes(string name, byte[] value)
    {
        lock (_gate)
        {
            _values[name] = [.. value];
            Writes++;
        }
    }

    public string? GetString(string name) => GetBytes(name) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;

    public void SetString(string name, string value) => SetBytes(name, Encoding.UTF8.GetBytes(value));

    public bool Exists(string name)
    {
        lock (_gate)
        {
            return _values.ContainsKey(name);
        }
    }

    public void Delete(string name)
    {
        lock (_gate)
        {
            _values.Remove(name);
        }
    }

    public void Update(string name, SecretTransform transform)
    {
        lock (_gate)
        {
            byte[]? current = _values.TryGetValue(name, out var value) ? [.. value] : null;
            var result = transform(current);
            if (ReferenceEquals(result, current))
            {
                return;
            }

            if (result is null)
            {
                _values.Remove(name);
            }
            else
            {
                _values[name] = [.. result];
                Array.Clear(result);
            }

            Writes++;
        }
    }

    public void Move(string sourceName, string targetName)
    {
        if (GetBytes(sourceName) is { } value)
        {
            SetBytes(targetName, value);
            Delete(sourceName);
        }
    }

    public IReadOnlyList<string> Names()
    {
        lock (_gate)
        {
            return [.. _values.Keys];
        }
    }
}

internal sealed class FakeRetentionService : IRetentionService
{
    public int Calls { get; private set; }

    public Exception? Failure { get; set; }

    public Task<RetentionReport> ApplyAsync(ServerProfile server, CancellationToken cancellationToken = default)
    {
        Calls++;
        return Failure is null ? Task.FromResult(RetentionReport.Empty) : Task.FromException<RetentionReport>(Failure);
    }

    public Task<RetentionReport> ApplyToTargetAsync(ServerProfile server, string targetId, CancellationToken cancellationToken = default)
        => ApplyAsync(server, cancellationToken);
}

internal sealed class FakeNotifier : IBackupNotifier
{
    public List<BackupRunReport> Sent { get; } = [];

    public Exception? Failure { get; set; }

    public Task NotifyAsync(BackupRunReport report, CancellationToken cancellationToken = default)
    {
        Sent.Add(report);
        return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
    }
}

internal sealed class InMemoryRunHistory : IRunHistory
{
    private readonly List<BackupRunReport> _reports = [];

    public IReadOnlyList<BackupRunReport> Reports => _reports;

    public Task AppendAsync(BackupRunReport report, CancellationToken cancellationToken = default)
    {
        _reports.Add(report);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BackupRunReport>> GetRecentAsync(int max = 200, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<BackupRunReport>>([.. _reports.AsEnumerable().Reverse().Take(max)]);
}
