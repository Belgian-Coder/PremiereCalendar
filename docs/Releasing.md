# Releasing

A release is built, tested, scanned and packaged **locally**, then uploaded from the local builder. GitHub Actions run only on local self-hosted `build-dispatch` runners through the shared `.github/workflows/build.yml`, never on GitHub-hosted runners (see "Builds on other machines and releases" in `AGENTS.md`). The former CI and Container entrypoints are removed. GitHub may host source and uploaded artifacts only. The supported release builder is Windows x64 with its local WSL Linux/amd64 engine; Mac ARM remains a static-check lane. Production is the Docker stack on the NAS (Portainer stack 20, endpoint 2: the app, PostgreSQL and a backup service) and a release changes exactly one thing there: the app image digest. PostgreSQL, application data and backups are preserved.

The scripts live in `D:\Projects\PremiereCalendar\eng\release`. The migrated Python 3.12+ scripts are the primary side-by-side entry points (run with `python -B <script> --help`), while the legacy PowerShell 7 scripts (`Get-Help <script> -Full`) remain side-by-side during transition and replace the former helper folders that sat outside the repository. Note that `eng/release-targets.json` still invokes `eng/release/Invoke-Candidate.ps1`. This page is the runbook for the whole release.

## Local replacements for removed workflows

The retired workflow files remain in Git history. Their useful work belongs to
the canonical local scripts below; the shared `build.yml` on local self-hosted
runners is the only workflow. Former host SDK setup, hosted Chromium setup and automatic registry
login are obsolete and are not copied into the local path.

| Former job recipe | Canonical local replacement and retained evidence |
| --- | --- |
| Restore, build and all service tests, including PostgreSQL migration/persistence | `eng/test_with_postgres.py` or release `invoke_release_tests.py` (legacy `.ps1` side-by-side); pinned Linux SDK, isolated PostgreSQL, source fingerprints, TRX/CTRF/logs |
| Browser, performance and accessibility tests | All Browser cases with the prepared Linux/amd64 image and glibc profile in [Testing](Testing.md#local-only-execution); preserve failure traces and screenshots locally |
| Version/source/build metadata, exact-image build and export | `build_image.py` (legacy `Build-Image.ps1`); verified committed source archive, immutable image ID, labels and Docker archive SHA-256 |
| NuGet/image security and CycloneDX SBOM | `invoke_nuget_audit.py` and `invoke_scans.py` (legacy `.ps1` side-by-side); raw findings, policy summary, Syft SBOM and archive audit; normal vulnerability policy is unchanged |
| UI asset, non-root and readiness checks | `invoke_smoke.py` and `test_backup_compatibility.py` (legacy `.ps1` side-by-side); the exact image, hardened runtime and same fresh restored backup |
| Evidence retention and artifact upload | Local bundle/private evidence boundaries; `load_image.py` (legacy `Load-Image.ps1`) uploads the accepted local archive with all gates and explicit `--allow-mutation`; `close_release.py` (legacy `Close-Release.ps1`) retains the release record |

The exact local commands are the numbered steps below. Source-only checks and
full service/browser commands are in [Testing](Testing.md#local-only-execution).
The candidate adapter still does not publish or upload: feature candidates are
not production artifacts. The removed registry login/push recipe does not
authorize a new destination, token, login or upload; optional registry publication
must originate on the local builder after the same gates and a separately
approved destination. Committing or pushing source implies no publication or
deployment.

## The eleven steps

Normal flow: run step 0 and step 1, then steps 2-7 in one command with
`eng\release\invoke_local_gates.py` (legacy `Invoke-LocalGates.ps1` remains side-by-side; see "Local gates in one command": safe
concurrency, bound resume and per-step timings in the bundle), then steps 8-11. The
individual step commands below remain the reference and the manual fallback.

| # | Step | Script(s) (Python primary; legacy `.ps1` side-by-side) | Touches |
| --- | --- | --- | --- |
| 0 | Create the evidence bundle and record every parameter | `initialize_release.py` (`Initialize-Release.ps1`) | local files only |
| 1 | Fresh NAS backup and installed baseline | `prepare_release.py` (`Prepare-Release.ps1`) | NAS (backup, Portainer POSTs) |
| 2 | Isolated restore check | `initialize_restore_check.py`, `restore_backup.py` (`Initialize-RestoreCheck.ps1`, `Restore-Backup.ps1`) | local Docker only (reads the dump) |
| 3 | Build from the exact source archive | `build_image.py` (`Build-Image.ps1`) | local Docker only |
| 4 | NuGet vulnerability audit | `invoke_nuget_audit.py` (`Invoke-NuGetAudit.ps1`) | local Docker (restore needs the NuGet feed) |
| 5 | Vulnerability scan and SBOM | `invoke_scans.py` (`Invoke-Scans.ps1`) | local Docker |
| 6 | Tests | `invoke_release_tests.py` (`Invoke-ReleaseTests.ps1`) | local Docker |
| 7 | Smoke test and restored-backup compatibility | `invoke_smoke.py`, `test_backup_compatibility.py` (`Invoke-Smoke.ps1`, `Test-BackupCompatibility.ps1`) | local Docker only |
| 8 | Load the image into the NAS engine | `load_image.py` (and optionally `test_persisted_setting.py`; legacy `.ps1` side-by-side) | NAS (Portainer POST) |
| 9 | Deploy by digest through Portainer | `deploy_release.py` (`Deploy-Release.ps1`) | NAS (stack update) |
| 10 | Verify `/health/version` on both addresses | `verify_release.py` (`Verify-Release.ps1`) | NAS (read-only) and both URLs |
| 11 | Close: release record, release notes, NAS docs | `close_release.py`, `nas-docs\render_nas_docs.py`, `nas-docs\apply_nas_docs.py` (`Close-Release.ps1`, `Apply-NasDocs.ps1`) | local, NAS share (copy) |

Steps 3 to 7 never touch the NAS or production. Steps 1, 8, 9 and the optional parts of 10 and 11 do, and refuse to run without an explicit permission switch.

To qualify the application and a verified production dump against PostgreSQL 19,
create a separate bundle with `initialize_release.py --postgres19-candidate`
(legacy `Initialize-Release.ps1 -Postgres19Candidate`).
That bundle records the image digest and uses it for the disposable test, smoke
and isolated restore checks. The production database and its volume are not
changed by this mode; the standard bundle continues to use PostgreSQL 18.

The installed database now runs PostgreSQL 19, and `prepare_release.py` refuses a
bundle that tests another major version. So pass `--postgres19-candidate` for every
release until `compose.yaml` pins 19.

## Prerequisites

- PowerShell 7 (`pwsh`; 7.5 or later preferred), Python 3 and git on the host; run the scripts from the machine that holds the local Docker engine. Run them from any folder: they derive every path from their own location.
- Docker Engine in the `Ubuntu-24.04` WSL distribution (it must already be running: the repository helpers, including `D:\Projects\PremiereCalendar\eng\wsl_docker.py` and legacy `wsl-docker.ps1`, never start it). Every Docker call is pinned to `unix:///var/run/docker.sock` of that distribution, never to an inherited context, because a context can point at the NAS engine.
- The images pinned in `Dockerfile` (SDK, ASP.NET runtime) and `compose.yaml` (PostgreSQL) present locally or pullable by digest; PostgreSQL 19 candidate mode reads its pin from `compose.postgres19-candidate.yaml`. The SDK for supported builds is the container's; a native SDK does not replace container acceptance.
- PostgreSQL 19 candidate qualification is opt-in. Pass `--postgres19-candidate` to `initialize_release.py` (legacy `-Postgres19Candidate` to `Initialize-Release.ps1`) when creating a separate candidate bundle. Its recorded image pin routes only local disposable tests, smoke and isolated backup-restore compatibility checks to PostgreSQL 19; production `compose.yaml`, its data volume and app-only activation remain unchanged. The ordinary bundle uses PostgreSQL 18.
- Access to the NAS shares and the Portainer wrapper `\\NAS\Data\Backups\Infrastructure\NUC\windows11-vm\scripts\portainer\Invoke-PortainerApi.ps1`. The wrapper owns the credentials; the release scripts never read, store or print them.
- A committed release commit: the release notes `docs\releases\<version>.md` are part of it, and the tracked tree is clean (`HEAD` is the release commit).

## Rules the scripts enforce

- **Evidence is never overwritten.** Every evidence file is created with `CreateNew`. A retry or a candidate gets a new bundle name and a new resource prefix; nothing is reset or reused.
- **Hash checks at every hand-over.** The source archive is compared byte for byte with the committed Git blobs; the image archive, dump, tested source and review inputs are bound by SHA-256, and later steps re-check them.
- **No secrets are printed.** Restricted material (stack configuration, native Portainer backup, dump locators, exec logs) stays in `<bundle>.private` and the restricted NAS backup tree; the public release JSON is scanned for restricted locators before it is written.
- **Portainer mutation needs `--allow-mutation` (legacy `-AllowMutation`).** Any request other than GET is refused otherwise. Portainer exec calls are POSTs too, so steps that use `exec` (including read-only SQL) need the switch although the command they run is read-only.
- **`--dry-run` / `--what-if` (legacy `-WhatIf`) is a dry run.** Every script prints its plan and returns without any Docker, NAS, Portainer or network call.
- **Docker networks get an explicit subnet.** The default address pools are exhausted on the release machine, so networks are created with `--subnet 10.13x/14x.y.0/24` (`--subnet-prefix` and `--subnet-octet`, legacy `-SubnetPrefix` and `-SubnetOctet`; roles use N, N+1, N+2). The smoke and restore-check networks are created by `new_release_network` / `New-ReleaseNetwork`: if Docker reports an address overlap (another bundle or project holds the derived /24, about 1 in 70), up to five alternative derived third octets (never this bundle's N..N+9, never without `--subnet`, always labelled) are tried and the subnet actually used is printed; any other error fails at once. The tests lane retries the same way inside `test_with_postgres.py` (legacy `Test-WithPostgres.ps1`).
- **Every `*.cs` file must be LF** before the test source is frozen (`.gitattributes` checks C# out as LF and the evidence compares raw bytes with the committed blob). `git ls-files --eol` shows offenders.
- **Local resources are never reused.** Containers, networks, volumes and temporary folders are named `<prefix>_...` and a name collision stops the run.

## Evidence layout

The bundle is `D:\Projects\PremiereCalendar\artifacts\release\<bundle name>` (git-ignored). Everything in it may be published; it is checksummed and copied to the NAS release share at closure.

- `release-config.json`: every parameter of this release.
- Build and scan evidence: `source-<version>.tar`, `source-archive-verification.json`, `premierecalendar-<version>.tar`, `build-metadata.json`, `release-nuget-audit.log`, `release-<version>-scanners.json`, `release-<version>-trivy-db-metadata.json`, `release-<version>-trivy.json`, `release-<version>-sbom.cdx.json`, `release-<version>-audit.json`, `release-<version>-scan-summary.json`.
- Source evidence: `tested-source-fingerprints.json`, `test-run.log`, `test-run.json`, `test-summary.json`, `review-inputs-manifest.json`, `review-source.patch`, `source-review.json`.
- Runtime evidence: `smoke-*`, `backup-restore.json` (sanitized), `backup-schema-before.txt`, `backup-schema-after.txt`, `backup-compat-*`, `schema-backup-compatibility.json`.
- `installed\`: containers before and after, image-load and activation receipts, direct and private health, HTTP checks, `verification.json`, optional setting receipt, `backup-summary-public.json`.
- `<bundle>.private\`: the raw backup summary and restore proof, Portainer exec evidence, image inspect output. Never publish it.

## Before you start

### Candidate adapter

`eng/release/invoke_candidate.py` (legacy `eng/release/Invoke-Candidate.ps1` remains
side-by-side and is still the live command configured in `eng/release-targets.json`)
exposes the existing linux/amd64 build to the shared request client. Its execution
host is Windows x64 with the supported Ubuntu-24.04 WSL engine; the artifact platform
does not imply native Windows or Mac binaries.

Pass an exact committed SHA, target `linux-amd64`, and an absolute fresh request
directory under this checkout's ignored artifacts directory. `--mode plan` or
`--dry-run`/`--what-if` previews without network calls or writes. Execution requires
the real `--version`, `--expected-old-version`, `--expected-old-digest` and
`--expected-stack-revision`; the adapter initializes a uniquely named canonical
bundle inside the request output and binds it to those parameters and the SHA.
Do not infer an installed baseline from historical notes.

`validate` calls `invoke_release_tests.py` once. `package` calls `build_image.py`
and writes `candidate-artifacts.json` with the archive hash, size, source revision
and image identity. Both phases share the same request output and lock; package
does not rerun validation. A retry uses a fresh request directory. Only the
declared public candidate archive and identity manifests are eligible for
collection; private evidence and credentials stay on their owner host.

The shared client's `--jobs` reaches the adapter's `--jobs` (legacy `-Jobs`), then the release
runner's `--cpus`, `--max-threads` and `--build-max-cpu-count` (`auto` when the adapter
is called without `--jobs`; the vendored request client always sends its `--jobs`,
two by default).
The same-request binding includes the budget so a package cannot silently reuse
evidence from a request with different scheduling parameters. These limits do
not select or omit tests; complete regression and separate browser checks remain.

These are candidate operations: the manifest states that release acceptance and
upload have not occurred. Every browser, source review, backup, vulnerability,
SBOM, database and exact-image runtime gate remains required before production.
Candidate upload is unsupported because no draft destination exists. The
separately authorized production load/deploy runbook below remains unchanged.

The vendored `eng/request-release.py` client uses Python 3.10 or newer with only
the standard library. Run an offline plan from this checkout with:

```powershell
python eng/request-release.py --target nas-linux-amd64 --mode plan
```

The plan reads the manifest from the selected committed SHA, prints any missing
parameters and makes no SSH request or filesystem changes. Actual candidate
requests require declared nonsecret parameters `version`, `expectedOldVersion`,
`expectedOldDigest` and `expectedStackRevision`, passed as repeated
`--parameter NAME=VALUE` arguments. These map to the existing PowerShell argument
names above. PostgreSQL 19 qualification is an explicit opt-in through
`--parameter postgres19Candidate=true`; the default is `false`, and the selected
mode is included in the request binding and release config so PG18 evidence
cannot be reused for a PG19 run. The native candidate route pins the installed
PowerShell 7 executable instead of depending on the interactive user's PATH.
For example, append that parameter to a committed-source validation request to
run the full service suites on the PG19.0 candidate image. Schedule execution
with the coordinating owner; a plan is not permission to start a remote build
or contact production.

1. Finish and commit the release, including `docs\releases\<version>.md` (the notes are never generated from inferred metrics). The installed-acceptance section is added in the closure commit afterwards; do not edit notes or docs between the release commit and `close_release.py` (legacy `Close-Release.ps1`), because the gates re-validate the working tree against the commit.
2. Collect the facts about what is installed now: the version, the image configuration digest pinned in the live stack (`sha256:...`), the Portainer stack revision (StackFileVersion), and the source revision of the installed build. The old digest must appear exactly once in the stack file.
3. Choose the version, bundle name (the version, or `<version>-candidate2` for a retry) and a resource prefix that has not been used (the default is derived from the bundle name).

```powershell
$rel = 'D:\Projects\PremiereCalendar\eng\release'
python -B "$rel\initialize_release.py" --version 1.2.20 `
    --expected-old-version 1.2.19 `
    --expected-old-digest sha256:<digest pinned in the live stack> `
    --expected-stack-revision <current StackFileVersion> `
    --required-setting-key Sources.Trakt.Enabled --required-setting-value false   # optional gate, see step 8
```

It prints the bundle path; use it as `--bundle` in every later command. Useful options: `--bundle-name`, `--resource-prefix`, `--image-tag` (default `premierecalendar:<bundle name>`), `--subnet-prefix`/`--subnet-octet`, `--expected-old-source-revision`, `--expected-old-schema-version` (default: the schema of this source), `--stack-id`/`--endpoint-id` (20 and 2), the container names, `--direct-url`/`--private-url`, the NAS paths and the scanner image tags. The SDK, runtime and PostgreSQL images and the target schema version are read from `Dockerfile`, `compose.yaml` and `Directory.Build.props`. Add `--dry-run` (or `--what-if`) to see the plan first.

For the commands below:

```powershell
$rel = 'D:\Projects\PremiereCalendar\eng\release'
$bundle = 'D:\Projects\PremiereCalendar\artifacts\release\1.2.20'
$commit = '<the 40-character release commit>'
```

### Review record (when you use reviewers)

`Load`, `Deploy` and `Close` require a source review bound to the commit. After the release commit exists, freeze what is reviewed:

```powershell
python -B "$rel\freeze_review_inputs_cli.py" --bundle $bundle --base-commit <previous release source commit> --expected-revision $commit
```

Then write `$bundle\source-review.json`:

```json
{
  "sourceRevision": "<release commit>", "baseCommit": "<previous release source commit>",
  "inputManifestSha256": "<sha256 of review-inputs-manifest.json>",
  "reviewedDiffSha256": "<sha256 of review-source.patch>",
  "openP0P2": 0,
  "reviews": [
    { "reviewer": "...", "model": "...", "effort": "...", "status": "completed", "invocation": "..." },
    { "reviewer": "...", "status": "not-performed", "reason": "why it was not done" }
  ]
}
```

At least one review must be `completed` and every `not-performed` entry needs a reason; open P0-P2 findings block the release.

## Local gates in one command

Steps 2 to 7 do not have to be started one by one. After `initialize_release.py` and `prepare_release.py` (the NAS backup stays a separate step), run them together:

```powershell
python -B "$rel\invoke_local_gates.py" --bundle $bundle --expected-revision $commit --cpus 4 --max-threads 4 --build-max-cpu-count 4
```

then continue with `load_image.py`, `deploy_release.py`, `verify_release.py` and `close_release.py`. Every step runs the corresponding Python gate script (`invoke_release_tests.py`, `initialize_restore_check.py`, `restore_backup.py`, `build_image.py`, `invoke_nuget_audit.py`, `invoke_scans.py`, `invoke_smoke.py`, `test_backup_compatibility.py`) as its own `python -B` child, with its exit code checked and its console output in a new `gates\<step>.log` of the bundle (never overwritten). Legacy `Invoke-LocalGates.ps1` and the `.ps1` step scripts remain side-by-side during transition. No gate is dropped, loosened or retried. The test budget parameters `--cpus`, `--max-threads`, `--build-max-cpu-count`, `--timeout-seconds`, `--wsl-distribution`, `--build-volume`, `--nuget-volume` and `--summary-json` are forwarded to `invoke_release_tests.py` only when you give them (its defaults apply otherwise); `--ignore-unfixed` goes to `invoke_scans.py` and `--restore-timeout-seconds` to `restore_backup.py`.

**What runs together.** The graph follows the real inputs of each script: `restore-init` then `restore` (needs the dump summary from step 1); `build` then `nuget-audit` then `scans`; `smoke` after the build; `backup-compat` after the build and the restore; `tests` have no input. The CPU-heavy test lane overlaps only the restore, the build and export, the NuGet audit and the scans. `smoke` and `backup-compat` contain readiness timing, so they never overlap the test lane (they start when it has finished), the scans or the restore (in either order: neither side starts while the other runs), and by default not each other (`--parallel-runtime-checks` allows that). At most three steps run at once (`--max-parallel`). `--serial` runs the same graph one step at a time in the order tests, restore-init, restore, build, nuget-audit, scans, smoke, backup-compat: use it when the host is loaded.

**Step deadlines.** A hung step must not block the gates forever. Each step has a deadline (seconds): tests 5400 (`--timeout-seconds` plus 900 when given), restore-init 900, restore 3600 (`--restore-timeout-seconds` plus 600 when given), build 3600, nuget-audit 1200, scans 3600, smoke 1800, backup-compat 1800; repeated `--step-deadline scans=5400` overrides them per step. When a running step passes its deadline the orchestrator notes it in the step's log, kills that step's whole process tree, records the step as failed (exit 124, `timedOut` and `deadlineSeconds` in `gates\<step>.result.json` and `stage-timings.json`) and starts nothing further; the normal failure path (marker, timings, evidence listing) still runs, and a step that was killed mid-way needs a new bundle like any failed step. Guest resources of a killed step keep their labels (`premierecalendar.test` or the bundle's validation label) for inspection and exact-ID cleanup. No gate is removed or relaxed.

**Build and fingerprints.** `build_image.py` binds `tested-source-fingerprints.json` into the source verification when that file exists, and `invoke_release_tests.py` creates it a few seconds after it starts. To make the binding deterministic the orchestrator starts the tests first and starts the build only when the fingerprint file exists and parses (or the tests are already done); it fails the run if the file has not appeared after `--fingerprint-wait-seconds` (300). The build is therefore always bound to the tested bytes, in parallel and serial mode alike.

**Failure.** On the first failed step nothing new is launched, steps that are already running finish (a Docker build or restore is never killed half way, except by its own per-step deadline, see "Step deadlines"), the evidence that exists is listed and the exit code is 1. There is no automatic retry; a failed step that wrote evidence needs a new bundle, see "When something fails". In a build started with `eng/build.py`, a failed test step also returns the names of the failed tests, never their output. Avoid Ctrl+C during a run: child output is piped through the orchestrator, so stopping it can make a running child fail part-way. That child's evidence is then partial, a resume refuses it, and Docker resources of that step may remain (they carry the bundle's resource prefix).

**Resume.** Before it launches anything, the orchestrator classifies each step from the exact evidence files its script writes: complete evidence is skipped (and recorded as skipped); partial or failed evidence (a restore proof with a non-zero exit code, an audit log without "has no vulnerable packages", a scan summary that is not `allChecksPass`, test counts with failures) stops the run with exit code 2 and no step is started; so does evidence of another source revision, test evidence without all three suites, a build that is not bound to the tested fingerprints (build by hand only after the tests, or let the orchestrator order them), and complete-looking evidence of a step whose latest orchestrated run failed (only the newest `gates\<step>[.n].result.json` counts, so a failure that a later run repaired is history). A step without evidence is run, also when it failed earlier without writing any (its new log is numbered `<step>.2.log`). `initialize_restore_check.py` writes no file, so its own `gates\<step>.result.json` marker (written by the orchestrator) is its evidence. Because the isolated restore database and the Docker resources are never cleaned up for you, a repeated run after a half-finished restore needs the manual cleanup described in step 2.

**Timings.** `gates\stage-timings*.json` (a later invocation writes `stage-timings.2.json`) holds per-step start, end, duration, exit code and status, the total wall time, the sum of the step durations and the critical path; a table is printed at the end.

**Preview.** `--dry-run` (or `--what-if`) prints the graph, the evidence status of every step and every command line without any Docker, WSL or network call (it also works on macOS). `--child-dry-run` (or `--child-what-if`) additionally runs each child script with its own `--dry-run`, which proves the command lines on the Windows builder.

## Step 1: fresh NAS backup

```powershell
python -B "$rel\prepare_release.py" --bundle $bundle --allow-mutation
```

Checks the endpoint is the NAS, the stack is at the expected revision with the old digest pinned exactly once, all three stack containers are running and healthy, and the live `/health/version` matches the expected version and schema. It then keeps the raw stack configuration and a native Portainer backup only in the restricted backup tree, runs the stack's own backup, strict verification and freshness check in the backup container into a unique `pre-upgrade-<bundle>-<UTC>` folder, confirms exactly one dump whose SHA-256 equals its sidecar and records the container ids and start times (`installed\containers-before.json`).

## Step 2: isolated restore check

```powershell
python -B "$rel\initialize_restore_check.py" --bundle $bundle
python -B "$rel\restore_backup.py" --bundle $bundle
```

Creates a read-only, tmpfs-only PostgreSQL container on a new internal network (no mounts, no published ports) in the local WSL engine, then streams the fresh dump into it once with `pg_restore --exit-on-error` after re-hashing it. The destination must be empty and correctly labelled; nothing is cleaned up for you. The sanitized proof is `backup-restore.json`; the raw proof with the dump locator stays private.

## Step 3: build

```powershell
python -B "$rel\build_image.py" --bundle $bundle --expected-revision $commit
```

`HEAD` must be the commit with a clean tracked tree and no untracked source files. The commit is archived with `git archive` (`core.autocrlf=false`), every archived C# and SQL file is compared with its committed blob, and linux/amd64 is built from that archive only (it is the build context on stdin) with `VERSION`, `SOURCE_REVISION`, `BUILD_ID` and `BUILD_TIME_UTC` build arguments. The image is exported with `docker save`; `build-metadata.json` records the archive hash, image id and labels. The Dockerfile restores NuGet packages through a BuildKit cache mount (`id=premierecalendar-nuget`, mounted again on the `--no-restore` publish), so a changed project file downloads only new packages; the cache never enters an image layer and the image content is unchanged.

## Step 4: NuGet audit

```powershell
python -B "$rel\invoke_nuget_audit.py" --bundle $bundle
```

Restores the archived source in the Dockerfile's SDK image and runs `dotnet list package --vulnerable --include-transitive`. The gate is the sentence "has no vulnerable packages" in `release-nuget-audit.log`; the step, the scan summary (`nugetAuditDataComplete`), the resume check and the load/deploy/close gates also fail when the log contains NU1900 (vulnerability data could not be read from the feed), NU1901-NU1904 or NU1905, so an unreachable vulnerability feed cannot pass as "no vulnerable packages".

Downloaded packages are kept in the persistent, labelled volume `premierecalendar-release-nuget-packages` (label `premierecalendar.release-cache=nuget`; it is created when missing, holds only downloaded public packages, shares NuGet's extraction locks through `NUGET_SCRATCH` inside the same volume, and is never deleted by a release; NuGet checks a package's hash when it downloads it, not on every later use). The container is otherwise read-only and the NuGet HTTP cache is a tmpfs (`NUGET_HTTP_CACHE_PATH=/tmp/...`), so the vulnerability metadata is fetched fresh in every run. A same-named volume without the label is refused.

## Step 5: vulnerability scan and SBOM

```powershell
python -B "$rel\invoke_scans.py" --bundle $bundle
```

Scans the exported archive (the exact bytes that will be deployed) with Trivy (vulnerabilities, misconfigurations, secrets) and writes a CycloneDX SBOM with Syft. Both tools read the same staged copy read-only and run side by side; each keeps its own log (`release-trivy.log`, `release-syft.log`) and exit code, and either failure fails the step. The staged copy is hashed inside WSL against `build-metadata.json` and `audit_image_archive.py` hashes the bundle file again, so the archive is not hashed a third time on the host.

The Trivy vulnerability database lives in the persistent, labelled volume `premierecalendar-release-trivy-db` (label `premierecalendar.release-cache=trivy`; created when missing and verified by its label, never deleted by a release), so it is not downloaded in every release. The volume is mounted at Trivy's database directory only: layer analysis and the checks bundle stay in the disposable scanner container, so every scan re-analyses the exact archive and no earlier scan's results can stand in for it. The cache only saves the download, never currency: before the scan the step discards a cached database that this volume downloaded more than 5 hours earlier, so Trivy fetches the current one (as a fresh volume used to); a failing `find` (permission or I/O error) counts as stale and discards the copy, never as fresh. The step reads the database metadata (`UpdatedAt`, `NextUpdate`, `DownloadedAt`) of the cache the scan used into `release-<version>-trivy-db-metadata.json` (also embedded in `release-<version>-scanners.json`) and `summarize_scan.py` fails (`trivyDbFresh`) unless the database was published at most 48 hours and downloaded at most 6 hours before the scan. To purge the release caches deliberately (for example after a suspected corruption), stop all releases and remove `premierecalendar-release-trivy-db`, `premierecalendar-release-nuget-packages` and the BuildKit cache `id=premierecalendar-nuget` (`docker builder prune --filter type=exec.cachemount`); they are recreated on the next release. `audit_image_archive.py` binds archive, labels, platform and source proof to the local image; `summarize_scan.py` fails unless there are no vulnerabilities, misconfigurations or secrets, the SBOM is non-empty and the NuGet audit passed. `--ignore-unfixed` (legacy `-IgnoreUnfixed`) counts only vulnerabilities with a fix (the policy of the former hosted workflow) and is recorded in the summary. The scanner image tags are release parameters (`--trivy-image`, `--syft-image` of `initialize_release.py`); review them when you start a release.

## Step 6: tests

```powershell
python -B "$rel\invoke_release_tests.py" --bundle $bundle --expected-revision $commit
```

Requires the same clean commit, freezes fingerprints of the tracked source (it fails when a `*.cs` file contains CR characters), runs `D:\Projects\PremiereCalendar\eng\test_with_postgres.py` with `--no-cache --lane Wsl` and its defaults otherwise (it always executes its own run: a `REUSED` line in the log fails the step, and `reusedResults` in `test-run.json` is false by construction; the receipt's `postgresCpus` comes from the runner's `PC_TEST_BUDGET` line; xUnit.net 4 on Microsoft.Testing.Platform: the unit, component and integration suites against a throwaway PostgreSQL), verifies the fingerprints again and writes `test-summary.json` per suite. The counts come from the CTRF JSON files the script writes to `<repo>\artifacts\test-results\<timestamp>\` (the summary line of each suite's console log is the fallback, `--summary-json` an override); the console log, the CTRF and TRX files are copied into the bundle as `test-run.log` and `tests\*` (the folder `local-data`, the test hosts' runtime data and logs, stays in the checkout's `artifacts` and is not copied). A focused or partial run cannot satisfy the gates. Tests may run any time before step 8, also before the build.

Copy the Browser suite results of the same clean commit into `$bundle\browser-tests\`,
including `Browser.source.json` (written next to the reports by `eng\test_with_postgres.py`).
The gate refuses a filtered run, another commit, a changed checkout and unnamed skips.

## Step 7: smoke test and restored-backup compatibility

```powershell
python -B "$rel\invoke_smoke.py" --bundle $bundle
python -B "$rel\test_backup_compatibility.py" --bundle $bundle
```

`invoke_smoke.py` runs the exact image by id with production hardening (read-only root, user 1654:999, all capabilities dropped, `no-new-privileges`) against an empty internal PostgreSQL and checks readiness, the `/health/version` identity (version, source revision, schema, healthy database, zero dropped diagnostic events, writer failures and logging failures), the root HTML and `_framework/blazor.web.js`, the Brussels time zone (including a probe built from `eng\release\timezone-probe`), the nightly planner log lines, real log-file writes, and `database verify` plus `database prepare-legacy-checkpoints`.

`test_backup_compatibility.py` starts the same image against the restored production backup with background services disabled and compares sanitized states (row counts, migration history and one-way fingerprints of the settings, filter, view-sync, SIMKL and item-enrichment tables) before and after. It fails unless the installed schema's migration history is unchanged, the candidate reaches its own schema and every preserved table is identical.

For a database-major-version rehearsal, `test_backup_compatibility.py` can use
`--installed-image-evidence-bundle <bundle>` (legacy `-InstalledImageEvidenceBundle`) to test the already installed app image
instead of a newly built candidate. The script rehashes the original image
archive and checks its `image-load.json` configuration digest against the old
image pin before starting it on the isolated restore. The supplied evidence
bundle is read only.

For explicitly approved premerge qualification, `--original-restore-bundle` together
with `--continuity-proof` (legacy `-OriginalRestoreBundle` / `-ContinuityProof`) can bind a new candidate to an existing, continuously
running isolated fixture. A prior read-only observation must prove the original
completion anchor, unchanged receipt hashes, exact resource identities and
isolation, and the original post-compatibility sanitized state. The helper
revalidates that binding before and around candidate startup; it never repeats a
restore, restarts the database, or copies/relabels the original evidence.

This mode writes distinct `existing-fixture-*` diagnostics and a historical-only
`existing-fixture-compatibility.json`. It cannot satisfy production image,
same-backup or freshness gates. The normal release still requires its own fresh
backup, restore and canonical compatibility evidence; an old fixture's continuity
does not make its backup fresh. See the script's `--help` output for the descriptor.

## Step 8: load the image

```powershell
python -B "$rel\test_persisted_setting.py" --bundle $bundle --allow-mutation   # only when a required setting was configured
python -B "$rel\load_image.py" --bundle $bundle --allow-mutation
```

`load_image.py` re-validates every gate (source-bound tests and review, exact image, scans, SBOM, NuGet audit, smoke, backup binding), refuses to load when the tag already exists on the NAS engine, uploads the archive (no registry, no pull) and checks the loaded image's configuration digest and labels. `test_persisted_setting.py` is the optional read-only proof that a persisted setting (for example `Sources.Trakt.Enabled` = `false`) already has the value the release must not change; when the release configured one, `deploy_release.py` requires its receipt.

## Step 9: deploy by digest

```powershell
python -B "$rel\deploy_release.py" --bundle $bundle --allow-mutation
```

After re-validating all gates it checks the live state: stack revision, the old digest pinned exactly once, the three containers unchanged since step 1, the loaded image, a backup younger than 26 hours that passes the stack's own freshness check, the live migration history equal to the one proven against the restored backup, and no running foreground work. The candidate stack file is the current one with only the app digest replaced (the script proves that nothing else differs and saves it in the restricted backup folder); it is applied with `PullImage=false` and `Prune=false`. There is no production restore and no database or backup restart. An existing activation receipt blocks a second activation; after a failed attempt keep the evidence and rerun with a new `--attempt-tag-prefix` (legacy `-AttemptTagPrefix`) only when the stack did not change.

## Step 10: verify

```powershell
python -B "$rel\verify_release.py" --bundle $bundle --allow-mutation
```

Waits for the app container to be healthy on the audited digest, proves the database and backup containers were not restarted, checks the hardening of the running container and requests `/health/version`, `/health/ready`, `/` and `/_framework/blazor.web.js` on `http://192.168.68.20:18084` and `https://premiere.home.belgiancoder.be` (the release configuration's `--direct-url` and `--private-url`). `/health/version` must show the new version and source revision, the schema, a healthy database, and zero dropped diagnostic events, writer failures and operational logging failures. It also checks that the persisted stack revision is one higher and that the Compose file on the NAS disk pins the new digest. A request right after activation can time out; each request is retried and evidence is only written when everything passed, so a failed pass can simply be repeated. `--allow-mutation` only enables the read-only time-zone file check inside the container.

Also complete the installed browser acceptance (calendars, filter links, posters, Settings) yourself before closing; the closure record does not claim what was not observed.

## Step 11: close

```powershell
python -B "$rel\close_release.py" --bundle $bundle --allow-nas-write
```

Re-validates every gate and the installed evidence, requires the committed release notes, writes the sanitized public backup summary, preserves a copy of `eng\release` as `operations\`, writes `docs\releases\<version>.json`, `release.json` and `SHA256SUMS`, and with `--allow-nas-write` copies the bundle to `\\NAS\Docker\PremiereCalendar\releases\<bundle name>` and reads every file back to compare hashes. Then:

1. Add the installed-acceptance section to `docs\releases\<version>.md`, commit it with the new `docs\releases\<version>.json` as the closure commit, push it, and publish a GitHub release that creates the tag on the **build** commit (not the closure commit):

   ```powershell
   gh release create v<version> -R Belgian-Coder/PremiereCalendar --target <build commit> --title v<version> --notes-file D:\Projects\PremiereCalendar\docs\releases\<version>.md
   ```

   Do not push the tag by itself first: the tag starts `build.yml`, which skips a tag that already has a published release and otherwise builds nothing, because it does not know the installed baseline parameters.
2. Update the canonical NAS infrastructure documents. This is a separate, explicitly approved step; read the `AGENTS.md` files in `\\NAS\Data\Backups\Infrastructure` first (no deletions, no secrets, no evidence bundles there). Copy `D:\Projects\PremiereCalendar\eng\release\nas-docs\values.example.json` into `<bundle>.private\nas-docs\values.json`, fill it from the real evidence (pending values keep `readyToApply` false), then:

```powershell
$stage = "$bundle.private\nas-docs"
python -B "$rel\nas-docs\render_nas_docs.py" --values "$stage\values.json" --output "$stage\candidate"
python -B "$rel\nas-docs\apply_nas_docs.py" --manifest-path "$stage\candidate\manifest.json"          # preview
python -B "$rel\nas-docs\apply_nas_docs.py" --manifest-path "$stage\candidate\manifest.json" --apply  # publish
```

Legacy `eng\release\nas-docs\Apply-NasDocs.ps1` remains side-by-side (and `render_nas_docs.py` help text still names it).

The renderer only reads the five canonical documents and writes a managed block (`premierecalendar-<version>-managed`) into staged copies, preserving older blocks, the BOM and the line endings; the apply script verifies every staged and preimage hash, holds the files exclusively, writes in place (keeping ACLs), saves the preimages and never deletes anything.

3. Remove the local validation resources when you no longer need them: `docker ps -a`, `docker network ls` and `docker volume ls` in the Ubuntu-24.04 distribution list everything named `<prefix>_*` (the restore database and its network are the usual leftovers).
4. After the release is verified, keep only two PremiereCalendar images on the NAS engine: the installed one and the previous one (needed for rollback). Delete older versions without asking: check that no container uses them, then remove each by exact image id through the Portainer wrapper with `force=false`.

## Roll back

There is no scripted rollback, because it must be a deliberate decision. An app-only rollback is the reverse of step 9: update the stack so the app pins the previous image configuration digest (kept on the NAS engine) with `PullImage=false` and `Prune=false`, leave the PostgreSQL volume, application data and backups alone, and repeat the checks of step 10. It is only safe when the release did not change the database schema (`rollback.appOnlyRollbackSupported` in `release.json`); otherwise an older image may not read migrated data. Never restore the database automatically: recovery uses a checksum-verified dump that first passes an isolated restore and preserves newer user data (see [Docker and PostgreSQL](DockerAndPostgres.md#backup-and-recovery-boundary)).

## Migrating an old SQLite installation

SQLite and the Windows service, installers and self-updater no longer exist. An installation that still holds a SQLite database must first be upgraded to v1.2.19, the last release that can import it with `database migrate-postgres`, and verified with `database verify`; only then can it move to a current container image (see [Docker and PostgreSQL](DockerAndPostgres.md#database-commands)).

## When something fails

- A script stops on the first failed gate and leaves its evidence in place. Read the message, fix the cause and start the failed step again only if it wrote no evidence; otherwise create a new bundle (`-BundleName <version>-candidate2`) and a new `-ResourcePrefix`.
- `Docker network create` failures about overlapping or exhausted address pools: pick another `--subnet-prefix` or `--subnet-octet` (legacy `-SubnetPrefix` / `-SubnetOctet`) in `initialize_release.py` for the new bundle.
- Python helper failures that mention CR characters: a `*.cs` file is CRLF in the working tree; re-checkout it (`.gitattributes` forces LF) and commit nothing unrelated.
- Integration tests are timing sensitive under host load; the machine is shared, so a full run may have to be repeated, with the earlier attempt kept as evidence of its own.
