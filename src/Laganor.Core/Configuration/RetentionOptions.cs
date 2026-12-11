namespace Laganor.Core.Configuration;

public sealed class RetentionOptions
{
    public int LocalDays { get; set; } = 3;

    public int RemoteDays { get; set; } = 14;

    public int KeepLastPerDatabase { get; set; } = 7;
}
