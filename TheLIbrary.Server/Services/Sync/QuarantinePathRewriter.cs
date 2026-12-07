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
    //
    // A row may already sit at a destination path — a stale leftover for a file
    // that used to live there (the prune hasn't run yet). It describes a file that
    // no longer exists, and BookTextIndexes.FullPath is unique, so it is deleted
    // (and saved) BEFORE the moving rows take the path; otherwise SaveChanges threw
    // a unique-key violation after the files had already moved.
    public static async Task<int> ApplyAsync(
        LibraryDbContext db, IReadOnlyDictionary<string, string> rewrites, CancellationToken ct)
    {
        if (rewrites.Count == 0) return 0;
        var changed = 0;

        changed += await RewriteAsync(db, db.BookContentScans, rewrites,
            (q, keys) => q.Where(x => keys.Contains(x.FullPath)), x => x.FullPath, (x, p) => x.FullPath = p, ct);
        changed += await RewriteAsync(db, db.UnknownFileChecks, rewrites,
            (q, keys) => q.Where(x => keys.Contains(x.FullPath)), x => x.FullPath, (x, p) => x.FullPath = p, ct);
        changed += await RewriteAsync(db, db.BookTextIndexes, rewrites,
            (q, keys) => q.Where(x => keys.Contains(x.FullPath)), x => x.FullPath, (x, p) => x.FullPath = p, ct);

        return changed;
    }

    private static async Task<int> RewriteAsync<T>(
        LibraryDbContext db, DbSet<T> set, IReadOnlyDictionary<string, string> rewrites,
        Func<IQueryable<T>, List<string>, IQueryable<T>> wherePathIn,
        Func<T, string> getPath, Action<T, string> setPath, CancellationToken ct) where T : class
    {
        // 1. Drop stale rows parked on a destination path (unless that row is
        //    itself moving away). Chunked: SQL Server caps a statement at 2100
        //    parameters and a flatten can move thousands of files.
        var stale = new List<T>();
        foreach (var chunk in rewrites.Values.Distinct(StringComparer.Ordinal).Chunk(1000))
            stale.AddRange((await wherePathIn(set, chunk.ToList()).ToListAsync(ct))
                .Where(x => !rewrites.ContainsKey(getPath(x))));
        if (stale.Count > 0)
        {
            set.RemoveRange(stale);
            await db.SaveChangesAsync(ct);
        }

        // 2. Move the rows that describe the moved files.
        var changed = 0;
        foreach (var chunk in rewrites.Keys.Chunk(1000))
            foreach (var x in await wherePathIn(set, chunk.ToList()).ToListAsync(ct))
                if (rewrites.TryGetValue(getPath(x), out var to)) { setPath(x, to); changed++; }
        if (changed > 0) await db.SaveChangesAsync(ct);
        return changed;
    }
}
