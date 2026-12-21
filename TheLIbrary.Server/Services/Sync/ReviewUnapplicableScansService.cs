using Microsoft.EntityFrameworkCore;
using TheLibrary.Server.Data;
using TheLibrary.Server.Data.Models;
using TheLibrary.Server.Services.OpenLibrary;
using TheLibrary.Server.Services.Scheduling;

namespace TheLibrary.Server.Services.Sync;

public sealed record UnapplicableReviewSummary(int Reviewed, int Remaining);

// Scheduled background job: marks content-scan rows as reviewed when neither their
// ISBN nor their title guess resolves to any of the author's known books. These
// rows can't be auto-applied and serve no purpose on the Identified page, so
// they're silently dismissed to avoid UI clutter. Uses the exact same title
// matcher as ApplyContentGuessCoreAsync (SyncService.FindBestKnownBookAsync) and
// only cached ISBN lookups (no live OpenLibrary calls), capped per run for large
// backlogs.
public sealed class ReviewUnapplicableScansService
{
    public const int MaxPerRun = 500;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly BackgroundTaskCoordinator _coordinator;
    private readonly ILogger<ReviewUnapplicableScansService> _log;
    private volatile bool _isRunning;
    private volatile string? _currentMessage;
    private UnapplicableReviewSummary? _lastResult;

    public ReviewUnapplicableScansService(
        IServiceScopeFactory scopeFactory,
        BackgroundTaskCoordinator coordinator,
        ILogger<ReviewUnapplicableScansService> log)
    {
        _scopeFactory = scopeFactory;
        _coordinator = coordinator;
        _log = log;
    }

    public bool IsRunning => _isRunning;
    public string? CurrentMessage => _currentMessage;
    public UnapplicableReviewSummary? LastResult => _lastResult;

    public bool TryStart(CancellationToken hostCt, out string? error)
    {
        if (!_coordinator.TryAcquire("review-unapplicable-scans", out var holder))
        {
            error = $"Another task is already running ({holder})";
            return false;
        }
        error = null;
        _isRunning = true;
        _ = Task.Run(async () =>
        {
            try { _lastResult = await RunAsync(hostCt); }
            catch (OperationCanceledException) when (hostCt.IsCancellationRequested) { }
            catch (Exception ex) { _log.LogError(ex, "Review unapplicable scans job failed"); }
            finally { _isRunning = false; _coordinator.Release(); }
        }, hostCt);
        return true;
    }

    internal Task<UnapplicableReviewSummary> RunForTestsAsync(CancellationToken ct) => RunAsync(ct);

    // Only tracked scans (files already in an author folder) with a title guess
    // that haven't been reviewed yet and are still unmatched — shared between the
    // batch query and the post-run remaining-count so the two can't drift apart.
    private static IQueryable<BookContentScan> EligibleScans(LibraryDbContext db) =>
        db.BookContentScans.Where(c => !c.Reviewed
            && c.Source != "untracked"
            && c.Title != null
            && c.AuthorId != null
            && db.LocalBookFiles.Any(f => f.FullPath == c.FullPath && f.BookId == null));

    private async Task<UnapplicableReviewSummary> RunAsync(CancellationToken ct)
    {
        _currentMessage = "Finding scan rows that can't be auto-applied";
        using var scope = _scopeFactory.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<LibraryDbContext>();

        var maxPerRun = await JobRunLimits.GetAsync(db, AppSettingKeys.ReviewUnapplicableScansMaxPerRun, MaxPerRun, ct);

        _log.LogInformation("Review unapplicable scans: looking for candidates (max {Max})", maxPerRun);

        // Rotate through the eligible rows. Rows this job leaves alone (waiting on
        // the ISBN resolver, or matching a known book for apply-all) are not
        // marked reviewed, so always taking the FIRST maxPerRun by id re-checked
        // the same batch every run and never reached the rest (production: 71k
        // eligible, the same 500 re-checked hourly, nothing dismissed for days).
        var cursorRow = await db.AppSettings
            .FirstOrDefaultAsync(s => s.Key == AppSettingKeys.ReviewUnapplicableScansCursor, ct);
        var cursor = int.TryParse(cursorRow?.Value, out var cv) && cv > 0 ? cv : 0;
        var candidates = await EligibleScans(db)
            .Where(c => c.Id > cursor)
            .OrderBy(c => c.Id)
            .Take(maxPerRun)
            .ToListAsync(ct);
        // A short batch means the end was reached: start from the top next run.
        var nextCursor = candidates.Count < maxPerRun ? 0 : candidates[^1].Id;

        // Load the batch's files, authors and cached ISBN resolutions up front —
        // this loop used to issue 3+ single-row queries per candidate.
        var paths = candidates.Select(c => c.FullPath).Distinct().ToList();
        var fileByPath = new Dictionary<string, LocalBookFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in paths.Chunk(500))
        {
            var cp = chunk.ToList();
            foreach (var f in await db.LocalBookFiles.AsNoTracking().Where(f => cp.Contains(f.FullPath)).ToListAsync(ct))
                fileByPath.TryAdd(f.FullPath, f);
        }
        var authorIds = fileByPath.Values.Where(f => f.AuthorId != null).Select(f => f.AuthorId!.Value).Distinct().ToList();
        var authorById = new Dictionary<int, Author>();
        foreach (var chunk in authorIds.Chunk(500))
        {
            var ci = chunk.ToList();
            foreach (var a in await db.Authors.AsNoTracking().Where(a => ci.Contains(a.Id)).ToListAsync(ct))
                authorById[a.Id] = a;
        }
        var isbnKeys = candidates.Select(c => IsbnResolution.IsbnKey(c.Isbn)).Where(k => k is not null).Select(k => k!).Distinct().ToList();
        var resolutionByIsbn = new Dictionary<string, IsbnResolution>(StringComparer.Ordinal);
        foreach (var chunk in isbnKeys.Chunk(500))
        {
            var ck = chunk.ToList();
            foreach (var r in await db.IsbnResolutions.AsNoTracking().Where(r => ck.Contains(r.Isbn)).ToListAsync(ct))
                resolutionByIsbn[r.Isbn] = r;
        }

        _log.LogInformation("Review unapplicable scans: found {Count} candidates", candidates.Count);
        _currentMessage = $"Found {candidates.Count} candidates to check";

        // No ChangeTracker.Clear() in this loop: it detached every remaining
        // candidate, so after the first dismissal of a run the later
        // `scan.Reviewed = true` changes were silently never saved.
        int reviewed = 0;
        for (var i = 0; i < candidates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var scan = candidates[i];
            _currentMessage = $"Checking scan {i + 1}/{candidates.Count}";

            fileByPath.TryGetValue(scan.FullPath, out var file);
            if (file is null || file.BookId is not null || file.AuthorId is null)
            {
                scan.Reviewed = true; // file state changed, mark as reviewed anyway
                ActivityLogger.Record(db, "Scan auto-dismissed", 
                    $"Title guess '{scan.Title}' dismissed (file state changed): {Path.GetFileName(scan.FullPath)}", 
                    source: "review-unapplicable-scans");
                reviewed++;
                await db.SaveChangesAsync(ct);
                continue;
            }

            authorById.TryGetValue(file.AuthorId.Value, out var author);
            if (author is null)
            {
                scan.Reviewed = true;
                ActivityLogger.Record(db, "Scan auto-dismissed", 
                    $"Title guess '{scan.Title}' dismissed (author not found): {Path.GetFileName(scan.FullPath)}", 
                    source: "review-unapplicable-scans");
                reviewed++;
                await db.SaveChangesAsync(ct);
                continue;
            }

            // ISBN is definitive and takes priority over title, same as
            // ApplyContentGuessCoreAsync. Only a cached lookup is consulted here (no
            // live OpenLibrary call) — an ISBN with no cached resolution yet hasn't
            // had its chance to resolve (IsbnResolutionCatchupService/IsbnMissRetryService
            // haven't gotten to it), so it's left unreviewed rather than dismissed.
            var isbnKey = IsbnResolution.IsbnKey(scan.Isbn);
            if (isbnKey is not null)
            {
                resolutionByIsbn.TryGetValue(isbnKey, out var resolution);
                if (resolution is null)
                {
                    continue; // not yet attempted — wait for the resolver, don't dismiss
                }
                if (!string.IsNullOrWhiteSpace(resolution.WorkKey))
                {
                    var doc = new WorkSearchDoc
                    {
                        AuthorNames = resolution.AuthorName is null ? null : new() { resolution.AuthorName },
                        AuthorKeys = resolution.AuthorKey is null ? null : new() { resolution.AuthorKey },
                    };
                    if (IsbnAuthorAgreement.Matches(doc, author))
                    {
                        continue; // resolves to one of this author's works — leave for apply-all
                    }
                }
                // else: confirmed miss, or resolved to a different author — fall through
                // to the title-based match, same as ApplyContentGuessCoreAsync's fallback.
            }

            // Try to find a matching book using the exact same logic as
            // ApplyContentGuessCoreAsync's title fallback (shared, not reimplemented,
            // so the two paths can't silently diverge).
            var known = await SyncService.FindBestKnownBookAsync(db, author, scan.Title!, scan.SeriesPosition, ct);
            if (known is not null)
            {
                continue; // matches a known book — leave for apply-all to link it
            }

            // Neither ISBN nor title resolves to one of the author's known books —
            // this row can't be auto-applied, so it's dismissed.
            scan.Reviewed = true;
            ActivityLogger.Record(db, "Scan auto-dismissed",
                $"Title guess '{scan.Title}' for {author.Name} doesn't match any known book: {Path.GetFileName(scan.FullPath)}",
                source: "review-unapplicable-scans");
            reviewed++;

            await db.SaveChangesAsync(ct);
        }

        // Persist where to continue from (fresh lookup: the loop clears the tracker).
        var cursorSetting = await db.AppSettings
            .FirstOrDefaultAsync(s => s.Key == AppSettingKeys.ReviewUnapplicableScansCursor, ct);
        if (cursorSetting is null)
            db.AppSettings.Add(new AppSetting { Key = AppSettingKeys.ReviewUnapplicableScansCursor, Value = nextCursor.ToString() });
        else
            cursorSetting.Value = nextCursor.ToString();
        await db.SaveChangesAsync(ct);

        var remaining = await EligibleScans(db).CountAsync(ct);

        _currentMessage = $"Done — {reviewed} marked as reviewed, {remaining} remaining";
        _log.LogInformation("Review unapplicable scans: {Reviewed} marked, {Remaining} remaining", reviewed, remaining);

        return new UnapplicableReviewSummary(reviewed, remaining);
    }
}
