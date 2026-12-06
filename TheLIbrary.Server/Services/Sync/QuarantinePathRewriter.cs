using Microsoft.EntityFrameworkCore;
using TheLibrary.Server.Data;

namespace TheLibrary.Server.Services.Sync;

// When quarantine files are moved (flattening a subfolder into the __unknown
// root, or migrating to a new quarantine folder), every path-keyed row that
// describes the FILE must follow it — not just LocalBookFiles. Content scans
// (front-matter / LLM guesses), integrity checks and the full-text index are all
// keyed by FullPath; left on the old path they became orphans that the stale
// prune deleted, so the moved file was re-scanned, re-checked, re-indexed and
// re-sent to the LLM (spending budget) as if it were new.
public static class QuarantinePathRewriter
{
    // Rewrites BookContentScans, UnknownFileChecks and BookTextIndexes rows whose
    // FullPath is a key of `rewrites` to the mapped new path, and saves. Returns
    // the number of rows changed. LocalBookFiles are the caller's job (callers
    // also adjust TitleFolder etc.).
    public static async Task<int> ApplyAsync(
        LibraryDbContext db, IReadOnlyDictionary<string, string> rewrites, CancellationToken ct)
    {
        if (rewrites.Count == 0) return 0;
        var changed = 0;

        // Chunk the IN-list: a flatten can move thousands of files and SQL Server
        // caps a statement at 2100 parameters.
        foreach (var chunk in rewrites.Keys.Chunk(1000))
        {
            var keys = chunk.ToList();

            foreach (var s in await db.BookContentScans.Where(x => keys.Contains(x.FullPath)).ToListAsync(ct))
                if (rewrites.TryGetValue(s.FullPath, out var to)) { s.FullPath = to; changed++; }

            foreach (var c in await db.UnknownFileChecks.Where(x => keys.Contains(x.FullPath)).ToListAsync(ct))
                if (rewrites.TryGetValue(c.FullPath, out var to)) { c.FullPath = to; changed++; }

            foreach (var t in await db.BookTextIndexes.Where(x => keys.Contains(x.FullPath)).ToListAsync(ct))
                if (rewrites.TryGetValue(t.FullPath, out var to)) { t.FullPath = to; changed++; }
        }

        if (changed > 0) await db.SaveChangesAsync(ct);
        return changed;
    }
}
