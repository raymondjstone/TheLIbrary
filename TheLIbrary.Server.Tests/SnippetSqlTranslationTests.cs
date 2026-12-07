using Microsoft.EntityFrameworkCore;
using TheLibrary.Server.Data;
using Xunit;

namespace TheLibrary.Server.Tests;

// The search snippet window is cut in SQL (CHARINDEX/SUBSTRING). The in-memory
// provider evaluates it in C#, so check it actually translates for SQL Server.
public class SnippetSqlTranslationTests
{
    [Fact]
    public void Snippet_Window_Projection_Translates_For_SqlServer()
    {
        using var db = new LibraryDbContext(new DbContextOptionsBuilder<LibraryDbContext>()
            .UseSqlServer("Server=unused;Database=unused").Options);
        var anchor = "dragon";
        const int lead = 120, win = 400;
        var sql = db.BookTextIndexes
            .Select(ix => new
            {
                WinStart = ix.Content.IndexOf(anchor) > lead ? ix.Content.IndexOf(anchor) - lead : 0,
                Window = ix.Content.IndexOf(anchor) > lead
                    ? ix.Content.Substring(ix.Content.IndexOf(anchor) - lead,
                        ix.Content.Length - (ix.Content.IndexOf(anchor) - lead) < win
                            ? ix.Content.Length - (ix.Content.IndexOf(anchor) - lead) : win)
                    : ix.Content.Substring(0, ix.Content.Length < win ? ix.Content.Length : win),
            })
            .ToQueryString();
        Assert.Contains("CHARINDEX", sql);
        Assert.Contains("SUBSTRING", sql);
    }
}
