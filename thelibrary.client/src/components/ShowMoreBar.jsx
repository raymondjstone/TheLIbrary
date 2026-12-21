// Footer for a list capped by useShowMore: how many are shown, plus buttons to
// reveal the next batch or everything. Renders nothing when all rows are shown.
export default function ShowMoreBar({ shown, total, step, onMore, onAll }) {
    if (shown >= total) return null
    return (
        <div className="toolbar" style={{ justifyContent: 'center', marginTop: '0.75rem' }}>
            <span className="subtle">Showing {shown} of {total}</span>
            <button className="btn-ghost" onClick={onMore}>Show {Math.min(step, total - shown)} more</button>
            <button className="btn-ghost" onClick={onAll}>Show all</button>
        </div>
    )
}
