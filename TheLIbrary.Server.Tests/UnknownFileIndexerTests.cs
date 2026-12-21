using Microsoft.EntityFrameworkCore;
using TheLibrary.Server.Data;
using TheLibrary.Server.Data.Models;
using TheLibrary.Server.Services.Calibre;
using Xunit;

namespace TheLibrary.Server.Tests;

public class UnknownFileIndexerTests
{
    // With every quarantine root missing (share not mounted, or a host that can't
    // see it) the rescan must keep the existing index, not wipe it: the old code
    // deleted every UnknownFiles row and inserted nothing.
    [Fact]
    public async Task All_Roots_Missing_Keeps_The_Existing_Index()
    {
        var name = "unknown-idx-" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<LibraryDbContext>().UseInMemoryDatabase(name).Options;
        var missingRoot = Path.Combine(Path.GetTempPath(), "tl-missing-" + Guid.NewGuid().ToString("N"));
        await using (var seed = new LibraryDbContext(options))
        {
            seed.UnknownFiles.Add(new UnknownFile
            {
                FullPath = Path.Combine(missingRoot, "__unknown", "loose.epub"),
                FileName = "loose.epub", ModifiedAt = DateTime.UtcNow, ScannedAt = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        await using var db = new LibraryDbContext(options);
        var result = await UnknownFileIndexer.RescanAsync(db, new[] { missingRoot }, CancellationToken.None);

        Assert.Single(result.RootsMissing);
        Assert.Equal(0, result.Removed);
        Assert.Equal(1, result.Total);
        Assert.Equal(1, await db.UnknownFiles.CountAsync());
    }
}
