"""Run PremiereCalendar xUnit.net 4 tests against a throwaway PostgreSQL server.

Python equivalent of eng/Test-WithPostgres.ps1. Supports both the Windows/WSL
container lane and the macOS/Linux native feedback lane.
"""

from __future__ import annotations

import argparse
import base64
import contextlib
import json
import math
import os
import random
import re
import shutil
import sys
import time
from collections.abc import Callable, Iterator, Sequence
from dataclasses import dataclass
from datetime import datetime, timedelta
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

KNOWN_SUITES: tuple[str, ...] = ("Unit", "Component", "Integration", "Browser")
DEFAULT_DEV_IMAGE = "premierecalendar-dev-app:latest"
VALID_NAME_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.-]*$")
VALID_IMAGE_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.:/@-]*$")
VALID_BUDGET_RE = re.compile(r"^(auto|[1-9][0-9]?)$")
POSTGRES_IMAGE_RE = re.compile(r"(?m)^\s*image:\s*(postgres:\S+@sha256:[0-9a-f]{64})\s*$")
TOTAL_ZERO_RE = re.compile(r"Total: 0($|[^0-9])")


@dataclass(frozen=True)
class TestRunOptions:
    projects: tuple[str, ...] = ("UnitTests", "ComponentTests", "IntegrationTests")
    filters: tuple[str, ...] = ()
    query_filters: tuple[str, ...] = ()
    parallel: str | None = None
    max_threads: str = "auto"
    runner_arguments: tuple[str, ...] = ()
    configuration: str = "Release"
    cpus: str = "auto"
    build_max_cpu_count: str = "auto"
    postgres19_candidate: bool = False
    no_runtime_async: bool = False
    no_restore: bool = False
    no_build: bool = False
    fresh_build: bool = False
    source_mount: str = "Mirror"
    no_cache: bool = False
    build_volume: str | None = None
    dev_image: str = DEFAULT_DEV_IMAGE
    nuget_volume: str | None = None
    wsl_distribution: str | None = None
    cache_flavor: str | None = None
    timeout_seconds: int = 0
    lane: str = "Auto"
    postgres_bin: str | None = None
    explicit_container_flags: frozenset[str] = frozenset()


@dataclass(frozen=True)
class TestRunPlan:
    context: hc.HarnessContext
    storage: hc.HarnessStorage
    host_lane: str
    suites: tuple[str, ...]
    build_arguments: tuple[str, ...]
    runner_arguments: tuple[str, ...]
    max_threads_index: int
    postgres_image: str
    results_relative: str
    results_host: Path
    timeout_seconds: int
    cache_flavor: str
    wsl_distribution: str
    options: TestRunOptions
    plan_payload: dict[str, Any]


def default_wsl_distribution() -> str:
    return "PC-MARC-Dev" if os.environ.get("COMPUTERNAME") == "PC-MARC" else "Ubuntu-24.04"


def _split_csv(items: Sequence[str]) -> list[str]:
    out: list[str] = []
    for item in items:
        for part in item.split(","):
            if part:
                out.append(part)
    return out


def _normalize_suites(raw_projects: Sequence[str]) -> tuple[str, ...]:
    suites: list[str] = []
    for item in _split_csv(raw_projects):
        base = re.sub(r"Tests$", "", item)
        if base.lower() == "all":
            for known in KNOWN_SUITES:
                if known not in suites:
                    suites.append(known)
            continue
        match = next((k for k in KNOWN_SUITES if k.lower() == base.lower()), None)
        if match is None:
            raise ValueError(f"Unknown project '{item}'. Use Unit, Component, Integration, Browser or All.")
        if match not in suites:
            suites.append(match)
    if not suites:
        raise ValueError("No project selected.")
    return tuple(suites)


def _next_results_stamp(root: Path) -> str:
    now = datetime.now()
    for shift in range(0, 3600):
        stamp = (now + timedelta(seconds=shift)).strftime("%Y%m%d-%H%M%S")
        if not (root / "artifacts" / "test-results" / stamp).exists():
            return stamp
    return now.strftime("%Y%m%d-%H%M%S")


def plan_test_run(
    options: TestRunOptions,
    *,
    root: Path | None = None,
    git_runner=None,
    is_windows_host: bool | None = None,
    env: dict[str, str] | None = None,
) -> TestRunPlan:
    """Validate options and construct a full WSL or Native test run plan without side effects."""
    repo_root = Path(__file__).resolve().parent.parent if root is None else root.resolve()
    context = hc.get_harness_context(repo_root, env=env, git_runner=git_runner)

    cache_flavor = options.cache_flavor
    if not cache_flavor:
        if options.dev_image != DEFAULT_DEV_IMAGE:
            raise ValueError("A custom --dev-image requires explicit --cache-flavor musl or glibc.")
        cache_flavor = "musl"
    if options.dev_image == DEFAULT_DEV_IMAGE and cache_flavor != "musl":
        raise ValueError("The default development image requires --cache-flavor musl.")
    if not VALID_IMAGE_RE.fullmatch(options.dev_image):
        raise ValueError(f"Invalid --dev-image: {options.dev_image!r}")
    if options.build_volume and not VALID_NAME_RE.fullmatch(options.build_volume):
        raise ValueError(f"Invalid --build-volume: {options.build_volume!r}")
    if options.nuget_volume and not VALID_NAME_RE.fullmatch(options.nuget_volume):
        raise ValueError(f"Invalid --nuget-volume: {options.nuget_volume!r}")

    wsl_distro = options.wsl_distribution or default_wsl_distribution()
    wsl_transport.validate_wsl_distribution(wsl_distro)

    storage = hc.get_harness_storage(
        context,
        cache_flavor=cache_flavor,
        no_runtime_async=options.no_runtime_async,
        build_volume=options.build_volume,
        nuget_volume=options.nuget_volume,
    )

    suites = _normalize_suites(options.projects)
    filters = tuple(_split_csv(options.filters))
    query_filters = tuple(_split_csv(options.query_filters))
    extra_runner = tuple(_split_csv(options.runner_arguments))

    for budget_name, budget_value in (("cpus", options.cpus), ("build_max_cpu_count", options.build_max_cpu_count)):
        if not VALID_BUDGET_RE.fullmatch(budget_value):
            raise ValueError(f"Invalid {budget_name}: {budget_value!r}. Expected auto or 1-64.")
        if budget_value != "auto" and int(budget_value) > 64:
            raise ValueError("Worker budgets must be auto or 1-64.")

    if options.configuration not in ("Release", "Debug"):
        raise ValueError(f"Invalid configuration: {options.configuration!r}")
    if options.parallel is not None and options.parallel not in ("none", "collections", "all"):
        raise ValueError(f"Invalid parallel mode: {options.parallel!r}")
    if options.source_mount not in ("Mirror", "Windows"):
        raise ValueError(f"Invalid source_mount: {options.source_mount!r}")
    if filters and query_filters:
        raise ValueError("--filter and --query-filter cannot be combined.")
    if options.fresh_build and (options.no_build or options.build_volume):
        raise ValueError("--fresh-build cannot be combined with --no-build or --build-volume.")
    for f in filters:
        stripped = re.sub(r"^FullyQualifiedName~", "", f)
        if "&" in stripped or "|" in stripped:
            raise ValueError(
                f"--filter takes test-name substrings, not VSTest expressions ('{f}'). "
                "Use --query-filter for xUnit.net query filters."
            )

    if options.timeout_seconds == 0:
        non_browser = sum(1 for s in suites if s != "Browser")
        browser = sum(1 for s in suites if s == "Browser")
        timeout_seconds = min(7200, 600 + 900 * non_browser + 1800 * browser)
    elif options.timeout_seconds < 60 or options.timeout_seconds > 86400:
        raise ValueError("--timeout-seconds must be 0 (default) or between 60 and 86400.")
    else:
        timeout_seconds = options.timeout_seconds

    compose_name = "compose.postgres19-candidate.yaml" if options.postgres19_candidate else "compose.yaml"
    compose_text = (context.root / compose_name).read_text(encoding="utf-8")
    pg_match = POSTGRES_IMAGE_RE.search(compose_text)
    if not pg_match:
        raise ValueError(f"Could not find the digest-pinned postgres image in {compose_name}.")
    postgres_image = pg_match.group(1)

    stamp = _next_results_stamp(context.root)
    results_relative = f"artifacts/test-results/{stamp}"
    results_host = context.root / results_relative

    runner_args: list[str] = []
    for f in filters:
        runner_args.extend(["-method", "*" + re.sub(r"^FullyQualifiedName~", "", f) + "*"])
    for q in query_filters:
        runner_args.extend(["-filter", q])
    if options.parallel:
        runner_args.extend(["-parallelMode", options.parallel])
    max_threads_index = -1
    if options.max_threads:
        runner_args.append("-maxThreads")
        max_threads_index = len(runner_args)
        runner_args.append(options.max_threads)
    runner_args.extend(extra_runner)

    build_args = ["-c", options.configuration, "--nologo", "-v", "q", f"-maxcpucount:{options.build_max_cpu_count}"]
    if options.no_runtime_async:
        build_args.append("-p:UseRuntimeAsync=false")
    if options.no_restore:
        build_args.append("--no-restore")

    host_lane = hc.resolve_host_lane(options.lane, is_windows_host=is_windows_host, env=env)
    if host_lane == "Native":
        if options.postgres19_candidate:
            raise ValueError("--postgres19-candidate requires the WSL/container lane; native mode uses local binaries.")
        if options.explicit_container_flags:
            flag = sorted(options.explicit_container_flags)[0]
            raise ValueError(f"{flag} applies to the WSL/container lane only.")
        if "Browser" in suites:
            raise ValueError(
                "The Browser suite needs the prepared linux browser image and runs only on the Windows/WSL "
                "container lane; the native lane covers Unit, Component and Integration."
            )
        platform = hc.get_native_platform()
        native_storage = hc.get_native_storage(context, platform, no_runtime_async=options.no_runtime_async)
        build_budget = hc.get_native_budget(options.build_max_cpu_count)
        run_budget = hc.get_native_budget(options.cpus)
        native_build_args = [
            "-c",
            options.configuration,
            "--nologo",
            "-v",
            "q",
            f"-maxcpucount:{build_budget}",
            "-nodeReuse:false",
            "-p:UseSharedCompilation=false",
        ]
        if options.no_runtime_async:
            native_build_args.append("-p:UseRuntimeAsync=false")
        if options.no_restore:
            native_build_args.append("--no-restore")
        native_runner = [str(run_budget) if a == "auto" else a for a in runner_args]
        native_build_dir = (
            context.root / "artifacts" / "build" / f"native-{platform.name}-fresh-{os.urandom(4).hex()}"
            if options.fresh_build
            else native_storage.build_directory
        )
        pg_bin = hc.resolve_postgres_bin(options.postgres_bin)
        dotnet = hc.resolve_dotnet(context.root)
        result_cache = (
            "off (--no-cache)"
            if options.no_cache
            else "off (--no-build)"
            if options.no_build
            else "off (--fresh-build)"
            if options.fresh_build
            else "on"
        )
        payload: dict[str, Any] = {
            "Lane": "native",
            "Projects": [f"{s}Tests" for s in suites],
            "Build": not options.no_build,
            "BuildArguments": native_build_args,
            "RunnerArguments": native_runner,
            "Platform": platform.name,
            "RuntimeIdentifier": platform.rid,
            "Dotnet": dotnet.path if dotnet.ok else f"(not found) {dotnet.error}",
            "Sdk": dotnet.sdk if dotnet.ok else f"(none; global.json requires {dotnet.required})",
            "SdkRequired": dotnet.required,
            "PostgresBin": str(pg_bin.bin) if pg_bin.ok else f"(not found) {pg_bin.error}",
            "BuildOutput": str(native_build_dir),
            "PackageStorage": str(native_storage.package_directory),
            "Results": str(results_host),
            "Cpus": options.cpus,
            "BuildMaxCpuCount": options.build_max_cpu_count,
            "RunnerBudget": run_budget,
            "BuildBudget": build_budget,
            "TimeoutSeconds": timeout_seconds,
            "ResultCache": result_cache,
            "Acceptance": "feedback only; release acceptance stays on the Windows/WSL linux/amd64 container builder",
        }
        normalized_opts = TestRunOptions(**{**options.__dict__, "filters": filters, "query_filters": query_filters, "runner_arguments": extra_runner})
        return TestRunPlan(
            context=context,
            storage=storage,
            host_lane="Native",
            suites=suites,
            build_arguments=tuple(native_build_args),
            runner_arguments=tuple(native_runner),
            max_threads_index=max_threads_index,
            postgres_image=postgres_image,
            results_relative=results_relative,
            results_host=results_host,
            timeout_seconds=timeout_seconds,
            cache_flavor=cache_flavor,
            wsl_distribution=wsl_distro,
            options=normalized_opts,
            plan_payload=payload,
        )

    result_cache = (
        "off (--no-cache)"
        if options.no_cache
        else "off (--no-build)"
        if options.no_build
        else "off (--fresh-build)"
        if options.fresh_build
        else "off (--source-mount Windows: the source is not verified)"
        if options.source_mount != "Mirror"
        else "on"
    )
    payload = {
        "Lane": "wsl",
        "Projects": [f"{s}Tests" for s in suites],
        "Build": not options.no_build,
        "BuildArguments": build_args,
        "RunnerArguments": runner_args,
        "BuildStorage": "container-local (discarded)" if options.fresh_build else storage.build_volume,
        "PackageStorage": storage.nuget_volume,
        "SdkCacheStorage": {
            "BuildStorage": "container-local (discarded)" if options.fresh_build else storage.build_volume,
            "Subdirectory": storage.sdk_cache_subdirectory,
        },
        "DotnetCliHome": storage.dotnet_cli_home,
        "NugetPluginsCache": storage.nuget_plugins_cache,
        "WslDistribution": wsl_distro,
        "CacheFlavor": cache_flavor,
        "NugetScratch": "/root/.nuget/packages/.scratch",
        "NugetHttpCache": "/root/.nuget/packages/.http-cache",
        "Results": str(results_host),
        "PostgreSqlImage": postgres_image,
        "DevImage": options.dev_image,
        "Cpus": options.cpus,
        "BuildMaxCpuCount": options.build_max_cpu_count,
        "TimeoutSeconds": timeout_seconds,
        "AutoBudget": "auto = max(2, engine CPUs / 2), read with nproc in the WSL guest at run time",
        "SourceMount": options.source_mount,
        "SourceStorage": f"wsl:~/{storage.source_mirror}" if options.source_mount == "Mirror" else "windows",
        "ResultCache": result_cache,
    }
    normalized_opts = TestRunOptions(**{**options.__dict__, "filters": filters, "query_filters": query_filters, "runner_arguments": extra_runner})
    return TestRunPlan(
        context=context,
        storage=storage,
        host_lane="Wsl",
        suites=suites,
        build_arguments=tuple(build_args),
        runner_arguments=tuple(runner_args),
        max_threads_index=max_threads_index,
        postgres_image=postgres_image,
        results_relative=results_relative,
        results_host=results_host,
        timeout_seconds=timeout_seconds,
        cache_flavor=cache_flavor,
        wsl_distribution=wsl_distro,
        options=normalized_opts,
        plan_payload=payload,
    )


def build_wsl_inner_script(plan: TestRunPlan) -> str:
    """Build the container shell script that builds and runs selected test projects."""
    runner_words = " ".join(
        '"$PC_BUDGET"' if (idx == plan.max_threads_index and arg == "auto") else hc.bash_literal(arg)
        for idx, arg in enumerate(plan.runner_arguments)
    )
    build_words = " ".join(
        '"-maxcpucount:$PC_BUDGET"' if arg == "-maxcpucount:auto" else hc.bash_literal(arg)
        for arg in plan.build_arguments
    )
    do_build = "0" if plan.options.no_build else "1"
    suite_list = " ".join(plan.suites)
    config_lower = plan.options.configuration.lower()
    template = r"""printf %s "$PC_TEST_PASSWORD" > /tmp/pc-test-postgres-password
mkdir -p '/src/@@RESULTS@@'
status=0
summary=''
built=0
if [ '@@DOBUILD@@' = 1 ] && [ @@SUITECOUNT@@ -gt 1 ]; then
  filter=/tmp/pc-selected-tests.slnf
  printf '{"solution":{"path":"/src/PremiereCalendar.slnx","projects":["PremiereCalendar/PremiereCalendar.csproj"' > "$filter"
  for suite in @@SUITES@@; do printf ',"tests/PremiereCalendar.%sTests/PremiereCalendar.%sTests.csproj"' "$suite" "$suite" >> "$filter"; done
  printf ']}}\n' >> "$filter"
  echo "=== build @@SUITES@@ (one MSBuild invocation)"
  t0=$(date +%s)
  if dotnet build "$filter" @@BUILDWORDS@@; then built=1; echo "build time: $(( $(date +%s) - t0 )) s"
  else echo "COMBINED BUILD FAILED: building each project separately to attribute the failure"; fi
fi
waited=0
for suite in @@SUITES@@; do
  name="PremiereCalendar.${suite}Tests"
  proj="tests/$name/$name.csproj"
  exe="/build/bin/$name/@@CONFIGLOWER@@/$name"
  if [ '@@DOBUILD@@' = 1 ] && [ "$built" = 0 ]; then
    echo "=== build $name"
    t0=$(date +%s)
    dotnet build "$proj" @@BUILDWORDS@@ || { echo "BUILD FAILED: $name"; status=1; summary="$summary\n$name: build failed"; continue; }
    echo "build time: $(( $(date +%s) - t0 )) s"
  fi
  [ -x "$exe" ] || { echo "Missing test executable $exe (run without --no-build)"; status=1; summary="$summary\n$name: no executable"; continue; }
  if [ "$waited" = 0 ]; then
    waited=1
    n=0
    while [ ! -e /tmp/pc-postgres-ready ] && [ "$n" -lt 1500 ]; do sleep 0.2; n=$((n + 1)); done
    [ -e /tmp/pc-postgres-ready ] || { echo 'Disposable PostgreSQL did not become ready.'; exit 24; }
  fi
  echo "=== run $name"
  t0=$(date +%s)
  { "$exe" -noLogo -result-trx "/src/@@RESULTS@@/$suite.trx" -result-ctrf "/src/@@RESULTS@@/$suite.ctrf.json" @@RUNNERWORDS@@ 2>&1; echo $? > /tmp/pc-suite-rc; } | tee "/src/@@RESULTS@@/$suite.log"
  rc=$(cat /tmp/pc-suite-rc)
  if [ "$rc" = 0 ] && grep -Eq 'Total: 0($|[^0-9])' "/src/@@RESULTS@@/$suite.log"; then echo "NO TESTS RAN in $name: the filter matched nothing"; rc=9; fi
  elapsed=$(( $(date +%s) - t0 ))
  [ "$rc" = 0 ] || status=1
  summary="$summary\n$name: exit $rc, ${elapsed} s"
done
printf "\n=== summary%b\n" "$summary"
exit $status
"""
    return (
        template.replace("@@RESULTS@@", plan.results_relative)
        .replace("@@SUITES@@", suite_list)
        .replace("@@CONFIGLOWER@@", config_lower)
        .replace("@@DOBUILD@@", do_build)
        .replace("@@SUITECOUNT@@", str(len(plan.suites)))
        .replace("@@BUILDWORDS@@", build_words)
        .replace("@@RUNNERWORDS@@", runner_words)
    )


def apply_test_run(
    plan: TestRunPlan,
    *,
    wsl_path_converter: Callable[..., str] | None = None,
    mirrored_runner: Callable[..., hc.MirroredWslResult] | None = None,
    auto_budget_probe: Callable[..., str | None] | None = None,
    native_command_runner: Callable[..., hc.NativeCommandResult] | None = None,
    native_postgres_runner: Callable[..., Any] | None = None,
    dotnet_resolver: Callable[..., hc.DotnetResolution] | None = None,
    postgres_resolver: Callable[..., hc.PostgresResolution] | None = None,
) -> int:
    """Execute the planned test run on either the WSL or Native lane."""
    if plan.host_lane == "Native":
        return _apply_native(
            plan,
            native_command_runner=native_command_runner,
            native_postgres_runner=native_postgres_runner,
            dotnet_resolver=dotnet_resolver,
            postgres_resolver=postgres_resolver,
        )
    return _apply_wsl(
        plan,
        wsl_path_converter=wsl_path_converter,
        mirrored_runner=mirrored_runner,
        auto_budget_probe=auto_budget_probe,
    )


@contextlib.contextmanager
def acquire_worktree_lock(lock_path: Path) -> Iterator[None]:
    """Acquire a non-blocking exclusive per-worktree lock, failing closed on contention."""
    lock_path.parent.mkdir(parents=True, exist_ok=True)
    fd = os.open(str(lock_path), os.O_CREAT | os.O_RDWR, 0o600)
    locked = False
    try:
        if os.name == "nt":
            import msvcrt

            os.lseek(fd, 0, os.SEEK_SET)
            try:
                msvcrt.locking(fd, msvcrt.LK_NBLCK, 1)
            except OSError as exc:
                raise RuntimeError("Another build/test check owns this worktree. Use another worktree or wait.") from exc
            locked = True
        else:
            import fcntl

            try:
                fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError as exc:
                raise RuntimeError("Another build/test check owns this worktree. Use another worktree or wait.") from exc
            locked = True
        yield
    finally:
        if locked:
            try:
                if os.name == "nt":
                    import msvcrt

                    os.lseek(fd, 0, os.SEEK_SET)
                    msvcrt.locking(fd, msvcrt.LK_UNLCK, 1)
                else:
                    import fcntl

                    fcntl.flock(fd, fcntl.LOCK_UN)
            except OSError:
                pass
        os.close(fd)


def _apply_native(
    plan: TestRunPlan,
    *,
    native_command_runner=None,
    native_postgres_runner=None,
    dotnet_resolver=None,
    postgres_resolver=None,
) -> int:
    with acquire_worktree_lock(plan.context.root / "artifacts" / "check.lock"):
        return _apply_native_locked(
            plan,
            native_command_runner=native_command_runner,
            native_postgres_runner=native_postgres_runner,
            dotnet_resolver=dotnet_resolver,
            postgres_resolver=postgres_resolver,
        )


def _apply_native_locked(
    plan: TestRunPlan,
    *,
    native_command_runner=None,
    native_postgres_runner=None,
    dotnet_resolver=None,
    postgres_resolver=None,
) -> int:
    opts = plan.options
    resolve_pg = postgres_resolver or hc.resolve_postgres_bin
    resolve_dn = dotnet_resolver or hc.resolve_dotnet
    run_cmd = native_command_runner or hc.invoke_native_command
    with_pg = native_postgres_runner or hc.invoke_with_native_postgres

    pg = resolve_pg(opts.postgres_bin)
    if not pg.ok or pg.bin is None:
        raise RuntimeError(pg.error or "PostgreSQL binaries not found.")
    dotnet = resolve_dn(plan.context.root, probe=True)
    if not dotnet.ok or not dotnet.path or not dotnet.sdk or not dotnet.root:
        raise RuntimeError(dotnet.error or ".NET SDK not found.")

    platform = hc.get_native_platform()
    native_storage = hc.get_native_storage(plan.context, platform, no_runtime_async=opts.no_runtime_async)
    native_build_dir = Path(plan.plan_payload["BuildOutput"])
    run_budget = int(plan.plan_payload["RunnerBudget"])
    build_budget = int(plan.plan_payload["BuildBudget"])
    cache_enabled = not opts.no_cache and not opts.no_build and not opts.fresh_build
    started = time.monotonic()

    pg_version_probe = run_cmd(str(hc.get_postgres_tool(pg.bin, "postgres")), ["--version"], timeout_seconds=30)
    pg_version = pg_version_probe.output.strip() if pg_version_probe.exit_code == 0 else ""
    env_id = hc.get_native_environment_id(dotnet.sdk, platform.rid, pg_version)
    manifest_sha256 = ""
    cache_inputs: dict[str, Any] = {}
    cache_inputs_hash = ""
    if cache_enabled:
        manifest_sha256 = hc.text_sha256(hc.manifest_to_text(hc.get_source_manifest(plan.context.root)))
        cache_inputs = hc.new_native_cache_inputs(
            manifest_sha256,
            plan.suites,
            opts.filters,
            opts.query_filters,
            opts.parallel,
            opts.runner_arguments,
            opts.configuration,
            not opts.no_runtime_async,
            dotnet.sdk,
            platform.rid,
            hc.get_cache_max_threads(opts.max_threads, str(run_budget)),
            hc.get_cache_utc_date(),
        )
        cache_inputs_hash = hc.get_result_inputs_hash(cache_inputs)
        matches = [
            entry
            for entry in hc.find_reusable_results(
                plan.context.root / "artifacts" / "test-results", cache_inputs_hash, plan.suites
            )
            if entry.image_id == env_id
        ]
        if matches:
            reused = matches[0]
            elapsed = round(time.monotonic() - started)
            print(
                f"REUSED passing results from {reused.folder} (key {reused.key[:16]}); "
                "nothing was built or run. Use --no-cache to run anyway."
            )
            print(f"Total wall time: {elapsed} s. Results: {reused.folder}")
            return 0

    plan.results_host.mkdir(parents=True, exist_ok=True)
    native_storage.package_directory.mkdir(parents=True, exist_ok=True)
    print(f"Results folder: {plan.results_host}")
    print(
        f"PC_TEST_BUDGET cpus={os.cpu_count() or 1} runnerCpus={run_budget} "
        f"maxThreads={run_budget if opts.max_threads == 'auto' else opts.max_threads} "
        f"buildMaxCpuCount={build_budget} timeoutSeconds={plan.timeout_seconds}"
    )
    native_env = {
        "ArtifactsPath": str(native_build_dir),
        "NUGET_PACKAGES": str(native_storage.package_directory),
        "DOTNET_ROOT": dotnet.root,
        "DOTNET_NOLOGO": "1",
        "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        "DOTNET_GENERATE_ASPNET_CERTIFICATE": "false",
        "DOTNET_CLI_HOME": str(native_build_dir / ".sdk-cache" / "dotnet"),
        "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH": "false",
    }

    def remaining() -> int:
        return max(1, math.floor(plan.timeout_seconds - (time.monotonic() - started)))

    names = {s: f"PremiereCalendar.{s}Tests" for s in plan.suites}
    status = 0
    built = False
    failed_build: set[str] = set()
    summary: list[str] = []
    cache_blocked: str | None = None
    try:
        if cache_enabled and not hc.is_source_unchanged(plan.context.root, manifest_sha256):
            cache_blocked = "the source changed between the cache key and the start of the build"
        if not opts.no_build:
            native_build_dir.mkdir(parents=True, exist_ok=True)
            if len(plan.suites) > 1:
                slnf = native_build_dir / "pc-selected-tests.slnf"
                rel_sln = os.path.relpath(plan.context.root / "PremiereCalendar.slnx", native_build_dir).replace("\\", "/")
                projects = ["PremiereCalendar/PremiereCalendar.csproj"] + [
                    f"tests/{names[s]}/{names[s]}.csproj" for s in plan.suites
                ]
                slnf.write_text(
                    json.dumps({"solution": {"path": rel_sln, "projects": projects}}, separators=(",", ":")),
                    encoding="utf-8",
                    newline="\n",
                )
                res = run_cmd(
                    dotnet.path,
                    ["build", str(slnf), *plan.build_arguments],
                    environment=native_env,
                    working_directory=plan.context.root,
                    echo=True,
                    timeout_seconds=remaining(),
                )
                if res.exit_code == 0:
                    built = True
            if not built:
                for suite in plan.suites:
                    name = names[suite]
                    res = run_cmd(
                        dotnet.path,
                        ["build", f"tests/{name}/{name}.csproj", *plan.build_arguments],
                        environment=native_env,
                        working_directory=plan.context.root,
                        echo=True,
                        timeout_seconds=remaining(),
                    )
                    if res.exit_code != 0:
                        failed_build.add(suite)
                        status = 1
                        summary.append(f"{name}: build failed")

        runnable = [s for s in plan.suites if s not in failed_build]
        if runnable:

            def run_suites(variables: dict[str, str]) -> None:
                nonlocal status
                suite_env = {"DOTNET_ROOT": dotnet.root, "DOTNET_NOLOGO": "1", **variables}
                for suite in runnable:
                    name = names[suite]
                    apphost = native_build_dir / "bin" / name / opts.configuration.lower() / name
                    base_args = [
                        "-noLogo",
                        "-result-trx",
                        str(plan.results_host / f"{suite}.trx"),
                        "-result-ctrf",
                        str(plan.results_host / f"{suite}.ctrf.json"),
                        *plan.runner_arguments,
                    ]
                    if apphost.is_file():
                        exe = str(apphost)
                        cmd_args = base_args
                    elif apphost.with_suffix(".dll").is_file():
                        exe = dotnet.path
                        cmd_args = [str(apphost.with_suffix(".dll")), *base_args]
                    else:
                        status = 1
                        summary.append(f"{name}: no executable")
                        continue
                    log_path = plan.results_host / f"{suite}.log"
                    res = run_cmd(
                        exe,
                        cmd_args,
                        environment=suite_env,
                        working_directory=plan.context.root,
                        echo=True,
                        log_path=log_path,
                        timeout_seconds=remaining(),
                    )
                    code = res.exit_code
                    if code == 0 and log_path.is_file() and TOTAL_ZERO_RE.search(log_path.read_text(encoding="utf-8")):
                        code = 9
                    if code != 0:
                        status = 1
                    summary.append(f"{name}: exit {code}")

            with_pg(pg.bin, run_suites)
    finally:
        if (
            opts.fresh_build
            and native_build_dir.exists()
            and re.fullmatch(r"native-.*-fresh-[0-9a-f]{8}", native_build_dir.name)
        ):
            shutil.rmtree(native_build_dir, ignore_errors=True)

    for line in summary:
        print(line)
    if status == 0 and cache_enabled and not cache_blocked and not hc.is_source_unchanged(plan.context.root, manifest_sha256):
        cache_blocked = "the source changed while the tests ran"
    if status == 0 and cache_enabled and not cache_blocked and cache_inputs.get("utcDate") == hc.get_cache_utc_date():
        if hc.results_passed(plan.results_host, plan.suites):
            hc.write_result_key(plan.results_host, cache_inputs, cache_inputs_hash, env_id, plan.suites)
    return status


def _apply_wsl(
    plan: TestRunPlan,
    *,
    wsl_path_converter=None,
    mirrored_runner=None,
    auto_budget_probe=None,
) -> int:
    opts = plan.options
    started = time.monotonic()
    to_wsl = wsl_path_converter or hc.convert_to_wsl_path
    run_mirrored = mirrored_runner or hc.invoke_mirrored_wsl
    probe_budget = auto_budget_probe or hc.get_wsl_auto_budget

    wsl_root = to_wsl(plan.context.root, wsl_distribution=plan.wsl_distribution)
    run_id = os.urandom(5).hex()
    sdk_cache_owner = "container-local" if opts.fresh_build else plan.storage.build_volume
    network = f"pcpg-net-{run_id}"
    server = f"pcpg-db-{run_id}"
    runner_name = f"pcpg-test-{run_id}"
    password = os.urandom(16).hex()
    subnet_octet = random.randint(1, 249)
    cpus_word = "$pc_budget" if opts.cpus == "auto" else opts.cpus
    threads_word = '"$pc_budget"' if opts.max_threads == "auto" else hc.bash_literal(opts.max_threads)
    build_cpus_word = "$pc_budget" if opts.build_max_cpu_count == "auto" else opts.build_max_cpu_count
    build_mount = "" if opts.fresh_build else f"-v {hc.bash_literal(plan.storage.build_volume)}:/build"
    if opts.source_mount == "Mirror":
        src_mounts = (
            f'-v "$pc_src":/src '
            f"-v {hc.bash_literal(f'{wsl_root}/artifacts')}:/src/artifacts "
            f"-v {hc.bash_literal(f'{wsl_root}/{plan.results_relative}/local-data')}:/src/.local-data"
        )
    else:
        src_mounts = '-v "$pc_src":/src'

    inner = build_wsl_inner_script(plan)
    inner_encoded = base64.b64encode(inner.replace("\r\n", "\n").encode("utf-8")).decode("ascii")
    cache_enabled = (
        not opts.no_cache
        and not opts.no_build
        and not opts.fresh_build
        and opts.source_mount == "Mirror"
    )
    lock_wait_seconds = min(600, plan.timeout_seconds // 3)
    cache_state: dict[str, Any] = {"inputs": None, "hash": "", "candidates": []}

    def build_script(sync: hc.MirrorSyncInfo) -> str:
        cache_block = ""
        if cache_enabled:
            resolved_auto = "auto"
            if opts.max_threads == "auto":
                probed = probe_budget(plan.wsl_distribution)
                resolved_auto = probed if probed else f"unresolved-{run_id}"
            inputs = {
                "schema": 3,
                "manifest": sync.manifest_sha256,
                "maxThreads": hc.get_cache_max_threads(opts.max_threads, resolved_auto),
                "utcDate": hc.get_cache_utc_date(),
                "suites": sorted(plan.suites),
                "filter": sorted(opts.filters),
                "queryFilter": sorted(opts.query_filters),
                "parallel": "" if opts.parallel is None else opts.parallel,
                "runnerArguments": list(opts.runner_arguments),
                "configuration": opts.configuration,
                "runtimeAsync": not opts.no_runtime_async,
                "postgresImage": plan.postgres_image,
                "cacheFlavor": plan.cache_flavor,
            }
            inputs_hash = hc.get_result_inputs_hash(inputs)
            candidates = hc.find_reusable_results(
                plan.context.root / "artifacts" / "test-results", inputs_hash, plan.suites
            )
            cache_state["inputs"] = inputs
            cache_state["hash"] = inputs_hash
            cache_state["candidates"] = candidates
            reuse_loop = ""
            if candidates:
                words = " ".join(hc.bash_literal(f"{c.name}|{c.image_id}") for c in candidates)
                reuse_loop = (
                    f"for pc_candidate in {words}; do\n"
                    '  [ "${pc_candidate#*|}" = "$dev_image" ] || continue\n'
                    f"  printf %s \"${{pc_candidate%%|*}}\" > {hc.bash_literal(f'{sync.run_directory_wsl}/reuse.txt')}\n"
                    "  exit 60\n"
                    "done"
                )
            cache_block = (
                f"mkdir -p {hc.bash_literal(sync.run_directory_wsl)}\n"
                f"printf %s \"$dev_image\" > {hc.bash_literal(f'{sync.run_directory_wsl}/image-id.txt')}\n"
                f"{reuse_loop}"
            )

        quoted_dirs = hc.bash_literal(f"{wsl_root}/artifacts")
        preflight_dev = hc.get_harness_preflight(opts.dev_image)
        preflight_pg = hc.get_harness_preflight(plan.postgres_image, image_variable="postgres_image", skip_engine=True)
        lock_path = hc.bash_literal(f"{wsl_root}/artifacts/check.lock")
        return f"""set -eu
cleanup() {{
  original=$?
  trap - EXIT INT TERM
  set +e
  phase cleanup
  cleanup_failed=0
  cleanup_resource container "$runner_id" '{runner_name}' "$runner_attempted"
  cleanup_resource container "$server_id" '{server}' "$server_attempted"
  cleanup_resource network "$network_id" '{network}' "$network_attempted"
  [ "$original" = 0 ] || exit "$original"
  [ "$cleanup_failed" = 0 ] || exit 75
}}
cleanup_resource() {{
  kind=$1; id=$2; name=$3; attempted=$4
  [ "$attempted" = 1 ] || return 0
  if [ -z "$id" ]; then
    echo "PC_TEST_CLEANUP kind=$kind name=$name label={run_id} state=unresolved-creation" >&2
    cleanup_failed=1; return 0
  fi
  case "$id" in *[!0-9a-f]*|'') cleanup_failed=1; echo "PC_TEST_CLEANUP kind=$kind name=$name state=invalid-id" >&2; return 0 ;; esac
  if [ "${{#id}}" != 64 ]; then cleanup_failed=1; echo "PC_TEST_CLEANUP kind=$kind name=$name state=invalid-id" >&2; return 0; fi
  format='{{{{.Id}}}}|{{{{index .Labels "premierecalendar.test"}}}}'
  if [ "$kind" = container ]; then
    format='{{{{.Id}}}}|{{{{index .Config.Labels "premierecalendar.test"}}}}'
  fi
  identity=$(timeout --kill-after=1s 45s docker "$kind" inspect --format "$format" "$id" 2>/dev/null)
  if [ "$identity" != "$id|{run_id}" ]; then
    echo "PC_TEST_CLEANUP kind=$kind id=$id label={run_id} state=unresolved-identity" >&2
    cleanup_failed=1; return 0
  fi
  if [ "$kind" = container ]; then
    timeout --kill-after=1s 45s docker container rm -f "$id" >/dev/null 2>&1
  else
    timeout --kill-after=1s 45s docker network rm "$id" >/dev/null 2>&1
  fi
  if [ "$?" = 0 ]; then echo "PC_TEST_CLEANUP kind=$kind id=$id label={run_id} state=removed"
  else echo "PC_TEST_CLEANUP kind=$kind id=$id label={run_id} state=unresolved-removal" >&2; cleanup_failed=1; fi
}}
runner_id=''; server_id=''; network_id=''
runner_attempted=0; server_attempted=0; network_attempted=0
{preflight_dev}
command -v flock >/dev/null
command -v timeout >/dev/null
mkdir -p {quoted_dirs}
{cache_block}
{preflight_pg}
exec 9>{lock_path}
flock -n 9 || {{ echo 'Another build/test check owns this worktree; waiting up to {lock_wait_seconds} seconds for it.' >&2; flock -w {lock_wait_seconds} 9; }} || {{ echo 'Another build/test check still owns this worktree. Use another worktree.' >&2; exit 21; }}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
phase() {{ echo "PC_TEST_PHASE $1 started after $SECONDS s"; }}
phase source-sync
{sync.sync_script}
phase containers
export POSTGRES_PASSWORD='{password}' PGPASSWORD='{password}' PC_TEST_PASSWORD='{password}'
pc_ncpu=$(nproc 2>/dev/null || echo 2)
pc_budget=$(( pc_ncpu / 2 )); [ "$pc_budget" -ge 2 ] || pc_budget=2; [ "$pc_budget" -le 64 ] || pc_budget=64
pc_pg_cpus=$(( {cpus_word} / 2 )); [ "$pc_pg_cpus" -ge 2 ] || pc_pg_cpus=2
printf 'PC_TEST_BUDGET engineCpus=%s runnerCpus=%s maxThreads=%s buildMaxCpuCount=%s postgresCpus=%s timeoutSeconds=%s\\n' "$pc_ncpu" "{cpus_word}" {threads_word} "{build_cpus_word}" "$pc_pg_cpus" '{plan.timeout_seconds}'
created=0
for attempt in 0 1 2 3 4 5; do
  octet=$(( ({subnet_octet} + attempt * 7) % 250 + 1 ))
  network_attempted=1
  if network_id=$(docker network create --label premierecalendar.test={run_id} --subnet "10.141.$octet.0/24" '{network}' 2>/dev/null); then created=1; break; fi
done
[ "$created" = 1 ] || {{ echo 'Could not create an isolated 10.141.x.0/24 network.' >&2; exit 22; }}
server_attempted=1
server_id=$(docker run --pull=never -d --name '{server}' --label premierecalendar.test={run_id} --network '{network}' --cpus=$pc_pg_cpus --tmpfs /var/lib/postgresql \\
  -e POSTGRES_PASSWORD -e POSTGRES_USER=premierecalendar -e POSTGRES_DB=postgres \\
  "$postgres_image" -c max_connections=300)
runner_attempted=1
runner_id=$(docker create --pull=never --name '{runner_name}' --label premierecalendar.test={run_id} --network '{network}' --cpus={cpus_word} -e PC_BUDGET=$pc_budget {src_mounts} \\
  -v {hc.bash_literal(plan.storage.nuget_volume)}:/root/.nuget/packages {build_mount} -w /src \\
  -e DOTNET_CLI_HOME=/build/.sdk-cache/dotnet -e DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false -e DOTNET_GENERATE_ASPNET_CERTIFICATE=false -e NUGET_PLUGINS_CACHE_PATH=/build/.sdk-cache/nuget-plugins -e PC_SDK_CACHE_OWNER={hc.bash_literal(sdk_cache_owner)} -e ArtifactsPath=/build -e NUGET_PACKAGES=/root/.nuget/packages -e NUGET_SCRATCH=/root/.nuget/packages/.scratch -e NUGET_HTTP_CACHE_PATH=/root/.nuget/packages/.http-cache -e DOTNET_NOLOGO=1 -e DOTNET_CLI_TELEMETRY_OPTOUT=1 \\
  -e PREMIERECALENDAR_TEST_POSTGRES='Host={server};Port=5432;Database=postgres;Username=premierecalendar;Timeout=60;Command Timeout=120' \\
  -e PREMIERECALENDAR_TEST_POSTGRES_PASSWORD_FILE=/tmp/pc-test-postgres-password \\
  -e PC_TEST_PASSWORD -e PC_INNER_SCRIPT='{inner_encoded}' "$dev_image" sh /src/eng/run-with-sdk-cache.sh sh -c 'echo "$PC_INNER_SCRIPT" | base64 -d | sh -s')
case "$runner_id$server_id$network_id" in *[!0-9a-f]*|'') echo 'Invalid immutable test resource identity.' >&2; exit 28 ;; esac
[ "${{#runner_id}}" = 64 ] && [ "${{#server_id}}" = 64 ] && [ "${{#network_id}}" = 64 ] || exit 28
echo "PC_TEST_RESOURCES runner=$runner_id server=$server_id network=$network_id label={run_id}"
phase build-and-tests
docker start --attach "$runner_id" </dev/null &
attach_pid=$!
ready=0
deadline=$((SECONDS + 180))
while [ "$SECONDS" -lt "$deadline" ]; do
  if docker exec -e PGPASSWORD '{server}' psql -h 127.0.0.1 -U premierecalendar -d postgres -Atc 'select 1' >/dev/null 2>&1; then ready=1; break; fi
  kill -0 "$attach_pid" 2>/dev/null || break
  sleep 0.2
done
if [ "$ready" = 1 ]; then
  until docker exec "$runner_id" touch /tmp/pc-postgres-ready >/dev/null 2>&1; do
    kill -0 "$attach_pid" 2>/dev/null || break
    sleep 0.2
  done
elif kill -0 "$attach_pid" 2>/dev/null; then
  echo 'Disposable PostgreSQL did not become ready.' >&2; docker logs --tail 40 '{server}' >&2 || true; exit 24
fi
wait "$attach_pid"
"""

    cleanup_grace = min(300, max(30, plan.timeout_seconds // 3))
    remaining_now = math.floor(plan.timeout_seconds - (time.monotonic() - started))
    if remaining_now < cleanup_grace + 11:
        raise RuntimeError("Insufficient total test deadline remains for execution, cleanup and drain.")

    print(f"Results folder: {plan.results_host}")
    print(f"Test run label: premierecalendar.test={run_id}; resource names: {runner_name}, {server}, {network}")
    browser_before = hc.get_checkout_state(plan.context.root) if "Browser" in plan.suites else None
    try:
        result = run_mirrored(
            build_script,
            plan.context,
            plan.storage,
            wsl_root,
            run_id,
            source_mount=opts.source_mount,
            wsl_distribution=plan.wsl_distribution,
            remaining_seconds=lambda: math.floor(plan.timeout_seconds - (time.monotonic() - started)),
            cleanup_grace_seconds=cleanup_grace,
        )
    except Exception:
        sys.stderr.write(
            f"Test resources with label premierecalendar.test={run_id} may remain: "
            f"{runner_name}, {server}, {network}. Guest cleanup is unconfirmed; "
            "inspect exact ownership before removal.\n"
        )
        raise
    if result.exit_code == 60:
        matches = [c for c in cache_state["candidates"] if c.name == result.reuse_folder]
        if not matches:
            raise RuntimeError("The reuse decision named a results folder that was not offered.")
        reused = matches[0]
        print(
            f"REUSED passing results from {reused.folder} (key {reused.key[:16]}); "
            "no container was started. Use --no-cache to run anyway."
        )
        print(f"Total wall time: {round(time.monotonic() - started)} s. Results: {reused.folder}")
        return 0
    if browser_before is not None:
        hc.write_browser_source(
            plan.results_host,
            browser_before,
            hc.get_checkout_state(plan.context.root),
            bool(opts.filters or opts.query_filters or opts.runner_arguments),
            opts.no_build,
        )
    if (
        result.exit_code == 0
        and cache_enabled
        and cache_state["inputs"] is not None
        and cache_state["inputs"]["utcDate"] == hc.get_cache_utc_date()
        and result.image_id
        and re.fullmatch(r"sha256:[0-9a-f]{64}", result.image_id)
        and hc.results_passed(plan.results_host, plan.suites)
    ):
        hc.write_result_key(plan.results_host, cache_state["inputs"], cache_state["hash"], result.image_id, plan.suites)
    return int(result.exit_code)


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Run PremiereCalendar xUnit.net 4 tests with throwaway PostgreSQL.")
    parser.add_argument(
        "--project", "--suite", dest="projects", action="append", default=None,
        help="Suites: Unit, Component, Integration, Browser or All (repeatable or comma-separated).",
    )
    parser.add_argument("--filter", dest="filters", action="append", default=[], help="Test-name substrings (OR).")
    parser.add_argument("--query-filter", dest="query_filters", action="append", default=[], help="xUnit query filters.")
    parser.add_argument("--parallel", choices=["none", "collections", "all"], help="Assembly parallelization mode.")
    parser.add_argument("--max-threads", default="auto", help="Max test threads (number, auto, default, unlimited, 2x).")
    parser.add_argument(
        "--runner-arguments", "--extra-test-arguments", dest="runner_arguments", action="append", default=[],
        help="Extra xUnit runner arguments (comma-separated; use = for leading-dash values).",
    )
    parser.add_argument("--configuration", choices=["Release", "Debug"], default="Release")
    parser.add_argument("--cpus", default="auto", help="CPU limit: auto or 1..64.")
    parser.add_argument("--build-max-cpu-count", default="auto", help="MSBuild workers: auto or 1..64.")
    parser.add_argument("--postgres19-candidate", action="store_true", help="Use compose.postgres19-candidate.yaml.")
    parser.add_argument("--no-runtime-async", action="store_true", help="Disable .NET runtime-async mode.")
    parser.add_argument("--no-restore", action="store_true", help="Pass --no-restore to dotnet build.")
    parser.add_argument("--no-build", action="store_true", help="Run previous build output without rebuilding.")
    parser.add_argument("--fresh-build", action="store_true", help="Build in a throwaway location.")
    parser.add_argument("--source-mount", choices=["Mirror", "Windows"], default=None)
    parser.add_argument("--no-cache", action="store_true", help="Skip test result reuse cache.")
    parser.add_argument("--build-volume", default=None)
    parser.add_argument("--dev-image", default=None)
    parser.add_argument("--nuget-volume", default=None)
    parser.add_argument("--wsl-distribution", default=None)
    parser.add_argument("--cache-flavor", choices=["musl", "glibc"], default=None)
    parser.add_argument("--timeout-seconds", type=int, default=0, help="0=scaled default, else 60..86400.")
    parser.add_argument("--lane", choices=["Auto", "Native", "Wsl"], default="Auto")
    parser.add_argument("--postgres-bin", default=None)
    parser.add_argument("--plan", "--dry-run", dest="plan", action="store_true", help="Print plan without running.")
    parser.add_argument("--root", type=Path, default=None, help="Repository root.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output for --plan.")
    return parser


def _options_from_args(args: argparse.Namespace) -> TestRunOptions:
    explicit_container: set[str] = set()
    if args.source_mount is not None:
        explicit_container.add("--source-mount")
    if args.wsl_distribution is not None:
        explicit_container.add("--wsl-distribution")
    if args.dev_image is not None:
        explicit_container.add("--dev-image")
    if args.build_volume is not None:
        explicit_container.add("--build-volume")
    if args.nuget_volume is not None:
        explicit_container.add("--nuget-volume")
    if args.cache_flavor is not None:
        explicit_container.add("--cache-flavor")
    return TestRunOptions(
        projects=tuple(args.projects) if args.projects else ("UnitTests", "ComponentTests", "IntegrationTests"),
        filters=tuple(args.filters),
        query_filters=tuple(args.query_filters),
        parallel=args.parallel,
        max_threads=args.max_threads,
        runner_arguments=tuple(args.runner_arguments),
        configuration=args.configuration,
        cpus=args.cpus,
        build_max_cpu_count=args.build_max_cpu_count,
        postgres19_candidate=args.postgres19_candidate,
        no_runtime_async=args.no_runtime_async,
        no_restore=args.no_restore,
        no_build=args.no_build,
        fresh_build=args.fresh_build,
        source_mount=args.source_mount or "Mirror",
        no_cache=args.no_cache,
        build_volume=args.build_volume,
        dev_image=args.dev_image or DEFAULT_DEV_IMAGE,
        nuget_volume=args.nuget_volume,
        wsl_distribution=args.wsl_distribution,
        cache_flavor=args.cache_flavor,
        timeout_seconds=args.timeout_seconds,
        lane=args.lane,
        postgres_bin=args.postgres_bin,
        explicit_container_flags=frozenset(explicit_container),
    )


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        plan = plan_test_run(_options_from_args(args), root=args.root)
    except (ValueError, hc.HarnessError, wsl_transport.WslTransportError) as exc:
        print(str(exc), file=sys.stderr)
        return 2

    if args.plan:
        if args.json:
            print(json.dumps(plan.plan_payload, indent=2))
        else:
            for key, value in plan.plan_payload.items():
                print(f"{key}: {value}")
        return 0

    try:
        code = apply_test_run(plan)
    except (RuntimeError, FileNotFoundError, hc.HarnessError, wsl_transport.WslTransportError) as exc:
        print(str(exc), file=sys.stderr)
        return 1
    if code != 0:
        print(f"Tests did not pass (exit code {code}; see the messages above).", file=sys.stderr)
        return code
    print(f"All requested test projects passed ({', '.join(plan.suites)}).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
