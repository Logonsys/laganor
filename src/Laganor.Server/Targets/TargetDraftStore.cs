using System.Security.Cryptography;
using Laganor.Core.Secrets;
using Laganor.Core.Storage;
using Laganor.Server.Drafts;

namespace Laganor.Server.Targets;

public sealed class TargetDraft : Draft
{
    public const string SecretPrefix = "target-draft-";

    private readonly HashSet<string> _secrets = new(StringComparer.Ordinal);

    public TargetDraft(string id, string ownerId, DateTimeOffset now)
        : base(id, ownerId, now)
    {
    }

    public StorageTarget Target { get; set; } = new();

    public string? RequestedId { get; set; }

    public string? AuthorizationFailure { get; set; }

    public DraftChecks? Checks { get; set; }

    public StorageTarget? Original { get; set; }

    public long OriginalVersion { get; set; }

    public IReadOnlyCollection<string> SecretsSet => _secrets;

    public override IEnumerable<string> SecretNames => _secrets.Select(SecretName);

    public string SecretName(string key) => $"{SecretPrefix}{Id}-{key}";

    internal void MarkSecret(string key, bool set)
    {
        if (set)
        {
            _secrets.Add(key);
        }
        else
        {
            _secrets.Remove(key);
        }
    }
}

public sealed class TargetDraftStore : DraftStore<TargetDraft>
{
    public TargetDraftStore(ISecretStore secrets, TimeProvider time)
        : base(secrets, time)
    {
    }

    protected override string SecretPrefix => TargetDraft.SecretPrefix;

    public void SetSecret(TargetDraft draft, string key, string? value)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (value is null)
        {
            return;
        }

        if (value.Length == 0)
        {
            Secrets.Delete(draft.SecretName(key));
            draft.MarkSecret(key, set: false);
            return;
        }

        Secrets.SetString(draft.SecretName(key), value);
        draft.MarkSecret(key, set: true);
    }

    public void ForgetSecretsExcept(TargetDraft draft, IReadOnlyCollection<string> allowed)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(allowed);
        foreach (var key in draft.SecretsSet.Where(k => !allowed.Contains(k, StringComparer.Ordinal)).ToList())
        {
            Secrets.Delete(draft.SecretName(key));
            draft.MarkSecret(key, set: false);
        }
    }

    public IReadOnlyList<string> MoveSecrets(TargetDraft draft, string targetId)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var moved = new List<string>();
        foreach (var key in draft.SecretsSet.OrderBy(k => k, StringComparer.Ordinal).ToList())
        {
            if (!Secrets.Exists(draft.SecretName(key)))
            {
                continue;
            }

            Secrets.Move(draft.SecretName(key), StorageSecretNames.For(targetId, key));
            draft.MarkSecret(key, set: false);
            moved.Add(key);
        }

        return moved;
    }

    public IStorageSecretSource SourceFor(TargetDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return new DraftSecretSource(Secrets, draft);
    }

    protected override TargetDraft NewDraft(string id, string ownerId, DateTimeOffset now) => new(id, ownerId, now);

    private sealed class DraftSecretSource(ISecretStore store, TargetDraft draft) : IStorageSecretSource
    {
        public byte[]? GetBytes(string name) => draft.SecretsSet.Contains(name) ? store.GetBytes(draft.SecretName(name)) : Stored(name) is { } stored ? store.GetBytes(stored) : null;

        public string? GetString(string name) => draft.SecretsSet.Contains(name) ? store.GetString(draft.SecretName(name)) : Stored(name) is { } stored ? store.GetString(stored) : null;

        private string? Stored(string name) => draft.Original is { } original && StorageSecretNames.IsValidSecretKey(name) ? StorageSecretNames.For(original.Id, name) : null;
    }
}
