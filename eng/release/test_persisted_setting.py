"""Step 8b (optional gate): read-only verification of a persisted application setting.

Python equivalent of eng/release/Test-PersistedSetting.ps1.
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
class PersistedSettingPlan:
    context: rc.ReleaseContext
    allow_mutation: bool
    receipt_path: Path
    tag: str
    steps: tuple[str, ...]


def plan_persisted_setting(
    bundle: str | Path,
    *,
    allow_mutation: bool = False,
    repo_root: Path | None = None,
) -> PersistedSettingPlan:
    ctx = rc.get_release_context(bundle, repo_root=repo_root)
    cfg = ctx.config
    receipt = ctx.installed / "setting-verified.json"
    tag = f"{ctx.prefix}-setting-readonly"
    first = (
        f"Require the persisted setting '{cfg['requiredSettingKey']}' to equal '{cfg['requiredSettingValue']}'"
        if cfg.get("requiredSettingKey")
        else "No required setting is configured: nothing to verify (the script stops)"
    )
    steps = (
        first,
        f"Refuse if {receipt} or the exec evidence {tag}* exist",
        "Compare the live app container with installed\\containers-before.json (id and start time)",
        f"Exec in {cfg['databaseContainer']}: psql -At in BEGIN READ ONLY; SELECT Value FROM AppParameters "
        "WHERE Key=...; COMMIT (Portainer POST)",
        f"Write {receipt}",
    )
    return PersistedSettingPlan(
        context=ctx,
        allow_mutation=allow_mutation,
        receipt_path=receipt,
        tag=tag,
        steps=steps,
    )


def apply_persisted_setting(
    plan: PersistedSettingPlan,
    *,
    session: rc.ReleaseSession | None = None,
) -> dict[str, Any]:
    ctx = plan.context
    cfg = ctx.config
    if not cfg.get("requiredSettingKey"):
        raise rc.ReleaseError(
            "No required setting is configured for this release "
            "(initialize_release.py --required-setting-key/--required-setting-value)."
        )
    if not plan.allow_mutation:
        raise rc.ReleaseRefusalError(
            "The read-only SQL runs through a Portainer exec POST; run this step with --allow-mutation."
        )
    sess = rc.start_release_session(ctx, allow_mutation=True, script_name=__file__, base_session=session)
    rc.assert_files_absent([plan.receipt_path])
    rc.assert_release_exec_evidence_available(ctx.private, plan.tag)

    build = rc.read_json(ctx.bundle / "build-metadata.json")
    before = rc.read_json(ctx.installed / "containers-before.json")
    before_list = before if isinstance(before, list) else [before]
    before_app = next((row for row in before_list if row.get("Name") == f"/{cfg['appContainer']}"), None)
    if before_app is None:
        raise rc.ReleaseError("Pre-activation app container entry is missing from containers-before.json.")

    endpoint = f"/api/endpoints/{cfg['endpointId']}/docker"
    app = rc.invoke_release_api(sess, f"{endpoint}/containers/{cfg['appContainer']}/json")
    if app.get("Id") != before_app.get("Id") or app.get("State", {}).get("StartedAt") != before_app.get("StartedAt"):
        raise rc.ReleaseError("The pre-activation app changed since the baseline capture.")

    setting_key = rc.assert_required_setting_key(cfg["requiredSettingKey"])
    sql = f"BEGIN READ ONLY; SELECT Value FROM AppParameters WHERE Key='{setting_key}'; COMMIT;"
    value = rc.invoke_release_exec(
        sess,
        container=str(cfg["databaseContainer"]),
        directory=ctx.private,
        tag=plan.tag,
        command=[
            "psql",
            "-X",
            "-q",
            "-U",
            "premierecalendar",
            "-d",
            "premierecalendar",
            "-At",
            "-v",
            "ON_ERROR_STOP=1",
            "-c",
            sql,
        ],
    )
    lines = [line for line in value.splitlines() if line not in ("BEGIN", "COMMIT", "")]
    if len(lines) != 1 or lines[0].strip() != str(cfg["requiredSettingValue"]):
        raise rc.ReleaseError(
            f"The persisted setting '{cfg['requiredSettingKey']}' is not '{cfg['requiredSettingValue']}'; "
            "investigate without changing settings automatically."
        )

    app_after = rc.invoke_release_api(sess, f"{endpoint}/containers/{cfg['appContainer']}/json")
    if app_after.get("Id") != app.get("Id") or app_after.get("State", {}).get("StartedAt") != app.get("State", {}).get(
        "StartedAt"
    ):
        raise rc.ReleaseError("The app changed during the read-only verification.")

    receipt: dict[str, Any] = {
        "version": cfg["version"],
        "sourceRevision": build["sourceRevision"],
        "key": cfg["requiredSettingKey"],
        "value": cfg["requiredSettingValue"],
        "readOnly": True,
        "oldAppRestarted": False,
        "oldAppContainer": app["Id"],
        "verifiedUtc": rc.utc_now_iso(),
    }
    rc.write_new_json(plan.receipt_path, receipt)
    return receipt


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Verify a persisted application setting read-only.")
    parser.add_argument("--bundle", required=True)
    parser.add_argument("--allow-mutation", action="store_true")
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true")
    parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        plan = plan_persisted_setting(args.bundle, allow_mutation=args.allow_mutation)
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_USAGE

    if args.dry_run:
        rc.emit_plan("Test-PersistedSetting", plan.steps, as_json=args.json)
        return rc.EXIT_OK

    try:
        receipt = apply_persisted_setting(plan)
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
