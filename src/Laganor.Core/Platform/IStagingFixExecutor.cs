using Laganor.Core.Staging;

namespace Laganor.Core.Platform;

public sealed record StagingFixOutcome(IReadOnlyList<string> Applied, IReadOnlyList<string> Undo, bool ShareCreated);

public interface IStagingFixExecutor
{
    Task<StagingFixOutcome> ApplyAsync(IReadOnlyList<StagingStep> steps, CancellationToken cancellationToken = default);
}
