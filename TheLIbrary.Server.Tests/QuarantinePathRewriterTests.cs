using Microsoft.EntityFrameworkCore;
using TheLibrary.Server.Data;
using TheLibrary.Server.Data.Models;
using TheLibrary.Server.Services.Sync;
using Xunit;

namespace TheLibrary.Server.Tests;

public class QuarantinePathRewriterTests
{
    [Fact]
    public async Task Moves_Scans_Checks_And_TextIndex_Rows_To_New_Paths()
    {
        await using var db = new LibraryDbContext(new DbContextOptionsBuilder<LibraryDbContext>()
            .UseInMemoryDatabase($"qrewrite-{Guid.NewGuid():N}").Options);
        const string oldPath = "/Books/Collection/__unknown/Some Folder/book.epub";
        const string newPath = "/Books/Collection/__unknown/book.epub";
        const string untouched = "/Books/Collection/__unknown/other.epub";
        db.BookContentScans.AddRange(
            new BookContentScan { Id = 1, FullPath = oldPath, Source = "untracked", Title = "Guess" },
            new BookContentScan { Id = 2, FullPath = untouched, Source = "untracked" });
        db.UnknownFileChecks.Add(new UnknownFileCheck { Id = 1, FullPath = oldPath });
        db.BookTextIndexes.Add(new BookTextIndex { Id = 1, FullPath = oldPath, Title = "t", Content = "c" });
        await db.SaveChangesAsync();

        var changed = await QuarantinePathRewriter.ApplyAsync(db,
            new Dictionary<string, string> { [oldPath] = newPath }, default);

        Assert.Equal(3, changed);
        Assert.Equal(newPath, (await db.BookContentScans.FindAsync(1))!.FullPath);
        Assert.Equal("Guess", (await db.BookContentScans.FindAsync(1))!.Title);
        Assert.Equal(untouched, (await db.BookContentScans.FindAsync(2))!.FullPath);
        Assert.Equal(newPath, (await db.UnknownFileChecks.SingleAsync()).FullPath);
        Assert.Equal(newPath, (await db.BookTextIndexes.SingleAsync()).FullPath);
    }
}
