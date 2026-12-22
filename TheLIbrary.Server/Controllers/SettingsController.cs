using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TheLibrary.Server.Data;
using TheLibrary.Server.Data.Models;
using TheLibrary.Server.Services.Calibre;
using TheLibrary.Server.Services.OpenLibrary;
using TheLibrary.Server.Services.Pushover;
using TheLibrary.Server.Services.Sync;

namespace TheLibrary.Server.Controllers;

[ApiController]
[Route("api/settings")]
public class SettingsController : ControllerBase
{
    private readonly LibraryDbContext _db;
    private readonly IWebHostEnvironment _env;
    private readonly CoverCacheState _coverCache;
    public SettingsController(LibraryDbContext db, IWebHostEnvironment env, CoverCacheState coverCache)
    {
        _db = db;
        _env = env;
        _coverCache = coverCache;
    }

    public sealed record IncomingDto(string? Path, bool Exists);
    public sealed record UpdateIncoming(string? Path);

    [HttpGet("incoming")]
    public async Task<IncomingDto> GetIncoming(CancellationToken ct)
    {
        var s = await _db.AppSettings
            .FirstOrDefaultAsync(x => x.Key == AppSettingKeys.IncomingFolder, ct);
        var path = string.IsNullOrWhiteSpace(s?.Value) ? null : s!.Value;
        return new IncomingDto(path, path is not null && Directory.Exists(path));
    }

    [HttpPut("incoming")]
    public async Task<IncomingDto> SetIncoming([FromBody] UpdateIncoming body, CancellationToken ct)
    {
        var path = body.Path?.Trim() ?? "";
        var s = await _db.AppSettings
            .FirstOrDefaultAsync(x => x.Key == AppSettingKeys.IncomingFolder, ct);
        if (s is null)
        {
            _db.AppSettings.Add(new AppSetting { Key = AppSettingKeys.IncomingFolder, Value = path });
        }
        else s.Value = path;
        await _db.SaveChangesAsync(ct);
        return new IncomingDto(string.IsNullOrWhiteSpace(path) ? null : path,
            !string.IsNullOrWhiteSpace(path) && Directory.Exists(path));
    }

    public sealed record UnknownFolderDto(string? Path, bool Exists, string DefaultDescription);
    public sealed record UpdateUnknownFolder(string? Path);
    public sealed record UnknownFolderMigrationDto(string? Path, bool Exists, string DefaultDescription, int FoldersMoved, int FilesMoved, int DbRowsUpdated, IReadOnlyList<string> Warnings);

    [HttpGet("unknown-folder")]
    public async Task<UnknownFolderDto> GetUnknownFolder(CancellationToken ct)
    {
        var path = await UnknownFolderResolver.GetCustomPathAsync(_db, ct);
        return new UnknownFolderDto(
            path,
            path is not null && Directory.Exists(path),
            "default: <library-location>/__unknown");
    }

    // Updating the custom __unknown path. When the value changes, every existing
    // author folder in the OLD location (custom path or per-library default) is
    // moved into the NEW location and matching LocalBookFiles rows are rewritten
    // so on-disk and in-DB state stay aligned.
    [HttpPut("unknown-folder")]
    public async Task<ActionResult<UnknownFolderMigrationDto>> SetUnknownFolder(
        [FromBody] UpdateUnknownFolder body,
        CancellationToken ct)
    {
        var newPath = body.Path?.Trim() ?? "";
        var oldCustomPath = await UnknownFolderResolver.GetCustomPathAsync(_db, ct);

        if (newPath.Length > 0)
        {
            try { Directory.CreateDirectory(newPath); }
            catch (Exception ex) { return BadRequest(new { error = $"Cannot create destination: {ex.Message}" }); }
        }

        var locations = await _db.LibraryLocations
            .Where(l => l.Enabled)
            .Select(l => l.Path)
            .ToListAsync(ct);

        // Resolve OLD source roots (where contents currently live).
        var oldRoots = oldCustomPath is not null
            ? new[] { oldCustomPath }
            : locations.Select(l => Path.Combine(l, CalibreScanner.UnknownAuthorFolder)).ToArray();

        // Destination: the new custom path, or the primary library location's
        // default __unknown if the setting is being cleared.
        string newRoot;
        if (newPath.Length > 0)
        {
            newRoot = newPath;
        }
        else
        {
            var primary = await _db.LibraryLocations
                .Where(l => l.Enabled && l.IsPrimary)
                .Select(l => l.Path)
                .FirstOrDefaultAsync(ct)
                ?? locations.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(primary))
                return BadRequest(new { error = "No primary library location is set." });
            newRoot = Path.Combine(primary, CalibreScanner.UnknownAuthorFolder);
        }

        int foldersMoved = 0, filesMoved = 0, dbRowsUpdated = 0;
        var warnings = new List<string>();
        var pathRewrites = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var oldRoot in oldRoots)
        {
            if (!Directory.Exists(oldRoot)) continue;
            if (string.Equals(
                    Path.GetFullPath(oldRoot).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(newRoot).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
                continue;

            Directory.CreateDirectory(newRoot);

            // FLATTEN into the new quarantine root — the quarantine is loose
            // files only, never author/title subfolders. Moving each author
            // folder wholesale (the old behaviour) would just recreate the
            // folder tree under the new root.
            foreach (var authorDir in Directory.GetDirectories(oldRoot))
            {
                var folderName = Path.GetFileName(authorDir);
                try
                {
                    foldersMoved++;
                    filesMoved += Services.Sync.UnknownQuarantine.FlattenFolderIntoRoot(newRoot, authorDir, pathRewrites);
                }
                catch (Exception ex)
                {
                    warnings.Add($"{folderName}: {ex.Message}");
                }
            }
            // Any loose files sitting directly in the old root move across too.
            foreach (var file in Directory.EnumerateFiles(oldRoot))
            {
                try
                {
                    pathRewrites[file] = Services.Sync.UnknownQuarantine.MoveFileFlat(newRoot, file);
                    filesMoved++;
                }
                catch (Exception ex) { warnings.Add($"{Path.GetFileName(file)}: {ex.Message}"); }
            }

            try
            {
                if (Directory.Exists(oldRoot) && !Directory.EnumerateFileSystemEntries(oldRoot).Any())
                    Directory.Delete(oldRoot);
            }
            catch { /* best effort */ }
        }

        if (pathRewrites.Count > 0)
        {
            var oldFullPaths = pathRewrites.Keys.ToList();
            var affected = await _db.LocalBookFiles
                .Where(f => oldFullPaths.Contains(f.FullPath))
                .ToListAsync(ct);
            foreach (var row in affected)
            {
                if (pathRewrites.TryGetValue(row.FullPath, out var newFullPath))
                {
                    row.FullPath = newFullPath;
                    dbRowsUpdated++;
                }
            }
        }

        // Content scans / integrity checks / full-text rows follow their files too,
        // so moved untracked files keep their guesses instead of being re-scanned.
        // Save the LocalBookFiles first so a rewrite failure can't lose them (the
        // files have already moved); the rewrite itself is best-effort.
        await _db.SaveChangesAsync(ct);
        try
        {
            dbRowsUpdated += await Services.Sync.QuarantinePathRewriter.ApplyAsync(_db, pathRewrites, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add($"Could not carry scan/index rows to the new folder: {ex.Message}");
            _db.ChangeTracker.Clear();
        }

        var settingRow = await _db.AppSettings
            .FirstOrDefaultAsync(s => s.Key == AppSettingKeys.UnknownFolder, ct);
        if (settingRow is null)
            _db.AppSettings.Add(new AppSetting { Key = AppSettingKeys.UnknownFolder, Value = newPath });
        else
            settingRow.Value = newPath;
        await _db.SaveChangesAsync(ct);

        // Immediately reindex the unknown/quarantine table so the content-scan
        // job sees the new paths without waiting for the next full Sync.
        await UnknownFileIndexer.RescanAsync(_db, locations, ct);

        var resolvedPath = newPath.Length > 0 ? newPath : null;
        return new UnknownFolderMigrationDto(
            resolvedPath,
            resolvedPath is not null && Directory.Exists(resolvedPath),
            "default: <library-location>/__unknown",
            foldersMoved,
            filesMoved,
            dbRowsUpdated,
            warnings);
    }

    private static string UniqueDirectory(string parent, string preferredLeaf)
    {
        var dest = Path.Combine(parent, preferredLeaf);
        if (!Directory.Exists(dest)) return dest;
        for (int n = 1; ; n++)
        {
            dest = Path.Combine(parent, $"{preferredLeaf}_{n}");
            if (!Directory.Exists(dest)) return dest;
        }
    }

    // Resilient recursive walk — skip nothing (Hidden/System/symlinks all
    // count) and don't abort on an unreadable subfolder.
    private static readonly EnumerationOptions UnknownWalk = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
    };

    // Sentinel extension key for files that have no extension at all.
    private const string NoExtensionKey = "(none)";

    private async Task<IReadOnlyList<string>> EnabledLibraryRootsAsync(CancellationToken ct)
        => await _db.LibraryLocations.AsNoTracking()
            .Where(l => l.Enabled)
            .Select(l => l.Path)
            .ToListAsync(ct);

    public sealed record UnknownFileTypeRow(string Extension, int Count);
    public sealed record UnknownFileTypesDto(
        IReadOnlyList<string> Roots,
        IReadOnlyList<string> MissingRoots,
        int Total,
        IReadOnlyList<UnknownFileTypeRow> Types);

    // Counts every file in the __unknown quarantine folder grouped by extension
    // (lowercased; "(none)" for extensionless files). No per-file stat, so it's
    // a straight directory walk — but at hundreds of thousands of files it can
    // still take a little while, hence it's a user-triggered scan.
    [HttpGet("unknown-folder/file-types")]
    public async Task<ActionResult<UnknownFileTypesDto>> UnknownFileTypes(CancellationToken ct)
    {
        var roots = await UnknownFolderResolver.GetSourceRootsAsync(_db, await EnabledLibraryRootsAsync(ct), ct);
        var missing = new List<string>();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var total = 0;

        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) { missing.Add(root); continue; }
            foreach (var file in Directory.EnumerateFiles(root, "*", UnknownWalk))
            {
                ct.ThrowIfCancellationRequested();
                var ext = Path.GetExtension(file);
                var key = string.IsNullOrEmpty(ext) ? NoExtensionKey : ext.ToLowerInvariant();
                counts[key] = counts.TryGetValue(key, out var n) ? n + 1 : 1;
                total++;
            }
        }

        var types = counts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new UnknownFileTypeRow(kv.Key, kv.Value))
            .ToList();
        return Ok(new UnknownFileTypesDto(roots, missing, total, types));
    }

    public sealed record PurgeUnknownTypeRequest(string Extension);
    public sealed record PurgeUnknownTypeResult(string Extension, int Deleted, int Failed, IReadOnlyList<string> Errors);

    // Deletes every file of the given extension under the __unknown quarantine
    // root(s). "(none)" purges extensionless files. Files are collected first,
    // then deleted, so the lazy directory walk isn't mutated mid-enumeration.
    // Only files are removed; empty folders are left for the flatten job.
    [HttpPost("unknown-folder/purge")]
    public async Task<ActionResult<PurgeUnknownTypeResult>> PurgeUnknownFileType(
        [FromBody] PurgeUnknownTypeRequest body, CancellationToken ct)
    {
        var raw = body.Extension?.Trim();
        if (string.IsNullOrEmpty(raw)) return BadRequest(new { error = "Extension is required." });

        var noExt = string.Equals(raw, NoExtensionKey, StringComparison.OrdinalIgnoreCase);
        var ext = noExt ? "" : (raw.StartsWith('.') ? raw : "." + raw).ToLowerInvariant();

        var roots = await UnknownFolderResolver.GetSourceRootsAsync(_db, await EnabledLibraryRootsAsync(ct), ct);

        var toDelete = new List<string>();
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            foreach (var file in Directory.EnumerateFiles(root, "*", UnknownWalk))
            {
                ct.ThrowIfCancellationRequested();
                var fext = Path.GetExtension(file);
                var match = noExt
                    ? string.IsNullOrEmpty(fext)
                    : string.Equals(fext, ext, StringComparison.OrdinalIgnoreCase);
                if (match) toDelete.Add(file);
            }
        }

        var deleted = 0;
        var failed = 0;
        var errors = new List<string>();
        foreach (var file in toDelete)
        {
            ct.ThrowIfCancellationRequested();
            try { System.IO.File.Delete(file); deleted++; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                failed++;
                if (errors.Count < 50) errors.Add($"{Path.GetFileName(file)}: {e.Message}");
            }
        }

        // Keep the ebook index in step: if we purged an ebook extension, drop the
        // matching UnknownFiles rows (junk extensions are never indexed there).
        if (!noExt && deleted > 0 && CalibreScanner.EbookExtensions.Contains(ext))
        {
            for (var i = 0; i < toDelete.Count; i += 1000)
            {
                var slice = toDelete.Skip(i).Take(1000).ToList();
                await _db.UnknownFiles.Where(u => slice.Contains(u.FullPath)).ExecuteDeleteAsync(ct);
            }
        }

        return Ok(new PurgeUnknownTypeResult(noExt ? NoExtensionKey : ext, deleted, failed, errors));
    }

    // Pushover credentials are stored in AppSettings. Both keys must be set
    // for notifications to fire; either being blank disables the feature.
    // Write-only, like the download/LLM keys: GET reports whether each is set, never
    // the value; PUT keeps the stored value when a field is blank, and Clear removes both.
    public sealed record PushoverDto(bool AppTokenSet, bool UserKeySet, bool Configured);
    public sealed record UpdatePushover(string? AppToken, string? UserKey, bool Clear = false);
    public sealed record PushoverTestResult(bool Sent, string? Error);

    [HttpGet("pushover")]
    public async Task<PushoverDto> GetPushover(CancellationToken ct)
    {
        var rows = await _db.AppSettings
            .AsNoTracking()
            .Where(s => s.Key == AppSettingKeys.PushoverAppToken
                     || s.Key == AppSettingKeys.PushoverUserKey)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        rows.TryGetValue(AppSettingKeys.PushoverAppToken, out var token);
        rows.TryGetValue(AppSettingKeys.PushoverUserKey, out var user);
        var tokenSet = !string.IsNullOrWhiteSpace(token);
        var userSet = !string.IsNullOrWhiteSpace(user);
        return new PushoverDto(tokenSet, userSet, tokenSet && userSet);
    }

    [HttpPut("pushover")]
    public async Task<ActionResult<PushoverDto>> SetPushover(
        [FromBody] UpdatePushover body, CancellationToken ct)
    {
        await UpsertSecretAsync(AppSettingKeys.PushoverAppToken, body.AppToken, body.Clear, ct);
        await UpsertSecretAsync(AppSettingKeys.PushoverUserKey, body.UserKey, body.Clear, ct);
        await _db.SaveChangesAsync(ct);
        return await GetPushover(ct);
    }

    // Fire a test push so the user can verify credentials before relying on
    // them for nightly book alerts. The body is allowed to override the
    // stored values so a typo can be tested without saving first; a field left blank
    // falls back to the stored value, which the client never sees.
    [HttpPost("pushover/test")]
    public async Task<PushoverTestResult> TestPushover(
        [FromBody] UpdatePushover? body,
        [FromServices] PushoverClient client,
        CancellationToken ct)
    {
        (string? Token, string? User)? overrideCreds = null;
        if (body is not null
            && (!string.IsNullOrWhiteSpace(body.AppToken) || !string.IsNullOrWhiteSpace(body.UserKey)))
        {
            var stored = await client.GetCredentialsAsync(ct);
            overrideCreds = (
                string.IsNullOrWhiteSpace(body.AppToken) ? stored.Token : body.AppToken.Trim(),
                string.IsNullOrWhiteSpace(body.UserKey) ? stored.User : body.UserKey.Trim());
        }
        var result = await client.SendAsync(
            overrideCreds,
            title: "TheLibrary test alert",
            message: "Pushover credentials look good — new-book notifications will use this device.",
            url: null,
            ct);
        return new PushoverTestResult(result.Sent, result.Error);
    }

    // Optional ISBN-resolution fallback credentials, tried in this order after
    // OpenLibrary for ISBNs it can't resolve (self-published / KDP / indie): ISBNdb
    // (paid, checked first when configured), Google Books (free, 1,000/day), Hardcover
    // (free). Each unset ⇒ that source is off. Keys are write-only: GET reports only
    // whether each is set; PUT keeps the stored key when the field is blank, and the
    // matching Clear flag removes it.
    public sealed record IsbnFallbacksDto(
        bool LocEnabled,
        bool GoogleConfigured, bool HardcoverConfigured, bool IsbndbConfigured,
        int MaxFailedAttempts);
    public sealed record UpdateIsbnFallbacks(
        string? GoogleBooksKey, string? HardcoverToken, string? IsbndbKey, bool? LocEnabled,
        int? MaxFailedAttempts,
        bool ClearGoogleBooks = false, bool ClearHardcover = false, bool ClearIsbndb = false);

    [HttpGet("isbn-fallbacks")]
    public async Task<IsbnFallbacksDto> GetIsbnFallbacks(CancellationToken ct)
    {
        var rows = await _db.AppSettings.AsNoTracking()
            .Where(s => s.Key == AppSettingKeys.GoogleBooksApiKey
                     || s.Key == AppSettingKeys.HardcoverApiToken
                     || s.Key == AppSettingKeys.IsbndbApiKey
                     || s.Key == AppSettingKeys.LocEnabled
                     || s.Key == AppSettingKeys.IsbnResolveMaxFailedAttempts)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        rows.TryGetValue(AppSettingKeys.GoogleBooksApiKey, out var google);
        rows.TryGetValue(AppSettingKeys.HardcoverApiToken, out var hardcover);
        rows.TryGetValue(AppSettingKeys.IsbndbApiKey, out var isbndb);
        rows.TryGetValue(AppSettingKeys.LocEnabled, out var loc);
        var maxFailed = ReadInt(rows, AppSettingKeys.IsbnResolveMaxFailedAttempts,
            Services.OpenLibrary.IsbnResolutionService.DefaultMaxFailedAttempts);
        return new IsbnFallbacksDto(
            !string.IsNullOrWhiteSpace(loc),
            !string.IsNullOrWhiteSpace(google), !string.IsNullOrWhiteSpace(hardcover), !string.IsNullOrWhiteSpace(isbndb),
            maxFailed);
    }

    [HttpPut("isbn-fallbacks")]
    public async Task<ActionResult<IsbnFallbacksDto>> SetIsbnFallbacks(
        [FromBody] UpdateIsbnFallbacks body, CancellationToken ct)
    {
        if (body.MaxFailedAttempts is <= 0)
            return BadRequest(new { error = "Give-up attempts must be greater than zero." });

        var loc = body.LocEnabled == true ? "true" : "";
        var maxFailed = body.MaxFailedAttempts ?? Services.OpenLibrary.IsbnResolutionService.DefaultMaxFailedAttempts;
        await UpsertSecretAsync(AppSettingKeys.GoogleBooksApiKey, body.GoogleBooksKey, body.ClearGoogleBooks, ct);
        await UpsertSecretAsync(AppSettingKeys.HardcoverApiToken, body.HardcoverToken, body.ClearHardcover, ct);
        await UpsertSecretAsync(AppSettingKeys.IsbndbApiKey, body.IsbndbKey, body.ClearIsbndb, ct);
        await UpsertSettingAsync(AppSettingKeys.LocEnabled, loc, ct);
        await UpsertSettingAsync(AppSettingKeys.IsbnResolveMaxFailedAttempts, maxFailed.ToString(), ct);
        await _db.SaveChangesAsync(ct);
        return await GetIsbnFallbacks(ct);
    }

    public sealed record OpenLibraryIdentityDto(
        string AppName, string ContactEmail, bool Identified, string UserAgent);
    public sealed record UpdateOpenLibraryIdentity(string? AppName, string? ContactEmail);

    // The OpenLibrary User-Agent identity (app name + contact email). Stored in
    // the database so it stays out of the git repo and is set per deployment.
    [HttpGet("openlibrary")]
    public ActionResult<OpenLibraryIdentityDto> GetOpenLibrary([FromServices] OpenLibrarySettings ol)
        => new OpenLibraryIdentityDto(ol.AppName, ol.ContactEmail, ol.IsIdentified, ol.UserAgent);

    [HttpPut("openlibrary")]
    public async Task<ActionResult<OpenLibraryIdentityDto>> SetOpenLibrary(
        [FromBody] UpdateOpenLibraryIdentity body,
        [FromServices] OpenLibrarySettings ol,
        CancellationToken ct)
    {
        var email = body.ContactEmail?.Trim() ?? "";
        if (email.Length > 0 && (!email.Contains('@') || email.Contains(' ')))
            return BadRequest(new { error = "Contact email doesn't look like an email address." });

        await ol.UpdateAsync(body.AppName, email, ct);
        return new OpenLibraryIdentityDto(ol.AppName, ol.ContactEmail, ol.IsIdentified, ol.UserAgent);
    }

    public sealed record RefreshLimitsDto(int MaxAuthorsPerRun, int MaxEarlyWhenNoneDue, int MaxEarlyDaysAhead);
    public sealed record RefreshCadenceDto(int RecentDays, int MidDays, int DormantDays, int OldOrEmptyDays);
    public sealed record DuplicateFormatPreferenceDto(string[] Formats);

    // Limits for the refresh-due-works job: how many authors it refreshes per
    // run (0 = no limit), and how many to refresh early when none are due.
    [HttpGet("refresh-limits")]
    public async Task<RefreshLimitsDto> GetRefreshLimits(CancellationToken ct)
    {
        var rows = await _db.AppSettings
            .Where(s => s.Key == AppSettingKeys.RefreshMaxAuthorsPerRun
                     || s.Key == AppSettingKeys.RefreshEarlyWhenNoneDue
                     || s.Key == AppSettingKeys.RefreshEarlyMaxDaysAhead)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        return new RefreshLimitsDto(
            ReadInt(rows, AppSettingKeys.RefreshMaxAuthorsPerRun, 0),
            ReadInt(rows, AppSettingKeys.RefreshEarlyWhenNoneDue, 200),
            ReadInt(rows, AppSettingKeys.RefreshEarlyMaxDaysAhead, 0));
    }

    [HttpPut("refresh-limits")]
    public async Task<ActionResult<RefreshLimitsDto>> SetRefreshLimits(
        [FromBody] RefreshLimitsDto body, CancellationToken ct)
    {
        if (body.MaxAuthorsPerRun < 0 || body.MaxEarlyWhenNoneDue < 0 || body.MaxEarlyDaysAhead < 0)
            return BadRequest(new { error = "Values cannot be negative." });

        await UpsertSettingAsync(AppSettingKeys.RefreshMaxAuthorsPerRun,
            body.MaxAuthorsPerRun.ToString(), ct);
        await UpsertSettingAsync(AppSettingKeys.RefreshEarlyWhenNoneDue,
            body.MaxEarlyWhenNoneDue.ToString(), ct);
        await UpsertSettingAsync(AppSettingKeys.RefreshEarlyMaxDaysAhead,
            body.MaxEarlyDaysAhead.ToString(), ct);
        await _db.SaveChangesAsync(ct);
        return new RefreshLimitsDto(body.MaxAuthorsPerRun, body.MaxEarlyWhenNoneDue, body.MaxEarlyDaysAhead);
    }

    public sealed record JobLimitsDto(
        int PromoteManualBooks, int ResolveWorks, int ResolveIsbns, int RetryIsbnMisses,
        int AssignAuthors, int AutoReplaceDamaged, int PruneAuthors, int VerifyArchiveDuplicates,
        int ReviewUnapplicableScans);

    // Per-run caps for the capped background jobs that don't already have their own
    // Settings control. Each falls back to the job's built-in default const, so an
    // unset value behaves exactly as before.
    [HttpGet("job-limits")]
    public async Task<JobLimitsDto> GetJobLimits(CancellationToken ct)
    {
        var rows = await _db.AppSettings
            .Where(s => s.Key == AppSettingKeys.PromoteManualBooksMaxPerRun
                     || s.Key == AppSettingKeys.ResolveWorksMaxPerRun
                     || s.Key == AppSettingKeys.ResolveIsbnsMaxPerRun
                     || s.Key == AppSettingKeys.RetryIsbnMissesMaxPerRun
                     || s.Key == AppSettingKeys.AssignAuthorsMaxPerRun
                     || s.Key == AppSettingKeys.AutoReplaceDamagedMaxPerRun
                     || s.Key == AppSettingKeys.PruneAuthorsMaxPerRun
                     || s.Key == AppSettingKeys.VerifyArchiveDuplicatesMaxPerRun
                     || s.Key == AppSettingKeys.ReviewUnapplicableScansMaxPerRun)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        return new JobLimitsDto(
            ReadInt(rows, AppSettingKeys.PromoteManualBooksMaxPerRun, Services.Sync.ManualBookPromotionService.MaxPerRun),
            ReadInt(rows, AppSettingKeys.ResolveWorksMaxPerRun, Services.Sync.WorkResolutionService.MaxPerRun),
            ReadInt(rows, AppSettingKeys.ResolveIsbnsMaxPerRun, Services.Sync.IsbnResolutionCatchupService.MaxPerRun),
            ReadInt(rows, AppSettingKeys.RetryIsbnMissesMaxPerRun, Services.Sync.IsbnMissRetryService.MaxPerRun),
            ReadInt(rows, AppSettingKeys.AssignAuthorsMaxPerRun, Services.Sync.UntrackedAuthorAssignmentService.MaxPerRun),
            ReadInt(rows, AppSettingKeys.AutoReplaceDamagedMaxPerRun, Services.Download.AutoReplaceDamagedService.MaxPerRun),
            ReadInt(rows, AppSettingKeys.PruneAuthorsMaxPerRun, Services.Sync.AuthorPruneService.MaxPerRun),
            ReadInt(rows, AppSettingKeys.VerifyArchiveDuplicatesMaxPerRun, Services.Sync.DuplicateContentArchiveService.MaxPerRun),
            ReadInt(rows, AppSettingKeys.ReviewUnapplicableScansMaxPerRun, Services.Sync.ReviewUnapplicableScansService.MaxPerRun));
    }

    [HttpPut("job-limits")]
    public async Task<ActionResult<JobLimitsDto>> SetJobLimits([FromBody] JobLimitsDto body, CancellationToken ct)
    {
        if (body.PromoteManualBooks <= 0 || body.ResolveWorks <= 0 || body.ResolveIsbns <= 0
            || body.RetryIsbnMisses <= 0
            || body.AssignAuthors <= 0 || body.AutoReplaceDamaged <= 0 || body.PruneAuthors <= 0
            || body.VerifyArchiveDuplicates <= 0 || body.ReviewUnapplicableScans <= 0)
            return BadRequest(new { error = "Each per-run limit must be greater than zero." });

        await UpsertSettingAsync(AppSettingKeys.PromoteManualBooksMaxPerRun, body.PromoteManualBooks.ToString(), ct);
        await UpsertSettingAsync(AppSettingKeys.ResolveWorksMaxPerRun, body.ResolveWorks.ToString(), ct);
        await UpsertSettingAsync(AppSettingKeys.ResolveIsbnsMaxPerRun, body.ResolveIsbns.ToString(), ct);
        await UpsertSettingAsync(AppSettingKeys.RetryIsbnMissesMaxPerRun, body.RetryIsbnMisses.ToString(), ct);
        await UpsertSettingAsync(AppSettingKeys.AssignAuthorsMaxPerRun, body.AssignAuthors.ToString(), ct);
        await UpsertSettingAsync(AppSettingKeys.AutoReplaceDamagedMaxPerRun, body.AutoReplaceDamaged.ToString(), ct);
        await UpsertSettingAsync(AppSettingKeys.PruneAuthorsMaxPerRun, body.PruneAuthors.ToString(), ct);
        await UpsertSettingAsync(AppSettingKeys.VerifyArchiveDuplicatesMaxPerRun, body.VerifyArchiveDuplicates.ToString(), ct);
        await UpsertSettingAsync(AppSettingKeys.ReviewUnapplicableScansMaxPerRun, body.ReviewUnapplicableScans.ToString(), ct);
        await _db.SaveChangesAsync(ct);
        return body;
    }

    public sealed record ResetPromoteChecksResult(int Cleared);

    // Clears the "OL last-checked" timestamp on every manual book so the
    // promote-manual-books job re-checks them all from scratch (oldest-first) over
    // its next runs. Use after raising the per-run limit, or to force a full
    // re-sweep when OpenLibrary has since listed titles it previously couldn't find.
    [HttpPost("reset-promote-checks")]
    public async Task<ResetPromoteChecksResult> ResetPromoteChecks(CancellationToken ct)
    {
        var cleared = await _db.Books
            .Where(b => b.OpenLibraryWorkKey.StartsWith(ManualWorkKey.Prefix) && b.PromoteCheckedAt != null)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.PromoteCheckedAt, _ => (DateTime?)null), ct);
        return new ResetPromoteChecksResult(cleared);
    }

    [HttpGet("refresh-cadence")]
    public async Task<RefreshCadenceDto> GetRefreshCadence(CancellationToken ct)
    {
        var rows = await _db.AppSettings
            .Where(s => s.Key == AppSettingKeys.RefreshCadenceRecentDays
                     || s.Key == AppSettingKeys.RefreshCadenceMidDays
                     || s.Key == AppSettingKeys.RefreshCadenceDormantDays
                     || s.Key == AppSettingKeys.RefreshCadenceOldOrEmptyDays)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);

        var defaults = TheLibrary.Server.Services.Sync.AuthorRefresher.RefreshCadenceSettings.Defaults;
        return new RefreshCadenceDto(
            ReadInt(rows, AppSettingKeys.RefreshCadenceRecentDays, defaults.RecentDays),
            ReadInt(rows, AppSettingKeys.RefreshCadenceMidDays, defaults.MidDays),
            ReadInt(rows, AppSettingKeys.RefreshCadenceDormantDays, defaults.DormantDays),
            ReadInt(rows, AppSettingKeys.RefreshCadenceOldOrEmptyDays, defaults.OldOrEmptyDays));
    }

    [HttpPut("refresh-cadence")]
    public async Task<ActionResult<RefreshCadenceDto>> SetRefreshCadence(
        [FromBody] RefreshCadenceDto body, CancellationToken ct)
    {
        if (body.RecentDays <= 0 || body.MidDays <= 0 || body.DormantDays <= 0 || body.OldOrEmptyDays <= 0)
            return BadRequest(new { error = "Cadence values must be greater than zero." });

        await UpsertSettingAsync(AppSettingKeys.RefreshCadenceRecentDays, body.RecentDays.ToString(), ct);
        await UpsertSettingAsync(AppSettingKeys.RefreshCadenceMidDays, body.MidDays.ToString(), ct);
        await UpsertSettingAsync(AppSettingKeys.RefreshCadenceDormantDays, body.DormantDays.ToString(), ct);
        await UpsertSettingAsync(AppSettingKeys.RefreshCadenceOldOrEmptyDays, body.OldOrEmptyDays.ToString(), ct);
        await _db.SaveChangesAsync(ct);

        return new RefreshCadenceDto(body.RecentDays, body.MidDays, body.DormantDays, body.OldOrEmptyDays);
    }

    [HttpGet("duplicate-format-preference")]
    public async Task<DuplicateFormatPreferenceDto> GetDuplicateFormatPreference(CancellationToken ct)
    {
        var row = await _db.AppSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == AppSettingKeys.DuplicateFormatPreference, ct);
        var formats = ParseFormats(row?.Value);
        return new DuplicateFormatPreferenceDto(formats.Length > 0 ? formats : BooksController.DefaultFormatPreference);
    }

    [HttpPut("duplicate-format-preference")]
    public async Task<ActionResult<DuplicateFormatPreferenceDto>> SetDuplicateFormatPreference(
        [FromBody] DuplicateFormatPreferenceDto body,
        CancellationToken ct)
    {
        var cleaned = (body.Formats ?? Array.Empty<string>())
            .Select(f => f?.Trim().TrimStart('.').ToLowerInvariant())
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => f!) // Where above guarantees non-null/non-empty
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (cleaned.Length == 0)
            return BadRequest(new { error = "At least one format is required." });

        await UpsertSettingAsync(AppSettingKeys.DuplicateFormatPreference, string.Join(';', cleaned), ct);
        await _db.SaveChangesAsync(ct);
        return new DuplicateFormatPreferenceDto(cleaned);
    }

    public sealed record DuplicateContentMatchThresholdDto(double Percent);

    // Minimum word-overlap percentage two duplicate copies' extracted text must
    // reach before the content-verified auto-archive job (verify-archive-duplicates)
    // will touch them. Unset = the job's own default (90%).
    [HttpGet("duplicate-content-match-threshold")]
    public async Task<DuplicateContentMatchThresholdDto> GetDuplicateContentMatchThreshold(CancellationToken ct)
    {
        var row = await _db.AppSettings.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == AppSettingKeys.DuplicateContentMatchThreshold, ct);
        var pct = double.TryParse(row?.Value, out var v) && v is > 0 and <= 100
            ? v
            : Services.Sync.DuplicateContentArchiveService.DefaultMatchThresholdPercent;
        return new DuplicateContentMatchThresholdDto(pct);
    }

    [HttpPut("duplicate-content-match-threshold")]
    public async Task<ActionResult<DuplicateContentMatchThresholdDto>> SetDuplicateContentMatchThreshold(
        [FromBody] DuplicateContentMatchThresholdDto body, CancellationToken ct)
    {
        if (body.Percent is <= 0 or > 100)
            return BadRequest(new { error = "Percent must be greater than 0 and at most 100." });

        await UpsertSettingAsync(AppSettingKeys.DuplicateContentMatchThreshold, body.Percent.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
        await _db.SaveChangesAsync(ct);
        return new DuplicateContentMatchThresholdDto(body.Percent);
    }

    public sealed record ArchiveFolderDto(string FolderName);

    [HttpGet("archive-folder")]
    public async Task<ArchiveFolderDto> GetArchiveFolder(CancellationToken ct)
    {
        var row = await _db.AppSettings.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == AppSettingKeys.DedupeArchiveFolder, ct);
        return new ArchiveFolderDto(string.IsNullOrWhiteSpace(row?.Value) ? "__archive" : row!.Value.Trim());
    }

    [HttpPut("archive-folder")]
    public async Task<ActionResult<ArchiveFolderDto>> SetArchiveFolder(
        [FromBody] ArchiveFolderDto body, CancellationToken ct)
    {
        var name = body.FolderName?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(name))
            return BadRequest(new { error = "Folder name cannot be empty." });
        // Prevent path traversal regardless of form.
        if (name.Contains(".."))
            return BadRequest(new { error = "Folder name must not contain '..'." });
        // Two accepted forms: a simple leaf name (created inside each library
        // root) or a full absolute path (a single fixed archive location).
        // Anything in between — a relative path with separators — is rejected.
        if (!Path.IsPathFullyQualified(name) && (name.Contains('/') || name.Contains('\\')))
            return BadRequest(new { error = "Use either a simple folder name or a full absolute path." });
        await UpsertSettingAsync(AppSettingKeys.DedupeArchiveFolder, name, ct);
        await _db.SaveChangesAsync(ct);
        return new ArchiveFolderDto(name);
    }

    public sealed record ResetAssignAttemptsResult(int Cleared);

    // Clears the durable "assign attempted" marker on every content-scan row, so
    // the "assign untracked books to authors" job re-evaluates the whole backlog
    // from scratch on its next run. The job otherwise permanently skips rows it
    // previously couldn't resolve — reset this after adding authors (or fixing
    // metadata) that might now let those rows match.
    [HttpPost("reset-assign-attempts")]
    public async Task<ResetAssignAttemptsResult> ResetAssignAttempts(CancellationToken ct)
    {
        var cleared = await _db.BookContentScans
            .Where(c => c.AssignAttemptedAt != null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.AssignAttemptedAt, _ => (DateTime?)null), ct);
        return new ResetAssignAttemptsResult(cleared);
    }

    public sealed record ResetLlmAttemptsResult(int Cleared);

    // Clears the "LLM attempted" marker on untracked content-scan rows so the
    // (paid) llm-identify job re-evaluates them on its next run. Use after raising
    // the daily cap, switching provider/model, or improving the prompt — otherwise
    // a file the LLM previously couldn't place is never re-sent.
    [HttpPost("reset-llm-attempts")]
    public async Task<ResetLlmAttemptsResult> ResetLlmAttempts(CancellationToken ct)
    {
        var cleared = await _db.BookContentScans
            .Where(c => c.Source == "untracked" && c.LlmAttemptedAt != null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.LlmAttemptedAt, _ => (DateTime?)null), ct);
        return new ResetLlmAttemptsResult(cleared);
    }

    public sealed record ResetIsbnMissesResult(int Cleared);

    // Drops every INCOMPLETE cached ISBN resolution — a total miss (no title), OR a
    // partial one that has a title but NO author (common for authorless OpenLibrary
    // works). The resolve-isbns job then re-resolves them, giving the fallback sources
    // a fresh chance to supply what's missing. Fully-resolved rows (title AND author)
    // are kept. Use this after enabling / adding a fallback source.
    [HttpPost("reset-isbn-misses")]
    public async Task<ResetIsbnMissesResult> ResetIsbnMisses(CancellationToken ct)
    {
        var cleared = await _db.IsbnResolutions
            .Where(r => r.AuthorName == null)
            .ExecuteDeleteAsync(ct);
        return new ResetIsbnMissesResult(cleared);
    }

    public sealed record CoverHoverDto(bool Enabled, double Scale);

    [HttpGet("cover-hover")]
    public async Task<CoverHoverDto> GetCoverHover(CancellationToken ct)
    {
        var rows = await _db.AppSettings.AsNoTracking()
            .Where(s => s.Key == AppSettingKeys.CoverHoverEnabled || s.Key == AppSettingKeys.CoverHoverScale)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        var enabled = rows.TryGetValue(AppSettingKeys.CoverHoverEnabled, out var e)
            && string.Equals(e, "true", StringComparison.OrdinalIgnoreCase);
        var scale = rows.TryGetValue(AppSettingKeys.CoverHoverScale, out var sv)
            && double.TryParse(sv, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var s)
            ? s : 1.0;
        return new CoverHoverDto(enabled, ClampScale(scale));
    }

    [HttpPut("cover-hover")]
    public async Task<ActionResult<CoverHoverDto>> SetCoverHover([FromBody] CoverHoverDto body, CancellationToken ct)
    {
        var scale = ClampScale(body.Scale);
        await UpsertSettingAsync(AppSettingKeys.CoverHoverEnabled, body.Enabled ? "true" : "false", ct);
        await UpsertSettingAsync(AppSettingKeys.CoverHoverScale,
            scale.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
        await _db.SaveChangesAsync(ct);
        return new CoverHoverDto(body.Enabled, scale);
    }

    public sealed record DownloadDto(
        string? NewznabUrl, bool NewznabKeySet,
        string? SabnzbdUrl, bool SabnzbdKeySet, string? SabnzbdCategory, bool Ready);
    // Keys are write-only from the client's perspective: GET reports whether one
    // is set (never the value); PUT updates a key only when a non-empty value is
    // supplied, so re-saving the form doesn't wipe an existing key.
    public sealed record UpdateDownloadDto(
        string? NewznabUrl, string? NewznabApiKey,
        string? SabnzbdUrl, string? SabnzbdApiKey, string? SabnzbdCategory);

    [HttpGet("download")]
    public async Task<DownloadDto> GetDownload(CancellationToken ct)
    {
        var s = await _db.AppSettings.AsNoTracking()
            .Where(x => x.Key == AppSettingKeys.NewznabUrl || x.Key == AppSettingKeys.NewznabApiKey
                     || x.Key == AppSettingKeys.SabnzbdUrl || x.Key == AppSettingKeys.SabnzbdApiKey
                     || x.Key == AppSettingKeys.SabnzbdCategory)
            .ToDictionaryAsync(x => x.Key, x => x.Value, ct);
        string? V(string k) => s.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
        var newznabKeySet = V(AppSettingKeys.NewznabApiKey) is not null;
        var sabKeySet = V(AppSettingKeys.SabnzbdApiKey) is not null;
        var ready = V(AppSettingKeys.NewznabUrl) is not null && newznabKeySet
                 && V(AppSettingKeys.SabnzbdUrl) is not null && sabKeySet;
        return new DownloadDto(V(AppSettingKeys.NewznabUrl), newznabKeySet,
            V(AppSettingKeys.SabnzbdUrl), sabKeySet, V(AppSettingKeys.SabnzbdCategory), ready);
    }

    [HttpPut("download")]
    public async Task<ActionResult<DownloadDto>> SetDownload([FromBody] UpdateDownloadDto body, CancellationToken ct)
    {
        await UpsertSettingAsync(AppSettingKeys.NewznabUrl, body.NewznabUrl?.Trim() ?? "", ct);
        await UpsertSettingAsync(AppSettingKeys.SabnzbdUrl, body.SabnzbdUrl?.Trim() ?? "", ct);
        await UpsertSettingAsync(AppSettingKeys.SabnzbdCategory, body.SabnzbdCategory?.Trim() ?? "", ct);
        // Only overwrite a key when a new non-empty value is provided.
        if (!string.IsNullOrWhiteSpace(body.NewznabApiKey))
            await UpsertSettingAsync(AppSettingKeys.NewznabApiKey, body.NewznabApiKey.Trim(), ct);
        if (!string.IsNullOrWhiteSpace(body.SabnzbdApiKey))
            await UpsertSettingAsync(AppSettingKeys.SabnzbdApiKey, body.SabnzbdApiKey.Trim(), ct);
        await _db.SaveChangesAsync(ct);
        return await GetDownload(ct);
    }

    // 1 = default size, up to 4 = quadruple. Anything out of range (or unset)
    // snaps back to a sane value.
    private static double ClampScale(double scale)
        => double.IsFinite(scale) ? Math.Clamp(scale, 1.0, 4.0) : 1.0;

    public sealed record FullTextSearchDto(bool Enabled, int MaxPerRun, bool IncludeUnmatchedAuthorFiles, bool IncludeUnknownFiles);

    [HttpGet("full-text-search")]
    public async Task<FullTextSearchDto> GetFullTextSearch(CancellationToken ct)
    {
        var rows = await _db.AppSettings.AsNoTracking()
            .Where(s => s.Key == AppSettingKeys.FullTextSearchEnabled
                     || s.Key == AppSettingKeys.FullTextIndexMaxPerRun
                     || s.Key == AppSettingKeys.FullTextIndexUnmatchedAuthorFiles
                     || s.Key == AppSettingKeys.FullTextIndexUnknownFiles)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        bool Flag(string k) => rows.TryGetValue(k, out var v) && string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
        var max = rows.TryGetValue(AppSettingKeys.FullTextIndexMaxPerRun, out var m) && int.TryParse(m, out var n) && n > 0 ? n : 200;
        return new FullTextSearchDto(Flag(AppSettingKeys.FullTextSearchEnabled), max,
            Flag(AppSettingKeys.FullTextIndexUnmatchedAuthorFiles), Flag(AppSettingKeys.FullTextIndexUnknownFiles));
    }

    [HttpPut("full-text-search")]
    public async Task<ActionResult<FullTextSearchDto>> SetFullTextSearch([FromBody] FullTextSearchDto body, CancellationToken ct)
    {
        var max = body.MaxPerRun > 0 ? Math.Min(body.MaxPerRun, 50000) : 200;
        await UpsertSettingAsync(AppSettingKeys.FullTextSearchEnabled, body.Enabled ? "true" : "false", ct);
        await UpsertSettingAsync(AppSettingKeys.FullTextIndexMaxPerRun, max.ToString(), ct);
        await UpsertSettingAsync(AppSettingKeys.FullTextIndexUnmatchedAuthorFiles, body.IncludeUnmatchedAuthorFiles ? "true" : "false", ct);
        await UpsertSettingAsync(AppSettingKeys.FullTextIndexUnknownFiles, body.IncludeUnknownFiles ? "true" : "false", ct);
        await _db.SaveChangesAsync(ct);
        return new FullTextSearchDto(body.Enabled, max, body.IncludeUnmatchedAuthorFiles, body.IncludeUnknownFiles);
    }

    public sealed record CoverCacheFolderDto(string Path, string Default, bool Writable, int BatchSize);

    [HttpGet("cover-cache-folder")]
    public async Task<CoverCacheFolderDto> GetCoverCacheFolder(CancellationToken ct)
    {
        var rows = await _db.AppSettings.AsNoTracking()
            .Where(s => s.Key == AppSettingKeys.CachedCoversFolder || s.Key == AppSettingKeys.CacheMetadataBatchSize)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        var stored = rows.TryGetValue(AppSettingKeys.CachedCoversFolder, out var p) ? p?.Trim() : null;
        var libraryPath = await _db.LibraryLocations.AsNoTracking()
            .Where(l => l.Enabled).Select(l => l.Path).FirstOrDefaultAsync(ct);
        var dflt = CoverCacheResolver.DefaultFor(libraryPath, _env);
        var effective = string.IsNullOrWhiteSpace(stored) ? dflt : stored;
        var batch = rows.TryGetValue(AppSettingKeys.CacheMetadataBatchSize, out var bv)
            && int.TryParse(bv, out var b) && b > 0 ? b : OpenLibraryMetadataCacheService.DefaultBatchSize;
        return new CoverCacheFolderDto(effective, dflt, IsWritable(effective), batch);
    }

    // Dedicated request shape: only the fields the client actually sends. (The
    // response DTO has non-nullable Path/Default which [ApiController] would treat
    // as implicitly required, rejecting the PUT with a 400 before it ran.)
    public sealed record CoverCacheUpdate(string? Path, int? BatchSize);

    [HttpPut("cover-cache-folder")]
    public async Task<ActionResult<CoverCacheFolderDto>> SetCoverCacheFolder(
        [FromBody] CoverCacheUpdate body, CancellationToken ct)
    {
        var path = (body.Path ?? "").Trim().Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrWhiteSpace(path))
            return BadRequest(new { error = "Path cannot be empty." });
        if (path.Contains(".."))
            return BadRequest(new { error = "Path must not contain '..'." });
        if (!Path.IsPathFullyQualified(path) && !path.StartsWith('/'))
            return BadRequest(new { error = "Use a full absolute path." });
        var requested = body.BatchSize ?? 0;
        var batch = Math.Clamp(requested <= 0 ? OpenLibraryMetadataCacheService.DefaultBatchSize : requested, 1, 100_000);

        await UpsertSettingAsync(AppSettingKeys.CachedCoversFolder, path, ct);
        await UpsertSettingAsync(AppSettingKeys.CacheMetadataBatchSize,
            batch.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
        await _db.SaveChangesAsync(ct);

        // Apply immediately so the serving controller and cache job use it now.
        _coverCache.Directory = path;
        var libraryPath = await _db.LibraryLocations.AsNoTracking()
            .Where(l => l.Enabled).Select(l => l.Path).FirstOrDefaultAsync(ct);
        return new CoverCacheFolderDto(path, CoverCacheResolver.DefaultFor(libraryPath, _env), IsWritable(path), batch);
    }

    public sealed record IntegritySettingsDto(int MaxBooksPerRun, string[] ReplacementFormats);
    public sealed record IntegritySettingsUpdate(int? MaxBooksPerRun, string[]? ReplacementFormats);

    [HttpGet("integrity")]
    public async Task<IntegritySettingsDto> GetIntegritySettings(CancellationToken ct)
    {
        var rows = await _db.AppSettings.AsNoTracking()
            .Where(s => s.Key == AppSettingKeys.IntegrityMaxBooksPerRun
                     || s.Key == AppSettingKeys.IntegrityReplacementFormats)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        var max = rows.TryGetValue(AppSettingKeys.IntegrityMaxBooksPerRun, out var mv)
            && int.TryParse(mv, out var n) && n > 0 ? n : BookIntegrityService.DefaultMaxBooksPerRun;
        var formats = ParseFormats(
            rows.TryGetValue(AppSettingKeys.IntegrityReplacementFormats, out var fv) && !string.IsNullOrWhiteSpace(fv)
                ? fv : DamagedController.DefaultReplacementFormats);
        return new IntegritySettingsDto(max, formats);
    }

    [HttpPut("integrity")]
    public async Task<ActionResult<IntegritySettingsDto>> SetIntegritySettings(
        [FromBody] IntegritySettingsUpdate body, CancellationToken ct)
    {
        var requested = body.MaxBooksPerRun ?? 0;
        var max = Math.Clamp(
            requested <= 0 ? BookIntegrityService.DefaultMaxBooksPerRun : requested, 1, 100_000);

        var formats = ParseFormats(string.Join(';', body.ReplacementFormats ?? Array.Empty<string>()));
        if (formats.Length == 0) formats = ParseFormats(DamagedController.DefaultReplacementFormats);

        await UpsertSettingAsync(AppSettingKeys.IntegrityMaxBooksPerRun,
            max.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
        await UpsertSettingAsync(AppSettingKeys.IntegrityReplacementFormats, string.Join(';', formats), ct);
        await _db.SaveChangesAsync(ct);
        return new IntegritySettingsDto(max, formats);
    }

    public sealed record ContentScanSettingsDto(int MaxPerRun, bool UntrackedFirst);
    public sealed record ContentScanSettingsUpdate(int? MaxPerRun, bool? UntrackedFirst);

    [HttpGet("content-scan")]
    public async Task<ContentScanSettingsDto> GetContentScanSettings(CancellationToken ct)
    {
        var rows = await _db.AppSettings.AsNoTracking()
            .Where(s => s.Key == AppSettingKeys.ContentScanMaxPerRun
                     || s.Key == AppSettingKeys.ContentScanUntrackedFirst)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);

        rows.TryGetValue(AppSettingKeys.ContentScanMaxPerRun, out var rawMax);
        rows.TryGetValue(AppSettingKeys.ContentScanUntrackedFirst, out var rawFirst);

        var max = int.TryParse(rawMax, out var n) && n > 0 ? n : ContentScanService.DefaultMaxPerRun;
        var untrackedFirst = string.Equals(rawFirst, "true", StringComparison.OrdinalIgnoreCase);
        return new ContentScanSettingsDto(max, untrackedFirst);
    }

    [HttpPut("content-scan")]
    public async Task<ActionResult<ContentScanSettingsDto>> SetContentScanSettings(
        [FromBody] ContentScanSettingsUpdate body, CancellationToken ct)
    {
        var requested = body.MaxPerRun ?? 0;
        var max = Math.Clamp(requested <= 0 ? ContentScanService.DefaultMaxPerRun : requested, 1, 100_000);
        var untrackedFirst = body.UntrackedFirst ?? false;
        await UpsertSettingAsync(AppSettingKeys.ContentScanMaxPerRun,
            max.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
        await UpsertSettingAsync(AppSettingKeys.ContentScanUntrackedFirst,
            untrackedFirst ? "true" : "false", ct);
        await _db.SaveChangesAsync(ct);
        return new ContentScanSettingsDto(max, untrackedFirst);
    }

    public sealed record OlSearchSettingsDto(int ResultsLimit);
    public sealed record OlSearchSettingsUpdate(int? ResultsLimit);

    [HttpGet("ol-search")]
    public async Task<OlSearchSettingsDto> GetOlSearchSettings(CancellationToken ct)
    {
        var raw = await _db.AppSettings.AsNoTracking()
            .Where(s => s.Key == AppSettingKeys.OlSearchResultsLimit)
            .Select(s => s.Value)
            .FirstOrDefaultAsync(ct);
        var limit = int.TryParse(raw, out var n) && n > 0 ? n : OpenLibraryClient.DefaultSearchLimit;
        return new OlSearchSettingsDto(limit);
    }

    [HttpPut("ol-search")]
    public async Task<ActionResult<OlSearchSettingsDto>> SetOlSearchSettings(
        [FromBody] OlSearchSettingsUpdate body, CancellationToken ct)
    {
        var requested = body.ResultsLimit ?? 0;
        var limit = Math.Clamp(
            requested <= 0 ? OpenLibraryClient.DefaultSearchLimit : requested, 1, 100);
        await UpsertSettingAsync(AppSettingKeys.OlSearchResultsLimit,
            limit.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
        await _db.SaveChangesAsync(ct);
        return new OlSearchSettingsDto(limit);
    }

    public sealed record LlmSettingsDto(
        bool Enabled, string Provider, bool ApiKeySet, string Model, string BaseUrl,
        int MaxPerRun, int MaxPerDay, int UsedToday,
        bool OpenAiAdminKeySet, bool AnthropicAdminKeySet);
    // Keys are write-only (mirrors the download keys): GET never returns them, PUT
    // only overwrites one when a non-empty value is supplied.
    public sealed record LlmSettingsUpdate(
        bool? Enabled, string? Provider, string? ApiKey, string? Model, string? BaseUrl, int? MaxPerRun, int? MaxPerDay,
        string? OpenAiAdminKey, string? AnthropicAdminKey);

    [HttpGet("llm")]
    public async Task<LlmSettingsDto> GetLlm(CancellationToken ct)
    {
        var cfg = await TheLibrary.Server.Services.Llm.LlmMetadataClient.LoadConfigAsync(_db, ct);
        var usage = await _db.AppSettings.AsNoTracking()
            .Where(s => s.Key == AppSettingKeys.LlmUsageDate || s.Key == AppSettingKeys.LlmUsageCount)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        var usedToday = usage.GetValueOrDefault(AppSettingKeys.LlmUsageDate) == DateTime.UtcNow.ToString("yyyy-MM-dd")
            && int.TryParse(usage.GetValueOrDefault(AppSettingKeys.LlmUsageCount), out var n) ? n : 0;
        var adminKeys = await _db.AppSettings.AsNoTracking()
            .Where(s => s.Key == AppSettingKeys.LlmOpenAiAdminKey || s.Key == AppSettingKeys.LlmAnthropicAdminKey)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        bool KeySet(string k) => !string.IsNullOrWhiteSpace(adminKeys.GetValueOrDefault(k));
        return new LlmSettingsDto(cfg.Enabled, cfg.Provider, !string.IsNullOrWhiteSpace(cfg.ApiKey),
            cfg.Model, cfg.BaseUrl, cfg.MaxPerRun, cfg.MaxPerDay, usedToday,
            KeySet(AppSettingKeys.LlmOpenAiAdminKey), KeySet(AppSettingKeys.LlmAnthropicAdminKey));
    }

    [HttpPut("llm")]
    public async Task<ActionResult<LlmSettingsDto>> SetLlm([FromBody] LlmSettingsUpdate body, CancellationToken ct)
    {
        var provider = string.Equals(body.Provider, "openai", StringComparison.OrdinalIgnoreCase) ? "openai" : "anthropic";
        await UpsertSettingAsync(AppSettingKeys.LlmEnabled, body.Enabled == true ? "true" : "false", ct);
        await UpsertSettingAsync(AppSettingKeys.LlmProvider, provider, ct);
        await UpsertSettingAsync(AppSettingKeys.LlmModel, body.Model?.Trim() ?? "", ct);
        await UpsertSettingAsync(AppSettingKeys.LlmBaseUrl, body.BaseUrl?.Trim().TrimEnd('/') ?? "", ct);
        await UpsertSettingAsync(AppSettingKeys.LlmMaxPerRun,
            Math.Clamp(body.MaxPerRun ?? TheLibrary.Server.Services.Llm.LlmMetadataClient.DefaultMaxPerRun, 1, 100_000).ToString(), ct);
        await UpsertSettingAsync(AppSettingKeys.LlmMaxPerDay,
            Math.Clamp(body.MaxPerDay ?? TheLibrary.Server.Services.Llm.LlmMetadataClient.DefaultMaxPerDay, 1, 1_000_000).ToString(), ct);
        // Only overwrite a key when a new non-empty value is provided.
        if (!string.IsNullOrWhiteSpace(body.ApiKey))
            await UpsertSettingAsync(AppSettingKeys.LlmApiKey, body.ApiKey.Trim(), ct);
        if (!string.IsNullOrWhiteSpace(body.OpenAiAdminKey))
            await UpsertSettingAsync(AppSettingKeys.LlmOpenAiAdminKey, body.OpenAiAdminKey.Trim(), ct);
        if (!string.IsNullOrWhiteSpace(body.AnthropicAdminKey))
            await UpsertSettingAsync(AppSettingKeys.LlmAnthropicAdminKey, body.AnthropicAdminKey.Trim(), ct);
        await _db.SaveChangesAsync(ct);
        return await GetLlm(ct);
    }

    // Best-effort write check: can we create the directory and a temp file there?
    private static bool IsWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, $".write-probe-{Guid.NewGuid():N}");
            System.IO.File.WriteAllText(probe, "");
            System.IO.File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    private static int ReadInt(IReadOnlyDictionary<string, string> rows, string key, int fallback)
        => rows.TryGetValue(key, out var v) && int.TryParse(v, out var n) && n >= 0 ? n : fallback;

    private static string[] ParseFormats(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? Array.Empty<string>()
            : raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(f => f.TrimStart('.').ToLowerInvariant())
                .Where(f => f.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

    // Credentials are never sent to the client, so a blank field means "unchanged";
    // removing one takes an explicit clear. A new value wins over clear.
    private async Task UpsertSecretAsync(string key, string? value, bool clear, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(value)) await UpsertSettingAsync(key, value.Trim(), ct);
        else if (clear) await UpsertSettingAsync(key, "", ct);
    }

    private async Task UpsertSettingAsync(string key, string value, CancellationToken ct)
    {
        var row = await _db.AppSettings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (row is null) _db.AppSettings.Add(new AppSetting { Key = key, Value = value });
        else row.Value = value;
    }
}
