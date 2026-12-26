# Decisions

## Any host name is accepted (2026-12-23)

`AllowedHosts` stays `*`: the app must be reachable from the whole home network. Rejected: a list of host names.
Look again when the app is reachable from outside the home network.

## The content security policy keeps unsafe-inline and unsafe-eval (2026-12-23)

The owner chose to keep it. Rejected: tightening it now. Look again when Blazor no longer needs them.

## The SIMKL account connection stays (2026-12-23)

It had no effect until the library sync existed (built 2026-12-24, see below). Rejected: removing it now. Look again when the sync idea is decided.

## The SIMKL list is read, never written (2026-12-24)

Cards show the SIMKL status. The list is one value in the app state store and is synced when the calendar is opened.
Rejected: a background timer (SIMKL may suspend clients that poll) and new tables (a rollback would have to drop them).
Look again when someone wants to filter on the status or add titles.

## Data protection keys live in App_Data/keys (2026-12-23)

So pages left open keep working after an update. The keys protect antiforgery tokens and page state and are readable by the app
user alone. Rejected: keeping them inside the container. Look again if the app gets sign-in.

## A changed Sonarr or Radarr address asks to check folder and profile (2026-12-24)

The same profile number can mean another profile on another server, so Settings keeps the choice and shows a notice.
Rejected: clearing the choice. Look again if the servers offer stable profile names to match on.

## The day strip follows the chosen day (2026-12-24)

- Decided: on a narrow screen the chosen day tab scrolls to the start of the strip when it is out of sight.
- Why: today or a weekend day could be invisible. Rejected: smaller tabs for seven on a phone (unreadable).
- Look again: when the day tabs or the phone layout change.

## The home-screen app uses its own icon and opens without browser bars (2026-12-24)
Decided: touch icon from the favicon drawing, web app manifest with standalone display, default iOS status bar (content stays below it).
Why: a saved page had a screenshot as icon. Rejected: a full-screen status bar and a service worker (more layout work, no offline use for a server app).
Look again: when a saved app behaves differently from Safari on a real iPhone.

## Cards read the Sonarr and Radarr library as a whole (2026-12-25)

Decided: one library request per server, kept in memory for five minutes; the page never waits for it.
Why: one request per card would be slow. Rejected: storing the list in the database. So a removed title can show as present until a load after those five minutes, or `Refresh sources`. A title added from the open page stays marked there until the page is opened again.
Look again: when a library is so large that the read is slow on the server.

## Today's day tab says Today (2026-12-25)

Decided: the weekday on today's tab reads "Today", also when another day is chosen; the date stays.
Why: nothing showed which day is today after choosing another. Rejected: a dot or a colour (unexplained, more styling).
Look again: when the day tabs change.

## The phone calendar feed reads saved weeks only (2026-12-26)

Decided: `/calendar.ics` lists the saved weeks with the default filters and never calls a provider; it answers 503 while the current week is not saved.
Why: a phone asks unattended, and an empty answer would remove its events. Rejected: loading on request (slow, unbounded provider work) and per-person feeds (not asked).
Look again: when the warm-up stops covering the coming weeks.

## One household list of hidden titles (2026-12-26)

Decided: `Hide` removes a movie or a whole series for everyone, kept in app state and listed under `More`.
Why: the household sees the same unwanted premieres. Rejected: a list per device or browser (hides again on each device) and syncing to SIMKL (not asked).
Look again: when someone wants their own list.
