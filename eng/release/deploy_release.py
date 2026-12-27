"""Step 9: activate the loaded release image by swapping only the app digest in Portainer.

Python equivalent of eng/release/Deploy-Release.ps1.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
import time
import uuid
from collections.abc import Sequence
from dataclasses import dataclass
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

_RELEASE_DIR = Path(__file__).resolve().parent
if str(_RELEASE_DIR) not in sys.path:
    sys.path.insert(0, str(_RELEASE_DIR))

import release_common as rc  # noqa: E402
import release_gates as rg  # noqa: E402

ATTEMPT_TAG_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.-]{5,120}$")
APP_DB_LINE_RE = re.compile(r"AppDatabase(__|:)(Path|Provider)\b")
APP_DB_ENV_NAME_RE = re.compile(r"^AppDatabase(__|:)(Path|Provider)$")
APP_DB_ENV_ENTRY_RE = re.compile(r"^AppDatabase__(Path|Provider)=")
EXEC_SUFFIXES: tuple[str, ...] = (
    "pre-activation-backup-health",
    "pre-activation-setting",
    "pre-activation-migrations",
    "active-foreground-before",
)


@dataclass(frozen=True)
class DeployReleasePlan:
    context: rc.ReleaseContext
    allow_mutation: bool
    attempt_tag_prefix: str
    maximum_backup_age_hours: int
    activation_receipt: Path
    steps: tuple[str, ...]


def plan_deploy_release(
    bundle: str | Path,
    *,
    allow_mutation: bool = False,
    attempt_tag_prefix: str | None = None,
    maximum_backup_age_hours: int = 26,
    repo_root: Path | None = None,
) -> DeployReleasePlan:
    if not (1 <= maximum_backup_age_hours <= 168):
        raise rc.ReleaseError("MaximumBackupAgeHours must be between 1 and 168.")
    ctx = rc.get_release_context(bundle, repo_root=repo_root)
    cfg = ctx.config
    tag = (
        attempt_tag_prefix.strip()
        if attempt_tag_prefix
        else f"{ctx.prefix}-deploy-{rc.utc_stamp_compact(millis=True)}-{uuid.uuid4().hex}"
    )
    if not ATTEMPT_TAG_RE.fullmatch(tag):
        raise rc.ReleaseError(f"Invalid AttemptTagPrefix: {tag!r}")
    receipt = ctx.installed / "activation.json"
    setting_step = (
        f"Require the read-only receipt for '{cfg['requiredSettingKey']}' = '{cfg['requiredSettingValue']}'"
        if cfg.get("requiredSettingKey")
        else "No required persisted setting is configured"
    )
    steps = (
        "Re-validate all release gates and the bundle evidence (nothing is trusted from an earlier step)",
        f"Refuse if {receipt} exists or the exec evidence {tag}-* exists",
        f"Read-only Portainer checks: NAS endpoint; stack {cfg['stackId']} at revision {cfg['expectedStackRevision']}; "
        f"old digest {cfg['oldImageDigest']} pinned exactly once; stack containers unchanged since "
        f"installed\\containers-before.json; image {cfg['imageTag']} loaded with the audited digest; "
        "refuse when the stack file, stack Env or running app container sets AppDatabase Path or a "
        "non-PostgreSql provider (1.2.20+ stops at startup)",
        f"Backup freshness (younger than {maximum_backup_age_hours} h) through exec in {cfg['backupContainer']}; "
        "live migration history equals the proven one; no running foreground jobs (execs are Portainer POSTs)",
        setting_step,
        f"Save the candidate stack (only the app pin replaced) in the restricted backup folder, "
        f"then PUT /api/stacks/{cfg['stackId']}?endpointId={cfg['endpointId']} with PullImage=false, Prune=false "
        "(needs --allow-mutation)",
        f"Record the request before the PUT, then write {receipt} (from the live state when the reply is lost)",
    )
    return DeployReleasePlan(
        context=ctx,
        allow_mutation=allow_mutation,
        attempt_tag_prefix=tag,
        maximum_backup_age_hours=maximum_backup_age_hours,
        activation_receipt=receipt,
        steps=steps,
    )


def _parse_iso_utc(raw: str) -> datetime:
    text = raw.strip()
    if text.endswith("Z"):
        text = text[:-1] + "+00:00"
    dt = datetime.fromisoformat(text)
    if dt.tzinfo is None:
        dt = dt.replace(tzinfo=UTC)
    return dt.astimezone(UTC)


def apply_deploy_release(
    plan: DeployReleasePlan,
    *,
    session: rc.ReleaseSession | None = None,
) -> dict[str, Any]:
    if not plan.allow_mutation:
        raise rc.ReleaseRefusalError("Deployment changes the Portainer stack; run this step with --allow-mutation.")
    ctx = plan.context
    cfg = ctx.config
    sess = rc.start_release_session(ctx, allow_mutation=True, script_name=__file__, base_session=session)
    for suffix in EXEC_SUFFIXES:
        rc.assert_release_exec_evidence_available(ctx.private, f"{plan.attempt_tag_prefix}-{suffix}")
    if plan.activation_receipt.exists():
        raise rc.ReleaseError("Preserve the existing activation evidence; refusing a second activation.")

    if ctx.installed.is_dir():
        prior_requests = sorted(
            (p for p in ctx.installed.glob("activation-request-*.json") if p.is_file()),
            key=lambda p: p.stat().st_mtime,
            reverse=True,
        )
        for req_file in prior_requests:
            completed = rc.complete_release_activation(sess, ctx, rc.read_json(req_file))
            if completed is not None:
                return completed

    build = rc.read_json(ctx.bundle / "build-metadata.json")
    revision = str(build["sourceRevision"])
    endpoint = f"/api/endpoints/{cfg['endpointId']}/docker"
    info = rc.invoke_release_api(sess, f"{endpoint}/info")
    if info.get("Name") != "NAS":
        raise rc.ReleaseError("The deployment endpoint is not the NAS.")

    rg.assert_release_source_evidence(sess, ctx, revision)
    gates = rg.assert_release_image_gates(ctx)
    binding = rg.assert_restore_evidence_binding(ctx, gates.compat)
    new_digest = gates.config_digest
    old_digest = str(cfg["oldImageDigest"])
    backup = binding.backup

    load_receipt = rc.read_json(ctx.installed / "image-load.json")
    if load_receipt.get("ImageConfigurationDigest") != new_digest or load_receipt.get("SourceRevision") != revision:
        raise rc.ReleaseError("The image-load receipt does not describe the audited image.")

    if cfg.get("requiredSettingKey"):
        setting_receipt = rc.read_json(ctx.installed / "setting-verified.json")
        if (
            setting_receipt.get("version") != cfg["version"]
            or setting_receipt.get("sourceRevision") != revision
            or setting_receipt.get("key") != cfg["requiredSettingKey"]
            or setting_receipt.get("value") != cfg["requiredSettingValue"]
            or not setting_receipt.get("readOnly")
            or setting_receipt.get("oldAppRestarted") is not False
        ):
            raise rc.ReleaseError("The read-only persisted-setting receipt is missing or invalid.")

    before_raw = rc.read_json(ctx.installed / "containers-before.json")
    before = before_raw if isinstance(before_raw, list) else [before_raw]
    for prior in before:
        prior_name = str(prior["Name"]).lstrip("/")
        now = rc.invoke_release_api(sess, f"{endpoint}/containers/{prior_name}/json")
        state = now.get("State", {})
        health = (state.get("Health") or {}).get("Status")
        if now.get("Id") != prior.get("Id") or state.get("StartedAt") != prior.get("StartedAt"):
            raise rc.ReleaseError("The live containers changed since the pre-upgrade baseline capture.")
        if state.get("Status") != "running" or health != "healthy":
            raise rc.ReleaseError(f"A stack container is not running and healthy: {prior.get('Name')}")

    stack = rc.invoke_release_api(sess, f"/api/stacks/{cfg['stackId']}")
    current = rc.invoke_release_api(sess, f"/api/stacks/{cfg['stackId']}/file")
    if stack.get("StackFileVersion") != cfg["expectedStackRevision"]:
        raise rc.ReleaseError("Unexpected current stack revision.")
    stack_content = str(current.get("StackFileContent", ""))
    if stack_content.count(old_digest) != 1:
        raise rc.ReleaseError("The old app pin is not unique in the stack file.")

    app_db_settings: list[str] = [
        line for line in stack_content.splitlines() if APP_DB_LINE_RE.search(line)
    ]
    for env_item in (stack.get("Env") or []):
        name = str(env_item.get("name", ""))
        if APP_DB_ENV_NAME_RE.fullmatch(name):
            app_db_settings.append(f"{name}={env_item.get('value', '')}")
    app_entry = next((row for row in before if str(row.get("Name", "")).lstrip("/") == cfg["appContainer"]), None)
    if app_entry is not None:
        app_info = rc.invoke_release_api(sess, f"{endpoint}/containers/{app_entry['Id']}/json")
        for env_str in ((app_info.get("Config") or {}).get("Env") or []):
            if APP_DB_ENV_ENTRY_RE.search(str(env_str)):
                app_db_settings.append(str(env_str))
    blockers = rc.get_app_database_startup_blockers(app_db_settings)
    if blockers:
        raise rc.ReleaseError(" ".join(blockers))

    candidate_source = stack_content.replace(old_digest, new_digest)
    if candidate_source.replace(new_digest, old_digest) != stack_content:
        raise rc.ReleaseError("The candidate changes more than the single app pin.")

    image = rc.invoke_release_api(sess, f"{endpoint}/images/{cfg['imageTag']}/json")
    labels = (image.get("Config") or {}).get("Labels") or {}
    if image.get("Id") != new_digest or labels.get("org.opencontainers.image.revision") != revision:
        raise rc.ReleaseError("The loaded image identity gate failed.")

    candidate: dict[str, Any] = {
        "StackFileContent": candidate_source,
        "Env": stack.get("Env"),
        "Prune": False,
        "PullImage": False,
    }
    prepared_dt = _parse_iso_utc(str(backup["PreparedUtc"]))
    age_hours = (datetime.now(UTC) - prepared_dt).total_seconds() / 3600.0
    if age_hours > plan.maximum_backup_age_hours:
        raise rc.ReleaseError("The pre-upgrade backup is older than the accepted freshness window.")

    rc.invoke_release_exec(
        sess,
        container=str(cfg["backupContainer"]),
        directory=ctx.private,
        tag=f"{plan.attempt_tag_prefix}-pre-activation-backup-health",
        command=[
            "env",
            f"BACKUP_ROOT={backup['BackupRoot']}",
            f"BACKUP_MAX_AGE_HOURS={plan.maximum_backup_age_hours}",
            "/opt/backup/verify-backups.sh",
            "--health",
        ],
    )
    if cfg.get("requiredSettingKey"):
        setting_key = rc.assert_required_setting_key(cfg["requiredSettingKey"])
        sql = f"SELECT Value FROM AppParameters WHERE Key='{setting_key}';"
        val_out = rc.invoke_release_exec(
            sess,
            container=str(cfg["databaseContainer"]),
            directory=ctx.private,
            tag=f"{plan.attempt_tag_prefix}-pre-activation-setting",
            command=["psql", "-X", "-U", "premierecalendar", "-d", "premierecalendar", "-At", "-c", sql],
        )
        if val_out.strip() != str(cfg["requiredSettingValue"]):
            raise rc.ReleaseError(
                f"The persisted setting '{cfg['requiredSettingKey']}' must be '{cfg['requiredSettingValue']}' "
                "before activation; investigate without changing settings automatically."
            )

    live_history = rc.invoke_release_exec(
        sess,
        container=str(cfg["databaseContainer"]),
        directory=ctx.private,
        tag=f"{plan.attempt_tag_prefix}-pre-activation-migrations",
        command=[
            "psql",
            "-X",
            "-U",
            "premierecalendar",
            "-d",
            "premierecalendar",
            "-At",
            "-F",
            "|",
            "-c",
            "SELECT Version,Name,Checksum FROM SchemaMigrations ORDER BY Version;",
        ],
    )
    history_lines = [line for line in live_history.splitlines() if line]
    if len(history_lines) != int(cfg["oldSchemaVersion"]):
        raise rc.ReleaseError(
            "The live schema migration history differs from the history proven against the restored backup."
        )
    mig_map = gates.compat.get("migrationHistory") or {}
    for line in history_lines:
        parts = line.split("|", 2)
        expected = mig_map.get(parts[0]) if len(parts) == 3 else None
        if (
            len(parts) != 3
            or expected is None
            or parts[1] != expected.get("name")
            or parts[2].lower() != str(expected.get("checksum", "")).lower()
        ):
            raise rc.ReleaseError(
                "A live migration checksum differs from the exact-image restored-backup acceptance."
            )

    active_out = rc.invoke_release_exec(
        sess,
        container=str(cfg["databaseContainer"]),
        directory=ctx.private,
        tag=f"{plan.attempt_tag_prefix}-active-foreground-before",
        command=[
            "psql",
            "-X",
            "-U",
            "premierecalendar",
            "-d",
            "premierecalendar",
            "-At",
            "-c",
            "SELECT count(*) FROM ProviderWorkJobs WHERE State='Running' AND Priority<=100;",
        ],
    )
    if int(active_out.strip() or "0") > 0:
        raise rc.ReleaseError(
            "Foreground work is active; retry the activation after it completes (use a new --attempt-tag-prefix)."
        )

    candidate_path = Path(str(backup["PrivateBackup"])) / (
        f"candidate-{ctx.bundle_name}-{rc.utc_stamp_compact(millis=True)}.json"
    )
    rc.write_new_json(candidate_path, candidate)

    requested_utc = rc.utc_now_iso()
    started = time.monotonic()
    request = {
        "attemptTag": plan.attempt_tag_prefix,
        "SourceRevision": revision,
        "ImageConfigurationDigest": new_digest,
        "PreviousImageConfigurationDigest": old_digest,
        "ActivationRequestedUtc": requested_utc,
    }
    rc.write_new_json(ctx.installed / f"activation-request-{plan.attempt_tag_prefix}.json", request)
    try:
        result = rc.invoke_release_api(
            sess,
            f"/api/stacks/{cfg['stackId']}?endpointId={cfg['endpointId']}",
            method="PUT",
            body=candidate,
        )
    except Exception as lost:
        sys.stderr.write(f"Warning: the stack update returned no usable reply ({lost}); reading the live state.\n")
        try:
            completed = rc.complete_release_activation(sess, ctx, request)
        except Exception as read_err:
            sys.stderr.write(f"Warning: could not read the live state: {read_err}\n")
            completed = None
        if completed is not None:
            return completed
        sys.stderr.write(
            "Warning: the live stack does not show the update yet. Run deploy_release.py again with a new "
            "--attempt-tag-prefix; it completes the record if the update arrives.\n"
        )
        raise

    public: dict[str, Any] = {
        "attemptTag": plan.attempt_tag_prefix,
        "StackId": result.get("Id"),
        "StackFileVersion": result.get("StackFileVersion"),
        "Status": result.get("Status"),
        "UpdateDate": result.get("UpdateDate"),
        "SourceRevision": revision,
        "ImageConfigurationDigest": new_digest,
        "PreviousImageConfigurationDigest": old_digest,
        "ActivationRequestedUtc": requested_utc,
        "ActivationDurationMilliseconds": round((time.monotonic() - started) * 1000, 3),
    }
    rc.write_new_json(plan.activation_receipt, public)
    return public


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Activate the loaded image digest in the Portainer stack.")
    parser.add_argument("--bundle", required=True)
    parser.add_argument("--allow-mutation", action="store_true")
    parser.add_argument("--attempt-tag-prefix", default=None)
    parser.add_argument("--maximum-backup-age-hours", type=int, default=26)
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true")
    parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        plan = plan_deploy_release(
            args.bundle,
            allow_mutation=args.allow_mutation,
            attempt_tag_prefix=args.attempt_tag_prefix,
            maximum_backup_age_hours=args.maximum_backup_age_hours,
        )
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_USAGE

    if args.dry_run:
        rc.emit_plan(f"Deploy-Release {plan.context.bundle_name}", plan.steps, as_json=args.json)
        return rc.EXIT_OK

    try:
        receipt = apply_deploy_release(plan)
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

    print(json.dumps(receipt, indent=2))
    return rc.EXIT_OK


if __name__ == "__main__":
    raise SystemExit(main())
