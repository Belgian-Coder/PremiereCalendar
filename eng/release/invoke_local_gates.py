"""Steps 2-7 orchestrator: run canonical release gate scripts with safe concurrency.

Python equivalent of eng/release/Invoke-LocalGates.ps1.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
import threading
import time
from collections.abc import Callable, Mapping, Sequence
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

_RELEASE_DIR = Path(__file__).resolve().parent
_REPO_ROOT = _RELEASE_DIR.parent.parent
if str(_RELEASE_DIR) not in sys.path:
    sys.path.insert(0, str(_RELEASE_DIR))

import release_common as rc  # noqa: E402

MARKER_SUFFIX_RE = re.compile(r"\.(\d+)\.result\.json$")
STEP_IDS: tuple[str, ...] = (
    "tests",
    "restore-init",
    "restore",
    "build",
    "nuget-audit",
    "scans",
    "smoke",
    "backup-compat",
)


@dataclass
class GateStep:
    id: str
    title: str
    script_name: str
    script: Path
    arguments: list[str]
    after: tuple[str, ...]
    step_class: str
    required: tuple[Path, ...]
    validator: Callable[[], str | None] | None
    deadline_seconds: int
    status: str = "pending"
    marker: Path | None = None
    evidence: dict[str, Any] = field(default_factory=dict)
    handle: Any = None
    log_path: Path | None = None
    start_utc: str | None = None
    end_utc: str | None = None
    seconds: float | None = None
    exit_code: int | None = None
    note: str | None = None
    started_monotonic: float | None = None
    timed_out_at_monotonic: float | None = None
    killed: bool = False


class GateProcessHandle:
    """Child process wrapper with exclusive log file and full process-tree kill."""

    def __init__(self, cmd: Sequence[str], log_path: Path, env: Mapping[str, str] | None = None) -> None:
        log_path.parent.mkdir(parents=True, exist_ok=True)
        self._lock = threading.Lock()
        self._closed = False
        self._log = log_path.open("x", encoding="utf-8", newline="\n")
        kwargs: dict[str, Any] = {
            "stdin": subprocess.DEVNULL,
            "stdout": subprocess.PIPE,
            "stderr": subprocess.PIPE,
            "shell": False,
            "env": dict(env) if env is not None else None,
        }
        if os.name == "nt":
            if rc.CREATE_NO_WINDOW:
                kwargs["creationflags"] = rc.CREATE_NO_WINDOW
        else:
            kwargs["start_new_session"] = True
        try:
            self.proc = subprocess.Popen([str(a) for a in cmd], **kwargs)
        except Exception:
            self._log.close()
            raise
        self._pumps = [
            threading.Thread(target=self._pump, args=(self.proc.stdout,), daemon=True),
            threading.Thread(target=self._pump, args=(self.proc.stderr,), daemon=True),
        ]
        for thread in self._pumps:
            thread.start()

    def _pump(self, stream: Any) -> None:
        write_failed = False
        try:
            for raw_line in iter(stream.readline, b""):
                line = rc.decode_text_output(raw_line)
                with self._lock:
                    if self._closed or write_failed:
                        continue
                    try:
                        self._log.write(line)
                        self._log.flush()
                    except OSError:
                        write_failed = True
                        try:
                            self._log.write("PC_GATE_LOG_WRITE_FAILED: later output of this step was not recorded\n")
                            self._log.flush()
                        except OSError:
                            pass
        except (OSError, ValueError):
            pass

    def kill(self, note: str) -> bool:
        with self._lock:
            if not self._closed:
                try:
                    self._log.write(note + "\n")
                    self._log.flush()
                except OSError:
                    pass
        return rc.kill_process_tree(self.proc, grace_seconds=5.0)

    @property
    def is_done(self) -> bool:
        return self.proc.poll() is not None and all(not t.is_alive() for t in self._pumps)

    @property
    def exit_code(self) -> int:
        return int(self.proc.returncode if self.proc.returncode is not None else rc.EXIT_ERROR)

    def dispose(self) -> None:
        with self._lock:
            self._closed = True
            try:
                self._log.close()
            except OSError:
                pass
        for thread, stream in ((self._pumps[0], self.proc.stdout), (self._pumps[1], self.proc.stderr)):
            if not thread.is_alive() and stream is not None:
                try:
                    stream.close()
                except OSError:
                    pass


@dataclass(frozen=True)
class LocalGatesOptions:
    bundle: str | Path
    expected_revision: str
    serial: bool = False
    max_parallel: int = 3
    parallel_runtime_checks: bool = False
    ignore_unfixed: bool = False
    cpus: int | None = None
    max_threads: int | None = None
    build_max_cpu_count: int | None = None
    timeout_seconds: int | None = None
    wsl_distribution: str | None = None
    build_volume: str | None = None
    nuget_volume: str | None = None
    summary_json: str | None = None
    restore_timeout_seconds: int | None = None
    fingerprint_wait_seconds: int = 300
    child_dry_run: bool = False
    step_deadline_seconds: dict[str, int] | None = None
    poll_seconds: float = 0.5
    skip_host_preflight: bool = False


@dataclass(frozen=True)
class LocalGatesPlan:
    options: LocalGatesOptions
    bundle_path: Path
    private_path: Path
    gates_dir: Path
    fingerprint_file: Path
    config: dict[str, Any]
    version: str
    mode: str
    max_parallel: int
    step_deadlines: dict[str, int]
    steps: list[GateStep]
    preflight_problems: list[str]
    repo_root: Path


def _json_or_none(path: Path) -> Any:
    try:
        return json.loads(path.read_text(encoding="utf-8-sig"))
    except (OSError, UnicodeError, ValueError):
        return None


def _get_result_markers(gates_dir: Path, step_id: str) -> list[Path]:
    if not gates_dir.is_dir():
        return []
    pattern = re.compile(rf"^{re.escape(step_id)}(\.\d+)?\.result\.json$")
    return [p for p in gates_dir.iterdir() if p.is_file() and pattern.fullmatch(p.name)]


def _marker_sort_key(path: Path) -> int:
    match = MARKER_SUFFIX_RE.search(path.name)
    return int(match.group(1)) if match else 1


def classify_step_evidence(gates_dir: Path, step: GateStep) -> dict[str, Any]:
    present = [p for p in step.required if p.exists()]
    missing = [p for p in step.required if not p.exists()]
    if not step.required:
        ok = [p for p in _get_result_markers(gates_dir, step.id) if (_json_or_none(p) or {}).get("exitCode") == 0]
        return {"state": "complete" if ok else "none", "present": ok, "missing": [], "problem": None}
    if not present:
        return {"state": "none", "present": [], "missing": missing, "problem": None}
    if missing:
        return {"state": "partial", "present": present, "missing": missing, "problem": "some evidence files are missing"}
    problem = step.validator() if step.validator else None
    markers = sorted(_get_result_markers(gates_dir, step.id), key=_marker_sort_key)
    latest = markers[-1] if markers else None
    if not problem and latest is not None and (_json_or_none(latest) or {}).get("exitCode") != 0:
        problem = "the latest run of this step failed (gates/*.result.json)"
    if problem:
        return {"state": "invalid", "present": present, "missing": [], "problem": str(problem)}
    return {"state": "complete", "present": present, "missing": [], "problem": None}


def _unique_log_name(gates_dir: Path, step_id: str) -> tuple[Path, Path]:
    n = 1
    while True:
        suffix = "" if n == 1 else f".{n}"
        log_path = gates_dir / f"{step_id}{suffix}.log"
        marker_path = gates_dir / f"{step_id}{suffix}.result.json"
        if not log_path.exists() and not marker_path.exists():
            return log_path, marker_path
        n += 1


def _format_cmd(step: GateStep, *, with_dry_run: bool = False) -> str:
    parts = [sys.executable, "-B", str(step.script), *step.arguments]
    if with_dry_run:
        parts.append("--dry-run")
    return " ".join(f"'{p}'" if re.search(r"\s", p) else p for p in parts)


def plan_local_gates(
    options: LocalGatesOptions,
    *,
    repo_root: Path | None = None,
) -> LocalGatesPlan:
    rc.assert_revision(options.expected_revision, "ExpectedRevision")
    if not (1 <= options.max_parallel <= 8):
        raise rc.ReleaseError("MaxParallel must be between 1 and 8.")
    if not (1 <= options.fingerprint_wait_seconds <= 3600):
        raise rc.ReleaseError("FingerprintWaitSeconds must be between 1 and 3600.")
    if options.timeout_seconds is not None and not (60 <= options.timeout_seconds <= 86400):
        raise rc.ReleaseError("TimeoutSeconds must be between 60 and 86400.")
    if options.restore_timeout_seconds is not None and not (30 <= options.restore_timeout_seconds <= 3600):
        raise rc.ReleaseError("RestoreTimeoutSeconds must be between 30 and 3600.")
    for label, val in (
        ("Cpus", options.cpus),
        ("MaxThreads", options.max_threads),
        ("BuildMaxCpuCount", options.build_max_cpu_count),
    ):
        if val is not None and not (1 <= val <= 64):
            raise rc.ReleaseError(f"{label} must be between 1 and 64.")
    for label, sval in (
        ("WslDistribution", options.wsl_distribution),
        ("BuildVolume", options.build_volume),
        ("NugetVolume", options.nuget_volume),
    ):
        if sval is not None and not rc.WSL_DISTRO_RE.fullmatch(sval):
            raise rc.ReleaseError(f"Invalid {label}: {sval!r}")

    raw_bundle = str(options.bundle)
    if not os.path.isabs(raw_bundle) and not rc.WINDOWS_DRIVE_RE.fullmatch(raw_bundle):
        raise rc.ReleaseError(
            "-Bundle/--bundle must be a full path, for example D:\\Projects\\PremiereCalendar\\artifacts\\release\\1.2.20."
        )
    bundle_path = Path(os.path.abspath(raw_bundle)).resolve(strict=False)
    private_path = Path(f"{bundle_path}.private")
    config_path = bundle_path / "release-config.json"
    if not config_path.is_file():
        raise rc.ReleaseError(f"release-config.json is missing; run initialize_release.py first: {config_path}")
    config = rc.read_json(config_path)
    if config.get("schema") != 1:
        raise rc.ReleaseError(f"Unsupported release-config.json schema: {config.get('schema')}")
    v = str(config["version"])
    gates_dir = bundle_path / "gates"
    fp_file = bundle_path / "tested-source-fingerprints.json"
    rev = options.expected_revision

    deadlines: dict[str, int] = {
        "tests": (options.timeout_seconds + 900) if options.timeout_seconds is not None else 5400,
        "restore-init": 900,
        "restore": (options.restore_timeout_seconds + 600) if options.restore_timeout_seconds is not None else 3600,
        "build": 3600,
        "nuget-audit": 1200,
        "scans": 3600,
        "smoke": 1800,
        "backup-compat": 1800,
    }
    for key, raw_val in (options.step_deadline_seconds or {}).items():
        if key not in deadlines:
            raise rc.ReleaseError(
                f"StepDeadlineSeconds names an unknown step '{key}'. Known: {', '.join(deadlines)}."
            )
        if not isinstance(raw_val, int) or isinstance(raw_val, bool) or not (1 <= raw_val <= 86400):
            raise rc.ReleaseError(f"StepDeadlineSeconds for '{key}' must be 1-86400 seconds.")
        deadlines[key] = raw_val

    b = ["--bundle", str(bundle_path)]
    test_args = [*b, "--expected-revision", rev]
    if options.cpus is not None:
        test_args.extend(["--cpus", str(options.cpus)])
    if options.max_threads is not None:
        test_args.extend(["--max-threads", str(options.max_threads)])
    if options.build_max_cpu_count is not None:
        test_args.extend(["--build-max-cpu-count", str(options.build_max_cpu_count)])
    if options.timeout_seconds is not None:
        test_args.extend(["--timeout-seconds", str(options.timeout_seconds)])
    if options.wsl_distribution is not None:
        test_args.extend(["--wsl-distribution", options.wsl_distribution])
    if options.build_volume is not None:
        test_args.extend(["--build-volume", options.build_volume])
    if options.nuget_volume is not None:
        test_args.extend(["--nuget-volume", options.nuget_volume])
    if options.summary_json is not None:
        test_args.extend(["--summary-json", options.summary_json])

    restore_args = list(b)
    if options.restore_timeout_seconds is not None:
        restore_args.extend(["--timeout-seconds", str(options.restore_timeout_seconds)])
    scan_args = [*b, "--ignore-unfixed"] if options.ignore_unfixed else list(b)

    def validate_tests() -> str | None:
        raw_rows = _json_or_none(bundle_path / "test-summary.json")
        rows = raw_rows if isinstance(raw_rows, list) else ([] if raw_rows is None else [raw_rows])
        receipt = _json_or_none(bundle_path / "test-run.json")
        if not rows or any(int(r.get("failed", 0)) != 0 or int(r.get("passed", 0)) < 1 for r in rows):
            return "test-summary.json records failures or no passed cases"
        suites = {r.get("suite") for r in rows}
        if any(s not in suites for s in ("unit", "component", "integration")):
            return "test-summary.json lacks one of the unit, component and integration suites"
        if not receipt or receipt.get("sourceRevision") != rev or any(r.get("sourceRevision") != rev for r in rows):
            return "the test evidence belongs to another source revision"
        if "postgresImage" in config and (receipt.get("resources") or {}).get("postgresImage") != config["postgresImage"]:
            return "the tests ran on another PostgreSQL image than this bundle requires"
        return None

    def validate_restore() -> str | None:
        p = _json_or_none(bundle_path / "backup-restore.json")
        if not p or p.get("restoreExitCode") != 0 or p.get("timedOut") or p.get("inputPipeFailed"):
            return "backup-restore.json records a failed restore"
        return None

    def validate_build() -> str | None:
        m = _json_or_none(bundle_path / "build-metadata.json")
        if not m or m.get("sourceRevision") != rev:
            return "build-metadata.json belongs to another source revision"
        if not fp_file.is_file() or m.get("testedSourceFingerprintsSha256") != rc.get_file_sha256(fp_file):
            return "the build is not bound to the tested source fingerprints"
        return None

    def validate_nuget() -> str | None:
        log_path = bundle_path / "release-nuget-audit.log"
        text = log_path.read_text(encoding="utf-8-sig", errors="replace")
        if not rc.NO_VULNERABLE_PACKAGES_RE.search(text):
            return 'release-nuget-audit.log does not report "has no vulnerable packages"'
        if rc.NU_WARNING_RE.search(text):
            return "release-nuget-audit.log reports NU1900-NU1905"
        return None

    def validate_scans() -> str | None:
        s = _json_or_none(bundle_path / f"release-{v}-scan-summary.json")
        if not s or s.get("allChecksPass") is not True:
            return f"release-{v}-scan-summary.json does not record allChecksPass"
        return None

    def validate_smoke() -> str | None:
        h = _json_or_none(bundle_path / "smoke-health.json")
        d = _json_or_none(bundle_path / "smoke-database-verify.json")
        c = _json_or_none(bundle_path / "smoke-downgrade-command.json")
        if (
            not isinstance(h, dict)
            or not isinstance(d, dict)
            or not isinstance(c, dict)
            or h.get("sourceRevision") != rev
            or (h.get("database") or {}).get("healthy") is not True
            or d.get("IsHealthy") is not True
            or c.get("Success") is not True
        ):
            return "the smoke evidence records another revision, an unhealthy database or a failed command"
        return None

    def validate_compat() -> str | None:
        r = _json_or_none(bundle_path / "schema-backup-compatibility.json")
        if not isinstance(r, dict) or r.get("allChecksPass") is not True:
            return "schema-backup-compatibility.json is unreadable or records failed checks"
        return None

    steps = [
        GateStep(
            id="tests",
            title="invoke_release_tests (unit, component, integration)",
            script_name="invoke_release_tests.py",
            script=_RELEASE_DIR / "invoke_release_tests.py",
            arguments=test_args,
            after=(),
            step_class="cpu",
            required=(
                fp_file,
                bundle_path / "test-run.log",
                bundle_path / "test-run.json",
                bundle_path / "test-summary.json",
                bundle_path / "tests",
            ),
            validator=validate_tests,
            deadline_seconds=deadlines["tests"],
        ),
        GateStep(
            id="restore-init",
            title="initialize_restore_check (isolated PostgreSQL)",
            script_name="initialize_restore_check.py",
            script=_RELEASE_DIR / "initialize_restore_check.py",
            arguments=list(b),
            after=(),
            step_class="io",
            required=(),
            validator=None,
            deadline_seconds=deadlines["restore-init"],
        ),
        GateStep(
            id="restore",
            title="restore_backup (fresh dump into the isolated database)",
            script_name="restore_backup.py",
            script=_RELEASE_DIR / "restore_backup.py",
            arguments=restore_args,
            after=("restore-init",),
            step_class="io",
            required=(bundle_path / "backup-restore.json", private_path / "backup-restore.json"),
            validator=validate_restore,
            deadline_seconds=deadlines["restore"],
        ),
        GateStep(
            id="build",
            title="build_image (exact source archive, docker save)",
            script_name="build_image.py",
            script=_RELEASE_DIR / "build_image.py",
            arguments=[*b, "--expected-revision", rev],
            after=(),
            step_class="io",
            required=(
                bundle_path / f"source-{v}.tar",
                bundle_path / "source-archive-verification.json",
                bundle_path / f"premierecalendar-{v}.tar",
                bundle_path / "build.log",
                bundle_path / "build-metadata.json",
            ),
            validator=validate_build,
            deadline_seconds=deadlines["build"],
        ),
        GateStep(
            id="nuget-audit",
            title="invoke_nuget_audit",
            script_name="invoke_nuget_audit.py",
            script=_RELEASE_DIR / "invoke_nuget_audit.py",
            arguments=list(b),
            after=("build",),
            step_class="io",
            required=(bundle_path / "release-nuget-audit.log",),
            validator=validate_nuget,
            deadline_seconds=deadlines["nuget-audit"],
        ),
        GateStep(
            id="scans",
            title="invoke_scans (Trivy, Syft SBOM, archive audit)",
            script_name="invoke_scans.py",
            script=_RELEASE_DIR / "invoke_scans.py",
            arguments=scan_args,
            after=("nuget-audit",),
            step_class="io",
            required=(
                bundle_path / f"release-{v}-trivy.json",
                bundle_path / f"release-{v}-sbom.cdx.json",
                bundle_path / f"release-{v}-audit.json",
                bundle_path / f"release-{v}-scan-summary.json",
                bundle_path / f"release-{v}-scanners.json",
                bundle_path / "release-trivy.log",
                bundle_path / "release-syft.log",
                bundle_path / f"release-{v}-trivy-db-metadata.json",
                private_path / "image-inspect.json",
            ),
            validator=validate_scans,
            deadline_seconds=deadlines["scans"],
        ),
        GateStep(
            id="smoke",
            title="invoke_smoke (exact image, hardened runtime)",
            script_name="invoke_smoke.py",
            script=_RELEASE_DIR / "invoke_smoke.py",
            arguments=list(b),
            after=("build",),
            step_class="timing",
            required=tuple(
                bundle_path / name
                for name in (
                    "smoke-health.json",
                    "smoke-assets.json",
                    "smoke-zoneinfo.log",
                    "smoke-timezone-probe.log",
                    "smoke-runtime.log",
                    "smoke-nightly-planner.log",
                    "smoke-security.log",
                    "smoke-logfiles.log",
                    "smoke-downgrade-command.json",
                    "smoke-database-verify.json",
                    "smoke-timezone-probe",
                )
            ),
            validator=validate_smoke,
            deadline_seconds=deadlines["smoke"],
        ),
        GateStep(
            id="backup-compat",
            title="test_backup_compatibility (candidate on the restored backup)",
            script_name="test_backup_compatibility.py",
            script=_RELEASE_DIR / "test_backup_compatibility.py",
            arguments=list(b),
            after=("build", "restore"),
            step_class="timing",
            required=tuple(
                bundle_path / name
                for name in (
                    "backup-schema-before.txt",
                    "backup-schema-after.txt",
                    "backup-compat-health.json",
                    "backup-compat-image.json",
                    "schema-backup-compatibility.json",
                    "backup-compat-security.txt",
                )
            ),
            validator=validate_compat,
            deadline_seconds=deadlines["backup-compat"],
        ),
    ]

    by_id = {s.id: s for s in steps}
    for s in steps:
        s.evidence = classify_step_evidence(gates_dir, s)
    if by_id["restore-init"].evidence["state"] == "none" and by_id["restore"].evidence["state"] == "complete":
        by_id["restore-init"].evidence = {"state": "complete", "present": [], "missing": [], "problem": None}

    for s in steps:
        state = s.evidence["state"]
        if state == "complete":
            s.status = "skipped"
            s.note = "complete evidence already exists"
        elif state == "none":
            s.status = "pending"
        else:
            s.status = "refused"

    preflight: list[str] = []
    backup_summary = private_path / "backup-summary.json"
    restore_needed = any(by_id[sid].status == "pending" for sid in ("restore-init", "restore"))
    if restore_needed and not backup_summary.is_file():
        preflight.append(f"prepare_release.py has not produced the backup summary the restore needs: {backup_summary}")

    return LocalGatesPlan(
        options=options,
        bundle_path=bundle_path,
        private_path=private_path,
        gates_dir=gates_dir,
        fingerprint_file=fp_file,
        config=config,
        version=v,
        mode="serial" if options.serial else "parallel",
        max_parallel=1 if options.serial else options.max_parallel,
        step_deadlines=deadlines,
        steps=steps,
        preflight_problems=preflight,
        repo_root=(repo_root or _REPO_ROOT).resolve(),
    )


def format_gates_plan(plan: LocalGatesPlan) -> str:
    lines = [
        f"Local release gates for {plan.config['bundleName']} "
        f"(version {plan.version}, revision {plan.options.expected_revision})",
        f"Mode: {plan.mode} (max {plan.max_parallel} concurrent step{'s' if plan.max_parallel != 1 else ''})"
        + ("; smoke and backup-compat may overlap" if plan.options.parallel_runtime_checks and not plan.options.serial else ""),
        "Steps in start-priority order:",
    ]
    for idx, s in enumerate(plan.steps, start=1):
        after = "after " + ", ".join(s.after) if s.after else "no dependency"
        state = s.evidence["state"]
        if state == "complete":
            state_label = "SKIP (complete evidence)"
        elif state == "none":
            state_label = "run"
        else:
            miss = ", ".join(p.name for p in s.evidence["missing"])
            prob = s.evidence["problem"] or ""
            state_label = f"REFUSE ({state}: {miss}{prob})"
        lines.append(f"  {idx}. {s.id:<14} [{s.step_class}] {after}; {state_label}")
        lines.append(f"       {_format_cmd(s)}")
    dl = ", ".join(f"{k}={v}" for k, v in plan.step_deadlines.items())
    lines.append(f"Step deadlines (s): {dl}")
    lines.append(f"Logs: {plan.gates_dir / '<step>.log'}; timings: {plan.gates_dir / 'stage-timings.json'}")
    for p in plan.preflight_problems:
        lines.append(f"WARNING: {p}")
    return "\n".join(lines)


def apply_local_gates(
    plan: LocalGatesPlan,
    *,
    step_runner: Callable[[GateStep], Any] | None = None,
    session: rc.ReleaseSession | None = None,
) -> tuple[int, dict[str, Any]]:
    opts = plan.options
    if not opts.skip_host_preflight:
        if os.name != "nt":
            raise rc.ReleasePrerequisiteError(
                "Executing the local gates requires the Windows builder with the WSL Docker engine; "
                "use --dry-run on this host."
            )
        sess = session or rc.ReleaseSession(repo_root=plan.repo_root)
        head = rc.invoke_git(sess, ["rev-parse", "HEAD"], repo_root=plan.repo_root).stdout.strip()
        if head != opts.expected_revision:
            raise rc.ReleaseError(
                f"HEAD ({head}) differs from the expected release commit ({opts.expected_revision}); nothing was started."
            )
        status = rc.invoke_git(sess, ["status", "--porcelain", "--untracked-files=no"], repo_root=plan.repo_root).stdout
        if any(line.strip() for line in status.splitlines()):
            raise rc.ReleaseError("Tracked files must be clean before the gates run; nothing was started.")

    problems = list(plan.preflight_problems)
    for s in plan.steps:
        if s.status == "refused":
            detail = (
                "missing: " + ", ".join(p.name for p in s.evidence["missing"])
                if s.evidence["missing"]
                else str(s.evidence["problem"])
            )
            problems.append(
                f"{s.id}: {s.evidence['state']} evidence ({detail}). A step that wrote partial or failed "
                "evidence is never re-run; create a new bundle (--bundle-name <version>-candidate2) and "
                "a new --resource-prefix."
            )
    if problems:
        for p in problems:
            print(f"REFUSED: {p}", file=sys.stderr)
        return rc.EXIT_USAGE, {"refused": True, "problems": problems}

    plan.gates_dir.mkdir(parents=True, exist_ok=True)
    by_id = {s.id: s for s in plan.steps}
    env_override = dict(os.environ)
    if opts.wsl_distribution is not None:
        env_override["PREMIERE_RELEASE_WSL_DISTRIBUTION"] = opts.wsl_distribution

    def default_runner(step: GateStep) -> GateProcessHandle:
        assert step.log_path is not None
        return GateProcessHandle([sys.executable, "-B", str(step.script), *step.arguments], step.log_path, env=env_override)

    runner = step_runner or default_runner
    wall_start = time.monotonic()
    run_started_utc = rc.utc_now_iso()
    failed: GateStep | None = None
    fatal: str | None = None
    fp_wait_start: float | None = None

    def fingerprints_ready() -> bool:
        if by_id["tests"].status in ("passed", "skipped"):
            return True
        if not plan.fingerprint_file.is_file():
            return False
        return _json_or_none(plan.fingerprint_file) is not None

    def can_start(step: GateStep, running: Sequence[GateStep]) -> bool:
        if len(running) >= plan.max_parallel:
            return False
        if any(by_id[d].status not in ("passed", "skipped") for d in step.after):
            return False
        if step.id == "build" and not fingerprints_ready():
            return False
        classes = {r.step_class for r in running}
        running_ids = {r.id for r in running}
        if step.step_class == "cpu" and "timing" in classes:
            return False
        if step.step_class == "timing":
            if "cpu" in classes:
                return False
            if not opts.parallel_runtime_checks and "timing" in classes:
                return False
            if any(s.step_class == "cpu" and s.status == "pending" for s in plan.steps):
                return False
            if "scans" in running_ids or "restore" in running_ids:
                return False
        if step.id in ("scans", "restore") and "timing" in classes:
            return False
        return True

    def complete_step(step: GateStep) -> None:
        assert step.started_monotonic is not None and step.marker is not None and step.log_path is not None
        step.end_utc = rc.utc_now_iso()
        step.seconds = round(time.monotonic() - step.started_monotonic, 3)
        step.exit_code = rc.EXIT_TIMEOUT if step.timed_out_at_monotonic is not None else int(step.handle.exit_code)
        if hasattr(step.handle, "dispose"):
            step.handle.dispose()
        step.status = "passed" if step.exit_code == 0 else "failed"
        if step.timed_out_at_monotonic is not None:
            kill_note = (
                "the process tree was killed" if step.killed else "the process tree could NOT be confirmed stopped"
            )
            step.note = (
                f"exceeded its deadline of {step.deadline_seconds} s; {kill_note}; "
                f"Docker cleanup unconfirmed (resource prefix {plan.config['resourcePrefix']})"
            )
        record = {
            "step": step.id,
            "exitCode": step.exit_code,
            "deadlineSeconds": step.deadline_seconds,
            "timedOut": step.timed_out_at_monotonic is not None,
            "startUtc": step.start_utc,
            "endUtc": step.end_utc,
            "seconds": step.seconds,
            "log": step.log_path.name,
        }
        rc.write_new_json(step.marker, record)

    def stop_at_deadline(step: GateStep) -> None:
        hint = (
            f"Docker cleanup is unconfirmed: inspect resources of '{plan.config['resourcePrefix']}' "
            f"(docker ps -a --filter name={plan.config['resourcePrefix']}; test runs also carry "
            "--filter label=premierecalendar.test) and remove them by exact ID."
        )
        message = (
            f"Gate step '{step.id}' exceeded its deadline of {step.deadline_seconds} s; "
            f"killing its process tree. {hint}"
        )
        step.timed_out_at_monotonic = time.monotonic()
        killed = False
        kill_fn = getattr(step.handle, "kill", None)
        if callable(kill_fn):
            try:
                killed = bool(kill_fn(f"PC_GATE_DEADLINE {message}"))
            except Exception as exc:
                sys.stderr.write(f"Could not stop step '{step.id}': {exc}\n")
        step.killed = killed

    try:
        while True:
            running = [s for s in plan.steps if s.status == "running"]
            for s in running:
                assert s.started_monotonic is not None
                if (
                    s.timed_out_at_monotonic is None
                    and not s.handle.is_done
                    and (time.monotonic() - s.started_monotonic) > s.deadline_seconds
                ):
                    stop_at_deadline(s)
                if s.handle.is_done or (
                    s.timed_out_at_monotonic is not None and (time.monotonic() - s.timed_out_at_monotonic) > 30.0
                ):
                    complete_step(s)
                    if s.status == "failed" and failed is None:
                        failed = s

            running = [s for s in plan.steps if s.status == "running"]
            if failed is None and fatal is None:
                for s in [s for s in plan.steps if s.status == "pending"]:
                    if not can_start(s, running):
                        continue
                    s.log_path, s.marker = _unique_log_name(plan.gates_dir, s.id)
                    s.start_utc = rc.utc_now_iso()
                    s.started_monotonic = time.monotonic()
                    s.handle = runner(s)
                    s.status = "running"
                    running.append(s)
                    if len(running) >= plan.max_parallel:
                        break
                if by_id["build"].status == "pending" and by_id["tests"].status == "running" and not fingerprints_ready():
                    if fp_wait_start is None:
                        fp_wait_start = time.monotonic()
                    elif (time.monotonic() - fp_wait_start) > opts.fingerprint_wait_seconds:
                        fatal = (
                            f"tested-source-fingerprints.json did not appear within {opts.fingerprint_wait_seconds} s; "
                            "build_image.py was not started (it must bind the tested bytes)."
                        )

            if not running:
                pending = [s for s in plan.steps if s.status == "pending"]
                if not pending or failed is not None or fatal is not None:
                    break
                if not any(can_start(s, []) for s in pending):
                    fatal = (
                        "No pending step can start (unsatisfied dependency); this is a scheduler error: "
                        + ", ".join(s.id for s in pending)
                    )
                    break
            time.sleep(opts.poll_seconds)
    finally:
        wall_seconds = round(time.monotonic() - wall_start, 3)
        finished_utc = rc.utc_now_iso()
        for s in plan.steps:
            if s.status == "running":
                s.status = "abandoned-running"
            elif s.status == "pending":
                s.status = "not-started"

        memo: dict[str, float] = {}

        def path_seconds(step: GateStep) -> float:
            if step.id in memo:
                return memo[step.id]
            dep_max = max((path_seconds(by_id[d]) for d in step.after), default=0.0)
            memo[step.id] = dep_max + float(step.seconds or 0.0)
            return memo[step.id]

        critical = round(max((path_seconds(s) for s in plan.steps), default=0.0), 3)
        sum_secs = round(sum(float(s.seconds or 0.0) for s in plan.steps), 3)
        succeeded = (
            failed is None
            and fatal is None
            and all(s.status in ("passed", "skipped") for s in plan.steps)
        )
        timings: dict[str, Any] = {
            "schema": 1,
            "bundle": plan.config["bundleName"],
            "version": plan.version,
            "expectedRevision": opts.expected_revision,
            "mode": plan.mode,
            "maxParallel": plan.max_parallel,
            "parallelRuntimeChecks": bool(opts.parallel_runtime_checks),
            "startedUtc": run_started_utc,
            "finishedUtc": finished_utc,
            "wallSeconds": wall_seconds,
            "sumOfStepSeconds": sum_secs,
            "criticalPathSeconds": critical,
            "concurrencySavingSeconds": round(sum_secs - wall_seconds, 3),
            "succeeded": succeeded,
            "failedStep": failed.id if failed else None,
            "error": fatal,
            "steps": [
                {
                    "id": s.id,
                    "script": s.script_name,
                    "class": s.step_class,
                    "status": s.status,
                    "note": s.note,
                    "deadlineSeconds": s.deadline_seconds,
                    "startUtc": s.start_utc,
                    "endUtc": s.end_utc,
                    "seconds": s.seconds,
                    "exitCode": s.exit_code,
                    "log": s.log_path.name if s.log_path else None,
                }
                for s in plan.steps
            ],
        }
        n = 1
        while True:
            name = "stage-timings.json" if n == 1 else f"stage-timings.{n}.json"
            timing_path = plan.gates_dir / name
            if not timing_path.exists():
                break
            n += 1
        rc.write_new_json(timing_path, timings)
        if failed is not None or fatal is not None:
            print(
                "Evidence present after the stop (nothing was retried; a failed step that wrote evidence needs a new bundle):",
                file=sys.stderr,
            )
            for s in plan.steps:
                ev = classify_step_evidence(plan.gates_dir, s)
                present = ", ".join(p.name for p in ev["present"])
                suffix = f" ({present})" if present else ""
                print(f"  {s.id:<14} {ev['state']}{suffix}", file=sys.stderr)

    if failed is not None:
        return rc.EXIT_ERROR, timings
    if fatal is not None:
        return rc.EXIT_ERROR, timings
    return rc.EXIT_OK, timings


def _parse_step_deadline(item: str) -> tuple[str, int]:
    if "=" not in item:
        raise argparse.ArgumentTypeError("Use STEP=SECONDS, for example tests=9000.")
    key, raw = item.split("=", 1)
    try:
        return key.strip(), int(raw.strip())
    except ValueError as exc:
        raise argparse.ArgumentTypeError(f"Invalid seconds value in '{item}'.") from exc


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Orchestrate local release gates (steps 2-7).")
    parser.add_argument("--bundle", required=True)
    parser.add_argument("--expected-revision", required=True)
    parser.add_argument("--serial", action="store_true")
    parser.add_argument("--max-parallel", type=int, default=3)
    parser.add_argument("--parallel-runtime-checks", action="store_true")
    parser.add_argument("--ignore-unfixed", action="store_true")
    parser.add_argument("--cpus", type=int, default=None)
    parser.add_argument("--max-threads", type=int, default=None)
    parser.add_argument("--build-max-cpu-count", type=int, default=None)
    parser.add_argument("--timeout-seconds", type=int, default=None)
    parser.add_argument("--wsl-distribution", default=None)
    parser.add_argument("--build-volume", default=None)
    parser.add_argument("--nuget-volume", default=None)
    parser.add_argument("--summary-json", default=None)
    parser.add_argument("--restore-timeout-seconds", type=int, default=None)
    parser.add_argument("--fingerprint-wait-seconds", type=int, default=300)
    parser.add_argument("--step-deadline", action="append", type=_parse_step_deadline, default=[])
    parser.add_argument("--child-dry-run", "--child-what-if", dest="child_dry_run", action="store_true")
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true")
    parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    opts = LocalGatesOptions(
        bundle=args.bundle,
        expected_revision=args.expected_revision,
        serial=args.serial,
        max_parallel=args.max_parallel,
        parallel_runtime_checks=args.parallel_runtime_checks,
        ignore_unfixed=args.ignore_unfixed,
        cpus=args.cpus,
        max_threads=args.max_threads,
        build_max_cpu_count=args.build_max_cpu_count,
        timeout_seconds=args.timeout_seconds,
        wsl_distribution=args.wsl_distribution,
        build_volume=args.build_volume,
        nuget_volume=args.nuget_volume,
        summary_json=args.summary_json,
        restore_timeout_seconds=args.restore_timeout_seconds,
        fingerprint_wait_seconds=args.fingerprint_wait_seconds,
        step_deadline_seconds=dict(args.step_deadline),
        child_dry_run=args.child_dry_run,
    )
    try:
        plan = plan_local_gates(opts)
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_USAGE

    if args.dry_run or args.child_dry_run:
        if args.json:
            print(
                json.dumps(
                    {
                        "dryRun": True,
                        "mode": plan.mode,
                        "maxParallel": plan.max_parallel,
                        "stepDeadlines": plan.step_deadlines,
                        "steps": [
                            {
                                "id": s.id,
                                "script": s.script_name,
                                "class": s.step_class,
                                "after": list(s.after),
                                "state": s.evidence["state"],
                                "command": _format_cmd(s),
                            }
                            for s in plan.steps
                        ],
                        "warnings": plan.preflight_problems,
                    },
                    indent=2,
                )
            )
        else:
            print(format_gates_plan(plan))
        if args.child_dry_run:
            for s in plan.steps:
                res = rc.run_subprocess_with_tree_kill(
                    [sys.executable, "-B", str(s.script), *s.arguments, "--dry-run"],
                    timeout_seconds=60.0,
                )
                if res.returncode != 0:
                    print(
                        f"Child --dry-run failed for {s.script_name} (exit {res.returncode}): {res.stderr.strip()}",
                        file=sys.stderr,
                    )
                    return rc.EXIT_ERROR
        return rc.EXIT_OK

    try:
        code, result = apply_local_gates(plan)
    except rc.ReleasePrerequisiteError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_MISSING
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_ERROR

    if args.json:
        print(json.dumps(result, indent=2))
    elif code == rc.EXIT_OK:
        print(
            "All local gates passed. Next: load_image.py, deploy_release.py, verify_release.py, close_release.py."
        )
    elif result.get("failedStep"):
        print(f"ERROR: gate step '{result['failedStep']}' failed.", file=sys.stderr)
    elif result.get("error"):
        print(f"ERROR: {result['error']}", file=sys.stderr)
    return code


if __name__ == "__main__":
    raise SystemExit(main())
