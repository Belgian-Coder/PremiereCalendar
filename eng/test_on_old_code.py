"""Prove that new tests fail without the change they belong to (Python equivalent of eng/Test-OnOldCode.ps1)."""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import subprocess
import sys
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from pathlib import Path
from typing import Any

CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
BASE_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_./~^-]*$")
OLD_PATH_RE = re.compile(r"^PremiereCalendar(/[^,]+)?$")
TOTAL_RE = re.compile(r"Total: ([1-9]\d*), Errors: (\d+), Failed: (\d+), Skipped: (\d+)")
INTERESTING_RE = re.compile(r"\[FAIL\]|Total: | error |No test matches")


@dataclass(frozen=True)
class OldCodePlan:
    root: Path
    primary: Path
    proof_dir: Path
    base: str
    head: str
    old_commit: str
    project: str
    classes: tuple[str, ...]
    methods: tuple[str, ...]
    old_paths: tuple[str, ...]
    changed_app_files: tuple[str, ...]
    test_files_to_copy: tuple[str, ...]


def _split_csv(items: Sequence[str]) -> list[str]:
    out: list[str] = []
    for item in items:
        for part in item.split(","):
            if part:
                out.append(part)
    return out


def _default_git_runner(folder: Path, arguments: Sequence[str]) -> list[str]:
    kwargs: dict[str, Any] = {"capture_output": True, "text": True, "encoding": "utf-8", "shell": False}
    if CREATE_NO_WINDOW:
        kwargs["creationflags"] = CREATE_NO_WINDOW
    completed = subprocess.run(["git", "-C", str(folder), *arguments], **kwargs)
    if completed.returncode != 0:
        detail = (completed.stderr or completed.stdout).strip()
        raise RuntimeError(f"git {' '.join(arguments)} failed: {detail}")
    return [line for line in completed.stdout.splitlines() if line]


def plan_old_code_proof(
    *,
    base: str,
    project: str,
    classes: Sequence[str] = (),
    methods: Sequence[str] = (),
    old_paths: Sequence[str] = ("PremiereCalendar",),
    root: Path | None = None,
    git_runner: Callable[[Path, Sequence[str]], list[str]] | None = None,
) -> OldCodePlan:
    """Validate refs, detect changed application and test files, and plan the .wt/proof run."""
    if not BASE_RE.fullmatch(base):
        raise ValueError(f"Invalid --base ref: {base!r}")
    if project not in ("Unit", "Component", "Integration"):
        raise ValueError(f"Invalid --project: {project!r}")
    normalized_old = tuple(_split_csv(old_paths))
    if not normalized_old:
        raise ValueError("At least one --old-path is required.")
    for item in normalized_old:
        if not OLD_PATH_RE.fullmatch(item):
            raise ValueError(f"Invalid --old-path entry: {item!r}")

    repo_root = Path(__file__).resolve().parent.parent if root is None else root.resolve()
    run_git = git_runner or _default_git_runner
    common = run_git(repo_root, ["rev-parse", "--path-format=absolute", "--git-common-dir"])[0]
    primary = Path(os.path.abspath(common)).parent
    proof_dir = primary / ".wt" / "proof"
    head = run_git(repo_root, ["rev-parse", "HEAD"])[0]
    old_commit = run_git(repo_root, ["rev-parse", "--verify", f"{base}^{{commit}}"])[0]
    changed = list(
        dict.fromkeys(
            run_git(repo_root, ["diff", "--name-only", old_commit, "--", *normalized_old])
            + run_git(repo_root, ["ls-files", "--others", "--exclude-standard", "--", *normalized_old])
        )
    )
    if not changed:
        raise RuntimeError(f"The application code of {base} is the same as yours.")
    if proof_dir.exists():
        raise RuntimeError(
            f"{proof_dir} exists: another proof runs, or one was cut off. "
            f'Look at it, then remove it with: git worktree remove --force "{proof_dir}"'
        )
    tests = list(
        dict.fromkeys(
            run_git(repo_root, ["diff", "--name-only", "--diff-filter=d", "HEAD", "--", "tests"])
            + run_git(repo_root, ["ls-files", "--others", "--exclude-standard", "--", "tests"])
        )
    )
    return OldCodePlan(
        root=repo_root,
        primary=primary,
        proof_dir=proof_dir,
        base=base,
        head=head,
        old_commit=old_commit,
        project=project,
        classes=tuple(_split_csv(classes)),
        methods=tuple(_split_csv(methods)),
        old_paths=normalized_old,
        changed_app_files=tuple(changed),
        test_files_to_copy=tuple(tests),
    )


def _default_test_runner(plan: OldCodePlan) -> tuple[int, str]:
    script = plan.proof_dir / "eng" / "test_quick.py"
    if script.is_file():
        cmd = [sys.executable, "-B", str(script), "--project", plan.project]
        if plan.classes:
            cmd.extend(["--class", ",".join(plan.classes)])
        if plan.methods:
            cmd.extend(["--method", ",".join(plan.methods)])
    else:
        pwsh = shutil.which("pwsh.exe" if os.name == "nt" else "pwsh")
        if not pwsh:
            raise FileNotFoundError("Could not locate test_quick.py or pwsh.")
        cmd = [pwsh, "-NoProfile", "-File", str(plan.proof_dir / "eng" / "Test-Quick.ps1"), "-Project", plan.project]
        if plan.classes:
            cmd.extend(["-Class", ",".join(plan.classes)])
        if plan.methods:
            cmd.extend(["-Method", ",".join(plan.methods)])
    kwargs: dict[str, Any] = {"capture_output": True, "text": True, "encoding": "utf-8", "shell": False}
    if CREATE_NO_WINDOW:
        kwargs["creationflags"] = CREATE_NO_WINDOW
    completed = subprocess.run(cmd, **kwargs)
    return int(completed.returncode), (completed.stdout or "") + (completed.stderr or "")


def apply_old_code_proof(
    plan: OldCodePlan,
    *,
    git_runner: Callable[[Path, Sequence[str]], list[str]] | None = None,
    test_runner: Callable[[OldCodePlan], tuple[int, str]] | None = None,
) -> tuple[int, str]:
    """Create .wt/proof, overlay new tests and old app files, run tests, and clean up."""
    run_git = git_runner or _default_git_runner
    run_test = test_runner or _default_test_runner
    created = False
    code = 2
    message = "Nothing proved: the tests did not run. When they do not compile with the old code, name only the changed files in --old-path."
    try:
        run_git(plan.primary, ["worktree", "add", "--detach", str(plan.proof_dir), plan.head])
        created = True
        for rel in plan.test_files_to_copy:
            dest = plan.proof_dir / rel.replace("/", os.sep)
            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(plan.root / rel.replace("/", os.sep), dest)
        for path in plan.old_paths:
            added = run_git(plan.root, ["diff", "--name-only", "--diff-filter=A", plan.old_commit, plan.head, "--", path])
            for rel in added:
                target = plan.proof_dir / rel.replace("/", os.sep)
                if target.is_file():
                    target.unlink()
            if run_git(plan.root, ["ls-tree", "--name-only", plan.old_commit, "--", path]):
                run_git(plan.proof_dir, ["checkout", plan.old_commit, "--", path])

        _test_rc, output = run_test(plan)
        highlighted = [line.strip() for line in output.splitlines() if INTERESTING_RE.search(line)]
        match = TOTAL_RE.search(output)
        if match:
            total = int(match.group(1))
            failed = int(match.group(2)) + int(match.group(3))
            code = 0 if failed == total else 1
            summary = (
                f"Proved: all {total} tests fail on the old code."
                if code == 0
                else f"NOT proved: {total - failed} of {total} tests pass on the old code (or were skipped)."
            )
            message = "\n".join([*highlighted, summary])
        else:
            message = "\n".join([*highlighted, message]) if highlighted else message
        return code, message
    finally:
        if created:
            try:
                run_git(plan.primary, ["worktree", "remove", "--force", str(plan.proof_dir)])
            except Exception:
                pass
            if plan.proof_dir.exists():
                shutil.rmtree(plan.proof_dir, ignore_errors=True)
                try:
                    run_git(plan.primary, ["worktree", "prune"])
                except Exception:
                    pass
            if plan.proof_dir.exists():
                print(f"WARNING: {plan.proof_dir} could not be removed completely.", file=sys.stderr)


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Prove that new tests fail on old application code.")
    parser.add_argument("--base", required=True, help="Commit or branch without the change.")
    parser.add_argument("--project", required=True, choices=["Unit", "Component", "Integration"])
    parser.add_argument("--class", dest="classes", action="append", default=[], help="Class names (comma-separated).")
    parser.add_argument("--method", dest="methods", action="append", default=[], help="Method substrings.")
    parser.add_argument("--old-path", dest="old_paths", action="append", default=[], help="Paths under PremiereCalendar.")
    parser.add_argument("--dry-run", "--plan", dest="dry_run", action="store_true", help="Plan without creating worktree.")
    parser.add_argument("--root", type=Path, default=None)
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    old_paths = args.old_paths if args.old_paths else ["PremiereCalendar"]
    try:
        plan = plan_old_code_proof(
            base=args.base,
            project=args.project,
            classes=args.classes,
            methods=args.methods,
            old_paths=old_paths,
            root=args.root,
        )
    except Exception as exc:
        print(f"Nothing proved: {exc}", file=sys.stderr)
        return 2

    if args.dry_run:
        payload = {
            "dryRun": True,
            "base": plan.base,
            "oldCommit": plan.old_commit,
            "head": plan.head,
            "proofDir": str(plan.proof_dir),
            "project": plan.project,
            "classes": list(plan.classes),
            "methods": list(plan.methods),
            "oldPaths": list(plan.old_paths),
            "changedAppFiles": list(plan.changed_app_files),
            "testFilesToCopy": list(plan.test_files_to_copy),
        }
        if args.json:
            print(json.dumps(payload, indent=2))
        else:
            for k, v in payload.items():
                print(f"{k}: {v}")
        return 0

    try:
        code, message = apply_old_code_proof(plan)
    except Exception as exc:
        print(f"Nothing proved: {exc}", file=sys.stderr)
        return 2

    if args.json:
        print(json.dumps({"exitCode": code, "message": message}, indent=2))
    else:
        print(message)
    return code


if __name__ == "__main__":
    raise SystemExit(main())
