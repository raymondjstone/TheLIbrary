using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TheLibrary.Server.Controllers;
using TheLibrary.Server.Data;
using TheLibrary.Server.Data.Models;
using TheLibrary.Server.Tests.Infrastructure;
using Xunit;

namespace TheLibrary.Server.Tests;

[Collection("Integration")]
public class BackupRoundTripTests
{
    [Fact]
    public async Task Export_Includes_Only_Books_With_User_State_Or_Manual_Keys()
    {
        using var factory = new LibraryApiFactory();
        await SeedAsync(factory, db =>
        {
            db.Authors.Add(new Author { Id = 1, Name = "Author A", OpenLibraryKey = "OL1A" });
            db.Books.AddRange(
                new Book { Id = 10, AuthorId = 1, OpenLibraryWorkKey = "OL10W", Title = "Plain", NormalizedTitle = "plain" },
                new Book { Id = 11, AuthorId = 1, OpenLibraryWorkKey = "OL11W", Title = "Wanted", NormalizedTitle = "wanted", Wanted = true },
                new Book { Id = 12, AuthorId = 1, OpenLibraryWorkKey = "XX00000001W", Title = "Manual", NormalizedTitle = "manual" },
                new Book { Id = 13, AuthorId = 1, OpenLibraryWorkKey = "OL13W", Title = "Read", NormalizedTitle = "read", ReadStatus = ReadStatus.Read });
        });

        using var client = factory.CreateClient();
        var zipBytes = await client.GetByteArrayAsync("/api/backup/export");

        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(zipBytes));
        using var reader = new StreamReader(zip.GetEntry("books.json")!.Open());
        var booksJson = await reader.ReadToEndAsync();
        Assert.DoesNotContain("\"Plain\"", booksJson);
        Assert.Contains("\"Wanted\"", booksJson);
        Assert.Contains("\"Manual\"", booksJson);
        Assert.Contains("\"Read\"", booksJson);
    }

    [Fact]
    public async Task Import_Does_Not_Merge_Same_Name_Author_With_Different_OL_Key()
    {
        byte[] backup;
        using (var source = new LibraryApiFactory())
        {
            await SeedAsync(source, db =>
            {
                db.Authors.Add(new Author { Id = 1, Name = "Same Name", OpenLibraryKey = "OL1A", Priority = 2 });
                db.Books.Add(new Book { Id = 10, AuthorId = 1, OpenLibraryWorkKey = "OL10W", Title = "Wanted Work", NormalizedTitle = "wanted work", Wanted = true });
            });
            using var c = source.CreateClient();
            backup = await c.GetByteArrayAsync("/api/backup/export");
        }

        using var target = new LibraryApiFactory();
        await SeedAsync(target, db =>
            db.Authors.Add(new Author { Id = 5, Name = "Same Name", OpenLibraryKey = "OL2A", Priority = 0 }));

        using var client = target.CreateClient();
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(backup);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        form.Add(file, "file", "backup.zip");
        var response = await client.PostAsync("/api/backup/import", form);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var summary = await response.Content.ReadFromJsonAsync<BackupController.ImportSummary>();
        Assert.Equal(1, summary!.AuthorsCreated);
        Assert.Equal(1, summary.BooksCreated);

        using var scope = target.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LibraryDbContext>();
        var other = await db.Authors.SingleAsync(a => a.OpenLibraryKey == "OL2A");
        Assert.Equal(0, other.Priority); // untouched
        var restored = await db.Authors.SingleAsync(a => a.OpenLibraryKey == "OL1A");
        Assert.Equal(2, restored.Priority);
        Assert.True(await db.Books.AnyAsync(b => b.AuthorId == restored.Id && b.Wanted));
        Assert.False(await db.Books.AnyAsync(b => b.AuthorId == other.Id));
    }

    private static async Task<(byte[] Zip, string Text)> ExportWithKeyAsync(string? passphrase)
    {
        using var factory = new LibraryApiFactory();
        await SeedAsync(factory, db =>
        {
            foreach (var key in AppSettingKeys.Credentials)
                db.AppSettings.Add(new AppSetting { Key = key, Value = "secret-" + key });
            db.AppSettings.Add(new AppSetting { Key = AppSettingKeys.NewznabUrl, Value = "https://indexer.example" });
        });
        using var app = factory.WithWebHostBuilder(b => b.UseSetting("Backup:Passphrase", passphrase));
        using var client = app.CreateClient();
        var bytes = await client.GetByteArrayAsync("/api/backup/export");
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(bytes));
        var text = "";
        foreach (var e in zip.Entries)
        {
            using var r = new StreamReader(e.Open());
            text += await r.ReadToEndAsync();
        }
        return (bytes, text);
    }

    private static async Task<(BackupController.ImportSummary Summary, Dictionary<string, string> Settings)> ImportAsync(
        byte[] backup, string? passphrase)
    {
        using var factory = new LibraryApiFactory();
        await SeedAsync(factory, db => db.AppSettings.Add(new AppSetting { Key = AppSettingKeys.LlmApiKey, Value = "existing" }));
        using var app = factory.WithWebHostBuilder(b => b.UseSetting("Backup:Passphrase", passphrase));
        using var client = app.CreateClient();
        using var form = new MultipartFormDataContent { { new ByteArrayContent(backup), "file", "backup.zip" } };
        var response = await client.PostAsync("/api/backup/import", form);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LibraryDbContext>();
        return ((await response.Content.ReadFromJsonAsync<BackupController.ImportSummary>())!,
            await db.AppSettings.AsNoTracking().ToDictionaryAsync(s => s.Key, s => s.Value));
    }

    [Fact]
    public async Task Credentials_Are_Encrypted_And_Restore_With_The_Same_Passphrase()
    {
        var (zip, text) = await ExportWithKeyAsync("correct horse");
        Assert.DoesNotContain("secret-", text);
        Assert.Contains("https://indexer.example", text);

        var (summary, settings) = await ImportAsync(zip, "correct horse");
        Assert.Empty(summary.Warnings);
        Assert.All(AppSettingKeys.Credentials, k => Assert.Equal("secret-" + k, settings[k]));
    }

    [Theory]
    [InlineData("wrong")]
    [InlineData("")]
    public async Task Wrong_Or_Missing_Passphrase_Restores_The_Rest_And_Warns(string passphrase)
    {
        var (zip, _) = await ExportWithKeyAsync("correct horse");

        var (summary, settings) = await ImportAsync(zip, passphrase);
        Assert.Single(summary.Warnings);
        Assert.Equal("https://indexer.example", settings[AppSettingKeys.NewznabUrl]);
        Assert.Equal("existing", settings[AppSettingKeys.LlmApiKey]);
    }

    [Fact]
    public async Task Without_A_Passphrase_Plain_Backups_Round_Trip()
    {
        var (zip, _) = await ExportWithKeyAsync("");
        var (summary, settings) = await ImportAsync(zip, "set later");
        Assert.Empty(summary.Warnings);
        Assert.Equal("secret-LlmApiKey", settings[AppSettingKeys.LlmApiKey]);
    }

    private static async Task SeedAsync(LibraryApiFactory factory, Action<LibraryDbContext> seed)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LibraryDbContext>();
        seed(db);
        await db.SaveChangesAsync();
    }
}
