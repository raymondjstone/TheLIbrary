using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using TheLibrary.Server.Controllers;
using TheLibrary.Server.Data;
using TheLibrary.Server.Data.Models;
using TheLibrary.Server.Tests.Infrastructure;
using Xunit;

namespace TheLibrary.Server.Tests;

// Regression tests for the OPDS author feed 500, OPDS author paging, by-genre
// substring over-match, and the projected /api/books/series rewrite.
[Collection("Integration")]
public class AuditFixesIntegrationTests
{
    [Fact]
    public async Task Api_Json_Is_Compressed_When_Client_Accepts_Gzip()
    {
        using var factory = new LibraryApiFactory();
        await SeedAsync(factory, db =>
        {
            db.Authors.Add(new Author { Id = 1, Name = "Author A", Status = AuthorStatus.Active });
            for (var i = 0; i < 50; i++)
                db.Books.Add(new Book { Id = 100 + i, AuthorId = 1, OpenLibraryWorkKey = $"OL{i}W", Title = $"Work {i}", NormalizedTitle = $"work {i}" });
        });

        using var client = factory.CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/authors/1");
        req.Headers.AcceptEncoding.ParseAdd("gzip");
        var response = await client.SendAsync(req);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("gzip", response.Content.Headers.ContentEncoding);
    }

    [Fact]
    public async Task Opds_AuthorFeed_Returns_Atom_Not_500()
    {
        using var factory = new LibraryApiFactory();
        await SeedAsync(factory, db =>
        {
            db.Authors.Add(new Author { Id = 1, Name = "Author A", Status = AuthorStatus.Active });
            db.Books.Add(new Book { Id = 10, AuthorId = 1, OpenLibraryWorkKey = "OL1W", Title = "Work One", NormalizedTitle = "work one" });
        });

        using var client = factory.CreateClient();
        var response = await client.GetAsync("/opds/authors/1.xml");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("application/atom+xml", response.Content.Headers.ContentType!.ToString());
        Assert.Contains("Work One", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Opds_Authors_Is_Paged_And_Skips_Authors_Without_Works()
    {
        using var factory = new LibraryApiFactory();
        await SeedAsync(factory, db =>
        {
            for (int i = 1; i <= 101; i++)
            {
                db.Authors.Add(new Author { Id = i, Name = $"Author {i:D3}", Status = AuthorStatus.Active });
                db.Books.Add(new Book { Id = 1000 + i, AuthorId = i, OpenLibraryWorkKey = $"OL{i}W", Title = $"W{i}", NormalizedTitle = $"w{i}" });
            }
            db.Authors.Add(new Author { Id = 500, Name = "Author 000 Empty", Status = AuthorStatus.Active });
        });

        using var client = factory.CreateClient();
        var page1 = await client.GetStringAsync("/opds/authors.xml");
        var page2 = await client.GetStringAsync("/opds/authors.xml?page=2");

        Assert.DoesNotContain("Author 000 Empty", page1);
        Assert.Contains("rel=\"next\"", page1);
        Assert.Contains("Author 101", page2);
        Assert.Contains("rel=\"previous\"", page2);
        Assert.DoesNotContain("rel=\"next\"", page2);
    }

    [Fact]
    public async Task ByGenre_Matches_Whole_Tags_Only()
    {
        using var factory = new LibraryApiFactory();
        await SeedAsync(factory, db =>
        {
            db.Authors.Add(new Author { Id = 1, Name = "Author" });
            db.Books.AddRange(
                new Book { Id = 10, AuthorId = 1, OpenLibraryWorkKey = "OL1W", Title = "Exact", NormalizedTitle = "exact", Subjects = "History;Fiction" },
                new Book { Id = 11, AuthorId = 1, OpenLibraryWorkKey = "OL2W", Title = "Substring", NormalizedTitle = "substring", Subjects = "Science Fiction" });
        });

        using var client = factory.CreateClient();
        var rows = await client.GetFromJsonAsync<List<CollectionsController.BookRow>>("/api/books/by-genre?genre=Fiction");

        Assert.NotNull(rows);
        Assert.Equal(new[] { 10 }, rows!.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task AllSeries_Projects_Books_Ownership_And_Parent()
    {
        using var factory = new LibraryApiFactory();
        await SeedAsync(factory, db =>
        {
            db.Authors.Add(new Author { Id = 1, Name = "Author" });
            db.Series.AddRange(
                new Series { Id = 1, Name = "Parent", NormalizedName = "parent", PrimaryAuthorId = 1 },
                new Series { Id = 2, Name = "Child", NormalizedName = "child", ParentSeriesId = 1 });
            db.Books.AddRange(
                new Book { Id = 10, AuthorId = 1, SeriesId = 2, SeriesPosition = "1", OpenLibraryWorkKey = "OL1W", Title = "One", NormalizedTitle = "one", ManuallyOwned = true },
                new Book { Id = 11, AuthorId = 1, SeriesId = 2, SeriesPosition = "2", OpenLibraryWorkKey = "OL2W", Title = "Two", NormalizedTitle = "two" },
                new Book { Id = 12, AuthorId = 1, SeriesId = 2, SeriesPosition = "3", OpenLibraryWorkKey = "OL3W", Title = "Three", NormalizedTitle = "three", ManuallyOwned = true });
        });

        using var client = factory.CreateClient();
        var all = await client.GetFromJsonAsync<List<BooksController.SeriesEntry>>("/api/books/series");

        var child = Assert.Single(all!, s => s.Id == 2);
        Assert.Equal("Parent", child.ParentSeriesName);
        Assert.Equal(new[] { 10, 11, 12 }, child.Books.Select(b => b.Id).ToArray());
        Assert.Equal(2, child.OwnedCount);
        Assert.True(child.GapsInSequence);
        Assert.Equal("Author", Assert.Single(all!, s => s.Id == 1).PrimaryAuthorName);
    }

    [Fact]
    public async Task FilePreview_Serves_Non_Ascii_File_Names()
    {
        var root = Path.Combine(Path.GetTempPath(), "lib-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "Café ‘Test’.txt");
        await File.WriteAllTextAsync(file, "hello");
        try
        {
            using var factory = new LibraryApiFactory();
            await SeedAsync(factory, db =>
            {
                db.LibraryLocations.Add(new LibraryLocation { Path = root, Enabled = true });
                db.LocalBookFiles.Add(new LocalBookFile { Id = 1, FullPath = file, AuthorFolder = "a", TitleFolder = "t" });
            });

            using var client = factory.CreateClient();
            var response = await client.GetAsync("/api/files/1/preview?format=txt");

            Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            Assert.Equal("hello", await response.Content.ReadAsStringAsync());
            Assert.Equal("Café ‘Test’.txt", response.Content.Headers.ContentDisposition!.FileNameStar);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Feeds_Strip_Xml_Illegal_Control_Characters()
    {
        using var factory = new LibraryApiFactory();
        await SeedAsync(factory, db =>
        {
            db.Authors.Add(new Author { Id = 1, Name = "Author A", Status = AuthorStatus.Active, Priority = 1 });
            db.Books.Add(new Book
            {
                Id = 10, AuthorId = 1, OpenLibraryWorkKey = "OL1W", Title = "BadTitle", NormalizedTitle = "badtitle",
                Subjects = "Fiction;History", FirstPublishYear = DateTime.UtcNow.Year,
            });
        });

        using var client = factory.CreateClient();
        var opds = await client.GetAsync("/opds/authors/1.xml");
        var rss = await client.GetAsync("/rss/recent.xml");

        Assert.True(opds.StatusCode == HttpStatusCode.OK, await opds.Content.ReadAsStringAsync());
        Assert.Contains("BadTitle", await opds.Content.ReadAsStringAsync());
        Assert.Contains("term=\"Fiction\"", await opds.Content.ReadAsStringAsync());
        Assert.True(rss.StatusCode == HttpStatusCode.OK, await rss.Content.ReadAsStringAsync());
        var rssBody = await rss.Content.ReadAsStringAsync();
        Assert.Contains("BadTitle", rssBody);
        Assert.Contains("<dc:creator>Author A</dc:creator>", rssBody);
    }

    [Fact]
    public async Task Wanted_List_Excludes_Owned_And_Suppressed_Books()
    {
        using var factory = new LibraryApiFactory();
        await SeedAsync(factory, db =>
        {
            db.Authors.Add(new Author { Id = 1, Name = "Author" });
            db.Books.AddRange(
                new Book { Id = 10, AuthorId = 1, OpenLibraryWorkKey = "OL1W", Title = "Still Wanted", NormalizedTitle = "still wanted", Wanted = true },
                new Book { Id = 11, AuthorId = 1, OpenLibraryWorkKey = "OL2W", Title = "Bought", NormalizedTitle = "bought", Wanted = true, ManuallyOwned = true },
                new Book { Id = 12, AuthorId = 1, OpenLibraryWorkKey = "OL3W", Title = "Suppressed", NormalizedTitle = "suppressed", Wanted = true, Suppressed = true },
                new Book { Id = 13, AuthorId = 1, OpenLibraryWorkKey = "OL4W", Title = "On Disk", NormalizedTitle = "on disk", Wanted = true });
            db.LocalBookFiles.Add(new LocalBookFile { Id = 1, BookId = 13, AuthorId = 1, AuthorFolder = "a", TitleFolder = "t", FullPath = "/x/a/t.epub" });
        });

        using var client = factory.CreateClient();
        var groups = await client.GetFromJsonAsync<List<BooksController.WantedAuthorGroup>>("/api/books/wanted");
        var stats = await client.GetFromJsonAsync<StatsController.LibraryStats>("/api/stats");

        Assert.Equal(new[] { 10 }, groups!.SelectMany(g => g.Books).Select(b => b.Id).ToArray());
        Assert.Equal(1, stats!.WantedBooks);
    }

    [Fact]
    public void UtcConverter_Writes_Unspecified_Timestamps_With_Z()
    {
        var opts = new System.Text.Json.JsonSerializerOptions();
        opts.Converters.Add(new TheLibrary.Server.Infrastructure.UtcDateTimeJsonConverter());
        var unspecified = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Unspecified);

        Assert.Equal("\"2026-07-01T12:00:00Z\"", System.Text.Json.JsonSerializer.Serialize(unspecified, opts));
        Assert.Equal("{\"V\":\"2026-07-01T12:00:00Z\"}", System.Text.Json.JsonSerializer.Serialize(new { V = (DateTime?)unspecified }, opts));
        Assert.Equal("null", System.Text.Json.JsonSerializer.Serialize((DateTime?)null, opts));
    }

    private static async Task SeedAsync(LibraryApiFactory factory, Action<LibraryDbContext> seed)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LibraryDbContext>();
        seed(db);
        await db.SaveChangesAsync();
    }
}
