using System.Text.Json.Nodes;
using Laganor.Core.Storage;

namespace Laganor.Server.Api;

public sealed class TargetDraftRequest
{
    public string? Kind { get; set; }

    public string? Name { get; set; }

    public string? Id { get; set; }

    public JsonObject? Settings { get; set; }

    public Dictionary<string, string?>? Secrets { get; set; }

    public IReadOnlyDictionary<string, ExternalSecretReferenceRequest>? SecretReferences { get; set; }

    public RetentionPolicyRequest? Retention { get; set; }

    public long? BandwidthLimitBytesPerSecond { get; set; }

    public BandwidthWindowRequest? BandwidthWindow { get; set; }

    public RetryRequest? Retry { get; set; }

    public string? FromTargetId { get; set; }
}

public sealed class TargetAcknowledgementRequest
{
    public bool? Acknowledged { get; set; }
}

public sealed record TargetDraftDto(
    string Id,
    string Kind,
    string Name,
    string? RequestedId,
    string EffectiveId,
    string? IdProblem,
    JsonObject Settings,
    IReadOnlyList<SecretStateDto> Secrets,
    RetentionPolicyDto? Retention,
    long? BandwidthLimitBytesPerSecond,
    BandwidthWindowDto? BandwidthWindow,
    RetryDto Retry,
    IReadOnlyList<DiagnosticDto> Diagnostics,
    string TimeZone,
    long Revision,
    DateTimeOffset ExpiresUtc,
    DraftChecksDto? Checks,
    bool Acknowledged,
    IReadOnlyList<DraftAcknowledgementDto> Acknowledgements,
    bool CanEnable,
    string? EnableBlockedBy)
{
    public string? EditsTargetId { get; init; }

    public bool TargetEnabled { get; init; }

    public StorageAuthorizationStateDto? Authorization { get; init; }

    public IReadOnlyList<string>? StoredSecrets { get; init; }

    public int CommittedCopies { get; init; }
}

public sealed record TargetConnectionTestDto(
    bool Success,
    bool Reachable,
    long ProbeBytes,
    long ElapsedMilliseconds,
    long? FreeBytes,
    DiagnosticDto? Diagnostic,
    string? Detail);

public sealed record HostKeyDto(string Algorithm, string Fingerprint, int KeyLength, bool Pinned);

public sealed record ProtectionFactsDto(
    bool Supported,
    bool Reachable,
    StorageVersioning Versioning,
    bool? LockEnabled,
    string? DefaultRetentionMode,
    int? DefaultRetentionDays,
    bool? ContainerPolicy,
    bool? LegalHold,
    DiagnosticDto? Diagnostic);

public sealed record AccessPolicyDto(string MediaType, string FileName, string Content, string? Scope, IReadOnlyList<string> Notes);

public sealed record TargetAcknowledgementDto(string Kind, string Finding, string AcknowledgedBy, DateTimeOffset AcknowledgedUtc);

public sealed record StorageAuthorizationStateDto(string RedirectUri, bool Connected)
{
    public DiagnosticDto? Failure { get; init; }
}
