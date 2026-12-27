"""Deterministic Python 3 discovery for portable static checks (Python equivalent of eng/Python.Common.ps1)."""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import subprocess
import sys
from collections.abc import Callable, Sequence
from pathlib import Path

PYTHON_MINIMUM_MAJOR = 3
PYTHON_MINIMUM_MINOR = 10
CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
STORE_STUB_RE = re.compile(r"(?i)[\\/]WindowsApps[\\/]python3?(\.\d+)?\.exe$")


def is_python_store_stub(path: str | Path) -> bool:
    """Return True when path points to a Microsoft Store Python alias stub."""
    return bool(STORE_STUB_RE.search(str(path)))


def test_python_interpreter(
    path: str | Path,
    *,
    minimum: tuple[int, int] = (PYTHON_MINIMUM_MAJOR, PYTHON_MINIMUM_MINOR),
    run_fn: Callable[..., subprocess.CompletedProcess[str]] | None = None,
    timeout_seconds: float = 15.0,
) -> bool:
    """Return True if path executes as a Python interpreter meeting minimum (major, minor)."""
    runner = run_fn or subprocess.run
    major, minor = minimum
    kwargs: dict[str, object] = {
        "capture_output": True,
        "text": True,
        "encoding": "utf-8",
        "errors": "replace",
        "timeout": timeout_seconds,
        "shell": False,
    }
    if CREATE_NO_WINDOW:
        kwargs["creationflags"] = CREATE_NO_WINDOW
    try:
        completed = runner(
            [
                str(path),
                "-I",
                "-B",
                "-c",
                f"import sys; sys.exit(0 if sys.version_info >= ({major}, {minor}) else 1)",
            ],
            **kwargs,
        )
        return completed.returncode == 0
    except (OSError, subprocess.SubprocessError):
        return False


def find_all_executables(name: str, *, env_path: str | None = None, is_windows: bool | None = None) -> list[str]:
    """Return every executable matching name on PATH, preserving PATH order."""
    win = (os.name == "nt") if is_windows is None else is_windows
    path_value = os.environ.get("PATH", "") if env_path is None else env_path
    if not path_value:
        return []
    extensions: list[str]
    if win:
        raw_ext = os.environ.get("PATHEXT", ".COM;.EXE;.BAT;.CMD")
        extensions = [ext.strip() for ext in raw_ext.split(";") if ext.strip()]
        if Path(name).suffix:
            extensions = [""]
    else:
        extensions = [""]

    found: list[str] = []
    seen: set[str] = set()
    for entry in path_value.split(os.pathsep):
        if not entry:
            continue
        base = Path(entry.strip('"'))
        for ext in extensions:
            candidate = base / f"{name}{ext}"
            try:
                if candidate.is_file() and (win or os.access(candidate, os.X_OK)):
                    resolved = str(candidate)
                    key = resolved.lower() if win else resolved
                    if key not in seen:
                        seen.add(key)
                        found.append(resolved)
            except OSError:
                continue
    return found


def select_python_candidate(
    candidates: Sequence[str],
    *,
    probe: Callable[[str], bool] | None = None,
) -> str | None:
    """Return the first non-stub candidate that passes probe, or None."""
    check = probe or test_python_interpreter
    for candidate in candidates:
        if not candidate or is_python_store_stub(candidate):
            continue
        if check(candidate):
            return str(candidate)
    return None


def resolve_python_executable(
    requested: str | None = None,
    *,
    probe: Callable[[str], bool] | None = None,
    which_all: Callable[[str], list[str]] | None = None,
) -> str | None:
    """Resolve an explicit Python interpreter or discover the first valid python3/python on PATH."""
    check = probe or test_python_interpreter
    if requested:
        candidate = requested
        if not Path(candidate).is_file():
            located = shutil.which(requested)
            if not located:
                raise FileNotFoundError(f"Could not find Python executable '{requested}'.")
            candidate = located
        if not check(candidate):
            raise RuntimeError(
                f"'{requested}' is not a working Python {PYTHON_MINIMUM_MAJOR}.{PYTHON_MINIMUM_MINOR} or newer."
            )
        return str(candidate)

    finder = which_all or find_all_executables
    candidates: list[str] = []
    for name in ("python3", "python"):
        candidates.extend(finder(name))
    return select_python_candidate(candidates, probe=check)


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Discover a Python 3.10+ interpreter (skipping Store stubs).")
    parser.add_argument("--requested", help="Explicit Python executable path or command name.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        resolved = resolve_python_executable(args.requested)
    except FileNotFoundError as exc:
        print(str(exc), file=sys.stderr)
        return 4
    except RuntimeError as exc:
        print(str(exc), file=sys.stderr)
        return 1

    if args.json:
        print(json.dumps({"executable": resolved}))
    elif resolved:
        print(resolved)
    else:
        print(f"No Python {PYTHON_MINIMUM_MAJOR}.{PYTHON_MINIMUM_MINOR}+ interpreter found.", file=sys.stderr)
        return 4
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
