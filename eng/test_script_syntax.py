"""Parse every PowerShell, Python, shell, and SQL script without running it.

Python equivalent of eng/Test-ScriptSyntax.ps1. Compiles Python sources in
memory so zero __pycache__ artifacts are written.
"""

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

try:
    from . import python_common
except ImportError:
    _SCRIPT_DIR = str(Path(__file__).resolve().parent)
    if _SCRIPT_DIR not in sys.path:
        sys.path.insert(0, _SCRIPT_DIR)
    import python_common

CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
SCRIPT_SUFFIXES: frozenset[str] = frozenset({".ps1", ".py", ".sh", ".sql"})
LF_REQUIRED_SUFFIXES: frozenset[str] = frozenset({".py", ".sh", ".sql"})
TYPED_ARRAY_IF_RE = re.compile(r"^\s*\[[A-Za-z.]+\[\]\]\s*\$\w+\s*=\s*if\s*\(")


@dataclass(frozen=True)
class SyntaxCheckResult:
    ps_checked: int
    py_checked: int
    total_files: int
    problems: tuple[str, ...]


def compile_python_file_in_memory(path: Path) -> str | None:
    """Compile a Python source file in memory without writing bytecode; return error or None."""
    try:
        source = path.read_text(encoding="utf-8")
        compile(source, str(path), "exec")
        return None
    except (SyntaxError, UnicodeError, OSError) as exc:
        return f"{path}: {exc}"


def _list_repo_scripts(root: Path) -> list[Path]:
    kwargs: dict[str, Any] = {"capture_output": True, "text": True, "encoding": "utf-8", "shell": False}
    if CREATE_NO_WINDOW:
        kwargs["creationflags"] = CREATE_NO_WINDOW
    completed = subprocess.run(
        ["git", "-C", str(root), "ls-files", "-z", "--cached", "--others", "--exclude-standard"],
        **kwargs,
    )
    if completed.returncode != 0:
        raise RuntimeError("git ls-files failed.")
    files: list[Path] = []
    for entry in completed.stdout.split("\x00"):
        if not entry:
            continue
        candidate = root / entry.replace("/", os.sep)
        if candidate.suffix.lower() in SCRIPT_SUFFIXES and candidate.is_file():
            files.append(candidate)
    return files


def _parse_ps1_batch_with_pwsh(
    files: Sequence[Path],
    root: Path,
    *,
    pwsh_exe: str | None = None,
) -> list[str]:
    if not files:
        return []
    exe = pwsh_exe or shutil.which("pwsh.exe" if os.name == "nt" else "pwsh")
    if not exe:
        return ["PowerShell 7 (pwsh) is required to parse .ps1 files."]
    script = r"""
$items = [Console]::In.ReadToEnd() | ConvertFrom-Json
$errs = @()
foreach ($path in $items) {
    $tokens = $null; $parseErrors = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$parseErrors)
    foreach ($e in $parseErrors) {
        $errs += [pscustomobject]@{ path = $path; line = $e.Extent.StartLineNumber; message = $e.Message }
    }
}
ConvertTo-Json -InputObject @($errs) -Compress
"""
    kwargs: dict[str, Any] = {
        "input": json.dumps([str(p) for p in files]),
        "capture_output": True,
        "text": True,
        "encoding": "utf-8",
        "shell": False,
    }
    if CREATE_NO_WINDOW:
        kwargs["creationflags"] = CREATE_NO_WINDOW
    completed = subprocess.run([exe, "-NoProfile", "-NonInteractive", "-Command", script], **kwargs)
    if completed.returncode != 0:
        return [f"PowerShell syntax parser failed: {completed.stderr.strip() or completed.stdout.strip()}"]
    try:
        rows = json.loads(completed.stdout.strip() or "[]")
    except ValueError as exc:
        return [f"Invalid JSON from PowerShell parser: {exc}"]
    problems: list[str] = []
    for row in rows:
        try:
            rel = Path(row["path"]).resolve().relative_to(root.resolve()).as_posix()
        except ValueError:
            rel = str(row["path"])
        problems.append(f"{rel}:{row['line']}: {row['message']}")
    return problems


def check_script_syntax(
    root: Path,
    *,
    files: Sequence[Path] | None = None,
    python_executable: str | None = None,
    pwsh_executable: str | None = None,
    ps1_parser: Callable[[Sequence[Path], Path], list[str]] | None = None,
    py_checker: Callable[[Sequence[Path], str | None], list[str]] | None = None,
) -> SyntaxCheckResult:
    """Validate syntax, PowerShell anti-patterns, and LF endings across repository scripts."""
    repo_root = root.resolve()
    script_files = _list_repo_scripts(repo_root) if files is None else list(files)
    problems: list[str] = []
    ps_files: list[Path] = []
    py_files: list[Path] = []

    for file_path in script_files:
        try:
            rel = file_path.resolve().relative_to(repo_root).as_posix()
        except ValueError:
            rel = str(file_path)
        suffix = file_path.suffix.lower()
        if suffix == ".ps1":
            ps_files.append(file_path)
            for idx, line in enumerate(file_path.read_text(encoding="utf-8", errors="replace").splitlines(), start=1):
                if TYPED_ARRAY_IF_RE.match(line):
                    problems.append(
                        f"{rel}:{idx}: typed array assigned from 'if' becomes $null when the branch is empty; "
                        "use $x = @(if (...) { ... })"
                    )
        elif suffix == ".py":
            py_files.append(file_path)

        if suffix in LF_REQUIRED_SUFFIXES:
            if b"\r" in file_path.read_bytes():
                problems.append(f"{rel}: contains CR characters; it must be LF")

    if ps_files:
        if ps1_parser is not None:
            problems.extend(ps1_parser(ps_files, repo_root))
        else:
            problems.extend(_parse_ps1_batch_with_pwsh(ps_files, repo_root, pwsh_exe=pwsh_executable))

    if py_files:
        if py_checker is not None:
            problems.extend(py_checker(py_files, python_executable))
        elif python_executable:
            resolved = python_common.resolve_python_executable(python_executable)
            code = (
                "import json, sys\n"
                "failed = False\n"
                "for path in json.load(sys.stdin):\n"
                "    try:\n"
                "        with open(path, encoding='utf-8') as f:\n"
                "            compile(f.read(), path, 'exec')\n"
                "    except (SyntaxError, UnicodeError, OSError) as err:\n"
                "        print(f'{path}: {err}')\n"
                "        failed = True\n"
                "sys.exit(1 if failed else 0)\n"
            )
            kwargs: dict[str, Any] = {
                "input": json.dumps([str(p) for p in py_files]),
                "capture_output": True,
                "text": True,
                "encoding": "utf-8",
                "shell": False,
            }
            if CREATE_NO_WINDOW:
                kwargs["creationflags"] = CREATE_NO_WINDOW
            completed = subprocess.run([resolved, "-I", "-B", "-c", code], **kwargs)
            if completed.returncode != 0:
                detail = (completed.stdout + "\n" + completed.stderr).strip()
                problems.append(f"Python syntax check failed: {detail}")
        else:
            for py_path in py_files:
                err = compile_python_file_in_memory(py_path)
                if err:
                    problems.append(err)

    return SyntaxCheckResult(
        ps_checked=len(ps_files),
        py_checked=len(py_files),
        total_files=len(script_files),
        problems=tuple(problems),
    )


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Parse repository scripts without executing them.")
    parser.add_argument("--python-executable", default=None, help="Existing Python 3 interpreter to use.")
    parser.add_argument("--pwsh-executable", default=None, help="Existing pwsh executable to parse .ps1 files.")
    parser.add_argument("--root", type=Path, default=Path(__file__).resolve().parent.parent)
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        result = check_script_syntax(
            args.root,
            python_executable=args.python_executable,
            pwsh_executable=args.pwsh_executable,
        )
    except (RuntimeError, FileNotFoundError) as exc:
        print(str(exc), file=sys.stderr)
        return 1

    if args.json:
        print(
            json.dumps(
                {
                    "psChecked": result.ps_checked,
                    "pyChecked": result.py_checked,
                    "totalFiles": result.total_files,
                    "problemCount": len(result.problems),
                    "problems": list(result.problems),
                },
                indent=2,
            )
        )
    elif result.problems:
        for problem in result.problems:
            print(problem, file=sys.stderr)
        print(f"{len(result.problems)} script problem(s) found.", file=sys.stderr)
    else:
        print(
            f"All scripts parse: {result.ps_checked} PowerShell and {result.py_checked} Python files "
            f"({result.total_files} script files in total)."
        )
    return 1 if result.problems else 0


if __name__ == "__main__":
    raise SystemExit(main())
