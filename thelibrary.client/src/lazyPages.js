// Route pages, code-split: each page's JS is fetched the first time it is
// opened instead of all of them shipping in the initial bundle. Layout wraps
// the route outlet in <Suspense>. Home stays eager (it is the landing page).
import { lazy as reactLazy } from 'react'

// After a deploy, a tab opened on the previous build asks for chunk hashes that
// no longer exist; reload once to pick up the new index.html instead of
// showing a broken page. The session flag stops a reload loop if the chunk
// is genuinely unavailable.
const RELOAD_FLAG = 'thelibrary.chunkReload'
function lazy(load) {
    return reactLazy(() => load().then(
        m => { sessionStorage.removeItem(RELOAD_FLAG); return m },
        err => {
            if (!sessionStorage.getItem(RELOAD_FLAG)) {
                sessionStorage.setItem(RELOAD_FLAG, '1')
                window.location.reload()
                return new Promise(() => {})
            }
            throw err
        }))
}

export const Authors = lazy(() => import('./pages/Authors.jsx'))
export const AuthorDetailRoute = lazy(() => import('./pages/AuthorDetail.jsx').then(m => ({ default: m.AuthorDetailRoute })))
export const RecentReleases = lazy(() => import('./pages/RecentReleases.jsx'))
export const AllRecentReleases = lazy(() => import('./pages/AllRecentReleases.jsx'))
export const MissingWorks = lazy(() => import('./pages/MissingWorks.jsx'))
export const StarredAuthors = lazy(() => import('./pages/StarredAuthors.jsx'))
export const Recommendations = lazy(() => import('./pages/Recommendations.jsx'))
export const Sync = lazy(() => import('./pages/Sync.jsx'))
export const Schedules = lazy(() => import('./pages/Schedules.jsx'))
export const Settings = lazy(() => import('./pages/Settings.jsx'))
export const Untracked = lazy(() => import('./pages/Untracked.jsx'))
export const Stats = lazy(() => import('./pages/Stats.jsx'))
export const Duplicates = lazy(() => import('./pages/Duplicates.jsx'))
export const Series = lazy(() => import('./pages/Series.jsx'))
export const SeriesCompletion = lazy(() => import('./pages/SeriesCompletion.jsx'))
export const Collections = lazy(() => import('./pages/Collections.jsx'))
export const Genre = lazy(() => import('./pages/Genre.jsx'))
export const Search = lazy(() => import('./pages/Search.jsx'))
export const TitleSearch = lazy(() => import('./pages/TitleSearch.jsx'))
export const Health = lazy(() => import('./pages/Health.jsx'))
export const Wanted = lazy(() => import('./pages/Wanted.jsx'))
export const PhysicalUnmatched = lazy(() => import('./pages/PhysicalUnmatched.jsx'))
export const PhysicalOnly = lazy(() => import('./pages/PhysicalOnly.jsx'))
export const UpNext = lazy(() => import('./pages/UpNext.jsx'))
export const Activity = lazy(() => import('./pages/Activity.jsx'))
export const ManualBooks = lazy(() => import('./pages/ManualBooks.jsx'))
export const ForeignTitles = lazy(() => import('./pages/ForeignTitles.jsx'))
export const UnknownFiles = lazy(() => import('./pages/UnknownFiles.jsx'))
export const ArchivedFiles = lazy(() => import('./pages/ArchivedFiles.jsx'))
export const Damaged = lazy(() => import('./pages/Damaged.jsx'))
export const IdentifiedBooks = lazy(() => import('./pages/IdentifiedBooks.jsx'))
export const StalledAuthors = lazy(() => import('./pages/StalledAuthors.jsx'))
