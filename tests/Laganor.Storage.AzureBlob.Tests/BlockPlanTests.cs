using Xunit;

namespace Laganor.Storage.AzureBlob.Tests;

public sealed class BlockPlanTests
{
    private const long MiB = 1024 * 1024;
    private const long GiB = 1024 * MiB;

    [Fact]
    public void WithoutALengthHintTheConfiguredBlockSizeIsUsed()
    {
        Assert.Equal(8 * MiB, BlockPlan.InitialBlockSize(8 * MiB, null));
        Assert.Equal(8 * MiB, BlockPlan.InitialBlockSize(8 * MiB, 0));
        Assert.Equal(8 * MiB, BlockPlan.InitialBlockSize(8 * MiB, 100 * GiB));
    }

    [Fact]
    public void ALargeAnnouncedObjectGetsALargerAlignedBlockSize()
    {
        var size = BlockPlan.InitialBlockSize(8 * MiB, 2048 * GiB);

        Assert.Equal(53 * MiB, size);
        Assert.Equal(0, size % MiB);
        Assert.True(size * BlockPlan.PlannedBlocks >= 2048 * GiB);
    }

    [Fact]
    public void TheBlockSizeNeverExceedsTheLimit()
    {
        Assert.Equal(BlockPlan.MaxBlockSizeBytes, BlockPlan.InitialBlockSize(8 * MiB, long.MaxValue / 2));
        Assert.Equal(BlockPlan.MaxBlockSizeBytes, BlockPlan.BlockSize(BlockPlan.MaxBlockSizeBytes, BlockPlan.MaxBlocks - 1));
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(8L * 1024 * 1024)]
    [InlineData(400L * 1024 * 1024 * 1024)]
    [InlineData(5L * 1024 * 1024 * 1024 * 1024)]
    [InlineData(BlockPlan.MaxObjectSizeBytes)]
    public void EveryAnnouncedObjectUpToTheDeclaredMaximumFitsInFiftyThousandBlocks(long length)
    {
        var initial = BlockPlan.InitialBlockSize(8 * MiB, length);

        Assert.True(BlockPlan.Capacity(initial) >= length);
    }

    [Fact]
    public void AStreamLongerThanAnnouncedStillFitsWhenTheBlockSizeGrows()
    {
        Assert.Equal(8 * MiB, BlockPlan.BlockSize(8 * MiB, BlockPlan.PlannedBlocks - 1));
        Assert.Equal(16 * MiB, BlockPlan.BlockSize(8 * MiB, BlockPlan.PlannedBlocks));
        Assert.Equal(256 * MiB, BlockPlan.BlockSize(8 * MiB, BlockPlan.MaxBlocks - 1));
        Assert.Equal(164_000 * 8 * MiB, BlockPlan.Capacity(8 * MiB));
        Assert.True(BlockPlan.Capacity(8 * MiB) > GiB * 1024);
    }

    [Fact]
    public void TheDeclaredMaximumIsFiftyThousandBlocksOfTheLargestSize()
    {
        Assert.Equal(BlockPlan.MaxBlocks * BlockPlan.MaxBlockSizeBytes, BlockPlan.MaxObjectSizeBytes);
        Assert.Equal(BlockPlan.MaxObjectSizeBytes, BlockPlan.Capacity(BlockPlan.MaxBlockSizeBytes));
    }
}
