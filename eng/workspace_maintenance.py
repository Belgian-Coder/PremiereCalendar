"""Check or clean generated files inside this checkout (Python equivalent of eng/Workspace-Maintenance.ps1)."""

from __future__ import annotations

import argparse
import json
import os
import shutil
import sys
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from pathlib import Path

FILE_ATTRIBUTE_REPARSE_POINT = 0x0400
PRUNED_DIRS: frozenset[str] = frozenset(
    {
        ".git", ".worktrees", ".wt", ".secrets", ".local-data", "artifacts",
        ".dotnet", ".vs", ".idea", "node_modules", ".scratch", ".bench",
    }
)
LEAKED_DIR_NAMES: frozenset[str] = frozenset({"bin", "obj", "TestResults"})


@dataclass(frozen=True)
class MaintenancePlan:
    project_root: Path
    mode: str
    build_root: Path
    results_root: Path
    development_data_root: Path
    leaked: tuple[Path, ...]
    build_megabytes: float
    data_megabytes: float
    max_build_megabytes: int
    max_development_data_megabytes: int
    remove_development_data: bool
    clean_targets: tuple[Path, ...]
    check_errors: tuple[str, ...]


def _is_link_or_reparse(path: Path) -> bool:
    if path.is_symlink():
        return True
    try:
        info = os.lstat(path)
    except OSError:
        return False
    return bool(getattr(info, "st_file_attributes", 0) & FILE_ATTRIBUTE_REPARSE_POINT)


def _starts_with_root(path: Path, root: Path) -> bool:
    p = os.path.normpath(str(path))
    pref = os.path.normpath(str(root)).rstrip("\\/") + os.sep
    if os.name == "nt":
        return os.path.normcase(p).startswith(os.path.normcase(pref))
    return p.startswith(pref)


def get_tree_size(path: Path) -> int:
    """Return total size in bytes of regular files under path."""
    if not path.exists():
        return 0
    total = 0
    for dirpath, dirnames, filenames in os.walk(path, followlinks=False):
        dp = Path(dirpath)
        dirnames[:] = [d for d in dirnames if not _is_link_or_reparse(dp / d)]
        for name in filenames:
            try:
                total += (dp / name).lstat().st_size
            except OSError:
                continue
    return total


def _find_leaked_dirs(project_root: Path) -> list[Path]:
    leaked: list[Path] = []
    stack: list[Path] = [project_root]
    while stack:
        current = stack.pop()
        try:
            entries = list(current.iterdir())
        except OSError:
            continue
        for entry in entries:
            try:
                if not entry.is_dir() or _is_link_or_reparse(entry):
                    continue
            except OSError:
                continue
            if entry.name in PRUNED_DIRS:
                continue
            if entry.name in LEAKED_DIR_NAMES:
                leaked.append(entry)
            else:
                stack.append(entry)
    return sorted(leaked)


def _validate_clean_target(target: Path, project_root: Path) -> None:
    absolute = Path(os.path.abspath(str(target)))
    if not _starts_with_root(absolute, project_root):
        raise ValueError(f"Refusing a path outside this checkout: {absolute}")
    if not absolute.exists() and not _is_link_or_reparse(absolute):
        return
    parent = absolute.parent
    while _starts_with_root(parent, project_root):
        if _is_link_or_reparse(parent):
            raise ValueError(f"Refusing to clean through a link: {parent}")
        if parent == parent.parent:
            break
        parent = parent.parent
    if _is_link_or_reparse(absolute):
        raise ValueError(f"Refusing to clean a tree containing a link: {absolute}")
    if absolute.is_dir():
        for dirpath, dirnames, filenames in os.walk(absolute, followlinks=False):
            dp = Path(dirpath)
            for name in dirnames:
                child = dp / name
                if _is_link_or_reparse(child):
                    raise ValueError(f"Refusing to clean a tree containing a link: {absolute}")
            for name in filenames:
                if _is_link_or_reparse(dp / name):
                    raise ValueError(f"Refusing to clean a tree containing a link: {absolute}")


def plan_maintenance(
    *,
    root: Path | None = None,
    mode: str = "Check",
    max_build_megabytes: int = 1536,
    max_development_data_megabytes: int = 512,
    remove_development_data: bool = False,
) -> MaintenancePlan:
    """Inspect checkout hygiene and compute Check findings or Clean targets without mutating disk."""
    if mode not in ("Check", "Clean"):
        raise ValueError(f"Invalid mode: {mode!r}")
    if not (1 <= max_build_megabytes <= 102400):
        raise ValueError("--max-build-megabytes must be between 1 and 102400.")
    if not (1 <= max_development_data_megabytes <= 102400):
        raise ValueError("--max-development-data-megabytes must be between 1 and 102400.")

    raw_root = Path(__file__).resolve().parent.parent if root is None else root
    project_root = Path(os.path.abspath(str(raw_root)).rstrip("\\/"))
    build_root = project_root / "artifacts" / "build"
    results_root = project_root / "artifacts" / "test-results"
    data_root = project_root / ".local-data"
    leaked = tuple(_find_leaked_dirs(project_root))
    build_mb = round(get_tree_size(build_root) / (1024 * 1024), 1)
    data_mb = round(get_tree_size(data_root) / (1024 * 1024), 1)

    errors: list[str] = []
    if leaked:
        errors.append(f"Unexpected generated directories: {', '.join(str(p) for p in leaked)}. Review before cleaning.")
    if build_mb > max_build_megabytes:
        errors.append(f"Build output exceeds {max_build_megabytes} MB; review before cleaning.")
    if data_mb > max_development_data_megabytes:
        errors.append(f"Development data exceeds {max_development_data_megabytes} MB; review before resetting it.")

    targets: list[Path] = [build_root, results_root, *leaked]
    if remove_development_data:
        targets.append(data_root)
    existing_targets = tuple(t for t in targets if t.exists() or _is_link_or_reparse(t))
    if mode == "Clean":
        for target in existing_targets:
            _validate_clean_target(target, project_root)

    return MaintenancePlan(
        project_root=project_root,
        mode=mode,
        build_root=build_root,
        results_root=results_root,
        development_data_root=data_root,
        leaked=leaked,
        build_megabytes=build_mb,
        data_megabytes=data_mb,
        max_build_megabytes=max_build_megabytes,
        max_development_data_megabytes=max_development_data_megabytes,
        remove_development_data=remove_development_data,
        clean_targets=existing_targets if mode == "Clean" else (),
        check_errors=tuple(errors),
    )


def apply_maintenance(
    plan: MaintenancePlan,
    *,
    dry_run: bool = False,
    remover: Callable[[Path], None] | None = None,
) -> tuple[list[Path], int]:
    """Execute Check validation or Clean deletions (zero writes when dry_run=True)."""
    if plan.mode == "Check":
        return [], (1 if plan.check_errors else 0)
    if dry_run:
        return list(plan.clean_targets), 0
    remove = remover or shutil.rmtree
    removed: list[Path] = []
    for target in plan.clean_targets:
        _validate_clean_target(target, plan.project_root)
        if target.exists():
            remove(target)
            removed.append(target)
    return removed, 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Check or clean generated files inside this checkout.")
    parser.add_argument("--mode", choices=["Check", "Clean"], default="Check")
    parser.add_argument(
        "--max-build-megabytes", "--max-external-build-megabytes", dest="max_build_megabytes",
        type=int, default=1536,
    )
    parser.add_argument("--max-development-data-megabytes", type=int, default=512)
    parser.add_argument("--remove-development-data", action="store_true")
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true", help="Report without deleting.")
    parser.add_argument("--root", type=Path, default=None)
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        plan = plan_maintenance(
            root=args.root,
            mode=args.mode,
            max_build_megabytes=args.max_build_megabytes,
            max_development_data_megabytes=args.max_development_data_megabytes,
            remove_development_data=args.remove_development_data,
        )
        targets, code = apply_maintenance(plan, dry_run=args.dry_run)
    except ValueError as exc:
        print(str(exc), file=sys.stderr)
        return 2

    if args.json:
        print(
            json.dumps(
                {
                    "mode": plan.mode,
                    "dryRun": bool(args.dry_run),
                    "buildMegabytes": plan.build_megabytes,
                    "developmentDataMegabytes": plan.data_megabytes,
                    "leakedDirectories": [str(p) for p in plan.leaked],
                    "targets": [str(p) for p in targets],
                    "errors": list(plan.check_errors),
                },
                indent=2,
            )
        )
    else:
        print(f"This checkout's build output: {plan.build_megabytes} MB")
        print(f"This checkout's Development data: {plan.data_megabytes} MB")
        if plan.mode == "Check":
            for err in plan.check_errors:
                print(err, file=sys.stderr)
        elif args.dry_run:
            for target in targets:
                print(f"WhatIf: would remove {target}")
        else:
            for target in targets:
                print(f"Removed {target}")
    return code


if __name__ == "__main__":
    raise SystemExit(main())
