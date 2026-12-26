---
description: F2 - hide a title you are not interested in, and bring it back
status: built
---

# F2. Hide a title

The user can hide a movie or series from the calendar and show it again.
Not included: syncing with SIMKL or other services, per-person lists.

How it works
- One household list in the database, key `Calendar.HiddenTitles`: title id and name.
- A series is hidden as a whole, so later episodes stay hidden too.
- Each card has a `Hide` button. `More` lists the hidden titles, each with `Show again`.
- Hidden titles are left out of the week, the exports and the phone calendar.
- The settings backup holds the list. Importing never drops a title hidden here.

Check: a hidden title stays hidden after a reload and comes back with `Show again`.

Steps
- [x] Service with its tests
- [x] Page, card and palette
- [x] Phone calendar and backup
- [x] Screenshots on desktop and phone size
