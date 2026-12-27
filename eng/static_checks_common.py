"""Shared check table, runner, change classifier, and test impact selector.

Python equivalent of eng/StaticChecks.Common.ps1. Works without WSL, Docker,
SDK, or network.
"""

from __future__ import annotations

import argparse
import concurrent.futures
import fnmatch
import json
import os
import re
import shutil
import signal
import subprocess
import sys
import threading
import time
from collections import defaultdict
from collections.abc import Callable, Mapping, Sequence
from dataclasses import dataclass
from pathlib import Path
from typing import Any

try:
    from . import python_common
except ImportError:
    _SCRIPT_DIR = str(Path(__file__).resolve().parent)
    if _SCRIPT_DIR not in sys.path:
        sys.path.insert(0, _SCRIPT_DIR)
    import python_common

CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
UI_PATH_PATTERN = r"\.(razor|css|scss|js|cshtml)$"
DOC_PATTERN = re.compile(r"(\.md$|^docs/|^LICENSE$)")
TEST_IMPACT_SUITES: tuple[str, ...] = ("Unit", "Component", "Integration")
GENERIC_TYPE_NAMES: frozenset[str] = frozenset(
    {
        "Options", "Option", "Result", "Results", "Item", "Items", "Entry", "Entries", "Context", "Settings",
        "Service", "Helper", "Helpers", "Utils", "Util", "Extensions", "Constants", "Program", "Startup",
        "Model", "Models", "Request", "Response", "Client", "Handler", "Provider", "Factory", "Store", "Cache",
        "Manager", "Base", "Node", "Key", "Value", "State", "Status", "Kind", "Type", "Data", "Info", "Layout",
        "App", "Routes", "Index", "Home", "Page", "Main", "Error", "Count", "Name", "Id", "Text", "Path", "Task",
    }
)

_INFRA_RE_APP = re.compile(
    r"^PremiereCalendar/(Program\.cs$|Hosting/|Properties/|.*\.csproj$|appsettings.*\.json$"
    r"|Components/(_Imports|App|Routes)\.razor$|.*GlobalUsings.*\.cs$)"
)
_INFRA_RE_TEST = re.compile(
    r"^tests/PremiereCalendar\.\w+Tests/(AssemblyConfiguration\.cs$|.*\.csproj$|.*GlobalUsings.*\.cs$|.*\.json$)"
)
_INFRA_RE_SHARED = re.compile(r"^tests/Shared/")
_CROSS_CUTTING_RE = re.compile(
    r"^(Dockerfile|compose\.yaml|compose\.dev\.yaml|global\.json|Directory\.Build\.props|\.dockerignore"
    r"|PremiereCalendar\.slnx)$|^tests/Directory\.Build\.props$"
)
_IRRELEVANT_RE = re.compile(
    r"(\.md$|^docs/|^LICENSE$)|^tests/[^/]+\.(ps1|py)$|^tests/fixtures/|^eng/release/"
    r"|^(\.gitignore|\.gitattributes)$|^\.github/"
)
_TYPE_DECL_RE = re.compile(
    r"(?m)^([ \t]*)(?:(?:public|internal|private|protected|file|sealed|static|abstract|partial|readonly|ref|unsafe|new)\s+)*"
    r"(?:record\s+struct|record\s+class|record|class|struct|interface|enum)\s+([A-Za-z_]\w*)([^\r\n{;=]*)"
)
_TEST_ATTR_RE = re.compile(r"(?m)^\s*\[(\w*Fact|\w*Theory)\b")
_IDENT_RE = re.compile(r"[A-Za-z_]\w*")
_TOKEN_SPLIT_RE = re.compile(r"\W+")
_TEST_PROJECT_RE = re.compile(r"^tests/PremiereCalendar\.(Unit|Component|Integration|Browser)Tests/")
_SERVICE_TEST_PROJECT_RE = re.compile(r"^tests/PremiereCalendar\.(Unit|Component|Integration)Tests/")
_UI_RE = re.compile(UI_PATH_PATTERN)


@dataclass(frozen=True)
class StaticCheck:
    name: str
    kind: str
    path: str
    args: tuple[str, ...]
    uses_python: bool
    weight: float
    group: str
    covers: tuple[str, ...]


@dataclass(frozen=True)
class StaticCheckCommand:
    name: str
    file_name: str
    arguments: tuple[str, ...]
    working_directory: Path
    weight: float
    group: str


@dataclass(frozen=True)
class StaticCheckResult:
    name: str
    status: str
    exit_code: int
    seconds: float
    log: Path


@dataclass(frozen=True)
class ChangeClassification:
    paths: tuple[str, ...]
    docs_only: bool
    run_all: bool
    static_names: tuple[str, ...]
    build_app: bool
    suites: tuple[str, ...]
    browser_needed: bool
    browser_project: bool
    reasons: tuple[str, ...]


@dataclass(frozen=True)
class FollowUpCommand:
    label: str
    file: Path
    arguments: tuple[str, ...]


@dataclass(frozen=True)
class RunnableFollowUps:
    run: tuple[FollowUpCommand, ...]
    skipped: tuple[FollowUpCommand, ...]
    lane: str


@dataclass(frozen=True)
class TypeDeclaration:
    name: str
    top_level: bool
    rest: str


@dataclass(frozen=True)
class TestImpactFile:
    path: str
    kind: str
    suite: str
    types: tuple[str, ...]
    top_types: tuple[str, ...]
    tokens: frozenset[str]
    has_tests: bool
    rest: str


@dataclass(frozen=True)
class TestImpactRow:
    suite: str
    mode: str
    classes: tuple[str, ...]
    total_classes: int
    reasons: tuple[str, ...]
    estimated_tests: int
    full_tests: int
    counts_known: bool


@dataclass(frozen=True)
class TestImpactResult:
    suites: tuple[TestImpactRow, ...]
    notes: tuple[str, ...]


def get_static_check_table() -> list[StaticCheck]:
    """Return the declared portable static check table."""
    common = r"^eng/(Harness\.Common\.ps1|Wsl\.Transport\.ps1|Python\.Common\.ps1)$"
    fixtures = r"^tests/fixtures/"
    return [
        StaticCheck(
            "Harness", "pwsh", "tests/Harness.Tests.ps1", (), False, 99, "",
            (
                r"^eng/(wsl-docker\.ps1|Test-WithPostgres\.ps1|Harness\.Common\.ps1|Wsl\.Transport\.ps1"
                r"|run-with-sdk-cache\.sh|release/Invoke-ReleaseTests\.ps1)$",
                r"^(compose\.dev\.yaml|Directory\.Build\.props)$",
                fixtures,
            ),
        ),
        StaticCheck("HarnessProcess", "pwsh", "tests/HarnessProcess.Tests.ps1", (), True, 5, "timing", (common, fixtures)),
        StaticCheck("ReleaseTransport", "pwsh", "tests/ReleaseTransport.Tests.ps1", (), True, 10, "timing", (common, r"^eng/release/", fixtures)),
        StaticCheck("HarnessCacheRoot", "pwsh", "tests/HarnessCacheRoot.Tests.ps1", (), False, 111, "", (r"^eng/(Harness\.Common\.ps1|release-targets\.json|release/)",)),
        StaticCheck("ExistingRestoreFixture", "pwsh", "tests/ExistingRestoreFixture.Tests.ps1", (), False, 28, "", (r"^eng/release/",)),
        StaticCheck("ReleaseDockerArguments", "pwsh", "tests/ReleaseDockerArguments.Tests.ps1", (), True, 3, "timing", (common, r"^eng/release/", fixtures)),
        StaticCheck("ValidationTools", "pwsh", "tests/ValidationTools.Tests.ps1", (), True, 30, "", (r"^eng/(Test-Docs|Test-ScriptSyntax|Python\.Common)\.ps1$", r"^eng/release/Invoke-Candidate\.ps1$")),
        StaticCheck("SdkCache", "pwsh", "tests/SdkCache.Tests.ps1", (), False, 10, "", (r"^eng/run-with-sdk-cache\.sh$",)),
        StaticCheck("PerformanceLogAudit", "pwsh", "tests/PerformanceLogAudit.Tests.ps1", (), False, 7, "", (r"^eng/Read-CalendarPerformance\.ps1$",)),
        StaticCheck("NativeLane", "pwsh", "tests/NativeLane.Tests.ps1", (), False, 15, "", (r"^eng/(Test-WithPostgres|Harness\.Common|StaticChecks\.Common|Invoke-Validation)\.ps1$", r"^global\.json$")),
        StaticCheck("HarnessPolicy", "pwsh", "tests/HarnessPolicy.Tests.ps1", (), False, 12, "", (r"^eng/(Test-WithPostgres|wsl-docker|Harness\.Common|StaticChecks\.Common|Invoke-Validation|Invoke-StaticChecks)\.ps1$", r"^eng/release/(Invoke-ReleaseTests|Invoke-Candidate|Invoke-LocalGates)\.ps1$", r"^AGENTS\.md$", r"^compose\.dev\.yaml$")),
        StaticCheck("ReleaseOrchestrator", "pwsh", "tests/ReleaseOrchestrator.Tests.ps1", (), False, 45, "", (r"^eng/release/",)),
        StaticCheck("ReleaseSpeed", "pwsh", "tests/ReleaseSpeed.Tests.ps1", (), True, 20, "", (r"^eng/release/", r"^Dockerfile$")),
        StaticCheck("StaticChecks", "pwsh", "tests/StaticChecks.Tests.ps1", (), True, 8, "", (r"^eng/(StaticChecks\.Common|Invoke-StaticChecks|Invoke-Validation|Python\.Common)\.ps1$",)),
        StaticCheck("ScriptSyntax", "pwsh", "eng/Test-ScriptSyntax.ps1", (), True, 5, "", (r"\.(ps1|py|sh|sql)$", r"^\.gitattributes$")),
        StaticCheck("Docs", "pwsh", "eng/Test-Docs.ps1", ("-SourceOnly",), False, 7, "", (r"\.md$", r"^docs/", r"^eng/.*\.ps1$", r"^LICENSE$")),
        StaticCheck("SourceFingerprints", "python", "tests/test_source_fingerprints.py", ("-B",), True, 38, "", (r"^eng/release/",)),
        StaticCheck("ReviewInputs", "python", "tests/test_review_inputs.py", ("-B",), True, 9, "", (r"^eng/release/",)),
        StaticCheck(
            "PyHarness", "python", "tests/test_harness.py", ("-B",), True, 99, "",
            (
                r"^eng/(wsl-docker\.ps1|Test-WithPostgres\.ps1|Harness\.Common\.ps1|Wsl\.Transport\.ps1"
                r"|run-with-sdk-cache\.sh|release/Invoke-ReleaseTests\.ps1)$",
                r"^(compose\.dev\.yaml|Directory\.Build\.props)$",
                fixtures,
            ),
        ),
        StaticCheck("PyHarnessProcess", "python", "tests/test_harness_process.py", ("-B",), True, 5, "timing", (common, fixtures)),
        StaticCheck("PyReleaseTransport", "python", "tests/test_release_transport.py", ("-B",), True, 10, "timing", (common, r"^eng/release/", fixtures)),
        StaticCheck("PyHarnessCacheRoot", "python", "tests/test_harness_cache_root.py", ("-B",), True, 111, "", (r"^eng/(Harness\.Common\.ps1|release-targets\.json|release/)",)),
        StaticCheck("PyExistingRestoreFixture", "python", "tests/test_existing_restore_fixture.py", ("-B",), True, 28, "", (r"^eng/release/",)),
        StaticCheck("PyReleaseDockerArguments", "python", "tests/test_release_docker_arguments.py", ("-B",), True, 3, "timing", (common, r"^eng/release/", fixtures)),
        StaticCheck("PyValidationTools", "python", "tests/test_validation_tools.py", ("-B",), True, 30, "", (r"^eng/(Test-Docs|Test-ScriptSyntax|Python\.Common)\.ps1$", r"^eng/release/Invoke-Candidate\.ps1$")),
        StaticCheck("PySdkCache", "python", "tests/test_sdk_cache.py", ("-B",), True, 10, "", (r"^eng/run-with-sdk-cache\.sh$",)),
        StaticCheck("PyPerformanceLogAudit", "python", "tests/test_performance_log_audit.py", ("-B",), True, 7, "", (r"^eng/Read-CalendarPerformance\.ps1$",)),
        StaticCheck("PyNativeLane", "python", "tests/test_native_lane.py", ("-B",), True, 15, "", (r"^eng/(Test-WithPostgres|Harness\.Common|StaticChecks\.Common|Invoke-Validation)\.ps1$", r"^global\.json$")),
        StaticCheck("PyHarnessPolicy", "python", "tests/test_harness_policy.py", ("-B",), True, 12, "", (r"^eng/(Test-WithPostgres|wsl-docker|Harness\.Common|StaticChecks\.Common|Invoke-Validation|Invoke-StaticChecks)\.ps1$", r"^eng/release/(Invoke-ReleaseTests|Invoke-Candidate|Invoke-LocalGates)\.ps1$", r"^AGENTS\.md$", r"^compose\.dev\.yaml$")),
        StaticCheck("PyReleaseOrchestrator", "python", "tests/test_release_orchestrator.py", ("-B",), True, 45, "", (r"^eng/release/",)),
        StaticCheck("PyReleaseSpeed", "python", "tests/test_release_speed.py", ("-B",), True, 20, "", (r"^eng/release/", r"^Dockerfile$")),
        StaticCheck("PyStaticChecks", "python", "tests/test_static_checks.py", ("-B",), True, 8, "", (r"^eng/(StaticChecks\.Common|Invoke-StaticChecks|Invoke-Validation|Python\.Common)\.ps1$",)),
        StaticCheck("GitDiffCheck", "git", "", ("diff", "--check", "HEAD"), False, 1, "", ()),
    ]


def get_pwsh_executable() -> str:
    """Locate the PowerShell 7 executable."""
    name = "pwsh.exe" if os.name == "nt" else "pwsh"
    found = shutil.which(name)
    if found:
        return found
    raise FileNotFoundError("Could not locate the pwsh executable for the static checks.")


def to_static_check_command(
    check: StaticCheck,
    root: Path,
    python_exe: str | None,
    *,
    pwsh_exe: str | None = None,
) -> StaticCheckCommand:
    """Convert a StaticCheck table row into a runnable command specification."""
    if check.kind == "pwsh":
        args = ["-NoProfile", "-NonInteractive", "-File", str(root / check.path), *check.args]
        if check.uses_python and python_exe:
            args.extend(["-PythonExecutable", python_exe])
        file_name = pwsh_exe or get_pwsh_executable()
    elif check.kind == "python":
        if not python_exe:
            raise RuntimeError(f"Check '{check.name}' needs Python 3.10 or newer; pass --python-executable.")
        file_name = python_exe
        args = [*check.args, str(root / check.path)]
    elif check.kind == "git":
        file_name = "git"
        args = ["-C", str(root), *check.args]
    else:
        raise ValueError(f"Unknown check kind '{check.kind}'.")
    return StaticCheckCommand(
        name=check.name,
        file_name=file_name,
        arguments=tuple(args),
        working_directory=root,
        weight=float(check.weight),
        group=check.group,
    )


def _split_csv_args(values: Sequence[str] | None) -> list[str]:
    if not values:
        return []
    result: list[str] = []
    for item in values:
        for part in item.split(","):
            stripped = part.strip()
            if stripped:
                result.append(stripped)
    return result


def _wildcard_match(name: str, pattern: str) -> bool:
    return fnmatch.fnmatchcase(name.lower(), pattern.lower())


def select_static_checks(
    table: Sequence[StaticCheck],
    only: Sequence[str] | None = None,
    exclude: Sequence[str] | None = None,
) -> list[StaticCheck]:
    """Filter checks by case-insensitive wildcard patterns in only/exclude."""
    selected = list(table)
    only_items = _split_csv_args(only)
    exclude_items = _split_csv_args(exclude)
    known = ", ".join(c.name for c in table)
    if only_items:
        for pat in only_items:
            if not any(_wildcard_match(c.name, pat) for c in table):
                raise ValueError(f"--only '{pat}' matches no static check. Known: {known}.")
        selected = [c for c in selected if any(_wildcard_match(c.name, pat) for pat in only_items)]
    if exclude_items:
        for pat in exclude_items:
            if not any(_wildcard_match(c.name, pat) for c in table):
                raise ValueError(f"--exclude '{pat}' matches no static check. Known: {known}.")
        selected = [c for c in selected if not any(_wildcard_match(c.name, pat) for pat in exclude_items)]
    return selected


def _kill_process_tree(proc: subprocess.Popen[Any]) -> None:
    if os.name == "nt":
        try:
            subprocess.run(
                ["taskkill", "/PID", str(proc.pid), "/T", "/F"],
                capture_output=True,
                timeout=5,
                check=False,
                creationflags=CREATE_NO_WINDOW,
                shell=False,
            )
        except (OSError, subprocess.SubprocessError):
            try:
                proc.kill()
            except OSError:
                pass
    else:
        try:
            os.killpg(proc.pid, signal.SIGTERM)
        except OSError:
            pass
        deadline = time.monotonic() + 2.0
        alive = True
        while time.monotonic() < deadline:
            try:
                os.killpg(proc.pid, 0)
            except OSError:
                alive = False
                break
            time.sleep(0.05)
        if alive:
            try:
                os.killpg(proc.pid, signal.SIGKILL)
            except OSError:
                pass


def run_single_check(
    command: StaticCheckCommand,
    log_directory: Path,
    timeout_seconds: int,
) -> StaticCheckResult:
    """Execute one static check command with bounded output drain and log capture."""
    log_path = log_directory / f"{command.name}.log"
    started = time.monotonic()
    exit_code = -1
    status = "FAIL"
    text = ""

    env = dict(os.environ)
    env["GIT_OPTIONAL_LOCKS"] = "0"
    env["GIT_TERMINAL_PROMPT"] = "0"
    popen_kwargs: dict[str, Any] = {
        "cwd": str(command.working_directory),
        "env": env,
        "stdin": subprocess.DEVNULL,
        "stdout": subprocess.PIPE,
        "stderr": subprocess.PIPE,
        "shell": False,
    }
    if CREATE_NO_WINDOW:
        popen_kwargs["creationflags"] = CREATE_NO_WINDOW
    else:
        popen_kwargs["start_new_session"] = True

    try:
        proc = subprocess.Popen([command.file_name, *command.arguments], **popen_kwargs)
    except OSError as exc:
        elapsed = round(time.monotonic() - started, 1)
        text = f"Could not run: {exc}"
        log_path.write_text(
            f"# {command.file_name} {' '.join(command.arguments)}\n# exit=-1 status=FAIL seconds={elapsed}\n{text}\n",
            encoding="utf-8",
            newline="\n",
        )
        return StaticCheckResult(command.name, "FAIL", -1, elapsed, log_path)

    stdout_chunks: list[bytes] = []
    stderr_chunks: list[bytes] = []

    def drain(stream: Any, target: list[bytes]) -> None:
        try:
            while True:
                chunk = stream.read(8192)
                if not chunk:
                    break
                target.append(chunk)
        except OSError:
            pass

    t_out = threading.Thread(target=drain, args=(proc.stdout, stdout_chunks), daemon=True)
    t_err = threading.Thread(target=drain, args=(proc.stderr, stderr_chunks), daemon=True)
    t_out.start()
    t_err.start()

    try:
        proc.wait(timeout=timeout_seconds)
        exit_code = int(proc.returncode)
        status = "PASS" if exit_code == 0 else "FAIL"
        drain_deadline = time.monotonic() + 30.0
        t_out.join(timeout=max(0.0, drain_deadline - time.monotonic()))
        t_err.join(timeout=max(0.0, drain_deadline - time.monotonic()))
        if t_out.is_alive() or t_err.is_alive():
            status = "FAIL"
            text = (
                f"The check exited ({exit_code}) but its output pipes stayed open for 30 s "
                "(a leftover child process?); output incomplete."
            )
        else:
            out_text = b"".join(stdout_chunks).decode("utf-8", errors="replace")
            err_text = b"".join(stderr_chunks).decode("utf-8", errors="replace")
            text = out_text
            if err_text:
                text += "\n[stderr]\n" + err_text
    except subprocess.TimeoutExpired:
        _kill_process_tree(proc)
        try:
            proc.wait(timeout=5.0)
        except subprocess.TimeoutExpired:
            pass
        t_out.join(timeout=1.0)
        t_err.join(timeout=1.0)
        status = "TIMEOUT"
        text = f"Exceeded {timeout_seconds} seconds; process tree killed."
    finally:
        if not t_out.is_alive() and proc.stdout is not None:
            try:
                proc.stdout.close()
            except OSError:
                pass
        if not t_err.is_alive() and proc.stderr is not None:
            try:
                proc.stderr.close()
            except OSError:
                pass

    elapsed = round(time.monotonic() - started, 1)
    log_path.write_text(
        f"# {command.file_name} {' '.join(command.arguments)}\n# exit={exit_code} status={status} seconds={elapsed}\n{text}",
        encoding="utf-8",
        newline="\n",
    )
    return StaticCheckResult(command.name, status, exit_code, elapsed, log_path)


def invoke_static_check_set(
    commands: Sequence[StaticCheckCommand],
    log_directory: Path,
    throttle_limit: int,
    timeout_seconds: int = 1200,
    *,
    runner: Callable[[StaticCheckCommand, Path, int], StaticCheckResult] | None = None,
) -> list[StaticCheckResult]:
    """Run commands concurrently (heaviest first), serializing checks that share a Group."""
    log_directory.mkdir(parents=True, exist_ok=True)
    run_one = runner or run_single_check
    grouped: dict[str, list[StaticCheckCommand]] = defaultdict(list)
    for cmd in commands:
        key = f"g:{cmd.group}" if cmd.group else f"n:{cmd.name}"
        grouped[key].append(cmd)
    units = sorted(grouped.values(), key=lambda items: -sum(i.weight for i in items))

    def run_unit(unit: list[StaticCheckCommand]) -> list[StaticCheckResult]:
        return [run_one(cmd, log_directory, timeout_seconds) for cmd in unit]

    results: list[StaticCheckResult] = []
    with concurrent.futures.ThreadPoolExecutor(max_workers=max(1, throttle_limit)) as executor:
        futures = [executor.submit(run_unit, unit) for unit in units]
        for future in concurrent.futures.as_completed(futures):
            try:
                results.extend(future.result())
            except Exception:
                pass

    reported = {r.name for r in results}
    for cmd in commands:
        if cmd.name not in reported:
            results.append(StaticCheckResult(cmd.name, "FAIL", -1, 0.0, log_directory / f"{cmd.name}.log"))
    return results


def format_static_check_summary(
    results: Sequence[StaticCheckResult],
    wall_seconds: float,
    *,
    tail_lines: int = 30,
) -> str:
    """Format a human-readable summary table and trailing log lines for failures."""
    rows = sorted(results, key=lambda r: r.name)
    width = max(4, max((len(r.name) for r in rows), default=4))
    lines = ["", f"{'Check'.ljust(width)}  {'Status':<7}  {'Seconds':>8}  Log"]
    for row in rows:
        lines.append(f"{row.name.ljust(width)}  {row.status:<7}  {row.seconds:>8.1f}  {row.log}")
    failed = [r for r in rows if r.status != "PASS"]
    total = sum(r.seconds for r in rows)
    lines.append(
        f"Total wall time {wall_seconds:.1f} s for {len(rows)} check(s) "
        f"(sum of check times {total:.1f} s); {len(failed)} failed."
    )
    for row in failed:
        lines.append("")
        lines.append(f"--- {row.name} ({row.status}, exit {row.exit_code}): last {tail_lines} lines of {row.log}")
        if row.log.is_file():
            content = row.log.read_text(encoding="utf-8", errors="replace").splitlines()
            lines.extend(content[-tail_lines:])
    return "\n".join(lines)


def resolve_static_python(
    requested: str | None,
    selected: Sequence[StaticCheck],
    *,
    resolver: Callable[[str | None], str | None] | None = None,
) -> str | None:
    """Resolve Python once only when requested or needed by a selected check."""
    needs = any(check.uses_python for check in selected)
    if requested or needs:
        resolve = resolver or python_common.resolve_python_executable
        python_exe = resolve(requested)
        if not python_exe and needs:
            raise RuntimeError(
                "Python 3.10 or newer is required by the selected checks. "
                "Put python3 on PATH or pass --python-executable <path>."
            )
        return python_exe
    return None


def get_change_classification(
    paths: Sequence[str],
    table: Sequence[StaticCheck] | None = None,
) -> ChangeClassification:
    """Classify repo-relative changed paths into static checks and app follow-up suites."""
    check_table = get_static_check_table() if table is None else list(table)
    normalized_paths = sorted({p.replace("\\", "/") for p in paths if p})
    names: set[str] = set()
    suites: set[str] = set()
    reasons: list[str] = []
    run_all = False
    build_app = False
    browser = False
    browser_project = False
    non_doc = False

    for path in normalized_paths:
        is_doc = bool(DOC_PATTERN.search(path))
        if not is_doc:
            non_doc = True
        if is_doc:
            covered = [c for c in check_table if c.name == "Docs"]
        else:
            covered = [
                c
                for c in check_table
                if (c.path and c.path == path) or any(re.search(pat, path) for pat in c.covers)
            ]
        for check in covered:
            names.add(check.name)

        is_app = False
        match_test = _TEST_PROJECT_RE.match(path)
        if path.startswith("PremiereCalendar/"):
            is_app = True
            if _UI_RE.search(path):
                suites.add("Component")
                browser = True
                reasons.append(f"{path}: UI file -> Component; Browser checks needed before release")
            else:
                suites.update(TEST_IMPACT_SUITES)
                reasons.append(f"{path}: application source -> Unit, Component, Integration")
        elif match_test:
            is_app = True
            suite = match_test.group(1)
            if suite == "Browser":
                browser_project = True
                browser = True
                reasons.append(f"{path}: Browser tests need the prepared glibc browser image; not run by default")
            else:
                suites.add(suite)
                reasons.append(f"{path}: {suite} test project -> {suite}")
        elif _INFRA_RE_SHARED.match(path) or _CROSS_CUTTING_RE.match(path):
            is_app = True
            suites.update(TEST_IMPACT_SUITES)
            reasons.append(f"{path}: container/dependency/cross-cutting file -> Unit, Component, Integration")

        if is_app:
            build_app = True
        elif not is_doc and not covered:
            run_all = True
            reasons.append(f"{path}: not covered by any declared check -> all static checks")
        elif not is_doc:
            reasons.append(f"{path}: -> {', '.join(c.name for c in covered)}")

    docs_only = bool(normalized_paths) and not non_doc
    names.add("GitDiffCheck")
    names_lower = {n.lower() for n in names}
    ordered_static = tuple(c.name for c in check_table if c.name.lower() in names_lower)
    ordered_suites = tuple(s for s in TEST_IMPACT_SUITES if s in suites)
    return ChangeClassification(
        paths=tuple(normalized_paths),
        docs_only=docs_only,
        run_all=run_all,
        static_names=ordered_static,
        build_app=build_app,
        suites=ordered_suites,
        browser_needed=browser,
        browser_project=browser_project,
        reasons=tuple(reasons),
    )


def get_app_follow_up_commands(classification: ChangeClassification, root: Path) -> list[FollowUpCommand]:
    """Build follow-up commands for application/test changes."""
    commands: list[FollowUpCommand] = []
    if classification.build_app and not classification.suites:
        commands.append(
            FollowUpCommand(
                label="App build/check",
                file=root / "eng" / "wsl-docker.ps1",
                arguments=("check", "-Project", "App"),
            )
        )
    if classification.suites:
        joined = ",".join(classification.suites)
        commands.append(
            FollowUpCommand(
                label=f"Tests: {', '.join(classification.suites)}",
                file=root / "eng" / "Test-WithPostgres.ps1",
                arguments=("-Project", joined),
            )
        )
    return commands


def select_runnable_follow_ups(
    follow_up: Sequence[FollowUpCommand],
    is_windows_host: bool,
) -> RunnableFollowUps:
    """Partition follow-up commands into runnable vs builder-only for this OS."""
    run: list[FollowUpCommand] = []
    skipped: list[FollowUpCommand] = []
    for cmd in follow_up:
        if is_windows_host or cmd.file.name == "Test-WithPostgres.ps1":
            run.append(cmd)
        else:
            skipped.append(cmd)
    return RunnableFollowUps(run=tuple(run), skipped=tuple(skipped), lane="wsl" if is_windows_host else "native")


def get_changed_paths(root: Path, base: str = "origin/main") -> list[str]:
    """Return paths changed since merge-base(HEAD, base) plus staged, unstaged, and untracked files."""
    kwargs: dict[str, Any] = {"capture_output": True, "text": True, "encoding": "utf-8", "shell": False}
    if CREATE_NO_WINDOW:
        kwargs["creationflags"] = CREATE_NO_WINDOW
    mb = subprocess.run(["git", "-C", str(root), "merge-base", "HEAD", base], **kwargs)
    if mb.returncode != 0 or not mb.stdout.strip():
        raise RuntimeError(f"Could not find a merge-base between HEAD and '{base}'. Pass --base <ref>.")
    merge_base = mb.stdout.strip()
    diff = subprocess.run(["git", "-C", str(root), "diff", "--name-only", "--no-renames", "-z", merge_base], **kwargs)
    if diff.returncode != 0:
        raise RuntimeError("git diff failed.")
    untracked = subprocess.run(["git", "-C", str(root), "ls-files", "--others", "--exclude-standard", "-z"], **kwargs)
    if untracked.returncode != 0:
        raise RuntimeError("git ls-files failed.")
    items = {p for p in (diff.stdout + "\x00" + untracked.stdout).split("\x00") if p}
    return sorted(items)


def is_test_impact_infrastructure_path(path: str) -> bool:
    return bool(_INFRA_RE_APP.match(path) or _INFRA_RE_TEST.match(path) or _INFRA_RE_SHARED.match(path))


def is_test_impact_irrelevant_path(path: str) -> bool:
    return bool(_IRRELEVANT_RE.search(path))


def read_type_declarations(text: str) -> list[TypeDeclaration]:
    """Extract C# type declarations and top-level flags from source text."""
    return [
        TypeDeclaration(name=m.group(2), top_level=(len(m.group(1)) == 0), rest=m.group(3))
        for m in _TYPE_DECL_RE.finditer(text)
    ]


def new_test_impact_index(root: Path) -> list[TestImpactFile]:
    """Scan and tokenize C#/Razor application and service test files once."""
    files: list[TestImpactFile] = []
    sources: list[tuple[Path, str, str]] = []
    app_dir = root / "PremiereCalendar"
    if app_dir.is_dir():
        for path in app_dir.rglob("*"):
            if path.is_file() and path.suffix in (".cs", ".razor") and not any(part in ("obj", "bin") for part in path.parts):
                sources.append((path, "app", ""))
    for suite in TEST_IMPACT_SUITES:
        suite_dir = root / "tests" / f"PremiereCalendar.{suite}Tests"
        if suite_dir.is_dir():
            for path in suite_dir.rglob("*.cs"):
                if path.is_file() and not any(part in ("obj", "bin") for part in path.parts):
                    sources.append((path, "test", suite))

    root_resolved = root.resolve()
    for path, kind, suite in sources:
        text = path.read_text(encoding="utf-8", errors="replace")
        relative = path.resolve().relative_to(root_resolved).as_posix()
        decls = read_type_declarations(text)
        types: list[str] = []
        if path.suffix == ".razor":
            types.append(path.stem)
        for decl in decls:
            types.append(decl.name)
        unique_types = tuple(dict.fromkeys(types))
        top_types = tuple(dict.fromkeys(d.name for d in decls if d.top_level))
        tokens = frozenset(tok for tok in _TOKEN_SPLIT_RE.split(text) if tok)
        has_tests = kind == "test" and bool(_TEST_ATTR_RE.search(text))
        rest = " ".join(d.rest for d in decls)
        files.append(
            TestImpactFile(
                path=relative,
                kind=kind,
                suite=suite,
                types=unique_types,
                top_types=top_types,
                tokens=tokens,
                has_tests=has_tests,
                rest=rest,
            )
        )
    return files


def get_test_count_index(result_roots: Sequence[Path]) -> dict[str, int]:
    """Read per-class test counts from the newest CTRF report per suite."""
    counts: dict[str, int] = {}
    for suite in TEST_IMPACT_SUITES:
        candidates: list[Path] = []
        for root in result_roots:
            if not root.is_dir():
                continue
            for entry in root.iterdir():
                if entry.is_dir() and (entry / f"{suite}.ctrf.json").is_file():
                    candidates.append(entry)
        if not candidates:
            continue
        newest = max(candidates, key=lambda p: p.name)
        try:
            ctrf = json.loads((newest / f"{suite}.ctrf.json").read_text(encoding="utf-8"))
            for test in ctrf.get("results", {}).get("tests", []):
                type_name = str(test.get("extra", {}).get("type", "") or "")
                if type_name:
                    short_name = type_name.rsplit(".", 1)[-1]
                    key = f"{suite}|{short_name}"
                    counts[key] = counts.get(key, 0) + 1
        except (OSError, ValueError, TypeError, AttributeError):
            continue
    return counts


def get_test_impact(
    root: Path,
    changed_paths: Sequence[str],
    test_counts: Mapping[str, int] | None = None,
    *,
    max_percent: int = 40,
    max_classes: int = 60,
    index: Sequence[TestImpactFile] | None = None,
    min_classes_for_percent: int = 10,
    max_test_percent: int = 60,
) -> TestImpactResult:
    """Narrow service suites to reachable test classes, falling back conservatively with reasons."""
    counts = {} if test_counts is None else test_counts
    paths = sorted({p.replace("\\", "/") for p in changed_paths if p})
    full: dict[str, list[str]] = {s: [] for s in TEST_IMPACT_SUITES}
    classes: dict[str, set[str]] = {s: set() for s in TEST_IMPACT_SUITES}
    notes: list[str] = []

    def add_full(which: Sequence[str], reason: str) -> None:
        for suite in which:
            full[suite].append(reason)

    need_index = False
    work: list[tuple[str, str, str]] = []
    for path in paths:
        if path.startswith("PremiereCalendar/"):
            if is_test_impact_infrastructure_path(path):
                add_full(TEST_IMPACT_SUITES, f"{path}: shared infrastructure/wiring")
            elif path.endswith((".cs", ".razor")):
                need_index = True
                work.append((path, "app", ""))
            elif _UI_RE.search(path):
                add_full(("Component",), f"{path}: UI asset has no type to follow")
            else:
                add_full(TEST_IMPACT_SUITES, f"{path}: not a mappable source file")
            continue
        match_service = _SERVICE_TEST_PROJECT_RE.match(path)
        if match_service:
            suite = match_service.group(1)
            if is_test_impact_infrastructure_path(path):
                add_full((suite,), f"{path}: shared test-project infrastructure")
            elif path.endswith(".cs"):
                need_index = True
                work.append((path, "test", suite))
            else:
                add_full((suite,), f"{path}: test data/project file")
            continue
        if path.startswith("tests/PremiereCalendar.BrowserTests/"):
            continue
        if is_test_impact_infrastructure_path(path) or _CROSS_CUTTING_RE.match(path):
            add_full(TEST_IMPACT_SUITES, f"{path}: container/dependency/cross-cutting file")
            continue
        if is_test_impact_irrelevant_path(path):
            continue
        add_full(TEST_IMPACT_SUITES, f"{path}: unclassified path that may affect how tests build or run")

    suite_totals: dict[str, int] = {s: 0 for s in TEST_IMPACT_SUITES}
    if need_index:
        idx = list(new_test_impact_index(root) if index is None else index)
        by_path = {f.path: f for f in idx}
        known = {t for f in idx for t in f.types}
        test_files = [f for f in idx if f.has_tests]
        for s in TEST_IMPACT_SUITES:
            suite_totals[s] = len({t for f in test_files if f.suite == s for t in f.top_types})

        for path, kind, own in work:
            entry = by_path.get(path)
            if kind == "test":
                fallback_suites: tuple[str, ...] = (own,)
            elif _UI_RE.search(path) or path.endswith(".razor"):
                fallback_suites = ("Component",)
            else:
                fallback_suites = TEST_IMPACT_SUITES

            if entry is None:
                add_full(fallback_suites, f"{path}: file not found in the index (deleted or renamed)")
                continue
            if not entry.types:
                add_full(fallback_suites, f"{path}: declares no type")
                continue
            bad_name = next((t for t in entry.types if t in GENERIC_TYPE_NAMES or len(t) < 4), None)
            if bad_name:
                add_full(fallback_suites, f"{path}: type name '{bad_name}' is too generic to match reliably")
                continue

            direct = [(entry.suite, t) for t in entry.top_types] if entry.has_tests else []
            t0: set[str] = set(entry.types)
            first_type = entry.types[0]
            for m in _IDENT_RE.finditer(entry.rest):
                tok = m.group(0)
                if tok in known and tok != first_type and tok not in GENERIC_TYPE_NAMES and len(tok) >= 4:
                    t0.add(tok)

            t1: set[str] = set()
            skipped_hop: list[str] = []
            for f in idx:
                if f.path == path or f.has_tests or is_test_impact_infrastructure_path(f.path):
                    continue
                if not any(t in f.tokens for t in t0):
                    continue
                for t in f.types:
                    if t in t0:
                        continue
                    if t in GENERIC_TYPE_NAMES or len(t) < 4:
                        skipped_hop.append(f"{f.path}: '{t}'")
                        continue
                    t1.add(t)

            search_names = t0 | t1
            hits: list[tuple[str, str]] = []
            for f in test_files:
                if f.path == path:
                    continue
                if any(t in f.tokens for t in search_names):
                    hits.extend((f.suite, cls) for cls in f.top_types)

            all_hits = set(direct) | set(hits)
            if not all_hits:
                sample = ", ".join(sorted(t0)[:3])
                add_full(fallback_suites, f"{path}: no test references {sample} or its direct consumers")
                continue
            for suite_name, cls in all_hits:
                classes[suite_name].add(cls)
            notes.append(
                f"{path}: types {', '.join(sorted(t0)[:4])}; +{len(t1)} consumer type(s); {len(all_hits)} test class(es)"
            )
            if skipped_hop:
                notes.append(f"{path}: one-hop search skipped generic consumer type(s): {'; '.join(skipped_hop[:3])}")

        for s in TEST_IMPACT_SUITES:
            total = suite_totals[s]
            selected_count = len(classes[s])
            if selected_count > 0 and total > 0 and (
                selected_count > max_classes
                or ((selected_count * 100 / total) > max_percent and selected_count > min_classes_for_percent)
            ):
                add_full(
                    (s,),
                    f"{selected_count} of {total} {s} test classes selected "
                    f"(limit {max_classes} classes, or {max_percent}% above {min_classes_for_percent} classes)",
                )
            if selected_count > 0 and not full[s]:
                suite_tests = sum(v for k, v in counts.items() if k.startswith(f"{s}|"))
                selected_tests = sum(int(counts.get(f"{s}|{c}", 0)) for c in classes[s])
                if suite_tests > 0 and (selected_tests * 100 / suite_tests) > max_test_percent:
                    add_full(
                        (s,),
                        f"selected classes hold ~{selected_tests} of ~{suite_tests} {s} tests "
                        f"(limit {max_test_percent}%), narrowing saves too little",
                    )

    rows: list[TestImpactRow] = []
    for s in TEST_IMPACT_SUITES:
        is_full = bool(full[s])
        selected = tuple(sorted(classes[s]))
        if not is_full and not selected:
            continue
        have_counts = any(k.startswith(f"{s}|") for k in counts)
        full_est = sum(v for k, v in counts.items() if k.startswith(f"{s}|"))
        est = full_est if is_full else sum(int(counts.get(f"{s}|{c}", 0)) for c in selected)
        rows.append(
            TestImpactRow(
                suite=s,
                mode="Full" if is_full else "Classes",
                classes=() if is_full else selected,
                total_classes=suite_totals[s] if need_index else 0,
                reasons=tuple(full[s]),
                estimated_tests=est,
                full_tests=full_est,
                counts_known=have_counts,
            )
        )
    return TestImpactResult(suites=tuple(rows), notes=tuple(notes))


def to_test_class_filter(class_name: str) -> str:
    """Wrap a class name with dots so Namespace.Class.Method matches exactly."""
    return f".{class_name}."


def get_test_impact_commands(impact: TestImpactResult, root: Path) -> list[FollowUpCommand]:
    """Convert a TestImpactResult into follow-up test commands."""
    script = root / "eng" / "Test-WithPostgres.ps1"
    commands: list[FollowUpCommand] = []
    full_names = [r.suite for r in impact.suites if r.mode == "Full"]
    narrow = [r for r in impact.suites if r.mode == "Classes"]
    if full_names:
        commands.append(
            FollowUpCommand(
                label=f"Tests: {', '.join(full_names)} (whole suites)",
                file=script,
                arguments=("-Project", ",".join(full_names)),
            )
        )
    if narrow:
        filters = [to_test_class_filter(cls) for cls in dict.fromkeys(c for r in narrow for c in r.classes)]
        commands.append(
            FollowUpCommand(
                label=f"Tests: {', '.join(r.suite for r in narrow)} (selected classes)",
                file=script,
                arguments=("-Project", ",".join(r.suite for r in narrow), "-Filter", ",".join(filters)),
            )
        )
    return commands


def format_test_impact_report(impact: TestImpactResult) -> str:
    """Format a human-readable test impact selection report."""
    lines: list[str] = []
    for row in impact.suites:
        if row.counts_known:
            est = f"~{row.full_tests} tests" if row.mode == "Full" else f"~{row.estimated_tests} of ~{row.full_tests} tests"
        else:
            est = "test count unknown (no earlier CTRF)"
        if row.mode == "Full":
            lines.append(f"  {row.suite}: WHOLE SUITE, {est}")
        else:
            lines.append(f"  {row.suite}: {len(row.classes)} of {row.total_classes} test classes, {est}: {', '.join(row.classes)}")
        for why in row.reasons[:6]:
            lines.append(f"      fallback: {why}")
        if len(row.reasons) > 6:
            lines.append(f"      fallback: ... {len(row.reasons) - 6} more")
    for note in impact.notes[:12]:
        lines.append(f"  selection: {note}")
    return "\n".join(lines)


def get_test_result_roots(root: Path) -> list[Path]:
    """Return this checkout's artifacts/test-results and, in a worktree, the primary checkout's."""
    roots = [root / "artifacts" / "test-results"]
    kwargs: dict[str, Any] = {"capture_output": True, "text": True, "encoding": "utf-8", "shell": False}
    if CREATE_NO_WINDOW:
        kwargs["creationflags"] = CREATE_NO_WINDOW
    try:
        completed = subprocess.run(["git", "-C", str(root), "rev-parse", "--git-common-dir"], **kwargs)
        if completed.returncode == 0 and completed.stdout.strip():
            git_dir = Path(completed.stdout.strip())
            if not git_dir.is_absolute():
                git_dir = root / git_dir
            primary = Path(os.path.abspath(str(git_dir)).rstrip("\\/")).parent
            candidate = primary / "artifacts" / "test-results"
            if candidate not in roots:
                roots.append(candidate)
    except OSError:
        pass
    return roots


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Static check table and change classification library.")
    parser.add_argument("--list", action="store_true", help="List declared static checks.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    table = get_static_check_table()
    if args.json:
        print(
            json.dumps(
                [
                    {
                        "name": c.name,
                        "kind": c.kind,
                        "path": c.path,
                        "args": list(c.args),
                        "usesPython": c.uses_python,
                        "weight": c.weight,
                        "group": c.group,
                    }
                    for c in table
                ],
                indent=2,
            )
        )
    else:
        for c in table:
            print(f"{c.name} ({c.kind}, weight={c.weight})")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
