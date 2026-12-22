import { useEffect, useRef, useState } from 'react'
import ePub from 'epubjs'
import JSZip from 'jszip'

// epub.js parses every content document as strict XHTML (XML). XML only predefines
// five entities (amp, lt, gt, quot, apos), so an EPUB whose markup uses HTML named
// entities — &nbsp;, &mdash;, &copy;, … — makes the browser's XML parser fail with
// "Entity 'nbsp' not defined" and the page renders blank up to the first error,
// even though lenient readers (most e-readers) open it fine. We rewrite
// those entities to their literal Unicode characters before epub.js sees the bytes.
const XML_ENTITIES = new Set(['amp', 'lt', 'gt', 'quot', 'apos'])
const ENTITY_RX = /&([a-zA-Z][a-zA-Z0-9]*);/g
const TEXT_ENTRY_RX = /\.(x?html?|xml|opf|ncx|svg)$/i
const entityCache = new Map()

function decodeNamedEntity(name) {
    if (!entityCache.has(name)) {
        const el = document.createElement('textarea')
        el.innerHTML = `&${name};`
        const v = el.value
        // Unknown entity → textarea leaves it untouched; treat as "no change".
        // Never emit a raw &, < or > — that would corrupt the XML structure.
        entityCache.set(name, v === `&${name};` || /[&<>]/.test(v) ? null : v)
    }
    return entityCache.get(name)
}

function fixEntities(text) {
    return text.replace(ENTITY_RX, (m, name) => {
        if (XML_ENTITIES.has(name)) return m
        const decoded = decodeNamedEntity(name)
        return decoded ?? m
    })
}

// Loads the EPUB zip, rewrites HTML named entities in its text documents, and
// returns a repacked ArrayBuffer. Best-effort: any failure falls back to the
// original buffer so the preview is never worse off than before.
async function sanitizeEpubEntities(buf) {
    try {
        const zip = await JSZip.loadAsync(buf)
        const textEntries = Object.values(zip.files).filter(f => !f.dir && TEXT_ENTRY_RX.test(f.name))
        let changed = false
        for (const entry of textEntries) {
            const original = await entry.async('string')
            const fixed = fixEntities(original)
            if (fixed !== original) { zip.file(entry.name, fixed); changed = true }
        }
        if (!changed) return buf
        return await zip.generateAsync({ type: 'arraybuffer' })
    } catch {
        return buf
    }
}

// Modal preview for ebook files. Supports three formats:
//   - EPUB: rendered with epub.js into an inner div (with prev/next nav)
//   - PDF: native browser viewer via <iframe>
//   - TXT: fetched and shown in a <pre> with auto-line-wrap
// Anything else lands on the "preview not available" fallback with a hint
// about converting via reMarkable.
//
// The streaming endpoint (`/api/files/{id}/preview?format=…`) does the
// path-traversal check on the server, so this component just needs the URL.
export default function BookPreview({ fileId, format, onClose, title, srcUrl }) {
    const f = (format || '').toLowerCase()
    // Comic archives get the page-by-page reader ONLY for tracked files (it needs a
    // LocalBookFile id for /cbz-pages). For untracked files (srcUrl, no id) there's no
    // id, so they fall through to EPUB conversion like everything else.
    const comicViaPane = ['cbz', 'cbr', 'zip', 'rar'].includes(f) && fileId != null && !srcUrl
    // Which pane renders the file:
    //   pdf → pdf viewer; txt/rtf → plain-text pane; tracked comics → comic reader;
    //   epub + EVERYTHING else → epub.js (the server converts on the fly).
    const displayFormat =
        f === 'pdf' ? 'pdf'
            : (f === 'txt' || f === 'rtf') ? 'txt'
                : comicViaPane ? f
                    : 'epub'
    // Which format to ask the server for. RTF is requested under its real extension
    // (the server streams it as text). Everything non-native is requested as EPUB so
    // the server converts it (mobi, azw*, doc(x), fb2, lit, cbr, …).
    const requestFormat =
        f === 'pdf' ? 'pdf'
            : f === 'txt' ? 'txt'
                : f === 'rtf' ? 'rtf'
                    : comicViaPane ? f
                        : 'epub'
    // srcUrl previews untracked files (no LBF row yet). Force the requested format onto
    // it so a .doc/.cbr/etc. srcUrl is converted, not served raw.
    let url
    if (srcUrl) {
        const u = new URL(srcUrl, window.location.origin)
        u.searchParams.set('format', requestFormat)
        url = u.pathname + u.search
    } else {
        url = `/api/files/${fileId}/preview?format=${requestFormat}`
    }
    return (
        // zIndex inline override so the preview sits ON TOP of any caller
        // that already opened a stacked modal (e.g. the Untracked browse pane
        // uses zIndex: 1000). The default .modal-backdrop is 100.
        <div className="modal-backdrop" style={{ zIndex: 1100 }} onClick={onClose}>
            {/*
              * The modal needs a CONCRETE height — epub.js sizes its inner
              * iframe to its container's pixel dimensions on first render,
              * and a `maxHeight`-only container with no content collapses
              * to a few pixels, producing a blank pane. Pin to 85vh.
              */}
            <div className="modal"
                 style={{ width: 'min(900px, 90vw)', height: '85vh', display: 'flex', flexDirection: 'column' }}
                 onClick={e => e.stopPropagation()}>
                <div className="modal-header">
                    <h3 style={{ margin: 0 }}>
                        Preview <span className="subtle" style={{ fontWeight: 400 }}>
                            {title ? `— ${title}` : ''} ({f})
                        </span>
                    </h3>
                    <div style={{ display: 'flex', alignItems: 'center', gap: '0.5rem' }}>
                        {/* Only tracked library files (fileId, not an untracked srcUrl) can be sent. */}
                        {fileId != null && !srcUrl && <SendToRemarkableButton fileId={fileId} title={title} />}
                        <button onClick={onClose} className="btn-ghost" title="Close">&times;</button>
                    </div>
                </div>
                <div style={{ flex: 1, overflow: 'hidden', display: 'flex', minHeight: 0 }}>
                    {displayFormat === 'epub' && <EpubPane url={url} />}
                    {displayFormat === 'pdf'  && <PdfPane url={url} />}
                    {displayFormat === 'txt'  && <TxtPane url={url} />}
                    {['cbz', 'cbr', 'zip', 'rar'].includes(displayFormat) && <CbzPane fileId={fileId} />}
                    {!['epub', 'pdf', 'txt', 'cbz', 'cbr', 'zip', 'rar'].includes(displayFormat) && <UnsupportedPane format={f} />}
                </div>
            </div>
        </div>
    )
}

// Self-contained "Send to reMarkable" control for the preview header. Checks
// pairing status on mount and POSTs to the same endpoint the rest of the app
// uses; the server handles Calibre conversion for non-epub/pdf formats.
function SendToRemarkableButton({ fileId, title }) {
    const [connected, setConnected] = useState(null)
    const [busy, setBusy] = useState(false)
    const [notice, setNotice] = useState(null)
    const [error, setError] = useState(null)

    useEffect(() => {
        let cancelled = false
        fetch('/api/remarkable/status')
            .then(r => r.ok ? r.json() : null)
            .then(s => { if (!cancelled) setConnected(!!s?.connected) })
            .catch(() => { if (!cancelled) setConnected(false) })
        return () => { cancelled = true }
    }, [])

    // Hide entirely until we know there's a paired device.
    if (!connected) return null

    const send = async () => {
        setBusy(true); setError(null); setNotice(null)
        try {
            const r = await fetch(`/api/remarkable/send/${fileId}`, { method: 'POST' })
            const body = await r.json().catch(() => null)
            if (!r.ok) throw new Error(body?.error ?? r.statusText)
            setNotice(`Sent "${body?.title ?? title ?? 'file'}" to reMarkable.`)
        } catch (e) {
            setError(String(e.message ?? e))
        } finally {
            setBusy(false)
        }
    }

    return (
        <span style={{ display: 'flex', alignItems: 'center', gap: '0.5rem' }}>
            {notice && <span className="subtle" style={{ fontSize: '0.8rem', color: 'var(--accent)' }}>{notice}</span>}
            {error && <span className="error" style={{ fontSize: '0.8rem' }}>{error}</span>}
            <button onClick={send} disabled={busy}
                    title="Convert if needed and send this file to your paired reMarkable">
                {busy ? 'Sending…' : 'Send to reMarkable'}
            </button>
        </span>
    )
}

function EpubPane({ url }) {
    const ref = useRef(null)
    const renditionRef = useRef(null)
    const bookRef = useRef(null)
    const [error, setError] = useState(null)
    const [loading, setLoading] = useState(true)

    useEffect(() => {
        let cancelled = false
        const container = ref.current
        if (!container) return

        // Fetch as an ArrayBuffer first instead of giving epub.js the URL.
        // This surfaces HTTP errors (404 / 403 / 415) cleanly via fetch's
        // promise, and avoids epub.js's range-request quirks against our
        // ASP.NET endpoint (which silently render as a blank pane otherwise).
        setLoading(true)
        setError(null)
        fetch(url)
            .then(async r => {
                if (!r.ok) {
                    const body = await r.text().catch(() => '')
                    throw new Error(`${r.status} ${r.statusText}${body ? ' — ' + body : ''}`)
                }
                return r.arrayBuffer()
            })
            .then(async buf => {
                if (cancelled) return
                // Repair HTML named entities (&nbsp; etc.) that would otherwise
                // fail epub.js's strict XHTML/XML parse and blank the page.
                const safeBuf = await sanitizeEpubEntities(buf)
                if (cancelled) return
                const book = ePub(safeBuf)
                bookRef.current = book

                // Wait one frame so the container has its final flex-laid-out
                // size — epub.js measures it on renderTo() and won't recover
                // if it sees 0×0.
                await new Promise(resolve => requestAnimationFrame(resolve))
                if (cancelled) return

                const rendition = book.renderTo(container, {
                    width: '100%',
                    height: '100%',
                    flow: 'paginated',
                    spread: 'none',          // single page; "auto" can collapse on narrow modal
                    allowScriptedContent: false,
                })
                renditionRef.current = rendition

                // book.ready resolves once the OPF spine has loaded — only
                // then is display() guaranteed to find a section.
                await book.ready
                if (cancelled) return
                await rendition.display()
                if (!cancelled) setLoading(false)
            })
            .catch(err => {
                if (!cancelled) {
                    setError(String(err.message || err))
                    setLoading(false)
                }
            })

        return () => {
            cancelled = true
            try { renditionRef.current?.destroy?.() } catch { /* best effort */ }
            try { bookRef.current?.destroy?.() } catch { /* best effort */ }
        }
    }, [url])

    const next = () => renditionRef.current?.next?.()
    const prev = () => renditionRef.current?.prev?.()

    return (
        <div style={{ flex: 1, display: 'flex', flexDirection: 'column', minHeight: 0 }}>
            <div style={{ flex: 1, position: 'relative', minHeight: 0, background: 'var(--card)' }}>
                <div ref={ref} style={{ position: 'absolute', inset: 0 }} />
                {loading && !error && (
                    <p className="subtle" style={{ position: 'absolute', top: '1rem', left: '1rem' }}>
                        Loading EPUB…
                    </p>
                )}
                {error && (
                    <p className="error" style={{ position: 'absolute', top: '1rem', left: '1rem', right: '1rem' }}>
                        EPUB failed to render: {error}
                    </p>
                )}
            </div>
            <div style={{ display: 'flex', gap: '0.5rem', justifyContent: 'center', padding: '0.4rem', borderTop: '1px solid var(--border)' }}>
                <button className="btn-ghost" onClick={prev} disabled={loading || !!error}>← Prev</button>
                <button className="btn-ghost" onClick={next} disabled={loading || !!error}>Next →</button>
            </div>
        </div>
    )
}

function PdfPane({ url }) {
    // Browsers' built-in PDF viewer handles paging, zoom, and search for free.
    return (
        <iframe
            title="PDF preview"
            src={url}
            style={{ flex: 1, border: 0, minHeight: 0, width: '100%', height: '100%' }} />
    )
}

function TxtPane({ url }) {
    const [text, setText] = useState(null)
    const [error, setError] = useState(null)
    useEffect(() => {
        let cancelled = false
        fetch(url)
            .then(r => r.ok ? r.text() : Promise.reject(`${r.status} ${r.statusText}`))
            .then(t => { if (!cancelled) setText(t) })
            .catch(e => { if (!cancelled) setError(String(e.message || e)) })
        return () => { cancelled = true }
    }, [url])

    if (error) return <p className="error" style={{ padding: '1rem' }}>Failed to load: {error}</p>
    if (text === null) return <p className="subtle" style={{ padding: '1rem' }}>Loading…</p>
    return (
        <pre style={{
            flex: 1, overflow: 'auto', margin: 0, padding: '1rem',
            whiteSpace: 'pre-wrap', wordBreak: 'break-word',
            fontFamily: 'Georgia, "Times New Roman", serif',
            fontSize: '0.95rem', lineHeight: 1.55,
            background: 'var(--card)', color: 'var(--text)',
        }}>{text}</pre>
    )
}

function UnsupportedPane({ format }) {
    return (
        <div style={{ padding: '1.5rem', flex: 1 }}>
            <p>In-browser preview isn't available for <code>.{format}</code> files.</p>
            <p className="subtle">
                Supported formats: EPUB, PDF, TXT, CBZ, Comic ZIP, and any Calibre-convertible
                format (MOBI, AZW, AZW3, FB2, LIT, DOCX, ODT).
            </p>
        </div>
    )
}

// Page-by-page viewing needs the tracked-file cbz-pages endpoint, which also serves
// the individual images; an untracked file has no id to ask for. Keyed by file so
// switching file starts from a clean loading state.
function CbzPane({ fileId }) {
    if (!fileId) return <p className="error" style={{ padding: '1.5rem' }}>Failed to load archive: CBZ page-by-page preview is only available for tracked library files. Use the main file preview link to download.</p>
    return <CbzPages key={fileId} fileId={fileId} />
}

function CbzPages({ fileId }) {
    const [pages, setPages] = useState(null)
    const [pageIndex, setPageIndex] = useState(0)
    const [error, setError] = useState(null)
    const [loading, setLoading] = useState(true)

    useEffect(() => {
        fetch(`/api/files/${fileId}/cbz-pages`)
            .then(async r => {
                if (!r.ok) {
                    const body = await r.json().catch(() => ({}))
                    throw new Error(body.error || `${r.status} ${r.statusText}`)
                }
                return r.json()
            })
            .then(data => {
                setPages(data)
                setPageIndex(0)
            })
            .catch(err => {
                setError(err.message)
            })
            .finally(() => {
                setLoading(false)
            })
    }, [fileId])

    const next = () => {
        if (pages && pageIndex < pages.length - 1) {
            setPageIndex(prev => prev + 1)
        }
    }

    const prev = () => {
        if (pageIndex > 0) {
            setPageIndex(prev => prev - 1)
        }
    }

    // Keyboard controls for page sliding (ArrowLeft / ArrowRight)
    useEffect(() => {
        const last = (pages?.length ?? 0) - 1
        const handleKeyDown = (e) => {
            if (e.key === 'ArrowRight') setPageIndex(i => i < last ? i + 1 : i)
            else if (e.key === 'ArrowLeft') setPageIndex(i => i > 0 ? i - 1 : i)
        }
        window.addEventListener('keydown', handleKeyDown)
        return () => window.removeEventListener('keydown', handleKeyDown)
    }, [pages])

    if (error) return <p className="error" style={{ padding: '1.5rem' }}>Failed to load archive: {error}</p>
    if (loading) return <p className="subtle" style={{ padding: '1.5rem' }}>Loading archive contents…</p>
    if (!pages || pages.length === 0) return <p className="subtle" style={{ padding: '1.5rem' }}>No images found in this archive.</p>

    const currentPage = pages[pageIndex]
    const imageUrl = `/api/files/${fileId}/cbz-page/${pageIndex}`

    return (
        <div style={{ flex: 1, display: 'flex', flexDirection: 'column', minHeight: 0 }}>
            <div style={{ flex: 1, display: 'flex', justifyContent: 'center', alignItems: 'center', background: '#111', overflow: 'hidden', position: 'relative' }}>
                <img
                    alt={currentPage.name}
                    src={imageUrl}
                    style={{ maxHeight: '100%', maxWidth: '100%', objectFit: 'contain' }}
                />

                {/* Lazy overlay info */}
                <div style={{ position: 'absolute', bottom: '0.5rem', left: '0.5rem', background: 'rgba(0,0,0,0.6)', color: '#fff', fontSize: '0.75rem', padding: '0.2rem 0.5rem', borderRadius: '4px', maxWidth: '80%', whiteSpace: 'nowrap', overflow: 'hidden', textOverflow: 'ellipsis' }}>
                    {currentPage.name} ({Math.round(currentPage.size / 1024)} KB)
                </div>
            </div>
            <div style={{ display: 'flex', gap: '1rem', alignItems: 'center', justifyContent: 'center', padding: '0.4rem', borderTop: '1px solid var(--border)' }}>
                <button className="btn-ghost" onClick={prev} disabled={pageIndex === 0}>← Prev</button>
                <span style={{ fontSize: '0.9rem' }}>
                    Page {pageIndex + 1} of {pages.length}
                </span>
                <button className="btn-ghost" onClick={next} disabled={pageIndex === pages.length - 1}>Next →</button>
            </div>
        </div>
    )
}
