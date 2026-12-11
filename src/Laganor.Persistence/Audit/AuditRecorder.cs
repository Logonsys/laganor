using System.Text.Json.Nodes;
using Laganor.Core.Auditing;

namespace Laganor.Persistence.Audit;

public sealed class AuditRecorder : IAuditRecorder
{
    public const int MaxDetailValueLength = 512;

    private readonly IAuditLog _log;

    public AuditRecorder(IAuditLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        _log = log;
    }

    public async Task RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        var detail = new JsonObject();
        foreach (var (name, value) in auditEvent.Detail.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            detail[name] = value is { Length: > MaxDetailValueLength } ? value[..MaxDetailValueLength] : value;
        }

        await _log.AppendAsync(
                new AuditEntry
                {
                    Action = auditEvent.Action,
                    Actor = string.IsNullOrWhiteSpace(auditEvent.ActorName) ? AuditActor.System : new AuditActor(auditEvent.ActorId, auditEvent.ActorName),
                    TargetType = auditEvent.TargetType,
                    TargetId = auditEvent.TargetId,
                    Outcome = auditEvent.Succeeded ? AuditOutcome.Success : AuditOutcome.Failure,
                    Detail = detail.Count == 0 ? null : detail,
                },
                cancellationToken)
            .ConfigureAwait(false);
    }
}
