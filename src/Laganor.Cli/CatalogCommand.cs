using Laganor.Core.Catalog;
using Laganor.Core.Storage;

namespace Laganor.Cli;

internal static class CatalogCommand
{
    public const string Name = "catalog";
    public const string RebuildSubcommand = "rebuild";
    public const string TargetOption = "--target";

    private static readonly string[] _valueOptions = [TargetOption];

    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, CliContext context, CancellationToken cancellationToken)
    {
        if (arguments.Count == 0 || !string.Equals(arguments[0], RebuildSubcommand, StringComparison.Ordinal))
        {
            throw OptionParser.Usage(TextKeys.ErrorUnknownCommand);
        }

        var options = OptionParser.Parse([.. arguments.Skip(1)], position: 3, _valueOptions, []);
        var targetId = options.Required(TargetOption);
        var local = await LocalDataDirectory.OpenAsync(context.Environment, cancellationToken).ConfigureAwait(false);
        await using (local.ConfigureAwait(false))
        {
            CatalogRebuildReport report;
            try
            {
                report = await local.Get<ICatalogMaintenance>()
                    .RebuildAsync(targetId, SetupTokenCommand.LocalActor().Name, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (StorageException ex) when (ex.Code == StorageErrorCodes.TargetNotFound)
            {
                throw new CliFailure(ExitCodes.TargetNotFound, TextKeys.ErrorTargetNotFound, innerException: ex);
            }
            catch (StorageException ex)
            {
                throw new CliFailure(ExitCodes.StorageUnavailable, TextKeys.ErrorStorage, [ex.Code], ex);
            }

            context.Out.WriteLine(context.Text.Format(
                TextKeys.CatalogRebuilt,
                report.TargetId,
                report.ObjectsListed,
                report.ManifestsRead,
                report.ArtifactsRecorded,
                report.CopiesCommitted,
                report.CopiesMissingData));
            if (report.Problems.Count == 0)
            {
                return ExitCodes.Success;
            }

            foreach (var problem in report.Problems)
            {
                context.Error.WriteLine(context.Text.Format(TextKeys.CatalogProblem, problem.Key, problem.Code));
            }

            context.Error.WriteLine(context.Text.Format(TextKeys.CatalogProblems, report.Problems.Count));
            return ExitCodes.CatalogIncomplete;
        }
    }
}
