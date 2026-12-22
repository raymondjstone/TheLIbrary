import { useEffect } from 'react'

// Run an effect once, when the component mounts: the app's "fetch on mount" pattern.
// The effect may return a cleanup function, exactly as with useEffect.
//
// Fetching on mount is synchronising with an external system (the API), so the brief
// setState a loader does before its first await (e.g. clearing the old error) is fine
// here. Keeping the pattern in one place lets react-hooks/set-state-in-effect and
// exhaustive-deps stay errors everywhere else. If the effect depends on a prop or
// state that can change, use useEffect with real dependencies instead.
export function useMountEffect(effect) {
    // eslint-disable-next-line react-hooks/exhaustive-deps -- mount-only by design
    useEffect(effect, [])
}
