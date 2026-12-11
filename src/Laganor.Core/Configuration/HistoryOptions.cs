namespace Laganor.Core.Configuration;

public sealed class HistoryOptions
{
    public const int DefaultRetentionDays = 400;

    public int RetentionDays { get; set; } = DefaultRetentionDays;
}
