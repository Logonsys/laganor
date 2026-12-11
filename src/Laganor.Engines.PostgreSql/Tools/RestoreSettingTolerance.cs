namespace Laganor.Engines.PostgreSql.Tools;

public static class RestoreSettingTolerance
{
    private static readonly (string Setting, int SinceMajor)[] _settings =
    [
        ("transaction_timeout", 17),
    ];

    public static bool Applies(int targetMajor)
        => _settings.Any(s => targetMajor < s.SinceMajor);

    public static bool IsTolerated(string line, int targetMajor)
        => _settings.Any(s => targetMajor < s.SinceMajor
                              && line.Contains("unrecognized configuration parameter \"" + s.Setting + "\"", StringComparison.Ordinal));
}
