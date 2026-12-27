"""Shared helpers for local development, WSL mirror, cache, and native lanes.

Python equivalent of eng/Harness.Common.ps1. Import safely without running WSL.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import shutil
import socket
import stat
import subprocess
import sys
import tarfile
import tempfile
import threading
import time
from collections.abc import Callable, Mapping, Sequence
from dataclasses import dataclass
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

try:
    from . import wsl_transport
except ImportError:
    _SCRIPT_DIR = str(Path(__file__).resolve().parent)
    if _SCRIPT_DIR not in sys.path:
        sys.path.insert(0, _SCRIPT_DIR)
    import wsl_transport

CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
FILE_ATTRIBUTE_REPARSE_POINT = 0x0400
HEX40_RE = re.compile(r"^[0-9a-f]{40}$")
HEX64_RE = re.compile(r"^[0-9a-f]{64}$")
MIRROR_PATH_RE = re.compile(r"^\.cache/premierecalendar/mirror/[0-9a-f]{10}(-watch)?$")
WORKTREE_DIR_RE = re.compile(r"^[A-Za-z0-9_./-]+$")
WINDOWS_DRIVE_RE = re.compile(r"^[A-Za-z]:[\\/]")
PG_TEMP_NAME_RE = re.compile(r"^pcpg-[0-9a-f]{12}$")
RESULT_DIR_RE = re.compile(r"^[0-9]{8}-[0-9]{6}$")
SDK_VERSION_RE = re.compile(r"^\d+\.\d+\.\d+$")
WHITESPACE_CTRL_RE = re.compile(r"[\x00-\x20]")
ORIGIN_CREDS_RE = re.compile(r"://[^/]*@")
AUTO_BUDGET_RE = re.compile(r"^\d{1,4}$")

_GIT_EXECUTABLE_CACHE: str | None = None

_WATCHDOG_SCRIPT = """exec >/dev/null 2>&1 </dev/null
parent=$1; dir=$2; pgctl=$3; data=$4
case "$dir" in */pcpg-[0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f]) ;; *) exit 1 ;; esac
while kill -0 "$parent" 2>/dev/null && [ -d "$dir" ]; do sleep 1; done
[ -d "$dir" ] || exit 0
"$pgctl" stop -D "$data" -m immediate -t 15
pid=$(head -n 1 "$data/postmaster.pid" 2>/dev/null)
case "$pid" in ''|*[!0-9]*) ;; *) kill -9 "$pid" 2>/dev/null ;; esac
rm -rf "$dir"
"""


class HarnessError(RuntimeError):
    """Raised when harness context, manifest, mirror, or native lane operations fail."""


@dataclass(frozen=True)
class GitMetadataResult:
    exit_code: int
    output: str
    stderr: str = ""


@dataclass(frozen=True)
class HarnessContext:
    root: Path
    primary_root: Path
    project_namespace: str
    worktree_namespace: str
    build_root: Path
    package_root: Path
    compose_project: str


@dataclass(frozen=True)
class HarnessStorage:
    build_volume: str
    sdk_cache_subdirectory: str
    dotnet_cli_home: str
    nuget_plugins_cache: str
    nuget_volume: str
    source_mirror: str
    mirror_state_folder: str


@dataclass(frozen=True)
class ManifestDiff:
    changed: tuple[str, ...]
    deleted: tuple[str, ...]
    unchanged: int


@dataclass(frozen=True)
class MirrorPlan:
    manifest: dict[str, str]
    manifest_text: str
    manifest_sha256: str
    changed: tuple[str, ...]
    deleted: tuple[str, ...]
    full: bool
    run_directory: Path
    state_directory: Path
    tar: Path | None


@dataclass(frozen=True)
class MirrorSyncInfo:
    sync_script: str
    run_directory_wsl: str
    manifest_sha256: str
    file_count: int
    changed: int
    full: bool


@dataclass(frozen=True)
class MirroredWslResult:
    exit_code: int
    image_id: str | None
    reuse_folder: str | None
    mirror: bool
    sync_changed: int
    sync_files: int


@dataclass(frozen=True)
class ReusableResult:
    folder: Path
    name: str
    image_id: str
    key: str


@dataclass(frozen=True)
class NativePlatform:
    os: str
    architecture: str
    rid: str
    name: str


@dataclass(frozen=True)
class NativeStorage:
    build_directory: Path
    package_directory: Path


@dataclass(frozen=True)
class RequiredSdk:
    version: str
    roll_forward: str


@dataclass(frozen=True)
class DotnetResolution:
    ok: bool
    path: str | None
    root: str | None
    sdk: str | None
    required: str
    error: str | None
    tried: tuple[str, ...]


@dataclass(frozen=True)
class PostgresResolution:
    ok: bool
    bin: Path | None
    error: str | None
    tried: tuple[str, ...]


@dataclass(frozen=True)
class NativeCommandResult:
    exit_code: int
    output: str
    timed_out: bool


def bash_literal(value: str) -> str:
    """Single-quote a string safely for POSIX sh/bash."""
    return "'" + value.replace("'", "'\\''") + "'"


def text_sha256(text: str) -> str:
    """Return lowercase hex SHA-256 of UTF-8 encoded text."""
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


def _is_reparse_or_symlink(path: Path) -> bool:
    if path.is_symlink():
        return True
    try:
        info = os.lstat(path)
    except OSError:
        return False
    attrs = getattr(info, "st_file_attributes", 0)
    return bool(attrs & FILE_ATTRIBUTE_REPARSE_POINT)


def _strip_git_env(base_env: Mapping[str, str] | None = None) -> dict[str, str]:
    source = os.environ if base_env is None else base_env
    cleaned = {k: v for k, v in source.items() if not k.upper().startswith("GIT_")}
    cleaned["GIT_OPTIONAL_LOCKS"] = "0"
    cleaned["GIT_TERMINAL_PROMPT"] = "0"
    return cleaned


def _resolve_git_executable(git_exe: str | None = None) -> str:
    global _GIT_EXECUTABLE_CACHE
    if git_exe:
        return git_exe
    if _GIT_EXECUTABLE_CACHE and Path(_GIT_EXECUTABLE_CACHE).is_file():
        return _GIT_EXECUTABLE_CACHE
    found = shutil.which("git")
    if not found:
        raise FileNotFoundError("Could not locate git executable on PATH.")
    _GIT_EXECUTABLE_CACHE = found
    return found


def invoke_git_metadata(
    path: Path | str,
    arguments: Sequence[str],
    *,
    input_text: str | None = None,
    git_exe: str | None = None,
    timeout_seconds: float = 30.0,
) -> GitMetadataResult:
    """Run a read-only Git metadata command with GIT_* stripped and hidden window."""
    executable = _resolve_git_executable(git_exe)
    cmd = [executable, "--no-optional-locks", "-C", str(path), *[str(a) for a in arguments]]
    kwargs: dict[str, Any] = {
        "env": _strip_git_env(),
        "stdin": subprocess.PIPE if input_text is not None else subprocess.DEVNULL,
        "stdout": subprocess.PIPE,
        "stderr": subprocess.PIPE,
        "shell": False,
    }
    if CREATE_NO_WINDOW:
        kwargs["creationflags"] = CREATE_NO_WINDOW
    proc = subprocess.Popen(cmd, **kwargs)
    try:
        input_bytes = input_text.encode("utf-8") if input_text is not None else None
        out_bytes, err_bytes = proc.communicate(input=input_bytes, timeout=timeout_seconds)
        return GitMetadataResult(
            exit_code=int(proc.returncode),
            output=out_bytes.decode("utf-8", errors="replace"),
            stderr=err_bytes.decode("utf-8", errors="replace"),
        )
    except subprocess.TimeoutExpired as exc:
        proc.kill()
        try:
            proc.communicate(timeout=2.0)
        except subprocess.TimeoutExpired:
            pass
        raise HarnessError("Git metadata read exceeded its bound.") from exc


def get_git_scalar(
    path: Path | str,
    arguments: Sequence[str],
    *,
    git_exe: str | None = None,
) -> str:
    """Return exactly one non-empty scalar value from a Git metadata command."""
    result = invoke_git_metadata(path, arguments, git_exe=git_exe)
    text = re.sub(r"\r?\n$", "", result.output)
    if result.exit_code != 0 or not text.strip() or any(ch in text for ch in ("\r", "\n", "\x00")):
        raise HarnessError("Expected one scalar Git metadata value from the selected checkout.")
    return text


def _same_path(left: Path | str, right: Path | str) -> bool:
    if os.name == "nt":
        return os.path.normcase(os.path.normpath(str(left))) == os.path.normcase(os.path.normpath(str(right)))
    return os.path.normpath(str(left)) == os.path.normpath(str(right))


def _starts_with_path(path: Path | str, prefix: Path | str) -> bool:
    p = os.path.normpath(str(path))
    pref = os.path.normpath(str(prefix)).rstrip("\\/") + os.sep
    if os.name == "nt":
        return os.path.normcase(p).startswith(os.path.normcase(pref))
    return p.startswith(pref)


def assert_canonical_path(path: Path | str, *, directory: bool = False) -> Path:
    """Ensure path is absolute, canonical, exists, and traverses no symlinks/reparse points."""
    raw = str(path)
    is_win = os.name == "nt"
    if not os.path.isabs(raw) or (is_win and not WINDOWS_DRIVE_RE.match(raw)):
        raise HarnessError("The cache-root route requires an absolute native local path.")
    full = os.path.abspath(raw).rstrip("\\/")
    if is_win and len(full) == 2 and full[1] == ":":
        full += "\\"
    native = raw.replace("/" if is_win else "\\", os.sep).rstrip("\\/")
    if is_win and len(native) == 2 and native[1] == ":":
        native += "\\"
    canonical_mismatch = os.path.normcase(native) != os.path.normcase(full) if is_win else native != full
    if canonical_mismatch:
        raise HarnessError("Noncanonical cache-root path refused.")
    full_path = Path(full)
    if not full_path.exists():
        raise HarnessError(f"Cache-root path does not exist: {full_path}")
    if directory and not full_path.is_dir():
        raise HarnessError("The cache-root path must be an existing directory.")
    cursor = full_path
    while True:
        if _is_reparse_or_symlink(cursor):
            raise HarnessError("Linked cache-root paths are refused.")
        parent = cursor.parent
        if parent == cursor:
            break
        cursor = parent
    return full_path


def get_primary_root(
    root: Path | str,
    git_primary_root: Path | str,
    *,
    env: Mapping[str, str] | None = None,
    git_runner: Callable[..., GitMetadataResult] | None = None,
) -> Path:
    """Resolve the canonical primary checkout root, validating BUILD_RELEASE_PROJECT_ROOT if set."""
    effective_env = os.environ if env is None else env
    hint = effective_env.get("BUILD_RELEASE_PROJECT_ROOT")
    git_primary = Path(os.path.abspath(str(git_primary_root)).rstrip("\\/"))
    if hint is None:
        return git_primary

    run_git = git_runner or invoke_git_metadata
    primary = assert_canonical_path(hint, directory=True)
    answers = run_git(primary, ["rev-parse", "--show-toplevel", "--path-format=absolute", "--git-common-dir"])
    lines = re.sub(r"\r?\n$", "", answers.output).splitlines()
    if answers.exit_code != 0 or len(lines) != 2 or any(not ln.strip() or "\x00" in ln for ln in lines):
        raise HarnessError("Expected the top level and common directory from the selected checkout.")
    top, primary_common = lines[0], lines[1]
    if not _same_path(os.path.abspath(top), primary):
        raise HarnessError("Cache-root hint is not the exact native Git primary checkout.")
    primary_git = assert_canonical_path(primary / ".git", directory=True)
    if not _same_path(os.path.abspath(primary_common), primary_git):
        raise HarnessError("Cache-root hint must name the canonical primary, not another linked checkout.")
    if _same_path(primary, git_primary):
        return primary

    checkout = assert_canonical_path(root, directory=True)
    assert_canonical_path(checkout / ".git", directory=True)
    marker_path = assert_canonical_path(checkout / ".request-release-owner.json")
    if marker_path.is_dir():
        raise HarnessError("Transport owner marker must be a file.")
    try:
        marker = json.loads(marker_path.read_text(encoding="utf-8"))
        manifest_path = assert_canonical_path(checkout / "eng" / "release-targets.json")
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    except ValueError as exc:
        raise HarnessError("Invalid JSON in transport owner marker or release-targets.json.") from exc
    if (
        not isinstance(marker, dict)
        or not isinstance(manifest, dict)
        or not isinstance(manifest.get("targets"), dict)
        or sorted(marker.keys()) != ["owner", "project", "root", "target", "version"]
        or not isinstance(marker.get("owner"), str)
        or not isinstance(marker.get("project"), str)
        or not isinstance(marker.get("root"), str)
        or marker["owner"] != "request-release"
        or type(marker.get("version")) is not int
        or marker["version"] != 1
        or marker["project"] != manifest.get("project")
        or marker["root"] != str(primary)
        or not isinstance(marker.get("target"), str)
        or marker["target"] not in manifest["targets"]
    ):
        raise HarnessError("Invalid or foreign transport owner marker.")

    worktrees = manifest.get("worktreeDirectory")
    if (
        not isinstance(worktrees, str)
        or not WORKTREE_DIR_RE.fullmatch(worktrees)
        or any(part in ("", ".", "..") for part in worktrees.split("/"))
        or os.path.isabs(worktrees)
    ):
        raise HarnessError("Invalid transport worktree directory.")

    expected = Path(os.path.abspath(str(primary / worktrees / f"release-{marker['target']}")))
    if not _starts_with_path(expected, primary) or not _same_path(checkout, expected):
        raise HarnessError("Transport clone is outside its exact protocol path.")

    clone_top = get_git_scalar(checkout, ["rev-parse", "--show-toplevel"]) if git_runner is None else (
        re.sub(r"\r?\n$", "", run_git(checkout, ["rev-parse", "--show-toplevel"]).output)
    )
    if not _same_path(os.path.abspath(clone_top), checkout):
        raise HarnessError("Transport clone is not an exact Git checkout.")

    origins: list[str] = []
    for repo_path in (primary, checkout):
        res = run_git(repo_path, ["config", "--local", "--null", "--get-all", "remote.origin.url"])
        if res.exit_code != 0 or not res.output.endswith("\x00"):
            raise HarnessError("A local project origin is required.")
        values = res.output[:-1].split("\x00")
        if (
            len(values) != 1
            or not values[0].strip()
            or WHITESPACE_CTRL_RE.search(values[0])
            or ORIGIN_CREDS_RE.search(values[0])
        ):
            raise HarnessError("Exactly one credential-free local project origin is required.")
        origins.append(values[0])
    if origins[0] != origins[1]:
        raise HarnessError("Transport clone and canonical primary origins differ.")
    return primary


def get_harness_context(
    root: Path | str,
    *,
    env: Mapping[str, str] | None = None,
    git_runner: Callable[..., GitMetadataResult] | None = None,
) -> HarnessContext:
    """Compute worktree and project namespaces, build/package roots, and compose project name."""
    root_str = os.path.abspath(str(root)).rstrip("\\/")
    root_path = Path(root_str)
    if git_runner is None:
        common = get_git_scalar(root_path, ["rev-parse", "--git-common-dir"])
    else:
        res = git_runner(root_path, ["rev-parse", "--git-common-dir"])
        common = re.sub(r"\r?\n$", "", res.output)
        if res.exit_code != 0 or not common.strip():
            raise HarnessError("Expected one scalar Git metadata value from the selected checkout.")
    common_path = Path(os.path.abspath(common if os.path.isabs(common) else str(root_path / common)))
    primary_root = get_primary_root(root_path, common_path.parent, env=env, git_runner=git_runner)
    suffix = text_sha256(str(root_path).lower())[:10]
    project_suffix = text_sha256(str(primary_root).lower())[:10]
    compose = "premierecalendar-dev" if _same_path(root_path, primary_root) else f"premierecalendar-dev-{suffix}"
    return HarnessContext(
        root=root_path,
        primary_root=primary_root,
        project_namespace=f"pc-{project_suffix}",
        worktree_namespace=suffix,
        build_root=root_path / "artifacts" / "build" / "linux",
        package_root=primary_root / "artifacts" / "packages" / "linux",
        compose_project=compose,
    )


def get_harness_storage(
    context: HarnessContext,
    *,
    cache_flavor: str = "musl",
    no_runtime_async: bool = False,
    watcher: bool = False,
    build_volume: str | None = None,
    nuget_volume: str | None = None,
) -> HarnessStorage:
    """Compute isolated Docker volumes and ext4 mirror paths for a checkout and mode."""
    if cache_flavor not in ("musl", "glibc"):
        raise ValueError(f"Unsupported cache_flavor: {cache_flavor!r}")
    mode = "sync" if no_runtime_async else "async"
    lane = "watch" if watcher else "check"
    watch_suffix = "-watch" if watcher else ""
    return HarnessStorage(
        build_volume=(
            build_volume
            if build_volume
            else f"{context.project_namespace}-{context.worktree_namespace}-linux-amd64-{cache_flavor}-{mode}-{lane}"
        ),
        sdk_cache_subdirectory=".sdk-cache",
        dotnet_cli_home="/build/.sdk-cache/dotnet",
        nuget_plugins_cache="/build/.sdk-cache/nuget-plugins",
        nuget_volume=nuget_volume if nuget_volume else f"{context.project_namespace}-linux-amd64-nuget",
        source_mirror=f".cache/premierecalendar/mirror/{context.worktree_namespace}{watch_suffix}",
        mirror_state_folder="watch-mirror" if watcher else "mirror",
    )


def get_harness_preflight(
    image: str | None = None,
    *,
    image_variable: str = "dev_image",
    skip_engine: bool = False,
) -> str:
    """Return the Bash preflight snippet that verifies local linux/amd64 Docker and image identity."""
    engine = (
        "engine=$(docker info --format '{{.OSType}}/{{.Architecture}}') || "
        "{ echo 'Local Docker must already be running; helpers never start it.' >&2; exit 25; }\n"
        'case "$engine" in linux/amd64|linux/x86_64) ;; '
        '*) echo "Expected local linux/amd64 Docker, got $engine" >&2; exit 26 ;; esac'
    )
    if not image:
        return engine
    prefix = "" if skip_engine else engine + "\n"
    image_check = (
        "image_record=$(docker image inspect --format '{{.Os}}/{{.Architecture}} {{.Id}}' @@IMAGE@@) || "
        "{ echo 'Required local image is unavailable; helpers never pull it.' >&2; exit 20; }\n"
        'case "$image_record" in linux/amd64\\ sha256:*) ;; '
        '*) echo "Expected a local linux/amd64 image identity, got $image_record" >&2; exit 27 ;; esac\n'
        "@@VARIABLE@@=${image_record#* }\n"
        'case "$@@VARIABLE@@" in sha256:????????????????????????????????????????????????????????????????) ;; '
        "*) echo 'Invalid local image identity.' >&2; exit 27 ;; esac\n"
        "image_hash=${@@VARIABLE@@#sha256:}\n"
        "case \"$image_hash\" in *[!0-9a-f]*) echo 'Invalid local image identity.' >&2; exit 27 ;; esac"
    )
    return prefix + image_check.replace("@@IMAGE@@", bash_literal(image)).replace("@@VARIABLE@@", image_variable)


def convert_to_wsl_path(
    path: Path | str,
    *,
    wsl_distribution: str = wsl_transport.DEFAULT_WSL_DISTRIBUTION,
    client_runner: Callable[..., wsl_transport.WslClientResult] | None = None,
    running_checker: Callable[..., None] | None = None,
    wsl_exe: str | None = None,
) -> str:
    """Resolve a Windows path to its guest WSL path using wslpath."""
    wsl_transport.validate_wsl_distribution(wsl_distribution)
    check_running = running_checker or wsl_transport.assert_wsl_running
    check_running(wsl_distribution, client_runner=client_runner, wsl_exe=wsl_exe)
    run_client = client_runner or wsl_transport.invoke_wsl_client
    start_info = wsl_transport.new_wsl_start_info(
        ["-d", wsl_distribution, "--", "wslpath", "-a", str(path).replace("\\", "/")],
        wsl_exe=wsl_exe,
    )
    result = run_client(start_info, timeout_seconds=60.0, capture_output=True)
    if (
        result.timed_out
        or not result.output_drained
        or result.input_failed
        or result.exit_code != 0
        or not result.output.strip()
    ):
        raise HarnessError(f"Could not resolve WSL path within its bound: {path}")
    return result.output.strip()


def get_auto_budget_from_cpus(cpus: int) -> str:
    """Resolve the auto worker budget formula: clamp(cpus // 2, 2, 64)."""
    return str(min(64, max(2, cpus // 2)))


def get_wsl_auto_budget(
    wsl_distribution: str,
    *,
    client_runner: Callable[..., wsl_transport.WslClientResult] | None = None,
    running_checker: Callable[..., None] | None = None,
    wsl_exe: str | None = None,
) -> str | None:
    """Probe the WSL distribution's CPU count and return the auto budget, or None on failure."""
    try:
        wsl_transport.validate_wsl_distribution(wsl_distribution)
        check_running = running_checker or wsl_transport.assert_wsl_running
        check_running(wsl_distribution, client_runner=client_runner, wsl_exe=wsl_exe)
        run_client = client_runner or wsl_transport.invoke_wsl_client
        start_info = wsl_transport.new_wsl_start_info(
            ["-d", wsl_distribution, "--exec", "nproc"],
            wsl_exe=wsl_exe,
        )
        result = run_client(start_info, timeout_seconds=30.0, capture_output=True)
        text = result.output.strip()
        if result.timed_out or not result.output_drained or result.exit_code != 0 or not AUTO_BUDGET_RE.fullmatch(text):
            return None
        return get_auto_budget_from_cpus(int(text))
    except Exception:
        return None


def get_source_manifest(
    root: Path | str,
    *,
    git_runner: Callable[..., GitMetadataResult] | None = None,
) -> dict[str, str]:
    """Build a sorted path -> Git blob SHA-1 manifest of tracked and untracked-not-ignored files."""
    run_git = git_runner or invoke_git_metadata
    root_path = Path(root)
    listed = run_git(root_path, ["ls-files", "-z", "--cached", "--others", "--exclude-standard"])
    if listed.exit_code != 0:
        raise HarnessError("Could not list the source files of this checkout.")
    paths: set[str] = set()
    for rel in listed.output.split("\x00"):
        if not rel:
            continue
        candidate = root_path / rel.replace("/", os.sep)
        if not candidate.is_file():
            continue
        if _is_reparse_or_symlink(candidate):
            continue
        if "\r" in rel or "\n" in rel:
            raise HarnessError("A source path contains a line break; the mirror refuses it.")
        paths.add(rel)

    sorted_paths = sorted(paths)
    if not sorted_paths:
        return {}
    hashed = run_git(
        root_path,
        ["hash-object", "--no-filters", "--stdin-paths"],
        input_text="\n".join(sorted_paths) + "\n",
    )
    blobs = [line.strip() for line in hashed.output.splitlines() if line.strip()]
    if (
        hashed.exit_code != 0
        or len(blobs) != len(sorted_paths)
        or any(not HEX40_RE.fullmatch(blob) for blob in blobs)
    ):
        raise HarnessError("Could not hash the source files of this checkout.")
    return dict(zip(sorted_paths, blobs, strict=True))


def manifest_to_text(manifest: Mapping[str, str]) -> str:
    """Serialize a manifest dictionary as sorted '<blob40> <path>\\n' lines."""
    return "".join(f"{blob} {path}\n" for path, blob in sorted(manifest.items()))


def manifest_from_text(text: str) -> dict[str, str] | None:
    """Parse a serialized manifest text, or return None if malformed."""
    parsed: dict[str, str] = {}
    for line in text.split("\n"):
        if not line:
            continue
        if len(line) < 42 or line[40] != " " or not HEX40_RE.fullmatch(line[:40]):
            return None
        parsed[line[41:]] = line[:40]
    return dict(sorted(parsed.items()))


def is_source_unchanged(root: Path | str, expected_sha256: str) -> bool:
    """Return True if the working tree still hashes to expected_sha256."""
    return text_sha256(manifest_to_text(get_source_manifest(root))) == expected_sha256


def compare_manifest(old: Mapping[str, str] | None, new: Mapping[str, str]) -> ManifestDiff:
    """Compute added/modified and deleted paths between old and new manifests."""
    changed = [path for path, blob in new.items() if old is None or old.get(path) != blob]
    deleted = [path for path in old if path not in new] if old is not None else []
    return ManifestDiff(changed=tuple(changed), deleted=tuple(deleted), unchanged=len(new) - len(changed))


def new_source_tar(root: Path | str, tar_path: Path | str, paths: Sequence[str]) -> None:
    """Write an uncompressed USTAR tar preserving raw bytes, mtimes, and executable bit for .sh."""
    root_path = Path(root)
    with tarfile.open(tar_path, mode="w", format=tarfile.USTAR_FORMAT) as archive:
        for rel in paths:
            full = root_path / rel.replace("/", os.sep)
            st = full.stat()
            info = tarfile.TarInfo(name=rel)
            info.size = st.st_size
            info.mode = 0o755 if rel.endswith(".sh") else 0o644
            info.mtime = int(st.st_mtime)
            with full.open("rb") as src:
                archive.addfile(info, src)


def get_mirror_state_directory(root: Path | str, folder: str = "mirror") -> Path:
    return Path(root) / "artifacts" / folder


def read_mirror_base(state_directory: Path | str) -> dict[str, str] | None:
    manifest_file = Path(state_directory) / "manifest.txt"
    if not manifest_file.is_file():
        return None
    return manifest_from_text(manifest_file.read_text(encoding="utf-8"))


def new_mirror_plan(
    root: Path | str,
    run_id: str,
    *,
    pack: bool = False,
    full: bool = False,
    state_folder: str = "mirror",
) -> MirrorPlan:
    """Compute the mirror manifest and optionally write the delta tar and expected lists."""
    root_path = Path(root)
    state_directory = get_mirror_state_directory(root_path, state_folder)
    run_directory = state_directory / f"run-{run_id}"
    if pack:
        run_directory.mkdir(parents=True, exist_ok=True)
    manifest = get_source_manifest(root_path)
    text = manifest_to_text(manifest)
    base = None if (full or not pack) else read_mirror_base(state_directory)
    diff = compare_manifest(base, manifest)
    tar_path: Path | None = None
    if pack:
        (run_directory / "paths.txt").write_text("\n".join(manifest.keys()) + "\n", encoding="utf-8", newline="\n")
        (run_directory / "blobs.txt").write_text("\n".join(manifest.values()) + "\n", encoding="utf-8", newline="\n")
        if diff.changed:
            tar_path = run_directory / "delta.tar"
            new_source_tar(root_path, tar_path, diff.changed)
    return MirrorPlan(
        manifest=manifest,
        manifest_text=text,
        manifest_sha256=text_sha256(text),
        changed=diff.changed,
        deleted=diff.deleted,
        full=base is None,
        run_directory=run_directory,
        state_directory=state_directory,
        tar=tar_path,
    )


def get_mirror_sync_script(plan: MirrorPlan, storage: HarnessStorage, wsl_root: str, run_id: str) -> str:
    """Generate the guest Bash script that syncs and cryptographically verifies the ext4 mirror."""
    if not MIRROR_PATH_RE.fullmatch(storage.source_mirror):
        raise HarnessError("Unexpected source mirror location.")
    run = f"{wsl_root}/artifacts/{storage.mirror_state_folder}/run-{run_id}"
    clear = (
        'find "$pc_src" -mindepth 1 -maxdepth 1 ! -name artifacts ! -name .local-data -exec rm -rf -- {} + || pc_fail'
        if plan.full
        else ":"
    )
    tar_step = (
        f'tar -x -m --no-same-owner -f {bash_literal(f"{run}/delta.tar")} -C "$pc_src" || pc_fail'
        if plan.tar is not None
        else ":"
    )
    failure = 52 if plan.full else 51
    mode = "full" if plan.full else "delta"
    q_paths = bash_literal(f"{run}/paths.txt")
    q_blobs = bash_literal(f"{run}/blobs.txt")
    q_verified = bash_literal(f"{run}/verified")
    return "\n".join(
        [
            f'pc_src="$HOME/{storage.source_mirror}"',
            "pc_sync_t0=$(date +%s%N)",
            (
                f'pc_fail() {{ echo "PC_SOURCE_MIRROR state=verification-failed mode={mode} path=$pc_src" >&2; '
                f"exit {failure}; }}"
            ),
            'mkdir -p "$pc_src" || pc_fail',
            '[ "$(realpath -- "$pc_src")" = "$pc_src" ] || pc_fail',
            clear,
            tar_step,
            'mkdir -p "$pc_src/artifacts" "$pc_src/PremiereCalendar/App_Data" || pc_fail',
            (
                r"pc_mirror_listing() { find . \( -path ./artifacts -o -path ./.local-data \) "
                r"-prune -o ! -type d -printf '%P\n' | LC_ALL=C sort; }"
            ),
            "pc_mirror_sync() {",
            '  cd "$pc_src" || return 1',
            (
                f"  LC_ALL=C comm -23 <(pc_mirror_listing) <(LC_ALL=C sort {q_paths}) | "
                'while IFS= read -r pc_extra; do rm -f -- "$pc_extra" || :; done'
            ),
            f"  pc_left=$(LC_ALL=C comm -23 <(pc_mirror_listing) <(LC_ALL=C sort {q_paths})) || return 1",
            '  [ -z "$pc_left" ] || return 1',
            (
                '  GIT_CEILING_DIRECTORIES="$(dirname "$pc_src")" git hash-object --no-filters --stdin-paths '
                f"< {q_paths} 2>/dev/null | cmp -s - {q_blobs}"
            ),
            "}",
            "( pc_mirror_sync ) || pc_fail",
            f": > {q_verified}",
            (
                f'echo "PC_SOURCE_MIRROR mode={mode} files={len(plan.manifest)} changed={len(plan.changed)} '
                'ms=$(( ($(date +%s%N) - pc_sync_t0) / 1000000 )) path=$pc_src"'
            ),
        ]
    )


def invoke_mirrored_wsl(
    build_script: Callable[[MirrorSyncInfo], str],
    context: HarnessContext,
    storage: HarnessStorage,
    wsl_root: str,
    run_id: str,
    *,
    source_mount: str,
    wsl_distribution: str,
    remaining_seconds: Callable[[], int],
    cleanup_grace_seconds: int = 15,
    wsl_runner: Callable[..., int] | None = None,
) -> MirroredWslResult:
    """Run a guest script against a verified ext4 mirror (retrying once in full on exit 51) or live Windows mount."""
    if source_mount not in ("Mirror", "Windows"):
        raise ValueError(f"Unsupported source_mount: {source_mount!r}")
    mirror = source_mount == "Mirror"
    force_full = False
    run_wsl = wsl_runner or wsl_transport.invoke_wsl

    for _attempt in range(2):
        plan = new_mirror_plan(
            context.root,
            run_id,
            pack=mirror,
            full=force_full,
            state_folder=storage.mirror_state_folder,
        )
        verified_marker = plan.run_directory / "verified"
        try:
            sync = MirrorSyncInfo(
                sync_script=(
                    get_mirror_sync_script(plan, storage, wsl_root, run_id)
                    if mirror
                    else f"pc_src={bash_literal(wsl_root)}"
                ),
                run_directory_wsl=f"{wsl_root}/artifacts/{storage.mirror_state_folder}/run-{run_id}",
                manifest_sha256=plan.manifest_sha256,
                file_count=len(plan.manifest),
                changed=len(plan.changed),
                full=plan.full,
            )
            script = build_script(sync)
            code = int(
                run_wsl(
                    script,
                    return_exit_code=True,
                    wsl_distribution=wsl_distribution,
                    timeout_seconds=remaining_seconds(),
                    cleanup_grace_seconds=cleanup_grace_seconds,
                )
            )
            verified = mirror and verified_marker.exists()
            state_file = plan.state_directory / "manifest.txt"
            if verified:
                state_file.parent.mkdir(parents=True, exist_ok=True)
                temp_file = plan.state_directory / f"manifest.txt.{run_id}.tmp"
                temp_file.write_text(plan.manifest_text, encoding="utf-8", newline="\n")
                os.replace(temp_file, state_file)
            elif mirror and code in (51, 52):
                state_file.unlink(missing_ok=True)
            image_file = plan.run_directory / "image-id.txt"
            reuse_file = plan.run_directory / "reuse.txt"
            result = MirroredWslResult(
                exit_code=code,
                image_id=image_file.read_text(encoding="utf-8").strip() if image_file.is_file() else None,
                reuse_folder=reuse_file.read_text(encoding="utf-8").strip() if reuse_file.is_file() else None,
                mirror=mirror,
                sync_changed=len(plan.changed),
                sync_files=len(plan.manifest),
            )
        except Exception:
            if mirror:
                (plan.state_directory / "manifest.txt").unlink(missing_ok=True)
            raise
        finally:
            resolved = plan.run_directory.resolve()
            state_resolved = plan.state_directory.resolve()
            if _starts_with_path(resolved, state_resolved) and resolved.name == f"run-{run_id}" and resolved.exists():
                shutil.rmtree(resolved, ignore_errors=True)

        if mirror and result.exit_code == 51 and not plan.full:
            print("The source mirror did not match its record; copying the source in full.")
            force_full = True
            continue
        return result

    raise HarnessError("Mirrored WSL execution exhausted its retry loop unexpectedly.")  # pragma: no cover


def get_result_inputs_hash(inputs: Mapping[str, Any]) -> str:
    """Hash canonical sorted-key compact JSON representation of test result cache inputs."""
    canonical = {k: inputs[k] for k in sorted(inputs.keys())}
    return text_sha256(json.dumps(canonical, separators=(",", ":"), ensure_ascii=False))


def get_cache_utc_date() -> str:
    """Return today's UTC date string (YYYY-MM-DD)."""
    return datetime.now(UTC).strftime("%Y-%m-%d")


def get_cache_max_threads(max_threads: str, resolved_auto: str = "auto") -> str:
    """Return the effective maxThreads value stored in the result cache key."""
    return resolved_auto if max_threads == "auto" else max_threads


def get_result_key(inputs_hash: str, image_id: str) -> str:
    """Combine inputs hash and immutable image/environment ID into the result cache key."""
    return text_sha256(f"{inputs_hash}\nimage={image_id}")


def results_passed(folder: Path | str, suites: Sequence[str]) -> bool:
    """Return True only when every suite has a valid CTRF report with >0 tests and zero failures."""
    folder_path = Path(folder)
    if not folder_path.is_dir() or not suites:
        return False
    for suite in suites:
        report = folder_path / f"{suite}.ctrf.json"
        if not report.is_file():
            return False
        try:
            data = json.loads(report.read_text(encoding="utf-8"))
            summary = data["results"]["summary"]
            if (
                not isinstance(summary, dict)
                or int(summary["tests"]) <= 0
                or (int(summary["failed"]) + int(summary["other"]) + int(summary["pending"])) != 0
            ):
                return False
        except (OSError, ValueError, KeyError, TypeError):
            return False
    return True


def get_checkout_state(
    root: Path | str,
    *,
    git_runner: Callable[..., GitMetadataResult] | None = None,
) -> dict[str, Any]:
    """Return HEAD commit SHA and tracked-clean flag for the checkout."""
    run_git = git_runner or invoke_git_metadata
    try:
        head_res = run_git(root, ["rev-parse", "HEAD"])
        if head_res.exit_code != 0:
            return {"head": None, "clean": False}
        head_line = head_res.output.strip().splitlines()[0] if head_res.output.strip() else None
        status_res = run_git(root, ["status", "--porcelain", "--untracked-files=no"])
        clean = status_res.exit_code == 0 and not status_res.output.strip()
        return {"head": head_line, "clean": clean}
    except Exception:
        return {"head": None, "clean": False}


def write_browser_source(
    folder: Path | str,
    before: Mapping[str, Any],
    after: Mapping[str, Any],
    filtered: bool,
    no_build: bool,
) -> None:
    """Write Browser.source.json binding Browser test reports to the tested commit."""
    folder_path = Path(folder)
    if not folder_path.is_dir():
        return
    record = {
        "sourceRevision": before.get("head"),
        "trackedClean": bool(before.get("clean") and after.get("clean") and before.get("head") == after.get("head")),
        "filtered": bool(filtered),
        "noBuild": bool(no_build),
    }
    (folder_path / "Browser.source.json").write_text(json.dumps(record, indent=2), encoding="utf-8", newline="\n")


def write_result_key(
    folder: Path | str,
    inputs: Mapping[str, Any],
    inputs_hash: str,
    image_id: str,
    suites: Sequence[str],
) -> None:
    """Write result-key.json recording a passing reusable test run."""
    record = {
        "schema": 1,
        "key": get_result_key(inputs_hash, image_id),
        "inputsHash": inputs_hash,
        "imageId": image_id,
        "passed": True,
        "suites": list(suites),
        "inputs": dict(inputs),
        "writtenUtc": datetime.now(UTC).isoformat().replace("+00:00", "Z"),
    }
    (Path(folder) / "result-key.json").write_text(json.dumps(record, indent=2), encoding="utf-8", newline="\n")


def find_reusable_results(
    results_root: Path | str,
    inputs_hash: str,
    suites: Sequence[str],
    *,
    limit: int = 8,
) -> list[ReusableResult]:
    """Return newest passing runs whose result-key.json matches inputs_hash and suites."""
    root_path = Path(results_root)
    if not root_path.is_dir():
        return []
    found: list[ReusableResult] = []
    candidates = sorted(
        (d for d in root_path.iterdir() if d.is_dir() and RESULT_DIR_RE.fullmatch(d.name)),
        key=lambda p: p.name,
        reverse=True,
    )
    for directory in candidates:
        key_file = directory / "result-key.json"
        if not key_file.is_file():
            continue
        try:
            record = json.loads(key_file.read_text(encoding="utf-8"))
            if not isinstance(record, dict):
                continue
            image_id = record.get("imageId")
            if (
                record.get("schema") != 1
                or record.get("passed") is not True
                or record.get("inputsHash") != inputs_hash
                or not isinstance(image_id, str)
                or not re.fullmatch(r"sha256:[0-9a-f]{64}", image_id)
                or record.get("key") != get_result_key(inputs_hash, image_id)
            ):
                continue
            if not results_passed(directory, suites):
                continue
            found.append(ReusableResult(folder=directory, name=directory.name, image_id=image_id, key=record["key"]))
        except (OSError, ValueError, TypeError):
            continue
        if len(found) >= limit:
            break
    return found


def resolve_host_lane(
    requested: str = "Auto",
    *,
    is_windows_host: bool | None = None,
    env: Mapping[str, str] | None = None,
) -> str:
    """Resolve Auto/Native/Wsl host lane, honoring PC_HARNESS_LANE when Auto."""
    if requested not in ("Auto", "Native", "Wsl"):
        raise ValueError(f"Unsupported lane: {requested!r}")
    if requested != "Auto":
        return requested
    effective_env = os.environ if env is None else env
    override = effective_env.get("PC_HARNESS_LANE")
    if override in ("Native", "Wsl"):
        return override
    win = (os.name == "nt") if is_windows_host is None else is_windows_host
    return "Wsl" if win else "Native"


def get_native_platform(os_name: str | None = None, architecture: str | None = None) -> NativePlatform:
    """Return normalized OS, architecture, RID, and platform name."""
    if not os_name:
        if sys.platform == "darwin":
            os_name = "macos"
        elif sys.platform.startswith("linux"):
            os_name = "linux"
        else:
            os_name = "windows"
    if not architecture:
        import platform

        machine = platform.machine().lower()
        architecture = {"amd64": "x64", "x86_64": "x64", "aarch64": "arm64", "arm64": "arm64"}.get(machine, machine)
    rid_map = {"macos": "osx", "linux": "linux", "windows": "win"}
    if os_name not in rid_map:
        raise HarnessError(f"Unsupported native OS '{os_name}'.")
    return NativePlatform(os=os_name, architecture=architecture, rid=f"{rid_map[os_name]}-{architecture}", name=f"{os_name}-{architecture}")


def get_native_storage(
    context: HarnessContext,
    platform: NativePlatform,
    *,
    no_runtime_async: bool = False,
) -> NativeStorage:
    """Return isolated native build and package directories."""
    suffix = "-sync" if no_runtime_async else ""
    return NativeStorage(
        build_directory=context.root / "artifacts" / "build" / f"native-{platform.name}{suffix}",
        package_directory=context.primary_root / "artifacts" / "packages" / f"native-{platform.name}",
    )


def get_native_budget(value: str, *, cpu_count: int | None = None) -> int:
    """Resolve auto native CPU/thread budget as clamp(cpu_count // 2, 2, 64)."""
    if value != "auto":
        return int(value)
    cpus = (os.cpu_count() or 2) if cpu_count is None else cpu_count
    return min(64, max(2, cpus // 2))


def get_required_sdk(root: Path | str) -> RequiredSdk:
    """Read required .NET SDK version and rollForward policy from global.json."""
    data = json.loads((Path(root) / "global.json").read_text(encoding="utf-8"))
    sdk = data["sdk"]
    return RequiredSdk(version=str(sdk["version"]), roll_forward=str(sdk.get("rollForward", "patch")))


def _parse_version_tuple(text: str) -> tuple[int, int, int]:
    major, minor, patch = text.split(".")
    return (int(major), int(minor), int(patch))


def select_sdk(installed: Sequence[str], required: RequiredSdk) -> str | None:
    """Return the highest installed non-prerelease SDK matching global.json."""
    need = _parse_version_tuple(required.version)
    best: str | None = None
    best_tuple: tuple[int, int, int] | None = None
    for text in installed:
        if not SDK_VERSION_RE.fullmatch(text):
            continue
        candidate = _parse_version_tuple(text)
        if candidate[0] != need[0] or candidate[1] != need[1]:
            continue
        if required.roll_forward == "disable":
            if candidate != need:
                continue
        elif candidate < need:
            continue
        if best_tuple is None or candidate > best_tuple:
            best = text
            best_tuple = candidate
    return best


def get_dotnet_candidates(env: Mapping[str, str] | None = None) -> list[str]:
    """Return ordered candidate dotnet executable paths."""
    effective_env = os.environ if env is None else env
    candidates: list[str] = []
    if effective_env.get("DOTNET_ROOT"):
        candidates.append(str(Path(effective_env["DOTNET_ROOT"]) / "dotnet"))
    on_path = shutil.which("dotnet")
    if on_path:
        candidates.append(on_path)
    candidates.extend(
        ["/usr/local/share/dotnet/dotnet", "/usr/share/dotnet/dotnet", "/usr/lib/dotnet/dotnet"]
    )
    seen: set[str] = set()
    unique: list[str] = []
    for item in candidates:
        if item not in seen:
            seen.add(item)
            unique.append(item)
    return unique


def resolve_dotnet(
    root: Path | str,
    *,
    candidates: Sequence[str] | None = None,
    probe: bool = False,
    list_sdks: Callable[[str], Sequence[str]] | None = None,
) -> DotnetResolution:
    """Locate a .NET SDK matching global.json without installing anything."""
    required = get_required_sdk(root)
    candidate_list = get_dotnet_candidates() if candidates is None else list(candidates)
    tried: list[str] = []
    for candidate in candidate_list:
        candidate_path = Path(candidate)
        if not candidate_path.is_file():
            tried.append(f"{candidate} (missing)")
            continue
        try:
            resolved = candidate_path.resolve()
        except OSError:
            resolved = candidate_path
        if probe:
            if list_sdks is not None:
                installed = list(list_sdks(candidate))
            else:
                listed = invoke_native_command(candidate, ["--list-sdks"], timeout_seconds=60)
                if listed.exit_code != 0:
                    tried.append(f"{candidate} (--list-sdks failed)")
                    continue
                installed = [
                    line.strip().split()[0]
                    for line in listed.output.splitlines()
                    if re.match(r"^\s*\d", line)
                ]
        else:
            sdk_dir = resolved.parent / "sdk"
            installed = [p.name for p in sdk_dir.iterdir() if p.is_dir()] if sdk_dir.is_dir() else []
        sdk = select_sdk(installed, required)
        if sdk:
            return DotnetResolution(
                ok=True,
                path=candidate,
                root=str(resolved.parent),
                sdk=sdk,
                required=required.version,
                error=None,
                tried=tuple(tried),
            )
        tried.append(f"{candidate} (SDKs: {', '.join(installed)})")

    tried_text = "; ".join(tried) if tried else "nothing"
    message = (
        f"No .NET SDK matching global.json ({required.version}, {required.roll_forward}) was found. "
        f"Tried: {tried_text}. Nothing is installed by the helpers; install the SDK yourself or set DOTNET_ROOT."
    )
    return DotnetResolution(
        ok=False,
        path=None,
        root=None,
        sdk=None,
        required=required.version,
        error=message,
        tried=tuple(tried),
    )


def get_postgres_candidates() -> list[str]:
    """Return default PostgreSQL binary directories for the native lane."""
    candidates = ["/opt/homebrew/opt/postgresql@18/bin", "/usr/local/opt/postgresql@18/bin"]
    on_path = shutil.which("pg_ctl")
    if on_path:
        candidates.append(str(Path(on_path).parent))
    return candidates


def resolve_postgres_bin(
    requested: str | None = None,
    *,
    candidates: Sequence[str] | None = None,
) -> PostgresResolution:
    """Locate a directory containing initdb, pg_ctl, postgres, and psql."""
    tools = ("initdb", "pg_ctl", "postgres", "psql")
    if requested:
        req_path = Path(requested)
        dirs = [req_path, req_path / "bin"]
    elif candidates is not None:
        dirs = [Path(c) for c in candidates]
    else:
        dirs = [Path(c) for c in get_postgres_candidates()]

    tried: list[str] = []
    for directory in dirs:
        if not directory.is_dir():
            tried.append(f"{directory} (missing)")
            continue
        missing = [
            tool for tool in tools if not (directory / tool).is_file() and not (directory / f"{tool}.exe").is_file()
        ]
        if not missing:
            return PostgresResolution(ok=True, bin=Path(os.path.abspath(str(directory))), error=None, tried=tuple(tried))
        tried.append(f"{directory} (missing {', '.join(missing)})")

    tried_text = "; ".join(tried) if tried else "nothing"
    message = (
        f"No PostgreSQL binaries (initdb, pg_ctl, postgres, psql) were found. Tried: {tried_text}. "
        "Nothing is installed by the helpers; pass --postgres-bin <folder> or install PostgreSQL yourself."
    )
    return PostgresResolution(ok=False, bin=None, error=message, tried=tuple(tried))


def get_postgres_tool(bin_dir: Path | str, name: str) -> Path:
    plain = Path(bin_dir) / name
    return plain if plain.is_file() else Path(bin_dir) / f"{name}.exe"


def get_native_environment_id(sdk: str, rid: str, postgres_version: str) -> str:
    """Compute a sha256: identity for the native SDK/RID/PostgreSQL combination."""
    return "sha256:" + text_sha256(f"native-environment\nsdk={sdk}\nrid={rid}\npostgres={postgres_version}")


def new_native_cache_inputs(
    manifest_sha256: str,
    suites: Sequence[str],
    filter_values: Sequence[str],
    query_filter: Sequence[str],
    parallel: str | None,
    runner_arguments: Sequence[str],
    configuration: str,
    runtime_async: bool,
    sdk: str,
    rid: str,
    max_threads: str = "auto",
    utc_date: str | None = None,
) -> dict[str, Any]:
    """Build the cache-input record for the native feedback lane."""
    return {
        "schema": 2,
        "maxThreads": max_threads,
        "utcDate": get_cache_utc_date() if utc_date is None else utc_date,
        "lane": "native",
        "manifest": manifest_sha256,
        "suites": sorted(suites),
        "filter": sorted(filter_values),
        "queryFilter": sorted(query_filter),
        "parallel": "" if parallel is None else str(parallel),
        "runnerArguments": list(runner_arguments),
        "configuration": configuration,
        "runtimeAsync": bool(runtime_async),
        "sdk": sdk,
        "rid": rid,
    }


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
        import signal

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


def invoke_native_command(
    file: str | Path,
    args: Sequence[str] = (),
    *,
    environment: Mapping[str, str] | None = None,
    timeout_seconds: int = 60,
    log_path: Path | None = None,
    echo: bool = False,
    working_directory: Path | None = None,
) -> NativeCommandResult:
    """Run a command with merged stdout/stderr, bounded timeout, and tree cleanup."""
    if os.name == "nt":
        raise HarnessError("The native lane runs on macOS or Linux.")
    merged_env = dict(os.environ)
    if environment:
        merged_env.update({k: str(v) for k, v in environment.items()})

    proc = subprocess.Popen(
        [str(file), *[str(a) for a in args]],
        stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        cwd=str(working_directory) if working_directory else None,
        env=merged_env,
        shell=False,
        start_new_session=True,
    )
    captured: list[str] = []
    captured_len = 0
    max_capture = 1024 * 1024
    log_file = None
    if log_path is not None:
        log_file = log_path.open("w", encoding="utf-8", newline="\n")

    def reader() -> None:
        nonlocal captured_len
        assert proc.stdout is not None
        try:
            for raw_line in iter(proc.stdout.readline, b""):
                line = raw_line.decode("utf-8", errors="replace")
                if echo:
                    sys.stdout.write(line)
                    sys.stdout.flush()
                elif captured_len < max_capture:
                    captured.append(line)
                    captured_len += len(line)
                if log_file is not None:
                    log_file.write(line)
                    log_file.flush()
        except OSError:
            pass

    thread = threading.Thread(target=reader, daemon=True)
    thread.start()
    timed_out = False
    try:
        proc.wait(timeout=timeout_seconds)
    except subprocess.TimeoutExpired:
        timed_out = True
        _kill_process_tree(proc)
        try:
            proc.wait(timeout=10.0)
        except subprocess.TimeoutExpired:
            pass
    finally:
        thread.join(timeout=2.0)
        if not thread.is_alive() and proc.stdout is not None:
            try:
                proc.stdout.close()
            except OSError:
                pass
        if timed_out:
            msg = f"TIMEOUT: {file} exceeded {timeout_seconds} s and was stopped.\n"
            if echo:
                sys.stdout.write(msg)
                sys.stdout.flush()
            if log_file is not None and not thread.is_alive():
                log_file.write(msg)
                log_file.flush()
        if log_file is not None and not thread.is_alive():
            log_file.close()

    return NativeCommandResult(
        exit_code=124 if timed_out else int(proc.returncode or 0),
        output="".join(captured),
        timed_out=timed_out,
    )


def get_free_tcp_port() -> int:
    """Bind an ephemeral loopback TCP port and return its port number."""
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.bind(("127.0.0.1", 0))
        return int(sock.getsockname()[1])


def set_private_file(path: Path | str, content: str) -> None:
    """Write content to path with owner-only read/write permissions on POSIX."""
    file_path = Path(path)
    file_path.write_text("", encoding="utf-8", newline="\n")
    if os.name != "nt":
        os.chmod(file_path, stat.S_IRUSR | stat.S_IWUSR)
    file_path.write_text(content, encoding="utf-8", newline="\n")


def remove_native_postgres_directory(directory: Path | str, temp_root: Path | str) -> bool:
    """Remove directory only when it is strictly <temp_root>/pcpg-<12 hex>."""
    full = Path(os.path.abspath(str(directory)).rstrip("\\/"))
    parent = Path(os.path.abspath(str(temp_root)).rstrip("\\/"))
    if full.parent != parent or not PG_TEMP_NAME_RE.fullmatch(full.name):
        raise HarnessError(f"Refusing to remove unexpected path '{full}'.")
    for _ in range(5):
        if not full.exists():
            return True
        try:
            shutil.rmtree(full)
        except OSError:
            time.sleep(0.2)
    return not full.exists()


def start_native_watchdog(
    parent_pid: int,
    directory: Path | str,
    pg_ctl: Path | str,
    data: Path | str,
) -> subprocess.Popen[Any] | None:
    """Start a detached POSIX watchdog to clean up the throwaway PostgreSQL if the parent dies."""
    if os.name == "nt":
        return None
    try:
        return subprocess.Popen(
            ["/bin/sh", "-c", _WATCHDOG_SCRIPT, "sh", str(parent_pid), str(directory), str(pg_ctl), str(data)],
            stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            shell=False,
            start_new_session=True,
        )
    except OSError:
        return None


def invoke_with_native_postgres[T](
    bin_dir: Path | str,
    body: Callable[[dict[str, str]], T],
    *,
    ready_seconds: int = 60,
    temp_root: Path | str | None = None,
    command_runner: Callable[..., NativeCommandResult] | None = None,
) -> T:
    """Start a throwaway local PostgreSQL, run body(env_vars), and always stop and delete it."""
    run_cmd = command_runner or invoke_native_command
    root_str = str(temp_root) if temp_root is not None else tempfile.gettempdir()
    root_path = Path(os.path.abspath(root_str).rstrip("\\/"))
    if len(str(root_path)) + 40 > 100 and Path("/tmp").is_dir():
        root_path = Path("/tmp")

    directory = root_path / f"pcpg-{os.urandom(6).hex()}"
    data = directory / "data"
    sock = directory / "sock"
    password_file = directory / "password"
    log = directory / "server.log"
    password = os.urandom(16).hex()
    start_attempted = False
    watchdog: subprocess.Popen[Any] | None = None
    try:
        directory.mkdir(mode=0o700 if os.name != "nt" else 0o777)
        sock.mkdir()
        set_private_file(password_file, password)
        watchdog = start_native_watchdog(os.getpid(), directory, get_postgres_tool(bin_dir, "pg_ctl"), data)
        init = run_cmd(
            str(get_postgres_tool(bin_dir, "initdb")),
            [
                "-D",
                str(data),
                "-U",
                "premierecalendar",
                "--auth-local=trust",
                "--auth-host=scram-sha-256",
                f"--pwfile={password_file}",
                "-E",
                "UTF8",
                "--no-sync",
            ],
            timeout_seconds=120,
        )
        if init.exit_code != 0:
            raise HarnessError(f"initdb failed (exit {init.exit_code}): {init.output.strip()}")

        ready = False
        port = 0
        for _attempt in range(3):
            port = get_free_tcp_port()
            options = (
                f"-c port={port} -c listen_addresses=127.0.0.1 -c unix_socket_directories={sock} "
                "-c max_connections=300 -c fsync=off -c synchronous_commit=off -c full_page_writes=off"
            )
            start_attempted = True
            started = run_cmd(
                str(get_postgres_tool(bin_dir, "pg_ctl")),
                ["start", "-D", str(data), "-l", str(log), "-o", options],
                timeout_seconds=30,
            )
            if started.exit_code != 0:
                continue
            deadline = time.monotonic() + ready_seconds
            while time.monotonic() < deadline:
                probe = run_cmd(
                    str(get_postgres_tool(bin_dir, "psql")),
                    ["-h", str(sock), "-p", str(port), "-U", "premierecalendar", "-d", "postgres", "-Atc", "select 1"],
                    environment={"PGCONNECT_TIMEOUT": "2"},
                    timeout_seconds=15,
                )
                if probe.exit_code == 0 and probe.output.strip() == "1":
                    ready = True
                    break
                time.sleep(0.1)
            break

        if not ready:
            tail = ""
            if log.is_file():
                lines = log.read_text(encoding="utf-8", errors="replace").splitlines()
                tail = "\n".join(lines[-15:])
            raise HarnessError(f"The disposable PostgreSQL did not become ready.\n{tail}")

        variables = {
            "PREMIERECALENDAR_TEST_POSTGRES": (
                f"Host=127.0.0.1;Port={port};Database=postgres;Username=premierecalendar;"
                "Timeout=60;Command Timeout=120"
            ),
            "PREMIERECALENDAR_TEST_POSTGRES_PASSWORD_FILE": str(password_file),
        }
        return body(variables)
    finally:
        if start_attempted:
            stopped = run_cmd(
                str(get_postgres_tool(bin_dir, "pg_ctl")),
                ["stop", "-D", str(data), "-m", "immediate", "-t", "20"],
                timeout_seconds=40,
            )
            pid_file = data / "postmaster.pid"
            if stopped.exit_code != 0 and pid_file.is_file() and os.name != "nt":
                import signal

                try:
                    postmaster_pid = int(pid_file.read_text(encoding="utf-8").splitlines()[0].strip())
                    os.kill(postmaster_pid, signal.SIGKILL)
                except (OSError, ValueError, IndexError):
                    pass
        if directory.exists():
            if not remove_native_postgres_directory(directory, root_path):
                print(f"The disposable PostgreSQL folder could not be removed: {directory}", file=sys.stderr)
        if watchdog is not None:
            try:
                if watchdog.poll() is None:
                    watchdog.kill()
                    watchdog.wait(timeout=2.0)
            except (OSError, subprocess.TimeoutExpired):
                pass


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Shared PremiereCalendar harness context helper.")
    parser.add_argument("--root", type=Path, default=Path(__file__).resolve().parent.parent, help="Checkout root.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        ctx = get_harness_context(args.root)
    except (HarnessError, FileNotFoundError) as exc:
        print(str(exc), file=sys.stderr)
        return 1
    payload = {
        "root": str(ctx.root),
        "primaryRoot": str(ctx.primary_root),
        "projectNamespace": ctx.project_namespace,
        "worktreeNamespace": ctx.worktree_namespace,
        "composeProject": ctx.compose_project,
        "buildRoot": str(ctx.build_root),
        "packageRoot": str(ctx.package_root),
    }
    if args.json:
        print(json.dumps(payload, indent=2))
    else:
        for key, value in payload.items():
            print(f"{key}: {value}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
