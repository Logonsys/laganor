using Xunit;

namespace Laganor.Storage.S3.Tests;

public sealed class S3PartPlanTests
{
    private const long MiB = S3PartPlan.MiB;
    private const long GiB = 1024 * MiB;
    private const long TiB = 1024 * GiB;

    [Fact]
    public void WithoutAHintThePartSizeDoublesEveryThousandPartsUpToTheMaximum()
    {
        var plan = S3PartPlan.For(16 * MiB, null);

        Assert.Equal(16 * MiB, plan.BasePartSize);
        Assert.Equal(16 * MiB, plan.PartSize(1));
        Assert.Equal(16 * MiB, plan.PartSize(1000));
        Assert.Equal(32 * MiB, plan.PartSize(1001));
        Assert.Equal(64 * MiB, plan.PartSize(2001));
        Assert.Equal(1024 * MiB, plan.PartSize(7000));
        Assert.Equal(S3PartPlan.MaxPartSize, plan.PartSize(7001));
        Assert.Equal(S3PartPlan.MaxPartSize, plan.PartSize(S3PartPlan.MaxParts));
        Assert.Throws<ArgumentOutOfRangeException>(() => plan.PartSize(S3PartPlan.MaxParts + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => plan.PartSize(0));
    }

    [Fact]
    public void TheHintRaisesThePartSizeSoTheObjectFitsInAtMostNineThousandParts()
    {
        var plan = S3PartPlan.For(16 * MiB, TiB);

        Assert.Equal(117 * MiB, plan.BasePartSize);
        Assert.True(TiB <= 9000 * plan.BasePartSize);
        Assert.Equal(16 * MiB, S3PartPlan.For(16 * MiB, 100 * MiB).BasePartSize);
        Assert.Equal(16 * MiB, S3PartPlan.For(16 * MiB, 0).BasePartSize);
    }

    [Fact]
    public void TheDeclaredMaximumIsWhatTheScheduleCanStoreCappedAtTheS3Limit()
    {
        Assert.Equal(S3PartPlan.MaxObjectSize, S3PartPlan.MaxObjectSizeFor(16 * MiB));
        Assert.Equal(1000 * (5 + 10 + 20 + 40 + 80 + 160 + 320 + 640 + 1280 + 2000) * MiB, S3PartPlan.MaxObjectSizeFor(5 * MiB));
        Assert.True(S3PartPlan.MaxObjectSizeFor(5 * MiB) < S3PartPlan.MaxObjectSize);
    }

    [Theory]
    [InlineData(5, 0L)]
    [InlineData(5, 1L)]
    [InlineData(16, 200L * 1024 * 1024 * 1024)]
    [InlineData(5, 4555000L * 1024 * 1024)]
    [InlineData(16, 5L * 1024 * 1024 * 1024 * 1024)]
    public void AnyObjectUpToTheDeclaredMaximumFitsWithOrWithoutAHint(int partSizeMiB, long length)
    {
        Assert.True(length <= S3PartPlan.MaxObjectSizeFor(partSizeMiB * MiB));
        Assert.True(PartsNeeded(S3PartPlan.For(partSizeMiB * MiB, null), length) <= S3PartPlan.MaxParts);
        Assert.True(PartsNeeded(S3PartPlan.For(partSizeMiB * MiB, length), length) <= S3PartPlan.MaxParts);
    }

    [Fact]
    public void AnAccurateHintKeepsEveryPartAtTheBaseSize()
    {
        var length = 3 * TiB;
        var plan = S3PartPlan.For(16 * MiB, length);

        Assert.True(PartsNeeded(plan, length) <= S3PartPlan.HintedParts);
        Assert.Equal(plan.BasePartSize, plan.PartSize(PartsNeeded(plan, length)));
    }

    [Fact]
    public void AfterNineThousandHintedPartsThePartSizeStillGrowsSoAnUnderestimatedHintDoesNotFail()
    {
        var plan = S3PartPlan.For(16 * MiB, 1000 * 16 * MiB);

        Assert.True(plan.Hinted);
        Assert.Equal(16 * MiB, plan.PartSize(9000));
        Assert.Equal(32 * MiB, plan.PartSize(9001));
        Assert.Equal(32 * MiB, plan.PartSize(9250));
        Assert.Equal(64 * MiB, plan.PartSize(9251));
        Assert.Equal(256 * MiB, plan.PartSize(10_000));
        Assert.True(PartsNeeded(plan, 9500 * 16 * MiB) <= S3PartPlan.MaxParts);
    }

    private static int PartsNeeded(S3PartPlan plan, long length)
    {
        long stored = 0;
        var part = 0;
        while (stored < length && part < S3PartPlan.MaxParts + 1)
        {
            part++;
            if (part > S3PartPlan.MaxParts)
            {
                return part;
            }

            stored += plan.PartSize(part);
        }

        return Math.Max(part, 1);
    }
}
