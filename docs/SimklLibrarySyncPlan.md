# Plan: mark titles that are on the SIMKL list (F1)

Goal: with a connected SIMKL account, a calendar card says that the title is on the user's SIMKL list, with its status
(Plan to watch, Watching, Completed, On hold, Dropped). Read only: nothing is written to SIMKL.
Not included: removing the connection, filtering on the status, adding to SIMKL.

## Facts from the SIMKL API docs (api.simkl.org, read 2026-12-24)

- `GET /sync/activities`: `all` changes on every list change; each of `tv_shows`, `anime`, `movies` has `removed_from_list`.
- `GET /sync/all-items/{shows|movies|anime}?extended=ids_only`: `{ "shows": [ { "status", "show": { "ids": { "simkl", "imdb", "tmdb" } } } ] }`;
  movies use `movie`, anime use `show` plus `anime_type`. `tmdb` and `imdb` can be strings. An empty answer is `{}`.
- `GET /sync/all-items/?date_from=<saved all>&extended=ids_only`: only changed entries, never removals.
- `GET /sync/all-items?extended=simkl_ids_only`: every current id, used to drop removed entries.
- SIMKL may suspend a client that polls full lists on a timer.

Nobody has run this against a real account: the parser must accept missing and unexpected fields.

## Design

- `SimklClient.SyncLibraryAsync` (no caller today) gets the stored entries and returns the new ones. Activities with GET.
  First sync: the three full pulls. Later: nothing when `all` is unchanged; otherwise the delta, merged by SIMKL id;
  when a `removed_from_list` value changed, also the id list, dropping missing ids. Any failed pull keeps the old data.
  The minimum check age (30 minutes) stays. The requests carry `app-name` and `app-version` like the calendar ones.
- Storage: one JSON value in the existing app state store (`simkl:library:v1`): owner fingerprint (SHA-256 of client id
  and token), the `activities` snapshot, entries (simkl id, TMDb id, IMDb id, kind movie or series, status). No schema
  change, so a rollback stays possible. Another account (other fingerprint) starts from nothing. A disconnected or
  disabled source shows no marks.
- `SimklLibraryService` (singleton): `ReadAsync` gives the stored marks without a request; `RefreshAsync` syncs, one at a
  time, and says whether the marks changed.
- Calendar page: reads the marks before showing cards, then refreshes in the background after the first render and
  renders again only when they changed. No new timer or background service: no visit, no traffic.
- Matching: same kind and TMDb id; else same kind and IMDb id. `anime_type` movie counts as a movie, other anime as series.
- Card: a small text badge "SIMKL: Plan to watch" in the title row, included in the card fingerprint so it re-renders.
- Errors are logged and never block or break the calendar.

## Decisions from the plan review

- Account calls use their own provider key `simkl-account`, so a refused token cannot open the circuit of the public feeds.
- Marks are passed to CalendarWeek, CalendarDay and PremiereCard as an immutable parameter and compared in each
  ShouldRender. The status is never put on PremiereItem (no cache or export).
- A pull with content but no usable entry is a failed pull. Only `{}`, `null` and `[]` mean empty.
- All sync decisions come from the one stored JSON value, including the last check time per owner. The old
  SimklSyncState table is no longer used (left in the database).
- A failing sync waits longer each time (30 minutes, doubling, at most a day).
- The page starts the refresh from LoadAsync; the shared refresh is not cancelled by a closing page and returns the
  current marks, which each page compares with its own. Parsed marks stay in memory.
- Several entries for one title: Watching wins, then On hold, Plan to watch, Completed, Dropped. TMDb id only above 0.
  Delta merge key is list and SIMKL id.
- The one SIMKL switch stays; its label and the texts that say there is no library sync are changed.

## Tests

Client: first sync, unchanged, delta merge, removal, failed pull keeps data, account change. Matching by TMDb and IMDb id
and by kind. Component: a marked card shows the badge, an unmarked one does not.
