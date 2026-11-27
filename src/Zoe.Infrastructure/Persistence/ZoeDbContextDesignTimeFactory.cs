using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Zoe.Infrastructure.Persistence;

public sealed class ZoeDbContextDesignTimeFactory : IDesignTimeDbContextFactory<ZoeDbContext>
{
    public ZoeDbContext CreateDbContext(string[] args)
    {
        var databasePath = Path.Combine(Path.GetTempPath(), "zoe-design-time.db");
        var options = new DbContextOptionsBuilder<ZoeDbContext>()
            .UseSqlite($"Data Source={databasePath}")
            .Options;

        return new ZoeDbContext(options);
    }
}
