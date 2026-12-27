"""Step 6: run the full release test suites and record source-bound evidence.

Python equivalent of eng/release/Invoke-ReleaseTests.ps1.
"""

from __future__ import annotations

import argparse
import json
import re
import shutil
import sys
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from pathlib import Path
from typing import Any

_RELEASE_DIR = Path(__file__).resolve().parent
_ENG_DIR = _RELEASE_DIR.parent
for _p in (str(_RELEASE_DIR), str(_ENG_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

import release_common as rc  # noqa: E402
import test_with_postgres as twp  # noqa: E402

BUDGET_OPT_RE = re.compile(r"^(auto|[1-9]|[1-5][0-9]|6[0-4])$")
ANSI_RE = re.compile(r"\x1B\[[0-9;?]*[A-Za-z]")
XUNIT_TOTAL_RE = re.compile(
    r"Total:\s*(\d+),\s*Errors:\s*(\d+),\s*Failed:\s*(\d+),\s*Skipped:\s*(\d+),\s*Not Run:\s*(\d+)"
)
RESULTS_LINE_RE = re.compile(r"^(?:Total wall time: .* Results: |Results folder: )(.+)$")
REUSED_LINE_RE = re.compile(r"(?m)^REUSED passing results from ")
PC_BUDGET_RE = re.compile(r"^PC_TEST_BUDGET ")
PG_CPUS_RE = re.compile(r"\bpostgresCpus=(\d+)\b")
REQUIRED_SUITES: tuple[str, ...] = ("unit", "component", "integration")


@dataclass(frozen=True)
class ReleaseTestsOptions:
    bundle: str | Path
    expected_revision: str
    summary_json: str | Path | None = None
    wsl_distribution: str = "Ubuntu-24.04"
    cpus: str = "auto"
    max_threads: str = "auto"
    build_max_cpu_count: str = "auto"
    timeout_seconds: int = 0
    build_volume: str | None = None
    nuget_volume: str | None = None


@dataclass(frozen=True)
class ReleaseTestsPlan:
    options: ReleaseTestsOptions
    context: rc.ReleaseContext
    fingerprints_path: Path
    log_path: Path
    receipt_path: Path
    summary_path: Path
    results_evidence: Path
    postgres19_candidate: bool
    postgres_image: str
    runner_plan: twp.TestRunPlan
    runner_command: tuple[str, ...]
    steps: tuple[str, ...]


def _suite_title(suite: str) -> str:
    return suite[:1].upper() + suite[1:].lower() if suite else suite


def get_suite_summary(folder: str | Path, suite: str) -> dict[str, Any] | None:
    folder_path = Path(folder)
    title = _suite_title(suite)
    ctrf = folder_path / f"{title}.ctrf.json"
    if ctrf.is_file():
        summary = json.loads(ctrf.read_text(encoding="utf-8-sig")).get("results", {}).get("summary", {})
        bad = int(summary.get("failed", 0)) + int(summary.get("other", 0)) + int(summary.get("pending", 0))
        return {
            "suite": suite,
            "passed": int(summary.get("passed", 0)),
            "failed": bad,
            "skipped": int(summary.get("skipped", 0)),
            "source": "ctrf",
        }
    log_file = folder_path / f"{title}.log"
    if log_file.is_file():
        text = ANSI_RE.sub("", log_file.read_text(encoding="utf-8-sig", errors="replace"))
        matches = list(XUNIT_TOTAL_RE.finditer(text))
        if matches:
            g = matches[-1]
            total = int(g.group(1))
            errors = int(g.group(2))
            failed = int(g.group(3))
            skipped = int(g.group(4))
            not_run = int(g.group(5))
            bad = errors + failed + not_run
            return {
                "suite": suite,
                "passed": total - bad - skipped,
                "failed": bad,
                "skipped": skipped,
                "source": "log",
            }
    return None


def plan_release_tests(
    options: ReleaseTestsOptions,
    *,
    repo_root: Path | None = None,
    plan_builder: Callable[..., twp.TestRunPlan] | None = None,
) -> ReleaseTestsPlan:
    rc.assert_revision(options.expected_revision, "ExpectedRevision")
    if options.timeout_seconds != 0 and options.timeout_seconds < 60:
        raise rc.ReleaseError("-TimeoutSeconds/--timeout-seconds must be 0 (the runner default) or at least 60.")
    if options.timeout_seconds > 86400:
        raise rc.ReleaseError("--timeout-seconds must be at most 86400.")
    if not rc.WSL_DISTRO_RE.fullmatch(options.wsl_distribution):
        raise rc.ReleaseError(f"Invalid WSL distribution: {options.wsl_distribution!r}")
    for label, val in (
        ("Cpus", options.cpus),
        ("MaxThreads", options.max_threads),
        ("BuildMaxCpuCount", options.build_max_cpu_count),
    ):
        if not BUDGET_OPT_RE.fullmatch(val):
            raise rc.ReleaseError(f"Invalid {label}: {val!r}")
    if options.build_volume and not rc.WSL_DISTRO_RE.fullmatch(options.build_volume):
        raise rc.ReleaseError(f"Invalid BuildVolume: {options.build_volume!r}")
    if options.nuget_volume and not rc.WSL_DISTRO_RE.fullmatch(options.nuget_volume):
        raise rc.ReleaseError(f"Invalid NugetVolume: {options.nuget_volume!r}")

    ctx = rc.get_release_context(options.bundle, repo_root=repo_root)
    cfg = ctx.config
    pg19 = bool(cfg.get("postgres19Candidate", False))
    recorded_pg = str(cfg["postgresImage"]) if "postgresImage" in cfg else "not recorded"

    twp_opts = twp.TestRunOptions(
        wsl_distribution=options.wsl_distribution,
        cpus=options.cpus,
        max_threads=options.max_threads,
        build_max_cpu_count=options.build_max_cpu_count,
        timeout_seconds=options.timeout_seconds,
        lane="Wsl",
        no_cache=True,
        postgres19_candidate=pg19,
        build_volume=options.build_volume,
        nuget_volume=options.nuget_volume,
    )
    builder = plan_builder or twp.plan_test_run
    runner_plan = builder(twp_opts, root=ctx.repo)
    if "postgresImage" in cfg and runner_plan.postgres_image != recorded_pg:
        raise rc.ReleaseError(
            f"The test runner would use PostgreSQL image {runner_plan.postgres_image}, "
            f"but the bundle requires {recorded_pg}."
        )

    runner_cmd = [
        sys.executable,
        "-B",
        str(_ENG_DIR / "test_with_postgres.py"),
        "--no-cache",
        "--lane",
        "Wsl",
        "--cpus",
        options.cpus,
        "--max-threads",
        options.max_threads,
        "--build-max-cpu-count",
        options.build_max_cpu_count,
        "--wsl-distribution",
        options.wsl_distribution,
        "--timeout-seconds",
        str(options.timeout_seconds),
    ]
    if pg19:
        runner_cmd.append("--postgres19-candidate")
    if options.build_volume:
        runner_cmd.extend(["--build-volume", options.build_volume])
    if options.nuget_volume:
        runner_cmd.extend(["--nuget-volume", options.nuget_volume])

    fingerprints = ctx.bundle / "tested-source-fingerprints.json"
    log_path = ctx.bundle / "test-run.log"
    receipt = ctx.bundle / "test-run.json"
    summary_path = ctx.bundle / "test-summary.json"
    results_evidence = ctx.bundle / "tests"
    steps = (
        f"Require HEAD = {options.expected_revision}, a clean tracked tree; refuse if "
        f"{fingerprints}, {log_path}, {receipt}, {summary_path} or the folder {results_evidence} exist",
        f"freeze_test_source.py: fail if any *.cs file has CR characters; write {fingerprints}",
        f"Run test_with_postgres.py (all unit, component, integration) with PostgreSQL image {recorded_pg} "
        f"(candidate mode: {pg19}), WslDistribution={options.wsl_distribution}, Cpus={options.cpus}, "
        f"MaxThreads={options.max_threads}, BuildMaxCpuCount={options.build_max_cpu_count}, "
        f"TimeoutSeconds={options.timeout_seconds}, BuildVolume={runner_plan.storage.build_volume}, "
        f"NugetVolume={runner_plan.storage.nuget_volume} in a child process with --no-cache --lane Wsl "
        f"(fail if the log shows REUSED results); keep the console output as {log_path}",
        "Verify the fingerprints again (the tested bytes are the committed bytes)",
        f"Write {summary_path} (suites: {', '.join(REQUIRED_SUITES)}) and {receipt}",
    )
    return ReleaseTestsPlan(
        options=options,
        context=ctx,
        fingerprints_path=fingerprints,
        log_path=log_path,
        receipt_path=receipt,
        summary_path=summary_path,
        results_evidence=results_evidence,
        postgres19_candidate=pg19,
        postgres_image=recorded_pg,
        runner_plan=runner_plan,
        runner_command=tuple(runner_cmd),
        steps=steps,
    )


def apply_release_tests(
    plan: ReleaseTestsPlan,
    *,
    session: rc.ReleaseSession | None = None,
    test_runner: Callable[[Sequence[str], Path], tuple[int, str | None]] | None = None,
) -> dict[str, Any]:
    ctx = plan.context
    opts = plan.options
    sess = rc.start_release_session(ctx, script_name=__file__, base_session=session)
    rc.assert_clean_source_at_revision(sess, opts.expected_revision, repo_root=ctx.repo)
    rc.assert_files_absent(
        [plan.fingerprints_path, plan.log_path, plan.receipt_path, plan.summary_path, plan.results_evidence]
    )
    if opts.summary_json and not Path(opts.summary_json).is_file():
        raise rc.ReleaseError(f"--summary-json does not exist: {opts.summary_json}")

    rc.invoke_release_python(
        sess,
        [
            _RELEASE_DIR / "freeze_test_source.py",
            "--repo",
            ctx.repo,
            "--revision",
            opts.expected_revision,
            "--output",
            plan.fingerprints_path,
        ],
    )

    started = rc.utc_now_iso()
    if test_runner is not None:
        exit_code, results_folder_str = test_runner(plan.runner_command, plan.log_path)
    else:
        timeout = float(plan.runner_plan.timeout_seconds) + 60.0
        res = rc.run_subprocess_with_tree_kill(plan.runner_command, timeout_seconds=timeout)
        combined = res.stdout + ("\n" + res.stderr if res.stderr else "")
        rc.write_new_text(plan.log_path, combined)
        if res.timed_out:
            raise rc.ReleaseTimeoutError(
                f"Test runner timed out (tree killed: {res.tree_killed}); log saved at {plan.log_path}."
            )
        exit_code = res.returncode
        match_lines = [m.group(1).strip() for line in combined.splitlines() if (m := RESULTS_LINE_RE.fullmatch(line))]
        results_folder_str = match_lines[-1] if match_lines else None
    finished = rc.utc_now_iso()

    log_text = plan.log_path.read_text(encoding="utf-8-sig", errors="replace") if plan.log_path.is_file() else ""
    if REUSED_LINE_RE.search(log_text):
        raise rc.ReleaseError(
            "The test runner reported REUSED results although --no-cache was passed; "
            f"the release gate did not run its own tests. See {plan.log_path}."
        )

    results_folder = Path(results_folder_str) if results_folder_str else None
    if results_folder is not None and results_folder.is_dir():
        plan.results_evidence.mkdir(parents=True, exist_ok=True)
        for item in results_folder.iterdir():
            if item.name == "local-data":
                continue
            dst = plan.results_evidence / item.name
            if item.is_dir():
                shutil.copytree(item, dst)
            else:
                shutil.copy2(item, dst)

    if exit_code != 0:
        rc.write_release_failed_tests(results_folder)
        raise rc.ReleaseError(
            f"Tests did not pass (exit code {exit_code}); the log is kept as {plan.log_path}. "
            "A new bundle is needed for the next attempt."
        )

    rc.invoke_release_python(
        sess,
        [
            _RELEASE_DIR / "freeze_test_source.py",
            "--repo",
            ctx.repo,
            "--revision",
            opts.expected_revision,
            "--verify",
            plan.fingerprints_path,
        ],
    )
    rc.assert_clean_source_at_revision(sess, opts.expected_revision, repo_root=ctx.repo)

    if opts.summary_json:
        raw_entries = rc.read_json(opts.summary_json)
        entries = raw_entries if isinstance(raw_entries, list) else [raw_entries]
    elif results_folder is not None:
        entries = [s for suite in REQUIRED_SUITES if (s := get_suite_summary(results_folder, suite)) is not None]
    else:
        entries = []

    present_suites = {str(e.get("suite")) for e in entries}
    missing = [suite for suite in REQUIRED_SUITES if suite not in present_suites]
    if not entries or missing:
        raise rc.ReleaseError(
            f"Could not find the passed/failed/skipped counts of: {', '.join(missing)}. "
            f"Read {plan.log_path} and the files in {plan.results_evidence}, then re-run with --summary-json."
        )

    fingerprint_hash = rc.get_file_sha256(plan.fingerprints_path)
    budget_line = next((line for line in log_text.splitlines() if PC_BUDGET_RE.search(line)), "")
    pg_match = PG_CPUS_RE.search(budget_line)
    if not budget_line or not pg_match:
        raise rc.ReleaseError(
            "The runner log has no PC_TEST_BUDGET line with postgresCpus=N, "
            f"so the resolved resources cannot be recorded. See {plan.log_path}."
        )
    postgres_cpus = int(pg_match.group(1))

    summary = [
        {
            "suite": entry["suite"],
            "passed": int(entry["passed"]),
            "failed": int(entry["failed"]),
            "skipped": int(entry["skipped"]),
            "sourceRevision": opts.expected_revision,
            "testedSourceFingerprintsSha256": fingerprint_hash,
            "evidence": "test-run.log; tests/",
            "missingEvidence": [],
        }
        for entry in entries
    ]
    rc.write_new_json(plan.summary_path, summary)
    receipt_payload: dict[str, Any] = {
        "sourceRevision": opts.expected_revision,
        "startedUtc": started,
        "finishedUtc": finished,
        "runner": "eng/test_with_postgres.py (all unit/component/integration)",
        "exitCode": exit_code,
        "logSha256": rc.get_file_sha256(plan.log_path),
        "resources": {
            "cpus": opts.cpus,
            "maxThreads": opts.max_threads,
            "buildMaxCpuCount": opts.build_max_cpu_count,
            "postgresCpus": postgres_cpus,
            "timeoutSeconds": opts.timeout_seconds,
            "resolvedBudget": budget_line,
            "postgresImage": plan.postgres_image,
            "postgres19Candidate": plan.postgres19_candidate,
        },
        "storage": {
            "buildVolume": plan.runner_plan.storage.build_volume,
            "nugetVolume": plan.runner_plan.storage.nuget_volume,
            "wslDistribution": opts.wsl_distribution,
            "cacheFlavor": plan.runner_plan.cache_flavor,
        },
        "testedSourceFingerprintsSha256": fingerprint_hash,
        "summarySource": "supplied --summary-json" if opts.summary_json else "CTRF/log files of the runner",
        "reusedResults": False,
    }
    rc.write_new_json(plan.receipt_path, receipt_payload)

    if any(row["failed"] != 0 or row["passed"] < 1 for row in summary):
        raise rc.ReleaseError("A suite has failures or no passed cases; see test-summary.json.")
    return {"summary": summary, "receipt": receipt_payload}


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Run full release test suites and record evidence.")
    parser.add_argument("--bundle", required=True)
    parser.add_argument("--expected-revision", required=True)
    parser.add_argument("--summary-json", default=None)
    parser.add_argument("--wsl-distribution", default="Ubuntu-24.04")
    parser.add_argument("--cpus", default="auto")
    parser.add_argument("--max-threads", default="auto")
    parser.add_argument("--build-max-cpu-count", default="auto")
    parser.add_argument("--timeout-seconds", type=int, default=0)
    parser.add_argument("--build-volume", default=None)
    parser.add_argument("--nuget-volume", default=None)
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true")
    parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    opts = ReleaseTestsOptions(
        bundle=args.bundle,
        expected_revision=args.expected_revision,
        summary_json=args.summary_json,
        wsl_distribution=args.wsl_distribution,
        cpus=args.cpus,
        max_threads=args.max_threads,
        build_max_cpu_count=args.build_max_cpu_count,
        timeout_seconds=args.timeout_seconds,
        build_volume=args.build_volume,
        nuget_volume=args.nuget_volume,
    )
    try:
        plan = plan_release_tests(opts)
    except (rc.ReleaseError, ValueError) as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_USAGE

    if args.dry_run:
        rc.emit_plan(f"Invoke-ReleaseTests {plan.context.bundle_name}", plan.steps, as_json=args.json)
        return rc.EXIT_OK

    try:
        result = apply_release_tests(plan)
    except rc.ReleaseTimeoutError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_TIMEOUT
    except rc.ReleasePrerequisiteError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_MISSING
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_ERROR

    if args.json:
        print(json.dumps(result, indent=2))
    else:
        for row in result["summary"]:
            print(f"{row['suite']}: {row['passed']} passed, {row['failed']} failed, {row['skipped']} skipped")
    return rc.EXIT_OK


if __name__ == "__main__":
    raise SystemExit(main())
