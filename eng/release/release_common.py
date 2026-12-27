"""Shared helpers for the local PremiereCalendar release scripts.

Python equivalent of eng/release/ReleaseCommon.ps1. Import safely without
invoking Docker, WSL, NAS, Portainer, or network calls.
"""

from __future__ import annotations

import argparse
import dataclasses
import hashlib
import json
import math
import os
import re
import shutil
import signal
import subprocess
import sys
import threading
import time
from collections.abc import Callable, Mapping, Sequence
from dataclasses import dataclass, field
from datetime import UTC, datetime
from pathlib import Path
from typing import Any, TextIO

_RELEASE_DIR = Path(__file__).resolve().parent
_ENG_DIR = _RELEASE_DIR.parent
_REPO_ROOT = _ENG_DIR.parent
if str(_ENG_DIR) not in sys.path:
    sys.path.insert(0, str(_ENG_DIR))

import python_common  # noqa: E402
import wsl_transport  # noqa: E402

CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
EXIT_OK = 0
EXIT_ERROR = 1
EXIT_USAGE = 2
EXIT_MISSING = 4
EXIT_REFUSED = 5
EXIT_TIMEOUT = 124

DEFAULT_WSL_DISTRIBUTION = "Ubuntu-24.04"
DEFAULT_ENDPOINT_ID = 2
DEFAULT_PORTAINER_API = r"\\NAS\Data\Backups\Infrastructure\NUC\windows11-vm\scripts\portainer\Invoke-PortainerApi.ps1"
DEFAULT_NAS_BACKUP_SHARE = r"\\NAS\Docker\PremiereCalendar\backups"
DEFAULT_PRIVATE_BACKUP_ROOT = r"\\NAS\Data\Backups\Infrastructure-Secrets\NAS\Portainer\stacks\premierecalendar"
DEFAULT_NAS_RELEASE_ROOT = r"\\NAS\Docker\PremiereCalendar\releases"
DEFAULT_COMPOSE_ROOT = r"\\NAS\Docker\PortainerCE\data\compose"

RELEASE_CACHE_VOLUMES: dict[str, str] = {
    "trivy": "premierecalendar-release-trivy-db",
    "nuget": "premierecalendar-release-nuget-packages",
}
RELEASE_CACHE_LABEL = "premierecalendar.release-cache"

RELEASE_STEP_TIMEOUTS: dict[str, int] = {
    "test_backup_compatibility.py": 900,
    "invoke_smoke.py": 900,
    "initialize_release.py": 120,
    "Test-BackupCompatibility.ps1": 900,
    "Invoke-Smoke.ps1": 900,
    "Initialize-Release.ps1": 120,
}

VERSION_RE = re.compile(r"^[0-9]+\.[0-9]+\.[0-9]+$")
HEX40_RE = re.compile(r"^[0-9a-f]{40}$")
HEX64_RE = re.compile(r"^[0-9a-f]{64}$")
HEX64_CI_RE = re.compile(r"^[0-9a-fA-F]{64}$")
DIGEST_RE = re.compile(r"^sha256:[0-9a-f]{64}$")
WSL_DISTRO_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.-]*$")
EVIDENCE_TAG_RE = re.compile(r"^[A-Za-z0-9_.-]+$")
WINDOWS_DRIVE_RE = re.compile(r"^([A-Za-z]):[\\/](.*)$")
UNTRACKED_SOURCE_RE = re.compile(r"\.(cs|razor|csproj|props|json|ps1|py|sql|yaml|md|css|js)$")
SUBNET_OVERLAP_RE = re.compile(r"Pool overlaps with other one on this address space|invalid pool request|overlaps with")
CHECKSUM_LINE_RE = re.compile(r"^([0-9a-f]{64})  (.+)$")
SDK_FROM_RE = re.compile(r"(?m)^FROM\s+(mcr\.microsoft\.com/dotnet/sdk:\S+@sha256:[0-9a-f]{64})\s+AS\s+build\s*$")
RUNTIME_FROM_RE = re.compile(
    r"(?m)^FROM\s+(mcr\.microsoft\.com/dotnet/aspnet:\S+@sha256:[0-9a-f]{64})\s+AS\s+runtime\s*$"
)
POSTGRES_IMAGE_RE = re.compile(r"(?m)^\s*image:\s*(postgres:\S+@sha256:[0-9a-f]{64})\s*$")
POSTGRES_MAJOR_RE = re.compile(r"^postgres:(\d+)")
PG_MAJOR_ENV_RE = re.compile(r"^PG_MAJOR=(\d+)$")
SCHEMA_VERSION_RE = re.compile(r"<DatabaseSchemaVersion>(\d+)</DatabaseSchemaVersion>")
APP_DB_SETTING_RE = re.compile(r"^\s*-?\s*[\"']?AppDatabase(?:__|:)(Path|Provider)[\"']?\s*[:=]\s*(.*?)\s*$")
NU_WARNING_RE = re.compile(r"\bNU190[0-5]\b", re.IGNORECASE)
SECURITY_PROOF_RE = re.compile(r"1654:999 true .*no-new-privileges:true.*ALL", re.IGNORECASE)
DOWNGRADE_SUCCESS_RE = re.compile(r'"Success"\s*:\s*true', re.IGNORECASE)
NO_VULNERABLE_PACKAGES_RE = re.compile(r"has no vulnerable packages", re.IGNORECASE)
REQUIRED_SETTING_KEY_RE = re.compile(r"^[A-Za-z0-9_.:-]+$")
UNTRACKED_PATHS: tuple[str, ...] = (
    "PremiereCalendar",
    "tests",
    "eng",
    "docs",
    "Dockerfile",
    "compose.yaml",
    "Directory.Build.props",
    "global.json",
    "PremiereCalendar.slnx",
)


class ReleaseError(RuntimeError):
    """Raised when release validation, safety checks, or execution fail."""


class ReleaseRefusalError(ReleaseError):
    """Raised when a mutating or unsafe action is refused (exit code 5)."""


class ReleasePrerequisiteError(ReleaseError):
    """Raised when a required tool or prerequisite is missing (exit code 4)."""


class ReleaseTimeoutError(ReleaseError):
    """Raised when a subprocess exceeds its deadline and its process tree is killed (exit code 124)."""


@dataclass(frozen=True)
class ReleaseCacheVolume:
    name: str
    label: str
    kind: str


@dataclass(frozen=True)
class PinnedImages:
    sdk: str
    runtime: str
    postgres: str


@dataclass(frozen=True)
class ReleaseContext:
    config: dict[str, Any]
    version: str
    bundle_name: str
    image_tag: str
    prefix: str
    bundle: Path
    bundle_wsl: str
    private: Path
    installed: Path
    repo: Path
    source_archive: Path
    image_archive: Path


@dataclass
class LoopBudget:
    seconds: float
    started_monotonic: float = field(default_factory=time.monotonic)


@dataclass
class ReleaseSession:
    repo_root: Path = field(default_factory=lambda: _REPO_ROOT)
    script_root: Path = field(default_factory=lambda: _RELEASE_DIR)
    wsl_exe: str = field(
        default_factory=lambda: (
            str(Path(os.environ["SystemRoot"]) / "System32" / "wsl.exe")
            if os.name == "nt" and os.environ.get("SystemRoot")
            else (shutil.which("wsl.exe") or "wsl.exe")
        )
    )
    wsl_distribution: str = field(default_factory=lambda: _initial_wsl_distribution())
    allow_mutation: bool = False
    endpoint_id: int = DEFAULT_ENDPOINT_ID
    portainer_api_script: str = DEFAULT_PORTAINER_API
    step_seconds: int = 1800
    step_started_monotonic: float = field(default_factory=time.monotonic)
    loop_budget: LoopBudget | None = None
    wsl_client_runner: Callable[..., wsl_transport.WslClientResult] | None = None
    wsl_running_checker: Callable[..., None] | None = None
    git_runner: Callable[..., SubprocessResult] | None = None
    python_runner: Callable[..., SubprocessResult] | None = None
    api_runner: Callable[..., Any] | None = None
    sleep_fn: Callable[[float], None] = time.sleep


@dataclass(frozen=True)
class SubprocessResult:
    returncode: int
    stdout: str
    stderr: str
    timed_out: bool = False
    tree_killed: bool = False


def _initial_wsl_distribution(env: Mapping[str, str] | None = None) -> str:
    source = os.environ if env is None else env
    candidate = source.get("PREMIERE_RELEASE_WSL_DISTRIBUTION", "")
    if candidate and WSL_DISTRO_RE.fullmatch(candidate):
        return candidate
    return DEFAULT_WSL_DISTRIBUTION


def default_step_seconds(script_name: str) -> int:
    return RELEASE_STEP_TIMEOUTS.get(Path(script_name).name, 1800)


def decode_text_output(raw: bytes, *, unicode_output: bool = False) -> str:
    """Decode subprocess/WSL bytes cleanly, handling UTF-16-LE BOM and embedded NULs."""
    if not raw:
        return ""
    if unicode_output or raw.startswith((b"\xff\xfe", b"\xfe\xff")) or (len(raw) >= 2 and b"\x00" in raw):
        if raw.startswith(b"\xfe\xff"):
            text = raw.decode("utf-16-be", errors="replace")
        else:
            text = raw.decode("utf-16-le", errors="replace")
        return text.replace("\x00", "").lstrip("\ufeff")
    if raw.startswith(b"\xef\xbb\xbf"):
        return raw.decode("utf-8-sig", errors="replace")
    return raw.decode("utf-8", errors="replace")


def normalize_wsl_lines(output: str) -> list[str]:
    """Strip UTF-16 BOM and NUL characters from WSL text output lines."""
    return [line.replace("\x00", "").lstrip("\ufeff").strip() for line in output.splitlines()]


def kill_process_tree(
    proc: subprocess.Popen[Any],
    *,
    grace_seconds: float = 5.0,
    is_windows: bool | None = None,
    taskkill_exe: str | None = None,
) -> bool:
    """Terminate a subprocess and all of its descendants. Returns True if exit is confirmed."""
    win = (os.name == "nt") if is_windows is None else is_windows
    pid = getattr(proc, "pid", None)
    if proc.poll() is not None:
        return True
    if win:
        exe = taskkill_exe or shutil.which("taskkill.exe") or "taskkill.exe"
        if pid is not None:
            try:
                kwargs: dict[str, Any] = {
                    "stdout": subprocess.DEVNULL,
                    "stderr": subprocess.DEVNULL,
                    "stdin": subprocess.DEVNULL,
                    "timeout": max(2.0, grace_seconds),
                    "shell": False,
                }
                if CREATE_NO_WINDOW:
                    kwargs["creationflags"] = CREATE_NO_WINDOW
                subprocess.run([exe, "/T", "/F", "/PID", str(pid)], **kwargs)
            except (OSError, subprocess.SubprocessError):
                pass
        if proc.poll() is None:
            try:
                proc.kill()
            except OSError:
                pass
        try:
            proc.wait(timeout=max(0.5, grace_seconds))
            return True
        except (subprocess.TimeoutExpired, OSError):
            return proc.poll() is not None

    # POSIX: send SIGTERM to process group, poll os.killpg(pid, 0) before skipping SIGKILL.
    pgid: int | None = None
    if pid is not None and hasattr(os, "getpgid") and hasattr(os, "killpg"):
        try:
            pgid = os.getpgid(pid)
        except OSError:
            pgid = pid
    if pgid is not None and hasattr(os, "killpg"):
        try:
            os.killpg(pgid, signal.SIGTERM)
        except ProcessLookupError:
            pass
        except OSError:
            try:
                proc.terminate()
            except OSError:
                pass
        deadline = time.monotonic() + max(0.2, grace_seconds)
        group_alive = True
        while time.monotonic() < deadline:
            try:
                os.killpg(pgid, 0)
            except ProcessLookupError:
                group_alive = False
                break
            except OSError:
                break
            time.sleep(0.05)
        if group_alive:
            try:
                os.killpg(pgid, signal.SIGKILL)
            except ProcessLookupError:
                pass
            except OSError:
                try:
                    proc.kill()
                except OSError:
                    pass
    else:
        try:
            proc.kill()
        except OSError:
            pass

    try:
        proc.wait(timeout=max(0.5, grace_seconds))
        return True
    except (subprocess.TimeoutExpired, OSError):
        return proc.poll() is not None


def _drain_stream_bytes(stream: Any, chunks: list[bytes]) -> None:
    try:
        while True:
            data = stream.read(8192)
            if not data:
                break
            chunks.append(data)
    except (OSError, ValueError):
        pass


def _feed_stream_bytes(stream: Any, payload: bytes, error_flag: dict[str, bool]) -> None:
    try:
        if payload:
            stream.write(payload)
            stream.flush()
    except (OSError, ValueError):
        error_flag["failed"] = True
    finally:
        try:
            stream.close()
        except (OSError, ValueError):
            pass


def run_subprocess_with_tree_kill(
    cmd: Sequence[str],
    *,
    input_bytes: bytes | None = None,
    timeout_seconds: float = 120.0,
    cwd: Path | str | None = None,
    env: Mapping[str, str] | None = None,
    unicode_output: bool = False,
    popen_factory: Callable[..., Any] | None = None,
    tree_killer: Callable[..., bool] | None = None,
) -> SubprocessResult:
    """Run a child process with hidden window, full process-tree kill on timeout, and safe pipe teardown."""
    factory = popen_factory or subprocess.Popen
    killer = tree_killer or kill_process_tree
    kwargs: dict[str, Any] = {
        "stdin": subprocess.PIPE if input_bytes is not None else subprocess.DEVNULL,
        "stdout": subprocess.PIPE,
        "stderr": subprocess.PIPE,
        "shell": False,
        "cwd": str(cwd) if cwd is not None else None,
        "env": dict(env) if env is not None else None,
    }
    if os.name == "nt":
        if CREATE_NO_WINDOW:
            kwargs["creationflags"] = CREATE_NO_WINDOW
    else:
        kwargs["start_new_session"] = True

    proc = factory([str(a) for a in cmd], **kwargs)
    stdout_chunks: list[bytes] = []
    stderr_chunks: list[bytes] = []
    stdin_error: dict[str, bool] = {"failed": False}

    out_thread = threading.Thread(target=_drain_stream_bytes, args=(proc.stdout, stdout_chunks), daemon=True)
    err_thread = threading.Thread(target=_drain_stream_bytes, args=(proc.stderr, stderr_chunks), daemon=True)
    in_thread: threading.Thread | None = None
    out_thread.start()
    err_thread.start()
    if input_bytes is not None and proc.stdin is not None:
        in_thread = threading.Thread(target=_feed_stream_bytes, args=(proc.stdin, input_bytes, stdin_error), daemon=True)
        in_thread.start()

    timed_out = False
    tree_killed = False
    try:
        proc.wait(timeout=timeout_seconds)
    except subprocess.TimeoutExpired:
        timed_out = True
        tree_killed = bool(killer(proc, grace_seconds=5.0))
    finally:
        join_deadline = time.monotonic() + 2.0
        for thread, stream in (
            (out_thread, proc.stdout),
            (err_thread, proc.stderr),
            (in_thread, proc.stdin),
        ):
            if thread is not None and thread.is_alive():
                thread.join(timeout=max(0.0, join_deadline - time.monotonic()))
            if (thread is None or not thread.is_alive()) and stream is not None:
                try:
                    stream.close()
                except (OSError, ValueError):
                    pass

    stdout_text = decode_text_output(b"".join(stdout_chunks), unicode_output=unicode_output)
    stderr_text = decode_text_output(b"".join(stderr_chunks), unicode_output=False)
    code = EXIT_TIMEOUT if timed_out else int(proc.returncode if proc.returncode is not None else EXIT_ERROR)
    return SubprocessResult(
        returncode=code,
        stdout=stdout_text,
        stderr=stderr_text,
        timed_out=timed_out,
        tree_killed=tree_killed,
    )


def _stderr_snippet(stderr: str, limit: int = 800) -> str:
    text = (stderr or "").strip()
    if not text:
        return ""
    if len(text) > limit:
        text = text[:limit] + "..."
    return f" stderr: {text}"


def utc_now_iso() -> str:
    return datetime.now(UTC).isoformat().replace("+00:00", "Z")


def utc_stamp_compact(*, millis: bool = False, nanos: bool = False) -> str:
    now = datetime.now(UTC)
    if nanos:
        return now.strftime("%Y%m%dT%H%M%S") + f"{now.microsecond:06d}0Z"
    if millis:
        return now.strftime("%Y%m%dT%H%M%S") + f"{now.microsecond // 1000:03d}Z"
    return now.strftime("%Y%m%dT%H%M%SZ")


def get_release_remaining_seconds(session: ReleaseSession, call_limit: float = 0.0) -> float:
    remaining = session.step_seconds - (time.monotonic() - session.step_started_monotonic)
    if session.loop_budget is not None:
        loop_rem = session.loop_budget.seconds - (time.monotonic() - session.loop_budget.started_monotonic)
        remaining = min(remaining, loop_rem)
    if call_limit > 0:
        remaining = min(remaining, call_limit)
    if remaining <= 0:
        raise ReleaseTimeoutError("The release step/loop deadline expired; resource cleanup is unconfirmed.")
    return remaining


# ---------------------------------------------------------------- paths, names, hashes


def convert_to_wsl_path(path: str | Path, *, is_windows: bool | None = None) -> str:
    raw = str(path)
    win = (os.name == "nt") if is_windows is None else is_windows
    if not win and raw.startswith("/"):
        return os.path.normpath(raw)
    full = os.path.abspath(raw) if win or not raw.startswith("/") else os.path.normpath(raw)
    if not win and full.startswith("/"):
        return full
    match = WINDOWS_DRIVE_RE.fullmatch(full)
    if not match:
        raise ReleaseError(f"Only local drive paths can be used inside WSL: {path}")
    drive = match.group(1).lower()
    rest = match.group(2).replace("\\", "/")
    return f"/mnt/{drive}/{rest}"


def convert_to_shell_quoted(value: str) -> str:
    return "'" + value.replace("'", "'\\''") + "'"


def get_file_sha256(path: str | Path) -> str:
    target = Path(path)
    with target.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest().lower()


def assert_files_absent(paths: Sequence[str | Path]) -> None:
    existing = [str(p) for p in paths if Path(p).exists()]
    if existing:
        raise ReleaseError(
            "Existing evidence must be preserved; refusing to overwrite (use a new bundle or resource prefix): "
            + ", ".join(existing)
        )


def write_new_text(path: str | Path, text: str) -> None:
    target = Path(path)
    if target.parent:
        target.parent.mkdir(parents=True, exist_ok=True)
    normalized = text.replace("\r\n", "\n")
    try:
        with target.open("x", encoding="utf-8", newline="\n") as stream:
            stream.write(normalized)
    except FileExistsError as exc:
        raise ReleaseError(f"Existing evidence must be preserved; refusing to overwrite: {target}") from exc


def write_new_json(path: str | Path, obj: Any, *, indent: int = 2) -> None:
    write_new_text(path, json.dumps(obj, indent=indent) + "\n")


def read_json(path: str | Path) -> Any:
    target = Path(path)
    if not target.is_file():
        raise ReleaseError(f"Required evidence is missing: {target}")
    try:
        text = target.read_text(encoding="utf-8-sig")
        return json.loads(text)
    except (OSError, UnicodeError, ValueError) as exc:
        raise ReleaseError(f"Could not read valid JSON from {target}: {exc}") from exc


def all_checks_true(report: Any) -> bool:
    if not isinstance(report, Mapping):
        return False
    checks = report.get("checks")
    if not isinstance(checks, Mapping) or not checks:
        return False
    return all(value is True for value in checks.values())


# ---------------------------------------------------------------- release context


def get_release_defaults() -> dict[str, str]:
    return {
        "NasBackupShare": DEFAULT_NAS_BACKUP_SHARE,
        "PrivateBackupRoot": DEFAULT_PRIVATE_BACKUP_ROOT,
        "NasReleaseRoot": DEFAULT_NAS_RELEASE_ROOT,
        "ComposeRoot": DEFAULT_COMPOSE_ROOT,
        "PortainerApi": DEFAULT_PORTAINER_API,
    }


def get_pinned_images(repo_root: Path | None = None, *, postgres19_candidate: bool = False) -> PinnedImages:
    root = repo_root or _REPO_ROOT
    dockerfile = (root / "Dockerfile").read_text(encoding="utf-8-sig")
    compose_name = "compose.postgres19-candidate.yaml" if postgres19_candidate else "compose.yaml"
    compose = (root / compose_name).read_text(encoding="utf-8-sig")
    sdk_match = SDK_FROM_RE.search(dockerfile)
    if not sdk_match:
        raise ReleaseError('Could not find the digest-pinned SDK image (stage "build") in the Dockerfile.')
    runtime_match = RUNTIME_FROM_RE.search(dockerfile)
    if not runtime_match:
        raise ReleaseError('Could not find the digest-pinned ASP.NET runtime image (stage "runtime") in the Dockerfile.')
    pg_match = POSTGRES_IMAGE_RE.search(compose)
    if not pg_match:
        raise ReleaseError(f"Could not find the digest-pinned postgres image in {compose_name}.")
    return PinnedImages(sdk=sdk_match.group(1), runtime=runtime_match.group(1), postgres=pg_match.group(1))


def get_database_schema_version(repo_root: Path | None = None) -> int:
    root = repo_root or _REPO_ROOT
    props = (root / "Directory.Build.props").read_text(encoding="utf-8-sig")
    match = SCHEMA_VERSION_RE.search(props)
    if not match:
        raise ReleaseError("Could not read DatabaseSchemaVersion from Directory.Build.props.")
    return int(match.group(1))


def _is_rooted_path(raw: str) -> bool:
    if os.path.isabs(raw):
        return True
    return bool(WINDOWS_DRIVE_RE.fullmatch(raw)) or raw.startswith("\\\\")


def get_release_context(bundle: str | Path, *, repo_root: Path | None = None) -> ReleaseContext:
    raw = str(bundle)
    if not _is_rooted_path(raw):
        raise ReleaseError(
            "-Bundle/--bundle must be a full path, for example D:\\Projects\\PremiereCalendar\\artifacts\\release\\1.2.20."
        )
    bundle_path = Path(os.path.abspath(raw)).resolve(strict=False)
    config = read_json(bundle_path / "release-config.json")
    if not isinstance(config, dict) or config.get("schema") != 1:
        raise ReleaseError(f"Unsupported release-config.json schema: {config.get('schema') if isinstance(config, dict) else None}")
    version = str(config["version"])
    bundle_name = str(config["bundleName"])
    root = (repo_root or _REPO_ROOT).resolve()
    return ReleaseContext(
        config=config,
        version=version,
        bundle_name=bundle_name,
        image_tag=str(config["imageTag"]),
        prefix=str(config["resourcePrefix"]),
        bundle=bundle_path,
        bundle_wsl=convert_to_wsl_path(bundle_path),
        private=Path(f"{bundle_path}.private"),
        installed=bundle_path / "installed",
        repo=root,
        source_archive=bundle_path / f"source-{version}.tar",
        image_archive=bundle_path / f"premierecalendar-{version}.tar",
    )


def get_release_subnet(config_or_context: ReleaseContext | Mapping[str, Any], offset: int) -> str:
    if not (0 <= offset <= 9):
        raise ValueError("Subnet offset must be between 0 and 9.")
    cfg = config_or_context.config if isinstance(config_or_context, ReleaseContext) else config_or_context
    return f"{cfg['subnetPrefix']}.{int(cfg['subnetOctet']) + offset}.0/24"


def start_release_session(
    context: ReleaseContext,
    *,
    allow_mutation: bool = False,
    script_name: str = "",
    base_session: ReleaseSession | None = None,
) -> ReleaseSession:
    session = dataclasses.replace(base_session) if base_session is not None else ReleaseSession(repo_root=context.repo)
    session.repo_root = context.repo
    session.allow_mutation = bool(allow_mutation)
    session.endpoint_id = int(context.config["endpointId"])
    session.portainer_api_script = str(context.config["portainerApiScript"])
    if script_name:
        session.step_seconds = default_step_seconds(script_name)
    session.step_started_monotonic = time.monotonic()
    return session


def format_release_plan(title: str, steps: Sequence[str]) -> str:
    lines = [f"DRY RUN: {title} (nothing is executed; no Docker, NAS, Portainer or network call is made)"]
    for idx, step in enumerate(steps, start=1):
        lines.append(f"  {idx}. {step}")
    return "\n".join(lines)


def emit_plan(title: str, steps: Sequence[str], *, as_json: bool = False, extra: Mapping[str, Any] | None = None) -> None:
    if as_json:
        payload: dict[str, Any] = {"dryRun": True, "title": title, "steps": list(steps)}
        if extra:
            payload.update(extra)
        print(json.dumps(payload, indent=2))
    else:
        print(format_release_plan(title, steps))


def assert_version(value: str, name: str) -> str:
    if not VERSION_RE.fullmatch(value):
        raise ReleaseError(f"{name} must look like 1.2.3.")
    return value


def assert_revision(value: str, name: str = "ExpectedRevision") -> str:
    if not HEX40_RE.fullmatch(value):
        raise ReleaseError(f"{name} must be an exact 40-character lowercase commit SHA.")
    return value


# ---------------------------------------------------------------- source tree


def invoke_git(
    session: ReleaseSession,
    args: Sequence[str],
    *,
    repo_root: Path | None = None,
    timeout_seconds: float = 120.0,
) -> SubprocessResult:
    root = repo_root or session.repo_root
    if session.git_runner is not None:
        res = session.git_runner(root, [str(a) for a in args])
    else:
        git_exe = shutil.which("git")
        if not git_exe:
            raise ReleasePrerequisiteError("Could not locate git executable on PATH.")
        res = run_subprocess_with_tree_kill(
            [git_exe, "-C", str(root), *[str(a) for a in args]],
            timeout_seconds=timeout_seconds,
        )
    if res.timed_out:
        raise ReleaseTimeoutError(
            f"git {' '.join(args)} timed out after {timeout_seconds}s (tree killed: {res.tree_killed})."
            + _stderr_snippet(res.stderr)
        )
    if res.returncode != 0:
        raise ReleaseError(
            f"git {' '.join(args)} failed with exit code {res.returncode}.{_stderr_snippet(res.stderr)}"
        )
    return res


def assert_clean_source_at_revision(session: ReleaseSession, revision: str, *, repo_root: Path | None = None) -> None:
    assert_revision(revision, "The release source")
    head_out = invoke_git(session, ["rev-parse", "HEAD"], repo_root=repo_root).stdout
    head = (head_out.splitlines()[0] if head_out.splitlines() else "").strip()
    if head != revision:
        raise ReleaseError(f"HEAD ({head}) differs from the expected release commit ({revision}).")
    status_out = invoke_git(session, ["status", "--porcelain", "--untracked-files=no"], repo_root=repo_root).stdout
    if any(line.strip() for line in status_out.splitlines()):
        raise ReleaseError("Tracked files must be clean (no uncommitted changes) before building or testing a release.")
    ls_out = invoke_git(
        session,
        ["ls-files", "--others", "--exclude-standard", *UNTRACKED_PATHS],
        repo_root=repo_root,
    ).stdout
    untracked = [line.strip() for line in ls_out.splitlines() if line.strip() and UNTRACKED_SOURCE_RE.search(line.strip())]
    if untracked:
        raise ReleaseError(
            "Untracked source files would be absent from the exact archive: " + ", ".join(untracked)
        )


def invoke_release_python(
    session: ReleaseSession,
    args: Sequence[str | Path],
    *,
    timeout_seconds: float = 300.0,
) -> SubprocessResult:
    str_args = [str(a) for a in args]
    if session.python_runner is not None:
        res = session.python_runner(str_args)
    else:
        py_exe = sys.executable or python_common.resolve_python_executable()
        if not py_exe:
            raise ReleasePrerequisiteError("Python 3 is required on the host for the release evidence scripts.")
        res = run_subprocess_with_tree_kill(
            [py_exe, "-I", "-B", *str_args],
            timeout_seconds=timeout_seconds,
        )
    if res.timed_out:
        raise ReleaseTimeoutError(
            f"Python helper timed out after {timeout_seconds}s (tree killed: {res.tree_killed}): {str_args[0]}"
            + _stderr_snippet(res.stderr)
        )
    if res.returncode != 0:
        raise ReleaseError(
            f"Python helper failed (exit {res.returncode}): {str_args[0]}.{_stderr_snippet(res.stderr)}"
        )
    return res


def write_release_failed_tests(folder: str | Path | None, path: str | Path | None = None) -> list[str]:
    target_path = path if path is not None else os.environ.get("BUILD_RELEASE_FAILED_TESTS")
    if not target_path or not folder:
        return []
    folder_path = Path(folder)
    if not folder_path.is_dir():
        return []
    names: list[str] = []
    seen: set[str] = set()
    try:
        for report in sorted(folder_path.glob("*.ctrf.json"), key=lambda p: p.name):
            try:
                data = json.loads(report.read_text(encoding="utf-8-sig"))
                tests = data.get("results", {}).get("tests", [])
                for test in tests:
                    if test.get("status") not in ("passed", "skipped"):
                        base_name = str(test.get("name", "")).split("(", 1)[0].strip()
                        if base_name and base_name not in seen:
                            seen.add(base_name)
                            names.append(base_name)
            except (OSError, ValueError, AttributeError):
                sys.stderr.write(f"Warning: could not read the failed tests from {report.name}.\n")
        if names:
            Path(target_path).write_text("\n".join(names) + "\n", encoding="utf-8", newline="\n")
    except OSError as exc:
        sys.stderr.write(f"Warning: could not list the failed tests: {exc}\n")
    return names


# ---------------------------------------------------------------- local Docker (WSL), never the NAS engine


def invoke_release_docker_client(
    session: ReleaseSession,
    docker_arguments: Sequence[str],
    *,
    input_text: str = "",
    call_limit: float = 0.0,
    capture_output: bool = False,
    stdout_writer: TextIO | None = None,
    stderr_writer: TextIO | None = None,
) -> wsl_transport.WslClientResult:
    total = get_release_remaining_seconds(session, call_limit)
    started = time.monotonic()
    running_checker = session.wsl_running_checker or wsl_transport.assert_wsl_running
    running_checker(
        session.wsl_distribution,
        timeout_seconds=total,
        client_runner=session.wsl_client_runner,
        wsl_exe=session.wsl_exe,
    )
    elapsed = time.monotonic() - started
    remaining = min(get_release_remaining_seconds(session, call_limit), total - elapsed)
    if remaining < 6:
        raise ReleaseTimeoutError("Insufficient release deadline remains for Docker execution and drain.")
    guest_seconds = math.floor(remaining) - 5
    words = [
        "-d",
        session.wsl_distribution,
        "--exec",
        "timeout",
        "--signal=TERM",
        "--kill-after=2s",
        f"{guest_seconds}s",
        "docker",
        "--host",
        "unix:///var/run/docker.sock",
        *[str(a) for a in docker_arguments],
    ]
    start_info = wsl_transport.new_wsl_start_info(words, wsl_exe=session.wsl_exe)
    runner = session.wsl_client_runner or wsl_transport.invoke_wsl_client
    result = runner(
        start_info,
        input_text=input_text,
        timeout_seconds=remaining,
        capture_output=capture_output,
        stdout_writer=stdout_writer,
        stderr_writer=stderr_writer,
    )
    wsl_transport.assert_wsl_transport_completion(result, remaining)
    if result.input_failed or result.exit_code in (124, 125, 126, 127, 137):
        raise ReleaseError(
            f"Local Docker transport/deadline failed (exit {result.exit_code}); resource cleanup is unconfirmed."
            + _stderr_snippet(result.stderr)
        )
    return result


def convert_from_release_docker_output(text: str) -> list[str]:
    if not text:
        return []
    stripped = re.sub(r"\r?\n$", "", text)
    return re.split(r"\r?\n", stripped)


def invoke_local_docker(session: ReleaseSession, *docker_args: str) -> list[str]:
    result = invoke_release_docker_client(
        session,
        docker_args,
        capture_output=True,
        stderr_writer=sys.stderr,
    )
    if result.exit_code != 0:
        raise ReleaseError(
            f"Local Docker command failed (exit {result.exit_code}).{_stderr_snippet(result.stderr)}"
        )
    return convert_from_release_docker_output(result.output)


def get_release_subnet_candidates(context: ReleaseContext, offset: int, attempts: int = 6) -> list[str]:
    if not (0 <= offset <= 9):
        raise ValueError("Subnet offset must be between 0 and 9.")
    if not (1 <= attempts <= 12):
        raise ValueError("Attempts must be between 1 and 12.")
    base = int(context.config["subnetOctet"])
    prefix = str(context.config["subnetPrefix"])
    candidates = [get_release_subnet(context, offset)]
    for i in range(1, 400):
        if len(candidates) >= attempts:
            break
        octet = ((base + offset + i * 37) % 250) + 1
        if base <= octet <= base + 9:
            continue
        subnet = f"{prefix}.{octet}.0/24"
        if subnet not in candidates:
            candidates.append(subnet)
    return candidates


def is_release_subnet_overlap(text: str) -> bool:
    return bool(SUBNET_OVERLAP_RE.search(text or ""))


def new_release_network(
    session: ReleaseSession,
    context: ReleaseContext,
    *,
    offset: int,
    label: str,
    name: str,
    internal: bool = False,
) -> str:
    import io

    last_err = ""
    for subnet in get_release_subnet_candidates(context, offset):
        args = ["network", "create"]
        if internal:
            args.append("--internal")
        args.extend(["--subnet", subnet, "--label", label, name])
        err_buf = io.StringIO()
        result = invoke_release_docker_client(session, args, capture_output=True, stderr_writer=err_buf)
        if result.exit_code == 0:
            return subnet
        last_err = err_buf.getvalue() or result.stderr
        if not is_release_subnet_overlap(last_err):
            if last_err:
                sys.stderr.write(last_err)
            raise ReleaseError(
                f"Local Docker command failed (exit {result.exit_code}).{_stderr_snippet(last_err)}"
            )
        print(f"Subnet {subnet} overlaps an existing network; trying another derived subnet.")
    if last_err:
        sys.stderr.write(last_err)
    raise ReleaseError(f"No free explicit /24 subnet was found for network {name} after bounded attempts.")


def invoke_local_docker_input(
    session: ReleaseSession,
    input_text: str,
    docker_arguments: Sequence[str],
) -> list[str]:
    result = invoke_release_docker_client(
        session,
        docker_arguments,
        input_text=input_text,
        capture_output=True,
        stderr_writer=sys.stderr,
    )
    if result.exit_code != 0:
        raise ReleaseError(
            f"Local Docker text-input command failed (exit {result.exit_code}).{_stderr_snippet(result.stderr)}"
        )
    return convert_from_release_docker_output(result.output)


def test_local_docker(session: ReleaseSession, *docker_args: str) -> bool:
    import io

    null_writer = io.StringIO()
    result = invoke_release_docker_client(
        session,
        docker_args,
        call_limit=90.0,
        stdout_writer=null_writer,
        stderr_writer=null_writer,
    )
    return result.exit_code == 0


def invoke_local_docker_json(session: ReleaseSession, *docker_args: str) -> Any:
    text = "\n".join(invoke_local_docker(session, *docker_args))
    try:
        return json.loads(text)
    except ValueError as exc:
        raise ReleaseError(f"Invalid JSON from local Docker command {' '.join(docker_args)}: {exc}") from exc


def invoke_local_docker_to_file(session: ReleaseSession, log_path: str | Path, *docker_args: str) -> int:
    target = Path(log_path)
    target.parent.mkdir(parents=True, exist_ok=True)
    with target.open("x", encoding="utf-8", newline="\n") as writer:
        result = invoke_release_docker_client(
            session,
            docker_args,
            stdout_writer=writer,
            stderr_writer=writer,
        )
        return int(result.exit_code if result.exit_code is not None else EXIT_ERROR)


def invoke_local_shell(session: ReleaseSession, script: str) -> int:
    remaining = math.floor(get_release_remaining_seconds(session))
    if remaining < 26:
        raise ReleaseTimeoutError("Insufficient release deadline remains for guest script/cleanup/drain.")
    return wsl_transport.invoke_wsl(
        script,
        return_exit_code=True,
        wsl_distribution=session.wsl_distribution,
        timeout_seconds=remaining,
        client_runner=session.wsl_client_runner,
        running_checker=session.wsl_running_checker,
        wsl_exe=session.wsl_exe,
    )


def assert_local_docker_available(session: ReleaseSession) -> None:
    import io

    null_writer = io.StringIO()
    probe = invoke_release_docker_client(
        session,
        ["info"],
        call_limit=120.0,
        stdout_writer=null_writer,
        stderr_writer=null_writer,
    )
    if probe.exit_code != 0:
        raise ReleasePrerequisiteError(
            f"The explicit local Docker socket in {session.wsl_distribution} is unavailable "
            "(it must already be running; the helpers never start it)."
        )


def assert_docker_names_free(
    session: ReleaseSession,
    *,
    containers: Sequence[str] = (),
    networks: Sequence[str] = (),
    volumes: Sequence[str] = (),
) -> None:
    for name in containers:
        if test_local_docker(session, "container", "inspect", name):
            raise ReleaseError(f"Refusing container name collision: {name}")
    for name in networks:
        if test_local_docker(session, "network", "inspect", name):
            raise ReleaseError(f"Refusing network name collision: {name}")
    for name in volumes:
        if test_local_docker(session, "volume", "inspect", name):
            raise ReleaseError(f"Refusing volume name collision: {name}")


def get_release_cache_volume(kind: str) -> ReleaseCacheVolume:
    if kind not in RELEASE_CACHE_VOLUMES:
        raise ValueError(f"Unsupported cache volume kind: {kind!r}")
    return ReleaseCacheVolume(name=RELEASE_CACHE_VOLUMES[kind], label=f"{RELEASE_CACHE_LABEL}={kind}", kind=kind)


def initialize_release_cache_volume(session: ReleaseSession, kind: str) -> str:
    import io

    spec = get_release_cache_volume(kind)
    fmt = f'{{{{index .Labels "{RELEASE_CACHE_LABEL}"}}}}'
    probe = invoke_release_docker_client(
        session,
        ["volume", "inspect", "--format", fmt, spec.name],
        call_limit=30.0,
        capture_output=True,
        stderr_writer=io.StringIO(),
    )
    if probe.exit_code == 0:
        if probe.output.strip() != kind:
            raise ReleaseError(f"Refusing to use the volume {spec.name}: it lacks the label {spec.label}.")
    else:
        invoke_local_docker(session, "volume", "create", "--label", spec.label, spec.name)
        recheck = invoke_release_docker_client(
            session,
            ["volume", "inspect", "--format", fmt, spec.name],
            call_limit=30.0,
            capture_output=True,
            stderr_writer=io.StringIO(),
        )
        if recheck.exit_code != 0 or recheck.output.strip() != kind:
            raise ReleaseError(f"Refusing to use the volume {spec.name}: it lacks the label {spec.label} after create.")
    return spec.name


def get_concurrent_scan_script(
    *,
    trivy_arguments: Sequence[str],
    syft_arguments: Sequence[str],
    trivy_log: str,
    syft_log: str,
    metadata_arguments: Sequence[str] = (),
    metadata_file: str = "",
    cleanup_path: str = "",
    docker_definition: str = 'docker() { command docker --host unix:///var/run/docker.sock "$@"; }',
) -> str:
    trivy = " ".join(convert_to_shell_quoted(a) for a in trivy_arguments)
    syft = " ".join(convert_to_shell_quoted(a) for a in syft_arguments)
    metadata = " ".join(convert_to_shell_quoted(a) for a in metadata_arguments)
    trap = f"trap 'rm -rf {convert_to_shell_quoted(cleanup_path)}' EXIT" if cleanup_path else ""
    metadata_step = (
        f"if [ $trivy_exit -eq 0 ]; then docker {metadata} > {convert_to_shell_quoted(metadata_file)} || meta_exit=$?; fi"
        if metadata_arguments
        else ""
    )
    return "\n".join(
        [
            "set -u",
            "set -C",
            trap,
            docker_definition,
            f"docker {trivy} > {convert_to_shell_quoted(trivy_log)} 2>&1 &",
            "trivy_pid=$!",
            f"docker {syft} > {convert_to_shell_quoted(syft_log)} 2>&1 &",
            "syft_pid=$!",
            "trivy_exit=0; syft_exit=0; meta_exit=0",
            "wait $trivy_pid || trivy_exit=$?",
            metadata_step,
            "wait $syft_pid || syft_exit=$?",
            "code=0",
            "if [ $trivy_exit -ne 0 ]; then code=11; fi",
            "if [ $syft_exit -ne 0 ]; then if [ $code -eq 0 ]; then code=12; else code=13; fi; fi",
            "if [ $code -eq 0 ] && [ $meta_exit -ne 0 ]; then code=14; fi",
            'echo "trivy_exit=$trivy_exit syft_exit=$syft_exit meta_exit=$meta_exit"',
            "exit $code",
        ]
    )


def wait_local_condition(
    session: ReleaseSession,
    condition: Callable[[], bool],
    *,
    attempts: int = 60,
    delay_seconds: float = 1.0,
    message: str,
) -> None:
    previous = session.loop_budget
    budget_sec = min(get_release_remaining_seconds(session), attempts * max(1.0, delay_seconds))
    session.loop_budget = LoopBudget(seconds=budget_sec)
    try:
        for _ in range(attempts):
            if condition():
                return
            remaining = get_release_remaining_seconds(session)
            session.sleep_fn(min(delay_seconds, remaining))
        raise ReleaseError(message)
    finally:
        session.loop_budget = previous


# ---------------------------------------------------------------- Portainer (NAS), through wrapper


_PORTAINER_API_BRIDGE = (
    "$ErrorActionPreference = 'Stop'; "
    "[Console]::InputEncoding = [Text.UTF8Encoding]::new($false); "
    "[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false); "
    "$raw = [Console]::In.ReadToEnd(); "
    "$req = $raw | ConvertFrom-Json -Depth 100; "
    "$params = @{ Path = [string]$req.path; TimeoutSec = [int]$req.timeoutSec }; "
    "if ($req.method -ne 'GET') { $params.Method = [string]$req.method; $params.AllowMutation = $true }; "
    "if ($null -ne $req.bodyJson) { $params.BodyJson = [string]$req.bodyJson }; "
    "if ($null -ne $req.bodyFile) { $params.BodyFile = [string]$req.bodyFile }; "
    "if ($null -ne $req.contentType) { $params.ContentType = [string]$req.contentType }; "
    "if ($null -ne $req.outFile) { $params.OutFile = [string]$req.outFile }; "
    "$result = & ([string]$req.apiScript) @params; "
    "if ($null -eq $req.outFile -and $null -ne $result) { "
    "ConvertTo-Json -InputObject $result -Depth 60 -Compress }"
)


def assert_required_setting_key(value: Any) -> str:
    if not isinstance(value, str) or not REQUIRED_SETTING_KEY_RE.fullmatch(value):
        raise ReleaseError(f"Invalid requiredSettingKey in release configuration: {value!r}")
    return value


def invoke_release_api(
    session: ReleaseSession,
    path: str,
    *,
    method: str = "GET",
    body: Any = None,
    out_file: str | Path | None = None,
    body_file: str | Path | None = None,
    content_type: str | None = None,
    timeout_sec: int = 120,
) -> Any:
    upper_method = method.upper()
    if upper_method != "GET" and not session.allow_mutation:
        raise ReleaseRefusalError(
            f"Portainer {upper_method} {path} changes state; run this script with --allow-mutation to permit it."
        )
    if session.api_runner is not None:
        return session.api_runner(
            path=path,
            method=upper_method,
            body=body,
            out_file=str(out_file) if out_file is not None else None,
            body_file=str(body_file) if body_file is not None else None,
            content_type=content_type,
            timeout_sec=timeout_sec,
        )
    api_path = Path(session.portainer_api_script)
    if not api_path.is_file():
        raise ReleasePrerequisiteError("The Portainer API wrapper is not reachable; check the NAS share.")
    pwsh = shutil.which("pwsh.exe" if os.name == "nt" else "pwsh")
    if not pwsh:
        raise ReleasePrerequisiteError("PowerShell 7 (pwsh) is required to run the Portainer API wrapper.")
    payload = {
        "apiScript": str(api_path),
        "path": path,
        "method": upper_method,
        "timeoutSec": timeout_sec,
        "bodyJson": json.dumps(body, separators=(",", ":")) if body is not None else None,
        "bodyFile": str(body_file) if body_file is not None else None,
        "contentType": content_type,
        "outFile": str(out_file) if out_file is not None else None,
    }
    cmd = [
        pwsh,
        "-NoProfile",
        "-NonInteractive",
        "-Command",
        _PORTAINER_API_BRIDGE,
    ]
    res = run_subprocess_with_tree_kill(
        cmd,
        input_bytes=json.dumps(payload, separators=(",", ":")).encode("utf-8"),
        timeout_seconds=float(timeout_sec) + 30.0,
    )
    if res.timed_out:
        raise ReleaseTimeoutError(
            f"Portainer API call {upper_method} {path} timed out (tree killed: {res.tree_killed})."
        )
    if res.returncode != 0:
        raise ReleaseError(
            f"Portainer API wrapper failed for {upper_method} {path} (exit {res.returncode})."
            + _stderr_snippet(res.stderr)
        )
    text = res.stdout.strip()
    if out_file is not None or not text:
        return None
    try:
        return json.loads(text)
    except ValueError as exc:
        raise ReleaseError(
            f"Portainer API wrapper returned invalid JSON for {upper_method} {path}: {exc}"
        ) from exc


def convert_docker_frames(data: bytes) -> str:
    position = 0
    parts: list[bytes] = []
    length_total = len(data)
    while (
        position + 8 <= length_total
        and data[position] <= 2
        and data[position + 1] == 0
        and data[position + 2] == 0
        and data[position + 3] == 0
    ):
        frame_len = int.from_bytes(data[position + 4 : position + 8], "big")
        if position + 8 + frame_len > length_total:
            raise ReleaseError("Incomplete Docker frame.")
        parts.append(data[position + 8 : position + 8 + frame_len])
        position += 8 + frame_len
    if position == 0:
        return data.decode("utf-8", errors="replace")
    if position != length_total:
        raise ReleaseError("Trailing incomplete Docker frame.")
    return b"".join(parts).decode("utf-8", errors="replace")


def assert_release_exec_evidence_available(directory: str | Path, tag: str) -> None:
    if not EVIDENCE_TAG_RE.fullmatch(tag):
        raise ReleaseError("Unsafe evidence tag.")
    base = Path(directory)
    for suffix in ("-exec-id.txt", "-exec.bin", ".log"):
        if (base / f"{tag}{suffix}").exists():
            raise ReleaseError(f"Existing exec evidence must be preserved; choose a new tag: {tag}{suffix}")


def invoke_release_exec(
    session: ReleaseSession,
    *,
    container: str,
    command: Sequence[str],
    tag: str,
    directory: str | Path,
) -> str:
    assert_release_exec_evidence_available(directory, tag)
    target_dir = Path(directory)
    target_dir.mkdir(parents=True, exist_ok=True)
    endpoint = f"/api/endpoints/{session.endpoint_id}/docker"
    exec_obj = invoke_release_api(
        session,
        f"{endpoint}/containers/{container}/exec",
        method="POST",
        body={"AttachStdout": True, "AttachStderr": True, "Tty": False, "Cmd": list(command)},
    )
    exec_id = str(exec_obj["Id"])
    write_new_text(target_dir / f"{tag}-exec-id.txt", exec_id + "\n")
    binary = target_dir / f"{tag}-exec.bin"
    invoke_release_api(
        session,
        f"{endpoint}/exec/{exec_id}/start",
        method="POST",
        body={"Detach": False, "Tty": False},
        out_file=binary,
    )
    status = invoke_release_api(session, f"{endpoint}/exec/{exec_id}/json")
    output = convert_docker_frames(binary.read_bytes())
    write_new_text(target_dir / f"{tag}.log", output)
    if status.get("Running") or status.get("ExitCode") != 0:
        raise ReleaseError(
            f"Exec {tag} failed: running={status.get('Running')}, exit={status.get('ExitCode')}."
        )
    return output


def get_nas_container_baseline(session: ReleaseSession, names: Sequence[str]) -> list[dict[str, Any]]:
    endpoint = f"/api/endpoints/{session.endpoint_id}/docker"
    rows: list[dict[str, Any]] = []
    for name in names:
        container = invoke_release_api(session, f"{endpoint}/containers/{name}/json")
        state = container.get("State", {})
        health = state.get("Health", {}) if isinstance(state, Mapping) else {}
        rows.append(
            {
                "Name": container.get("Name"),
                "Id": container.get("Id"),
                "Image": container.get("Image"),
                "StartedAt": state.get("StartedAt"),
                "Health": health.get("Status") if isinstance(health, Mapping) else None,
                "Status": state.get("Status"),
            }
        )
    return rows


def assert_release_postgres_major(container: Mapping[str, Any], tested_image: str) -> None:
    img_match = POSTGRES_MAJOR_RE.match(tested_image)
    if not img_match:
        raise ReleaseError(f"Could not read the PostgreSQL major version of the tested image: {tested_image}")
    tested = img_match.group(1)
    env_list = container.get("Config", {}).get("Env", []) or []
    live = [m.group(1) for entry in env_list if (m := PG_MAJOR_ENV_RE.fullmatch(str(entry)))]
    if len(live) != 1:
        raise ReleaseError("The live database container does not report PG_MAJOR; its PostgreSQL major version is unknown.")
    if live[0] != tested:
        raise ReleaseError(
            f"The live database runs PostgreSQL {live[0]} but this bundle tests PostgreSQL {tested}. "
            "Create a new bundle with the matching image (--postgres19-candidate selects 19)."
        )


def wait_release_container_healthy(
    session: ReleaseSession,
    container: str,
    *,
    timeout_seconds: int,
    delay_seconds: float = 15.0,
) -> None:
    started = time.monotonic()
    while True:
        info = invoke_release_api(session, f"/api/endpoints/{session.endpoint_id}/docker/containers/{container}/json")
        state = info.get("State", {})
        health_status = state.get("Health", {}).get("Status") if isinstance(state.get("Health"), Mapping) else None
        if state.get("Status") == "running" and health_status == "healthy":
            return
        if (time.monotonic() - started) >= timeout_seconds:
            raise ReleaseError(
                f"Container {container} is not running and healthy after {timeout_seconds} s "
                f"(status {state.get('Status')}, health {health_status})."
            )
        session.sleep_fn(delay_seconds)


def complete_release_activation(
    session: ReleaseSession,
    context: ReleaseContext,
    request: Mapping[str, Any],
) -> dict[str, Any] | None:
    stack_id = context.config["stackId"]
    stack = invoke_release_api(session, f"/api/stacks/{stack_id}")
    source = str(invoke_release_api(session, f"/api/stacks/{stack_id}/file").get("StackFileContent", ""))
    expected_rev = int(context.config["expectedStackRevision"]) + 1
    prev_digest = str(request["PreviousImageConfigurationDigest"])
    new_digest = str(request["ImageConfigurationDigest"])
    if (
        stack.get("StackFileVersion") != expected_rev
        or prev_digest in source
        or source.count(new_digest) != 1
    ):
        return None
    public = {
        "attemptTag": request["attemptTag"],
        "StackId": stack.get("Id"),
        "StackFileVersion": stack.get("StackFileVersion"),
        "Status": stack.get("Status"),
        "UpdateDate": stack.get("UpdateDate"),
        "SourceRevision": request["SourceRevision"],
        "ImageConfigurationDigest": new_digest,
        "PreviousImageConfigurationDigest": prev_digest,
        "ActivationRequestedUtc": request["ActivationRequestedUtc"],
        "ActivationDurationMilliseconds": None,
        "completedFromLiveState": True,
    }
    write_new_json(context.installed / "activation.json", public)
    return public


def copy_release_artifacts(source: str | Path, target: str | Path, relative_paths: Sequence[str]) -> None:
    src_root = Path(source)
    dst_root = Path(target)
    for rel in relative_paths:
        src_file = src_root / rel
        dst_file = dst_root / rel
        dst_file.parent.mkdir(parents=True, exist_ok=True)
        expected_hash = get_file_sha256(src_file)
        if dst_file.exists():
            if get_file_sha256(dst_file) != expected_hash:
                raise ReleaseError(f"An existing NAS release artifact differs; refusing to overwrite: {rel}")
        else:
            partial = dst_file.with_name(dst_file.name + ".partial")
            shutil.copy2(src_file, partial)
            if get_file_sha256(partial) != expected_hash:
                raise ReleaseError(f"The NAS readback SHA-256 differs: {rel}")
            partial.replace(dst_file)
        if get_file_sha256(dst_file) != expected_hash:
            raise ReleaseError(f"The NAS readback SHA-256 differs: {rel}")


def get_release_checksummed_files(bundle: str | Path) -> list[str]:
    bundle_path = Path(bundle)
    sums_path = bundle_path / "SHA256SUMS"
    result: list[str] = []
    for line in sums_path.read_text(encoding="utf-8-sig").splitlines():
        if not line:
            continue
        match = CHECKSUM_LINE_RE.fullmatch(line)
        if not match:
            raise ReleaseError("SHA256SUMS is malformed; the closure was not completed.")
        expected, relative = match.group(1), match.group(2)
        if get_file_sha256(bundle_path / relative) != expected:
            raise ReleaseError(f"A closed bundle file changed or is missing: {relative}")
        result.append(relative)
    result.append("SHA256SUMS")
    return result


def remove_release_restore_resources(session: ReleaseSession, context: ReleaseContext) -> list[str]:
    import io

    label = f"restore-{context.bundle_name}"
    items = (
        ("container", f"{context.prefix}_restore_db", ".Config.Labels", ["rm", "-f"]),
        ("network", f"{context.prefix}_restore_net", ".Labels", ["network", "rm"]),
    )
    messages: list[str] = []
    for kind, name, labels_expr, remove_cmd in items:
        try:
            fmt = f'{{{{.Id}}}} {{{{index {labels_expr} "premierecalendar.validation"}}}}'
            probe = invoke_release_docker_client(
                session,
                [kind, "inspect", "--format", fmt, name],
                call_limit=60.0,
                capture_output=True,
                stderr_writer=io.StringIO(),
            )
            if probe.exit_code != 0:
                messages.append(f"Not removed (not found or Docker unavailable): {kind} {name}")
                continue
            parts = probe.output.strip().split(" ", 1)
            obj_id = parts[0]
            found = parts[1] if len(parts) > 1 else ""
            if found != label:
                messages.append(f"Not removed (label is not {label}): {kind} {name}")
                continue
            invoke_local_docker(session, *remove_cmd, obj_id)
            messages.append(f"Removed restore {kind} {name}")
        except Exception as exc:
            messages.append(f"Not removed: {kind} {name} ({exc})")
    return messages


def get_app_database_startup_blockers(settings: Sequence[str | None]) -> list[str]:
    blockers: list[str] = []
    for setting in settings:
        if not setting:
            continue
        match = APP_DB_SETTING_RE.fullmatch(setting)
        if not match:
            continue
        key = match.group(1)
        value = re.sub(r"\s+#.*$", "", match.group(2)).strip().strip('"').strip("'").strip()
        if key == "Path" and value:
            blockers.append(
                f"The live stack still sets AppDatabase Path, which stops this release at startup: {setting.strip()}"
            )
        if key == "Provider" and value != "PostgreSql":
            blockers.append(
                f"The live stack selects AppDatabase Provider '{value}', "
                "which stops this release at startup (only PostgreSql is supported)."
            )
    return blockers


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Shared helpers for local PremiereCalendar release scripts.")
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true", help="Show defaults without side effects.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    payload = {
        "module": "release_common",
        "defaultWslDistribution": DEFAULT_WSL_DISTRIBUTION,
        "cacheVolumes": RELEASE_CACHE_VOLUMES,
        "dryRun": bool(args.dry_run),
    }
    if args.json:
        print(json.dumps(payload, indent=2))
    else:
        print("Shared release helpers module ready (import from release scripts).")
    return EXIT_OK


if __name__ == "__main__":
    raise SystemExit(main())
