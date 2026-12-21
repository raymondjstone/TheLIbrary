import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { BrowserRouter, Routes, Route } from 'react-router-dom'
import './index.css'
import Layout from './Layout.jsx'
import Home from './pages/Home.jsx'
import {
    Authors, AuthorDetailRoute, RecentReleases, AllRecentReleases, MissingWorks, StarredAuthors,
    Recommendations, Sync, Schedules, Settings, Untracked, Stats,
    Duplicates, Series, SeriesCompletion, Collections, Genre, Search,
    TitleSearch, Health, Wanted, PhysicalUnmatched, PhysicalOnly, UpNext,
    Activity, ManualBooks, ForeignTitles, UnknownFiles, ArchivedFiles, Damaged,
    IdentifiedBooks, StalledAuthors,
} from './lazyPages.js'

createRoot(document.getElementById('root')).render(
    <StrictMode>
        <BrowserRouter>
            <Routes>
                <Route path="/" element={<Layout />}>
                    <Route index element={<Home />} />
                    <Route path="authors" element={<Authors />} />
                    <Route path="authors/:id" element={<AuthorDetailRoute />} />
                    <Route path="recent-releases" element={<RecentReleases />} />
                    <Route path="all-releases" element={<AllRecentReleases />} />
                    <Route path="missing" element={<MissingWorks />} />
                    <Route path="starred" element={<StarredAuthors />} />
                    <Route path="recommendations" element={<Recommendations />} />
                    <Route path="stats" element={<Stats />} />
                    <Route path="duplicates" element={<Duplicates />} />
                    <Route path="series" element={<Series />} />
                    <Route path="series-completion" element={<SeriesCompletion />} />
                    <Route path="collections" element={<Collections />} />
                    <Route path="genre/:genre" element={<Genre />} />
                    <Route path="search" element={<Search />} />
                    <Route path="find" element={<TitleSearch />} />
                    <Route path="health" element={<Health />} />
                    <Route path="sync" element={<Sync />} />
                    <Route path="schedules" element={<Schedules />} />
                    <Route path="settings" element={<Settings />} />
                    <Route path="untracked" element={<Untracked />} />
                    <Route path="wanted" element={<Wanted />} />
                    <Route path="physical-unmatched" element={<PhysicalUnmatched />} />
                    <Route path="physical-only" element={<PhysicalOnly />} />
                    <Route path="up-next" element={<UpNext />} />
                    <Route path="activity" element={<Activity />} />
                    <Route path="manual-books" element={<ManualBooks />} />
                    <Route path="foreign" element={<ForeignTitles />} />
                    <Route path="unknown-files" element={<UnknownFiles />} />
                    <Route path="archived" element={<ArchivedFiles />} />
                    <Route path="damaged" element={<Damaged />} />
                    <Route path="identified" element={<IdentifiedBooks />} />
                    <Route path="stalled-authors" element={<StalledAuthors />} />
                </Route>
            </Routes>
        </BrowserRouter>
    </StrictMode>
)
