using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TheLibrary.Server.Data;
using TheLibrary.Server.Data.Models;
using TheLibrary.Server.Services.Scheduling;
using TheLibrary.Server.Services.Sync;
using Xunit;

namespace TheLibrary.Server.Tests;

public class ReviewUnapplicableScansServiceTests
{
    private static (ReviewUnapplicableScansService Sut, Func<LibraryDbContext> Ctx) Build(string dbName)
    {
        var services = new ServiceCollection();
        services.AddDbContext<LibraryDbContext>(opt => opt.UseInMemoryDatabase(dbName));
        var provider = services.BuildServiceProvider();
        var sut = new ReviewUnapplicableScansService(
            provider.GetRequiredService<IServiceScopeFactory>(), new BackgroundTaskCoordinator(),
            NullLogger<ReviewUnapplicableScansService>.Instance);
        return (sut, () => new LibraryDbContext(
            new DbContextOptionsBuilder<LibraryDbContext>().UseInMemoryDatabase(dbName).Options));
    }

    private static void SeedScan(LibraryDbContext db, int id, string title)
    {
        var path = $"/lib/Writer A/file{id}.epub";
        db.LocalBookFiles.Add(new LocalBookFile { Id = id, AuthorId = 1, AuthorFolder = "Writer A", FullPath = path, ModifiedAt = DateTime.UtcNow });
        db.BookContentScans.Add(new BookContentScan { Id = id, FullPath = path, Source = "library", AuthorId = 1, Title = title, ScannedAt = DateTime.UtcNow });
    }

    // Every dismissal in a run must persist. The loop used to Clear() the change
    // tracker after the first one, detaching the rest of the batch, so later
    // `Reviewed = true` changes were silently lost.
    [Fact]
    public async Task All_Dismissals_In_One_Run_Are_Saved()
    {
        var name = "review-dismiss-" + Guid.NewGuid().ToString("N");
        var (sut, ctx) = Build(name);
        await using (var db = ctx())
        {
            db.Authors.Add(new Author { Id = 1, Name = "Writer A" });
            db.Books.Add(new Book { Id = 50, AuthorId = 1, OpenLibraryWorkKey = "OL50W", Title = "Known Story", NormalizedTitle = "known story" });
            SeedScan(db, 1, "Unrelated One");
            SeedScan(db, 2, "Unrelated Two");
            SeedScan(db, 3, "Unrelated Three");
            await db.SaveChangesAsync();
        }

        var result = await sut.RunForTestsAsync(CancellationToken.None);

        Assert.Equal(3, result.Reviewed);
        await using var check = ctx();
        Assert.True(await check.BookContentScans.AllAsync(s => s.Reviewed));
    }

    // Rows the job leaves alone (they match a known book) stay unreviewed; the
    // next run must move past them instead of re-checking the same first batch.
    [Fact]
    public async Task Cursor_Advances_Past_Left_Alone_Rows_And_Wraps()
    {
        var name = "review-cursor-" + Guid.NewGuid().ToString("N");
        var (sut, ctx) = Build(name);
        await using (var db = ctx())
        {
            db.Authors.Add(new Author { Id = 1, Name = "Writer A" });
            db.Books.Add(new Book { Id = 50, AuthorId = 1, OpenLibraryWorkKey = "OL50W", Title = "Known Story", NormalizedTitle = "known story" });
            SeedScan(db, 1, "Known Story");
            SeedScan(db, 2, "Known Story");
            SeedScan(db, 3, "Known Story");
            db.AppSettings.Add(new AppSetting { Key = AppSettingKeys.ReviewUnapplicableScansMaxPerRun, Value = "2" });
            await db.SaveChangesAsync();
        }

        async Task<string?> Cursor()
        {
            await using var db = ctx();
            return (await db.AppSettings.FirstOrDefaultAsync(s => s.Key == AppSettingKeys.ReviewUnapplicableScansCursor))?.Value;
        }

        await sut.RunForTestsAsync(CancellationToken.None);
        Assert.Equal("2", await Cursor());   // checked ids 1-2, continue after 2

        await sut.RunForTestsAsync(CancellationToken.None);
        Assert.Equal("0", await Cursor());   // checked id 3 (short batch) → wrap

        await using var check = ctx();
        Assert.False(await check.BookContentScans.AnyAsync(s => s.Reviewed));
    }
}
