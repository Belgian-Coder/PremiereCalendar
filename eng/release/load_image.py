"""Step 8: load the verified image archive into the NAS Docker engine via Portainer.

Python equivalent of eng/release/Load-Image.ps1.
"""

from __future__ import annotations

import argparse
import json
import sys
import time
from collections.abc import Sequence
from dataclasses import dataclass
from pathlib import Path
from typing import Any

_RELEASE_DIR = Path(__file__).resolve().parent
if str(_RELEASE_DIR) not in sys.path:
    sys.path.insert(0, str(_RELEASE_DIR))

import release_common as rc  # noqa: E402
import release_gates as rg  # noqa: E402


@dataclass(frozen=True)
class LoadImagePlan:
    context: rc.ReleaseContext
    allow_mutation: bool
    load_json_path: Path
    load_response_path: Path
    steps: tuple[str, ...]


def plan_load_image(
    bundle: str | Path,
    *,
    allow_mutation: bool = False,
    repo_root: Path | None = None,
) -> LoadImagePlan:
    ctx = rc.get_release_context(bundle, repo_root=repo_root)
    cfg = ctx.config
    load_json = ctx.installed / "image-load.json"
    load_response = ctx.installed / "image-load-response.ndjson"
    steps = (
        "Re-validate all release gates (source-bound tests and review, image identity, scans, "
        "SBOM, NuGet audit, smoke, backup compatibility)",
        f"Refuse if {load_json} or {load_response} exist, or if {cfg['imageTag']} already exists on the NAS engine",
        f"Read-only Portainer check: endpoint {cfg['endpointId']} is the NAS",
        f"POST the archive {ctx.image_archive} to /api/endpoints/{cfg['endpointId']}/docker/images/load "
        "(needs --allow-mutation)",
        f"Verify the loaded {cfg['imageTag']}: image configuration digest and revision/version labels "
        "equal the audited archive",
        f"Write {load_json}",
    )
    return LoadImagePlan(
        context=ctx,
        allow_mutation=allow_mutation,
        load_json_path=load_json,
        load_response_path=load_response,
        steps=steps,
    )


def apply_load_image(
    plan: LoadImagePlan,
    *,
    session: rc.ReleaseSession | None = None,
) -> dict[str, Any]:
    if not plan.allow_mutation:
        raise rc.ReleaseRefusalError("Loading an image changes the NAS Docker engine; run this step with --allow-mutation.")
    ctx = plan.context
    cfg = ctx.config
    sess = rc.start_release_session(ctx, allow_mutation=True, script_name=__file__, base_session=session)

    build = rc.read_json(ctx.bundle / "build-metadata.json")
    rg.assert_release_source_evidence(sess, ctx, str(build["sourceRevision"]))
    gates = rg.assert_release_image_gates(ctx)
    rg.assert_restore_evidence_binding(ctx, gates.compat)
    rc.assert_files_absent([plan.load_json_path, plan.load_response_path])

    endpoint = f"/api/endpoints/{cfg['endpointId']}/docker"
    target = rc.invoke_release_api(sess, f"{endpoint}/info")
    if target.get("Name") != "NAS":
        raise rc.ReleaseError("The load target is not the NAS engine.")
    existing = rc.invoke_release_api(sess, f"{endpoint}/images/json") or []
    if any(cfg["imageTag"] in (img.get("RepoTags") or []) for img in existing):
        raise rc.ReleaseError(f"The tag already exists on the NAS engine; refusing to replace it: {cfg['imageTag']}")

    started = time.monotonic()
    rc.invoke_release_api(
        sess,
        f"{endpoint}/images/load?quiet=0",
        method="POST",
        body_file=ctx.image_archive,
        content_type="application/x-tar",
        timeout_sec=600,
        out_file=plan.load_response_path,
    )
    loaded = rc.invoke_release_api(sess, f"{endpoint}/images/{cfg['imageTag']}/json")
    labels = (loaded.get("Config") or {}).get("Labels") or {}
    if (
        loaded.get("Id") != gates.config_digest
        or labels.get("org.opencontainers.image.revision") != build.get("sourceRevision")
        or labels.get("org.opencontainers.image.version") != cfg.get("version")
    ):
        raise rc.ReleaseError("The loaded NAS image identity differs from the audited archive.")

    receipt: dict[str, Any] = {
        "Version": cfg["version"],
        "SourceRevision": build["sourceRevision"],
        "ImageConfigurationDigest": loaded["Id"],
        "ArchiveSha256": build["archiveSha256"],
        "DurationMilliseconds": round((time.monotonic() - started) * 1000, 3),
        "Target": target["Name"],
    }
    rc.write_new_json(plan.load_json_path, receipt)
    return receipt


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Load the verified release archive into the NAS Docker engine.")
    parser.add_argument("--bundle", required=True)
    parser.add_argument("--allow-mutation", action="store_true")
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true")
    parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        plan = plan_load_image(args.bundle, allow_mutation=args.allow_mutation)
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_USAGE

    if args.dry_run:
        rc.emit_plan("Load-Image", plan.steps, as_json=args.json)
        return rc.EXIT_OK

    try:
        receipt = apply_load_image(plan)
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
