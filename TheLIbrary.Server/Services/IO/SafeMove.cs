namespace TheLibrary.Server.Services.IO;

// Move helpers that GUARANTEE the source is gone afterward.
//
// On the CIFS/NFS mounts this library lives on, File.Move / Directory.Move is a
// copy followed by an unlink, and that unlink can be deferred or silently fail —
// leaving the original behind. The next library scan then re-imports the orphan
// as a fresh row and the book reappears as a duplicate "with no new files added"
// (the recurring quarantine/duplicate resurrection bug). After the move, verify
// the destination exists and force-remove any lingering source. The cleanup is
// best-effort: it never throws, so a move that genuinely succeeded isn't reported
// as a failure. The move itself still throws on real errors for the caller.
public static class SafeMove
{
    // Source and destination at the same location (FsPath.SameLocation:
    // case-insensitive, normalised) never get the "lingering source" cleanup: on
    // the case-insensitive share a case-only rename leaves File.Exists(source)
    // true AFTER the move — it's the same file — so the cleanup would delete the
    // file that was just moved. ~30 callers use SafeMove directly, bypassing the
    // IFileSystem wrapper's guard, so the guard lives here too.
    //
    // An identical path is a no-op. A case-only rename ("book.epub" → "Book.epub")
    // is still attempted, so the disk matches the casing the caller records in the
    // DB; if the filesystem refuses it, it stays a no-op as before. `overwrite` is
    // honoured here too: on a case-sensitive filesystem the two names can be
    // different files, and a caller that asked to overwrite must get the overwrite.
    // Where they are the same file it makes no difference.
    public static void File(string source, string destination, bool overwrite = false)
    {
        if (FsPath.SameLocation(source, destination))
        {
            CaseOnlyRename(source, destination, isDirectory: false, overwrite);
            return;
        }
        System.IO.File.Move(source, destination, overwrite);
        if (System.IO.File.Exists(source) && System.IO.File.Exists(destination))
        {
            try { System.IO.File.Delete(source); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public static void Directory(string source, string destination)
    {
        if (FsPath.SameLocation(source, destination))
        {
            CaseOnlyRename(source, destination, isDirectory: true);
            return;
        }
        System.IO.Directory.Move(source, destination);
        if (System.IO.Directory.Exists(source) && System.IO.Directory.Exists(destination))
        {
            try { System.IO.Directory.Delete(source, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // Renames when the paths differ only by case. Never deletes anything, except that
    // a file move with overwrite replaces a distinct destination file.
    private static void CaseOnlyRename(string source, string destination, bool isDirectory, bool overwrite = false)
    {
        string Norm(string p)
        {
            try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)); }
            catch { return p; }
        }
        var from = Norm(source);
        var to = Norm(destination);
        if (string.Equals(from, to, StringComparison.Ordinal)) return;
        try
        {
            if (isDirectory) System.IO.Directory.Move(from, to);
            else System.IO.File.Move(from, to, overwrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The filesystem won't do a case-only rename — leave it, as before.
        }
    }
}
