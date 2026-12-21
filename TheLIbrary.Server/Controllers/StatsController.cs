using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TheLibrary.Server.Data;
using TheLibrary.Server.Data.Models;

namespace TheLibrary.Server.Controllers;

[ApiController]
[Route("api/[controller]")]
public class StatsController : ControllerBase
{
    private readonly LibraryDbContext _db;
    public StatsController(LibraryDbContext db) { _db = db; }

    [HttpGet]
    public async Task<LibraryStats> Get(CancellationToken ct)
    {
        // Every whole-catalogue book figure in ONE scan, with ownership decided
        // once per book by a left join to the distinct file-linked book ids. As
        // separate COUNTs, each ownership test was a per-row EXISTS (the OR with
        // the manual flags defeats SQL Server's semi-join): ~3 s / 6M reads each.
        var since = DateTime.UtcNow.AddMonths(-12);
        var fileBookIds = _db.LocalBookFiles.Where(l => l.BookId != null).Select(l => l.BookId).Distinct();
        var bookFigures = await (
                from b in _db.Books
                join f in fileBookIds on (int?)b.Id equals f into fj
                from f in fj.DefaultIfEmpty()
                select new
                {
                    Owned = b.ManuallyOwned || b.OwnedDifferentEdition || f != null,
                    b.ReadStatus, b.Wanted, b.Suppressed,
                })
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Count(),
                Owned = g.Count(x => x.Owned),
                Read = g.Count(x => x.ReadStatus == ReadStatus.Read),
                Reading = g.Count(x => x.ReadStatus == ReadStatus.Reading),
                Wanted = g.Count(x => x.Wanted && !x.Suppressed && !x.Owned),
                OwnedUnread = g.Count(x => x.Owned && x.ReadStatus == ReadStatus.Unread),
            })
            .FirstOrDefaultAsync(ct);
        // Kept out of the aggregate above: with the ReadAt date test in it SQL
        // Server chose a serial plan (~3.3 s vs ~1.3 s parallel on the live data).
        var readLast12 = await _db.Books.CountAsync(
            b => b.ReadStatus == ReadStatus.Read && b.ReadAt != null && b.ReadAt >= since, ct);
        var totalBooks = bookFigures?.Total ?? 0;
        var ownedBooks = bookFigures?.Owned ?? 0;
        var missingBooks = totalBooks - ownedBooks;

        var readCount = bookFigures?.Read ?? 0;
        var readingCount = bookFigures?.Reading ?? 0;
        var wantedCount = bookFigures?.Wanted ?? 0;

        var totalAuthors = await _db.Authors.CountAsync(ct);
        var activeAuthors = await _db.Authors.CountAsync(a => a.Status == AuthorStatus.Active, ct);
        var starredAuthors = await _db.Authors.CountAsync(a => a.Priority >= 1, ct);

        // Books read per year (last 10 years).
        var readByYear = await _db.Books
            .AsNoTracking()
            .Where(b => b.ReadStatus == ReadStatus.Read && b.ReadAt != null)
            .GroupBy(b => b.ReadAt!.Value.Year)
            .Select(g => new { Year = g.Key, Count = g.Count() })
            .OrderBy(r => r.Year)
            .ToListAsync(ct);

        // Top 20 genres by book count (owned books only).
        // Driven from the owned ids (file-linked UNION manual/other-edition): a
        // left join here fetched the Subjects text of every book (~900k) before
        // discarding the unowned ones — ~4.1 s vs ~1.1 s for the same 62k rows.
        var ownedIds = _db.LocalBookFiles.Where(l => l.BookId != null).Select(l => l.BookId!.Value)
            .Union(_db.Books.Where(b => b.ManuallyOwned || b.OwnedDifferentEdition).Select(b => b.Id));
        var subjectRows = await _db.Books.AsNoTracking()
            .Where(b => ownedIds.Contains(b.Id) && b.Subjects != null && b.Subjects != "")
            .Select(b => b.Subjects!)
            .ToListAsync(ct);

        var genreCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in subjectRows)
            foreach (var tag in row.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                genreCounts[tag] = genreCounts.TryGetValue(tag, out var n) ? n + 1 : 1;

        var topGenres = genreCounts
            .OrderByDescending(kv => kv.Value)
            .Take(20)
            .Select(kv => new GenreCount(kv.Key, kv.Value))
            .ToList();

        // Author coverage: % of books owned, for starred authors.
        var coverageRaw = await _db.Authors.AsNoTracking()
            .Where(a => a.Priority >= 1 && a.Books.Any())
            .Select(a => new
            {
                a.Id, a.Name, a.Priority,
                Total = a.Books.Count(),
                Owned = a.Books.Count(b => b.ManuallyOwned || b.OwnedDifferentEdition || b.LocalFiles.Any())
            })
            .OrderByDescending(a => a.Priority)
            .ThenBy(a => a.Name)
            .ToListAsync(ct);

        var coverage = coverageRaw.Select(r => new AuthorCoverage(
            r.Id, r.Name, r.Priority, r.Total, r.Owned,
            r.Total == 0 ? 0 : (int)Math.Round(100.0 * r.Owned / r.Total)
        )).ToList();

        // Format breakdown: count of local files by extension (e.g. epub, pdf, mobi).
        var formatRows = await _db.LocalBookFiles.AsNoTracking()
            .Select(f => f.FullPath)
            .ToListAsync(ct);
        var formatCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in formatRows)
        {
            // Folder-pointer rows (classic layout) are directories whose names can
            // contain a dot ("L. Sprague de Camp"), which GetExtension reports as a
            // bogus "format". Real extensions are short and alphanumeric.
            var ext = System.IO.Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            if (ext.Length is > 0 and <= 5 && ext.All(char.IsAsciiLetterOrDigit))
                formatCounts[ext] = formatCounts.TryGetValue(ext, out var n) ? n + 1 : 1;
        }
        var formatBreakdown = formatCounts
            .OrderByDescending(kv => kv.Value)
            .Select(kv => new FormatCount(kv.Key, kv.Value))
            .ToList();

        // Acquisition rate: files added per calendar month over the last 24 months.
        // Upper bound drops files with bogus future timestamps (one on prod read
        // as 2106), which otherwise plotted as a far-future month. Grouped in SQL
        // rather than pulling every timestamp across.
        var now = DateTime.UtcNow;
        var cutoff = now.AddMonths(-24);
        var acquisitionRaw = await _db.LocalBookFiles.AsNoTracking()
            .Where(f => f.ModifiedAt >= cutoff && f.ModifiedAt <= now)
            .GroupBy(f => new { f.ModifiedAt.Year, f.ModifiedAt.Month })
            .Select(g => new { g.Key.Year, g.Key.Month, Count = g.Count() })
            .ToListAsync(ct);
        var acquisitionCounts = acquisitionRaw
            .Select(g => new MonthCount($"{g.Year}-{g.Month:D2}", g.Count))
            .OrderBy(m => m.Month)
            .ToList();

        // Reading insights: pace over the last 12 months and how long the owned,
        // not-yet-read backlog would take to finish at that pace.
        var ownedUnread = bookFigures?.OwnedUnread ?? 0;
        var perMonth = Math.Round(readLast12 / 12.0, 1);
        double? yearsToClearBacklog = readLast12 > 0
            ? Math.Round(ownedUnread / (double)readLast12, 1)
            : (double?)null;
        var insights = new ReadingInsights(readLast12, perMonth, ownedUnread, yearsToClearBacklog);

        return new LibraryStats(
            totalBooks, ownedBooks, missingBooks,
            readCount, readingCount, wantedCount,
            totalAuthors, activeAuthors, starredAuthors,
            readByYear.Select(r => new YearCount(r.Year, r.Count)).ToList(),
            topGenres,
            coverage,
            formatBreakdown,
            acquisitionCounts,
            insights);
    }

    public sealed record LibraryStats(
        int TotalBooks,
        int OwnedBooks,
        int MissingBooks,
        int ReadBooks,
        int ReadingBooks,
        int WantedBooks,
        int TotalAuthors,
        int ActiveAuthors,
        int StarredAuthors,
        IReadOnlyList<YearCount> ReadByYear,
        IReadOnlyList<GenreCount> TopGenres,
        IReadOnlyList<AuthorCoverage> AuthorCoverage,
        IReadOnlyList<FormatCount> FormatBreakdown,
        IReadOnlyList<MonthCount> AcquisitionByMonth,
        ReadingInsights Insights);

    // ReadLast12Months: books finished in the last year. PerMonth: that ÷ 12.
    // OwnedUnread: owned books not yet read. YearsToClearBacklog: OwnedUnread at
    // the last-year pace (null when nothing was read, so pace is unknown).
    public sealed record ReadingInsights(int ReadLast12Months, double PerMonth, int OwnedUnread, double? YearsToClearBacklog);

    public sealed record YearCount(int Year, int Count);
    public sealed record GenreCount(string Genre, int Count);
    public sealed record AuthorCoverage(int Id, string Name, int Priority, int Total, int Owned, int Percent);
    public sealed record FormatCount(string Format, int Count);
    public sealed record MonthCount(string Month, int Count);
}
