using System.Text;
using System.Text.Json.Nodes;
using Laganor.Core;
using Laganor.Core.Catalog;
using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Engines;
using Laganor.Core.Secrets;
using Laganor.Persistence;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Catalog;
using Laganor.Persistence.Keys;
using Laganor.Persistence.Profiles;
using Laganor.Persistence.Restores;
using Laganor.Persistence.Targets;
using Laganor.Server.Identity;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Api;

public sealed record KeyNeededDto(string State, DateTimeOffset? UntilUtc, string? SourceName, string? Database);

public sealed record KeyEscrowStateDto(
    DateTimeOffset? ExportedUtc,
    string? ExportedBy,
    DateTimeOffset? ConfirmedUtc,
    string? ConfirmedBy,
    string Standing,
    DateTimeOffset? ConfirmationDueUtc);

public sealed record KeyDetailDto(
    string Id,
    string State,
    DateTimeOffset CreatedUtc,
    string CreatedHow,
    string? CreatedBy,
    DateTimeOffset? ActivatedUtc,
    DateTimeOffset? RetiredUtc,
    int Artifacts,
    int LiveBackups,
    int Sources,
    int Targets,
    KeyEscrowStateDto Escrow,
    KeyNeededDto Needed,
    bool Deletable,
    string? DeleteBlockedBy);

public sealed record KeyVaultDto(string Protector, string VaultPath, string? KeyFilePath)
{
    public string? ManagedKey { get; init; }

    public int? KeyCacheMinutes { get; init; }

    public bool KeyBesideVault { get; init; }
}

public sealed record KeyRotationDto(bool Enabled, int IntervalMonths, DateTimeOffset? NextUtc);

public sealed record KeyProofDto(DateTimeOffset FinishedUtc, string SourceName, string Database, string TargetDatabase, IReadOnlyList<string> KeyIds);

public sealed record KeySummaryDto(
    IReadOnlyList<KeyDetailDto> Keys,
    int ActiveKeys,
    int RetiredKeys,
    int Backups,
    KeyVaultDto Vault,
    KeyRotationDto Rotation,
    KeyProofDto? LastProof);

public static class KeyAuditActions
{
    public const string Created = "key.created";
    public const string Rotated = "key.rotated";
    public const string Imported = "key.imported";
    public const string EscrowExported = "key.escrow-exported";
    public const string EscrowConfirmed = "key.escrow-confirmed";
    public const string Deleted = "key.deleted";
}

public static class KeyEndpoints
{
    public const string KeyTarget = "encryption-key";
    public const string EscrowContentType = "application/json";
    public const string FormatDocument = "encryption-format.md";
    public const string ReferenceScript = "decrypt_laganor_backup.py";

    private static readonly Dictionary<string, (string Resource, string ContentType)> _references = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
    {
        [FormatDocument] = ("laganor-reference/encryption-format.md", "text/markdown; charset=utf-8"),
        [ReferenceScript] = ("laganor-reference/decrypt_laganor_backup.py", "text/x-python; charset=utf-8"),
    };

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        var keys = api.MapGroup("/keys").RequireAuthorization(Policies.Administer);
        keys.MapGet("/", ListKeysAsync).Returns<IReadOnlyList<KeyDto>>("ListKeys");
        keys.MapGet("/summary", SummaryAsync).Returns<KeySummaryDto>("GetKeySummary");
        keys.MapGet("/reference/{file}", DownloadReference)
            .WithName("DownloadKeyReference")
            .Produces<string>(StatusCodes.Status200OK, "text/plain");
        keys.MapPost("/rotate", RotateAsync)
            .WithMetadata(new AuditWhenDenied(KeyAuditActions.Rotated, KeyTarget))
            .Returns<KeyDto>("RotateKey", StatusCodes.Status201Created);
        keys.MapPost("/{id}/escrow", ExportEscrowAsync)
            .RequireAuthorization(Policies.Session)
            .RequireRateLimiting(RateLimitPolicies.Authentication)
            .WithMetadata(new AuditWhenDenied(KeyAuditActions.EscrowExported, KeyTarget))
            .WithName("ExportKeyEscrow")
            .Produces<string>(StatusCodes.Status200OK, EscrowContentType);
        keys.MapPost("/{id}/escrow/confirm", ConfirmEscrowAsync)
            .RequireRateLimiting(RateLimitPolicies.Authentication)
            .WithMetadata(new AuditWhenDenied(KeyAuditActions.EscrowConfirmed, KeyTarget))
            .Returns<KeyDto>("ConfirmKeyEscrow");
        keys.MapPost("/import", ImportEscrowAsync)
            .RequireRateLimiting(RateLimitPolicies.Authentication)
            .WithMetadata(new AuditWhenDenied(KeyAuditActions.Imported, KeyTarget))
            .Returns<KeyDto>("ImportKeyEscrow", StatusCodes.Status201Created);
        keys.MapDelete("/{id}", DeleteAsync)
            .WithMetadata(new AuditWhenDenied(KeyAuditActions.Deleted, KeyTarget))
            .ReturnsNothing("DeleteKey");
    }

    private static async Task<IReadOnlyList<KeyDto>> KeysAsync(IKeyring keyring, ICatalogReader catalog, IKeyEscrowStore escrows, CancellationToken cancellationToken)
    {
        var keys = keyring.List();
        var counts = await catalog.CountArtifactsByKeyAsync(cancellationToken).ConfigureAwait(false);
        var escrow = (await escrows.ListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(e => e.KeyId, StringComparer.Ordinal);
        return
        [
            .. Ordered(keys).Select(k =>
            {
                var id = k.Id.ToString();
                var status = escrow.GetValueOrDefault(id);
                return new KeyDto(
                    id,
                    StateName(k.State),
                    k.CreatedUtc,
                    counts.GetValueOrDefault(id),
                    new KeyEscrowDto(status?.ExportedUtc, status?.ExportedBy, status?.ConfirmedUtc, status?.ConfirmedBy));
            }),
        ];
    }

    private static IEnumerable<MasterKeyInfo> Ordered(IReadOnlyList<MasterKeyInfo> keys)
        => keys.OrderBy(k => k.State == MasterKeyState.Active ? 0 : 1).ThenByDescending(k => k.CreatedUtc).ThenBy(k => k.Id.ToString(), StringComparer.Ordinal);

    private static string StateName(MasterKeyState state) => state == MasterKeyState.Active ? "active" : "retired";

    private static async Task<IResult> ListKeysAsync(HttpContext context, IKeyring keyring, ICatalogReader catalog, IKeyEscrowStore escrows)
        => TypedResults.Ok(await KeysAsync(keyring, catalog, escrows, context.RequestAborted).ConfigureAwait(false));

    private static async Task<KeyDto> KeyAsync(KeyId id, IKeyring keyring, ICatalogReader catalog, IKeyEscrowStore escrows, CancellationToken cancellationToken)
        => (await KeysAsync(keyring, catalog, escrows, cancellationToken).ConfigureAwait(false)).First(k => k.Id == id.ToString());

    private static async Task<IResult> SummaryAsync(HttpContext context, KeyReports reports)
        => TypedResults.Ok(await reports.SummaryAsync(context.RequestAborted).ConfigureAwait(false));

    private static Microsoft.AspNetCore.Http.HttpResults.FileContentHttpResult DownloadReference(HttpContext context, string file)
    {
        if (!_references.TryGetValue(file, out var reference))
        {
            throw EndpointSupport.NotFound();
        }

        using var stream = typeof(KeyEndpoints).Assembly.GetManifestResourceStream(reference.Resource) ?? throw EndpointSupport.NotFound();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        context.Response.Headers.CacheControl = "no-cache";
        return TypedResults.File(buffer.ToArray(), reference.ContentType, file);
    }

    private static async Task<IResult> RotateAsync(HttpContext context, IKeyring keyring, ICatalogReader catalog, IKeyEscrowStore escrows, AuditWriter audit)
    {
        var before = keyring.List();
        var first = before.Count == 0;
        var previous = before.FirstOrDefault(k => k.State == MasterKeyState.Active)?.Id.ToString();
        var created = await EndpointSupport.AuditedAsync(
                context,
                audit,
                first ? KeyAuditActions.Created : KeyAuditActions.Rotated,
                KeyTarget,
                null,
                () => Task.FromResult(first ? keyring.CreateFirstKey() : keyring.Rotate()),
                k => new JsonObject { ["keyId"] = k.Id.ToString(), ["previousKeyId"] = previous, ["scheduled"] = false })
            .ConfigureAwait(false);
        var dto = await KeyAsync(created.Id, keyring, catalog, escrows, context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Created($"/api/v1/keys/{dto.Id}", dto);
    }

    private static KeyId ParseKeyId(string id)
        => KeyId.TryParse(id, out var key) ? key : throw EndpointSupport.NotFound();

    private static async Task<IResult> ExportEscrowAsync(
        HttpContext context,
        string id,
        EscrowExportRequest? body,
        IKeyring keyring,
        IKeyEscrowStore escrows,
        AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        var key = ParseKeyId(id);
        if (string.IsNullOrEmpty(request.Passphrase))
        {
            throw ApiException.Validation("passphrase", ValidationCodes.Required);
        }

        var document = await EndpointSupport.AuditedAsync(
                context,
                audit,
                KeyAuditActions.EscrowExported,
                KeyTarget,
                key.ToString(),
                () => Task.FromResult(keyring.ExportForEscrow(key, request.Passphrase)))
            .ConfigureAwait(false);
        await escrows.RecordExportAsync(key.ToString(), context.User.Actor().Name, context.RequestAborted).ConfigureAwait(false);
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.File(
            Encoding.UTF8.GetBytes(document),
            EscrowContentType,
            "laganor-key-" + key.ToHex() + ".json");
    }

    private static async Task<IResult> ConfirmEscrowAsync(
        HttpContext context,
        string id,
        EscrowImportRequest? body,
        IKeyring keyring,
        ICatalogReader catalog,
        IKeyEscrowStore escrows,
        AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        var key = ParseKeyId(id);
        RequireDocument(request);
        if (request.Activate is not null)
        {
            throw ApiException.Validation("activate", ApiCodes.ValueNotAllowed);
        }

        if (!keyring.List().Any(k => k.Id == key))
        {
            throw EndpointSupport.NotFound();
        }

        await EndpointSupport.AuditedAsync(
                context,
                audit,
                KeyAuditActions.EscrowConfirmed,
                KeyTarget,
                key.ToString(),
                () =>
                {
                    using var opened = KeyEscrow.Import(request.Document!, request.Passphrase!);
                    return opened.Id == key
                        ? Task.FromResult(true)
                        : throw new KeyringException(KeyringErrors.EscrowKeyIdMismatch, "The escrow copy holds a different key.", key);
                })
            .ConfigureAwait(false);
        await escrows.RecordConfirmationAsync(key.ToString(), context.User.Actor().Name, context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Ok(await KeyAsync(key, keyring, catalog, escrows, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> ImportEscrowAsync(
        HttpContext context,
        EscrowImportRequest? body,
        IKeyring keyring,
        ICatalogReader catalog,
        IKeyEscrowStore escrows,
        AuditWriter audit)
    {
        var request = EndpointSupport.Require(body);
        RequireDocument(request);
        var previous = keyring.List().FirstOrDefault(k => k.State == MasterKeyState.Active)?.Id.ToString();
        var imported = await EndpointSupport.AuditedAsync(
                context,
                audit,
                KeyAuditActions.Imported,
                KeyTarget,
                null,
                () => Task.FromResult(keyring.ImportFromEscrow(request.Document!, request.Passphrase!, request.Activate ?? false)),
                k => new JsonObject
                {
                    ["keyId"] = k.Id.ToString(),
                    ["state"] = StateName(k.State),
                    ["previousKeyId"] = k.State == MasterKeyState.Active ? previous : null,
                })
            .ConfigureAwait(false);
        var dto = await KeyAsync(imported.Id, keyring, catalog, escrows, context.RequestAborted).ConfigureAwait(false);
        return TypedResults.Created($"/api/v1/keys/{dto.Id}", dto);
    }

    private static async Task<IResult> DeleteAsync(
        HttpContext context,
        string id,
        string? confirmation,
        IKeyring keyring,
        ICatalogReader catalog,
        IKeyEscrowStore escrows,
        AuditWriter audit)
    {
        var key = ParseKeyId(id);
        if (!keyring.List().Any(k => k.Id == key))
        {
            throw EndpointSupport.NotFound();
        }

        await EndpointSupport.AuditedAsync(
                context,
                audit,
                KeyAuditActions.Deleted,
                KeyTarget,
                key.ToString(),
                async () =>
                {
                    var usage = (await catalog.KeyUsageAsync(context.RequestAborted).ConfigureAwait(false))
                        .FirstOrDefault(u => string.Equals(u.KeyId, key.ToString(), StringComparison.Ordinal));
                    if (keyring.List().First(k => k.Id == key).State == MasterKeyState.Active)
                    {
                        throw new KeyringException(KeyringErrors.ActiveKeyNotRemovable, "The active key cannot be removed.", key);
                    }

                    if (usage is { LiveCopies: > 0 })
                    {
                        throw new ApiException(StatusCodes.Status409Conflict, ApiCodes.KeyStillNeeded);
                    }

                    keyring.RemoveRetiredKey(key, confirmation ?? "");
                    await escrows.DeleteAsync(key.ToString(), context.RequestAborted).ConfigureAwait(false);
                    return true;
                },
                _ => new JsonObject { ["keyId"] = key.ToString() })
            .ConfigureAwait(false);
        return TypedResults.NoContent();
    }

    private static void RequireDocument(EscrowImportRequest request)
    {
        var errors = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(request.Document))
        {
            errors.Add(("document", ValidationCodes.Required));
        }
        else if (request.Document.Length > KeyEscrow.MaxDocumentLength)
        {
            errors.Add(("document", ValidationCodes.TooLong));
        }

        if (string.IsNullOrEmpty(request.Passphrase))
        {
            errors.Add(("passphrase", ValidationCodes.Required));
        }

        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
        }
    }

    internal static string StateNameOf(MasterKeyState state) => StateName(state);
}

public sealed record KeyHistory(string KeyId, DateTimeOffset? CreatedUtc, string How, string? By, DateTimeOffset? ActivatedUtc, DateTimeOffset? RetiredUtc);

public sealed class KeyReports
{
    public const string HowSetup = "first-key";
    public const string HowRotation = "rotation";
    public const string HowScheduledRotation = "scheduled-rotation";
    public const string HowImport = "import";
    public const string HowUnknown = "unknown";

    private readonly IKeyring _keyring;
    private readonly ICatalogReader _catalog;
    private readonly IBackupCatalog _backupCatalog;
    private readonly IKeyEscrowStore _escrows;
    private readonly IAuditLog _audit;
    private readonly IRestoreRunStore _restores;
    private readonly IServerProfileRepository _profiles;
    private readonly IStorageTargetRepository _targets;
    private readonly IDatabaseEngineRegistry _engines;
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly IOptions<SecretVaultOptions> _vaultOptions;
    private readonly ISecretVault _vault;
    private readonly AppPaths _paths;
    private readonly TimeProvider _time;
    private readonly VaultKeyProtectorSelector _protectors;

    public KeyReports(
        IKeyring keyring,
        ICatalogReader catalog,
        IBackupCatalog backupCatalog,
        IKeyEscrowStore escrows,
        IAuditLog audit,
        IRestoreRunStore restores,
        IServerProfileRepository profiles,
        IStorageTargetRepository targets,
        IDatabaseEngineRegistry engines,
        IOptionsMonitor<LaganorOptions> options,
        IOptions<SecretVaultOptions> vaultOptions,
        ISecretVault vault,
        AppPaths paths,
        TimeProvider time,
        VaultKeyProtectorSelector protectors)
    {
        _protectors = protectors;
        _keyring = keyring;
        _catalog = catalog;
        _backupCatalog = backupCatalog;
        _escrows = escrows;
        _audit = audit;
        _restores = restores;
        _profiles = profiles;
        _targets = targets;
        _engines = engines;
        _options = options;
        _vaultOptions = vaultOptions;
        _vault = vault;
        _paths = paths;
        _time = time;
    }

    public async Task<KeySummaryDto> SummaryAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var options = _options.CurrentValue;
        var keys = _keyring.List();
        var usage = (await _catalog.KeyUsageAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(u => u.KeyId, StringComparer.Ordinal);
        var escrow = (await _escrows.ListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(e => e.KeyId, StringComparer.Ordinal);
        var history = await HistoryAsync(keys, cancellationToken).ConfigureAwait(false);
        var needed = await NeededAsync(keys, usage, now, cancellationToken).ConfigureAwait(false);

        var details = new List<KeyDetailDto>();
        foreach (var key in keys.OrderBy(k => k.State == MasterKeyState.Active ? 0 : 1).ThenByDescending(k => k.CreatedUtc))
        {
            var id = key.Id.ToString();
            var use = usage.GetValueOrDefault(id);
            var status = escrow.GetValueOrDefault(id);
            var past = history.GetValueOrDefault(id);
            var active = key.State == MasterKeyState.Active;
            string? blocked = active ? KeyringErrors.ActiveKeyNotRemovable : use is { LiveCopies: > 0 } ? ApiCodes.KeyStillNeeded : null;
            details.Add(new KeyDetailDto(
                id,
                KeyEndpoints.StateNameOf(key.State),
                key.CreatedUtc,
                past?.How ?? HowUnknown,
                past?.By,
                past?.ActivatedUtc,
                active ? null : past?.RetiredUtc,
                use?.Artifacts ?? 0,
                use?.LiveArtifacts ?? 0,
                use?.Sources.Count ?? 0,
                use?.Targets.Count ?? 0,
                new KeyEscrowStateDto(
                    status?.ExportedUtc,
                    status?.ExportedBy,
                    status?.ConfirmedUtc,
                    status?.ConfirmedBy,
                    EscrowStandingName(KeyLifecycle.Standing(options.Encryption, status?.ConfirmedUtc, now)),
                    KeyLifecycle.ConfirmationDueUtc(options.Encryption, status?.ConfirmedUtc)),
                active ? new KeyNeededDto("in-use", null, null, null) : needed.GetValueOrDefault(id) ?? new KeyNeededDto("not-needed", null, null, null),
                blocked is null,
                blocked));
        }

        var activeKey = keys.FirstOrDefault(k => k.State == MasterKeyState.Active);
        var vaultStatus = _vault.GetStatus();
        var protector = vaultStatus.ProtectorId ?? vaultStatus.ConfiguredProtectorId;
        var keyFile = protector == VaultProtectorIds.KeyFile ? _vaultOptions.Value.KeyFile ?? _paths.DefaultVaultKeyFile : null;
        return new KeySummaryDto(
            details,
            keys.Count(k => k.State == MasterKeyState.Active),
            keys.Count(k => k.State == MasterKeyState.Retired),
            usage.Values.Sum(u => u.Artifacts),
            new KeyVaultDto(
                protector,
                _paths.VaultPath,
                keyFile)
            {
                ManagedKey = ManagedKey(),
                KeyCacheMinutes = VaultProtectorIds.KeyManagementServices.Contains(protector, StringComparer.Ordinal) ? _vaultOptions.Value.KeyCacheMinutes : null,
                KeyBesideVault = keyFile is not null && IsInside(_paths.RootDirectory, keyFile),
            },
            new KeyRotationDto(options.Encryption.RotationEnabled, options.Encryption.RotationIntervalMonths, KeyLifecycle.NextRotation(options.Encryption, activeKey?.CreatedUtc)),
            await ProofAsync(cancellationToken).ConfigureAwait(false));
    }

    internal static bool IsInside(string directory, string file)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return Path.GetFullPath(file).StartsWith(root, comparison);
    }

    private string? ManagedKey()
    {
        try
        {
            return _protectors.Select() is WrappedVaultKeyProtector wrapped
                ? wrapped.RecordedKeyReference(VaultKeySlot.Current) ?? wrapped.KeyReference
                : null;
        }
        catch (SecretVaultException)
        {
            return null;
        }
    }

    public static string EscrowStandingName(EscrowStanding standing) => standing switch
    {
        EscrowStanding.Confirmed => "confirmed",
        EscrowStanding.ConfirmationDue => "confirmation-due",
        _ => "not-confirmed",
    };

    private async Task<KeyProofDto?> ProofAsync(CancellationToken cancellationToken)
    {
        var drill = await _restores.LatestSucceededDrillAsync(cancellationToken).ConfigureAwait(false);
        if (drill?.FinishedUtc is not { } finished)
        {
            return null;
        }

        var artifacts = await _catalog.GetManyAsync([.. drill.Steps.Select(s => s.ArtifactId)], cancellationToken).ConfigureAwait(false);
        var keyIds = artifacts.Select(a => a.Artifact.KeyId).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return new KeyProofDto(finished, drill.SourceName, drill.Database, drill.TargetDatabase, keyIds);
    }

    private async Task<Dictionary<string, KeyHistory>> HistoryAsync(IReadOnlyList<MasterKeyInfo> keys, CancellationToken cancellationToken)
    {
        var records = new List<AuditRecord>();
        var offset = 0;
        while (true)
        {
            var page = await _audit.QueryAsync(new AuditQuery { TargetType = KeyEndpoints.KeyTarget, ActionPrefix = "key.", Offset = offset, Limit = Paging.MaxLimit }, cancellationToken)
                .ConfigureAwait(false);
            records.AddRange(page.Items);
            offset += page.Items.Count;
            if (page.Items.Count == 0 || !page.HasMore)
            {
                break;
            }
        }

        var activations = new List<(string KeyId, DateTimeOffset At)>();
        var created = new Dictionary<string, (string How, string By)>(StringComparer.Ordinal);
        foreach (var record in records.Where(r => r.Outcome == AuditOutcome.Success).OrderBy(r => r.Sequence))
        {
            var detail = record.Detail is null ? null : JsonNode.Parse(record.Detail) as JsonObject;
            var keyId = detail?["keyId"]?.GetValue<string>();
            if (keyId is null)
            {
                continue;
            }

            switch (record.Action)
            {
                case KeyAuditActions.Created:
                    created.TryAdd(keyId, (KeyReports.HowSetup, record.Actor.Name));
                    activations.Add((keyId, record.OccurredUtc));
                    break;
                case KeyAuditActions.Rotated:
                    var scheduled = detail?["scheduled"]?.GetValue<bool>() ?? false;
                    created.TryAdd(keyId, (scheduled ? HowScheduledRotation : HowRotation, record.Actor.Name));
                    activations.Add((keyId, record.OccurredUtc));
                    break;
                case KeyAuditActions.Imported:
                    created.TryAdd(keyId, (HowImport, record.Actor.Name));
                    if (string.Equals(detail?["state"]?.GetValue<string>(), "active", StringComparison.Ordinal))
                    {
                        activations.Add((keyId, record.OccurredUtc));
                    }

                    break;
                default:
                    break;
            }
        }

        var result = new Dictionary<string, KeyHistory>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            var id = key.Id.ToString();
            DateTimeOffset? activated = activations.Where(a => a.KeyId == id).Select(a => (DateTimeOffset?)a.At).FirstOrDefault();
            DateTimeOffset? retired = activated is { } since
                ? activations.Where(a => a.KeyId != id && a.At >= since).Select(a => (DateTimeOffset?)a.At).FirstOrDefault()
                : null;
            var origin = created.TryGetValue(id, out var found) ? found : (How: HowUnknown, By: (string?)null);
            result[id] = new KeyHistory(id, key.CreatedUtc, origin.How, origin.By, activated, retired);
        }

        return result;
    }

    private async Task<Dictionary<string, KeyNeededDto>> NeededAsync(
        IReadOnlyList<MasterKeyInfo> keys,
        Dictionary<string, KeyUsage> usage,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, KeyNeededDto>(StringComparer.Ordinal);
        var retired = keys.Where(k => k.State == MasterKeyState.Retired).Select(k => k.Id.ToString()).Where(id => usage.GetValueOrDefault(id) is { LiveCopies: > 0 }).ToHashSet(StringComparer.Ordinal);
        if (retired.Count == 0)
        {
            return result;
        }

        var options = _options.CurrentValue;
        var names = (await _profiles.ListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(p => p.Profile.Id, p => p.Profile.DisplayName, StringComparer.Ordinal);
        var latest = new Dictionary<string, (DateTimeOffset Until, string Source, string Database)>(StringComparer.Ordinal);
        var openEnded = new Dictionary<string, (string Source, string Database)>(StringComparer.Ordinal);
        var committedCopies = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var sourceId in retired.SelectMany(id => usage[id].Sources).Distinct(StringComparer.Ordinal))
        {
            var standings = await RetentionStandings.CreateAsync(sourceId, _backupCatalog, _targets, _engines, options, now, cancellationToken).ConfigureAwait(false);
            foreach (var entry in standings.Committed.Where(e => e.Artifact.KeyId is { } k && retired.Contains(k)))
            {
                var keyId = entry.Artifact.KeyId!;
                committedCopies[keyId] = committedCopies.GetValueOrDefault(keyId) + 1;
                var source = names.GetValueOrDefault(sourceId) ?? sourceId;
                var database = entry.Artifact.Unit;
                var standing = standings.Standing(entry.Artifact, entry.Copy);
                if (standing.ExpiresUtc is { } until && !standing.Newest)
                {
                    if (!latest.TryGetValue(keyId, out var current) || until > current.Until)
                    {
                        latest[keyId] = (until, source, database);
                    }
                }
                else if (!standing.Expired)
                {
                    openEnded.TryAdd(keyId, (source, database));
                }
            }
        }

        foreach (var keyId in retired)
        {
            if (openEnded.TryGetValue(keyId, out var open))
            {
                result[keyId] = new KeyNeededDto("open-ended", null, open.Source, open.Database);
            }
            else if (latest.TryGetValue(keyId, out var until))
            {
                result[keyId] = new KeyNeededDto("until", until.Until, until.Source, until.Database);
            }
            else if (committedCopies.GetValueOrDefault(keyId) < usage[keyId].LiveCopies)
            {
                result[keyId] = new KeyNeededDto("copies-unsettled", null, null, null);
            }
            else
            {
                result[keyId] = new KeyNeededDto("expired", null, null, null);
            }
        }

        return result;
    }
}

public sealed class AuditWhenDenied
{
    public AuditWhenDenied(string action, string targetType)
    {
        Action = action;
        TargetType = targetType;
    }

    public string Action { get; }

    public string TargetType { get; }
}
