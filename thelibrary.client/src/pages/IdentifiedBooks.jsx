import { Fragment, useEffect, useMemo, useRef, useState } from 'react'
import { Link, useNavigate, useSearchParams } from 'react-router-dom'
import BookPreview from '../components/BookPreview.jsx'
import OpenLibraryWorkSearch from '../components/OpenLibraryWorkSearch.jsx'
import AddAuthorDialog from './AddAuthorDialog.jsx'

const fileStem = (path) => {
    const name = (path ?? '').split(/[\\/]/).pop() ?? ''
    const dot = name.lastIndexOf('.')
    return dot > 0 ? name.slice(0, dot) : name
}

// Flattens every column's text for a row into one lowercased string so a single
// filter box can match against ANY column (path, author, title, series, ISBN,
// "also by", and the whole series catalogue).
function rowSearchText(r) {
    const parts = [
        r.path, r.source, r.author, r.title, r.series, r.seriesPosition,
        r.isbn, r.linkedAuthorName, r.authorFolderName, r.format,
        ...(r.alsoBy ?? []),
        ...(r.seriesCatalog ?? []).flatMap(s => [s.series, s.genre, ...(s.titles ?? [])]),
    ]
    return parts.filter(Boolean).join('  ').toLowerCase()
}

// Review surface for the "identify books from content" job: the author / title /
// series guessed from each unmatched or untracked file's front matter, so you
// can confirm whether the guess is right before anything acts on it.
export default function IdentifiedBooks() {
    const [params] = useSearchParams()
    const navigate = useNavigate()
    const [addAuthor, setAddAuthor] = useState(false)
    const authorId = params.get('author')
    const [rows, setRows] = useState(null)
    const [error, setError] = useState(null)
    const [busy, setBusy] = useState(() => new Set())
    const [preview, setPreview] = useState(null)
    const [expanded, setExpanded] = useState(() => new Set())
    const [filter, setFilter] = useState('')
    const [starredOnly, setStarredOnly] = useState(false)
    // 'all' | 'waiting' | 'matched' | 'reassign' — matches row.isbnStatus, computed
    // server-side from the cached IsbnResolutions table (GET /api/identified).
    const [isbnStatusFilter, setIsbnStatusFilter] = useState('all')
    // Tracked section is paged server-side (100/page); untracked is always shown
    // in full. trackedPage is 0-based; the other two come back from the server.
    const [trackedPage, setTrackedPage] = useState(0)
    const [trackedTotal, setTrackedTotal] = useState(0)
    const [trackedPageCount, setTrackedPageCount] = useState(1)
    const [trackedPageSize, setTrackedPageSize] = useState(100)
    // Lazily-resolved "what title would this ISBN use" for rows that have an ISBN
    // but no guessed/known title. id -> { state:'loading'|'done'|'none', title, author, matches }.
    const [isbnTitles, setIsbnTitles] = useState({})
    const [authorEdit, setAuthorEdit] = useState(null) // { id, current }
    const [titleEdit, setTitleEdit] = useState(null) // { id, current }
    const [workSearch, setWorkSearch] = useState(null) // { id, initialQuery }

    // Text filter only — ISBN status is filtered server-side (query param on
    // load()) so it runs BEFORE pagination and actually finds matching rows
    // wherever they fall, rather than only ever seeing whatever's on the current
    // tracked page.
    const filtered = useMemo(() => {
        if (!rows) return rows
        const q = filter.trim().toLowerCase()
        return q ? rows.filter(r => rowSearchText(r).includes(q)) : rows
    }, [rows, filter])

    const toggleCatalog = (id) =>
        setExpanded(prev => {
            const n = new Set(prev)
            n.has(id) ? n.delete(id) : n.add(id)
            return n
        })

    const load = () => {
        setError(null)
        const qs = new URLSearchParams()
        if (authorId) qs.set('authorId', authorId)
        if (starredOnly) qs.set('starredOnly', 'true')
        if (trackedPage) qs.set('trackedPage', String(trackedPage))
        if (isbnStatusFilter !== 'all') qs.set('isbnStatus', isbnStatusFilter)
        fetch(`/api/identified${qs.toString() ? `?${qs}` : ''}`)
            .then(r => r.ok ? r.json() : Promise.reject(r.statusText))
            .then(body => {
                setRows(body.rows)
                setTrackedTotal(body.trackedTotal ?? 0)
                setTrackedPageCount(body.trackedPageCount ?? 1)
                setTrackedPageSize(body.trackedPageSize ?? 100)
            })
            .catch(e => { setError(String(e)); setRows([]) })
    }
    // Deliberate: refetch when a server-side filter or the page changes; load only
    // clears the old error synchronously.
    // eslint-disable-next-line react-hooks/set-state-in-effect
    useEffect(load, [authorId, starredOnly, trackedPage, isbnStatusFilter])
    // A new author/starred/ISBN-status filter starts back at the first tracked
    // page — the old page index otherwise points at a totally different (or
    // nonexistent) slice under the new filter. Adjusted during render, so the old
    // page is never fetched under the new filter.
    const filterKey = JSON.stringify([authorId, starredOnly, isbnStatusFilter])
    const [pagedFilterKey, setPagedFilterKey] = useState(filterKey)
    if (pagedFilterKey !== filterKey) {
        setPagedFilterKey(filterKey)
        setTrackedPage(0)
    }

    // For rows that carry an ISBN but no guessed/known title, resolve what title the
    // ISBN would actually end up using (the same OpenLibrary lookup Apply does) and
    // show it in the title column. Done lazily and SEQUENTIALLY after load — one OL
    // call per qualifying row — so it never blocks the list or hammers OpenLibrary's
    // rate limit. Already-resolved rows are skipped, so re-loads don't re-fetch.
    useEffect(() => {
        if (!rows) return
        const need = rows.filter(r =>
            r.isbn && r.bookId == null && !r.matchedTitle && isbnTitles[r.id] === undefined)
        if (need.length === 0) return
        let cancelled = false
        // Deliberate: marks the rows this effect is about to look up as loading.
        // eslint-disable-next-line react-hooks/set-state-in-effect
        setIsbnTitles(prev => {
            const n = { ...prev }
            for (const r of need) n[r.id] = { state: 'loading' }
            return n
        })
        ;(async () => {
            for (const r of need) {
                if (cancelled) return
                let entry
                try {
                    // Add a 30-second timeout to prevent requests from hanging forever
                    const controller = new AbortController()
                    const timeoutId = setTimeout(() => controller.abort(), 30000)
                    try {
                        const resp = await fetch(`/api/identified/${r.id}/isbn-title`, {
                            signal: controller.signal
                        })
                        clearTimeout(timeoutId)
                        const body = await resp.json().catch(() => ({}))
                        entry = body.title
                            ? {
                                state: 'done', title: body.title, author: body.author,
                                matches: body.matchesFolderAuthor,
                                // Carried so the "Reassign to this author" button can drive
                                // the use-work flow without re-resolving the ISBN.
                                workKey: body.workKey, firstPublishYear: body.firstPublishYear,
                                coverId: body.coverId, authorKey: body.authorKey, authors: body.authors,
                            }
                            // Google's daily quota is spent — a temporary "retry tomorrow",
                            // not a real miss. Mark it so we don't re-spam the endpoint this
                            // session; it re-resolves server-side once the quota resets (or on
                            // a fresh page load).
                            : body.quotaExhausted
                                ? { state: 'quota' }
                                : { state: 'none' }
                    } catch (fetchError) {
                        clearTimeout(timeoutId)
                        // Distinguish between timeout and other errors
                        if (fetchError.name === 'AbortError') {
                            console.warn(`ISBN resolution timeout for row ${r.id} (ISBN: ${r.isbn})`)
                            entry = { state: 'none' }
                        } else {
                            throw fetchError
                        }
                    }
                } catch {
                    entry = { state: 'none' }
                }
                if (cancelled) return
                setIsbnTitles(prev => ({ ...prev, [r.id]: entry }))
            }
        })()
        return () => { cancelled = true }
        // eslint-disable-next-line react-hooks/exhaustive-deps
    }, [rows])

    const [bulkBusy, setBulkBusy] = useState(false)
    // Backend caps each call at 100 (rate-limited OL calls, keeps one request bounded)
    // and reports how many are still unreviewed — so this has to keep calling the
    // endpoint until remaining hits 0, the same way "Apply all guesses" does, rather
    // than firing once and stopping after the first 100.
    const [isbnAllProgress, setIsbnAllProgress] = useState(null) // { applied, failed, remaining }
    const applyAllIsbn = async () => {
        if (!window.confirm('Apply every ISBN-backed guess (the high-confidence ones) to its file? Each is matched to the OpenLibrary work for that ISBN.')) return
        setBulkBusy(true)
        setError(null)
        const totals = { applied: 0, failed: 0 }
        try {
            for (let guard = 0; guard < 100000; guard++) {
                const r = await fetch('/api/identified/apply-isbn-all', { method: 'POST' })
                const body = await r.json().catch(() => ({}))
                if (!r.ok) throw new Error(body.error || `${r.status} ${r.statusText}`)
                totals.applied += body.applied ?? 0
                totals.failed += body.failed ?? 0
                const remaining = body.remaining ?? 0
                setIsbnAllProgress({ ...totals, remaining })
                if (guard % 5 === 0 || remaining === 0) load()
                if (remaining === 0) break
                // No progress this batch — every candidate was skipped without being
                // resolved (e.g. a race with the file moving) — stop instead of
                // spinning forever on the same stuck rows.
                if ((body.applied ?? 0) === 0 && (body.failed ?? 0) === 0) break
            }
        } catch (e) {
            setError(String(e.message || e))
        } finally {
            setBulkBusy(false)
            setIsbnAllProgress(null)
        }
    }

    // Bulk-drives the per-row "↪ Reassign to «author»" action for every row whose
    // ISBN status is "reassign" (the ISBN's cached OpenLibrary resolution is by a
    // different author than the file's current folder). Same capped-batch loop as
    // Apply all ISBN matches; the backend already continues past a single row's
    // failure (file moved, blocked link, …), so this just keeps calling until
    // Remaining hits 0.
    const [reassignAllBusy, setReassignAllBusy] = useState(false)
    const [reassignAllProgress, setReassignAllProgress] = useState(null) // { reassigned, failed, remaining }
    const reassignAllIsbn = async () => {
        if (!window.confirm('Reassign every "needs reassigned to other author" row to the author its ISBN actually resolves to? Each file is moved into that author\'s folder and linked to the book. One file failing won\'t stop the rest.')) return
        setReassignAllBusy(true)
        setError(null)
        const totals = { reassigned: 0, failed: 0 }
        try {
            for (let guard = 0; guard < 100000; guard++) {
                const r = await fetch('/api/identified/reassign-all-isbn', { method: 'POST' })
                const body = await r.json().catch(() => ({}))
                if (!r.ok) throw new Error(body.error || `${r.status} ${r.statusText}`)
                totals.reassigned += body.reassigned ?? 0
                totals.failed += body.failed ?? 0
                const remaining = body.remaining ?? 0
                setReassignAllProgress({ ...totals, remaining })
                if (guard % 5 === 0 || remaining === 0) load()
                if (remaining === 0) break
                // No progress this batch — stop instead of spinning on the same rows.
                if ((body.reassigned ?? 0) === 0 && (body.failed ?? 0) === 0) break
            }
        } catch (e) {
            setError(String(e.message || e))
        } finally {
            setReassignAllBusy(false)
            setReassignAllProgress(null)
        }
    }

    // Apply ALL content guesses (ISBN, else title vs the author's known books) for
    // tracked unmatched files. Driven in capped batches via a scan-id cursor so a big
    // backlog can't time out; inline progress, no dialogs.
    const [applyAllBusy, setApplyAllBusy] = useState(false)
    const [applyAllProgress, setApplyAllProgress] = useState(null) // { applied, failed, remaining }
    const applyAllGuesses = async () => {
        setApplyAllBusy(true)
        setError(null)
        const totals = { applied: 0, failed: 0 }
        try {
            let after = 0
            for (let guard = 0; guard < 100000; guard++) {
                const r = await fetch(`/api/identified/apply-all?afterId=${after}`, { method: 'POST' })
                const body = await r.json().catch(() => ({}))
                if (!r.ok) throw new Error(body.error || `${r.status} ${r.statusText}`)
                totals.applied += body.applied ?? 0
                totals.failed += body.failed ?? 0
                setApplyAllProgress({ ...totals, remaining: body.remaining ?? 0 })
                // Refresh the list as we go (every few batches) so processed rows leave
                // the screen instead of only at the very end — the backlog can be huge.
                if (body.done || guard % 5 === 0) load()
                if (body.done) break
                after = body.lastId
            }
        } catch (e) {
            setError(String(e.message || e))
        } finally {
            setApplyAllBusy(false)
            setApplyAllProgress(null)
        }
    }

    // A guess is only applicable to a file that is NOT already matched to a book —
    // an already-matched file's title is settled and must never be overwritten.
    const isbnApplicable = (rows ?? []).filter(r => r.fileId != null && r.bookId == null && r.isbn).length
    const guessApplicable = (rows ?? []).filter(r => r.fileId != null && r.bookId == null && (r.isbn || r.title)).length
    const catalogApplicable = (rows ?? []).filter(r => r.authorId != null && r.seriesCatalog?.length > 0).length
    const untrackedAssignable = (rows ?? []).filter(r => r.source === 'untracked' && (r.author || r.isbn || r.title)).length
    // Reflects only what's on the currently loaded page — like isbnApplicable
    // above, the bulk action itself (reassignAllIsbn) finds every match across
    // the whole backlog server-side, not just what's counted here.
    const reassignApplicable = (rows ?? []).filter(r => r.isbnStatus === 'reassign').length

    const [catalogBusy, setCatalogBusy] = useState(false)
    const [catalogProgress, setCatalogProgress] = useState(null)
    // Build series for EVERY author with a catalogue — series only, never touches
    // the book-title or author guesses. Driven in CHUNKS: the whole library can be
    // tens of thousands of authors, so a single request would time out behind the
    // proxy. We call the endpoint repeatedly, passing back the last author id each
    // time, until it reports Done — and each author is built independently server-
    // side so one that can't be built is skipped and reported, not fatal.
    const buildAllSeries = async () => {
        if (!window.confirm('Build series from the catalogues of every author listed here? This creates/updates series and slots in matching books (owned and not-yet-owned). It does not change any book-title or author guesses.')) return
        setCatalogBusy(true)
        setCatalogProgress({ processed: 0, remaining: null })
        const totals = { authorsBuilt: 0, seriesCreated: 0, seriesReused: 0, booksLinked: 0, positionsFixed: 0, titlesAdded: 0, processed: 0 }
        const failures = []
        try {
            let after = 0
            // Hard guard against an infinite loop if the server ever stops advancing.
            for (let guard = 0; guard < 100000; guard++) {
                const r = await fetch(`/api/identified/apply-catalog-all?afterAuthorId=${after}&batch=50`, { method: 'POST' })
                const body = await r.json().catch(() => ({}))
                if (!r.ok) throw new Error(body.error || `${r.status} ${r.statusText}`)

                totals.authorsBuilt += body.authorsBuilt ?? 0
                totals.seriesCreated += body.seriesCreated ?? 0
                totals.seriesReused += body.seriesReused ?? 0
                totals.booksLinked += body.booksLinked ?? 0
                totals.positionsFixed += body.positionsFixed ?? 0
                totals.titlesAdded += body.titlesAdded ?? 0
                totals.processed += body.processed ?? 0
                if (body.failures?.length) failures.push(...body.failures)

                setCatalogProgress({ processed: totals.processed, remaining: body.remaining ?? null })

                if (body.done) break
                if ((body.processed ?? 0) === 0) break // no progress — stop rather than spin
                after = body.lastAuthorId
            }

            let msg = `Built series for ${totals.authorsBuilt} author(s): created ${totals.seriesCreated}, reused ${totals.seriesReused}; ${totals.booksLinked} owned book(s) linked, ${totals.titlesAdded} not-yet-owned title(s) added, ${totals.positionsFixed} position(s) corrected.`
            if (failures.length) {
                const sample = failures.slice(0, 5).map(f => `• ${f.authorName}: ${f.reason}`).join('\n')
                msg += `\n\n${failures.length} author(s) were skipped because their catalogue couldn't be built. That's per-author — it means that author's series clashed with existing data (usually a duplicate series or book), NOT that the whole operation failed. Everything above was still applied. The skipped ones:\n\n${sample}`
                if (failures.length > 5) msg += `\n…and ${failures.length - 5} more.`
            }
            alert(msg)
            load()
        } catch (e) {
            alert(`Build all series stopped early: ${e.message}\n\nThis is usually a timeout or a server error on one chunk, not a problem with your data. Progress so far has already been saved — each author is committed as it's built — so you can just run it again to continue. Re-running is safe: already-built series are reused, not duplicated.`)
        } finally {
            setCatalogBusy(false)
            setCatalogProgress(null)
        }
    }

    // Mark every row currently listed (respecting the author filter) reviewed in
    // one go, so the list can be cleared without dismissing line by line.
    const dismissAll = async () => {
        const n = (rows ?? []).length
        if (!window.confirm(`Dismiss all ${n} listed row(s)? They’re marked reviewed and leave this list (files and guesses are untouched).`)) return
        setBulkBusy(true)
        try {
            const qs = authorId ? `?authorId=${authorId}` : ''
            const r = await fetch(`/api/identified/dismiss-all${qs}`, { method: 'POST' })
            const body = await r.json().catch(() => ({}))
            if (!r.ok) throw new Error(body.error || r.statusText)
            alert(`Dismissed ${body.dismissed} row(s).`)
            load()
        } catch (e) {
            alert(`Failed: ${e.message}`)
        } finally {
            setBulkBusy(false)
        }
    }

    // File an untracked book under the catch-all "Unknown Author". It then shows in
    // the Tracked section, where Find on OL can still match it to a book (keeping
    // the Unknown Author).
    const assignUnknown = async (id) => {
        setBusy(prev => new Set(prev).add(id))
        setError(null)
        try {
            const r = await fetch(`/api/identified/${id}/assign-unknown`, { method: 'POST' })
            const body = await r.json().catch(() => ({}))
            if (!r.ok) throw new Error(body.error || r.statusText)
            load()
        } catch (e) {
            setError(String(e.message || e))
        } finally {
            setBusy(prev => { const n = new Set(prev); n.delete(id); return n })
        }
    }

    // Permanently delete an untracked (__unknown) file from disk and drop its row.
    const deleteFile = async (id) => {
        if (!window.confirm('Permanently delete this file from disk? This cannot be undone.')) return
        setBusy(prev => new Set(prev).add(id))
        try {
            const r = await fetch(`/api/identified/${id}/delete-file`, { method: 'POST' })
            const body = await r.json().catch(() => ({}))
            if (!r.ok) throw new Error(body.error || r.statusText)
            setRows(prev => prev.filter(x => x.id !== id))
        } catch (e) {
            alert(`Delete failed: ${e.message}`)
        } finally {
            setBusy(prev => { const n = new Set(prev); n.delete(id); return n })
        }
    }

    const dismiss = async (id) => {
        setBusy(prev => new Set(prev).add(id))
        try {
            const r = await fetch(`/api/identified/${id}/dismiss`, { method: 'POST' })
            if (!r.ok) throw new Error(r.statusText)
            setRows(prev => prev.filter(x => x.id !== id))
        } catch (e) {
            alert(`Failed: ${e.message}`)
        } finally {
            setBusy(prev => { const n = new Set(prev); n.delete(id); return n })
        }
    }

    // Resolve the guess to an OpenLibrary work (ISBN, else title+author) and link
    // the file to it. The row leaves the list either way (it's marked reviewed).
    const apply = async (id) => {
        // No confirm/alert — inline feedback only. The row leaves the list on success;
        // a "couldn't match" reason or error shows at the top.
        setBusy(prev => new Set(prev).add(id))
        setError(null)
        try {
            const r = await fetch(`/api/authors/apply-content-guess/${id}`, { method: 'POST' })
            const body = await r.json().catch(() => ({}))
            if (!r.ok) throw new Error(body.error || r.statusText)
            // For expected non-matches (title doesn't match known books, ISBN belongs to
            // different author, no OL work found), the server marks the row as reviewed
            // so it won't reappear on reload. Silently remove these from the list since
            // they can't be auto-applied and keeping them is pointless. Only show errors
            // for unexpected failures.
            const isExpectedNonMatch = body.reason && (
                body.reason.includes("doesn't closely match any of") ||
                body.reason.includes("different author") ||
                body.reason.includes("No OpenLibrary work found")
            )
            if (!body.applied && body.reason && !isExpectedNonMatch) {
                setError(body.reason)
            }
            // The row only leaves the list when the server actually marked the scan
            // reviewed (applied, or one of the expected-non-match dismissals above).
            // Other 200 responses (e.g. a transient OpenLibrary lookup failure) leave
            // the scan unreviewed server-side so it can be retried — removing the row
            // here too would show it as handled when it isn't, until a reload.
            if (body.applied || isExpectedNonMatch) {
                setRows(prev => prev.filter(x => x.id !== id))
            }
        } catch (e) {
            setError(String(e.message || e))
        } finally {
            setBusy(prev => { const n = new Set(prev); n.delete(id); return n })
        }
    }

    // Build series records from this row's collected catalogue: create/reuse a
    // Series per listing and link the author's matching books to it.
    const applyCatalog = async (id) => {
        // Inline feedback only — on success the catalogue is cleared server-side so
        // the "Build series" action disappears from the row (no reapplying); a problem
        // shows at the top.
        setBusy(prev => new Set(prev).add(id))
        setError(null)
        try {
            const r = await fetch(`/api/identified/${id}/apply-catalog`, { method: 'POST' })
            const body = await r.json().catch(() => ({}))
            if (!r.ok) throw new Error(body.error || r.statusText)
            load()
        } catch (e) {
            setError(String(e.message || e))
        } finally {
            setBusy(prev => { const n = new Set(prev); n.delete(id); return n })
        }
    }

    // Aim 2: assign an untracked __unknown file to its author. Resolves the
    // author from the guess (OpenLibrary, else by name), moves the file into that
    // author's folder, and tracks it as one of their unmatched files.
    const assignAuthor = async (id) => {
        // Inline feedback only — no confirm/alert (a browser that suppresses page
        // dialogs would make a confirm-gated button silently do nothing).
        setBusy(prev => new Set(prev).add(id))
        setError(null)
        try {
            const r = await fetch(`/api/identified/${id}/assign-author`, { method: 'POST' })
            const body = await r.json().catch(() => ({}))
            if (!r.ok) throw new Error(body.error || r.statusText)
            if (!body.assigned) throw new Error(body.reason || 'Could not file the book under that author.')
            // Reload rather than drop the row: when the file carries a series
            // catalogue it stays (now tagged with its author) so its series can be
            // built with the same Build-series action as the tracked rows.
            load()
        } catch (e) {
            setError(String(e.message || e))
        } finally {
            setBusy(prev => { const n = new Set(prev); n.delete(id); return n })
        }
    }


    const [assignAllBusy, setAssignAllBusy] = useState(false)
    const [assignAllProgress, setAssignAllProgress] = useState(null) // { assigned, skipped, failed }
    // Bulk "Assign all untracked books to authors": one click attempts EVERY
    // untracked row, right now — in effect clicking each row's "Assign to …"
    // button. The server processes a capped batch per request (OpenLibrary rate
    // limits), so this loops with the returned cursor until the whole backlog has
    // been attempted once. Rows that can't be resolved are left in place; rows
    // with a series catalogue stay so their series can then be built.
    const assignAuthorsAll = async () => {
        if (!window.confirm('Assign every untracked book to its author now, creating authors from OpenLibrary where needed? Books are moved into the author folders; any that can\'t be resolved stay in the list. Series catalogues stay so you can then Build all series.')) return
        setAssignAllBusy(true)
        const totals = { assigned: 0, skipped: 0, failed: 0 }
        setAssignAllProgress({ ...totals })
        try {
            let afterId = 0
            for (;;) {
                const r = await fetch(`/api/identified/assign-authors-all?afterId=${afterId}`, { method: 'POST' })
                const body = await r.json().catch(() => ({}))
                if (!r.ok) throw new Error(body.error || r.statusText)
                totals.assigned += body.assigned
                totals.skipped += body.skipped
                totals.failed += body.failed
                setAssignAllProgress({ ...totals })
                if (body.lastId == null || body.remaining === 0) break
                afterId = body.lastId
            }
            alert(`Assigned ${totals.assigned} book(s) to authors; ${totals.skipped} couldn't be resolved and stay in the list`
                + (totals.failed > 0 ? `; ${totals.failed} failed` : '') + '.')
        } catch (e) {
            alert(`Failed after assigning ${totals.assigned}: ${e.message}`)
        } finally {
            setAssignAllBusy(false)
            setAssignAllProgress(null)
            load()
        }
    }

    // Match the row's file to an OpenLibrary work the user picked in the
    // work-search pane — fully applied in one step (author resolved/created,
    // book ensured, file moved and linked, row retired), so no separate Apply
    // click is needed afterwards.
    const applyWork = async (id, work) => {
        const r = await fetch(`/api/identified/${id}/use-work`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                workKey: work.key,
                title: work.title,
                firstPublishYear: work.firstPublishYear,
                coverId: work.coverId,
                authors: work.authors,
                primaryAuthorKey: work.primaryAuthorKey,
                primaryAuthorName: work.primaryAuthorName,
            }),
        })
        const body = await r.json().catch(() => ({}))
        if (!r.ok) throw new Error(body.error || r.statusText)
        if (!body.assigned) throw new Error(body.reason || 'Could not match this file to the selected work.')
        setWorkSearch(null)
        alert(`Matched to "${work.title}" and filed under ${body.authorName}.`)
        // Reload rather than drop the row: a series catalogue keeps the row
        // (now author-tagged) so its series can still be built.
        load()
    }

    // Reassign a file to the author its ISBN actually resolved to. When the ISBN's
    // OpenLibrary work is by a different author than the file's folder, plain Apply
    // refuses it (it never re-parents) — this is the explicit override: it drives
    // the same use-work flow, which resolves/creates that work's author, moves the
    // file into their folder and links the book. Inline feedback only.
    const reassignToIsbnAuthor = async (id, info) => {
        if (!info?.workKey) return
        setBusy(prev => new Set(prev).add(id))
        setError(null)
        try {
            const r = await fetch(`/api/identified/${id}/use-work`, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    workKey: info.workKey,
                    title: info.title,
                    firstPublishYear: info.firstPublishYear,
                    coverId: info.coverId,
                    authors: info.authors,
                    primaryAuthorKey: info.authorKey,
                    primaryAuthorName: info.author,
                }),
            })
            const body = await r.json().catch(() => ({}))
            if (!r.ok) throw new Error(body.error || r.statusText)
            if (!body.assigned) throw new Error(body.reason || 'Could not reassign this file to the ISBN author.')
            load()
        } catch (e) {
            setError(String(e.message || e))
        } finally {
            setBusy(prev => { const n = new Set(prev); n.delete(id); return n })
        }
    }

    // Overwrite the guessed author name on a scan row without acting on the file.
    const setAuthor = async (id, newName) => {
        try {
            const r = await fetch(`/api/identified/${id}/author`, {
                method: 'PATCH',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ author: newName }),
            })
            const body = await r.json().catch(() => ({}))
            if (!r.ok) throw new Error(body.error || r.statusText)
            setRows(prev => prev.map(x => x.id !== id ? x : {
                ...x,
                author: body.author ?? null,
                authorId: body.authorId ?? null,
                linkedAuthorName: body.linkedAuthorName ?? null,
            }))
            setAuthorEdit(null)
        } catch (e) {
            alert(`Failed: ${e.message}`)
        }
    }

    // Overwrite the guessed title on a scan row without acting on the file.
    const setTitle = async (id, newTitle) => {
        try {
            const r = await fetch(`/api/identified/${id}/title`, {
                method: 'PATCH',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ title: newTitle }),
            })
            const body = await r.json().catch(() => ({}))
            if (!r.ok) throw new Error(body.error || r.statusText)
            setRows(prev => prev.map(x => x.id !== id ? x : {
                ...x,
                title: body.title ?? null,
            }))
            setTitleEdit(null)
        } catch (e) {
            alert(`Failed: ${e.message}`)
        }
    }

    return (
        <div>
            <h1>Identified Books</h1>
            <p className="subtle">
                Guesses made by reading the front matter of unmatched / untracked files
                (the <strong>Identify books from content</strong> job, on the
                {' '}<Link to="/sync">Sync</Link> page, or per-author on an author's page).
                Check each one and <strong>Dismiss</strong> once reviewed.
                {authorId && <> Filtered to author #{authorId}. <Link to="/identified">Show all</Link></>}
            </p>

            {/* When a file's author isn't in the library yet, add them by hand here,
                then match the file to them. */}
            <div className="toolbar" style={{ marginBottom: '0.75rem' }}>
                <button onClick={() => setAddAuthor(true)}>+ Add author</button>
                <span className="subtle">Author not in the library yet? Add them, then match their files.</span>
            </div>

            {addAuthor && (
                <AddAuthorDialog
                    onAdded={(a) => { setAddAuthor(false); if (a?.id) navigate(`/authors/${a.id}`) }}
                    onClose={() => setAddAuthor(false)} />
            )}

            {(rows !== null && (rows.length > 0 || starredOnly || isbnStatusFilter !== 'all')) && (
                <div className="toolbar" style={{ marginBottom: '0.75rem', flexWrap: 'wrap' }}>
                    <input
                        type="search"
                        value={filter}
                        onChange={e => setFilter(e.target.value)}
                        placeholder="Filter — matches any column (path, author, title, series, ISBN…)"
                        style={{ width: 'min(30rem, 100%)' }} />
                    {filter.trim() && (
                        <span className="subtle">
                            {filtered.length} of {rows.length}
                            {' '}<button className="btn-ghost" onClick={() => setFilter('')}>clear</button>
                        </span>
                    )}
                    <label style={{ display: 'flex', alignItems: 'center', gap: '0.35rem', cursor: 'pointer' }}
                           title="Show only files filed under a starred (priority) author">
                        <input type="checkbox" checked={starredOnly}
                            onChange={e => setStarredOnly(e.target.checked)} />
                        <span className="subtle">Starred authors only</span>
                    </label>
                    <label style={{ display: 'flex', alignItems: 'center', gap: '0.35rem' }}
                           title="Filter by where each row's ISBN guess stands, from the cached ISBN lookup table — 'Waiting' covers anything Apply can't use yet (never resolved, a confirmed miss, or a fallback source's title with no OpenLibrary work key)">
                        <span className="subtle">ISBN status</span>
                        <select value={isbnStatusFilter} onChange={e => setIsbnStatusFilter(e.target.value)}>
                            <option value="all">All</option>
                            <option value="waiting">Waiting for ISBN match</option>
                            <option value="matched">ISBN matched</option>
                            <option value="reassign">Needs reassigned to other author</option>
                        </select>
                    </label>
                    {isbnStatusFilter !== 'all' && (
                        <span className="subtle">
                            {trackedTotal.toLocaleString()} tracked match
                            {' '}<button className="btn-ghost" onClick={() => setIsbnStatusFilter('all')}>clear</button>
                        </span>
                    )}
                </div>
            )}

            {isbnApplicable > 0 && (
                <div className="toolbar">
                    <button onClick={applyAllIsbn} disabled={bulkBusy || applyAllBusy || reassignAllBusy}
                            title="Match every file that has an ISBN guess to its OpenLibrary work (high confidence)">
                        {bulkBusy
                            ? `Applying… ${isbnAllProgress?.applied ?? 0} matched${isbnAllProgress?.remaining != null ? `, ${isbnAllProgress.remaining.toLocaleString()} left` : ''}`
                            : `Apply all ${isbnApplicable} ISBN match${isbnApplicable === 1 ? '' : 'es'}`}
                    </button>
                    <span className="subtle">ISBN-backed guesses are the reliable ones — title-only guesses still need a per-row check.</span>
                </div>
            )}

            {reassignApplicable > 0 && (
                <div className="toolbar">
                    <button onClick={reassignAllIsbn} disabled={reassignAllBusy || bulkBusy || applyAllBusy}
                            title="Move every file whose ISBN resolves to a different author into that author's folder and link the book — like clicking each row's Reassign button">
                        {reassignAllBusy
                            ? `Reassigning… ${reassignAllProgress?.reassigned ?? 0} moved${reassignAllProgress?.remaining != null ? `, ${reassignAllProgress.remaining.toLocaleString()} left` : ''}`
                            : `Reassign all ${reassignApplicable} to their ISBN author`}
                    </button>
                    <span className="subtle">Plain Apply refuses these because their ISBN's OpenLibrary work is by a different author than the current folder — this is the bulk override. Finds every match across the whole backlog, not just what's shown below; one file failing doesn't stop the rest.</span>
                </div>
            )}

            {guessApplicable > 0 && (
                <div className="toolbar">
                    <button onClick={applyAllGuesses} disabled={applyAllBusy || bulkBusy || reassignAllBusy}
                            title="Match every tracked unmatched file across the whole library to a book using its guess — ISBN if present, otherwise the title against the author's own known books. Runs in batches; the count can be large, so keep this tab open while it works.">
                        {applyAllBusy
                            ? `Applying… ${applyAllProgress?.applied ?? 0} matched${applyAllProgress?.remaining != null ? `, ${applyAllProgress.remaining.toLocaleString()} left` : ''}`
                            : 'Apply all guesses (ISBN or title)'}
                    </button>
                    <span className="subtle">Whole-library: ISBN where present, else the title matched against the author's own known books (no invented works). Rows clear as it works — a big backlog can take a while, so keep this tab open; it resumes where it left off if you re-run.</span>
                </div>
            )}

            {untrackedAssignable > 0 && (
                <div className="toolbar">
                    <button onClick={assignAuthorsAll} disabled={assignAllBusy}
                            title="Assign every untracked book to its author now — like clicking each row's Assign button">
                        {assignAllBusy
                            ? `Assigning… ${assignAllProgress?.assigned ?? 0} done, ${assignAllProgress?.skipped ?? 0} skipped`
                            : `Assign all ${untrackedAssignable} untracked book${untrackedAssignable === 1 ? '' : 's'} to authors`}
                    </button>
                    <span className="subtle">Like clicking every row's "Assign to …" button: each untracked book is filed under its determined author (created from OL if needed), right now. Books that can't be resolved stay in the list. Catalogues stay so you can then Build all series. The <Link to="/schedules">assign-authors schedule</Link> also works through these in the background.</span>
                </div>
            )}

            {catalogApplicable > 0 && (
                <div className="toolbar">
                    <button onClick={buildAllSeries} disabled={catalogBusy}
                            title="Build series from every listed author's catalogue at once — series only, leaves book-title and author guesses alone">
                        {catalogBusy
                            ? `Building… ${catalogProgress?.processed ?? 0} done${catalogProgress?.remaining != null ? `, ${catalogProgress.remaining} left` : ''}`
                            : 'Build all series'}
                    </button>
                    <span className="subtle">Applies every series catalogue below (across all authors). Doesn't touch book-title or author guesses.</span>
                </div>
            )}

            {(rows?.length ?? 0) > 0 && (
                <div className="toolbar">
                    <button className="btn-danger" onClick={dismissAll} disabled={bulkBusy}
                            title="Mark every listed row reviewed so it leaves this list. Files and guesses are untouched.">
                        {bulkBusy ? 'Dismissing…' : `Dismiss all ${rows.length} listed`}
                    </button>
                    <span className="subtle">Clears the whole list at once (respects the author filter). Files and their guesses are not changed — they just stop showing here.</span>
                </div>
            )}

            {error && <p className="error">{error}</p>}
            {rows === null ? (
                <p>Loading…</p>
            ) : rows.length === 0 ? (
                starredOnly
                    ? <p className="subtle">No rows for starred (priority) authors. <button className="btn-ghost" onClick={() => setStarredOnly(false)}>Show all authors</button></p>
                    : isbnStatusFilter !== 'all'
                        ? <p className="subtle">No rows currently have that ISBN status. <button className="btn-ghost" onClick={() => setIsbnStatusFilter('all')}>Clear ISBN status filter</button></p>
                        : <p className="subtle">Nothing to review. Run the identify job to populate this.</p>
            ) : filtered.length === 0 ? (
                <p className="subtle">
                    No rows match the current filter{filter.trim() ? ` “${filter.trim()}”` : ''}
                    {isbnStatusFilter !== 'all' ? ' (ISBN status filter is also narrowing the list)' : ''}.
                    {' '}<button className="btn-ghost" onClick={() => { setFilter(''); setIsbnStatusFilter('all') }}>Clear filters</button>
                </p>
            ) : (() => {
                // Order every row by author so a given author's files sit together,
                // then by title within an author. Blank authors sort last.
                const authorKey = (r) => (r.linkedAuthorName || r.author || '').trim().toLowerCase()
                const byAuthor = (a, b) => {
                    const ka = authorKey(a), kb = authorKey(b)
                    if (!ka !== !kb) return ka ? -1 : 1 // named authors before blank
                    return ka.localeCompare(kb)
                        || (a.title || a.matchedTitle || '').localeCompare(b.title || b.matchedTitle || '')
                }
                // Tracked rows group by the author's CURRENT folder name on disk —
                // the link is folder-driven, so the folder name (not Author.Name,
                // which can drift after a rename until the folder itself is renamed)
                // is the ground truth for "who this file is actually filed under".
                const folderKey = (r) => (r.authorFolderName || r.linkedAuthorName || '').trim().toLowerCase()
                const byAuthorFolder = (a, b) => {
                    const ka = folderKey(a), kb = folderKey(b)
                    if (!ka !== !kb) return ka ? -1 : 1
                    return ka.localeCompare(kb)
                        || (a.title || a.matchedTitle || '').localeCompare(b.title || b.matchedTitle || '')
                }
                const untracked = filtered.filter(r => r.source === 'untracked').sort(byAuthor)
                const tracked   = filtered.filter(r => r.source !== 'untracked').sort(byAuthorFolder)
                const tableProps = { busy, expanded, isbnTitles, reassignToIsbnAuthor, toggleCatalog, setPreview, apply, assignAuthor, assignUnknown, applyCatalog, dismiss, deleteFile, setAuthorEdit, setTitleEdit, setWorkSearch }
                return (
                    <>
                        <h2 style={{ marginTop: '1.5rem' }}>
                            Untracked
                            <span className="subtle" style={{ fontWeight: 400, fontSize: '0.85em', marginLeft: '0.5rem' }}>({untracked.length})</span>
                        </h2>
                        <p className="subtle" style={{ marginBottom: '0.5rem' }}>
                            Files in the <code>__unknown</code> folder — not yet assigned to any author.
                        </p>
                        {untracked.length === 0
                            ? <p className="subtle">None.</p>
                            : <RowTable rows={untracked} {...tableProps} />}

                        <h2 style={{ marginTop: '2rem' }}>
                            Tracked
                            <span className="subtle" style={{ fontWeight: 400, fontSize: '0.85em', marginLeft: '0.5rem' }}>
                                ({trackedTotal.toLocaleString()})
                            </span>
                        </h2>
                        <p className="subtle" style={{ marginBottom: '0.5rem' }}>
                            Files already in an author folder — waiting to be matched to a specific book.
                        </p>
                        {trackedPageCount > 1 && (
                            <div style={{ display: 'flex', gap: '0.6rem', alignItems: 'center', marginBottom: '0.5rem' }}>
                                <button className="btn-ghost" disabled={trackedPage === 0}
                                        onClick={() => setTrackedPage(p => Math.max(0, p - 1))}>
                                    ← Prev
                                </button>
                                <span className="subtle">
                                    Page {trackedPage + 1} of {trackedPageCount} ({trackedPageSize.toLocaleString()} per page)
                                </span>
                                <button className="btn-ghost" disabled={trackedPage >= trackedPageCount - 1}
                                        onClick={() => setTrackedPage(p => Math.min(trackedPageCount - 1, p + 1))}>
                                    Next →
                                </button>
                            </div>
                        )}
                        {tracked.length === 0
                            ? <p className="subtle">None.</p>
                            : <RowTable rows={tracked} {...tableProps} />}
                    </>
                )
            })()}

            {authorEdit && (
                <AuthorEditPopover
                    scanId={authorEdit.id}
                    current={authorEdit.current}
                    onSave={setAuthor}
                    onClose={() => setAuthorEdit(null)} />
            )}

            {titleEdit && (
                <TitleEditPopover
                    scanId={titleEdit.id}
                    current={titleEdit.current}
                    onSave={setTitle}
                    onClose={() => setTitleEdit(null)} />
            )}

            {workSearch && (
                <div className="modal-backdrop" style={{ zIndex: 1200 }} onClick={() => setWorkSearch(null)}>
                    <div className="modal" style={{ width: 'min(680px, 94vw)', maxHeight: '85vh', overflow: 'auto', display: 'flex', flexDirection: 'column' }}
                         onClick={e => e.stopPropagation()}>
                        <div className="modal-header">
                            <h3 style={{ margin: 0 }}>Find this book on OpenLibrary</h3>
                            <button className="btn-ghost" onClick={() => setWorkSearch(null)}>&times;</button>
                        </div>
                        <OpenLibraryWorkSearch
                            initialQuery={workSearch.initialQuery}
                            introText="Search OpenLibrary by book title, then match this file to the selected work — applied immediately (author created if needed, file moved and linked)."
                            searchPlaceholder="Book title to search on OpenLibrary…"
                            readyText="Edit the title if needed, then click Search OpenLibrary."
                            emptyText="No OpenLibrary works found for this guess."
                            resultText="Choose one OpenLibrary result below. Nothing is auto-used."
                            actionLabel="Match file to this work"
                            actionBusyLabel="Matching…"
                            quickFills={[
                                { label: 'File name', value: workSearch.fileTitle },
                                { label: 'Suggested title', value: workSearch.suggestedTitle },
                                { label: 'Author', value: workSearch.author },
                            ]}
                            onUse={(work) => applyWork(workSearch.id, work)} />
                    </div>
                </div>
            )}

            {preview && (
                <BookPreview fileId={preview.fileId} format={preview.format}
                    srcUrl={preview.srcUrl}
                    title={preview.title} onClose={() => setPreview(null)} />
            )}
        </div>
    )
}

// Shows the title a row's ISBN would resolve to (the OpenLibrary work Apply would
// use) for a row that has an ISBN but no guessed/known title. Fed by the parent's
// lazily-populated isbnTitles map. When the resolved work's author disagrees with
// the folder author, Apply refuses it — so it names that author and offers a
// "Reassign" button that re-files the book under them.
function IsbnTitleCell({ info, row, busy, onReassign }) {
    if (!info || info.state === 'loading')
        return <span className="subtle" style={{ fontSize: '0.85em' }}>resolving ISBN…</span>
    if (info.state === 'quota')
        return <span className="subtle" style={{ fontSize: '0.85em' }}
                     title="Google Books' daily lookup quota is used up. Nothing was cached — this ISBN will be resolved again automatically once the quota resets.">
            ⏳ Google quota — retry tomorrow
        </span>
    if (info.state !== 'done' || !info.title)
        return <span className="subtle">—</span>
    // A real mismatch requires that we actually KNOW the ISBN's author and it differs.
    // matches === null means the ISBN has a title but no listed author — "not listed",
    // not "different".
    const mismatch = info.matches === false && !!info.author
    return (
        <span title="Resolved from this row's ISBN — the title Apply would link the file to">
            {info.title}
            <span className="subtle" style={{ fontSize: '0.72em', display: 'block' }}>
                via ISBN{info.author ? ` · ${info.author}` : ' · author not listed'}
                {mismatch && (
                    <span style={{ color: 'var(--danger, #b91c1c)' }}>
                        {' '}— different author, Apply won’t re-file across authors
                    </span>
                )}
            </span>
            {mismatch && info.workKey && (
                <button className="btn-ghost" disabled={busy?.has(row.id)}
                        style={{ fontSize: '0.72em', padding: '0.1em 0.4em', marginTop: '0.2rem' }}
                        title={`Move this file to ${info.author} and link "${info.title}"`}
                        onClick={() => onReassign(row.id, info)}>
                    {busy?.has(row.id) ? '…' : `↪ Reassign to ${info.author}`}
                </button>
            )}
        </span>
    )
}

function RowTable({ rows, busy, expanded, isbnTitles, reassignToIsbnAuthor, toggleCatalog, setPreview, apply, assignAuthor, assignUnknown, applyCatalog, dismiss, deleteFile, setAuthorEdit, setTitleEdit, setWorkSearch }) {
    return (
        <table className="grid">
            <thead>
                <tr>
                    <th>File</th>
                    <th>Guessed author</th>
                    <th>Guessed title</th>
                    <th>Series</th>
                    <th>ISBN</th>
                    <th>Also by</th>
                    <th>Series catalogue</th>
                    <th></th>
                </tr>
            </thead>
            <tbody>
                {rows.map(r => (
                    <Fragment key={r.id}>
                    <tr>
                        <td style={{ maxWidth: 320 }}>
                            <div style={{ fontSize: '0.8em', wordBreak: 'break-all' }}>{r.path}</div>
                            {r.linkedAuthorName && (
                                <div className="subtle" style={{ fontSize: '0.78em' }}>
                                    linked to {r.authorId
                                        ? <Link to={`/authors/${r.authorId}`}>{r.linkedAuthorName}</Link>
                                        : r.linkedAuthorName}
                                </div>
                            )}
                        </td>
                        <td>
                            <div style={{ display: 'flex', alignItems: 'center', gap: '0.3rem' }}>
                                <span>{r.author ?? '—'}</span>
                                <button className="btn-ghost" style={{ fontSize: '0.75em', padding: '0.1em 0.35em' }}
                                        title="Search for and change the guessed author"
                                        onClick={() => setAuthorEdit({ id: r.id, current: r.author ?? '' })}>
                                    ✎
                                </button>
                            </div>
                        </td>
                        <td>
                            {r.bookId != null
                                    // Already matched: the file's title is settled — show the
                                    // real linked book title (never the front-matter guess),
                                    // and there's no Apply action that could overwrite it.
                                    ? <span title="Already matched to this book — its title is locked and won't be changed by Apply">
                                          {r.matchedTitle ?? '(matched)'}
                                          <span className="subtle" style={{ fontSize: '0.72em', display: 'block' }}>✓ matched — title locked</span>
                                      </span>
                                    : r.title
                                        // Has a guessed title — show it with edit button, but also check whether
                                        // the ISBN (if any) resolves to a different author so the
                                        // reassign affordance is visible even when a title exists.
                                        ? <>
                                            <div style={{ display: 'flex', alignItems: 'center', gap: '0.3rem' }}>
                                                <span>{r.title}</span>
                                                {r.bookId == null && (
                                                    <button className="btn-ghost" style={{ fontSize: '0.75em', padding: '0.1em 0.35em' }}
                                                            title="Edit the guessed title"
                                                            onClick={() => setTitleEdit({ id: r.id, current: r.title ?? '' })}>
                                                        ✎
                                                    </button>
                                                )}
                                            </div>
                                            {r.isbn && isbnTitles?.[r.id]?.matches === false && isbnTitles[r.id].author && isbnTitles[r.id].workKey && (
                                                <>
                                                    <span className="subtle" style={{ fontSize: '0.72em', display: 'block', color: 'var(--danger, #b91c1c)' }}>
                                                        via ISBN · {isbnTitles[r.id].author} — different author, Apply won’t re-file across authors
                                                    </span>
                                                    <button className="btn-ghost" disabled={busy?.has(r.id)}
                                                            style={{ fontSize: '0.72em', padding: '0.1em 0.4em', marginTop: '0.2rem' }}
                                                            title={`Move this file to ${isbnTitles[r.id].author} and link "${isbnTitles[r.id].title || r.title}"`}
                                                            onClick={() => reassignToIsbnAuthor(r.id, isbnTitles[r.id])}>
                                                        {busy?.has(r.id) ? '…' : `↪ Reassign to ${isbnTitles[r.id].author}`}
                                                    </button>
                                                </>
                                            )}
                                          </>
                                        // No guessed/known title but there's an ISBN — show what
                                        // title that ISBN would resolve to (what Apply would use).
                                        : r.isbn
                                            ? <IsbnTitleCell info={isbnTitles?.[r.id]} row={r} busy={busy}
                                                             onReassign={reassignToIsbnAuthor} />
                                            : '—'}
                        </td>
                        <td>{r.series ? `${r.series}${r.seriesPosition ? ` #${r.seriesPosition}` : ''}` : '—'}</td>
                        <td>{r.isbn ?? '—'}</td>
                        <td style={{ maxWidth: 240 }}>
                            {r.alsoBy?.length
                                ? <span className="subtle" style={{ fontSize: '0.8em' }}>{r.alsoBy.join(' · ')}</span>
                                : '—'}
                        </td>
                        <td>
                            {r.seriesCatalog?.length
                                ? <button className="btn-ghost" onClick={() => toggleCatalog(r.id)}
                                          title="Show the series and titles found in this book's bibliography">
                                    {expanded.has(r.id) ? '▾' : '▸'} {r.seriesCatalog.length} series
                                    {' '}({r.seriesCatalog.reduce((n, s) => n + (s.titles?.length ?? 0), 0)} titles)
                                  </button>
                                : '—'}
                            {r.seriesCatalog?.length > 0 && r.authorId != null && (
                                <div style={{ marginTop: '0.3rem' }}>
                                    <button disabled={busy.has(r.id)}
                                            title="Create these series for the author and link matching owned books"
                                            onClick={() => applyCatalog(r.id)}>
                                        {busy.has(r.id) ? '…' : 'Build series'}
                                    </button>
                                </div>
                            )}
                        </td>
                        <td>
                            <div style={{ display: 'flex', gap: '0.3rem', flexWrap: 'wrap' }}>
                                {r.fileId != null && (
                                    <button className="btn-ghost"
                                            onClick={() => setPreview({ fileId: r.fileId, format: r.format, title: r.title })}>
                                        Preview
                                    </button>
                                )}
                                {r.fileId == null && r.format && (
                                    <button className="btn-ghost"
                                            onClick={() => setPreview({
                                                fileId: null,
                                                format: r.format,
                                                title: r.title,
                                                srcUrl: `/api/identified/${r.id}/preview?format=${encodeURIComponent(r.format)}`,
                                            })}>
                                        Preview
                                    </button>
                                )}
                                {/* Apply is ONLY offered for a file not yet matched to a
                                    book. A matched file's title is settled (shown locked
                                    above), so the guess must never overwrite its book. */}
                                {r.fileId != null && r.bookId == null && (r.isbn || r.title) && (
                                    <button disabled={busy.has(r.id)}
                                            title="Match this file to an OpenLibrary work using the guess"
                                            onClick={() => apply(r.id)}>
                                        {busy.has(r.id) ? '…' : 'Apply'}
                                    </button>
                                )}
                                {/* Tracked files (authorId set) take their author from the
                                    folder they live in — it's not changed here, so no
                                    "Accept author" action. Untracked files get "Assign to …". */}
                                {r.source === 'untracked' && r.author && (
                                    <button disabled={busy.has(r.id)}
                                            title={`File this book under "${r.author}". Resolves them on OpenLibrary; if they're not on OL, they're added as a manual author and the file is filed under them anyway.`}
                                            onClick={() => assignAuthor(r.id)}>
                                        {busy.has(r.id) ? '…' : `Assign to ${r.author}`}
                                    </button>
                                )}
                                {r.source === 'untracked' && (
                                    <button className="btn-ghost" disabled={busy.has(r.id)}
                                            title="File under the catch-all 'Unknown Author'. You can still match it to a book on OpenLibrary afterwards (it stays under Unknown Author)."
                                            onClick={() => assignUnknown(r.id)}>
                                        {busy.has(r.id) ? '…' : 'Map to Unknown Author'}
                                    </button>
                                )}
                                <button className="btn-ghost" disabled={busy.has(r.id)}
                                        title="Search OpenLibrary by book title and match this file to the selected work — applied immediately"
                                        onClick={() => setWorkSearch({
                                            id: r.id,
                                            initialQuery: r.title || fileStem(r.path),
                                            fileTitle: fileStem(r.path),
                                            suggestedTitle: r.title,
                                            author: r.author,
                                        })}>
                                    Find on OL
                                </button>
                                <button className="btn-ghost" disabled={busy.has(r.id)}
                                        title="Mark reviewed and remove from this list"
                                        onClick={() => dismiss(r.id)}>
                                    Dismiss
                                </button>
                                {r.source === 'untracked' && (
                                    <button className="btn-ghost" disabled={busy.has(r.id)}
                                            style={{ color: 'var(--danger, #b91c1c)' }}
                                            title="Permanently delete this __unknown file from disk"
                                            onClick={() => deleteFile(r.id)}>
                                        🗑 Delete
                                    </button>
                                )}
                            </div>
                        </td>
                    </tr>
                    {expanded.has(r.id) && r.seriesCatalog?.length > 0 && (
                        <tr>
                            <td colSpan={8} style={{ background: 'var(--surface-2, #f6f6f6)' }}>
                                <div style={{ display: 'flex', flexWrap: 'wrap', gap: '1.5rem', padding: '0.4rem 0.2rem' }}>
                                    {r.seriesCatalog.map((s, i) => (
                                        <div key={i} style={{ minWidth: 220 }}>
                                            <div style={{ fontWeight: 600 }}>
                                                {s.series}
                                                {s.genre && <span className="subtle" style={{ fontWeight: 400 }}> · {s.genre}</span>}
                                            </div>
                                            <ol style={{ margin: '0.25rem 0 0', paddingLeft: '1.4rem', fontSize: '0.85em' }}>
                                                {s.titles.map((t, j) => <li key={j}>{t}</li>)}
                                            </ol>
                                        </div>
                                    ))}
                                </div>
                            </td>
                        </tr>
                    )}
                    </Fragment>
                ))}
            </tbody>
        </table>
    )
}

// Inline popover that lets the user type an author name and search OpenLibrary.
// Selecting a result writes the chosen name back to the scan row.
function AuthorEditPopover({ scanId, current, onSave, onClose }) {
    const [query, setQuery] = useState(current)
    const [results, setResults] = useState(null)
    const [searching, setSearching] = useState(!!current?.trim())   // the initial query is searched on open
    const [error, setError] = useState(null)
    const debounce = useRef(null)
    const inputRef = useRef(null)

    useEffect(() => { inputRef.current?.focus() }, [])

    useEffect(() => {
        clearTimeout(debounce.current)
        if (!query.trim()) return
        debounce.current = setTimeout(async () => {
            try {
                const r = await fetch(`/api/openlibrary/search-authors?q=${encodeURIComponent(query.trim())}`)
                if (!r.ok) throw new Error(r.statusText)
                setResults(await r.json())
            } catch (e) {
                setError(String(e))
                setResults([])
            } finally {
                setSearching(false)
            }
        }, 380)
        return () => clearTimeout(debounce.current)
    }, [query])

    return (
        <div className="modal-backdrop" style={{ zIndex: 1200 }} onClick={onClose}>
            <div className="modal" style={{ width: 'min(480px, 94vw)', maxHeight: '80vh', display: 'flex', flexDirection: 'column' }}
                 onClick={e => e.stopPropagation()}>
                <div className="modal-header">
                    <h3 style={{ margin: 0 }}>Change guessed author</h3>
                    <button className="btn-ghost" onClick={onClose}>&times;</button>
                </div>
                <div style={{ padding: '0.5rem 0 0.25rem' }}>
                    <input
                        ref={inputRef}
                        value={query}
                        onChange={e => {
                            const next = e.target.value
                            setQuery(next); setError(null); setSearching(!!next.trim())
                            if (!next.trim()) setResults(null)
                        }}
                        placeholder="Type to search OpenLibrary…"
                        style={{ width: '100%', boxSizing: 'border-box' }} />
                </div>
                <div style={{ display: 'flex', gap: '0.5rem', marginBottom: '0.5rem' }}>
                    <button onClick={() => onSave(scanId, query.trim())} disabled={!query.trim()}>
                        Use "{query.trim() || '…'}"
                    </button>
                    <button className="btn-ghost" onClick={() => onSave(scanId, '')}>
                        Clear
                    </button>
                </div>
                {error && <p className="error" style={{ margin: '0 0 0.4rem' }}>{error}</p>}
                {searching && <p className="subtle" style={{ margin: '0 0 0.4rem' }}>Searching…</p>}
                {results !== null && (
                    results.length === 0
                        ? <p className="subtle" style={{ margin: '0 0 0.4rem' }}>No OpenLibrary matches.</p>
                        : (
                            <ul className="search-results" style={{ overflow: 'auto', margin: 0 }}>
                                {results.map(r => (
                                    <li key={r.key} style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'flex-start', gap: '0.5rem' }}>
                                        <div>
                                            <strong>{r.name}</strong>{' '}
                                            <span className="subtle" style={{ fontSize: '0.85em' }}>
                                                {r.birthDate ?? ''}{r.deathDate ? ` – ${r.deathDate}` : ''}
                                                {r.workCount ? ` · ${r.workCount} works` : ''}
                                                {r.topWork ? ` · ${r.topWork}` : ''}
                                            </span>
                                        </div>
                                        <button onClick={() => onSave(scanId, r.name)}>
                                            Use
                                        </button>
                                    </li>
                                ))}
                            </ul>
                        )
                )}
            </div>
        </div>
    )
}

// Simple popover for editing the guessed title on a scan row. Just a text
// input with save/clear — no OpenLibrary search needed for titles.
function TitleEditPopover({ scanId, current, onSave, onClose }) {
    const [value, setValue] = useState(current)
    const inputRef = useRef(null)

    useEffect(() => { inputRef.current?.focus() }, [])

    return (
        <div className="modal-backdrop" style={{ zIndex: 1200 }} onClick={onClose}>
            <div className="modal" style={{ width: 'min(480px, 94vw)', display: 'flex', flexDirection: 'column' }}
                 onClick={e => e.stopPropagation()}>
                <div className="modal-header">
                    <h3 style={{ margin: 0 }}>Change guessed title</h3>
                    <button className="btn-ghost" onClick={onClose}>&times;</button>
                </div>
                <div style={{ padding: '0.5rem 0 0.25rem' }}>
                    <input
                        ref={inputRef}
                        value={value}
                        onChange={e => setValue(e.target.value)}
                        placeholder="Enter title…"
                        style={{ width: '100%', boxSizing: 'border-box' }} />
                </div>
                <div style={{ display: 'flex', gap: '0.5rem', marginBottom: '0.5rem' }}>
                    <button onClick={() => onSave(scanId, value.trim())} disabled={!value.trim()}>
                        Use "{value.trim() || '…'}"
                    </button>
                    <button className="btn-ghost" onClick={() => onSave(scanId, '')}>
                        Clear
                    </button>
                </div>
            </div>
        </div>
    )
}
