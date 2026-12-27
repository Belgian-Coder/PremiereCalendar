# Slow movie-week load and persistent diagnostics

The [retrieval improvements and automatic timings](RetrievalImprovements.md) describe the newer batching and logging behavior. The installed v1.2.9 [provider retrieval profile](ProviderRetrievalProfile.md) measures the remaining service costs for a real forced movie refresh, separately from cache reads and controlled phase benchmarks.

The subsequent [movie-week speed investigation](MovieWeekSpeedValidation.md) separates the remaining cold-provider cost from measured restart-cache improvements, with captured-response replay, preserved full results and fine-grained cache I/O evidence.

## Observed incident

Read-only investigation of the installed 1.2.3 container on 27 October 2026 confirmed the reported route: movies, 31 August–6 September 2026, selected day 2 September, English/Dutch, minimum runtime 45 minutes. The screenshot showed 141 titles and “not cached yet”.

Saved foreground jobs for this week repeatedly finished with `HasSourceErrors=true` and failed source `Simkl`. Two recent runs took approximately 45 and 70 seconds; queue waits were about 2 milliseconds. In the most recent run, Simkl's complete discovery/mapping source reached its 45-second deadline, while nonempty TMDb day sources took approximately 3–6 seconds. Simkl retained 31 source rows before failure. Existing records do not separate Simkl feed HTTP time from candidate mapping/enrichment time, so a network-only explanation is not established.

The source failure prevented complete week-cache publication. The two saved files for this historical week both contained series, with no matching movie-week envelope. Cards streamed before the source deadline, so visible results did not imply a committed complete cache. This explains both the badge and repeated work on later visits.

The inspected 1.2.3 instance's normal application NDJSON sink was inactive: the newest file ends with the previous instance's shutdown, and the current .NET process has no NDJSON descriptor. Docker's separate rotating stdout logs retain a smaller diagnostic window. The configured directory, permissions and disk capacity were checked. The underlying exception was subsequently reproduced in an isolated hardened container, as described below.

## Corrections

- A failed source can retain nonempty results as an explicitly partial week cache. Partial rows are provisional, never a fresh complete hit; refresh work still runs. Existing complete envelopes are preserved, including concurrent publications. Later successful refreshes can replace partial caches normally.
- Movie-only Simkl discovery requests movie feeds rather than TV feeds. All existing current and monthly archive coverage remains; at most two feed requests run concurrently. Successful feed batches can stream before a required-feed error is reported explicitly. Navigation/source cancellation cancels and observes pending work.
- Independent successful feed batches reach mapping before waiting for later feeds, including batches below the normal 100-candidate threshold. Ready movie feeds no longer wait for an earlier TV feed, while current-before-archive precedence stays deterministic within each media type. A real one-second source-deadline regression retains 31 successful rows. Typed circuit/cooldown deadlines survive feed errors and multiple failures, and invalid JSON cannot hide later successful feeds or caller cancellation.
- Cache metadata can update after provisional cards arrive, without delaying those cards or allowing an obsolete route to overwrite the badge.

The operational file-sink failure was reproduced independently in the hardened container: .NET 11 named-mutex initialization tried to create `/home/app/.dotnet` on the read-only root filesystem. The unchanged shared Serilog sink persisted zero of three probe events there, and all three with writable temporary HOME. The runtime image now sets `HOME=/tmp`, preserving read-only root and shared logging. The full application with that override persisted normal operational logs and reported zero logging failures, while the independent performance writer stayed healthy. Application data remains on its persistent mount.

## What is saved

Dedicated performance NDJSON is default-on and works without OTLP or sampled tracing. The configurable default is 25 MiB per file and 64 retained files, approximately 1.56 GiB maximum. Capture never waits for filesystem I/O: a background writer consumes a bounded queue of 4,096 records, at most 32 MiB of payload. Queue overflow is counted and later persisted as a loss marker. Buffer flushes run every two seconds and at shutdown; abrupt termination can lose queued/buffered records. Flush and shutdown waits are bounded to five seconds by default. Each process has an instance ID, UTC timestamps, monotonic elapsed times and event sequence numbers. Overlapping app instances need separate diagnostic directories.

Events include:

- page settings/preconditions, first result, foreground/background handoff, cancellation, failure, cache metadata, and render request/commit;
- service load/pipeline start, first result, progress, outcome, cache key/decision/publication and source progress/outcomes;
- queue/claim wait, execution, checkpoint/persistence, accepted durable state changes, lease renewal/loss and owned cache publication;
- individual provider attempts, capacity/cooldown waits, headers, body consumption or disposal, retries and final outcomes;
- per-item enrichment and movie detail/rating/Rotten Tomatoes/artwork stages; Simkl feed categories and outcomes.

Load IDs link page and service events. Attachment events link demanders to durable job IDs; source keys, operation IDs and request IDs join provider and enrichment records. Numeric public TMDb IDs can identify slow enrichment work. No titles, full URLs, query strings, credentials, response bodies or raw exception messages are written to this store. These detailed identifiers do not become metric labels.

`/health/version` exposes performance writer health, written/dropped events, failures, queue state, writer stalls, bounded flush/shutdown timeouts and last success/failure times. Health reads also avoid filesystem waits. A startup diagnostic verifies that the independent writer attempts actual persistence. Operational logging failures expose only a counter, UTC time and fixed reason code through Serilog self-diagnostics; raw sink messages are discarded.

Render completion means **server render commit**, not a browser paint or image-load measurement. HTTP body duration includes consumer delay between headers and consumption/disposal. Stage durations overlap; their sums are not calendar wall-clock time. Existing benchmark allocations remain separate from these saved production timings.

## Investigating a later load

On the installed container the default directory is `/app/App_Data/logs/performance`, backed by NAS app data. From the Windows host, read it through the NAS share (the full script path works from any folder; legacy `D:\Projects\PremiereCalendar\eng\Read-CalendarPerformance.ps1` remains side-by-side):

```powershell
python -B D:\Projects\PremiereCalendar\eng\read_calendar_performance.py --log-directory '<performance directory>' --week-start '2026-08-31' --summary
python -B D:\Projects\PremiereCalendar\eng\read_calendar_performance.py --log-directory '<performance directory>' --load-id '<load GUID>'
```

The reader follows load-to-job links and shares active files safely with the writer/retention process. It keeps at most 100,000 matching events by default; `--maximum-events` can increase this to 500,000. Truncation emits a warning. Summary percentiles describe retained matching events, not all production traffic or a complete retention period.

Local Debug capture of 10,000 detailed events took approximately 293–339 ms, followed by 8–17 ms for durable drain/flush; producer allocations were approximately 1,957 bytes per event, with roughly 5.3 MiB saved including warmup. A default-capacity burst persisted all 10,000 with no drops. Controlled blocked-writer tests verify bounded overflow, health responsiveness and persisted loss markers. A permanently hung OS write may retain its background handle until the call returns or the process exits; capture and health remain responsive. Installed NAS overhead and retention duration depend on traffic and storage. Fine-grained history begins after installation and cannot reconstruct missing details from earlier loads.


## Validation of the combined candidate (2026-10-27)

The reviewed source passed 888 Windows tests (486 unit, 224 integration, 172 component, six browser) in one run. Linux passed 881 tests (485 unit, 224 integration, 172 component), with the Windows-only file-sharing lock test explicitly skipped. PostgreSQL coverage used an actual isolated PostgreSQL 18 container; it did not silently skip. Browser cases retained the existing day-switch, card-window, DOM, overflow and error budgets.

A hardened Linux candidate with baked-in `HOME=/tmp` passed PostgreSQL schema/readiness, root HTML and Blazor asset checks as UID 1654 with a read-only root, dropped capabilities and no-new-privileges. Both normal and performance NDJSON files actually received records; health reported zero operational logging failures, zero dropped performance events and no writer failures. The local NuGet audit passed with vulnerability warnings promoted to errors. Trivy found zero fixable HIGH/CRITICAL vulnerabilities; a CycloneDX SBOM was generated locally. No GitHub workflow was used.

Raw evidence is retained in `D:\Projects\PremiereCalendar.Build.DiagnosticsValidation`: `acceptance-reviewed-windows.log`, `acceptance-reviewed-linux.log`, `container-final-smoke.log`, `nuget-final-audit.log`, `trivy-final.json`, `sbom-final.cdx.json`, and the review reports. Tests and synthetic timings establish the candidate's behavior, not production first-card or completion percentiles. Live installation and traffic evidence must be recorded separately.

Remaining All-view limit: two slow TV requests can still occupy both fetch slots before an archive movie request starts. Already completed movie feeds stream independently, and movie-only loads never request TV feeds. Adaptive scheduling fairness is deferred; a fixed one-slot-per-media cap could waste capacity after one media type finishes.

## Installed traffic evidence and timeout isolation

Version 1.2.4 from source `3f834cb` was installed locally on 27 October without GitHub Actions. GHCR rejected the current token's package-write scope, so the verified Docker archive was loaded directly and the NAS Compose source pinned the immutable image configuration SHA-256 with `pull_policy: never`. PostgreSQL and backup container identities remained unchanged. Runtime health and actual operational/performance NDJSON writes passed with zero drops/failures. NAS performance retention is 100 files of 25 MiB (about 2.44 GiB); the application default remains 14 files.

The reported live movie week exposed another bottleneck. A cold attached page completed partial after approximately 65 seconds with 87 rows. Three Rotten Tomatoes requests reached their 20-second timeout; one spent approximately 19.8 seconds acquiring provider capacity. Those optional score timeout exceptions escaped the enrichment boundary and aborted Simkl/TMDb discovery sources. A later cached reload returned 87 rows in **20.7 ms of server page-load time**, then a refresh recovered all 141 screenshot titles; the badge showed `141 items · partial`. This is a single observed run, not browser paint time, a cold-load improvement or a production percentile.

The follow-up correction isolates Rotten Tomatoes request cancellation only when the source/caller token remains active. Valid cards survive optional score timeout, existing scores remain, transient timeouts are not negative-cached, and real source/navigation cancellation still propagates. Fine-grained diagnostics additionally distinguish the first notification from `calendar.page.first_nonempty_result`; empty progress cannot count as the first usable row batch. Both timings precede browser paint. Cold remote enrichment can still take substantial time; this correction does not increase provider concurrency or skip provider coverage.

## Final 1.2.5 delivery evidence

Source `e3847e693414bc670b0478ee2e545120bad7d490` is committed/pushed to main and installed on the NAS as v1.2.5. Image configuration identity is `sha256:4d10459ee9d00540d0b5a757cf4188345f5f02b279e5b050f07ab748e36fdaba`. This is an archive-loaded NAS image pin with `pull_policy: never`, not a pullable GHCR manifest digest. Registry publication remained blocked by token scope; no CI workaround was used. The canonical NAS service runbook records the verified archive, backup, app-only deployment and rollback. PostgreSQL and backup containers stayed unchanged.

Final Windows validation passed **895 tests across the final runs**: 492 unit, 224 integration, 173 component, six browser. The concurrent browser run exceeded the existing 3-second rolling-window budget by 46/120 ms; both cases and the complete six-case browser suite passed when rerun in isolation, without code/assertion/budget changes. The initial failures remain in `acceptance-timeout-windows.log`, and the passing rerun is `browser-timeout-isolated.log`. Linux passed **888 tests**, with one expected Windows-only file-lock skip. Actual isolated PostgreSQL coverage ran. Final local image scan found zero fixable HIGH/CRITICAL findings; SBOM and hardened runtime/file-write smoke passed. Fresh read-only Astra high and Claude CLI Opus 5.5 high sessions accepted the final timeout/diagnostic patch; their nonblocking observations are retained with the review disposition.

Live Chrome on v1.2.5 showed the original 141 titles, Wednesday's 18 cards, a clear `141 items · partial` badge, 681 DOM nodes and no overflow. Transient Blazor negotiation 502s occurred during the app-only replacement and recovered; the subsequent loaded page rendered normally. First-nonempty cached batches took **80.2 ms** and **7.0 ms** in two server observations. One shared refresh still ended partial after about 45 seconds; its sole failed discovery source was Simkl, retaining 26 rows. TMDb source timeouts caused by the optional RT cancellation no longer appeared in that observed refresh. This is one traffic sample, not a controlled cold-load before/after comparison.

The live performance writer persisted more than 160,000 events without drops or writer/logging failures before the final app replacement, and the new process immediately resumed persistent writes with healthy counters. Detailed history begins with the new versions and cannot recreate missing older timings. Stage `success` means the helper returned normally, possibly via fallback: correlate the same operation's `enrichment.optional.timeout` event to identify skipped RT work. Its `dependency_timeout` reason classifies dependency cancellation while the incoming source token is active; it does not prove a network-only timeout.

## Repeated partial-week correction

A later live refresh confirmed that Simkl's 1,020 requested-week candidates downloaded in under a second, while candidate resolution/enrichment hit the same 45-second total source deadline on every attempt. The source kept making progress, but its timer was started once for the whole enumeration. Failed sources correctly remained outside successful checkpoints, so a new refresh could repeat this cycle indefinitely.

Streaming source timeouts now measure inactivity between real progress batches. Distinct accumulated rows or increasing completed-work counters renew the existing budget; empty/repeated batches do not. Consumer time spent rendering or persisting a real batch does not consume the next provider budget. Individual provider HTTP deadlines and caller/shutdown cancellation remain unchanged. Metadata discovery no longer counts unfinished enrichment as completed work. Mapping emits bounded progress even when candidates are rejected, and work counters remain cumulative across external feeds.

For external movies, known language/runtime mismatches are rejected after authoritative details and before optional ratings/artwork work. Unknown metadata remains on the existing path; final filter rules, provider coverage, page limits and concurrency remain unchanged. Detailed `source.deadline.renewed` and `enrichment.skipped` events make both decisions inspectable. A finite progressing source can run longer than the inactivity interval and must still complete successfully before a complete week cache is published.

## 1.2.6: complete-cache live acceptance (2026-10-27)

Committed/pushed source `f547da9e0bec049f44232f5b72538fce43d892c9` was installed as v1.2.6 through the local archive path, with both GitHub workflows still disabled. NAS image configuration identity is `sha256:aca9cb47da34a59bfd8e8f6f8050e8b76d492d7e89fd1c3abd113b7faad43a8d`. The app-only replacement preserved PostgreSQL and backup identities, schema 3, existing app data and rollback images. Hardened runtime, actual log persistence, zero-fixable-HIGH/CRITICAL scan and CycloneDX SBOM checks passed.

Windows validation passed **912 tests across final runs** (509 unit, 224 integration, 173 component, six isolated browser). Linux passed **905**, with one expected Windows-only file-lock skip. Actual isolated PostgreSQL coverage ran. Final focused checks also prove duplicate metadata does not renew a stalled source and direct runtime limits above 360 remain unchanged. Astra high and fresh read-only Claude CLI `--model claude-opus-5-5 --effort high` accepted the final runtime and review corrections; their reports are retained beside validation evidence.

Live job `5c5974f3ae504e7eac205c7d04335d6f` processed all **1,020 candidates** and Simkl succeeded after **77.35 seconds**. Other discovery sources also succeeded. The owned cache publication saved **150 items as complete** in 25.16 ms, followed by accepted durable completion. Chrome showed `150 items · complete` and retained that state after reload. The final page had 19 Wednesday cards, 707 DOM nodes and no overflow. The observed cached reload returned 150 rows in **6.44 ms server time**, completed page handling in 12.49 ms, and emitted **zero correlated provider HTTP requests and zero durable-job attachments**. Other background work is excluded from those per-load counts. These are individual warm-cache observations, not browser-paint timings or production percentiles.

Raw records: `live-progress-1.2.6-final.ndjson`, `live-complete-reload-1.2.6.ndjson`, `progress-final-unit-windows.log`, `progress-final-unit-linux.log`, `acceptance-progress-windows.log`, `acceptance-progress-linux.log`, `browser-progress-isolated.log`, `release-1.2.6-final-smoke.log`, final scan/SBOM and review JSON, under `D:\Projects\PremiereCalendar.Build.DiagnosticsValidation`. The canonical NAS runbook records the accepted archive checksum, verified pre-upgrade backup and exact rollback source. This reproducer now reaches a complete cache; genuine stalled/failed sources still remain partial rather than being mislabeled complete.

## Navigation state and occupied foreground workers (2026-11-02)

Installed v1.2.7 diagnostics for the reported 19–25 October movie week showed a cache miss and a 196.48-second page load. The job waited 90.98 seconds for a worker, then discovery/enrichment took 105.49 seconds. It published 134 items as a complete cache; PostgreSQL, diagnostic persistence and operational logging were healthy. These are one observed server load, not browser-paint timings or a production percentile.

The first provider notification contained zero items while the page retained three items from the previous view. At completion, the service had 134 items but the page still displayed a count of 137. Previous cache freshness also survived navigation until the new load read metadata. The page now resets cards, counts, progress and freshness when its route mode, week or discovery criteria change, and fences the old stream before awaiting navigation work. Refreshing the same view still preserves its existing cards and order.

Running foreground jobs previously retained a worker after their final page subscriber detached; only queued jobs lost foreground priority. The scheduler now checkpoints and requeues abandoned foreground execution through its existing preemption path, so the current view can claim a worker while the old work remains resumable at background priority. Other subscribers retain their job, and a job starting before its first subscription is not treated as abandoned. Provider request limits, source coverage and persistent data are unchanged.

Local Docker validation passed 517 unit, 174 component and 258 integration tests across the final runs (949 passes), with one existing Windows-only file-lock test skipped on Linux. The integration run used the isolated PostgreSQL database. An initial unit run failed its repository-path lookup because the container put build output outside the checkout; mounting the checkout at the expected sibling path fixed the test environment without changing that assertion. Targeted scheduler tests separately passed 54 cases and the same expected platform skip. The independent review identified a mode-only route transition edge case, which was corrected and covered before the final component run. Browser tests were not run.

Installed as v1.2.8/source `2cf9da401bbb77cf11d66b157478f101bdcac17c` on November 2. Local scan/SBOM and hardened runtime checks passed. Portainer revision 7 replaced only the app; PostgreSQL and backup IDs/start times were preserved. Installed browser acceptance shows 134 complete movie items with matching daily counts, and Movies to Series to Back clears inherited cards and freshness while loading. The existing cache completed before these corrections; this does not measure a new cold refresh. See [release 1.2.8](releases/1.2.8.md) and the canonical NAS runbook for backup/rollback and acceptance boundaries.
