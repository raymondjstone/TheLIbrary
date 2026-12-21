using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TheLibrary.Server.Data;
using TheLibrary.Server.Data.Models;
using TheLibrary.Server.Services.Calibre;
using TheLibrary.Server.Services.IO;
using TheLibrary.Server.Services.OpenLibrary;
using TheLibrary.Server.Services.Sync;

namespace TheLibrary.Server.Controllers;

// Review surface for the content-scan results (BookContentScan): the author /
// title / series guessed from each unmatched-or-untracked file's front matter,
// so the user can confirm whether the determination is correct before anything
// acts on it.
[ApiController]
[Route("api/identified")]
public class IdentifiedController : ControllerBase
{
    private readonly LibraryDbContext _db;
    private readonly ILogger<IdentifiedController> _log;

    public IdentifiedController(LibraryDbContext db, ILogger<IdentifiedController> log)
    {
        _db = db;
        _log = log;
    }

    // Confidence floor for fuzzily linking a catalogue title to an owned book.
    // Both sides are already normalized (articles/punctuation stripped), so this
    // only needs to absorb small spelling/subtitle differences — kept high to
    // avoid wrongly pulling an unrelated book into a series.
    private const double CatalogFuzzyFloor = 0.88;

    public sealed record SeriesListingRow(string Series, string? Genre, IReadOnlyList<string> Titles);

    public sealed record IdentifiedRow(
        int Id,
        int? FileId,            // LocalBookFile id when the path is a tracked file (for preview)
        // The book this file is ALREADY matched to (null when unmatched). When set,
        // the file's title is settled — the guess must never overwrite it — so the
        // client hides the Apply action and shows MatchedTitle (the real linked
        // book's title) instead of the front-matter guess.
        int? BookId,
        string? MatchedTitle,
        string Path,
        string? Format,
        string Source,
        int? AuthorId,
        string? LinkedAuthorName,
        // The author's CURRENT folder name on disk (falls back to their display
        // name when no folder name is recorded) — the ground truth for "which
        // author bucket this tracked file actually sits under right now" (the
        // link is folder-driven, and Author.Name can drift from the folder after
        // a rename). Null for untracked rows. Used to group the Tracked section by
        // the real, current folder rather than a possibly-stale display name.
        string? AuthorFolderName,
        string? Isbn,
        string? Title,
        string? Author,
        string? Series,
        string? SeriesPosition,
        IReadOnlyList<string> AlsoBy,
        IReadOnlyList<SeriesListingRow> SeriesCatalog,
        DateTime ScannedAt,
        // Where this row's ISBN guess stands, computed server-side from the
        // ALREADY-CACHED IsbnResolutions table (no live OpenLibrary calls) — see
        // ResolveIsbnStatus. Every ISBN-bearing unmatched row lands in exactly ONE
        // of the three buckets (no silent 4th "excluded" state):
        //   "waiting"  — Apply has nothing to use yet, for any reason: never
        //                attempted, a confirmed miss (no source had it), or a
        //                fallback-provider title with no OpenLibrary work key.
        //   "matched"  — resolved to a work whose author agrees (or is unconfirmed).
        //   "reassign" — resolved to a work by a DIFFERENT author.
        // Null only when not applicable at all: no ISBN, or already matched to a book.
        string? IsbnStatus = null);

    // Tracked section page size — kept fixed so a caller can't request a huge page
    // and blow the same OL/response-size budget this cap always protected.
    public const int TrackedPageSize = 100;

    public sealed record IdentifiedListResult(
        IReadOnlyList<IdentifiedRow> Rows,
        int TrackedTotal,
        int TrackedPage,
        int TrackedPageSize,
        int TrackedPageCount);

    /// <summary>
    /// Unreviewed content-scan guesses that found something, newest first.
    /// Optional ?authorId filter. Optional ?isbnStatus=waiting|matched|reassign
    /// filters to that ISBN-resolution bucket BEFORE paging (see
    /// ComputeIsbnStatusMatchIdsAsync) — otherwise, on a large tracked backlog,
    /// the filter would only ever see whichever ~100 rows land on the current
    /// newest-scanned-first page, most of which may not even carry an ISBN. The
    /// tracked section is paged (100/page, ?trackedPage=0-based); untracked is
    /// returned in full. GET /api/identified
    /// </summary>
    [HttpGet]
    public async Task<IdentifiedListResult> Get(
        [FromQuery] int? authorId = null, [FromQuery] bool starredOnly = false,
        [FromQuery] int trackedPage = 0, [FromQuery] string? isbnStatus = null, CancellationToken ct = default)
    {
        var q = _db.BookContentScans.AsNoTracking()
            .Where(c => !c.Reviewed
                && (c.Isbn != null || c.Title != null || c.Series != null
                    || c.AlsoByTitles != null || c.SeriesCatalogJson != null
                    // An author-only guess is worth reviewing ONLY when the file
                    // isn't already filed under an author. For a file already in an
                    // author folder it just re-confirms what we know ("accept author"
                    // on a file that's already there) — pure noise — so drop it.
                    || (c.Author != null && c.AuthorId == null)));
        if (authorId is int aid) q = q.Where(c => c.AuthorId == aid);
        // Starred = priority author (Priority >= 1), matching the rest of the app.
        // Rows with no linked author (untracked files) can't be starred, so they
        // drop out of this filter.
        if (starredOnly)
            q = q.Where(c => c.AuthorId != null
                && _db.Authors.Any(a => a.Id == c.AuthorId && a.Priority >= 1));

        // There can be tens of thousands of eligible rows, dominated by TRACKED
        // author files that merely carry a series catalogue. The UNTRACKED
        // (__unknown) guesses are a small set (sub-1000) and the ones a human most
        // needs to action, so a single shared cap ordered by date wrongly buries
        // them under the tracked flood. Query the two groups SEPARATELY: return
        // every untracked row (uncapped within a safety ceiling), and page only the
        // tracked group. The client renders them in their own sections.
        const int untrackedCeiling = 10000;
        var trackedPageIndex = Math.Max(0, trackedPage);

        HashSet<int>? isbnStatusIds = null;
        if (!string.IsNullOrWhiteSpace(isbnStatus) && isbnStatus != "all")
            isbnStatusIds = await ComputeIsbnStatusMatchIdsAsync(q, isbnStatus, ct);

        async Task<List<IdentifiedRow>> FetchAsync(IQueryable<BookContentScan> src, int take, int skip = 0)
        {
            var rows = await src
                .OrderByDescending(c => c.ScannedAt)
                .Select(c => new
                {
                    c.Id, c.FullPath, c.Source, c.AuthorId, c.Isbn, c.Title, c.Author,
                    c.Series, c.SeriesPosition, c.AlsoByTitles, c.SeriesCatalogJson, c.ScannedAt,
                    LinkedAuthorName = c.AuthorId != null
                        ? _db.Authors.Where(a => a.Id == c.AuthorId).Select(a => a.Name).FirstOrDefault()
                        : null,
                    AuthorFolderName = c.AuthorId != null
                        ? _db.Authors.Where(a => a.Id == c.AuthorId)
                            .Select(a => a.CalibreFolderName ?? a.Name).FirstOrDefault()
                        : null,
                    FileId = _db.LocalBookFiles.Where(f => f.FullPath == c.FullPath).Select(f => (int?)f.Id).FirstOrDefault(),
                    // The book this file is already matched to (if any) and that book's
                    // real title — so the client never offers to overwrite a settled
                    // match with the front-matter guess.
                    MatchedBookId = _db.LocalBookFiles.Where(f => f.FullPath == c.FullPath).Select(f => f.BookId).FirstOrDefault(),
                    MatchedTitle = _db.LocalBookFiles.Where(f => f.FullPath == c.FullPath && f.BookId != null)
                        .Select(f => f.Book!.Title).FirstOrDefault(),
                })
                .Skip(skip)
                .Take(take)
                .ToListAsync(ct);

            return rows.Select(r => new IdentifiedRow(
                r.Id, r.FileId, r.MatchedBookId, r.MatchedTitle, r.FullPath, FormatOf(r.FullPath), r.Source, r.AuthorId, r.LinkedAuthorName,
                r.AuthorFolderName,
                r.Isbn, r.Title, r.Author, r.Series, r.SeriesPosition,
                string.IsNullOrEmpty(r.AlsoByTitles) ? Array.Empty<string>() : r.AlsoByTitles.Split(';'),
                ParseCatalog(r.SeriesCatalogJson),
                r.ScannedAt)).ToList();
        }

        // A TRACKED row (file already in an author folder) is only worth showing while
        // ONE of two things is still true:
        //   1. it carries a series catalogue we determined (the "Build series" action), or
        //   2. it suggests a title/ISBN for a local file that is NOT currently matched
        //      to a book (the "match this file" action).
        // Once neither holds — the file got matched, or its row no longer has a
        // catalogue — the line is dropped so it stops eating one of the tracked
        // page's slots. The unmatched check is explicit (a LocalBookFile at this path with no
        // BookId) rather than relying on matched rows having had their title nulled.
        var trackedQuery = q.Where(c => c.Source != "untracked"
            && (c.SeriesCatalogJson != null
                || ((c.Title != null || c.Isbn != null)
                    && _db.LocalBookFiles.Any(f => f.FullPath == c.FullPath && f.BookId == null))));
        var untrackedQuery = q.Where(c => c.Source == "untracked");
        if (isbnStatusIds is not null)
        {
            trackedQuery = trackedQuery.Where(c => isbnStatusIds.Contains(c.Id));
            untrackedQuery = untrackedQuery.Where(c => isbnStatusIds.Contains(c.Id));
        }
        var trackedTotal = await trackedQuery.CountAsync(ct);
        var trackedPageCount = trackedTotal == 0 ? 1 : (trackedTotal + TrackedPageSize - 1) / TrackedPageSize;

        var untracked = await FetchAsync(untrackedQuery, untrackedCeiling);
        var tracked = await FetchAsync(trackedQuery, TrackedPageSize, skip: trackedPageIndex * TrackedPageSize);
        var combined = await AttachIsbnStatusAsync(untracked.Concat(tracked).ToList(), ct);
        return new IdentifiedListResult(
            combined, trackedTotal, trackedPageIndex, TrackedPageSize, trackedPageCount);
    }

    // The candidate shape shared by the pre-paging ISBN-status scan and the
    // post-paging display attachment below — just enough to resolve status
    // without touching the NAS-backed columns (path etc.).
    private sealed record IsbnStatusCandidate(int Id, string? Isbn, int? AuthorId);

    // Resolves ALL matching scan ids for a requested ISBN status BEFORE paging —
    // this is what the Tracked section's Skip/Take runs against, so the filter
    // finds the actual matching rows regardless of where they fall in the
    // (unrelated) newest-scanned-first ordering, instead of only ever seeing
    // whatever happens to land on the currently-loaded page. Bulk queries against
    // the cached IsbnResolutions table — no live OpenLibrary calls.
    private async Task<HashSet<int>> ComputeIsbnStatusMatchIdsAsync(
        IQueryable<BookContentScan> baseQuery, string isbnStatus, CancellationToken ct)
    {
        var candidates = await baseQuery
            .Where(c => c.Isbn != null
                && _db.LocalBookFiles.Any(f => f.FullPath == c.FullPath && f.BookId == null))
            .Select(c => new IsbnStatusCandidate(c.Id, c.Isbn, c.AuthorId))
            .ToListAsync(ct);
        if (candidates.Count == 0) return new HashSet<int>();

        var (resolutions, authors) = await LoadIsbnStatusLookupsAsync(candidates, ct);
        var result = new HashSet<int>();
        foreach (var c in candidates)
            if (ResolveIsbnStatus(c.Isbn, c.AuthorId, resolutions, authors) == isbnStatus)
                result.Add(c.Id);
        return result;
    }

    // Fills IsbnStatus for every row with an ISBN, from the ALREADY-CACHED
    // IsbnResolutions table — a couple of bulk queries, not a live OpenLibrary call
    // per row (that path is the isbn-title endpoint, used only for the on-demand
    // title-column preview). Pure display attachment for the (already paged/
    // filtered) result set — the actual filtering happens earlier, in
    // ComputeIsbnStatusMatchIdsAsync, so a status filter isn't at the mercy of
    // whichever rows happen to land on the current page.
    private async Task<List<IdentifiedRow>> AttachIsbnStatusAsync(List<IdentifiedRow> rows, CancellationToken ct)
    {
        var candidates = rows.Where(r => r.BookId is null && !string.IsNullOrWhiteSpace(r.Isbn))
            .Select(r => new IsbnStatusCandidate(r.Id, r.Isbn, r.AuthorId)).ToList();
        if (candidates.Count == 0) return rows;

        var (resolutions, authors) = await LoadIsbnStatusLookupsAsync(candidates, ct);
        var statusById = candidates.ToDictionary(c => c.Id, c => ResolveIsbnStatus(c.Isbn, c.AuthorId, resolutions, authors));
        return rows.Select(r => statusById.TryGetValue(r.Id, out var s) ? r with { IsbnStatus = s } : r).ToList();
    }

    private async Task<(Dictionary<string, IsbnResolution> Resolutions, Dictionary<int, Author> Authors)>
        LoadIsbnStatusLookupsAsync(IReadOnlyList<IsbnStatusCandidate> candidates, CancellationToken ct)
    {
        var keys = candidates.Select(c => IsbnResolution.IsbnKey(c.Isbn)).Where(k => k is not null).Distinct().ToList();
        var resolutions = await _db.IsbnResolutions.AsNoTracking()
            .Where(r => keys.Contains(r.Isbn))
            .ToDictionaryAsync(r => r.Isbn, ct);

        var authorIds = candidates.Where(c => c.AuthorId is not null).Select(c => c.AuthorId!.Value).Distinct().ToList();
        var authors = await _db.Authors.AsNoTracking()
            .Where(a => authorIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, ct);

        return (resolutions, authors);
    }

    // Every candidate lands in exactly one bucket — see the IsbnStatus doc comment
    // above for what each means. Deliberately no 4th "excluded" outcome: a
    // malformed ISBN, a never-attempted one, a confirmed miss, and a
    // fallback-provider title with no OpenLibrary work key all mean the same
    // thing to Apply — "nothing usable yet" — so they're all "waiting" rather
    // than silently invisible to every filter bucket.
    private static string ResolveIsbnStatus(
        string? isbn, int? authorId,
        Dictionary<string, IsbnResolution> resolutions, Dictionary<int, Author> authors)
    {
        var key = IsbnResolution.IsbnKey(isbn);
        if (key is null || !resolutions.TryGetValue(key, out var res) || string.IsNullOrWhiteSpace(res.WorkKey))
            return "waiting";

        bool? matches = null;
        if (authorId is int aid && authors.TryGetValue(aid, out var author)
            && (res.AuthorName is not null || res.AuthorKey is not null))
        {
            var doc = new WorkSearchDoc
            {
                AuthorNames = res.AuthorName is null ? null : new() { res.AuthorName },
                AuthorKeys = res.AuthorKey is null ? null : new() { res.AuthorKey },
            };
            matches = IsbnAuthorAgreement.Matches(doc, author);
        }
        return matches == false ? "reassign" : "matched";
    }

    // Bibliography-section headers that name a *category*, not a real series, and
    // so are meaningless without the author (every author has "Novels"). Matched on
    // the normalized form (lowercase, punctuation stripped).
    private static readonly HashSet<string> GenericSeriesNames = new(StringComparer.Ordinal)
    {
        "novels", "novel", "the novels", "stories", "short stories", "short story",
        "novellas", "novella", "books", "the books", "other books", "other titles",
        "other novels", "works", "selected works", "collected works", "collections",
        "collection", "anthologies", "anthology", "omnibus", "omnibuses", "fiction",
        "nonfiction", "non fiction", "standalone", "standalones", "stand alone", "other",
    };

    // Qualifies a series name with the author when the name is a generic category
    // header ("Novels" → "Anne McCaffrey Novels"), so it becomes a distinct,
    // author-specific series instead of colliding with every other author's
    // identically-named bucket. Names that already contain the author, or aren't
    // generic, are returned unchanged.
    private static string QualifySeriesName(string name, string authorName)
    {
        if (string.IsNullOrWhiteSpace(authorName)) return name;
        if (!GenericSeriesNames.Contains(TitleNormalizer.Normalize(name))) return name;
        if (name.Contains(authorName, StringComparison.OrdinalIgnoreCase)) return name;
        return $"{authorName.Trim()} {name}";
    }

    // The series catalogue is stored as JSON; decode it for the client, tolerating
    // a malformed value rather than failing the whole list.
    private static IReadOnlyList<SeriesListingRow> ParseCatalog(string? json)
    {
        if (string.IsNullOrEmpty(json)) return Array.Empty<SeriesListingRow>();
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<SeriesListingRow>>(json)
                   ?? (IReadOnlyList<SeriesListingRow>)Array.Empty<SeriesListingRow>();
        }
        catch (System.Text.Json.JsonException)
        {
            return Array.Empty<SeriesListingRow>();
        }
    }

    public sealed record ApplyCatalogResult(
        int SeriesCreated, int SeriesReused, int BooksLinked, int PositionsFixed,
        int TitlesUnmatched, int TitlesAdded, int SourceBooks);

    // Merges every catalogue an author's scanned books carry into one consensus
    // per series: each book lists a prefix of the series in order, so the longest
    // list reconstructs the full ordering and the shorter ones corroborate it.
    // Titles are deduped case-insensitively, longest-list order wins.
    private static IReadOnlyList<SeriesListingRow> MergeCatalogues(IEnumerable<IReadOnlyList<SeriesListingRow>> catalogues)
    {
        var order = new List<string>();
        var bySeries = new Dictionary<string, (string Series, string? Genre, List<IReadOnlyList<string>> Lists)>(StringComparer.OrdinalIgnoreCase);
        foreach (var cat in catalogues)
            foreach (var listing in cat)
            {
                if (string.IsNullOrWhiteSpace(listing.Series)) continue;
                var key = listing.Series.Trim().ToLowerInvariant();
                if (!bySeries.TryGetValue(key, out var acc))
                {
                    acc = (listing.Series.Trim(), listing.Genre, new List<IReadOnlyList<string>>());
                    order.Add(key);
                }
                else if (acc.Genre is null && listing.Genre is not null)
                {
                    acc = (acc.Series, listing.Genre, acc.Lists);
                }
                acc.Lists.Add(listing.Titles);
                bySeries[key] = acc;
            }

        var result = new List<SeriesListingRow>();
        foreach (var key in order)
        {
            var acc = bySeries[key];
            var consensus = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var list in acc.Lists.OrderByDescending(l => l.Count))
                foreach (var t in list)
                    if (seen.Add(t)) consensus.Add(t);
            result.Add(new SeriesListingRow(acc.Series, acc.Genre, consensus));
        }
        return result;
    }

    /// <summary>
    /// Builds series data for the scan row's author from EVERY scanned book's
    /// catalogue (not just this row): merges them into a consensus order per
    /// series, then creates/reuses each Series and assigns the author's owned
    /// books with the catalogue position. Fills books with no series and corrects
    /// the position of books already in that same series; books already in a
    /// *different* series are left untouched. POST /api/identified/{id}/apply-catalog
    /// </summary>
    [HttpPost("{id:int}/apply-catalog")]
    public async Task<IActionResult> ApplyCatalog(int id, CancellationToken ct)
    {
        var scan = await _db.BookContentScans.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (scan is null) return NotFound(new { error = "Scan row not found." });
        if (scan.AuthorId is not int authorId)
            return BadRequest(new { error = "This file isn't linked to an author, so its series can't be attributed." });

        var author = await _db.Authors.FirstOrDefaultAsync(a => a.Id == authorId, ct);
        if (author is null) return NotFound(new { error = "Linked author not found." });

        var result = await BuildSeriesForAuthorAsync(author, ct);
        if (result is null) return BadRequest(new { error = "No series catalogue was found for this author." });
        return Ok(result);
    }

    public sealed record CatalogBuildFailure(int AuthorId, string AuthorName, string Reason);

    public sealed record ApplyCatalogAllResult(
        int AuthorsBuilt, int SeriesCreated, int SeriesReused, int BooksLinked, int PositionsFixed, int TitlesAdded,
        // Chunking / progress fields so the client can drive this in safe batches
        // (the whole library can be tens of thousands of authors — doing it in one
        // request times out behind the reverse proxy).
        int Processed, int Remaining, int LastAuthorId, bool Done,
        IReadOnlyList<CatalogBuildFailure> Failures);

    /// <summary>
    /// Bulk version of apply-catalog: builds series for authors that have a content
    /// catalogue. Series-only — it never touches the book-title or author guesses.
    /// Processed in CHUNKS (authors ordered by id, only those with id &gt; afterAuthorId,
    /// up to <paramref name="batch"/>) so a library with thousands of authors doesn't
    /// blow the request timeout: the client calls this repeatedly, passing back the
    /// previous response's LastAuthorId, until Done. Each author is built and committed
    /// independently and wrapped in its own try/catch, so one author that can't be
    /// built is recorded in Failures and skipped instead of aborting the whole run.
    /// POST /api/identified/apply-catalog-all?afterAuthorId=0&amp;batch=50
    /// </summary>
    [HttpPost("apply-catalog-all")]
    public async Task<ActionResult<ApplyCatalogAllResult>> ApplyCatalogAll(
        [FromQuery] int afterAuthorId = 0, [FromQuery] int batch = 50, CancellationToken ct = default)
    {
        batch = Math.Clamp(batch, 1, 500);

        var pending = await _db.BookContentScans
            .Where(c => c.AuthorId != null && c.SeriesCatalogJson != null && c.AuthorId > afterAuthorId)
            .Select(c => c.AuthorId!.Value).Distinct()
            .OrderBy(id => id)
            .ToListAsync(ct);

        var slice = pending.Take(batch).ToList();

        int built = 0, created = 0, reused = 0, linked = 0, fixedPos = 0, added = 0, processed = 0;
        var lastId = afterAuthorId;
        var failures = new List<CatalogBuildFailure>();

        foreach (var aid in slice)
        {
            ct.ThrowIfCancellationRequested();
            processed++;
            lastId = aid;

            var author = await _db.Authors.FirstOrDefaultAsync(a => a.Id == aid, ct);
            if (author is null) { _db.ChangeTracker.Clear(); continue; }

            try
            {
                var r = await BuildSeriesForAuthorAsync(author, ct);
                if (r is not null)
                {
                    built++;
                    created += r.SeriesCreated; reused += r.SeriesReused;
                    linked += r.BooksLinked; fixedPos += r.PositionsFixed; added += r.TitlesAdded;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // One author's catalogue can't be built (almost always a data clash
                // for that author) — record why and move on rather than 500-ing the
                // whole batch.
                failures.Add(new CatalogBuildFailure(aid, author.Name, DescribeBuildError(ex)));
                _log.LogWarning(ex, "apply-catalog-all: building series for author {Id} ({Name}) failed", aid, author.Name);
            }
            finally
            {
                // Always reset the tracker so a partially-built (or failed) author
                // can't leak entities into the next one.
                _db.ChangeTracker.Clear();
            }
        }

        var remaining = pending.Count - processed;
        return Ok(new ApplyCatalogAllResult(
            built, created, reused, linked, fixedPos, added,
            processed, Math.Max(0, remaining), lastId, remaining <= 0, failures));
    }

    // Turn an exception from building one author's series into a short, plain-English
    // reason the UI can show. DbUpdateException wraps the real provider error in its
    // inner exception, so reach for that first.
    private static string DescribeBuildError(Exception ex)
    {
        var msg = (ex as DbUpdateException)?.InnerException?.Message ?? ex.Message;
        if (msg.Contains("duplicate key", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase))
            return "a uniqueness conflict in the database (a series or book that clashes with one that already exists)";
        if (msg.Contains("timeout", StringComparison.OrdinalIgnoreCase))
            return "the database timed out building this author";
        return msg.Length > 200 ? msg[..200] + "…" : msg;
    }

    // Core of apply-catalog for one author: merges every catalogue the author's
    // scanned books carry and builds/updates their series. Returns null when the
    // author has no catalogue. Saves its own changes.
    private async Task<ApplyCatalogResult?> BuildSeriesForAuthorAsync(Author author, CancellationToken ct)
    {
        var authorId = author.Id;

        // Pull EVERY catalogue this author's scanned books carry and merge them —
        // book 3 lists 1–2, book 36 lists 1–35, so together they give the full,
        // correctly-ordered series.
        var sourceRows = await _db.BookContentScans
            .Where(c => c.AuthorId == authorId && c.SeriesCatalogJson != null)
            .ToListAsync(ct);
        var merged = MergeCatalogues(sourceRows.Select(r => ParseCatalog(r.SeriesCatalogJson)));
        if (merged.Count == 0) return null;

        // The author's books, indexed by normalized title (exact) with the full
        // list kept for a fuzzy fallback. Series is included so we can tell
        // whether a matched book is already in the series we're building.
        var books = await _db.Books.Include(b => b.Series).Where(b => b.AuthorId == authorId).ToListAsync(ct);
        var normTitles = books.ToDictionary(b => b, b => b.NormalizedTitle ?? TitleNormalizer.Normalize(b.Title));
        var byTitle = new Dictionary<string, Book>();
        foreach (var b in books) byTitle.TryAdd(normTitles[b], b);
        var used = new HashSet<int>(); // each book claimed by at most one title this run

        // Existing work keys (so minted placeholder keys don't collide) and the
        // placeholder books created this run, keyed by normalized title (so the same
        // catalogue title appearing under two listings isn't created twice).
        var usedKeys = new HashSet<string>(books.Select(b => b.OpenLibraryWorkKey ?? string.Empty), StringComparer.Ordinal);
        var placeholdersByNorm = new Dictionary<string, Book>(StringComparer.Ordinal);

        string MintManualKey()
        {
            string k;
            do { k = ManualWorkKey.NewCandidate(); } while (!usedKeys.Add(k));
            return k;
        }

        Book? Resolve(string normTitle)
        {
            if (byTitle.TryGetValue(normTitle, out var exact) && !used.Contains(exact.Id)) return exact;
            Book? best = null;
            var bestScore = CatalogFuzzyFloor;
            foreach (var b in books)
            {
                if (used.Contains(b.Id)) continue;
                var score = FuzzyScore.JaroWinkler(normTitle, normTitles[b]);
                if (score > bestScore) { bestScore = score; best = b; }
            }
            return best;
        }

        // Series resolved this run, keyed by normalized name — so two listings that
        // normalize to the same name reuse the one we just added rather than each
        // querying the not-yet-saved DB and creating a duplicate.
        var seriesByNorm = new Dictionary<string, Series>(StringComparer.Ordinal);

        int created = 0, reused = 0, linked = 0, fixedPos = 0, unmatched = 0, added = 0;
        foreach (var listing in merged)
        {
            if (string.IsNullOrWhiteSpace(listing.Series)) continue;
            // A generic bibliography header like "Novels" / "Short Stories" isn't a
            // real, distinct series — qualify it with the author so it doesn't
            // collide with (and get merged into) some other author's "Novels".
            var name = QualifySeriesName(listing.Series.Trim(), author.Name);
            var normName = TitleNormalizer.Normalize(name);

            if (!seriesByNorm.TryGetValue(normName, out var series))
            {
                // A content catalogue is THIS author's own bibliography, so only reuse
                // a series that is already this author's (or unattributed). Matching
                // purely on name would reuse a different author's identically-named
                // series — dumping this author's books there and leaving no series
                // under this author, so it "never appears" on the Series page even for
                // a unique name.
                series = await _db.Series.FirstOrDefaultAsync(
                    s => s.NormalizedName == normName
                         && (s.PrimaryAuthorId == authorId || s.PrimaryAuthorId == null), ct);
                if (series is null)
                {
                    series = new Series { Name = name, NormalizedName = normName, PrimaryAuthorId = authorId };
                    _db.Series.Add(series);
                    created++;
                }
                else
                {
                    reused++;
                    if (series.PrimaryAuthorId is null) series.PrimaryAuthorId = authorId;
                }
                seriesByNorm[normName] = series;
            }

            for (var i = 0; i < listing.Titles.Count; i++)
            {
                var rawTitle = listing.Titles[i].Trim();
                if (rawTitle.Length == 0) continue;
                var normT = TitleNormalizer.Normalize(rawTitle);
                var pos = (i + 1).ToString();

                var book = Resolve(normT);
                if (book is null)
                {
                    // No existing book for this catalogue title. So the series keeps
                    // its FULL member list (not just the few titles already owned),
                    // mint a placeholder book — a not-yet-owned member with a manual
                    // work key (preserved across OL refreshes) shown as "missing" on
                    // the Series page. Reuse one already minted this run for the title.
                    if (placeholdersByNorm.ContainsKey(normT)) continue;
                    var ph = new Book
                    {
                        AuthorId = authorId,
                        Title = rawTitle,
                        NormalizedTitle = normT,
                        OpenLibraryWorkKey = MintManualKey(),
                        Series = series,
                        SeriesPosition = pos,
                    };
                    _db.Books.Add(ph);
                    placeholdersByNorm[normT] = ph;
                    added++;
                    continue;
                }
                used.Add(book.Id);

                if (book.SeriesId is null && book.Series is null)
                {
                    book.Series = series;          // missing series → fill it
                    book.SeriesPosition = pos;
                    linked++;
                }
                else if (book.Series is not null
                         && TitleNormalizer.Normalize(book.Series.Name) == normName)
                {
                    if (book.SeriesPosition != pos) { book.SeriesPosition = pos; fixedPos++; } // correct the order
                }
                // else: already in a different series — leave it alone.
            }
        }

        // The catalogue has now been applied — clear it on EVERY consumed row so the
        // "Build series" action disappears and can't be reapplied. Catalogue-only rows
        // (no title/author/isbn/series guess left) then have nothing to action, so they
        // leave the review list entirely; rows that also carry a title/author guess stay
        // so their file can still be matched — just without the series catalogue.
        foreach (var r in sourceRows)
        {
            r.SeriesCatalogJson = null;
            if (r.Title is null && r.Author is null && r.Isbn is null && r.Series is null && r.AlsoByTitles is null)
                r.Reviewed = true;
        }

        await _db.SaveChangesAsync(ct);
        return new ApplyCatalogResult(created, reused, linked, fixedPos, unmatched, added, sourceRows.Count);
    }

    public sealed record IsbnTitleResult(
        string? Title, string? Author, bool? MatchesFolderAuthor, string? Reason,
        // The resolved OL work, so the client can offer "Reassign to this author"
        // (drive the existing use-work flow) when the ISBN's author differs from the
        // file's folder author.
        string? WorkKey, int? FirstPublishYear, int? CoverId, string? AuthorKey, string? Authors,
        // True when the lookup couldn't run because Google Books' daily quota is spent
        // — a temporary "try again tomorrow", NOT a "no such book" result. Nothing was
        // cached, so it re-resolves on a later day.
        bool QuotaExhausted = false);

    /// <summary>
    /// Resolves what title a row's ISBN would end up using — the OpenLibrary work
    /// its <c>search.json?isbn=</c> lookup returns, exactly as the Apply action
    /// would (first doc with a work key). Used by the Identified page to fill the
    /// title column for a row that has an ISBN but no guessed / known title, so the
    /// user can see what it points at before applying. Also reports whether that
    /// work's author agrees with the file's folder author — when it doesn't, Apply
    /// would refuse it (the author-agreement guard), so the UI can flag that.
    /// One OL call, on demand (not during the list load). GET /api/identified/{id}/isbn-title
    /// </summary>
    [HttpGet("{id:int}/isbn-title")]
    public async Task<ActionResult<IsbnTitleResult>> IsbnTitle(
        int id, [FromServices] IsbnResolutionService resolver, CancellationToken ct)
    {
        var scan = await _db.BookContentScans.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (scan is null) return NotFound(new { error = "Scan row not found." });
        if (string.IsNullOrWhiteSpace(scan.Isbn))
            return Ok(new IsbnTitleResult(null, null, null, "This row has no ISBN.", null, null, null, null, null));

        // Resolve once per ISBN, shared across every file carrying that code (cached
        // in IsbnResolutions). Later loads — this row or any other file with the same
        // ISBN — never call OpenLibrary again; a miss is remembered too.
        IsbnResolution? res;
        try
        {
            res = await resolver.ResolveAsync(scan.Isbn, ct);
        }
        catch (IsbnLookupUnavailableException)
        {
            // Temporary — a metadata source is rate/quota-capped and nothing was cached,
            // so this ISBN will resolve on a later run. Report it as a friendly,
            // retryable state rather than a 500.
            return Ok(new IsbnTitleResult(null, null, null,
                "An ISBN lookup source is temporarily rate-limited — this ISBN will be tried again later.",
                null, null, null, null, null, QuotaExhausted: true));
        }
        if (res is null || string.IsNullOrWhiteSpace(res.Title))
            return Ok(new IsbnTitleResult(null, null, null, "No OpenLibrary work found for this ISBN.", null, null, null, null, null));

        // Whether the resolved work's author agrees with the file's folder author —
        // computed live from the cached name/key (no OL call). Left NULL (unknown) when
        // the ISBN resolved to a title but NO author (common for authorless OL works) —
        // that's "author not listed", NOT "a different author", so the UI mustn't claim
        // a mismatch or offer a nameless reassign.
        bool? matches = null;
        if (scan.AuthorId is int aid
            && (res.AuthorName is not null || res.AuthorKey is not null))
        {
            var author = await _db.Authors.AsNoTracking().FirstOrDefaultAsync(a => a.Id == aid, ct);
            if (author is not null)
            {
                var cachedDoc = new WorkSearchDoc
                {
                    AuthorNames = res.AuthorName is null ? null : new() { res.AuthorName },
                    AuthorKeys = res.AuthorKey is null ? null : new() { res.AuthorKey },
                };
                matches = IsbnAuthorAgreement.Matches(cachedDoc, author);
            }
        }

        return Ok(new IsbnTitleResult(
            res.Title, res.AuthorName, matches, null,
            res.WorkKey, res.FirstPublishYear, res.CoverId, res.AuthorKey, res.AuthorName));
    }

    /// <summary>
    /// Streams the file for in-browser preview. Works for both tracked files
    /// (in a library folder) and untracked files (in the quarantine folder).
    /// GET /api/identified/{id}/preview?format=epub
    /// </summary>
    [HttpGet("{id:int}/preview")]
    public async Task<IActionResult> Preview(int id, [FromQuery] string format, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(format))
            return BadRequest(new { error = "format query parameter is required" });

        var scan = await _db.BookContentScans.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == id, ct);
        if (scan is null) return NotFound(new { error = "Scan row not found." });
        if (!System.IO.File.Exists(scan.FullPath))
            return NotFound(new { error = "File no longer exists on disk." });

        // Allow access from library locations AND the custom quarantine path.
        var roots = await _db.LibraryLocations.AsNoTracking()
            .Where(l => l.Enabled).Select(l => l.Path).ToListAsync(ct);
        var customUnknown = await UnknownFolderResolver.GetCustomPathAsync(_db, ct);
        var allowedRoots = customUnknown is null
            ? (IReadOnlyList<string>)roots
            : roots.Append(customUnknown).ToList();

        if (!FilePreviewResolver.IsInsideAnyRoot(scan.FullPath, allowedRoots))
            return StatusCode(403, new { error = "Refusing to serve a file outside enabled library locations." });

        var fmt = format.ToLowerInvariant();
        var ext = Path.GetExtension(scan.FullPath).TrimStart('.').ToLowerInvariant();
        var supportedConversions = new[] { "mobi", "azw", "azw3", "fb2", "lit", "docx", "odt" };

        // Convertible formats: serve as EPUB via Calibre. Trigger on either an
        // explicit `epub` request OR the file's own extension, so the client passing
        // the raw format (e.g. ?format=mobi) still gets a rendered EPUB — matching
        // the Untracked page's preview rather than 415-ing.
        if (supportedConversions.Contains(ext) && (fmt == "epub" || fmt == ext))
        {
            var converter = HttpContext.RequestServices.GetRequiredService<CalibreConverter>();
            try
            {
                var convertedPath = await converter.ConvertToEpubAsync(scan.FullPath, ct);
                if (System.IO.File.Exists(convertedPath))
                {
                    var bytes = await System.IO.File.ReadAllBytesAsync(convertedPath, ct);
                    try { System.IO.File.Delete(convertedPath); } catch { /* best effort */ }
                    TheLibrary.Server.Infrastructure.InlineDisposition.Set(Response, $"{Path.GetFileNameWithoutExtension(scan.FullPath)}.epub");
                    return File(bytes, "application/epub+zip");
                }
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { error = $"Conversion to EPUB failed: {ex.Message}" });
            }
        }

        // RTF: convert to plain text on the fly (RtfPipe) for the txt pane, so the
        // reader sees prose, not raw `{\rtf1 …}` markup.
        if (fmt == "rtf")
        {
            try
            {
                var rtf = await System.IO.File.ReadAllTextAsync(scan.FullPath, ct);
                return Content(RtfTextExtractor.ExtractText(rtf), "text/plain; charset=utf-8");
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { error = $"Could not read RTF: {ex.Message}" });
            }
        }

        var resolution = FilePreviewResolver.Resolve(scan.FullPath, format, allowedRoots);
        if (resolution.Ok is null)
        {
            return resolution.Failure switch
            {
                FilePreviewResolver.FailureKind.UnsupportedFormat
                    => StatusCode(415, new { error = $"Preview not supported for '.{format}'." }),
                FilePreviewResolver.FailureKind.OutsideLibrary
                    => StatusCode(403, new { error = "Refusing to serve a file outside enabled library locations." }),
                _ => NotFound(new { error = $"No '.{format}' file found at this path." }),
            };
        }

        if (!FilePreviewResolver.SupportedFormats.TryGetValue(fmt, out var contentType))
            contentType = "application/octet-stream";

        // Range processing so the browser's native PDF viewer can seek large files.
        return PhysicalFile(resolution.Ok.FullPath, contentType, enableRangeProcessing: true);
    }

    /// <summary>
    /// Overwrites the guessed author name on a scan row with a new free-text
    /// value. The row is NOT marked reviewed — the user still needs to act on
    /// it. PATCH /api/identified/{id}/author
    /// </summary>
    [HttpPatch("{id:int}/author")]
    public async Task<IActionResult> SetAuthor(int id, [FromBody] SetAuthorRequest body, CancellationToken ct)
    {
        var row = await _db.BookContentScans.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (row is null) return NotFound(new { error = "Scan row not found." });
        row.Author = string.IsNullOrWhiteSpace(body.Author) ? null : body.Author.Trim();
        // If the new name matches a watchlist author, link it.
        if (row.Author is not null)
        {
            var match = await _db.Authors
                .FirstOrDefaultAsync(a => a.Name == row.Author, ct);
            row.AuthorId = match?.Id;
        }
        else
        {
            row.AuthorId = null;
        }
        await _db.SaveChangesAsync(ct);
        var linkedName = row.AuthorId is int aid
            ? await _db.Authors.Where(a => a.Id == aid).Select(a => a.Name).FirstOrDefaultAsync(ct)
            : null;
        return Ok(new { author = row.Author, authorId = row.AuthorId, linkedAuthorName = linkedName });
    }

    public sealed record SetAuthorRequest(string? Author);

    /// <summary>
    /// Overwrites the guessed title on a scan row with a new free-text value.
    /// The row is NOT marked reviewed — the user still needs to act on it.
    /// PATCH /api/identified/{id}/title
    /// </summary>
    [HttpPatch("{id:int}/title")]
    public async Task<IActionResult> SetTitle(int id, [FromBody] SetTitleRequest body, CancellationToken ct)
    {
        var row = await _db.BookContentScans.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (row is null) return NotFound(new { error = "Scan row not found." });
        row.Title = string.IsNullOrWhiteSpace(body.Title) ? null : body.Title.Trim();
        await _db.SaveChangesAsync(ct);
        return Ok(new { title = row.Title });
    }

    public sealed record SetTitleRequest(string? Title);

    // All-optional so [ApiController] can't 400 a partial payload.
    public sealed record UseWorkRequest(
        string? WorkKey, string? Title, int? FirstPublishYear, int? CoverId,
        string? Authors, string? PrimaryAuthorKey, string? PrimaryAuthorName);

    /// <summary>
    /// Matches a scan row's file to an OpenLibrary work the user picked in the
    /// work-search pane — fully applied in one step: the author is resolved (or
    /// created Pending) from the work doc, the Book is ensured, the file moves
    /// into the author's folder linked to that book, and the row leaves the
    /// review list (a series catalogue keeps it for apply-catalog).
    /// POST /api/identified/{id}/use-work
    /// </summary>
    [HttpPost("{id:int}/use-work")]
    public async Task<IActionResult> UseWork(
        int id,
        [FromBody] UseWorkRequest body,
        [FromServices] UntrackedAuthorAssigner assigner,
        CancellationToken ct)
    {
        var row = await _db.BookContentScans.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (row is null) return NotFound(new { error = "Scan row not found." });
        if (string.IsNullOrWhiteSpace(body.WorkKey))
            return BadRequest(new { error = "The selected work carries no OpenLibrary key." });

        // If the file is parked under the catch-all "Unknown Author", keep it there
        // and just attach the chosen book — the user explicitly wants the book
        // matched without resolving/changing the author. Otherwise resolve the
        // author from the work as usual.
        var currentAuthorName = row.AuthorId is int caid
            ? await _db.Authors.Where(a => a.Id == caid).Select(a => a.Name).FirstOrDefaultAsync(ct)
            : null;
        var outcome = currentAuthorName == UntrackedAuthorAssigner.UnknownAuthorName
            ? await assigner.LinkBookKeepingCurrentAuthorAsync(
                row, body.WorkKey, body.Title, body.FirstPublishYear, body.CoverId, ct)
            : await assigner.AssignToWorkAsync(
                row,
                body.WorkKey, body.Title, body.FirstPublishYear, body.CoverId,
                body.Authors, body.PrimaryAuthorKey, body.PrimaryAuthorName,
                ct);

        if (!outcome.Assigned)
            return Ok(new { assigned = false, reason = outcome.Reason });
        return Ok(new
        {
            assigned = true,
            authorId = outcome.AuthorId,
            authorName = outcome.AuthorName,
            bookId = outcome.BookId,
            path = outcome.Path,
        });
    }

    public sealed record BulkReassignResult(int Reassigned, int Failed, int Remaining);

    // Bulk-drives the per-row "↪ Reassign to «author»" action for every row whose
    // ISBN status is "reassign" — i.e. the cached OpenLibrary resolution for its
    // ISBN is by a DIFFERENT author than the file's current folder, so plain Apply
    // refuses it. Everything needed (work key, title, author) is already sitting
    // in the IsbnResolutions cache — no live OpenLibrary calls — so this is the
    // same cheap bulk pattern as apply-isbn-all: capped per call, newest-first,
    // and ONE row's failure (file moved, blocked link, …) is logged and skipped
    // rather than aborting the batch, so every other row in it still gets a shot.
    // A row that fails is left unreviewed for the next run rather than marked
    // reviewed — same as a per-row failure, it just sits for manual attention.
    // POST /api/identified/reassign-all-isbn
    [HttpPost("reassign-all-isbn")]
    public async Task<ActionResult<BulkReassignResult>> ReassignAllIsbnMismatches(
        [FromServices] UntrackedAuthorAssigner assigner, CancellationToken ct)
    {
        const int cap = 100;
        var baseQuery = _db.BookContentScans.AsNoTracking().Where(c => !c.Reviewed);

        var reassignIds = await ComputeIsbnStatusMatchIdsAsync(baseQuery, "reassign", ct);
        if (reassignIds.Count == 0) return Ok(new BulkReassignResult(0, 0, 0));

        var scans = await _db.BookContentScans
            .Where(c => reassignIds.Contains(c.Id))
            .OrderByDescending(c => c.Id) // newest first, matching the Identified page's display order
            .Take(cap)
            .ToListAsync(ct);

        int reassigned = 0, failed = 0;
        foreach (var scan in scans)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var key = IsbnResolution.IsbnKey(scan.Isbn);
                var res = key is null ? null : await _db.IsbnResolutions.AsNoTracking().FirstOrDefaultAsync(r => r.Isbn == key, ct);
                if (res is null || string.IsNullOrWhiteSpace(res.WorkKey))
                {
                    // The cached resolution changed (or was cleared) since this scan
                    // was picked as a candidate — no longer actionable this way.
                    failed++;
                    continue;
                }

                var outcome = await assigner.AssignToWorkAsync(
                    scan, res.WorkKey, res.Title, res.FirstPublishYear, res.CoverId,
                    res.AuthorName, res.AuthorKey, res.AuthorName, ct);
                if (!outcome.Assigned)
                {
                    _log.LogInformation("reassign-all-isbn: scan #{Id} not reassigned: {Reason}", scan.Id, outcome.Reason);
                    failed++;
                    continue;
                }
                reassigned++;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "reassign-all-isbn: scan #{Id} threw; leaving for a later retry.", scan.Id);
                failed++;
            }
        }

        var remainingIds = await ComputeIsbnStatusMatchIdsAsync(baseQuery, "reassign", ct);
        return Ok(new BulkReassignResult(reassigned, failed, remainingIds.Count));
    }

    /// <summary>
    /// Files an untracked scan under the catch-all "Unknown Author" (created on
    /// demand). The file moves into that author's folder and stays unmatched, so a
    /// book can still be matched to it afterwards via Find on OL.
    /// POST /api/identified/{id}/assign-unknown
    /// </summary>
    [HttpPost("{id:int}/assign-unknown")]
    public async Task<IActionResult> AssignUnknownAuthor(
        int id, [FromServices] UntrackedAuthorAssigner assigner, CancellationToken ct)
    {
        var row = await _db.BookContentScans.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (row is null) return NotFound(new { error = "Scan row not found." });

        var unknown = await assigner.EnsureUnknownAuthorAsync(ct);
        var outcome = await assigner.AssignToAuthorAsync(row, unknown, ct);
        if (!outcome.Assigned) return BadRequest(new { error = outcome.Reason });
        return Ok(new { assigned = true, authorId = outcome.AuthorId, authorName = outcome.AuthorName, path = outcome.Path });
    }

    /// <summary>Marks a guess reviewed so it leaves the list. POST /api/identified/{id}/dismiss</summary>
    [HttpPost("{id:int}/dismiss")]
    public async Task<IActionResult> Dismiss(int id, CancellationToken ct)
    {
        var row = await _db.BookContentScans.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (row is null) return NotFound(new { error = "Not found." });
        row.Reviewed = true;
        await _db.SaveChangesAsync(ct);
        return Ok(new { reviewed = true });
    }

    public sealed record DismissAllResult(int Dismissed);

    /// <summary>
    /// Marks every row currently shown on the Identified page reviewed in one go —
    /// the same filter (and optional ?authorId) as the listing, so it clears exactly
    /// what's visible. POST /api/identified/dismiss-all
    /// </summary>
    [HttpPost("dismiss-all")]
    public async Task<DismissAllResult> DismissAll([FromQuery] int? authorId = null, CancellationToken ct = default)
    {
        var q = _db.BookContentScans
            .Where(c => !c.Reviewed
                && (c.Isbn != null || c.Title != null || c.Series != null
                    || c.AlsoByTitles != null || c.SeriesCatalogJson != null
                    || (c.Author != null && c.AuthorId == null)));
        if (authorId is int aid) q = q.Where(c => c.AuthorId == aid);
        var dismissed = await q.ExecuteUpdateAsync(s => s.SetProperty(c => c.Reviewed, _ => true), ct);
        return new DismissAllResult(dismissed);
    }

    public sealed record DeleteFileResult(bool Deleted);

    /// <summary>
    /// Permanently deletes an UNTRACKED (__unknown) file from disk and drops its
    /// tracking rows. Refuses anything outside the library / quarantine roots, and
    /// only removes the DB rows once the file is confirmed gone (CIFS deferred
    /// unlink). POST /api/identified/{id}/delete-file
    /// </summary>
    [HttpPost("{id:int}/delete-file")]
    public async Task<ActionResult<DeleteFileResult>> DeleteFile(int id, CancellationToken ct)
    {
        var scan = await _db.BookContentScans.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (scan is null) return NotFound(new { error = "Scan row not found." });
        if (scan.Source != "untracked")
            return BadRequest(new { error = "Only untracked (__unknown) files can be deleted here." });

        var path = scan.FullPath;
        if (string.IsNullOrWhiteSpace(path))
            return BadRequest(new { error = "Scan row has no path." });

        // Safety: only ever delete inside an enabled library location or the
        // resolved __unknown quarantine — never an arbitrary path.
        var locations = await _db.LibraryLocations.AsNoTracking().Where(l => l.Enabled).Select(l => l.Path).ToListAsync(ct);
        var roots = await UnknownFolderResolver.GetSourceRootsAsync(_db, locations, ct);
        var allowed = locations.Concat(roots).Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
        // Strictly INSIDE a root (never the root itself — that would recursively
        // delete a whole location), at a separator boundary, no "../" escapes.
        if (!allowed.Any(r => FsPath.IsUnderOrEqual(path, r) && !FsPath.SameLocation(path, r)))
            return BadRequest(new { error = "Refusing to delete a file outside the library / quarantine." });

        try
        {
            if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
            else if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StatusCode(500, new { error = $"Could not delete: {ex.Message}" });
        }

        // Only drop the tracking rows once the file is actually gone, so a failed
        // delete doesn't make it silently reappear on the next sync.
        if (System.IO.File.Exists(path) || Directory.Exists(path))
            return StatusCode(500, new { error = "File still present after delete." });

        _db.BookContentScans.Remove(scan);
        var uf = await _db.UnknownFiles.Where(u => u.FullPath == path).ToListAsync(ct);
        if (uf.Count > 0) _db.UnknownFiles.RemoveRange(uf);
        var lbf = await _db.LocalBookFiles.Where(f => f.FullPath == path).ToListAsync(ct);
        if (lbf.Count > 0) _db.LocalBookFiles.RemoveRange(lbf);
        await _db.SaveChangesAsync(ct);

        return Ok(new DeleteFileResult(true));
    }

    /// <summary>
    /// Accepts the matched author for a scan row that has an author but no title.
    /// Assigns the LocalBookFile to the author, moves it on disk into the author's
    /// library folder, clears BookId so it shows in the author's Unmatched section,
    /// and marks the scan row reviewed. POST /api/identified/{id}/accept-author
    /// </summary>
    [HttpPost("{id:int}/accept-author")]
    public async Task<IActionResult> AcceptAuthor(int id, CancellationToken ct)
    {
        var scan = await _db.BookContentScans.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (scan is null) return NotFound(new { error = "Scan row not found." });
        if (scan.AuthorId is null) return BadRequest(new { error = "This scan row has no linked author." });

        var author = await _db.Authors.FirstOrDefaultAsync(a => a.Id == scan.AuthorId, ct);
        if (author is null) return NotFound(new { error = "Linked author not found." });

        // Look up the LocalBookFile by path (same join used in GET).
        var file = await _db.LocalBookFiles
            .FirstOrDefaultAsync(f => f.FullPath == scan.FullPath, ct);
        if (file is null) return NotFound(new { error = "No tracked file found at the scanned path." });

        var roots = await _db.LibraryLocations.AsNoTracking()
            .Where(l => l.Enabled)
            .Select(l => l.Path)
            .ToListAsync(ct);

        // Find which library root the file currently lives under.
        var root = roots.FirstOrDefault(r =>
            file.FullPath.StartsWith(
                r.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase));
        if (root is null) return BadRequest(new { error = "File is outside all enabled library locations." });

        // Determine the author folder name (or create one from the author's name).
        var authorFolderName = author.CalibreFolderName ?? SanitizeSegment(author.Name);
        if (string.IsNullOrWhiteSpace(author.CalibreFolderName))
            author.CalibreFolderName = authorFolderName;

        var libRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var leafName = System.IO.Path.GetFileName(
            file.FullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var destPath = System.IO.Path.Combine(libRoot, authorFolderName, leafName);

        string finalPath = file.FullPath;
        var alreadyThere = string.Equals(
            System.IO.Path.GetFullPath(file.FullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            System.IO.Path.GetFullPath(destPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

        if (!alreadyThere)
        {
            var destDir = System.IO.Path.GetDirectoryName(destPath)!;
            Directory.CreateDirectory(destDir);

            try
            {
                if (System.IO.File.Exists(file.FullPath))
                {
                    finalPath = UniqueFilePath(destPath);
                    SafeMove.File(file.FullPath, finalPath);
                    PruneEmptyParent(System.IO.Path.GetDirectoryName(file.FullPath), libRoot);
                }
                else if (Directory.Exists(file.FullPath))
                {
                    finalPath = UniqueDirectoryPath(destDir, leafName);
                    SafeMove.Directory(file.FullPath, finalPath);
                    PruneEmptyParent(System.IO.Path.GetDirectoryName(file.FullPath), libRoot);
                }
                else
                {
                    return BadRequest(new { error = "File no longer exists on disk." });
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return StatusCode(500, new { error = $"Failed to move file: {ex.Message}" });
            }
        }

        // Update the DB record.
        file.FullPath = finalPath;
        file.AuthorId = author.Id;
        file.AuthorFolder = authorFolderName;
        file.BookId = null;
        file.ManuallyUnmatched = false;
        if (!alreadyThere)
            file.ResetIntegrity(); // moved into the author folder — re-check it there

        // Mark the scan row reviewed so it leaves the list, and keep its path
        // current — a stale path would make the row look like the file vanished.
        scan.Reviewed = true;
        scan.FullPath = finalPath;

        await _db.SaveChangesAsync(ct);

        return Ok(new { authorId = author.Id, authorName = author.Name, finalPath });
    }

    // Sanitise a name so it can be used as a folder name (strips illegal chars).
    private static string SanitizeSegment(string name)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        return string.Concat(name.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c)).Trim();
    }

    private static string UniqueFilePath(string path)
    {
        if (!System.IO.File.Exists(path)) return path;
        var dir = System.IO.Path.GetDirectoryName(path)!;
        var stem = System.IO.Path.GetFileNameWithoutExtension(path);
        var ext = System.IO.Path.GetExtension(path);
        for (var n = 2; ; n++)
        {
            var candidate = System.IO.Path.Combine(dir, $"{stem}_{n}{ext}");
            if (!System.IO.File.Exists(candidate)) return candidate;
        }
    }

    private static string UniqueDirectoryPath(string parent, string leaf)
    {
        var candidate = System.IO.Path.Combine(parent, leaf);
        if (!Directory.Exists(candidate)) return candidate;
        for (var n = 2; ; n++)
        {
            candidate = System.IO.Path.Combine(parent, $"{leaf}_{n}");
            if (!Directory.Exists(candidate)) return candidate;
        }
    }

    private static void PruneEmptyParent(string? dir, string stopRoot)
    {
        var stop = System.IO.Path.GetFullPath(stopRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var current = dir;
        while (!string.IsNullOrWhiteSpace(current))
        {
            var full = System.IO.Path.GetFullPath(current)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!full.StartsWith(stop, StringComparison.OrdinalIgnoreCase)
                || string.Equals(full, stop, StringComparison.OrdinalIgnoreCase))
                break;
            if (Directory.Exists(full) && !Directory.EnumerateFileSystemEntries(full).Any())
            {
                try { Directory.Delete(full); current = System.IO.Path.GetDirectoryName(full); }
                catch { break; }
            }
            else break;
        }
    }

    private static string? FormatOf(string fullPath)
    {
        var ext = Path.GetExtension(fullPath).TrimStart('.').ToLowerInvariant();
        return string.IsNullOrEmpty(ext) ? null : ext;
    }
}
