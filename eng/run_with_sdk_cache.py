"""Guard and initialize the per-lane SDK cache before exec'ing a command.

Python equivalent of eng/run-with-sdk-cache.sh. Only SDK CLI/plugin state
belongs in .sdk-cache; package scratch and HTTP cache remain with packages.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
from collections.abc import Mapping, Sequence
from dataclasses import dataclass
from pathlib import Path

OWNER_RE = re.compile(r"^[A-Za-z0-9_.-]+$")
SDK_CACHE_EXIT_CODE = 29
DEFAULT_CACHE_DIR = Path("/build/.sdk-cache")
CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


class SdkCacheError(RuntimeError):
    """Raised when the SDK cache owner, marker, or directory layout is invalid."""

    def __init__(self, message: str, exit_code: int = SDK_CACHE_EXIT_CODE) -> None:
        super().__init__(message)
        self.exit_code = exit_code


@dataclass(frozen=True)
class SdkCachePlan:
    """Validated plan for SDK cache initialization and command execution."""

    owner: str
    cache_dir: Path
    build_dir: Path
    expected_marker: str
    dotnet_dir: Path
    nuget_plugins_dir: Path
    command: tuple[str, ...]
    env_updates: dict[str, str]


def _is_symlink_or_reparse(path: Path) -> bool:
    if path.is_symlink():
        return True
    try:
        info = os.lstat(path)
    except OSError:
        return False
    attrs = getattr(info, "st_file_attributes", 0)
    return bool(attrs & 0x0400)  # FILE_ATTRIBUTE_REPARSE_POINT


def _unknown(cache_dir: Path) -> SdkCacheError:
    return SdkCacheError(f"PC_SDK_CACHE state=unknown-preserved path={cache_dir}")


def plan_sdk_cache(
    command: Sequence[str],
    *,
    owner: str | None = None,
    cache_dir: Path = DEFAULT_CACHE_DIR,
    env: Mapping[str, str] | None = None,
) -> SdkCachePlan:
    """Validate owner and command and build an immutable SDK cache plan without disk writes."""
    effective_env = os.environ if env is None else env
    resolved_owner = effective_env.get("PC_SDK_CACHE_OWNER", "") if owner is None else owner
    if not resolved_owner or not OWNER_RE.fullmatch(resolved_owner):
        raise SdkCacheError("PC_SDK_CACHE state=invalid-owner")
    cmd = tuple(str(arg) for arg in command)
    if not cmd:
        raise SdkCacheError("PC_SDK_CACHE state=missing-command")

    build_dir = cache_dir.parent
    dotnet_dir = cache_dir / "dotnet"
    nuget_plugins_dir = cache_dir / "nuget-plugins"
    env_updates = {
        "DOTNET_CLI_HOME": str(dotnet_dir),
        "NUGET_PLUGINS_CACHE_PATH": str(nuget_plugins_dir),
        "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH": "false",
        "DOTNET_GENERATE_ASPNET_CERTIFICATE": "false",
        "NUGET_EXE_NO_PROMPT": "true",
        "NuGetInteractive": "false",
        "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        "DOTNET_NOLOGO": "1",
        "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE": "true",
    }
    return SdkCachePlan(
        owner=resolved_owner,
        cache_dir=cache_dir,
        build_dir=build_dir,
        expected_marker=f"PremiereCalendarSdkCache:v1:{resolved_owner}",
        dotnet_dir=dotnet_dir,
        nuget_plugins_dir=nuget_plugins_dir,
        command=cmd,
        env_updates=env_updates,
    )


def ensure_sdk_cache(plan: SdkCachePlan) -> None:
    """Verify or atomically initialize the marked SDK cache directory."""
    cache_dir = plan.cache_dir
    build_dir = plan.build_dir
    if _is_symlink_or_reparse(build_dir) or _is_symlink_or_reparse(cache_dir):
        raise _unknown(cache_dir)

    if build_dir.exists():
        if not build_dir.is_dir():
            raise _unknown(cache_dir)
    else:
        try:
            build_dir.mkdir(exist_ok=False)
        except OSError as exc:
            raise _unknown(cache_dir) from exc

    owner_file = cache_dir / ".owner"
    if cache_dir.exists():
        if not cache_dir.is_dir() or not owner_file.is_file() or _is_symlink_or_reparse(owner_file):
            raise _unknown(cache_dir)
        try:
            actual = owner_file.read_bytes()
        except OSError as exc:
            raise _unknown(cache_dir) from exc
        if actual != plan.expected_marker.encode("utf-8"):
            raise _unknown(cache_dir)
    else:
        # A concurrent or partial initialization is preserved and refused, never adopted.
        old_umask = os.umask(0o077)
        try:
            cache_dir.mkdir(mode=0o700, exist_ok=False)
            fd = os.open(owner_file, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
            try:
                os.write(fd, plan.expected_marker.encode("utf-8"))
            finally:
                os.close(fd)
        except OSError as exc:
            raise _unknown(cache_dir) from exc
        finally:
            os.umask(old_umask)

    for subdir in (plan.dotnet_dir, plan.nuget_plugins_dir):
        if _is_symlink_or_reparse(subdir):
            raise _unknown(cache_dir)
        if subdir.exists() and not subdir.is_dir():
            raise _unknown(cache_dir)
    plan.dotnet_dir.mkdir(parents=True, exist_ok=True)
    plan.nuget_plugins_dir.mkdir(parents=True, exist_ok=True)


def apply_sdk_cache(
    plan: SdkCachePlan,
    *,
    env: Mapping[str, str] | None = None,
    exec_mode: bool | None = None,
    runner=None,
) -> int:
    """Ensure the SDK cache exists and execute the configured command."""
    ensure_sdk_cache(plan)
    merged_env = dict(os.environ if env is None else env)
    merged_env.update(plan.env_updates)

    if runner is not None:
        return int(runner(list(plan.command), merged_env))

    use_exec = (os.name != "nt") if exec_mode is None else exec_mode
    if use_exec:
        os.execvpe(plan.command[0], list(plan.command), merged_env)
        return 0  # pragma: no cover

    kwargs: dict[str, object] = {"env": merged_env, "shell": False}
    if CREATE_NO_WINDOW:
        kwargs["creationflags"] = CREATE_NO_WINDOW
        for name, stream in (("stdin", sys.stdin), ("stdout", sys.stdout), ("stderr", sys.stderr)):
            if stream is None:
                continue
            try:
                stream.fileno()
                if name != "stdin":
                    stream.flush()
                kwargs[name] = stream
            except (OSError, ValueError, AttributeError):
                pass
    completed = subprocess.run(list(plan.command), **kwargs)
    return int(completed.returncode)


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Verify or initialize the marked SDK cache and run a command.",
    )
    parser.add_argument("--cache-dir", type=Path, default=DEFAULT_CACHE_DIR, help="SDK cache directory path.")
    parser.add_argument("--owner", help="Override PC_SDK_CACHE_OWNER.")
    parser.add_argument("--dry-run", action="store_true", help="Validate and print plan without creating directories.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output for --dry-run.")
    parser.add_argument("command", nargs=argparse.REMAINDER, help="Command to execute (prefix with --).")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    cmd = list(args.command)
    if cmd and cmd[0] == "--":
        cmd = cmd[1:]
    try:
        plan = plan_sdk_cache(cmd, owner=args.owner, cache_dir=args.cache_dir)
    except SdkCacheError as exc:
        print(str(exc), file=sys.stderr)
        return exc.exit_code

    if args.dry_run:
        payload = {
            "owner": plan.owner,
            "cacheDir": str(plan.cache_dir),
            "expectedMarker": plan.expected_marker,
            "command": list(plan.command),
            "env": plan.env_updates,
            "dryRun": True,
        }
        if args.json:
            print(json.dumps(payload))
        else:
            print(f"Dry run: owner={plan.owner} cache={plan.cache_dir} command={' '.join(plan.command)}")
        return 0

    try:
        return apply_sdk_cache(plan)
    except SdkCacheError as exc:
        print(str(exc), file=sys.stderr)
        return exc.exit_code
    except FileNotFoundError as exc:
        print(str(exc), file=sys.stderr)
        return 4


if __name__ == "__main__":
    raise SystemExit(main())
