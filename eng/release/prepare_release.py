"""Step 1: take a fresh, verified NAS backup and capture the installed baseline.

Python equivalent of eng/release/Prepare-Release.ps1.
"""

from __future__ import annotations

import argparse
import json
import re
import shutil
import sys
import urllib.error
import urllib.request
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from pathlib import Path
from typing import Any

_RELEASE_DIR = Path(__file__).resolve().parent
if str(_RELEASE_DIR) not in sys.path:
    sys.path.insert(0, str(_RELEASE_DIR))

import release_common as rc  # noqa: E402


@dataclass(frozen=True)
class PrepareReleasePlan:
    context: rc.ReleaseContext
    allow_mutation: bool
    maximum_backup_age_hours: int
    tags: tuple[str, str, str]
    outputs: tuple[Path, ...]
    steps: tuple[str, ...]


def plan_prepare_release(
    bundle: str | Path,
    *,
    allow_mutation: bool = False,
    maximum_backup_age_hours: int = 26,
    repo_root: Path | None = None,
) -> PrepareReleasePlan:
    if not (1 <= maximum_backup_age_hours <= 168):
        raise rc.ReleaseError("MaximumBackupAgeHours must be between 1 and 168.")
    ctx = rc.get_release_context(bundle, repo_root=repo_root)
    cfg = ctx.config
    tag_prefix = f"{ctx.prefix}-prep"
    tags = (
        f"{tag_prefix}-pre-upgrade-backup",
        f"{tag_prefix}-backup-strict",
        f"{tag_prefix}-backup-health",
    )
    outputs = [ctx.installed / "containers-before.json", ctx.private / "backup-summary.json"]
    for tag in tags:
        for suffix in ("-exec-id.txt", "-exec.bin", ".log"):
            outputs.append(ctx.private / f"{tag}{suffix}")
    steps = (
        "Refuse if any backup evidence for this bundle already exists",
        f"Read-only Portainer checks: endpoint {cfg['endpointId']} is the NAS, stack {cfg['stackId']} is at "
        f"revision {cfg['expectedStackRevision']} and pins {cfg['oldImageDigest']} exactly once, "
        "the app, database and backup containers are running and healthy, and the live PostgreSQL major version "
        "is the tested one",
        f"Read-only HTTP check of {cfg['directUrl']}/health/version: version {cfg['oldVersion']}, "
        f"schema {cfg['oldSchemaVersion']}, database healthy",
        f"Restricted copy of the stack configuration and native Portainer backup under {cfg['privateBackupRoot']} "
        "(POST, needs --allow-mutation)",
        f"Exec in {cfg['backupContainer']}: backup-postgres.sh, verify-backups.sh, verify-backups.sh --health "
        f"into BACKUP_ROOT=/backups/pre-upgrade-{ctx.bundle_name}-<UTC stamp> (POST)",
        f"Exactly one fresh .dump under {cfg['nasBackupShare']} whose SHA-256 matches its sidecar; "
        "stack revision unchanged during the backup",
        f"Write {ctx.installed / 'containers-before.json'} and {ctx.private / 'backup-summary.json'}",
    )
    return PrepareReleasePlan(
        context=ctx,
        allow_mutation=allow_mutation,
        maximum_backup_age_hours=maximum_backup_age_hours,
        tags=tags,
        outputs=tuple(outputs),
        steps=steps,
    )


def _default_http_get_json(url: str, timeout_sec: int = 20) -> dict[str, Any]:
    try:
        with urllib.request.urlopen(url, timeout=timeout_sec) as resp:
            return json.loads(resp.read().decode("utf-8-sig"))
    except (urllib.error.URLError, TimeoutError, ValueError) as exc:
        raise rc.ReleaseError(f"HTTP GET failed for {url}: {exc}") from exc


def _default_tar_list(archive_path: Path, session: rc.ReleaseSession) -> list[str]:
    tar_exe = shutil.which("tar")
    if not tar_exe:
        raise rc.ReleasePrerequisiteError("tar executable is required to verify the native Portainer backup archive.")
    res = rc.run_subprocess_with_tree_kill([tar_exe, "-tzf", str(archive_path)], timeout_seconds=120.0)
    if res.timed_out:
        raise rc.ReleaseTimeoutError(f"tar -tzf timed out (tree killed: {res.tree_killed}).")
    if res.returncode != 0:
        detail = res.stderr.strip()
        msg = "The native Portainer backup archive is invalid."
        if detail:
            msg += f" stderr: {detail}"
        raise rc.ReleaseError(msg)
    return [line for line in res.stdout.splitlines() if line.strip()]


def apply_prepare_release(
    plan: PrepareReleasePlan,
    *,
    session: rc.ReleaseSession | None = None,
    http_get_json: Callable[[str, int], dict[str, Any]] | None = None,
    tar_lister: Callable[[Path, rc.ReleaseSession], list[str]] | None = None,
    stamp: str | None = None,
) -> dict[str, Any]:
    if not plan.allow_mutation:
        raise rc.ReleaseRefusalError(
            "This step creates backups through Portainer exec calls; run it with --allow-mutation."
        )
    ctx = plan.context
    cfg = ctx.config
    sess = rc.start_release_session(ctx, allow_mutation=True, script_name=__file__, base_session=session)
    rc.assert_files_absent(plan.outputs)

    endpoint = f"/api/endpoints/{cfg['endpointId']}/docker"
    engine = rc.invoke_release_api(sess, f"{endpoint}/info")
    if engine.get("Name") != "NAS":
        raise rc.ReleaseError(f"Endpoint {cfg['endpointId']} is not the NAS.")
    stack = rc.invoke_release_api(sess, f"/api/stacks/{cfg['stackId']}")
    source = rc.invoke_release_api(sess, f"/api/stacks/{cfg['stackId']}/file")
    if stack.get("Id") != cfg["stackId"] or stack.get("StackFileVersion") != cfg["expectedStackRevision"]:
        raise rc.ReleaseError(
            f"Expected PremiereCalendar stack {cfg['stackId']} revision {cfg['expectedStackRevision']}, "
            f"found revision {stack.get('StackFileVersion')}."
        )
    stack_content = str(source.get("StackFileContent", ""))
    if stack_content.count(str(cfg["oldImageDigest"])) != 1:
        raise rc.ReleaseError("The accepted old app pin is not unique in the current stack source.")

    before = rc.get_nas_container_baseline(
        sess,
        [str(cfg["appContainer"]), str(cfg["databaseContainer"]), str(cfg["backupContainer"])],
    )
    for container in before:
        if container.get("Status") != "running" or container.get("Health") != "healthy":
            raise rc.ReleaseError(f"Required container is not running and healthy: {container.get('Name')}")
        if container.get("Name") == f"/{cfg['appContainer']}" and container.get("Image") != cfg["oldImageDigest"]:
            raise rc.ReleaseError("The current app image differs from the accepted old release.")

    db_container = rc.invoke_release_api(sess, f"{endpoint}/containers/{cfg['databaseContainer']}/json")
    rc.assert_release_postgres_major(db_container, str(cfg["postgresImage"]))

    get_json = http_get_json or _default_http_get_json
    health = get_json(f"{cfg['directUrl']}/health/version", 20)
    if (
        health.get("version") != cfg["oldVersion"]
        or health.get("databaseSchemaVersion") != cfg["oldSchemaVersion"]
        or not health.get("database", {}).get("healthy")
    ):
        raise rc.ReleaseError("The installed identity or schema differs from the expected baseline.")
    if cfg.get("oldSourceRevision") and health.get("sourceRevision") != cfg["oldSourceRevision"]:
        raise rc.ReleaseError("The installed source revision differs from the expected baseline.")

    utc_stamp = stamp or rc.utc_stamp_compact()
    backup_folder = f"pre-upgrade-{ctx.bundle_name}-{utc_stamp}"
    restricted = Path(str(cfg["privateBackupRoot"])) / f"{utc_stamp}-before-{ctx.bundle_name}"
    if restricted.exists():
        raise rc.ReleaseError("The restricted backup destination already exists; refusing to overwrite.")
    ctx.installed.mkdir(parents=True, exist_ok=True)
    ctx.private.mkdir(parents=True, exist_ok=True)
    restricted.mkdir(parents=True)

    rc.write_new_json(restricted / "stack.json", stack)
    rc.write_new_json(restricted / "source.json", source)
    rc.write_new_text(restricted / "docker-compose.yml", stack_content + "\n")
    rc.write_new_json(ctx.installed / "containers-before.json", before)

    native = restricted / "portainer.tar.gz"
    rc.invoke_release_api(sess, "/api/backup", method="POST", body={"Password": ""}, out_file=native)
    lister = tar_lister or _default_tar_list
    entries = lister(native, sess)
    if len(entries) < 1:
        raise rc.ReleaseError("The native Portainer backup archive is invalid.")

    backup_root_env = f"BACKUP_ROOT=/backups/{backup_folder}"
    rc.invoke_release_exec(
        sess,
        container=str(cfg["backupContainer"]),
        command=["env", backup_root_env, "/opt/backup/backup-postgres.sh"],
        tag=plan.tags[0],
        directory=ctx.private,
    )
    rc.invoke_release_exec(
        sess,
        container=str(cfg["backupContainer"]),
        command=["env", backup_root_env, "/opt/backup/verify-backups.sh"],
        tag=plan.tags[1],
        directory=ctx.private,
    )
    rc.invoke_release_exec(
        sess,
        container=str(cfg["backupContainer"]),
        command=[
            "env",
            backup_root_env,
            f"BACKUP_MAX_AGE_HOURS={plan.maximum_backup_age_hours}",
            "/opt/backup/verify-backups.sh",
            "--health",
        ],
        tag=plan.tags[2],
        directory=ctx.private,
    )

    backup_dir = Path(str(cfg["nasBackupShare"])) / backup_folder / "daily"
    dumps = sorted(p for p in backup_dir.glob("*.dump") if p.is_file())
    if len(dumps) != 1:
        raise rc.ReleaseError("Expected exactly one fresh dump in the unique pre-upgrade directory.")
    dump_path = dumps[0]
    dump_hash = rc.get_file_sha256(dump_path)
    sidecars = sorted(p for p in backup_dir.glob("*.sha256") if p.is_file())
    if len(sidecars) != 1:
        raise rc.ReleaseError("The fresh dump SHA-256 does not match its sidecar.")
    sidecar_text = sidecars[0].read_text(encoding="utf-8-sig")
    if not re.search(rf"(?im)^{re.escape(dump_hash)}\s", sidecar_text):
        raise rc.ReleaseError("The fresh dump SHA-256 does not match its sidecar.")

    current_stack = rc.invoke_release_api(sess, f"/api/stacks/{cfg['stackId']}")
    if current_stack.get("StackFileVersion") != cfg["expectedStackRevision"]:
        raise rc.ReleaseError("The stack changed during the backup; do not activate from this baseline.")

    summary: dict[str, Any] = {
        "Version": cfg["version"],
        "PreparedUtc": rc.utc_now_iso(),
        "PrivateBackup": str(restricted),
        "NativeEntries": len(entries),
        "NativeSha256": rc.get_file_sha256(native),
        "StackId": stack["Id"],
        "StackRevision": stack["StackFileVersion"],
        "PreviousImage": cfg["oldImageDigest"],
        "BackupRoot": f"/backups/{backup_folder}",
        "DatabaseDumpPath": str(dump_path),
        "DatabaseDumpBytes": dump_path.stat().st_size,
        "DatabaseDumpSha256": dump_hash,
        "DatabaseDump": sidecar_text.splitlines(),
    }
    rc.write_new_json(ctx.private / "backup-summary.json", summary)
    return summary


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Take a fresh NAS backup and capture installed baseline.")
    parser.add_argument("--bundle", required=True)
    parser.add_argument("--allow-mutation", action="store_true")
    parser.add_argument("--maximum-backup-age-hours", type=int, default=26)
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true")
    parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        plan = plan_prepare_release(
            args.bundle,
            allow_mutation=args.allow_mutation,
            maximum_backup_age_hours=args.maximum_backup_age_hours,
        )
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_USAGE

    if args.dry_run:
        rc.emit_plan(f"Prepare-Release {plan.context.bundle_name}", plan.steps, as_json=args.json)
        return rc.EXIT_OK

    try:
        summary = apply_prepare_release(plan)
    except rc.ReleaseRefusalError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_REFUSED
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
        public_summary = {
            "Version": summary["Version"],
            "PreparedUtc": summary["PreparedUtc"],
            "NativeEntries": summary["NativeEntries"],
            "NativeSha256": summary["NativeSha256"],
            "StackId": summary["StackId"],
            "StackRevision": summary["StackRevision"],
            "PreviousImage": summary["PreviousImage"],
            "DatabaseDumpFileName": Path(summary["DatabaseDumpPath"]).name,
            "DatabaseDumpBytes": summary["DatabaseDumpBytes"],
            "DatabaseDumpSha256": summary["DatabaseDumpSha256"],
            "RestrictedSummary": str(plan.context.private / "backup-summary.json"),
        }
        print(json.dumps(public_summary, indent=2))
    else:
        dump_name = Path(summary["DatabaseDumpPath"]).name
        print(
            f"Fresh backup verified: {dump_name}, {summary['DatabaseDumpBytes']} bytes, "
            f"SHA-256 {summary['DatabaseDumpSha256']}"
        )
        print(f"Restricted summary: {plan.context.private / 'backup-summary.json'}")
    return rc.EXIT_OK


if __name__ == "__main__":
    raise SystemExit(main())
