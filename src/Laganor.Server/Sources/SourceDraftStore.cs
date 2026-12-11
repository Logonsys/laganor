using System.Security.Cryptography;
using Laganor.Core.Configuration;
using Laganor.Core.Engines;
using Laganor.Core.Preflight;
using Laganor.Core.Secrets;
using Laganor.Server.Drafts;

namespace Laganor.Server.Sources;

public sealed record DraftPreflight(long Revision, DateTimeOffset RunUtc, PreflightReport Report, string? NetworkAccount);

public sealed class SourceDraft : Draft
{
    public const string SecretPrefix = "source-draft-";

    public SourceDraft(string id, string ownerId, DateTimeOffset now)
        : base(id, ownerId, now)
    {
    }

    public ServerProfile Profile { get; set; } = new();

    public string? RequestedId { get; set; }

    public ConnectionChoices Choices { get; set; } = new();

    public bool PasswordSet { get; set; }

    public DraftPreflight? Preflight { get; set; }

    public ServerProfile? Original { get; set; }

    public long OriginalVersion { get; set; }

    public string? StoredPasswordSecretName { get; set; }

    public bool EditsExisting => Original is not null;

    public string SecretName => SecretPrefix + Id;

    public override IEnumerable<string> SecretNames => [SecretName];
}

public sealed class SourceDraftStore : DraftStore<SourceDraft>
{
    public SourceDraftStore(ISecretStore secrets, TimeProvider time)
        : base(secrets, time)
    {
    }

    protected override string SecretPrefix => SourceDraft.SecretPrefix;

    public void SetPassword(SourceDraft draft, string? password)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (password is null)
        {
            return;
        }

        if (password.Length == 0)
        {
            Secrets.Delete(draft.SecretName);
            draft.PasswordSet = false;
            return;
        }

        Secrets.SetString(draft.SecretName, password);
        draft.PasswordSet = true;
    }

    public void MovePassword(SourceDraft draft, string targetSecretName)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (!draft.PasswordSet)
        {
            return;
        }

        if (!Secrets.Exists(draft.SecretName))
        {
            return;
        }

        Secrets.Move(draft.SecretName, targetSecretName);
        draft.PasswordSet = false;
    }

    protected override SourceDraft NewDraft(string id, string ownerId, DateTimeOffset now) => new(id, ownerId, now);
}
