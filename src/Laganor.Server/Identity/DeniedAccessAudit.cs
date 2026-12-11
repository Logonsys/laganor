using System.Text.Json.Nodes;
using Laganor.Persistence.Audit;
using Laganor.Server.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;

namespace Laganor.Server.Identity;

public sealed class DeniedAccessAudit : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _inner = new();
    private readonly AuditWriter _audit;

    public DeniedAccessAudit(AuditWriter audit)
    {
        ArgumentNullException.ThrowIfNull(audit);
        _audit = audit;
    }

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(authorizeResult);
        if (authorizeResult.Forbidden
            && context.User.UserId() is not null
            && context.GetEndpoint()?.Metadata.GetMetadata<AuditWhenDenied>() is { } audited)
        {
            var reason = context.User.IsSession() ? "role" : "token";
            await _audit.WriteAsync(
                    context,
                    audited.Action,
                    AuditOutcome.Denied,
                    context.User.Actor(),
                    audited.TargetType,
                    context.Request.RouteValues.TryGetValue("id", out var id) ? id?.ToString() : null,
                    new JsonObject { ["reason"] = reason, ["role"] = context.User.Role()?.ToString().ToLowerInvariant() })
                .ConfigureAwait(false);
        }

        await _inner.HandleAsync(next, context, policy, authorizeResult).ConfigureAwait(false);
    }
}
