"""Step 4: audit NuGet dependencies of the shipped project for vulnerabilities.

Python equivalent of eng/release/Invoke-NuGetAudit.ps1.
"""

from __future__ import annotations

import argparse
import json
import sys
from collections.abc import Sequence
from dataclasses import dataclass
from pathlib import Path
from typing import Any

_RELEASE_DIR = Path(__file__).resolve().parent
if str(_RELEASE_DIR) not in sys.path:
    sys.path.insert(0, str(_RELEASE_DIR))

import release_common as rc  # noqa: E402


@dataclass(frozen=True)
class NuGetAuditPlan:
    context: rc.ReleaseContext
    log_path: Path
    container: str
    staging: str
    package_cache: rc.ReleaseCacheVolume
    steps: tuple[str, ...]


def plan_nuget_audit(
    bundle: str | Path,
    *,
    repo_root: Path | None = None,
) -> NuGetAuditPlan:
    ctx = rc.get_release_context(bundle, repo_root=repo_root)
    cfg = ctx.config
    log_path = ctx.bundle / "release-nuget-audit.log"
    container = f"{ctx.prefix}_nuget_audit"
    staging = f"/tmp/{ctx.prefix}-nuget-src"
    package_cache = rc.get_release_cache_volume("nuget")
    steps = (
        f"Refuse if {log_path}, container {container} or the WSL directory {staging} already exist",
        f"Verify {ctx.source_archive} against build-metadata.json (SHA-256) and extract it to {staging} "
        "inside the selected WSL distribution",
        f"Create the persistent release volume {package_cache.name} ({package_cache.label}) if missing; "
        "it holds only public NuGet packages and is never deleted",
        f"docker run {cfg['sdkImage']} (NuGet HTTP cache on tmpfs, so vulnerability data is always fetched fresh): "
        "dotnet restore + dotnet list package --vulnerable --include-transitive "
        "for PremiereCalendar/PremiereCalendar.csproj",
        f"Save the output as {log_path}; fail unless it reports no vulnerable packages; "
        "remove the temporary copy and container",
    )
    return NuGetAuditPlan(
        context=ctx,
        log_path=log_path,
        container=container,
        staging=staging,
        package_cache=package_cache,
        steps=steps,
    )


def apply_nuget_audit(
    plan: NuGetAuditPlan,
    *,
    session: rc.ReleaseSession | None = None,
) -> dict[str, Any]:
    ctx = plan.context
    cfg = ctx.config
    sess = rc.start_release_session(ctx, script_name=__file__, base_session=session)
    rc.assert_files_absent([plan.log_path])
    rc.assert_local_docker_available(sess)
    rc.assert_docker_names_free(sess, containers=[plan.container])
    rc.initialize_release_cache_volume(sess, "nuget")

    metadata = rc.read_json(ctx.bundle / "build-metadata.json")
    if metadata.get("version") != cfg["version"] or not rc.HEX40_RE.fullmatch(str(metadata.get("sourceRevision") or "")):
        raise rc.ReleaseError("build-metadata.json does not describe this release.")
    if rc.get_file_sha256(ctx.source_archive) != metadata.get("sourceArchiveSha256"):
        raise rc.ReleaseError("The source archive differs from the build metadata.")

    wsl_archive = rc.convert_to_wsl_path(ctx.source_archive)
    wsl_log = rc.convert_to_wsl_path(plan.log_path)
    q_staging = rc.convert_to_shell_quoted(plan.staging)
    q_archive = rc.convert_to_shell_quoted(wsl_archive)
    q_log = rc.convert_to_shell_quoted(wsl_log)
    q_cache = rc.convert_to_shell_quoted(plan.package_cache.name)
    script = "\n".join(
        [
            "set -eu",
            'docker() { command docker --host unix:///var/run/docker.sock "$@"; }',
            f"if [ -e {q_staging} ]; then echo 'Refusing to reuse an existing staging directory.' >&2; exit 2; fi",
            f"mkdir -p {q_staging}",
            f"trap 'rm -rf {q_staging}' EXIT",
            f"tar -xf {q_archive} -C {q_staging}",
            f"docker run --rm --name {plan.container} --read-only --tmpfs /tmp:rw,size=1536m "
            f"-v {q_staging}:/src:rw -v {q_cache}:/nuget-packages:rw \\",
            "  -e DOTNET_CLI_HOME=/tmp/dotnet-home -e DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false "
            "-e NUGET_PACKAGES=/nuget-packages -e NUGET_SCRATCH=/nuget-packages/.scratch "
            "-e NUGET_HTTP_CACHE_PATH=/tmp/nuget-http-cache -e DOTNET_CLI_TELEMETRY_OPTOUT=1 "
            "-e ArtifactsPath=/tmp/PremiereCalendar.Build \\",
            f"  --entrypoint sh {cfg['sdkImage']} -ec 'dotnet restore /src/PremiereCalendar/PremiereCalendar.csproj "
            "&& dotnet list /src/PremiereCalendar/PremiereCalendar.csproj package --vulnerable "
            f"--include-transitive --no-restore' > {q_log} 2>&1",
        ]
    )
    exit_code = rc.invoke_local_shell(sess, script)
    log_text = ""
    if plan.log_path.is_file():
        log_text = plan.log_path.read_text(encoding="utf-8-sig", errors="replace")
    if exit_code != 0:
        if log_text:
            tail = "\n".join(log_text.splitlines()[-40:])
            sys.stderr.write(tail + "\n")
        raise rc.ReleaseError(f"The NuGet restore/audit command failed (exit {exit_code}).")
    if not rc.NO_VULNERABLE_PACKAGES_RE.search(log_text):
        raise rc.ReleaseError('The NuGet audit did not report "has no vulnerable packages"; see the log.')
    if rc.NU_WARNING_RE.search(log_text):
        raise rc.ReleaseError(
            "The NuGet audit reported NU1900-NU1905 (vulnerability data unavailable or a vulnerable package); see the log."
        )
    return {"passed": True, "logPath": str(plan.log_path), "cacheVolume": plan.package_cache.name}


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Run NuGet vulnerability audit on the committed source archive.")
    parser.add_argument("--bundle", required=True)
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true")
    parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        plan = plan_nuget_audit(args.bundle)
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_USAGE

    if args.dry_run:
        rc.emit_plan("Invoke-NuGetAudit", plan.steps, as_json=args.json)
        return rc.EXIT_OK

    try:
        result = apply_nuget_audit(plan)
    except rc.ReleaseTimeoutError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_TIMEOUT
    except rc.ReleasePrerequisiteError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_MISSING
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_ERROR

    if args.json:
        print(json.dumps(result, indent=2))
    else:
        print("NuGet audit passed: no vulnerable packages.")
    return rc.EXIT_OK


if __name__ == "__main__":
    raise SystemExit(main())
