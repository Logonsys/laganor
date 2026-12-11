using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Laganor.Persistence.Storage;

internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<LaganorDbContext>
{
    public LaganorDbContext CreateDbContext(string[] args)
    {
        var builder = new DbContextOptionsBuilder<LaganorDbContext>();
        SqliteConnectionSetup.Configure(builder, Path.Combine(Path.GetTempPath(), "laganor-design-time.db"), TimeSpan.FromSeconds(5));
        return new LaganorDbContext(builder.Options);
    }
}
