# Build and release policy

- Run validation, tests, builds, CI, vulnerability scans, SBOM generation and
  release packaging locally on PC-MARC, WINDOWS11-VM or Mac ARM where the lane is
  supported. Never use GitHub-hosted runners. Only local self-hosted runners run the shared build workflow (see "Builds on other machines and releases" at the end of this file).
- Build release artifacts locally and upload them from the local builder only
  after the existing acceptance gates and separate publication authorization.
  GitHub may host source and artifacts; it must not execute the work.
- The former CI and Container workflow entrypoints are removed. Do not recreate
  build, test, validation or release workflows, including dispatch-only wrappers.
- Preserve vulnerability checks and runtime verification when publishing locally.
- Deploy digest-pinned images and preserve PostgreSQL, application data and backups.
- The scripted local release (backup, build, scans, tests, smoke, load, deploy, verify, close) is in `eng/release` and documented in `docs/Releasing.md`.
  Release flow: run it from a clean detached worktree `.wt/release-<version>` at the
  release commit (the primary checkout may hold untracked files the source gate
  refuses); `initialize_release.py` -> `prepare_release.py --allow-mutation` (fresh backup)
  -> `freeze_review_inputs_cli.py` -> `invoke_local_gates.py` (steps 2-7; legacy `Invoke-LocalGates`
  remains side-by-side) -> Browser suite on the
  exact commit, copied into the bundle -> independent reviews recorded in
  `source-review.json` -> `load_image.py`, `deploy_release.py`, `verify_release.py`
  (all `--allow-mutation`) -> installed browser check -> `close_release.py --allow-nas-write`
  -> closure commit and tag the build commit. Legacy `.ps1` scripts remain side-by-side
  during transition (`eng/release-targets.json` still invokes `eng/release/Invoke-Candidate.ps1`).
  A failed step that wrote evidence needs a new bundle (`<version>-candidateN`) and a fresh backup.
  Updating the canonical NAS docs (`eng/release/nas-docs`, `apply_nas_docs.py` with `render_nas_docs.py`)
  is covered by Standing approval.

Normal flow (Python 3.12+ primary entry points; legacy `.ps1` scripts remain side-by-side):
`python -B ./eng/invoke_validation.py --changed` runs the static checks that cover what
changed and lists (or, with `--run` on the Windows builder, runs) the scoped app commands,
narrowed by test impact selection to the test classes that reference the changed types
(`--full-suites` only when needed); `python -B ./eng/invoke_static_checks.py` runs the whole
portable static lane in parallel (Windows and macOS). Releases run steps 2-7 with
`eng/release/invoke_local_gates.py`. Preview application work with
`python -B ./eng/wsl_docker.py check --project App --plan`; the full service/browser commands
are in [Testing](docs/Testing.md#local-only-execution). Legacy equivalents:
`pwsh -NoProfile -File ./eng/Invoke-Validation.ps1 -Changed`, `./eng/Invoke-StaticChecks.ps1`,
and `eng/release/Invoke-LocalGates.ps1`.

# Local agent workflow

- `AGENTS.md` is the sole project instruction format for Codex and Claude Code.
  Claude Code 2.1.277 or newer loads it natively when this project and its
  ancestors contain neither `CLAUDE.md` nor `CLAUDE.local.md`; do not recreate
  those files or redundant hooks that print `AGENTS.md`. A global user
  `~/.claude/CLAUDE.md` does not disable native loading. Follow applicable nested
  instructions without changing persistent model routing.
- Keep worktrees under `.wt/` in this project. Preserve unrelated changes;
  use a dedicated branch/worktree when another task owns the primary checkout.
- Read `docs/Testing.md` and `docs/DockerAndPostgres.md` before running checks.
  A prepared Linux/amd64 Docker image supplies the SDK. Local helpers select
  `PC-MARC-Dev` on PC-MARC and `Ubuntu-24.04` on WINDOWS11-VM. Override with
  `--wsl-distribution` (legacy `-WslDistribution`) when needed. Use the existing WSL/Docker configuration.
- Start with `eng/invoke_validation.py --changed --plan`,
  `eng/wsl_docker.py check --project App --plan` or
  `eng/test_with_postgres.py --project <suite> --filter <expression> --plan`
  (legacy `Invoke-Validation.ps1`, `wsl-docker.ps1` and `Test-WithPostgres.ps1` remain side-by-side).
  Plans invoke neither WSL nor Docker. Execution requires an already running
  selected WSL distribution and Docker daemon; helpers never start them implicitly.
- Tests run on xUnit.net 4 over Microsoft.Testing.Platform. `--project` (`-Project`) also accepts `Unit`,
  `Component`, `Integration`, `Browser` or `All` (alias `--suite` / `-Suite`); `--filter` (`-Filter`) takes test-name
  substrings and `--query-filter` (`-QueryFilter`) an xUnit.net query filter. Results (TRX, CTRF, log) go to
  this checkout's `artifacts/test-results/<timestamp>`.
- While you work on Windows, `eng/test_quick.py --project Unit|Component|Integration --class <name>` (or `--method <part>`; legacy `eng/Test-Quick.ps1`)
  runs a few tests in about 10 seconds, plus the build: natively built, with a throwaway PostgreSQL container. Feedback only.
  `eng/test_on_old_code.py --base <commit> ...` (legacy `eng/Test-OnOldCode.ps1`) proves in 30 to 45 seconds that new tests fail on the old code.
- Use the smallest relevant project/filter for feedback. Razor/UI changes need
  component checks; navigation, layout or JS changes also need browser checks.
  This Blazor project has no separate npm frontend build.
- Keep output, reports and temporary files in this checkout's ignored
  `artifacts/`; native Development data belongs in `.local-data/`. Mutable build
  state defaults to named ext4 Docker volumes per worktree, ABI and runtime mode;
  the watcher uses separate build state. Linux packages share a project-scoped
  Linux/amd64 volume; do not mix Linux/Windows package caches. Preserve old bind caches.
  Shared package consumers also share `NUGET_SCRATCH` within that package mount;
  keep ordinary temporary/build state isolated and preserve warm caches.
  Persistent SDK CLI/plugin state is a marked `.sdk-cache` subdirectory inside
  that same isolated build storage, never another shared volume. Preserve and
  report an unmarked/foreign existing SDK cache instead of adopting it.
- Do not run build/test checks simultaneously in one worktree. The supplied
  helpers lock their shared check outputs; the development watcher has a
  separate build directory. Only one development stack can bind the default
  ports at a time. Worktree Compose names isolate containers/volumes but do not
  grant permission to reset another stack or copy its secrets/database.
- Speed and test-minimisation rules (enforced by `tests/HarnessPolicy.Tests.ps1` and
  `tests/test_harness_policy.py` in the static lane): builds and tests read source from the verified
  ext4 source mirror that the WSL helpers sync from this checkout by content hash.
  Edit and use Git for Windows in `D:\Projects\PremiereCalendar` or its Windows
  worktree. Start the development stack with `eng/wsl_docker.py up`, then run
  `eng/wsl_docker.py sync` (legacy `eng/wsl-docker.ps1` remains side-by-side) after edits to send verified deltas to its own ext4
  mirror. Use `--source-mount Windows` (`-SourceMount Windows`) only for a deliberate comparison. Feedback runs reuse an earlier passing run of identical inputs (same UTC
  day, verified mirror sources, no `--no-build`/`--fresh-build`/`--source-mount Windows`, or legacy `-NoBuild`/`-FreshBuild`/`-SourceMount
  Windows`); release gates always run their own tests with `-NoCache` (`--no-cache`) and
  `--lane Wsl` (`-Lane Wsl`). Run narrowed suites for feedback and the complete suites once per
  release candidate (release step 6); do not rerun full suites, builds or the
  static lane without a changed input or a concrete reason.
- Worker budgets default to `auto` (half of the shared engine's CPUs, at least
  two) for the runner container, xUnit threads and MSBuild workers; PostgreSQL
  gets half of the resolved runner budget (at least two). Pass
  `--cpus 2 --max-threads 2 --build-max-cpu-count 2` (legacy `-Cpus 2 -MaxThreads 2 -BuildMaxCpuCount 2`) to throttle on a busy host. The
  release runner records the requested and resolved budgets; benchmark
  scheduling changes without removing tests or gates.
- Scoped feedback is not release acceptance. Preserve the complete regression,
  browser timing, vulnerability, SBOM and exact-image runtime gates documented
  in `docs/Testing.md` and `docs/DockerAndPostgres.md`. Never publish or deploy
  merely to validate a harness change. Record unrun checks and blockers plainly.
- Use `eng/workspace_maintenance.py --mode Check` (legacy `Workspace-Maintenance.ps1 -Mode Check`) for hygiene. Its separate `Clean`
  mode resets build/test output and is not the routine cleanup checkpoint:
  it requires explicit permission for those exact deletions; inspect `--dry-run` (`-WhatIf`)
  first. Never clean a sibling directory or remove credentials.

## Standing approval

Owner decision 2026-12-22: Marc approves in advance every commit, merge, push,
tag, release, publication, deployment, installation, restart and live change
that a task needs. Do not stop to ask. Where this repository tells an agent to
get approval, permission, a go-ahead or authorization from the owner or user,
this section gives it, also to agents started by another agent.

Two things still need Marc's own yes. Do not stop for them: write them down,
skip them and continue with other work.

- Permanently deleting or overwriting data, backups or credentials, including
  wiping disks. Cleaning up your own temporary files is fine.
- Changing credentials, accounts, access rights, firewall rules or other
  security settings.

Tests, reviews, preflight checks, backups, health checks, rollback steps,
change order and time windows still apply.

## Cross-host checks

- Keep editable source in native host folders. Use native PowerShell 7, Git,
  Python 3 and Bash for the static checks in `docs/Testing.md#portable-static-checks`.
  These checks require neither a .NET SDK nor a running service. On a fresh
  host, `eng/test_docs.py --source-only` (legacy `eng/Test-Docs.ps1 -SourceOnly`) explicitly reports unavailable historical
  machine-local evidence; the default documentation check remains strict.
- Application builds, PostgreSQL tests and release acceptance still use the
  supported Linux containers. Windows helpers require an explicitly selected,
  already running WSL distribution and local Linux/amd64 engine. They pin the local Docker socket, ignoring an
  inherited remote context. Never replace container acceptance with native SDK
  compilation, even when a host has the exact SDK (the macOS native lane is
  feedback only).
- macOS ARM64 supports the static lane (`eng/invoke_static_checks.py`, legacy `eng/Invoke-StaticChecks.ps1`) and, as a
  feedback-only lane, native application builds and Unit, Component and Integration
  tests (`eng/test_with_postgres.py`, `eng/invoke_validation.py --run`; legacy `eng/Test-WithPostgres.ps1` and `eng/Invoke-Validation.ps1 -Run` remain side-by-side) using the host
  .NET SDK and a throwaway local PostgreSQL (prerequisites: PowerShell 7, Python
  3.10+, the `global.json` SDK, PostgreSQL 18 binaries). Native results never
  replace release acceptance: complete regression, Browser, vulnerability, SBOM and
  exact-image gates and the release scripts stay on the Windows/WSL linux/amd64
  builder. The WSL helpers and NAS release scripts are not a Mac execution
  backend; do not invent ARM64 release, signing or browser acceptance. Use an approved Windows builder for the
  existing linux/amd64 release artifact.
- Share only committed source across hosts. Keep mutable outputs, test results,
  databases, credentials and package caches on their owning host/worktree;
  keep OS/architecture caches separate. Do not copy another host's `artifacts`,
  `.secrets`, `.local-data` or ignored prototype worktrees.

## Builds on other machines and releases

Owner decision 2026-12-03, updated 2026-12-04. It replaces every older rule in
this repository and its docs that forbids GitHub Actions, self-hosted runners
or manual dispatch. Goal: keep heavy work off WINDOWS11-VM and build each commit once.

- **Full validation or packaging: one command.** `python -B eng/build.py validate`
  (all targets, or `--target <name>`); packaging: `python -B eng/build.py package --version <x.y.z>`.
  It builds the last commit on the best free machine (PC-MARC, then MacBook-Pro,
  then WINDOWS11-VM; offline, busy or loaded machines are skipped) and prints one
  line per target. Commit first: uncommitted changes are refused. Do not run the
  full suite, container builds or packaging directly on WINDOWS11-VM.
- **On failure** the line names the failed step and its log path on the build
  machine; the full result is in `artifacts/remote-release/last-<target>-<mode>.json`.
  Fix the cause before running again; do not rerun unchanged code.
- **Quick checks stay local:** focused tests for the files you changed. Never
  start two heavy runs at once.
- **Busy machines: it waits.** When every allowed machine is busy, `build.py`
  waits up to 120 minutes (`--queue-minutes`) and prints `QUEUED`. Nothing has
  started yet, so stopping the command cancels it. A build that has started is
  not stopped by stopping the command; it finishes or times out. Machines run at
  most 2 builds at once (PC-MARC, MacBook-Pro) or 1 (WINDOWS11-VM).
- **Follow up or cancel GitHub builds:** `python -B eng/build.py runs` lists recent
  runs (queued, in progress, done); `gh run watch <id>` follows one;
  `python -B eng/build.py cancel <id>` cancels a queued or running run.
- **Where each target builds** (`python -B eng/build.py where`, first that is free):

  | Target | Machines |
  |---|---|
  | `nas-linux-amd64` | pc-marc, windows11-vm |

- **Machine notes.** `nas-linux-amd64` validates and packages on PC-MARC (WSL distro `PC-MARC-Dev`, passed as the `wslDistribution` parameter; default `Ubuntu-24.04`). Validation never contacts the NAS: the expected old version, digest and stack revision parameters are inputs. Installed baseline: v1.2.40, digest `sha256:1651cb9c2b968d83f7daad75b4f9726ea1e06fb61e77f59daab49f71228129f1`, stack revision 41 on PostgreSQL 19 (`docs/releases/1.2.40.md`, `docs/PostgreSQL19Qualification.md`).
- **Release.** Follow `docs/Releasing.md`. Its last step publishes a GitHub
  release, which creates the tag `v<version>`; the tag run of `build.yml` then
  skips. Never push the tag by itself: the run cannot know the installed
  baseline and builds nothing. Tagging and pushing are covered by Standing approval;
  every existing release gate still applies.
- **Manual CI run:** `gh workflow run build.yml -R Belgian-Coder/PremiereCalendar -f target=all -f mode=package -f version=<x.y.z>`.
  Never use GitHub-hosted runners or add other workflows.
- **Shared files.** `eng/build.py`, `eng/request-release.py`, `eng/ci-request.py`
  and `.github/workflows/build.yml` come from `Infrastructure/Scripts/build-release`;
  change them there, never here. Large reusable inputs (container images,
  toolchains) live in `\\NAS\Multimedia\Builds`: copy to the local disk and check
  the `.sha256` first; never build from the share.
