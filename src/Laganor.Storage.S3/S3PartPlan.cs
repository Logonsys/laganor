namespace Laganor.Storage.S3;

public sealed class S3PartPlan
{
    public const long MiB = 1024 * 1024;
    public const int MaxParts = 10_000;
    public const int PartsPerStep = 1_000;
    public const int HintedParts = 9_000;
    public const int HintedPartsPerStep = 250;
    public const long MinPartSize = 5 * MiB;
    public const long MaxPartSize = S3Settings.MaxPartSizeMiB * MiB;
    public const long MaxObjectSize = 5L * 1024 * 1024 * MiB;

    private readonly int _steadyParts;
    private readonly int _partsPerStep;

    private S3PartPlan(long basePartSize, int steadyParts, int partsPerStep)
    {
        BasePartSize = basePartSize;
        _steadyParts = steadyParts;
        _partsPerStep = partsPerStep;
    }

    public long BasePartSize { get; }

    public bool Hinted => _steadyParts == HintedParts;

    public long Capacity
    {
        get
        {
            long total = 0;
            for (var part = 1; part <= MaxParts; part++)
            {
                total += PartSize(part);
            }

            return total;
        }
    }

    public static S3PartPlan For(long configuredPartSize, long? expectedLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(configuredPartSize, 1);
        var size = Math.Min(configuredPartSize, MaxPartSize);
        if (expectedLength is not { } expected || expected <= 0)
        {
            return new S3PartPlan(size, PartsPerStep, PartsPerStep);
        }

        var needed = RoundUpToMiB(DivideRoundingUp(expected, HintedParts));
        return new S3PartPlan(Math.Min(Math.Max(size, needed), MaxPartSize), HintedParts, HintedPartsPerStep);
    }

    public static long MaxObjectSizeFor(long configuredPartSize)
        => Math.Min(MaxObjectSize, For(configuredPartSize, null).Capacity);

    public long PartSize(int partNumber)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(partNumber, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(partNumber, MaxParts);
        if (partNumber <= _steadyParts)
        {
            return BasePartSize;
        }

        var steps = DivideRoundingUp(partNumber - _steadyParts, _partsPerStep);
        var size = BasePartSize;
        for (var i = 0; i < steps && size < MaxPartSize; i++)
        {
            size *= 2;
        }

        return Math.Min(size, MaxPartSize);
    }

    private static long DivideRoundingUp(long value, long divisor) => (value + divisor - 1) / divisor;

    private static long RoundUpToMiB(long value) => DivideRoundingUp(value, MiB) * MiB;
}
