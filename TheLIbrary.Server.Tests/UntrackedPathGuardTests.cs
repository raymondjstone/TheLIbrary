using TheLibrary.Server.Controllers;
using TheLibrary.Server.Services.Search;
using Xunit;

namespace TheLibrary.Server.Tests;

public class UntrackedPathGuardTests
{
    [Theory]
    [InlineData("Writer A", true)]
    [InlineData("Writer. A", true)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("a/../..", false)]
    [InlineData(@"..\x", false)]
    [InlineData(null, false)]
    public void Folder_Must_Be_A_Single_Name(string? folder, bool ok)
        => Assert.Equal(ok, AuthorsController.IsSingleFolderName(folder));

    [Fact]
    public void Snippet_Centres_On_First_Word_When_Phrase_Absent()
    {
        var window = new string('x', 150) + " dragon " + new string('y', 150);
        var s = FullTextSearchService.Snippet(window, "dragon castle", "dragon", moreBefore: true, moreAfter: true);
        Assert.Contains("dragon", s);
        Assert.StartsWith("…", s);
        Assert.EndsWith("…", s);
    }
}

public class FsPathContainmentTests
{
    [Theory]
    [InlineData("/Books/Collection", "/Books/Collection", true)]
    [InlineData("/Books/Collection/A/b.epub", "/Books/Collection", true)]
    [InlineData("/Books/Collection/A/b.epub", "/Books/Collection/", true)]
    [InlineData("/books/collection/A", "/Books/Collection", true)]
    [InlineData("/Books/Collection2/A", "/Books/Collection", false)]
    [InlineData("/Books", "/Books/Collection", false)]
    [InlineData("/Books/Collection/A", "", false)]
    [InlineData("/Books/Collection/../../etc/hosts", "/Books/Collection", false)]
    [InlineData("/Books/Collection/A/./b.epub", "/Books/Collection", false)]
    [InlineData(@"C:\Books\Collection\..\x.epub", @"C:\Books\Collection", false)]
    [InlineData("/Books/Collection/A..B/c.epub", "/Books/Collection", true)]
    public void IsUnderOrEqual_Respects_Separator_Boundary(string path, string root, bool expected)
        => Assert.Equal(expected, TheLibrary.Server.Services.IO.FsPath.IsUnderOrEqual(path, root));
}
