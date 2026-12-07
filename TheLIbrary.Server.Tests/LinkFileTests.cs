using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TheLibrary.Server.Controllers;
using TheLibrary.Server.Data;
using TheLibrary.Server.Data.Models;
using TheLibrary.Server.Services.IO;
using TheLibrary.Server.Services.Sync;
using Xunit;

namespace TheLibrary.Server.Tests;

public class LinkFileTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), $"linkfile-{Guid.NewGuid():N}");
    public void Dispose() { try { Directory.Delete(_tmp, recursive: true); } catch { } }

    private static LibraryDbContext CreateDb() => new(new DbContextOptionsBuilder<LibraryDbContext>()
        .UseInMemoryDatabase($"linkfile-{Guid.NewGuid():N}").Options);

    private (BooksController Sut, LibraryDbContext Db, string Lib) Setup()
    {
        var lib = Path.Combine(_tmp, "Collection");
        Directory.CreateDirectory(lib);
        var db = CreateDb();
        db.LibraryLocations.Add(new LibraryLocation { Id = 1, Path = lib, IsPrimary = true, Enabled = true, Label = "L", CreatedAt = DateTime.UtcNow });
        db.Authors.Add(new Author { Id = 1, Name = "Writer A", CalibreFolderName = "Writer, A" });
        db.Books.Add(new Book { Id = 10, AuthorId = 1, OpenLibraryWorkKey = "OL10W", Title = "The Sample Book", NormalizedTitle = "sample book" });
        db.SaveChanges();
        var fs = new SystemFileSystem();
        var sut = new BooksController(db, httpFactory: null!, fs, new UntrackedAuthorAssigner(db, null!, fs));
        return (sut, db, lib);
    }

    [Fact]
    public async Task Rejects_A_Path_Outside_The_Library()
    {
        var (sut, db, _) = Setup();
        var outside = Path.Combine(_tmp, "Elsewhere", "x.epub");
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        await File.WriteAllTextAsync(outside, "x");

        var result = await sut.LinkFile(10, new BooksController.LinkFileRequest(null, outside, true), default);

        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.True(File.Exists(outside));
        Assert.Empty(db.LocalBookFiles);
    }

    [Fact]
    public async Task Move_Files_Into_The_Authors_Existing_Folder_With_A_Stem_TitleFolder()
    {
        var (sut, db, lib) = Setup();
        var src = Path.Combine(lib, "__unknown", "sample.epub");
        Directory.CreateDirectory(Path.GetDirectoryName(src)!);
        await File.WriteAllTextAsync(src, "x");

        var result = await sut.LinkFile(10, new BooksController.LinkFileRequest(null, src, true), default);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var body = Assert.IsType<BooksController.LinkFileResult>(ok.Value);
        Assert.True(body.Moved);
        Assert.Equal(Path.Combine(lib, "Writer, A", "sample.epub"), body.FinalPath);
        Assert.True(File.Exists(body.FinalPath));
        var row = await db.LocalBookFiles.SingleAsync();
        Assert.Equal("Writer, A", row.AuthorFolder);
        Assert.Equal("sample", row.TitleFolder);
    }
}
