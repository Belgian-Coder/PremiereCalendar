"""Run a few Unit, Component, or Integration tests in seconds (Python equivalent of eng/Test-Quick.ps1)."""

from __future__ import annotations

import argparse
import json
import os
import re
import signal
import subprocess
import sys
import time
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from pathlib import Path
from typing import Any

try:
    from . import harness_common as hc
    from . import wsl_transport
except ImportError:
    _SCRIPT_DIR = str(Path(__file__).resolve().parent)
    if _SCRIPT_DIR not in sys.path:
        sys.path.insert(0, _SCRIPT_DIR)
    import harness_common as hc
    import wsl_transport

CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
PROJECTS: tuple[str, ...] = ("Unit", "Component", "Integration")
IDENT_LIST_RE = re.compile(r"^[A-Za-z0-9_]+(,[A-Za-z0-9_]+)*$")
PG_IMAGE_RE = re.compile(r"image:\s*(postgres:[A-Za-z0-9_.:/@-]+@sha256:[0-9a-f]{64})")
ANSI_RE = re.compile(r"\x1b\[[0-9;]*m")
TOTAL_POSITIVE_RE = re.compile(r"Total: ([1-9]\d*)")


@dataclass(frozen=True)
class QuickTestOptions:
    project: str
    classes: tuple[str, ...] = ()
    methods: tuple[str, ...] = ()
    build_only: bool = False
    no_build: bool = False
    max_threads: int = 4
    timeout_seconds: int = 300
    wsl_distribution: str | None = None


@dataclass(frozen=True)
class QuickTestPlan:
    root: Path
    project: str
    project_name: str
    csproj: Path
    artifacts: Path
    program: Path
    classes: tuple[str, ...]
    methods: tuple[str, ...]
    build_only: bool
    no_build: bool
    max_threads: int
    timeout_seconds: int
    wsl_distribution: str
    needs_postgres: bool
    postgres_image: str | None
    test_arguments: tuple[str, ...]


def default_wsl_distribution() -> str:
    return "PC-MARC-Dev" if os.environ.get("COMPUTERNAME") == "PC-MARC" else "Ubuntu-24.04"


def _split_csv(items: Sequence[str]) -> list[str]:
    out: list[str] = []
    for item in items:
        for part in item.split(","):
            if part:
                out.append(part)
    return out


def plan_quick_test(options: QuickTestOptions, *, root: Path | None = None) -> QuickTestPlan:
    """Validate project, class/method selectors, and source existence without running anything."""
    if options.project not in PROJECTS:
        raise ValueError(f"Unknown project: {options.project!r}. Choose Unit, Component, or Integration.")
    if not (1 <= options.max_threads <= 16):
        raise ValueError("--max-threads must be between 1 and 16.")
    if not (30 <= options.timeout_seconds <= 1800):
        raise ValueError("--timeout-seconds must be between 30 and 1800.")

    classes = tuple(_split_csv(options.classes))
    methods = tuple(_split_csv(options.methods))
    if not classes and not methods:
        raise ValueError("Name the tests with --class or --method. Use eng/test_with_postgres.py for a full suite.")
    for item in (*classes, *methods):
        if not IDENT_LIST_RE.fullmatch(item):
            raise ValueError(f"Invalid selector name: {item!r}")

    wsl_distro = options.wsl_distribution or default_wsl_distribution()
    wsl_transport.validate_wsl_distribution(wsl_distro)

    repo_root = Path(__file__).resolve().parent.parent if root is None else root.resolve()
    name = f"PremiereCalendar.{options.project}Tests"
    test_dir = repo_root / "tests" / name
    source = "\n".join(p.read_text(encoding="utf-8", errors="replace") for p in sorted(test_dir.glob("*.cs")))
    for wanted in classes:
        if not re.search(rf"\bclass {re.escape(wanted)}\b", source):
            raise ValueError(f"tests/{name} has no class {wanted}.")
    for wanted in methods:
        if not re.search(rf"(?i)\b(void|Task)\s+\w*{re.escape(wanted)}\w*\s*\(", source):
            raise ValueError(f"tests/{name} has no test with {wanted} in its name.")

    artifacts = repo_root / "artifacts" / "quick"
    program = artifacts / "bin" / name / "debug" / f"{name}.exe"
    needs_pg = options.project != "Component"
    pg_image: str | None = None
    if needs_pg and not options.build_only:
        compose_text = (repo_root / "compose.yaml").read_text(encoding="utf-8")
        match = PG_IMAGE_RE.search(compose_text)
        if not match:
            raise ValueError("compose.yaml names no pinned PostgreSQL image.")
        pg_image = match.group(1)

    test_args: list[str] = []
    for cls in classes:
        test_args.extend(["-class", f"PremiereCalendar.{options.project}Tests.{cls}"])
    for method in methods:
        test_args.extend(["-method", f"*{method}*"])
    test_args.extend(["-maxThreads", str(options.max_threads)])

    return QuickTestPlan(
        root=repo_root,
        project=options.project,
        project_name=name,
        csproj=test_dir / f"{name}.csproj",
        artifacts=artifacts,
        program=program,
        classes=classes,
        methods=methods,
        build_only=options.build_only,
        no_build=options.no_build,
        max_threads=options.max_threads,
        timeout_seconds=options.timeout_seconds,
        wsl_distribution=wsl_distro,
        needs_postgres=needs_pg,
        postgres_image=pg_image,
        test_arguments=tuple(test_args),
    )


def _invoke_quick_docker(script: str, wsl_distribution: str, seconds: int) -> str:
    text = f"unset DOCKER_CONTEXT; export DOCKER_HOST=unix:///var/run/docker.sock\n{script}\n".replace("\r\n", "\n")
    start = wsl_transport.new_wsl_start_info(["-d", wsl_distribution, "--exec", "timeout", f"{seconds}s", "bash", "-s"])
    result = wsl_transport.invoke_wsl_client(start, input_text=text, timeout_seconds=seconds + 15, capture_output=True)
    wsl_transport.assert_wsl_transport_completion(result, seconds + 15)
    if result.exit_code != 0:
        raise RuntimeError(f"PostgreSQL container command failed (exit {result.exit_code}): {result.output}")
    return result.output.strip()


def _default_build_runner(plan: QuickTestPlan) -> tuple[int, str]:
    kwargs: dict[str, Any] = {"capture_output": True, "text": True, "encoding": "utf-8", "shell": False}
    if CREATE_NO_WINDOW:
        kwargs["creationflags"] = CREATE_NO_WINDOW
    completed = subprocess.run(
        [
            "dotnet", "build", str(plan.csproj), "-v", "q", "-nologo",
            "-maxcpucount:2", "-nodeReuse:false", "-p:UseArtifactsOutput=true", f"-p:ArtifactsPath={plan.artifacts}",
        ],
        **kwargs,
    )
    return int(completed.returncode), (completed.stdout or "") + (completed.stderr or "")


def _kill_process_tree(pid: int) -> None:
    if os.name == "nt":
        taskkill = Path(os.environ.get("SystemRoot") or r"C:\Windows") / "System32" / "taskkill.exe"
        exe = str(taskkill) if taskkill.exists() else "taskkill.exe"
        try:
            subprocess.run(
                [exe, "/PID", str(pid), "/T", "/F"],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                stdin=subprocess.DEVNULL,
                timeout=15,
                creationflags=CREATE_NO_WINDOW,
                check=False,
            )
        except (OSError, subprocess.SubprocessError):
            pass
    else:
        try:
            os.killpg(pid, signal.SIGTERM)
        except OSError:
            return
        deadline = time.monotonic() + 3.0
        while time.monotonic() < deadline:
            try:
                os.killpg(pid, 0)
            except ProcessLookupError:
                return
            except OSError:
                break
            time.sleep(0.05)
        try:
            os.killpg(pid, signal.SIGKILL)
        except OSError:
            pass


def _default_test_runner(plan: QuickTestPlan, server: str | None) -> tuple[int, str]:
    env = dict(os.environ)
    if server:
        env["PREMIERECALENDAR_TEST_POSTGRES"] = server
    kwargs: dict[str, Any] = {
        "cwd": str(plan.root),
        "env": env,
        "stdout": subprocess.PIPE,
        "stderr": subprocess.PIPE,
        "text": True,
        "encoding": "utf-8",
        "errors": "replace",
        "shell": False,
    }
    if CREATE_NO_WINDOW:
        kwargs["creationflags"] = CREATE_NO_WINDOW
    else:
        kwargs["start_new_session"] = True
    proc = subprocess.Popen([str(plan.program), *plan.test_arguments], **kwargs)
    try:
        stdout, stderr = proc.communicate(timeout=plan.timeout_seconds)
    except subprocess.TimeoutExpired:
        _kill_process_tree(proc.pid)
        try:
            proc.communicate(timeout=5)
        except (subprocess.TimeoutExpired, OSError):
            proc.kill()
        raise
    return int(proc.returncode or 0), (stdout or "") + (stderr or "")


def apply_quick_test(
    plan: QuickTestPlan,
    *,
    build_runner: Callable[[QuickTestPlan], tuple[int, str]] | None = None,
    docker_runner: Callable[[str, str, int], str] | None = None,
    wsl_running_checker: Callable[[str], None] | None = None,
    test_runner: Callable[[QuickTestPlan, str | None], tuple[int, str]] | None = None,
) -> tuple[int, str]:
    """Build (optional), start throwaway PostgreSQL container when needed, and run tests."""
    started = time.monotonic()
    run_build = build_runner or _default_build_runner
    run_docker = docker_runner or _invoke_quick_docker
    check_wsl = wsl_running_checker or wsl_transport.assert_wsl_running
    run_test = test_runner or _default_test_runner

    if not plan.no_build:
        code, output = run_build(plan)
        if code != 0:
            error_lines = list(dict.fromkeys(ln for ln in output.splitlines() if " error " in ln))
            return 1, "\n".join(error_lines) or output
        print(f"Built in {time.monotonic() - started:.0f} s.")
    if plan.build_only:
        return 0, ""
    if test_runner is None and not plan.program.is_file():
        raise FileNotFoundError(f"{plan.program} does not exist. Run without --no-build first.")

    container: str | None = None
    server: str | None = None
    try:
        if plan.needs_postgres:
            if not plan.postgres_image:
                raise RuntimeError("No pinned PostgreSQL image configured.")
            check_wsl(plan.wsl_distribution)
            container = f"pc-quick-{os.urandom(6).hex()}"
            password = os.urandom(16).hex()
            lifetime = max(900, plan.timeout_seconds + 120)
            pg_image_lit = hc.bash_literal(plan.postgres_image)
            script = (
                f"export POSTGRES_PASSWORD='{password}'\n"
                f"docker run -d --rm --pull=never --name {container} --label premierecalendar.quick=1 "
                f"--cpus=2 --memory=1g --tmpfs /var/lib/postgresql "
                f"-e POSTGRES_PASSWORD -e POSTGRES_USER=premierecalendar -e POSTGRES_DB=postgres "
                f"-p 127.0.0.1::5432 --entrypoint timeout {pg_image_lit} {lifetime} "
                "docker-entrypoint.sh postgres -c max_connections=300 -c fsync=off -c synchronous_commit=off "
                "-c full_page_writes=off >/dev/null || exit 1\n"
                "for attempt in $(seq 1 120); do\n"
                f"  if docker exec {container} pg_isready -q -h 127.0.0.1 -U premierecalendar; then "
                f"docker port {container} 5432 | head -n 1 | sed 's/.*://'; exit 0; fi\n"
                "  sleep 0.25\n"
                "done\n"
                "echo 'PostgreSQL was not ready within its limit.'; exit 1"
            )
            port = run_docker(script, plan.wsl_distribution, 60).strip()
            if not port.isdigit():
                raise RuntimeError(f"PostgreSQL gave no port: {port}")
            server = f"Host=127.0.0.1;Port={port};Username=premierecalendar;Password={password};Database=postgres"

        code, raw_output = run_test(plan, server)
        clean = ANSI_RE.sub("", raw_output)
        plan.artifacts.mkdir(parents=True, exist_ok=True)
        log_path = plan.artifacts / f"last-{plan.project.lower()}.log"
        log_path.write_text(clean, encoding="utf-8", newline="\n")
        if not TOTAL_POSITIVE_RE.search(clean):
            code = 1
        return code, clean
    finally:
        if container:
            try:
                run_docker(f"docker rm -f {container} >/dev/null 2>&1 || true", plan.wsl_distribution, 30)
            except Exception as exc:
                print(
                    f"WARNING: {container} could not be removed; it stops by itself. {exc}",
                    file=sys.stderr,
                )


def _plan_payload(plan: QuickTestPlan) -> dict[str, Any]:
    return {
        "planOnly": True,
        "project": plan.project,
        "projectName": plan.project_name,
        "csproj": str(plan.csproj),
        "artifacts": str(plan.artifacts),
        "program": str(plan.program),
        "classes": list(plan.classes),
        "methods": list(plan.methods),
        "buildOnly": plan.build_only,
        "noBuild": plan.no_build,
        "maxThreads": plan.max_threads,
        "timeoutSeconds": plan.timeout_seconds,
        "wslDistribution": plan.wsl_distribution,
        "needsPostgres": plan.needs_postgres,
        "postgresImage": plan.postgres_image,
        "testArguments": list(plan.test_arguments),
    }


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Run a few Unit, Component, or Integration tests quickly.")
    parser.add_argument("--project", required=True, choices=list(PROJECTS))
    parser.add_argument("--class", dest="classes", action="append", default=[], help="Class names (comma-separated).")
    parser.add_argument("--method", dest="methods", action="append", default=[], help="Method substrings.")
    parser.add_argument("--build-only", action="store_true")
    parser.add_argument("--no-build", action="store_true")
    parser.add_argument("--max-threads", type=int, default=4)
    parser.add_argument("--timeout-seconds", type=int, default=300)
    parser.add_argument("--wsl-distribution", default=None)
    parser.add_argument("--plan", "--dry-run", dest="plan", action="store_true", help="Print plan without running.")
    parser.add_argument("--root", type=Path, default=None)
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    opts = QuickTestOptions(
        project=args.project,
        classes=tuple(args.classes),
        methods=tuple(args.methods),
        build_only=args.build_only,
        no_build=args.no_build,
        max_threads=args.max_threads,
        timeout_seconds=args.timeout_seconds,
        wsl_distribution=args.wsl_distribution,
    )
    try:
        plan = plan_quick_test(opts, root=args.root)
    except (ValueError, wsl_transport.WslTransportError) as exc:
        print(str(exc), file=sys.stderr)
        return 2

    if args.plan:
        if args.json:
            print(json.dumps(_plan_payload(plan), indent=2))
        else:
            for key, value in _plan_payload(plan).items():
                print(f"{key}: {value}")
        return 0

    try:
        code, output = apply_quick_test(plan)
    except (RuntimeError, FileNotFoundError, subprocess.TimeoutExpired, wsl_transport.WslTransportError) as exc:
        print(str(exc), file=sys.stderr)
        return 1

    if output:
        print(output)
    return code


if __name__ == "__main__":
    raise SystemExit(main())
