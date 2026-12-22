using Microsoft.EntityFrameworkCore;
using TheLibrary.Server.Data;
using Xunit;

namespace TheLibrary.Server.Tests;

public class MigrationSnapshotTests
{
    // Startup calls MigrateAsync, which throws when the model differs from the last
    // migration's snapshot: after a model change without a migration, or an EF Core
    // upgrade that changes conventions. Compares metadata only; never connects.
    [Fact]
    public void Model_Matches_The_Migrations_Snapshot()
    {
        var options = new DbContextOptionsBuilder<LibraryDbContext>()
            .UseSqlServer("Server=unused;Database=unused")
            .Options;
        using var db = new LibraryDbContext(options);

        Assert.False(db.Database.HasPendingModelChanges());
    }
}
