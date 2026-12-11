using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Platform;
using Laganor.Core.Staging;
using Laganor.Platform;
using Microsoft.Extensions.DependencyInjection;

namespace Laganor.Cli.Remote;

internal static class StagingApplyCommand
{
    public const string Name = "staging";
    public const string Action = "apply";

    private static readonly string[] _valueOptions = ["--draft", RemoteContext.ProfileOption];
    private static readonly string[] _flagOptions = ["--yes"];


    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, CliContext context, CancellationToken cancellationToken)
    {
        if (arguments.Count == 0 || arguments[0] != Action)
        {
            throw OptionParser.Usage(TextKeys.ErrorUnknownCommand);
        }

        var options = OptionParser.Parse(arguments.Skip(1).ToList(), 4, _valueOptions, _flagOptions);
        var draft = options.Required("--draft");
        using var connection = RemoteContext.Connect(context, options.Value(RemoteContext.ProfileOption));
        var basePath = ApiConnection.ApiPrefix + "/source-drafts/" + Uri.EscapeDataString(draft) + "/staging-fix";

        await using var owned = context.Platform is null ? new ServiceCollection().AddLogging().AddLaganorPlatform().BuildServiceProvider() : null;
        var provider = context.Platform ?? owned!;
        var localMachine = provider.GetRequiredService<IMachineFacts>().Describe().HostName;
        var machine = await GetAsync(connection, ApiConnection.ApiPrefix + "/system/machine", cancellationToken).ConfigureAwait(false);
        var serverMachine = (string?)machine["hostName"] ?? "";
        if (!string.Equals(serverMachine, localMachine, StringComparison.OrdinalIgnoreCase))
        {
            throw new CliFailure(ExitCodes.Conflict, TextKeys.ErrorStagingOtherMachine, [serverMachine, localMachine]);
        }

        var fix = await GetAsync(connection, basePath, cancellationToken).ConfigureAwait(false);
        var steps = Steps(fix["steps"] as JsonArray);
        if (steps.Count == 0)
        {
            throw new CliFailure(ExitCodes.Conflict, TextKeys.ErrorStagingNothing, [(string?)fix["applyBlocked"]?["text"] ?? (string?)fix["summary"]?["text"] ?? ""]);
        }

        IReadOnlyList<string> commands;
        try
        {
            foreach (var step in steps)
            {
                StagingCommands.Validate(step);
            }

            commands = StagingCommands.Describe(steps);
        }
        catch (StagingFixException ex)
        {
            throw new CliFailure(ExitCodes.Conflict, TextKeys.ErrorStagingInvalid, [ex.Code], ex);
        }

        context.Out.WriteLine(context.Text[TextKeys.StagingCommands]);
        foreach (var command in commands)
        {
            context.Out.WriteLine("  " + command);
        }

        context.Out.WriteLine(context.Text[TextKeys.StagingUndo]);
        foreach (var command in StagingCommands.DescribeUndo(steps))
        {
            context.Out.WriteLine("  " + command);
        }

        if (!options.Flags.Contains("--yes"))
        {
            context.Out.Write(context.Text[TextKeys.StagingConfirm]);
            var answer = (context.Input ?? Console.In).ReadLine()?.Trim() ?? "";
            if (!string.Equals(answer, context.Text[TextKeys.StagingConfirmWord], StringComparison.OrdinalIgnoreCase))
            {
                context.Out.WriteLine(context.Text[TextKeys.StagingNotApplied]);
                return ExitCodes.OperationCancelled;
            }
        }

        var executor = provider.GetRequiredService<IStagingFixExecutor>();
        JsonObject report;
        int exitCode;
        try
        {
            var outcome = await executor.ApplyAsync(steps, cancellationToken).ConfigureAwait(false);
            report = new JsonObject
            {
                ["applied"] = new JsonArray([.. outcome.Applied.Select(l => JsonValue.Create(l))]),
                ["undo"] = new JsonArray([.. outcome.Undo.Select(l => JsonValue.Create(l))]),
                ["shareCreated"] = outcome.ShareCreated,
            };
            exitCode = ExitCodes.Success;
            context.Out.WriteLine(context.Text[TextKeys.StagingApplied]);
        }
        catch (StagingFixException ex)
        {
            report = new JsonObject
            {
                ["applied"] = new JsonArray([.. ex.Completed.Select(l => JsonValue.Create(l))]),
                ["undo"] = new JsonArray([.. ex.Undo.Select(l => JsonValue.Create(l))]),
                ["shareCreated"] = false,
                ["errorCode"] = ex.Code,
            };
            exitCode = ExitCodes.OperationFailed;
            context.Error.WriteLine(context.Text.Format(TextKeys.StagingFailed, ex.Code));
            if (ex.Undo.Count > 0)
            {
                context.Error.WriteLine(context.Text[TextKeys.StagingUndo]);
                foreach (var command in ex.Undo)
                {
                    context.Error.WriteLine("  " + command);
                }
            }
        }

        var reported = await connection.SendAsync(HttpMethod.Post, basePath + "/report", report, null, cancellationToken).ConfigureAwait(false);
        if (reported.Status != HttpStatusCode.OK)
        {
            context.Error.WriteLine(context.Text[TextKeys.StagingNotReported]);
            throw ApiConnection.Failure(reported);
        }

        return exitCode;
    }

    public static List<StagingStep> Steps(JsonArray? steps)
    {
        var result = new List<StagingStep>();
        foreach (var node in steps ?? [])
        {
            if (node is not JsonObject step)
            {
                continue;
            }

            var kind = (string?)step["kind"] ?? "";
            var parsedKind = Enum.GetValues<StagingStepKind>().FirstOrDefault(k => ApiCommand.Kebab(k.ToString()).TrimStart('-') == kind, (StagingStepKind)(-1));
            if (!Enum.IsDefined(parsedKind))
            {
                throw new CliFailure(ExitCodes.Conflict, TextKeys.ErrorStagingInvalid, [kind]);
            }

            var shell = (string?)step["shell"] == "posix" ? StagingShell.Posix : StagingShell.PowerShell;
            result.Add(new StagingStep(parsedKind, shell, (string?)step["path"] ?? "", (string?)step["account"], (string?)step["shareName"], (string?)step["remote"]));
        }

        return result;
    }

    private static async Task<JsonObject> GetAsync(ApiConnection connection, string path, CancellationToken cancellationToken)
    {
        var response = await connection.SendAsync(HttpMethod.Get, path, null, null, cancellationToken).ConfigureAwait(false);
        if (response.Status != HttpStatusCode.OK)
        {
            throw ApiConnection.Failure(response);
        }

        try
        {
            return response.Json() as JsonObject ?? [];
        }
        catch (JsonException ex)
        {
            throw new CliFailure(ExitCodes.ServerError, TextKeys.ErrorUnexpected, [ex.GetType().Name], ex);
        }
    }
}
