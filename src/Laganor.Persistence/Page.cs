namespace Laganor.Persistence;

public sealed record Page<T>(IReadOnlyList<T> Items, int Offset, int Limit, int TotalCount)
{
    public bool HasMore => Offset + Items.Count < TotalCount;
}

public static class Paging
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 500;

    internal static void Validate(int offset, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaxLimit);
    }
}
