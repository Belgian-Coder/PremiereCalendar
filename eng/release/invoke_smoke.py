"""Step 7a: hardened runtime smoke test of the exact exported image.

Python equivalent of eng/release/Invoke-Smoke.ps1.
"""

from __future__ import annotations

import argparse
import json
import re
import shutil
import sys
from collections.abc import Sequence
from dataclasses import dataclass
from pathlib import Path
from typing import Any

_RELEASE_DIR = Path(__file__).resolve().parent
if str(_RELEASE_DIR) not in sys.path:
    sys.path.insert(0, str(_RELEASE_DIR))

import release_common as rc  # noqa: E402

OUTPUT_NAMES: tuple[str, ...] = (
    "smoke-health.json",
    "smoke-assets.json",
    "smoke-zoneinfo.log",
    "smoke-timezone-probe.log",
    "smoke-runtime.log",
    "smoke-nightly-planner.log",
    "smoke-security.log",
    "smoke-logfiles.log",
    "smoke-downgrade-command.json",
    "smoke-database-verify.json",
)
NIGHTLY_START_RE = re.compile(r"Nightly calendar plan .* started")
NIGHTLY_FAIL_RE = re.compile(r"Nightly calendar plan scheduling failed|Nightly calendar schedule is invalid")
NIGHTLY_LINE_RE = re.compile(r"Nightly calendar plan .* started|Nightly calendar coverage")


@dataclass(frozen=True)
class SmokePlan:
    context: rc.ReleaseContext
    keep_resources: bool
    network: str
    db_container: str
    app_container: str
    cli_container: str
    probe_build_container: str
    subnet: str
    label: str
    probe_root: Path
    outputs: tuple[Path, ...]
    steps: tuple[str, ...]


def plan_smoke(
    bundle: str | Path,
    *,
    keep_resources: bool = False,
    repo_root: Path | None = None,
) -> SmokePlan:
    ctx = rc.get_release_context(bundle, repo_root=repo_root)
    cfg = ctx.config
    p = ctx.prefix
    network = f"{p}_smoke_net"
    db = f"{p}_smoke_db"
    app = f"{p}_smoke_app"
    cli = f"{p}_smoke_cli"
    probe_build = f"{p}_smoke_probe"
    subnet = rc.get_release_subnet(ctx, 1)
    label = f"premierecalendar.validation=smoke-{ctx.bundle_name}"
    probe_root = ctx.bundle / "smoke-timezone-probe"
    outputs = tuple(ctx.bundle / name for name in OUTPUT_NAMES)
    steps = (
        f"Refuse if smoke evidence, {probe_root}, containers {db}/{app}/{cli} or network {network} exist",
        f"Verify the local image {cfg['imageTag']} against build-metadata.json "
        "(id, linux/amd64, version and revision labels)",
        f"Build the time-zone probe (eng/release/timezone-probe) with {cfg['sdkImage']}",
        f"docker network create --internal --subnet {subnet} {network}; "
        f"start {cfg['postgresImage']} (tmpfs, no ports) and the image hardened like production",
        "Check /health/ready, /health/version, root HTML, the Blazor asset, zoneinfo and the time-zone probe, "
        "nightly planner logs, log-file writes, UID/GID, hardening flags",
        "Run database verify and database prepare-legacy-checkpoints with the image entrypoint; "
        "remove the smoke resources on success",
    )
    return SmokePlan(
        context=ctx,
        keep_resources=keep_resources,
        network=network,
        db_container=db,
        app_container=app,
        cli_container=cli,
        probe_build_container=probe_build,
        subnet=subnet,
        label=label,
        probe_root=probe_root,
        outputs=outputs,
        steps=steps,
    )


def apply_smoke(
    plan: SmokePlan,
    *,
    session: rc.ReleaseSession | None = None,
) -> dict[str, Any]:
    ctx = plan.context
    cfg = ctx.config
    sess = rc.start_release_session(ctx, script_name=__file__, base_session=session)
    rc.assert_files_absent([*plan.outputs, plan.probe_root])
    rc.assert_local_docker_available(sess)
    rc.assert_docker_names_free(
        sess,
        containers=[plan.db_container, plan.app_container, plan.cli_container, plan.probe_build_container],
        networks=[plan.network],
    )

    metadata = rc.read_json(ctx.bundle / "build-metadata.json")
    image = rc.invoke_local_docker_json(sess, "image", "inspect", str(cfg["imageTag"]))[0]
    if image.get("Id") != metadata.get("localImageIdentity"):
        raise rc.ReleaseError("The local image id differs from build-metadata.json.")
    if (
        image.get("Os") != "linux"
        or image.get("Architecture") != "amd64"
        or metadata.get("os") != "linux"
        or metadata.get("architecture") != "amd64"
    ):
        raise rc.ReleaseError("Image platform mismatch.")
    labels = (image.get("Config") or {}).get("Labels") or {}
    if (
        labels.get("org.opencontainers.image.revision") != metadata.get("sourceRevision")
        or labels.get("org.opencontainers.image.version") != cfg["version"]
    ):
        raise rc.ReleaseError("Image labels differ from build-metadata.json.")
    image_id = str(image["Id"])

    probe_src = plan.probe_root / "src"
    probe_out = plan.probe_root / "out"
    probe_src.mkdir(parents=True)
    probe_out.mkdir(parents=True)
    tz_dir = _RELEASE_DIR / "timezone-probe"
    shutil.copy2(tz_dir / "Program.cs", probe_src / "Program.cs")
    shutil.copy2(tz_dir / "TimezoneProbe.csproj", probe_src / "TimezoneProbe.csproj")
    rc.invoke_local_docker(
        sess,
        "run",
        "--rm",
        "--name",
        plan.probe_build_container,
        "-v",
        f"{rc.convert_to_wsl_path(probe_src)}:/probe-src:ro",
        "-v",
        f"{rc.convert_to_wsl_path(probe_out)}:/out",
        "--tmpfs",
        "/tmp:rw,size=512m",
        "-e",
        "DOTNET_CLI_HOME=/tmp/dotnet-home",
        "-e",
        "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false",
        "-e",
        "DOTNET_CLI_TELEMETRY_OPTOUT=1",
        "--entrypoint",
        "sh",
        str(cfg["sdkImage"]),
        "-ec",
        "cp -r /probe-src /tmp/probe && dotnet publish /tmp/probe -c Release -p:UseAppHost=false -o /out",
    )
    if not (probe_out / "TimezoneProbe.dll").is_file():
        raise rc.ReleaseError("The time-zone probe was not built.")

    connection = "Host=smoke-db;Database=premierecalendar;Username=premierecalendar;GSS Encryption Mode=Disable"
    used_subnet = rc.new_release_network(
        sess, ctx, offset=1, label=plan.label, name=plan.network, internal=True
    )
    rc.invoke_local_docker(
        sess,
        "run",
        "-d",
        "--name",
        plan.db_container,
        "--label",
        plan.label,
        "--network",
        plan.network,
        "--network-alias",
        "smoke-db",
        "--read-only",
        "--tmpfs",
        "/var/lib/postgresql:rw,size=512m",
        "--tmpfs",
        "/tmp:rw,size=64m",
        "--tmpfs",
        "/run/postgresql:rw,size=16m",
        "-e",
        "PGDATA=/var/lib/postgresql/data/pgdata",
        "-e",
        "POSTGRES_USER=premierecalendar",
        "-e",
        "POSTGRES_DB=premierecalendar",
        "-e",
        "POSTGRES_HOST_AUTH_METHOD=trust",
        str(cfg["postgresImage"]),
    )
    rc.wait_local_condition(
        sess,
        lambda: rc.test_local_docker(
            sess, "exec", plan.db_container, "pg_isready", "-U", "premierecalendar", "-d", "premierecalendar"
        ),
        attempts=30,
        message="The smoke PostgreSQL did not become ready.",
    )

    hardening = [
        "--read-only",
        "--user",
        "1654:999",
        "--cap-drop",
        "ALL",
        "--security-opt",
        "no-new-privileges:true",
        "--tmpfs",
        "/tmp:rw,noexec,nosuid,size=64m",
        "--tmpfs",
        "/app/App_Data:rw,uid=1654,gid=999,mode=0770,size=128m",
    ]
    rc.invoke_local_docker(
        sess,
        "run",
        "-d",
        "--name",
        plan.app_container,
        "--label",
        plan.label,
        "--network",
        plan.network,
        *hardening,
        "-v",
        f"{rc.convert_to_wsl_path(probe_out)}:/probe:ro",
        "-e",
        "TZ=Europe/Brussels",
        "-e",
        "AppDatabase__Provider=PostgreSql",
        "-e",
        f"AppDatabase__ConnectionString={connection}",
        "-e",
        "ProviderScheduler__Enabled=false",
        "-e",
        "ProviderDeltaSync__Enabled=false",
        "-e",
        "CalendarWarmup__Enabled=true",
        "-e",
        "CalendarWarmup__RunOnStartup=false",
        "-e",
        "CalendarWarmup__NightlyEnabled=true",
        "-e",
        "CalendarWarmup__NightlyTimeZone=Europe/Brussels",
        "-e",
        "CalendarWarmup__NightlyLocalTime=02:00:00",
        "-e",
        "CalendarCache__Enabled=false",
        "-e",
        "CalendarCache__AdjacentWeekPrefetchEnabled=false",
        "-e",
        "ItemEnrichmentCache__Enabled=false",
        "-e",
        "ImdbDataset__Enabled=false",
        image_id,
    )
    rc.wait_local_condition(
        sess,
        lambda: rc.test_local_docker(
            sess, "exec", plan.app_container, "wget", "-qO-", "http://127.0.0.1:8080/health/ready"
        ),
        attempts=90,
        message="The candidate app did not become ready.",
    )

    health_text = "\n".join(
        rc.invoke_local_docker(sess, "exec", plan.app_container, "wget", "-qO-", "http://127.0.0.1:8080/health/version")
    )
    health = json.loads(health_text)
    if health.get("version") != cfg["version"] or health.get("sourceRevision") != metadata.get("sourceRevision"):
        raise rc.ReleaseError("The running identity differs from the build metadata.")
    if health.get("databaseSchemaVersion") != cfg["databaseSchemaVersion"] or not health.get("database", {}).get("healthy"):
        raise rc.ReleaseError("Schema version or database health is wrong.")
    perf = health.get("performanceDiagnostics", {})
    op_log = health.get("operationalLogging", {})
    if (
        not perf.get("healthy")
        or perf.get("droppedEvents") != 0
        or perf.get("writerFailures") != 0
        or op_log.get("failureCount") != 0
    ):
        raise rc.ReleaseError("Diagnostics or operational logging are unhealthy.")
    rc.write_new_text(ctx.bundle / "smoke-health.json", health_text + "\n")

    root_html = "\n".join(
        rc.invoke_local_docker(sess, "exec", plan.app_container, "wget", "-qO-", "http://127.0.0.1:8080/")
    )
    if "_framework/blazor.web.js" not in root_html:
        raise rc.ReleaseError("The root HTML does not reference the Blazor boot asset.")
    asset_lines = [
        line.strip()
        for line in rc.invoke_local_docker(
            sess,
            "exec",
            plan.app_container,
            "sh",
            "-ec",
            "wget -qO- http://127.0.0.1:8080/_framework/blazor.web.js | tee /tmp/blazor.js | "
            "sha256sum | cut -c1-64; wc -c < /tmp/blazor.js",
        )
    ]
    if len(asset_lines) < 2 or int(asset_lines[1]) <= 0:
        raise rc.ReleaseError("The Blazor boot asset is empty.")
    rc.write_new_json(
        ctx.bundle / "smoke-assets.json",
        {
            "rootHtmlBytes": len(root_html),
            "blazorWebJsSha256": asset_lines[0],
            "blazorWebJsBytes": int(asset_lines[1]),
        },
    )

    zoneinfo = "\n".join(
        rc.invoke_local_docker(
            sess,
            "exec",
            plan.app_container,
            "sh",
            "-ec",
            "test -f /usr/share/zoneinfo/Europe/Brussels && stat -c %n:%s /usr/share/zoneinfo/Europe/Brussels",
        )
    )
    rc.write_new_text(ctx.bundle / "smoke-zoneinfo.log", zoneinfo + "\n")
    rc.invoke_local_docker(
        sess,
        "exec",
        plan.app_container,
        "sh",
        "-ec",
        'test "$DOTNET_SYSTEM_GLOBALIZATION_INVARIANT" = false && ls /usr/lib/libicuuc.so.*',
    )
    probe_log = "\n".join(
        rc.invoke_local_docker(
            sess,
            "exec",
            plan.app_container,
            "sh",
            "-ec",
            "mkdir /tmp/timezone-probe && cp /probe/TimezoneProbe.dll /probe/TimezoneProbe.deps.json "
            "/probe/TimezoneProbe.runtimeconfig.json /probe/TimezoneProbe.pdb /tmp/timezone-probe/ && "
            "dotnet /tmp/timezone-probe/TimezoneProbe.dll",
        )
    )
    rc.write_new_text(ctx.bundle / "smoke-timezone-probe.log", probe_log + "\n")
    if "RESULT=PASS" not in probe_log:
        raise rc.ReleaseError("The time-zone probe did not pass.")

    sess.sleep_fn(2.0)
    runtime_log = ctx.bundle / "smoke-runtime.log"
    rc.invoke_local_docker_to_file(sess, runtime_log, "logs", plan.app_container)
    runtime_text = runtime_log.read_text(encoding="utf-8-sig", errors="replace")
    if not NIGHTLY_START_RE.search(runtime_text) or "Nightly calendar coverage" not in runtime_text:
        raise rc.ReleaseError("The nightly planner did not log its plan and coverage.")
    if NIGHTLY_FAIL_RE.search(runtime_text):
        raise rc.ReleaseError("The nightly planner reported a scheduling failure.")
    nightly_lines = [line for line in runtime_text.splitlines() if NIGHTLY_LINE_RE.search(line)]
    rc.write_new_text(ctx.bundle / "smoke-nightly-planner.log", "\n".join(nightly_lines) + "\n")

    log_files = "\n".join(
        rc.invoke_local_docker(
            sess,
            "exec",
            plan.app_container,
            "sh",
            "-ec",
            r"test $(id -u) = 1654 && test $(id -g) = 999 && "
            r"find /app/App_Data/logs -type f -name \*.ndjson -exec wc -c {} +",
        )
    )
    if not re.search(r"\d", log_files):
        raise rc.ReleaseError("No log file was written under the read-only runtime.")
    rc.write_new_text(ctx.bundle / "smoke-logfiles.log", log_files + "\n")

    security = "\n".join(
        rc.invoke_local_docker(
            sess,
            "inspect",
            plan.app_container,
            "--format",
            "{{.Image}} {{.Config.User}} {{.HostConfig.ReadonlyRootfs}} {{.HostConfig.SecurityOpt}} {{.HostConfig.CapDrop}}",
        )
    )
    labels_json = "\n".join(
        rc.invoke_local_docker(sess, "inspect", plan.app_container, "--format", "{{json .Config.Labels}}")
    )
    if not rc.SECURITY_PROOF_RE.search(security):
        raise rc.ReleaseError("The hardened runtime flags are not as expected.")
    rc.write_new_text(ctx.bundle / "smoke-security.log", security + "\n" + labels_json + "\n")

    cli_args = [
        "run",
        "--rm",
        "--name",
        plan.cli_container,
        "--network",
        plan.network,
        *hardening,
        "-e",
        "AppDatabase__Provider=PostgreSql",
        "-e",
        f"AppDatabase__ConnectionString={connection}",
        "--entrypoint",
        "dotnet",
        image_id,
        "PremiereCalendar.dll",
        "database",
    ]
    downgrade = "\n".join(rc.invoke_local_docker(sess, *cli_args, "prepare-legacy-checkpoints"))
    rc.write_new_text(ctx.bundle / "smoke-downgrade-command.json", downgrade + "\n")
    if not rc.DOWNGRADE_SUCCESS_RE.search(downgrade):
        raise rc.ReleaseError("database prepare-legacy-checkpoints did not report success.")
    verify = "\n".join(rc.invoke_local_docker(sess, *cli_args, "verify"))
    rc.write_new_text(ctx.bundle / "smoke-database-verify.json", verify + "\n")

    if not plan.keep_resources:
        for name in (plan.app_container, plan.db_container):
            rc.test_local_docker(sess, "rm", "-f", name)
        rc.test_local_docker(sess, "network", "rm", plan.network)
    return {
        "imageTag": cfg["imageTag"],
        "imageId": image_id,
        "network": plan.network,
        "subnet": used_subnet,
        "cleanedUp": not plan.keep_resources,
    }


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Run hardened smoke test on the release image.")
    parser.add_argument("--bundle", required=True)
    parser.add_argument("--keep-resources", action="store_true")
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true")
    parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        plan = plan_smoke(args.bundle, keep_resources=args.keep_resources)
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_USAGE

    if args.dry_run:
        rc.emit_plan("Invoke-Smoke", plan.steps, as_json=args.json)
        return rc.EXIT_OK

    try:
        result = apply_smoke(plan)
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
        print(f"Smoke test passed for {result['imageTag']} ({result['imageId']}).")
    return rc.EXIT_OK


if __name__ == "__main__":
    raise SystemExit(main())
