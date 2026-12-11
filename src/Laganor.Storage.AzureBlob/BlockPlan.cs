namespace Laganor.Storage.AzureBlob;

public static class BlockPlan
{
    public const int MaxBlocks = 50_000;
    public const int PlannedBlocks = 40_000;
    public const int GrowthStepBlocks = 2_000;
    public const long MaxBlockSizeBytes = 1024L * 1024 * 1024;
    public const long MaxObjectSizeBytes = MaxBlocks * MaxBlockSizeBytes;

    private const long Alignment = 1024L * 1024;

    public static long InitialBlockSize(long configuredBlockSize, long? expectedLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(configuredBlockSize, 1);
        var size = configuredBlockSize;
        if (expectedLength is { } expected && expected > 0)
        {
            var needed = (expected + PlannedBlocks - 1) / PlannedBlocks;
            if (needed > size)
            {
                size = (needed + Alignment - 1) / Alignment * Alignment;
            }
        }

        return Math.Min(size, MaxBlockSizeBytes);
    }

    public static long BlockSize(long initialBlockSize, int blockIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(blockIndex);
        if (blockIndex < PlannedBlocks)
        {
            return initialBlockSize;
        }

        var doublings = 1 + ((blockIndex - PlannedBlocks) / GrowthStepBlocks);
        var size = initialBlockSize;
        for (var i = 0; i < doublings && size < MaxBlockSizeBytes; i++)
        {
            size *= 2;
        }

        return Math.Min(size, MaxBlockSizeBytes);
    }

    public static long Capacity(long initialBlockSize)
    {
        long total = 0;
        for (var index = 0; index < MaxBlocks; index++)
        {
            total += BlockSize(initialBlockSize, index);
        }

        return total;
    }
}
