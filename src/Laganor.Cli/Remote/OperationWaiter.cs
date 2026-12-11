using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;

namespace Laganor.Cli.Remote;

internal static class OperationWaiter
{
    public static TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    public static int ExitCodeFor(string? state) => state switch
    {
        "succeeded" => ExitCodes.Success,
        "completed-with-errors" => ExitCodes.OperationCompletedWithErrors,
        "cancelled" => ExitCodes.OperationCancelled,
        _ => ExitCodes.OperationFailed,
    };

    public static async Task<int> WaitAsync(ApiConnection connection, string operationId, bool raw, CliContext context, CancellationToken cancellationToken)
    {
        var path = ApiConnection.ApiPrefix + "/operations/" + Uri.EscapeDataString(operationId);
        string? lastProgress = null;
        context.Error.WriteLine(context.Text.Format(TextKeys.OperationWaiting, operationId));
        while (true)
        {
            var response = await connection.SendAsync(HttpMethod.Get, path, null, null, cancellationToken).ConfigureAwait(false);
            if (response.Status != HttpStatusCode.OK)
            {
                throw ApiConnection.Failure(response);
            }

            var operation = response.Json() as JsonObject ?? [];
            var state = (string?)operation["state"];
            if (state != "running")
            {
                if (raw)
                {
                    ApiCommand.Write(operation, response, raw: true, context);
                }
                else
                {
                    var reason = (string?)operation["errorMessage"] ?? (string?)operation["errorCode"];
                    context.Out.WriteLine(context.Text.Format(
                        reason is null ? TextKeys.OperationFinished : TextKeys.OperationFinishedWithReason,
                        operationId,
                        context.Text[StateKey(state)],
                        reason));
                    if (operation["result"] is JsonNode result)
                    {
                        ApiCommand.Write(result, response, raw: true, context);
                    }
                }

                return ExitCodeFor(state);
            }

            var progress = Progress(operation["progress"]);
            if (progress is not null && progress != lastProgress)
            {
                context.Error.WriteLine("  " + progress);
                lastProgress = progress;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    public static string StateKey(string? state) => state switch
    {
        "succeeded" => TextKeys.StateSucceeded,
        "completed-with-errors" => TextKeys.StateCompletedWithErrors,
        "cancelled" => TextKeys.StateCancelled,
        _ => TextKeys.StateFailed,
    };

    private static string? Progress(JsonNode? progress)
    {
        if (progress is not JsonObject obj)
        {
            return null;
        }

        var phase = (string?)obj["phase"] ?? (string?)obj["data"]?["phase"];
        var percent = obj["runPercent"] ?? obj["percent"];
        return phase is null && percent is null
            ? null
            : string.Join(" ", new[] { phase, percent is null ? null : TableWriter.Cell(percent) + " %" }.Where(p => p is not null));
    }
}
