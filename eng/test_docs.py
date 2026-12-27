"""Check that repository documentation and scripts point to existing targets.

Python equivalent of eng/Test-Docs.ps1. Static and read-only.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
import unicodedata
from collections.abc import Sequence
from dataclasses import dataclass
from pathlib import Path
from urllib.parse import unquote

CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
EVIDENCE_DOCUMENTS: frozenset[str] = frozenset(
    {
        "DiscoveryReuseImprovements.md",
        "FollowUpPerformanceValidation.md",
        "MovieLoadDiagnostics.md",
        "MovieWeekSpeedValidation.md",
        "PerformanceImprovements-20261105.md",
        "PerformanceReview.md",
        "ProviderClientImprovements.md",
        "ProviderRetrievalProfile.md",
        "RetrievalImprovements.md",
        "SchedulerRecoveryImprovements.md",
        "SpeedImprovements.md",
        "SpeedReliabilityValidation.md",
        "TraceImageImprovements.md",
    }
)

_FENCE_RE = re.compile(r"^\s*(```|~~~)")
_HEADING_RE = re.compile(r"^#{1,6}\s+(.+?)\s*#*\s*$")
_DATE_STAMP_RE = re.compile(r"-\d{8}")
_LINK_RE = re.compile(r'!?\[[^\]]*\]\(([^)\s]+)(?:\s+"[^"]*")?\)')
_EXTERNAL_RE = re.compile(r"^(https?:|mailto:|tel:|data:)")
_WIN_ABS_LINK_RE = re.compile(r"^D:/Projects/PremiereCalendar/(.*)$")
_LEGACY_BUILD_RE = re.compile(r"^\.\./\.\./PremiereCalendar\.Build\.[^/\\]+[/\\]")
_WIN_ABS_CMD_RE = re.compile(r'D:\\Projects\\PremiereCalendar\\([^\s\'"`<>|*?){}]+)')
_BACKTICK_RE = re.compile(r"`([^`\r\n]+)`")
_REPO_FILE_RE = re.compile(r"^[A-Za-z0-9_.\-/\\]+\.(ps1|py|sh|md|yaml|yml|json|csproj|cs|razor|sql|props|slnx)$")
_NON_REPO_PREFIX_RE = re.compile(
    r"^(App_Data|\.secrets|appsettings|launchSettings|release-config|source-|build-metadata"
    r"|installed[\\/]|operations[\\/]|nas-docs[\\/])"
)
_BARE_TOP_LEVEL_RE = re.compile(
    r"^(README\.md|AGENTS\.md|compose[A-Za-z.]*\.yaml|global\.json|Directory\.Build\.props|PremiereCalendar\.slnx)$"
)
_ALLOWED_STALE_RE = re.compile(
    r"(?i)\bno\b|removed|no longer|not supported|unsupported|never|disabled|last release|must not|migrate"
    r"|older|former|previous|legacy|historical|old "
)
_SQLITE_RE = re.compile(r"(?i)sqlite")
_WIN_SVC_RE = re.compile(r"(?i)windows service|self-?updat|installer|update manifest")
_GH_ACTIONS_RE = re.compile(r"(?i)github actions|workflow_dispatch|\.github/workflows")
_GH_ACTIONS_ALLOW_RE = re.compile(r"(?i)do not use|not be used|without running|self-hosted|build\.yml")
_DOTNET_TEST_RE = re.compile(r"dotnet test")
_DOTNET_TEST_ALLOW_RE = re.compile(r"(?i)container|global\.json|Microsoft\.Testing|--filter-class|never|inside| not ")
_PSSCRIPTROOT_RE = re.compile(r"\$PSScriptRoot[\\/]+([A-Za-z0-9_.\-\\/]+?\.(?:ps1|py|sql|json|yaml))")
_JOIN_PATH_RE = re.compile(r"Join-Path \$PSScriptRoot '([^']+\.(?:ps1|py|sql|json|yaml))'")


@dataclass(frozen=True)
class DocsCheckResult:
    markdown_count: int
    scripts_count: int
    errors: tuple[str, ...]
    unavailable_evidence: tuple[str, ...]


def get_heading_anchors(markdown_file: Path) -> set[str]:
    """Compute GitHub-style heading anchor slugs for a Markdown file."""
    anchors: set[str] = set()
    in_fence = False
    for line in markdown_file.read_text(encoding="utf-8", errors="replace").splitlines():
        if _FENCE_RE.match(line):
            in_fence = not in_fence
            continue
        if in_fence:
            continue
        match = _HEADING_RE.match(line)
        if not match:
            continue
        slug = match.group(1).lower()
        slug = re.sub(r"[`*_~]", "", slug)
        filtered = "".join(
            ch for ch in slug if unicodedata.category(ch)[0] in ("L", "N") or ch.isspace() or ch == "-"
        )
        slug = re.sub(r"\s", "-", filtered)
        anchors.add(slug)
    return anchors


def _resolve_main_root(root: Path, main_root: Path | None = None) -> Path:
    if main_root is not None:
        return main_root.resolve()
    kwargs: dict[str, object] = {"capture_output": True, "text": True, "encoding": "utf-8", "shell": False}
    if CREATE_NO_WINDOW:
        kwargs["creationflags"] = CREATE_NO_WINDOW
    completed = subprocess.run(
        ["git", "-C", str(root), "rev-parse", "--path-format=absolute", "--git-common-dir"],
        **kwargs,
    )
    if completed.returncode != 0 or not completed.stdout.strip():
        raise RuntimeError("The documentation check must run from a Git checkout.")
    return Path(os.path.abspath(completed.stdout.strip())).parent


def _starts_with(path: Path, prefix: Path) -> bool:
    p = os.path.normpath(str(path))
    pref = os.path.normpath(str(prefix)).rstrip("\\/") + os.sep
    if os.name == "nt":
        return os.path.normcase(p).startswith(os.path.normcase(pref))
    return p.startswith(pref)


def _relative_posix(path: Path, root: Path) -> str:
    return path.resolve().relative_to(root.resolve()).as_posix()


def check_docs(
    root: Path,
    *,
    source_only: bool = False,
    main_root: Path | None = None,
) -> DocsCheckResult:
    """Validate Markdown links, anchors, referenced paths, stale statements, and script refs."""
    repo_root = root.resolve()
    primary_root = _resolve_main_root(repo_root, main_root=main_root)
    artifact_prefix = repo_root / "artifacts"
    errors: list[str] = []
    unavailable: list[str] = []
    anchor_cache: dict[Path, set[str]] = {}

    def add_problem(file_path: Path, line_no: int, message: str) -> None:
        try:
            rel = _relative_posix(file_path, repo_root)
        except ValueError:
            rel = str(file_path)
        errors.append(f"{rel}:{line_no}: {message}")

    markdown_files: list[Path] = []
    for top_name in ("README.md", "AGENTS.md"):
        candidate = repo_root / top_name
        if candidate.is_file():
            markdown_files.append(candidate)
    docs_dir = repo_root / "docs"
    if docs_dir.is_dir():
        markdown_files.extend(sorted(p for p in docs_dir.rglob("*.md") if p.is_file()))
    eng_dir = repo_root / "eng"
    if eng_dir.is_dir():
        markdown_files.extend(sorted(p for p in eng_dir.rglob("*.md") if p.is_file()))

    for file_path in markdown_files:
        relative = _relative_posix(file_path, repo_root)
        is_evidence = (
            relative.startswith("docs/releases/")
            or bool(_DATE_STAMP_RE.search(file_path.name))
            or (relative.startswith("docs/") and file_path.name in EVIDENCE_DOCUMENTS)
        )
        lines = file_path.read_text(encoding="utf-8", errors="replace").splitlines()
        directory = file_path.parent
        for idx, line in enumerate(lines, start=1):
            for match in _LINK_RE.finditer(line):
                target = match.group(1)
                if _EXTERNAL_RE.match(target):
                    continue
                if "#" in target:
                    raw_path, fragment = target.split("#", 1)
                else:
                    raw_path, fragment = target, None
                link_path = unquote(raw_path).replace("\\", "/")
                win_match = _WIN_ABS_LINK_RE.match(link_path)
                if win_match:
                    link_path = str(repo_root / win_match.group(1))
                if not link_path:
                    resolved = file_path
                elif os.path.isabs(link_path):
                    resolved = Path(os.path.abspath(link_path))
                else:
                    resolved = Path(os.path.abspath(str(directory / link_path)))

                is_local_evidence = _starts_with(resolved, artifact_prefix) or bool(_LEGACY_BUILD_RE.match(target))
                if not resolved.exists() and primary_root != repo_root and is_local_evidence:
                    if _starts_with(resolved, repo_root):
                        rel_resolved = resolved.relative_to(repo_root)
                        resolved = primary_root / rel_resolved
                    else:
                        main_dir = primary_root / Path(relative).parent
                        resolved = Path(os.path.abspath(str(main_dir / link_path)))
                if not resolved.exists():
                    if source_only and is_evidence and is_local_evidence:
                        unavailable.append(f"{relative}:{idx}: {target}")
                        continue
                    add_problem(file_path, idx, f"broken link target '{target}'")
                    continue
                if fragment and resolved.suffix.lower() == ".md":
                    if resolved not in anchor_cache:
                        anchor_cache[resolved] = get_heading_anchors(resolved)
                    if fragment.lower() not in anchor_cache[resolved]:
                        add_problem(file_path, idx, f"no heading matches the fragment '#{fragment}' in '{raw_path}'")

            for match in _WIN_ABS_CMD_RE.finditer(line):
                candidate_str = match.group(1).rstrip(".,;:")
                if re.match(r"^(\.worktrees|\.wt|artifacts|PremiereCalendar\.)", candidate_str):
                    continue
                if not re.search(r"\.[A-Za-z0-9]{1,8}$", candidate_str):
                    continue
                if not (repo_root / candidate_str.replace("\\", "/")).exists():
                    add_problem(file_path, idx, f"documented path does not exist: D:\\Projects\\PremiereCalendar\\{candidate_str}")

            if is_evidence:
                continue

            for match in _BACKTICK_RE.finditer(line):
                span = match.group(1).strip()
                if not _REPO_FILE_RE.fullmatch(span):
                    continue
                if (
                    _NON_REPO_PREFIX_RE.match(span)
                    or re.match(r"^[A-Za-z]:", span)
                    or span.startswith("/")
                    or span.startswith("\\")
                ):
                    continue
                if "/" not in span and "\\" not in span:
                    if _BARE_TOP_LEVEL_RE.fullmatch(span) and not (repo_root / span).exists():
                        add_problem(file_path, idx, f"referenced file does not exist: {span}")
                    continue
                norm = span.replace("\\", "/")
                if not any(
                    base.exists()
                    for base in (
                        repo_root / norm,
                        directory / norm,
                        repo_root / "PremiereCalendar" / norm,
                        repo_root / "docs" / norm,
                    )
                ):
                    add_problem(file_path, idx, f"referenced path does not exist: {span}")

            if _SQLITE_RE.search(line) and not _ALLOWED_STALE_RE.search(line):
                add_problem(file_path, idx, "SQLite is mentioned without saying it was removed")
            if _WIN_SVC_RE.search(line) and not _ALLOWED_STALE_RE.search(line):
                add_problem(file_path, idx, "removed Windows-service/installer/updater material is described as usable")
            if _GH_ACTIONS_RE.search(line) and not (_ALLOWED_STALE_RE.search(line) or _GH_ACTIONS_ALLOW_RE.search(line)):
                add_problem(file_path, idx, "GitHub Actions presented as part of the build or release path")
            if (
                _DOTNET_TEST_RE.search(line)
                and not _DOTNET_TEST_ALLOW_RE.search(line)
                and relative != "docs/Releasing.md"
            ):
                add_problem(file_path, idx, "'dotnet test' without saying it runs in the container")

    scripts: list[Path] = []
    if eng_dir.is_dir():
        scripts = sorted(p for p in eng_dir.rglob("*") if p.is_file() and p.suffix.lower() in (".ps1", ".py"))
    for script in scripts:
        for idx, line in enumerate(script.read_text(encoding="utf-8", errors="replace").splitlines(), start=1):
            for match in _PSSCRIPTROOT_RE.finditer(line):
                target = script.parent / match.group(1).replace("\\", "/")
                if not target.exists():
                    add_problem(script, idx, f"referenced script file does not exist: {match.group(1)}")
            for match in _JOIN_PATH_RE.finditer(line):
                target = script.parent / match.group(1).replace("\\", "/")
                if not target.exists():
                    add_problem(script, idx, f"referenced script file does not exist: {match.group(1)}")

    return DocsCheckResult(
        markdown_count=len(markdown_files),
        scripts_count=len(scripts),
        errors=tuple(errors),
        unavailable_evidence=tuple(unavailable),
    )


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Verify documentation links, anchors, paths, and script refs.")
    parser.add_argument("--source-only", action="store_true", help="Allow absent historical local evidence links.")
    parser.add_argument("--root", type=Path, default=Path(__file__).resolve().parent.parent)
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        result = check_docs(args.root, source_only=args.source_only)
    except RuntimeError as exc:
        print(str(exc), file=sys.stderr)
        return 2

    if result.unavailable_evidence:
        msg = (
            f"{len(result.unavailable_evidence)} machine-local historical evidence links unavailable; "
            "--source-only does not verify those results. Omit --source-only for the strict check."
        )
        print(f"WARNING: {msg}", file=sys.stderr)

    if args.json:
        print(
            json.dumps(
                {
                    "markdownFiles": result.markdown_count,
                    "scriptsChecked": result.scripts_count,
                    "errorCount": len(result.errors),
                    "errors": list(result.errors),
                    "unavailableEvidence": list(result.unavailable_evidence),
                },
                indent=2,
            )
        )
    elif result.errors:
        for err in result.errors:
            print(err, file=sys.stderr)
        print(f"{len(result.errors)} documentation problem(s) found.", file=sys.stderr)
    else:
        print(
            f"Documentation and script references are consistent "
            f"({result.markdown_count} Markdown files, {result.scripts_count} scripts checked)."
        )
    return 1 if result.errors else 0


if __name__ == "__main__":
    raise SystemExit(main())
