using Laganor.Core.Backup;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Backup;

public sealed class FileRunLockTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FileRunLock _lock;

    public FileRunLockTests() => _lock = new FileRunLock(new AppPaths(_temp.Path));

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void LockIsExclusivePerServerAndReleasedOnDispose()
    {
        var first = _lock.TryAcquire("erp");
        Assert.NotNull(first);
        Assert.Null(_lock.TryAcquire("erp"));
        Assert.True(_lock.IsRunning("erp"));

        using (var other = _lock.TryAcquire("crm"))
        {
            Assert.NotNull(other);
        }

        first.Dispose();
        Assert.False(_lock.IsRunning("erp"));
        using var again = _lock.TryAcquire("erp");
        Assert.NotNull(again);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../x")]
    [InlineData("ERP")]
    [InlineData("a/b")]
    public void InvalidServerIdIsRejected(string id)
        => Assert.Throws<ArgumentException>(() => _lock.TryAcquire(id));
}
