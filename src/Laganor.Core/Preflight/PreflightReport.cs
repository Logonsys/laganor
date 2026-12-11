using Laganor.Core.Engines;

namespace Laganor.Core.Preflight;

public sealed record PreflightReport(IReadOnlyList<PreflightCheck> Checks, EngineEnvironment? Environment)
{
    public int Errors => Checks.Count(c => c.Status == CheckStatus.Error);

    public int Warnings => Checks.Count(c => c.Status == CheckStatus.Warning);

    public bool Ready => Errors == 0;
}

public sealed class PreflightReportBuilder(IProgress<PreflightCheck>? progress = null)
{
    private readonly List<PreflightCheck> _checks = [];

    public IReadOnlyList<PreflightCheck> Checks => _checks;

    public PreflightCheck Add(
        string kind,
        CheckStatus status,
        string finding,
        IReadOnlyDictionary<string, string>? arguments = null,
        string? detail = null,
        bool permanent = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(finding);

        var check = new PreflightCheck(
            kind,
            status,
            finding,
            arguments is null ? null : new Dictionary<string, string>(arguments),
            detail)
        {
            Permanent = permanent,
        };
        _checks.Add(check);
        progress?.Report(check);
        return check;
    }

    public PreflightReport Build(EngineEnvironment? environment) => new([.. _checks], environment);
}
