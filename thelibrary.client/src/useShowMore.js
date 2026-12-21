import { useState } from 'react'

// Render-cap for long lists: show the first `step` rows, then more on request.
// Rendering tens of thousands of table rows at once (series completion, foreign
// titles) made the page slow to open and every keystroke in its filter box
// re-render all of them. The cap resets to `step` only when `resetKey` changes
// (a filter/search), not when the rows themselves update, so acting on a row
// doesn't collapse a list the user expanded.
export function useShowMore(step = 200, resetKey = '') {
    const [state, setState] = useState({ key: resetKey, limit: step })
    let limit = state.limit
    if (state.key !== resetKey) {
        limit = step
        setState({ key: resetKey, limit: step }) // adjust-during-render, no effect needed
    }
    return {
        limit,
        showMore: () => setState(s => ({ ...s, limit: s.limit + step })),
        showAll: () => setState(s => ({ ...s, limit: Infinity })),
    }
}
