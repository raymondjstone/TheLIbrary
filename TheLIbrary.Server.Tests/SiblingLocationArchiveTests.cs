using Xunit;
using Microsoft.Extensions.Logging.Abstractions;
using TheLibrary.Server.Data.Models;
using TheLibrary.Server.Services.Sync;
using TheLibrary.Server.Tests.Infrastructure;

namespace TheLibrary.Server.Tests;

// Two library locations where one's path is a prefix of the other's
// ("/Books/Collection" and "/Books/Collection2"). A bare StartsWith matched a
// Collection2 file to the Collection root, so its "relative" path came out as
// "2/Author/x.epub" and the archive move crossed into the wrong location.
public class SiblingLocationArchiveTests
{
    [Fact]
    public async Task Archive_Uses_The_Files_Own_Location_Not_A_Prefix_Sibling()
    {
        var fs = new FakeFileSystem();
        const string src = "/Books/Collection2/Author A/Title B.epub";
        fs.ExistingFiles.Add(src);
        var file = new LocalBookFile { Id = 1, FullPath = src };

        var ok = await DuplicateFileArchiver.ArchiveAsync(
            file, "__archive", ["/Books/Collection", "/Books/Collection2"],
            fs, NullLogger.Instance, CancellationToken.None);

        Assert.True(ok);
        Assert.Equal("/Books/Collection2/__archive/Author A/Title B.epub", file.FullPath);
    }
}
