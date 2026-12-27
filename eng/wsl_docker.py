"""Development Docker Compose stack and scoped build check helper (Python equivalent of eng/wsl-docker.ps1)."""

from __future__ import annotations

import argparse
import json
import math
import os
import re
import sys
import time
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from pathlib import Path
from typing import Any

try:
    from . import harness_common as hc
    from . import test_with_postgres as twp
    from . import wsl_transport
except ImportError:
    _SCRIPT_DIR = str(Path(__file__).resolve().parent)
    if _SCRIPT_DIR not in sys.path:
        sys.path.insert(0, _SCRIPT_DIR)
    import harness_common as hc
    import test_with_postgres as twp
    import wsl_transport

ACTIONS: tuple[str, ...] = ("up", "sync", "down", "build", "check", "test", "logs", "reset")
PROJECTS: tuple[str, ...] = (
    "App", "All", "Unit", "UnitTests", "Component", "ComponentTests",
    "Integration", "IntegrationTests", "Browser", "BrowserTests",
)
DEFAULT_DEV_IMAGE = "premierecalendar-dev-app:latest"
BUDGET_RE = re.compile(r"^(auto|[1-9]|[1-5][0-9]|6[0-4])$")
NAME_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.-]*$")
IMAGE_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.:/@-]*$")
PG_IMAGE_RE = re.compile(r"(?m)^\s*image:\s*(postgres:\S+@sha256:[0-9a-f]{64})\s*$")
BUDGET_SHELL = (
    "pc_ncpu=$(nproc 2>/dev/null || echo 2); pc_budget=$(( pc_ncpu / 2 )); "
    '[ "$pc_budget" -ge 2 ] || pc_budget=2; [ "$pc_budget" -le 64 ] || pc_budget=64'
)


@dataclass(frozen=True)
class WslDockerOptions:
    action: str = "up"
    project: str = "App"
    filter_value: str | None = None
    wsl_distribution: str | None = None
    cpus: str = "auto"
    build_max_cpu_count: str = "auto"
    max_threads: str = "auto"
    build_volume: str | None = None
    nuget_volume: str | None = None
    dev_image: str = DEFAULT_DEV_IMAGE
    cache_flavor: str | None = None
    timeout_seconds: int = 0
    no_runtime_async: bool = False
    source_mount: str = "Mirror"
    no_cache: bool = False


@dataclass(frozen=True)
class WslDockerPlan:
    action: str
    project: str
    context: hc.HarnessContext
    storage: hc.HarnessStorage
    command_template: str
    wsl_distribution: str
    cache_flavor: str
    dev_image: str
    uses_source: bool
    mirrored: bool
    timeout_seconds: int
    options: WslDockerOptions
    payload: dict[str, Any]
    test_plan: twp.TestRunPlan | None = None


def default_wsl_distribution() -> str:
    return "PC-MARC-Dev" if os.environ.get("COMPUTERNAME") == "PC-MARC" else "Ubuntu-24.04"


def plan_wsl_docker(
    options: WslDockerOptions,
    *,
    root: Path | None = None,
    git_runner=None,
    env: dict[str, str] | None = None,
) -> WslDockerPlan:
    """Validate options and build the plan without invoking WSL/Docker or creating secrets."""
    if options.action not in ACTIONS:
        raise ValueError(f"Unknown action: {options.action!r}")
    if options.project not in PROJECTS:
        raise ValueError(f"Unknown project: {options.project!r}")
    if not BUDGET_RE.fullmatch(options.cpus):
        raise ValueError(f"Invalid cpus value: {options.cpus!r}")
    if not BUDGET_RE.fullmatch(options.build_max_cpu_count):
        raise ValueError(f"Invalid build_max_cpu_count value: {options.build_max_cpu_count!r}")
    if options.build_volume and not NAME_RE.fullmatch(options.build_volume):
        raise ValueError(f"Invalid build_volume: {options.build_volume!r}")
    if options.nuget_volume and not NAME_RE.fullmatch(options.nuget_volume):
        raise ValueError(f"Invalid nuget_volume: {options.nuget_volume!r}")
    if not IMAGE_RE.fullmatch(options.dev_image):
        raise ValueError(f"Invalid dev_image: {options.dev_image!r}")
    if options.source_mount not in ("Mirror", "Windows"):
        raise ValueError(f"Invalid source_mount: {options.source_mount!r}")

    wsl_distro = options.wsl_distribution or default_wsl_distribution()
    wsl_transport.validate_wsl_distribution(wsl_distro)

    repo_root = Path(__file__).resolve().parent.parent if root is None else root.resolve()
    context = hc.get_harness_context(repo_root, env=env, git_runner=git_runner)
    project = options.project
    if project not in ("App", "All"):
        project = re.sub(r"Tests$", "", project) + "Tests"

    if options.action == "test":
        test_opts = twp.TestRunOptions(
            projects=(project,) if project != "App" else ("UnitTests", "ComponentTests", "IntegrationTests"),
            filters=(options.filter_value,) if options.filter_value else (),
            max_threads=options.max_threads,
            cpus=options.cpus,
            build_max_cpu_count=options.build_max_cpu_count,
            build_volume=options.build_volume,
            nuget_volume=options.nuget_volume,
            dev_image=options.dev_image,
            cache_flavor=options.cache_flavor,
            no_runtime_async=options.no_runtime_async,
            timeout_seconds=options.timeout_seconds,
            source_mount=options.source_mount,
            no_cache=options.no_cache,
            wsl_distribution=wsl_distro,
            explicit_container_flags=frozenset({"--wsl-distribution", "--dev-image", "--source-mount"}),
        )
        t_plan = twp.plan_test_run(test_opts, root=repo_root, git_runner=git_runner, env=env)
        return WslDockerPlan(
            action="test",
            project=project,
            context=context,
            storage=t_plan.storage,
            command_template="test_with_postgres",
            wsl_distribution=wsl_distro,
            cache_flavor=t_plan.cache_flavor,
            dev_image=options.dev_image,
            uses_source=True,
            mirrored=options.source_mount == "Mirror",
            timeout_seconds=t_plan.timeout_seconds,
            options=options,
            payload=t_plan.plan_payload,
            test_plan=t_plan,
        )

    if options.filter_value:
        raise ValueError("--filter is supported only with action 'test'.")
    timeout_seconds = 1800 if options.timeout_seconds == 0 else options.timeout_seconds
    if timeout_seconds < 60 or timeout_seconds > 86400:
        raise ValueError("--timeout-seconds must be 0 (default 1800) or between 60 and 86400.")
    if project == "All":
        raise ValueError("--project All is supported only with action 'test'.")

    cache_flavor = options.cache_flavor
    if not cache_flavor:
        if options.dev_image != DEFAULT_DEV_IMAGE:
            raise ValueError("A custom --dev-image requires explicit --cache-flavor musl or glibc.")
        cache_flavor = "musl"
    if options.dev_image == DEFAULT_DEV_IMAGE and cache_flavor != "musl":
        raise ValueError("The default development image requires --cache-flavor musl.")
    if options.action != "check" and (
        options.no_runtime_async or options.dev_image != DEFAULT_DEV_IMAGE or cache_flavor != "musl"
    ):
        raise ValueError(
            "Custom image/ABI and --no-runtime-async are supported only with check/test; "
            "Compose uses the musl development image."
        )

    storage = hc.get_harness_storage(
        context,
        cache_flavor=cache_flavor,
        no_runtime_async=options.no_runtime_async,
        watcher=(options.action != "check"),
        build_volume=options.build_volume,
        nuget_volume=options.nuget_volume,
    )
    cpus_word = "$pc_budget" if options.cpus == "auto" else options.cpus
    build_cpus_word = "$pc_budget" if options.build_max_cpu_count == "auto" else options.build_max_cpu_count
    runtime_arg = " -p:UseRuntimeAsync=false" if options.no_runtime_async else ""
    project_path = (
        "PremiereCalendar/PremiereCalendar.csproj"
        if project == "App"
        else f"tests/PremiereCalendar.{project}/PremiereCalendar.{project}.csproj"
    )
    uses_source = options.action in ("check", "up", "build", "sync")
    mirrored = uses_source and options.source_mount == "Mirror"
    if options.action == "sync" and not mirrored:
        raise ValueError("sync requires --source-mount Mirror.")

    compose = f"docker compose -p {context.compose_project} -f compose.dev.yaml"
    commands = {
        "up": f"{compose} up --build --pull never -d --wait",
        "sync": 'printf "Development source verified at %s\\n" "$pc_src"',
        "down": f"{compose} down",
        "build": f"{compose} build",
        "check": (
            f"docker run --rm --pull=never --cpus={cpus_word} -v __SRC__:/src -v __BUILD__:/build "
            "-v __PACKAGES__:/root/.nuget/packages -w /src -e DOTNET_CLI_HOME=/build/.sdk-cache/dotnet "
            "-e DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false -e DOTNET_GENERATE_ASPNET_CERTIFICATE=false "
            "-e NUGET_PLUGINS_CACHE_PATH=/build/.sdk-cache/nuget-plugins -e PC_SDK_CACHE_OWNER=__BUILD__ "
            "-e ArtifactsPath=/build -e NUGET_PACKAGES=/root/.nuget/packages "
            "-e NUGET_SCRATCH=/root/.nuget/packages/.scratch -e NUGET_HTTP_CACHE_PATH=/root/.nuget/packages/.http-cache "
            f'"$dev_image" sh /src/eng/run-with-sdk-cache.sh dotnet build {project_path} '
            f"-c Release --nologo -maxcpucount:{build_cpus_word}{runtime_arg}"
        ),
        "logs": f"{compose} logs --tail=200 app database",
        "reset": f"{compose} down --volumes --remove-orphans",
    }
    cmd_template = commands[options.action]
    display_cmd = cmd_template.replace("__SRC__", '"$pc_src"' if mirrored else "__ROOT__")
    payload = {
        "Action": options.action,
        "Project": project,
        "ComposeProject": context.compose_project,
        "Command": display_cmd,
        "WslDistribution": wsl_distro,
        "CacheFlavor": cache_flavor,
        "DevImage": options.dev_image,
        "SourceStorage": f"wsl:~/{storage.source_mirror}" if mirrored else ("windows" if uses_source else "none"),
        "BuildStorage": storage.build_volume,
        "PackageStorage": storage.nuget_volume,
        "SdkCacheStorage": {"BuildStorage": storage.build_volume, "Subdirectory": storage.sdk_cache_subdirectory},
        "DotnetCliHome": storage.dotnet_cli_home,
        "NugetPluginsCache": storage.nuget_plugins_cache,
        "Cpus": options.cpus,
        "BuildMaxCpuCount": options.build_max_cpu_count,
        "NugetHttpCache": "/root/.nuget/packages/.http-cache",
        "TimeoutSeconds": timeout_seconds,
    }
    return WslDockerPlan(
        action=options.action,
        project=project,
        context=context,
        storage=storage,
        command_template=cmd_template,
        wsl_distribution=wsl_distro,
        cache_flavor=cache_flavor,
        dev_image=options.dev_image,
        uses_source=uses_source,
        mirrored=mirrored,
        timeout_seconds=timeout_seconds,
        options=options,
        payload=payload,
    )


def _ensure_dev_secret(root: Path) -> Path | None:
    secret_file = root / ".secrets" / "dev-postgres-password"
    if secret_file.exists():
        return None
    secret_file.parent.mkdir(parents=True, exist_ok=True)
    password = os.urandom(24).hex()
    secret_file.write_text(password, encoding="utf-8", newline="")
    return secret_file


def apply_wsl_docker(
    plan: WslDockerPlan,
    *,
    wsl_path_converter: Callable[..., str] | None = None,
    wsl_runner: Callable[..., int] | None = None,
    mirrored_runner: Callable[..., hc.MirroredWslResult] | None = None,
    secret_writer: Callable[[Path], Path | None] | None = None,
) -> int:
    """Execute the planned wsl-docker action."""
    if plan.action == "test" and plan.test_plan is not None:
        return twp.apply_test_run(
            plan.test_plan,
            wsl_path_converter=wsl_path_converter,
            mirrored_runner=mirrored_runner,
        )

    started = time.monotonic()
    to_wsl = wsl_path_converter or hc.convert_to_wsl_path
    run_wsl = wsl_runner or wsl_transport.invoke_wsl
    run_mirrored = mirrored_runner or hc.invoke_mirrored_wsl
    write_secret = secret_writer or _ensure_dev_secret

    wsl_root = to_wsl(plan.context.root, wsl_distribution=plan.wsl_distribution)
    if plan.action == "check":
        preflight = hc.get_harness_preflight(plan.dev_image)
    elif plan.action == "up":
        compose_text = (plan.context.root / "compose.dev.yaml").read_text(encoding="utf-8")
        match = PG_IMAGE_RE.search(compose_text)
        if not match:
            raise RuntimeError("Could not find the digest-pinned development PostgreSQL image.")
        preflight = hc.get_harness_preflight(match.group(1), image_variable="postgres_image")
    elif plan.action != "sync":
        preflight = hc.get_harness_preflight()
    else:
        preflight = ""

    if plan.action in ("up", "build"):
        remaining = math.floor(plan.timeout_seconds - (time.monotonic() - started))
        if remaining < 26:
            raise RuntimeError("Insufficient total helper deadline remains before preflight.")
        run_wsl(f"set -eu\n{preflight}", wsl_distribution=plan.wsl_distribution, timeout_seconds=remaining)

    if plan.action == "up":
        created = write_secret(plan.context.root)
        if created is not None:
            print(f"Created the development password file {created}")

    src_word = '"$pc_src"' if plan.mirrored else hc.bash_literal(wsl_root)
    command = (
        plan.command_template.replace("__SRC__", src_word)
        .replace("__BUILD__", hc.bash_literal(plan.storage.build_volume))
        .replace("__PACKAGES__", hc.bash_literal(plan.storage.nuget_volume))
    )
    if plan.action == "check":
        lock = (
            "mkdir -p artifacts; exec 9>artifacts/check.lock; "
            "flock -n 9 || { echo 'Another check owns this worktree.' >&2; exit 21; }"
        )
    elif plan.mirrored:
        lock = (
            "mkdir -p artifacts; exec 9>artifacts/watch-mirror.lock; "
            "flock -n 9 || { echo 'Another development sync or build owns this worktree.' >&2; exit 21; }"
        )
    else:
        lock = ""

    volumes = (
        f"docker volume create {hc.bash_literal(plan.storage.build_volume)} >/dev/null\n"
        f"docker volume create {hc.bash_literal(plan.storage.nuget_volume)} >/dev/null"
        if plan.action in ("up", "build")
        else ""
    )
    cpus_word = "$pc_budget" if plan.options.cpus == "auto" else plan.options.cpus
    ext4_guard = (
        '[ "$(stat -f -c %T -- "$HOME")" = ext2/ext3 ] || { echo "The WSL source mirror requires an ext4 home." >&2; exit 53; }'
        if plan.mirrored
        else ""
    )

    def build_script(sync: hc.MirrorSyncInfo | None) -> str:
        sync_script = sync.sync_script if sync is not None else f"pc_src={hc.bash_literal(wsl_root)}"
        return f"""set -eu
cd {hc.bash_literal(wsl_root)}
{preflight}
export PREMIERECALENDAR_NUGET_VOLUME={hc.bash_literal(plan.storage.nuget_volume)}
export PREMIERECALENDAR_BUILD_VOLUME={hc.bash_literal(plan.storage.build_volume)}
{BUDGET_SHELL}
export PREMIERECALENDAR_CPUS={cpus_word}
{lock}
{ext4_guard}
{sync_script}
export PREMIERECALENDAR_SOURCE_DIR="$pc_src"
{volumes}
{command}
"""

    remaining = math.floor(plan.timeout_seconds - (time.monotonic() - started))
    if remaining < 26:
        raise RuntimeError("Insufficient total helper deadline remains before execution.")

    if plan.mirrored or plan.action == "check":
        run = run_mirrored(
            build_script,
            plan.context,
            plan.storage,
            wsl_root,
            os.urandom(5).hex(),
            source_mount=plan.options.source_mount,
            wsl_distribution=plan.wsl_distribution,
            remaining_seconds=lambda: math.floor(plan.timeout_seconds - (time.monotonic() - started)),
        )
        return int(run.exit_code)
    return int(run_wsl(build_script(None), return_exit_code=True, wsl_distribution=plan.wsl_distribution, timeout_seconds=remaining))


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Manage the PremiereCalendar WSL Docker dev stack and build checks.")
    parser.add_argument("action", nargs="?", choices=list(ACTIONS), default="up", help="Action to perform.")
    parser.add_argument("--project", "--suite", dest="project", choices=list(PROJECTS), default="App")
    parser.add_argument("--filter", dest="filter_value", default=None, help="Test filter (action=test only).")
    parser.add_argument("--wsl-distribution", default=None)
    parser.add_argument("--cpus", default="auto")
    parser.add_argument("--build-max-cpu-count", default="auto")
    parser.add_argument("--max-threads", default="auto")
    parser.add_argument("--build-volume", default=None)
    parser.add_argument("--nuget-volume", default=None)
    parser.add_argument("--dev-image", default=DEFAULT_DEV_IMAGE)
    parser.add_argument("--cache-flavor", choices=["musl", "glibc"], default=None)
    parser.add_argument("--timeout-seconds", type=int, default=0)
    parser.add_argument("--no-runtime-async", action="store_true")
    parser.add_argument("--source-mount", choices=["Mirror", "Windows"], default="Mirror")
    parser.add_argument("--no-cache", action="store_true")
    parser.add_argument("--plan", "--dry-run", dest="plan", action="store_true", help="Print plan without running.")
    parser.add_argument("--root", type=Path, default=None, help="Repository root.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    opts = WslDockerOptions(
        action=args.action,
        project=args.project,
        filter_value=args.filter_value,
        wsl_distribution=args.wsl_distribution,
        cpus=args.cpus,
        build_max_cpu_count=args.build_max_cpu_count,
        max_threads=args.max_threads,
        build_volume=args.build_volume,
        nuget_volume=args.nuget_volume,
        dev_image=args.dev_image,
        cache_flavor=args.cache_flavor,
        timeout_seconds=args.timeout_seconds,
        no_runtime_async=args.no_runtime_async,
        source_mount=args.source_mount,
        no_cache=args.no_cache,
    )
    try:
        plan = plan_wsl_docker(opts, root=args.root)
    except (ValueError, hc.HarnessError, wsl_transport.WslTransportError) as exc:
        print(str(exc), file=sys.stderr)
        return 2

    if args.plan:
        if args.json:
            print(json.dumps(plan.payload, indent=2))
        else:
            for key, value in plan.payload.items():
                print(f"{key}: {value}")
        return 0

    try:
        code = apply_wsl_docker(plan)
    except (RuntimeError, FileNotFoundError, hc.HarnessError, wsl_transport.WslTransportError) as exc:
        print(str(exc), file=sys.stderr)
        return 1
    if code != 0:
        print(f"WSL command failed (exit {code}); inspect resource cleanup evidence.", file=sys.stderr)
    return code


if __name__ == "__main__":
    raise SystemExit(main())
