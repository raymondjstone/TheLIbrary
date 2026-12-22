using System.Diagnostics;
using TheLibrary.Server.Services.IO;
using Xunit;

namespace TheLibrary.Server.Tests;

public sealed class SafeMoveTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("safemove-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string At(string name) => Path.Combine(_dir, name);

    private string[] Names() => Directory.GetFiles(_dir).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToArray();

    private bool IsCaseSensitive()
    {
        var probe = At("probe");
        File.WriteAllText(probe, "");
        var sensitive = !File.Exists(At("PROBE"));
        File.Delete(probe);
        return sensitive;
    }

    // NTFS supports case sensitivity per directory, so this can run on Windows too
    // (where the machine allows switching it on).
    private bool TryMakeCaseSensitive()
    {
        if (IsCaseSensitive()) return true;
        if (!OperatingSystem.IsWindows()) return false;
        using var p = Process.Start(new ProcessStartInfo("fsutil", ["file", "setCaseSensitiveInfo", _dir, "enable"])
        {
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        })!;
        p.WaitForExit();
        return IsCaseSensitive();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Case_Only_Rename_Keeps_The_File(bool overwrite)
    {
        File.WriteAllText(At("book.epub"), "contents");

        SafeMove.File(At("book.epub"), At("Book.epub"), overwrite);

        Assert.Equal(["Book.epub"], Names());
        Assert.Equal("contents", File.ReadAllText(At("Book.epub")));
    }

    [Fact]
    public void Case_Only_Paths_Honour_Overwrite_When_They_Are_Different_Files()
    {
        Assert.SkipUnless(TryMakeCaseSensitive(), "needs a case-sensitive directory");
        File.WriteAllText(At("book.epub"), "new");
        File.WriteAllText(At("Book.epub"), "old");

        // Without overwrite neither file is lost.
        SafeMove.File(At("book.epub"), At("Book.epub"));
        Assert.Equal(["Book.epub", "book.epub"], Names());
        Assert.Equal("old", File.ReadAllText(At("Book.epub")));

        SafeMove.File(At("book.epub"), At("Book.epub"), overwrite: true);
        Assert.Equal(["Book.epub"], Names());
        Assert.Equal("new", File.ReadAllText(At("Book.epub")));
    }
}
