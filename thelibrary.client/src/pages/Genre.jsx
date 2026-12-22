import { useEffect, useState } from 'react'
import { Link, useParams } from 'react-router-dom'

// Browse books carrying a given OpenLibrary subject tag (auto genre). Reached
// from the genre chips on the Collections page.
export default function Genre() {
    const { genre } = useParams()
    const [result, setResult] = useState(null)   // { genre, rows, error }
    const [filter, setFilter] = useState('all')

    useEffect(() => {
        let cancelled = false
        const done = (rows, error) => { if (!cancelled) setResult({ genre, rows, error }) }
        fetch(`/api/books/by-genre?genre=${encodeURIComponent(genre)}`)
            .then(r => r.ok ? r.json() : Promise.reject(new Error(r.statusText)))
            .then(rows => done(rows, null))
            .catch(e => done([], String(e.message || e)))
        return () => { cancelled = true }
    }, [genre])

    // A result for another genre counts as still loading.
    const current = result?.genre === genre ? result : null
    const rows = current?.rows ?? null
    const error = current?.error ?? null

    const shown = rows?.filter(b =>
        filter === 'all' || (filter === 'owned' && b.owned) || (filter === 'missing' && !b.owned)) ?? null

    return (
        <section>
            <h2>Genre: {genre}</h2>
            <div className="toolbar">
                <Link className="btn-ghost" to="/collections">← Collections</Link>
                <select value={filter} onChange={e => setFilter(e.target.value)}>
                    <option value="all">All</option>
                    <option value="owned">Owned</option>
                    <option value="missing">Missing</option>
                </select>
                <span className="count">{shown?.length ?? 0} book(s)</span>
            </div>
            {error ? <p className="error">{error}</p> : null}
            {shown === null
                ? <p>Loading…</p>
                : shown.length === 0
                    ? <p className="subtle">No books for this genre.</p>
                    : <table className="grid">
                        <thead><tr><th>Title</th><th>Author</th><th>Year</th><th>Status</th></tr></thead>
                        <tbody>
                            {shown.map(b => (
                                <tr key={b.id}>
                                    <td>{b.title}{b.seriesName ? <span className="subtle"> ({b.seriesName})</span> : null}</td>
                                    <td><Link to={`/authors/${b.authorId}`}>{b.authorName}</Link></td>
                                    <td>{b.firstPublishYear ?? '—'}</td>
                                    <td>{b.owned ? <span className="pill pill-active">Owned</span> : b.wanted ? <span className="pill pill-pending">Wanted</span> : <span className="subtle">Missing</span>}</td>
                                </tr>
                            ))}
                        </tbody>
                    </table>}
        </section>
    )
}
