"""Run portable static checks concurrently (Python equivalent of eng/Invoke-StaticChecks.ps1)."""

from __future__ import annotations

import argparse
import json
import os
import sys
import time
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from datetime import datetime
from pathlib import Path

try:
    from . import static_checks_common as scc
except ImportError:
    _SCRIPT_DIR = str(Path(__file__).resolve().parent)
    if _SCRIPT_DIR not in sys.path:
        sys.path.insert(0, _SCRIPT_DIR)
    import static_checks_common as scc


@dataclass(frozen=True)
class StaticChecksPlan:
    root: Path
    selected: tuple[scc.StaticCheck, ...]
    throttle_limit: int
    timeout_seconds: int
    python_executable: str | None


def plan_static_checks(
    *,
    root: Path | None = None,
    only: Sequence[str] | None = None,
    exclude: Sequence[str] | None = None,
    throttle_limit: int | None = None,
    timeout_seconds: int = 1200,
    python_executable: str | None = None,
) -> StaticChecksPlan:
    """Select checks and validate parameters without executing anything or writing files."""
    repo_root = Path(__file__).resolve().parent.parent if root is None else root.resolve()
    throttle = (os.cpu_count() or 1) if throttle_limit is None else throttle_limit
    if not (1 <= throttle <= 256):
        raise ValueError("throttle_limit must be between 1 and 256.")
    if not (10 <= timeout_seconds <= 7200):
        raise ValueError("timeout_seconds must be between 10 and 7200.")
    selected = scc.select_static_checks(scc.get_static_check_table(), only, exclude)
    if not selected:
        raise ValueError("No static checks selected.")
    return StaticChecksPlan(
        root=repo_root,
        selected=tuple(selected),
        throttle_limit=throttle,
        timeout_seconds=timeout_seconds,
        python_executable=python_executable,
    )


def apply_static_checks(
    plan: StaticChecksPlan,
    *,
    python_resolver: Callable[[str | None], str | None] | None = None,
    check_runner: Callable[[scc.StaticCheckCommand, Path, int], scc.StaticCheckResult] | None = None,
    pwsh_exe: str | None = None,
    logs_dir: Path | None = None,
) -> tuple[list[scc.StaticCheckResult], float, Path]:
    """Execute the planned static checks and return (results, wall_seconds, logs_dir)."""
    python_exe = scc.resolve_static_python(plan.python_executable, plan.selected, resolver=python_resolver)
    commands = [
        scc.to_static_check_command(check, plan.root, python_exe, pwsh_exe=pwsh_exe)
        for check in plan.selected
    ]
    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    target_logs = logs_dir or (plan.root / "artifacts" / "static-checks" / f"{stamp}-{os.getpid()}")
    started = time.monotonic()
    results = scc.invoke_static_check_set(
        commands,
        target_logs,
        plan.throttle_limit,
        plan.timeout_seconds,
        runner=check_runner,
    )
    wall = time.monotonic() - started
    return results, wall, target_logs


def _plan_payload(plan: StaticChecksPlan) -> dict[str, object]:
    return {
        "planOnly": True,
        "throttleLimit": plan.throttle_limit,
        "timeoutSeconds": plan.timeout_seconds,
        "checks": [
            {
                "name": c.name,
                "kind": c.kind,
                "command": " ".join(part for part in (c.path, " ".join(c.args)) if part).strip(),
                "python": c.uses_python,
                "weight": c.weight,
                "serialGroup": c.group,
            }
            for c in plan.selected
        ],
    }


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Run portable static checks concurrently.")
    parser.add_argument("--only", action="append", default=[], help="Check names/wildcards to include.")
    parser.add_argument("--exclude", action="append", default=[], help="Check names/wildcards to skip.")
    parser.add_argument(
        "--throttle-limit",
        type=int,
        default=max(1, os.cpu_count() or 1),
        help="Maximum concurrent checks (1..256).",
    )
    parser.add_argument("--python-executable", help="Existing Python 3.10+ interpreter path.")
    parser.add_argument("--timeout-seconds", type=int, default=1200, help="Per-check timeout (10..7200).")
    parser.add_argument("--plan", "--dry-run", dest="plan", action="store_true", help="Print plan without running.")
    parser.add_argument("--root", type=Path, help="Repository root (defaults to parent of eng/).")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        plan = plan_static_checks(
            root=args.root,
            only=args.only,
            exclude=args.exclude,
            throttle_limit=args.throttle_limit,
            timeout_seconds=args.timeout_seconds,
            python_executable=args.python_executable,
        )
    except ValueError as exc:
        print(str(exc), file=sys.stderr)
        return 2

    if args.plan:
        if args.json:
            print(json.dumps(_plan_payload(plan), indent=2))
        else:
            width = max(4, max(len(c.name) for c in plan.selected))
            print(f"{'Name'.ljust(width)}  {'Kind':<6}  {'Python':<6}  {'Weight':>6}  {'Group':<7}  Command")
            for c in plan.selected:
                cmd = " ".join(part for part in (c.path, " ".join(c.args)) if part).strip()
                print(f"{c.name.ljust(width)}  {c.kind:<6}  {str(c.uses_python):<6}  {c.weight:>6g}  {c.group:<7}  {cmd}")
            print(
                f"Plan only: nothing was run. Throttle {plan.throttle_limit}; "
                "logs would go to artifacts/static-checks/<timestamp>/."
            )
        return 0

    try:
        results, wall, logs_dir = apply_static_checks(plan)
    except (FileNotFoundError, RuntimeError) as exc:
        print(str(exc), file=sys.stderr)
        return 4

    failed = [r for r in results if r.status != "PASS"]
    if args.json:
        print(
            json.dumps(
                {
                    "logs": str(logs_dir),
                    "wallSeconds": round(wall, 3),
                    "failedCount": len(failed),
                    "results": [
                        {
                            "name": r.name,
                            "status": r.status,
                            "exitCode": r.exit_code,
                            "seconds": r.seconds,
                            "log": str(r.log),
                        }
                        for r in sorted(results, key=lambda item: item.name)
                    ],
                },
                indent=2,
            )
        )
    else:
        print(f"Running {len(plan.selected)} static check(s), up to {plan.throttle_limit} at once; logs: {logs_dir}")
        print(scc.format_static_check_summary(results, wall))
        print("Static checks are scoped feedback; they are not release acceptance.")
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
