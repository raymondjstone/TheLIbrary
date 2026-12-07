using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using TheLibrary.Server.Data;
using TheLibrary.Server.Data.Models;
using TheLibrary.Server.Services.Sync;
using Xunit;

namespace TheLibrary.Server.Tests;

public class SyncUnexcludeTests
{
    [Fact]
    public async Task Unexcludes_Only_Authors_With_Real_NonArchived_Files()
    {
        await using var db = new LibraryDbContext(new DbContextOptionsBuilder<LibraryDbContext>()
            .UseInMemoryDatabase($"unexclude-{Guid.NewGuid():N}").Options);
        db.Authors.AddRange(
            new Author { Id = 1, Name = "Has File", Status = AuthorStatus.Excluded, ExclusionReason = "No English works returned by OpenLibrary" },
            new Author { Id = 2, Name = "Folder Pointer Only", Status = AuthorStatus.Excluded, ExclusionReason = "x" },
            new Author { Id = 3, Name = "Archived Only", Status = AuthorStatus.Excluded, ExclusionReason = "x" },
            new Author { Id = 4, Name = "No Files", Status = AuthorStatus.Excluded, ExclusionReason = "x" });
        db.LocalBookFiles.AddRange(
            new LocalBookFile { Id = 1, AuthorId = 1, AuthorFolder = "Has. File", TitleFolder = "Book", FullPath = "/Books/Collection/Has. File/Book.epub" },
            new LocalBookFile { Id = 2, AuthorId = 2, AuthorFolder = "Folder Pointer Only", TitleFolder = "", FullPath = "/Books/Collection/Folder Pointer Only" },
            new LocalBookFile { Id = 3, AuthorId = 3, AuthorFolder = "Archived Only", TitleFolder = "Book", FullPath = "/Books/Collection/__archive/Archived Only/Book.epub" });
        await db.SaveChangesAsync();

        var healed = await SyncService.UnexcludeAuthorsWithFilesAsync(db, NullLogger.Instance, default);

        Assert.Equal(1, healed);
        var byId = await db.Authors.ToDictionaryAsync(a => a.Id);
        Assert.Equal(AuthorStatus.Active, byId[1].Status);
        Assert.Null(byId[1].ExclusionReason);
        Assert.Equal(AuthorStatus.Excluded, byId[2].Status);
        Assert.Equal(AuthorStatus.Excluded, byId[3].Status);
        Assert.Equal(AuthorStatus.Excluded, byId[4].Status);
    }

    [Fact]
    public async Task Unblacklists_Authors_Whose_Files_Are_On_Disk()
    {
        await using var db = new LibraryDbContext(new DbContextOptionsBuilder<LibraryDbContext>()
            .UseInMemoryDatabase($"unblacklist-{Guid.NewGuid():N}").Options);
        db.Authors.AddRange(
            new Author { Id = 1, Name = "Writer A", Status = AuthorStatus.Active },
            new Author { Id = 2, Name = "Writer B", Status = AuthorStatus.Active });
        db.LocalBookFiles.Add(new LocalBookFile { Id = 1, AuthorId = 1, AuthorFolder = "Writer. A", TitleFolder = "Book", FullPath = "/Books/Collection/Writer. A/Book.epub" });
        db.AuthorBlacklist.AddRange(
            new AuthorBlacklist { Id = 1, Name = "Writer A", NormalizedName = TitleNormalizer.NormalizeAuthor("Writer A") },
            new AuthorBlacklist { Id = 2, Name = "Writer B", NormalizedName = TitleNormalizer.NormalizeAuthor("Writer B") });
        await db.SaveChangesAsync();

        await SyncService.UnexcludeAuthorsWithFilesAsync(db, NullLogger.Instance, default);

        Assert.Equal("Writer B", (await db.AuthorBlacklist.SingleAsync()).Name);
    }
}
