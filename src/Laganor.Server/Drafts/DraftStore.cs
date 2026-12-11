using System.Collections.Concurrent;
using System.Security.Cryptography;
using Laganor.Core.Preflight;
using Laganor.Core.Secrets;

namespace Laganor.Server.Drafts;

public sealed record DraftChecks(long Revision, DateTimeOffset RunUtc, PreflightReport Report);

public abstract class Draft
{
    private readonly HashSet<(string Kind, string Finding)> _acknowledged = [];

    protected Draft(string id, string ownerId, DateTimeOffset now)
    {
        Id = id;
        OwnerId = ownerId;
        CreatedUtc = now;
        LastUsedUtc = now;
    }

    public string Id { get; }

    public string OwnerId { get; }

    public DateTimeOffset CreatedUtc { get; }

    public DateTimeOffset LastUsedUtc { get; set; }

    public long Revision { get; set; }

    public SemaphoreSlim Gate { get; } = new(1, 1);

    public IReadOnlyCollection<(string Kind, string Finding)> Acknowledged => _acknowledged;

    public bool IsAcknowledged(string kind, string finding) => _acknowledged.Contains((kind, finding));

    public void Acknowledge(string kind, string finding) => _acknowledged.Add((kind, finding));

    public void ClearAcknowledgements() => _acknowledged.Clear();

    public static bool NeedsAcknowledgement(PreflightCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return check.Status is CheckStatus.Warning or CheckStatus.Skipped;
    }

    public string? EnableBlockedBy(DraftChecks? run, DraftBlockCodes codes)
    {
        ArgumentNullException.ThrowIfNull(codes);
        if (run is null)
        {
            return codes.ChecksNotRun;
        }

        if (run.Revision != Revision)
        {
            return codes.ChecksOutdated;
        }

        if (run.Report.Checks.Any(c => c.Status == CheckStatus.Error))
        {
            return codes.ChecksFailed;
        }

        return run.Report.Checks.Any(c => NeedsAcknowledgement(c) && !IsAcknowledged(c.Kind, c.Finding))
            ? codes.ChecksUnacknowledged
            : null;
    }

    public abstract IEnumerable<string> SecretNames { get; }
}

public sealed record DraftBlockCodes(string ChecksNotRun, string ChecksOutdated, string ChecksFailed, string ChecksUnacknowledged);

public interface IDraftStore
{
    int Count { get; }

    int Sweep();

    int RemoveOrphanedSecrets();

    void Clear();
}

public abstract class DraftStore<TDraft> : IDraftStore
    where TDraft : Draft
{
    public static readonly TimeSpan IdleLifetime = TimeSpan.FromHours(2);
    public const int MaxDraftsPerUser = 10;
    public const int DraftIdLength = 24;

    private readonly ConcurrentDictionary<string, TDraft> _drafts = new(StringComparer.Ordinal);

    protected DraftStore(ISecretStore secrets, TimeProvider time)
    {
        Secrets = secrets;
        Time = time;
    }

    public int Count => _drafts.Count;

    protected ISecretStore Secrets { get; }

    protected TimeProvider Time { get; }

    protected abstract string SecretPrefix { get; }

    public TDraft Create(string ownerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        Sweep();
        foreach (var stale in _drafts.Values.Where(d => d.OwnerId == ownerId).OrderBy(d => d.LastUsedUtc).SkipLast(MaxDraftsPerUser - 1).ToList())
        {
            Remove(stale.Id);
        }

        var draft = NewDraft(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(DraftIdLength / 2)), ownerId, Time.GetUtcNow());
        _drafts[draft.Id] = draft;
        return draft;
    }

    public TDraft? Find(string id, string ownerId)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (!_drafts.TryGetValue(id, out var draft) || draft.OwnerId != ownerId)
        {
            return null;
        }

        var now = Time.GetUtcNow();
        if (now - draft.LastUsedUtc > IdleLifetime)
        {
            Remove(id);
            return null;
        }

        draft.LastUsedUtc = now;
        return draft;
    }

    public DateTimeOffset ExpiresUtc(TDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return draft.LastUsedUtc + IdleLifetime;
    }

    public bool Remove(string id)
    {
        if (!_drafts.TryRemove(id, out var draft))
        {
            return false;
        }

        foreach (var name in draft.SecretNames.ToList())
        {
            Secrets.Delete(name);
        }

        return true;
    }

    public int Sweep()
    {
        var now = Time.GetUtcNow();
        var removed = 0;
        foreach (var draft in _drafts.Values.Where(d => now - d.LastUsedUtc > IdleLifetime).ToList())
        {
            if (Remove(draft.Id))
            {
                removed++;
            }
        }

        return removed;
    }

    public int RemoveOrphanedSecrets()
    {
        var removed = 0;
        foreach (var name in Secrets.Names().Where(n => n.StartsWith(SecretPrefix, StringComparison.Ordinal)).ToList())
        {
            var rest = name[SecretPrefix.Length..];
            var id = rest.Length >= DraftIdLength ? rest[..DraftIdLength] : rest;
            if (!_drafts.ContainsKey(id))
            {
                Secrets.Delete(name);
                removed++;
            }
        }

        return removed;
    }

    public void Clear()
    {
        foreach (var id in _drafts.Keys.ToList())
        {
            Remove(id);
        }
    }

    protected abstract TDraft NewDraft(string id, string ownerId, DateTimeOffset now);
}
