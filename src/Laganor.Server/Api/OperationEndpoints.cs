using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Persistence;
using Laganor.Persistence.History;
using Laganor.Server.Identity;
using Laganor.Server.Operations;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Laganor.Server.Api;

public static class OperationEndpoints
{
    public const string EventStreamContentType = "text/event-stream";
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        var operations = api.MapGroup("/operations");
        operations.MapGet("/", List).RequireAuthorization(Policies.Read).Returns<PageDto<OperationDto>>("ListOperations");
        operations.MapGet("/{id}", Get).RequireAuthorization(Policies.Read).Returns<OperationDto>("GetOperation");
        operations.MapGet("/{id}/events", StreamAsync).RequireAuthorization(Policies.Read)
            .WithName("StreamOperationEvents")
            .Produces<string>(StatusCodes.Status200OK, EventStreamContentType);
        operations.MapPost("/{id}/cancel", CancelAsync).RequireAuthorization(Policies.Operate).Returns<OperationDto>("CancelOperation", StatusCodes.Status202Accepted);

        var runs = api.MapGroup("/runs").RequireAuthorization(Policies.Read);
        runs.MapGet("/", ListRunsAsync).Returns<PageDto<RunDto>>("ListRuns");
        runs.MapGet("/{id:long}", GetRunAsync).Returns<RunDto>("GetRun");
    }

    private static Ok<PageDto<OperationDto>> List(OperationManager manager, string? kind, string? state, string? sourceId, int? offset, int? limit)
    {
        var (o, l) = EndpointSupport.Paging(offset, limit);
        var kindFilter = EndpointSupport.ParseEnum<OperationKind>(kind, "kind");
        var stateFilter = EndpointSupport.ParseEnum<OperationState>(state, "state");
        var all = manager.List()
            .Where(op => kindFilter is null || op.Kind == kindFilter)
            .Where(op => stateFilter is null || op.State == stateFilter)
            .Where(op => sourceId is null || string.Equals(op.Scope.SourceId, sourceId, StringComparison.Ordinal))
            .ToList();
        return TypedResults.Ok(new PageDto<OperationDto>([.. all.Skip(o).Take(l).Select(OperationDto.From)], o, l, all.Count));
    }

    private static Ok<OperationDto> Get(string id, OperationManager manager)
        => TypedResults.Ok(OperationDto.From(manager.Get(id) ?? throw EndpointSupport.NotFound()));

    private static async Task<IResult> CancelAsync(HttpContext context, string id, OperationManager manager, AuditWriter audit)
    {
        var operation = manager.Get(id) ?? throw EndpointSupport.NotFound();
        if (!manager.Cancel(operation))
        {
            throw new ApiException(StatusCodes.Status409Conflict, ApiCodes.OperationFinished);
        }

        await EndpointSupport.AuditAsync(
                context,
                audit,
                "operation.cancel-requested",
                "operation",
                id,
                new JsonObject { ["kind"] = JsonNamingPolicy.KebabCaseLower.ConvertName(operation.Kind.ToString()) })
            .ConfigureAwait(false);
        return TypedResults.Accepted(EndpointSupport.OperationsPath + id, OperationDto.From(operation));
    }

    private static async Task StreamAsync(HttpContext context, string id, OperationManager manager, long? lastEventId)
    {
        var operation = manager.Get(id) ?? throw EndpointSupport.NotFound();
        var after = lastEventId ?? ParseLastEventId(context.Request);
        var response = context.Response;
        response.ContentType = EventStreamContentType;
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";
        var cancellation = context.RequestAborted;
        await response.Body.FlushAsync(cancellation).ConfigureAwait(false);
        while (!cancellation.IsCancellationRequested)
        {
            var finished = operation.IsFinished;
            var events = operation.EventsAfter(after);
            foreach (var item in events)
            {
                await WriteEventAsync(response, item, cancellation).ConfigureAwait(false);
                after = item.Id;
            }

            if (finished && operation.EventsAfter(after).Count == 0)
            {
                return;
            }

            if (events.Count == 0)
            {
                await operation.WaitForChangeAsync(HeartbeatInterval, cancellation).ConfigureAwait(false);
                if (operation.EventsAfter(after).Count == 0 && !operation.IsFinished)
                {
                    await response.WriteAsync(": keep-alive\n\n", cancellation).ConfigureAwait(false);
                    await response.Body.FlushAsync(cancellation).ConfigureAwait(false);
                }
            }
        }
    }

    private static long ParseLastEventId(HttpRequest request)
        => request.Headers.TryGetValue("Last-Event-ID", out var values)
           && long.TryParse(values.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id
            : 0;

    private static async Task WriteEventAsync(HttpResponse response, OperationEvent item, CancellationToken cancellationToken)
    {
        var payload = new JsonObject
        {
            ["id"] = item.Id,
            ["type"] = item.Type,
            ["occurredUtc"] = item.OccurredUtc,
            ["data"] = item.Data?.DeepClone(),
        };
        var text = string.Create(
            CultureInfo.InvariantCulture,
            $"id: {item.Id}\nevent: {item.Type}\ndata: {payload.ToJsonString(ApiJson.Options)}\n\n");
        await response.WriteAsync(text, cancellationToken).ConfigureAwait(false);
        await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> ListRunsAsync(
        HttpContext context,
        IRunHistoryStore history,
        string? sourceId,
        string? jobId,
        string? state,
        DateTimeOffset? from,
        DateTimeOffset? to,
        int? offset,
        int? limit)
    {
        var (o, l) = EndpointSupport.Paging(offset, limit);
        EndpointSupport.RequireRange(from, to);
        var outcome = EndpointSupport.ParseEnum<RunOutcome>(state, "state");
        var page = await history.QueryAsync(
                new RunHistoryQuery
                {
                    ServerId = sourceId,
                    JobId = jobId,
                    FromUtc = from,
                    ToUtc = to,
                    Outcomes = outcome is { } value ? [value] : null,
                    Offset = o,
                    Limit = l,
                },
                context.RequestAborted)
            .ConfigureAwait(false);
        return TypedResults.Ok(ApiPaging.Map(page, RunDto.From));
    }

    private static async Task<IResult> GetRunAsync(HttpContext context, long id, IRunHistoryStore history)
    {
        var entry = await history.GetAsync(id, context.RequestAborted).ConfigureAwait(false) ?? throw EndpointSupport.NotFound();
        return TypedResults.Ok(RunDto.From(entry));
    }
}
