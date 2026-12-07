using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TheLibrary.Server.Controllers;
using TheLibrary.Server.Data;
using TheLibrary.Server.Data.Models;
using TheLibrary.Server.Tests.Infrastructure;
using Xunit;

namespace TheLibrary.Server.Tests;

[Collection("Integration")]
public class GoodreadsImportTests
{
    private const string Header = "Book Id,Title,Author,My Rating,Date Read,Exclusive Shelf,My Review\r\n";

    [Fact]
    public void Parser_Keeps_Rows_With_Multiline_Quoted_Reviews()
    {
        var csv = Header
            + "1,\"Alpha, Part One\",Writer A,5,2023/05/06,read,\"Loved it.\r\nSecond line, with comma.\r\n\"\"Quoted\"\"\"\r\n"
            + "2,Beta,Writer B,0,,to-read,\r\n";

        var rows = ImportController.ParseGoodreadsCsv(csv);

        Assert.Equal(2, rows.Count);
        Assert.Equal("Alpha, Part One", rows[0].Title);
        Assert.Equal("read", rows[0].Shelf);
        Assert.Equal(new DateTime(2023, 5, 6), rows[0].DateRead);
        Assert.Equal("Beta", rows[1].Title);
        Assert.Equal("to-read", rows[1].Shelf);
    }

    [Fact]
    public void Matching_Does_Not_Pick_Other_Authors_Same_Title_Book()
    {
        var books = new List<ImportController.GoodreadsCandidate>
        {
            new(10, "shared", "Writer A"),
            new(11, "shared", "Writer B"),
            new(12, "unique", "Writer B"),
        };
        var rows = new List<ImportController.GoodreadsRow>
        {
            new("Shared", "Somebody Else", "to-read", null, null), // ambiguous, no author match -> unmatched
            new("Shared", "Writer A", "read", new DateTime(2024, 1, 2), 5), // author match -> 10
            new("Unique", "Different Spelling", "to-read", null, null), // single candidate -> 12
        };

        var (toUpdate, matched, _, unmatched, _) = ImportController.MatchGoodreadsRows(rows, books);

        Assert.Equal(2, matched);
        Assert.Equal(1, unmatched);
        Assert.Equal(new[] { 10, 12 }, toUpdate.Keys.OrderBy(k => k).ToArray());
        Assert.Equal(ReadStatus.Read, toUpdate[10].Status);
        Assert.True(toUpdate[12].Wanted);
    }

    [Fact]
    public void Later_Row_Never_Lowers_Status_For_Same_Book()
    {
        var books = new List<ImportController.GoodreadsCandidate> { new(20, "book", "Writer A") };
        var rows = new List<ImportController.GoodreadsRow>
        {
            new("Book", "Writer A", "currently-reading", null, null),
            new("Book", "Writer A", "to-read", null, null),
        };

        var (toUpdate, matched, _, _, _) = ImportController.MatchGoodreadsRows(rows, books);

        Assert.Equal(1, matched);
        Assert.Equal(ReadStatus.Reading, toUpdate[20].Status);
        Assert.True(toUpdate[20].Wanted);
    }

    [Fact]
    public void Read_Row_After_ToRead_Is_Not_Left_Wanted()
    {
        var books = new List<ImportController.GoodreadsCandidate> { new(30, "book", "Writer A") };
        var rows = new List<ImportController.GoodreadsRow>
        {
            new("Book", "Writer A", "to-read", null, null),
            new("Book", "Writer A", "read", new DateTime(2024, 3, 4), 4),
        };

        var (toUpdate, _, _, _, _) = ImportController.MatchGoodreadsRows(rows, books);

        Assert.Equal(ReadStatus.Read, toUpdate[30].Status);
        Assert.False(toUpdate[30].Wanted);
    }
}
