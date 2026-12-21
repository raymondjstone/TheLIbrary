import React, { useEffect, useMemo, useRef, useState } from 'react'
import { Link } from 'react-router-dom'

function FileCandidatesPanel({ bookId, onLink }) {
    const [candidates, setCandidates] = useState(null)
    const [loading, setLoading] = useState(false)
    const [linkBusy, setLinkBusy] = useState(null)
    const [filter, setFilter] = useState('')
    const loaded = useRef(false)

    useEffect(() => {
        if (loaded.current) return
        loaded.current = true
        setLoading(true)
        fetch(`/api/books/${bookId}/file-candidates`)
            .then(r => r.ok ? r.json() : [])
            .then(setCandidates)
            .catch(() => setCandidates([]))
            .finally(() => setLoading(false))
    }, [bookId])

    if (loading) return <div style={{ padding: '0.5rem 1rem', color: 'var(--subtle)', fontSize: '0.85em' }}>Searching for matches…</div>
    if (!candidates?.length) return <div style={{ padding: '0.5rem 1rem', color: 'var(--subtle)', fontSize: '0.85em' }}>No candidate files found.</div>

    const pct = v => `${Math.round(v * 100)}%`
    const sourceLabel = s => s === 'linked' ? 'library file' : 'unknown folder'
    const rowKey = c => c.fileId != null ? `f${c.fileId}` : `p${c.fullPath}`

    const q = filter.trim().toLowerCase()
    const visible = q
        ? candidates.filter(c =>
            c.displayName.toLowerCase().includes(q) || (c.fullPath ?? '').toLowerCase().includes(q))
        : candidates

    return (
        <div style={{ padding: '0.4rem 1rem 0.6rem', background: 'var(--surface-alt, #f7f7f7)', borderRadius: '0 0 4px 4px' }}>
            <div style={{ display: 'flex', alignItems: 'center', gap: '0.5rem', marginBottom: '0.3rem' }}>
                <span style={{ fontSize: '0.78em', color: 'var(--subtle)' }}>
                    Potential matches ({q ? `${visible.length} of ${candidates.length}` : candidates.length})
                </span>
                <input
                    type="search"
                    placeholder="Filter matches…"
                    value={filter}
                    onChange={e => setFilter(e.target.value)}
                    style={{ marginLeft: 'auto', padding: '0.15rem 0.4rem', fontSize: '0.8em', width: '14rem' }} />
            </div>
            {visible.length === 0 ? (
                <div style={{ color: 'var(--subtle)', fontSize: '0.82em', padding: '0.2rem 0' }}>
                    No matches contain "{filter.trim()}".
                </div>
            ) : (
            <table style={{ width: '100%', fontSize: '0.82em', borderCollapse: 'collapse' }}>
                <thead>
                    <tr style={{ color: 'var(--subtle)' }}>
                        <th style={{ textAlign: 'left', fontWeight: 500, padding: '0 0.4rem 0.2rem 0' }}>File</th>
                        <th style={{ textAlign: 'left', fontWeight: 500, padding: '0 0.4rem 0.2rem' }}>Source</th>
                        <th style={{ textAlign: 'right', fontWeight: 500, padding: '0 0 0.2rem 0.4rem' }}>Match</th>
                        <th></th>
                    </tr>
                </thead>
                <tbody>
                    {visible.map(c => {
                        const k = rowKey(c)
                        return (
                        <tr key={k} style={{ borderTop: '1px solid var(--border, #eee)' }}>
                            <td style={{ padding: '0.2rem 0.4rem 0.2rem 0', wordBreak: 'break-all' }}>
                                {c.displayName}
                            </td>
                            <td style={{ padding: '0.2rem 0.4rem', whiteSpace: 'nowrap', color: 'var(--subtle)' }}>
                                {sourceLabel(c.source)}
                            </td>
                            <td style={{ padding: '0.2rem 0 0.2rem 0.4rem', textAlign: 'right', whiteSpace: 'nowrap' }}>
                                {pct(c.score)}
                            </td>
                            <td style={{ padding: '0.2rem 0 0.2rem 0.6rem', whiteSpace: 'nowrap' }}>
                                <button
                                    className="btn-ghost"
                                    disabled={linkBusy === k}
                                    style={{ fontSize: '0.85em', marginRight: '0.3rem' }}
                                    onClick={async () => { setLinkBusy(k); await onLink(c, false); setLinkBusy(null) }}>
                                    Link
                                </button>
                                {c.source === 'unknown' && (
                                    <button
                                        className="btn-ghost"
                                        disabled={linkBusy === k}
                                        style={{ fontSize: '0.85em' }}
                                        onClick={async () => { setLinkBusy(k); await onLink(c, true); setLinkBusy(null) }}>
                                        Link &amp; Move
                                    </button>
                                )}
                            </td>
                        </tr>
                        )
                    })}
                </tbody>
            </table>
            )}
        </div>
    )
}

// Last fetched year range and its rows, so returning to the page shows them at once.
let cachedReleases = null // { key, data }
const rangeKey = (min, max) => `${min}|${max}`
// A year box is sent to the server only when empty or a full 4-digit year; a
// half-typed value keeps the current rows (the client-side filter still applies).
const isYearOrEmpty = (v) => v === '' || /^\d{4}$/.test(v)

export default function AllRecentReleases() {
    // Default the year filter to the current year only, so the page opens showing
    // just this year's releases; clear either box to widen the range.
    const currentYear = String(new Date().getFullYear())
    const [releases, setReleases] = useState(() =>
        cachedReleases?.key === rangeKey(currentYear, currentYear) ? cachedReleases.data : null)
    const [error, setError] = useState(null)
    const [nzbSites, setNzbSites] = useState([])
    const [searchQuery, setSearchQuery] = useState('')
    const [genreFilter, setGenreFilter] = useState('')
    const [minYear, setMinYear] = useState(currentYear)
    const [maxYear, setMaxYear] = useState(currentYear)
    const [expandedCandidates, setExpandedCandidates] = useState(new Set())

    useEffect(() => {
        fetch('/api/nzb-sites')
            .then(r => r.ok ? r.json() : [])
            .then(sites => setNzbSites(sites.filter(s => s.active)))
            .catch(() => {})
    }, [])

    const nzbLinks = (title, authorName) => {
        if (!nzbSites.length) return null
        const enc = s => encodeURIComponent(s)
        const searchTerm = `${authorName} ${title}`.trim()
        return nzbSites.map(site => {
            const url = site.urlTemplate
                .replace('{Title}', enc(title))
                .replace('{Author}', enc(authorName))
                .replace('{SearchTerm}', enc(searchTerm))
            return (
                <a key={site.id} href={url} target="_blank" rel="noreferrer"
                    style={{ fontSize: '0.8em', marginRight: '0.4rem', whiteSpace: 'nowrap' }}>
                    {site.name}
                </a>
            )
        })
    }

    // The server applies the year range (after its edition collapse, the same rule
    // as the filter below), so the default current-year view no longer downloads
    // every tracked author's last five years (~260k rows) to show a few thousand.
    const loadSeq = useRef(0)
    const load = async (min, max) => {
        const mine = ++loadSeq.current
        setError(null)
        try {
            const qs = new URLSearchParams()
            if (min) qs.set('minYear', min)
            if (max) qs.set('maxYear', max)
            const q = qs.toString()
            const r = await fetch('/api/books/recent-releases/all' + (q ? `?${q}` : ''))
            if (!r.ok) {
                const body = await r.text().catch(() => '')
                throw new Error(`${r.status} ${r.statusText} ${body}`.trim())
            }
            const data = await r.json()
            if (mine !== loadSeq.current) return // a newer range was requested meanwhile
            cachedReleases = { key: rangeKey(min, max), data }
            setReleases(data)
        } catch (e) {
            if (mine !== loadSeq.current) return
            setReleases(prev => prev ?? [])
            setError(String(e.message || e))
        }
    }

    // Refetch when the year range settles on a valid value: immediately on first
    // load, debounced while typing.
    const firstLoad = useRef(true)
    useEffect(() => {
        if (!isYearOrEmpty(minYear) || !isYearOrEmpty(maxYear)) return
        const delay = firstLoad.current ? 0 : 400
        firstLoad.current = false
        const t = setTimeout(() => load(minYear, maxYear), delay)
        return () => clearTimeout(t)
    }, [minYear, maxYear])

    const allGenres = useMemo(() => {
        if (!releases) return []
        const counts = {}
        for (const b of releases) {
            if (!b.subjects) continue
            for (const g of b.subjects.split(';')) {
                const t = g.trim()
                if (t) {
                    const normalized = t.charAt(0).toUpperCase() + t.slice(1).toLowerCase()
                    counts[normalized] = (counts[normalized] ?? 0) + 1
                }
            }
        }
        return Object.entries(counts).sort((a, b) => b[1] - a[1]).map(([g]) => g)
    }, [releases])

    const filtered = useMemo(() => {
        if (!releases) return null
        let rows = releases
        if (searchQuery.trim()) {
            const q = searchQuery.toLowerCase()
            rows = rows.filter(b =>
                b.title.toLowerCase().includes(q) || b.authorName.toLowerCase().includes(q)
            )
        }
        if (genreFilter) {
            const filterNorm = genreFilter.toLowerCase()
            rows = rows.filter(b => b.subjects?.split(';').some(s => s.trim().toLowerCase() === filterNorm))
        }
        if (minYear) {
            const y = Number(minYear)
            rows = rows.filter(b => b.firstPublishYear != null && b.firstPublishYear >= y)
        }
        if (maxYear) {
            const y = Number(maxYear)
            rows = rows.filter(b => b.firstPublishYear != null && b.firstPublishYear <= y)
        }
        return rows
    }, [releases, searchQuery, genreFilter, minYear, maxYear])

    // Group by the day a book was ADDED to the library (not its publish year) so
    // it's obvious what arrived each day — and equally obvious when nothing new
    // has come in. Books that predate added-date tracking fall into a single
    // "before tracking" bucket shown last.
    const dateKey = (b) => {
        if (!b.createdAt) return 'unknown'
        const d = new Date(b.createdAt)
        return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`
    }
    const dateLabel = (key) => {
        if (key === 'unknown') return 'Added before tracking'
        const [y, m, d] = key.split('-')
        return new Date(Number(y), Number(m) - 1, Number(d))
            .toLocaleDateString(undefined, { weekday: 'long', day: 'numeric', month: 'long', year: 'numeric' })
    }
    const byDate = filtered
        ? filtered.reduce((acc, b) => {
            const k = dateKey(b)
            ;(acc[k] ||= []).push(b)
            return acc
        }, {})
        : null

    const dates = byDate
        ? Object.keys(byDate).sort((a, b) => {
            if (a === 'unknown') return 1
            if (b === 'unknown') return -1
            return a < b ? 1 : -1 // newest day first
        })
        : []

    const toggleCandidates = (bookId) => {
        setExpandedCandidates(prev => {
            const n = new Set(prev)
            n.has(bookId) ? n.delete(bookId) : n.add(bookId)
            return n
        })
    }

    const linkFile = async (book, candidate, move) => {
        const body = candidate.fileId
            ? { fileId: candidate.fileId, move }
            : { filePath: candidate.fullPath, move }
        try {
            const r = await fetch(`/api/books/${book.id}/link-file`, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(body),
            })
            if (!r.ok) throw new Error((await r.json().catch(() => ({}))).error || r.statusText)
            setReleases(prev => prev?.map(b => b.id === book.id ? { ...b, owned: true } : b))
            if (cachedReleases) cachedReleases = { ...cachedReleases, data: cachedReleases.data.map(b => b.id === book.id ? { ...b, owned: true } : b) }
        } catch (e) {
            alert(`Link failed: ${e.message}`)
        }
    }

    return (
        <section>
            {error ? <p className="error">{error}</p> : null}

            <div className="toolbar">
                <h2 style={{ margin: 0, fontWeight: 600 }}>All Recent Releases</h2>
                <input
                    type="search"
                    placeholder="Search title or author…"
                    value={searchQuery}
                    onChange={e => setSearchQuery(e.target.value)}
                    style={{ width: '18rem' }} />
                {allGenres.length > 0 && (
                    <select value={genreFilter} onChange={e => setGenreFilter(e.target.value)} style={{ maxWidth: '14rem' }}>
                        <option value="">All genres</option>
                        {allGenres.slice(0, 40).map(g => <option key={g} value={g}>{g}</option>)}
                    </select>
                )}
                <input
                    type="number" placeholder="Min year" value={minYear}
                    onChange={e => setMinYear(e.target.value)}
                    style={{ width: '7rem' }} />
                <input
                    type="number" placeholder="Max year" value={maxYear}
                    onChange={e => setMaxYear(e.target.value)}
                    style={{ width: '7rem' }} />
                <span className="count" style={{ color: 'var(--subtle)', marginLeft: 'auto' }}>
                    {filtered ? `${filtered.length} book${filtered.length === 1 ? '' : 's'} from all tracked authors` : ''}
                </span>
                <button className="btn-ghost" onClick={load}>Refresh</button>
            </div>

            {filtered === null && !error && (
                <p style={{ color: 'var(--subtle)' }}>Loading…</p>
            )}

            {filtered !== null && filtered.length === 0 && !error && (
                <p style={{ color: 'var(--subtle)' }}>
                    {releases?.length === 0
                        ? 'No releases found. Make sure authors have been synced and their works fetched.'
                        : 'No results match the current filter.'}
                </p>
            )}

            {dates.map(key => (
                <div key={key} style={{ marginBottom: '2rem' }}>
                    <h3 style={{ margin: '0 0 0.5rem', fontWeight: 600, fontSize: '1.05rem', color: 'var(--subtle)' }}>
                        {dateLabel(key)} <span style={{ fontWeight: 400 }}>({byDate[key].length})</span>
                    </h3>
                    <table className="grid">
                        <thead>
                            <tr>
                                <th style={{ width: '1%' }}></th>
                                <th style={{ width: '1%' }}></th>
                                <th>Title</th>
                                <th>Author</th>
                                <th>Released</th>
                                <th>Owned</th>
                            </tr>
                        </thead>
                        <tbody>
                            {byDate[key].map(b => (
                                <React.Fragment key={b.id}>
                                <tr className={b.owned ? '' : 'missing'}>
                                    <td>
                                        {b.coverId
                                            ? <img alt="" loading="lazy"
                                                src={`https://covers.openlibrary.org/b/id/${b.coverId}-S.jpg`} />
                                            : null}
                                    </td>
                                    <td style={{ whiteSpace: 'nowrap' }}>
                                        {!b.owned && (
                                            <button
                                                className="btn-ghost"
                                                title={expandedCandidates.has(b.id) ? 'Hide matches' : 'Find matching files'}
                                                style={{ fontSize: '0.8em', padding: '0.1rem 0.3rem' }}
                                                onClick={() => toggleCandidates(b.id)}>
                                                {expandedCandidates.has(b.id) ? '▲' : '▼'}
                                            </button>
                                        )}
                                    </td>
                                    <td>
                                        <Link to={`/authors/${b.authorId}#book-${b.id}`}>
                                            {b.title}
                                        </Link>
                                        {b.series && (
                                            <div style={{ marginTop: '0.1rem', fontSize: '0.8em', color: 'var(--subtle)' }}>
                                                {b.series}{b.seriesPosition ? ` #${b.seriesPosition}` : ''}
                                            </div>
                                        )}
                                        {b.subjects && (
                                            <div style={{ marginTop: '0.2rem', display: 'flex', flexWrap: 'wrap', gap: '0.25rem' }}>
                                                {b.subjects.split(';').slice(0, 4).map(g => (
                                                    <span key={g} style={{
                                                        fontSize: '0.7rem', padding: '0.05rem 0.4rem',
                                                        background: 'var(--surface2, #e5e7eb)',
                                                        borderRadius: '999px', color: 'var(--subtle)'
                                                    }}>{g.trim()}</span>
                                                ))}
                                            </div>
                                        )}
                                        {!b.owned && nzbSites.length > 0 && (
                                            <div style={{ marginTop: '0.2rem' }}>
                                                {nzbLinks(b.title, b.authorName)}
                                            </div>
                                        )}
                                    </td>
                                    <td>
                                        <Link to={`/authors/${b.authorId}`}>{b.authorName}</Link>
                                    </td>
                                    <td style={{ whiteSpace: 'nowrap' }}>{b.firstPublishYear || '—'}</td>
                                    <td>{b.owned ? '✓' : ''}</td>
                                </tr>
                                {expandedCandidates.has(b.id) && (
                                    <tr>
                                        <td colSpan={6} style={{ padding: 0 }}>
                                            <FileCandidatesPanel
                                                bookId={b.id}
                                                onLink={(candidate, move) => linkFile(b, candidate, move)}
                                            />
                                        </td>
                                    </tr>
                                )}
                                </React.Fragment>
                            ))}
                        </tbody>
                    </table>
                </div>
            ))}
        </section>
    )
}
