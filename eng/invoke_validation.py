"""Change-aware validation entry point (Python equivalent of eng/Invoke-Validation.ps1)."""

from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import time
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from datetime import datetime
from pathlib import Path
from typing import Any

try:
    from . import static_checks_common as scc
except ImportError:
    _SCRIPT_DIR = str(Path(__file__).resolve().parent)
    if _SCRIPT_DIR not in sys.path:
        sys.path.insert(0, _SCRIPT_DIR)
    import static_checks_common as scc


@dataclass(frozen=True)
class ValidationPlan:
    root: Path
    all_checks: bool
    base: str
    classification: scc.ChangeClassification | None
    selected: tuple[scc.StaticCheck, ...]
    follow_up: tuple[scc.FollowUpCommand, ...]
    impact: scc.TestImpactResult | None
    impact_seconds: float
    full_suites: bool
    throttle_limit: int
    timeout_seconds: int
    python_executable: str | None


def _format_follow_up(cmd: scc.FollowUpCommand) -> str:
    quoted = [f"'{arg}'" if ("," in arg or " " in arg) else arg for arg in cmd.arguments]
    return f"pwsh -NoProfile -File {cmd.file} {' '.join(quoted)}"


def _get_merge_base(root: Path, base: str) -> str:
    kwargs: dict[str, Any] = {"capture_output": True, "text": True, "encoding": "utf-8", "shell": False}
    if scc.CREATE_NO_WINDOW:
        kwargs["creationflags"] = scc.CREATE_NO_WINDOW
    completed = subprocess.run(["git", "-C", str(root), "merge-base", "HEAD", base], **kwargs)
    if completed.returncode != 0 or not completed.stdout.strip():
        raise RuntimeError(f"Could not find a merge-base between HEAD and '{base}'.")
    return completed.stdout.strip()


def plan_validation(
    *,
    root: Path | None = None,
    changed: bool = False,
    all_checks: bool = False,
    base: str = "origin/main",
    full_suites: bool = False,
    throttle_limit: int | None = None,
    timeout_seconds: int = 1200,
    python_executable: str | None = None,
    changed_paths_provider: Callable[[Path, str], Sequence[str]] | None = None,
    impact_index: Sequence[scc.TestImpactFile] | None = None,
    test_counts: dict[str, int] | None = None,
) -> ValidationPlan:
    """Classify changes and select static checks and follow-ups without mutating anything."""
    if all_checks and changed:
        raise ValueError("Use either --all or --changed.")
    repo_root = Path(__file__).resolve().parent.parent if root is None else root.resolve()
    throttle = (os.cpu_count() or 1) if throttle_limit is None else throttle_limit
    if not (1 <= throttle <= 256):
        raise ValueError("throttle_limit must be between 1 and 256.")
    if not (10 <= timeout_seconds <= 7200):
        raise ValueError("timeout_seconds must be between 10 and 7200.")

    table = scc.get_static_check_table()
    if all_checks:
        return ValidationPlan(
            root=repo_root,
            all_checks=True,
            base=base,
            classification=None,
            selected=tuple(table),
            follow_up=(),
            impact=None,
            impact_seconds=0.0,
            full_suites=full_suites,
            throttle_limit=throttle,
            timeout_seconds=timeout_seconds,
            python_executable=python_executable,
        )

    get_paths = changed_paths_provider or scc.get_changed_paths
    changed_paths = list(get_paths(repo_root, base))
    classification = scc.get_change_classification(changed_paths, table)
    if not classification.paths:
        selected = tuple(c for c in table if c.name == "GitDiffCheck")
    elif classification.run_all:
        selected = tuple(table)
    else:
        wanted = set(classification.static_names)
        selected = tuple(c for c in table if c.name in wanted)

    follow_up = scc.get_app_follow_up_commands(classification, repo_root)
    impact: scc.TestImpactResult | None = None
    impact_seconds = 0.0
    if classification.suites and not full_suites:
        started = time.monotonic()
        counts = (
            scc.get_test_count_index(scc.get_test_result_roots(repo_root))
            if test_counts is None
            else test_counts
        )
        impact = scc.get_test_impact(repo_root, classification.paths, counts, index=impact_index)
        impact_seconds = time.monotonic() - started
        narrowed = scc.get_test_impact_commands(impact, repo_root)
        if narrowed:
            follow_up = narrowed

    return ValidationPlan(
        root=repo_root,
        all_checks=False,
        base=base,
        classification=classification,
        selected=selected,
        follow_up=tuple(follow_up),
        impact=impact,
        impact_seconds=impact_seconds,
        full_suites=full_suites,
        throttle_limit=throttle,
        timeout_seconds=timeout_seconds,
        python_executable=python_executable,
    )


def apply_validation(
    plan: ValidationPlan,
    *,
    run_follow_ups: bool = False,
    is_windows_host: bool | None = None,
    python_resolver: Callable[[str | None], str | None] | None = None,
    check_runner: Callable[[scc.StaticCheckCommand, Path, int], scc.StaticCheckResult] | None = None,
    follow_up_runner: Callable[[scc.FollowUpCommand], int] | None = None,
    merge_base_provider: Callable[[Path, str], str] | None = None,
    pwsh_exe: str | None = None,
    logs_dir: Path | None = None,
) -> tuple[int, dict[str, Any]]:
    """Run static checks and optionally follow-up commands."""
    python_exe = scc.resolve_static_python(plan.python_executable, plan.selected, resolver=python_resolver)
    commands: list[scc.StaticCheckCommand] = []
    merge_base: str | None = None
    if not plan.all_checks and any(c.name == "GitDiffCheck" for c in plan.selected):
        get_mb = merge_base_provider or _get_merge_base
        merge_base = get_mb(plan.root, plan.base)

    for check in plan.selected:
        cmd = scc.to_static_check_command(check, plan.root, python_exe, pwsh_exe=pwsh_exe)
        if check.name == "GitDiffCheck" and merge_base:
            cmd = scc.StaticCheckCommand(
                name=cmd.name,
                file_name=cmd.file_name,
                arguments=("-C", str(plan.root), "diff", "--check", merge_base),
                working_directory=cmd.working_directory,
                weight=cmd.weight,
                group=cmd.group,
            )
        commands.append(cmd)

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
    failed = [r for r in results if r.status != "PASS"]
    outcome: dict[str, Any] = {
        "logs": str(target_logs),
        "wallSeconds": round(wall, 3),
        "failedCount": len(failed),
        "results": [
            {"name": r.name, "status": r.status, "exitCode": r.exit_code, "seconds": r.seconds, "log": str(r.log)}
            for r in sorted(results, key=lambda item: item.name)
        ],
        "followUpResults": [],
        "skippedFollowUps": [],
    }
    if failed:
        return 1, outcome

    if plan.follow_up and run_follow_ups:
        win = (os.name == "nt") if is_windows_host is None else is_windows_host
        runnable = scc.select_runnable_follow_ups(plan.follow_up, win)
        outcome["lane"] = runnable.lane
        outcome["skippedFollowUps"] = [cmd.label for cmd in runnable.skipped]
        for cmd in runnable.run:
            if follow_up_runner is not None:
                code = int(follow_up_runner(cmd))
            else:
                exe = pwsh_exe or scc.get_pwsh_executable()
                kwargs: dict[str, Any] = {"shell": False}
                if scc.CREATE_NO_WINDOW:
                    kwargs["creationflags"] = scc.CREATE_NO_WINDOW
                completed = subprocess.run([exe, "-NoProfile", "-File", str(cmd.file), *cmd.arguments], **kwargs)
                code = int(completed.returncode)
            outcome["followUpResults"].append({"label": cmd.label, "exitCode": code})
            if code != 0:
                return 1, outcome
    return 0, outcome


def _plan_payload(plan: ValidationPlan) -> dict[str, Any]:
    return {
        "planOnly": True,
        "all": plan.all_checks,
        "base": plan.base,
        "changedPaths": list(plan.classification.paths) if plan.classification else [],
        "docsOnly": plan.classification.docs_only if plan.classification else False,
        "browserNeeded": plan.classification.browser_needed if plan.classification else False,
        "staticChecks": [c.name for c in plan.selected],
        "reasons": list(plan.classification.reasons) if plan.classification else [],
        "followUp": [
            {"label": c.label, "file": str(c.file), "arguments": list(c.arguments), "command": _format_follow_up(c)}
            for c in plan.follow_up
        ],
    }


def _print_plan(plan: ValidationPlan) -> None:
    if plan.classification is not None:
        if plan.impact is not None:
            print(f"Test impact selection ({plan.impact_seconds:.1f} s):")
            report = scc.format_test_impact_report(plan.impact)
            if report:
                print(report)
            print(
                "Narrowed runs are feedback only: the complete suites run once per release candidate "
                "(release step 6). Add --full-suites to run whole suites now."
            )
        elif plan.full_suites and plan.classification.suites:
            print("--full-suites: whole suites, no test impact selection.")
        print(f"Changed paths: {len(plan.classification.paths)} (base {plan.base}).")
        for reason in plan.classification.reasons[:25]:
            print(f"  {reason}")
        if len(plan.classification.reasons) > 25:
            print(f"  ... {len(plan.classification.reasons) - 25} more")
        if plan.classification.docs_only:
            print("Documentation only: Test-Docs and git diff --check.")
    print(f"Static checks: {', '.join(c.name for c in plan.selected)}")
    for cmd in plan.follow_up:
        print(f"Builder step: {_format_follow_up(cmd)}")
    if plan.classification and plan.classification.browser_needed:
        print(
            "Browser checks (prepared glibc browser image, run after the service suites) "
            "are required before release for these UI/browser changes."
        )


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Change-aware validation entry point.")
    parser.add_argument("--changed", action="store_true", help="Validate changed paths against --base (default).")
    parser.add_argument("--base", default="origin/main", help="Base ref for --changed (default origin/main).")
    parser.add_argument("--all", dest="all_checks", action="store_true", help="Run the complete static lane.")
    parser.add_argument("--run", action="store_true", help="Execute follow-up app commands after static checks pass.")
    parser.add_argument("--full-suites", action="store_true", help="Disable test impact narrowing.")
    parser.add_argument("--plan", "--dry-run", dest="plan", action="store_true", help="Print plan without running.")
    parser.add_argument("--throttle-limit", type=int, default=max(1, os.cpu_count() or 1), help="Max concurrent checks.")
    parser.add_argument("--python-executable", help="Existing Python 3.10+ interpreter path.")
    parser.add_argument("--timeout-seconds", type=int, default=1200, help="Per-check timeout (10..7200).")
    parser.add_argument("--root", type=Path, help="Repository root.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        plan = plan_validation(
            root=args.root,
            changed=args.changed,
            all_checks=args.all_checks,
            base=args.base,
            full_suites=args.full_suites,
            throttle_limit=args.throttle_limit,
            timeout_seconds=args.timeout_seconds,
            python_executable=args.python_executable,
        )
    except (ValueError, RuntimeError) as exc:
        print(str(exc), file=sys.stderr)
        return 2

    if args.plan:
        if args.json:
            print(json.dumps(_plan_payload(plan), indent=2))
        else:
            _print_plan(plan)
            print("Plan only: nothing was run.")
        return 0

    try:
        exit_code, outcome = apply_validation(plan, run_follow_ups=args.run)
    except (FileNotFoundError, RuntimeError) as exc:
        print(str(exc), file=sys.stderr)
        return 4

    if args.json:
        print(json.dumps({"plan": _plan_payload(plan), **outcome}, indent=2))
    else:
        _print_plan(plan)
        results = [
            scc.StaticCheckResult(r["name"], r["status"], r["exitCode"], r["seconds"], Path(r["log"]))
            for r in outcome["results"]
        ]
        print(scc.format_static_check_summary(results, outcome["wallSeconds"]))
        if outcome["failedCount"] > 0:
            print("Static checks failed; builder commands were not started.", file=sys.stderr)
        elif plan.follow_up:
            if args.run:
                for item in outcome["followUpResults"]:
                    status = "passed" if item["exitCode"] == 0 else f"failed (exit {item['exitCode']})"
                    print(f"== {item['label']}: {status}")
                if outcome["skippedFollowUps"]:
                    print(
                        "Not run here (needs the Windows/WSL builder): "
                        + "; ".join(outcome["skippedFollowUps"])
                    )
            else:
                print(
                    "Static checks passed. Required app follow-up (listed above; add --run to execute) "
                    "is not release acceptance."
                )
        else:
            print("Static checks passed. Scoped feedback only: not release acceptance.")
    return exit_code


if __name__ == "__main__":
    raise SystemExit(main())
