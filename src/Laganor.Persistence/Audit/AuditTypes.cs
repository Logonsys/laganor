using System.Text.Json.Nodes;

namespace Laganor.Persistence.Audit;

public enum AuditOutcome
{
    Success,
    Failure,
    Denied,
}

public sealed record AuditActor(string? Id, string Name)
{
    public const string SystemName = "system";

    public static AuditActor System { get; } = new(null, SystemName);
}

public sealed record AuditEntry
{
    public required string Action { get; init; }

    public AuditActor Actor { get; init; } = AuditActor.System;

    public string? TargetType { get; init; }

    public string? TargetId { get; init; }

    public AuditOutcome Outcome { get; init; } = AuditOutcome.Success;

    public JsonObject? Detail { get; init; }

    public string? SourceAddress { get; init; }
}

public sealed record AuditRecord(
    long Sequence,
    DateTimeOffset OccurredUtc,
    AuditActor Actor,
    string Action,
    string? TargetType,
    string? TargetId,
    AuditOutcome Outcome,
    string? Detail,
    string? SourceAddress);

public sealed record AuditQuery
{
    public DateTimeOffset? FromUtc { get; init; }

    public DateTimeOffset? ToUtc { get; init; }

    public string? ActorName { get; init; }

    public string? ActorId { get; init; }

    public string? Action { get; init; }

    public string? ActionPrefix { get; init; }

    public string? TargetType { get; init; }

    public string? TargetId { get; init; }

    public AuditOutcome? Outcome { get; init; }

    public int Offset { get; init; }

    public int Limit { get; init; } = Paging.DefaultLimit;
}

public enum AuditChainFailure
{
    SequenceGap,
    PreviousHashMismatch,
    HashMismatch,
    MalformedRecord,
}

public sealed record AuditChainVerification(
    bool IsIntact,
    long RecordsVerified,
    long? BrokenAtSequence,
    AuditChainFailure? Failure)
{
    public static AuditChainVerification Intact(long records) => new(true, records, null, null);

    public static AuditChainVerification Broken(long verified, long sequence, AuditChainFailure failure)
        => new(false, verified, sequence, failure);
}

public interface IAuditLog
{
    Task<AuditRecord> AppendAsync(AuditEntry entry, CancellationToken cancellationToken = default);

    Task<Page<AuditRecord>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default);

    Task<AuditChainVerification> VerifyAsync(CancellationToken cancellationToken = default);
}
