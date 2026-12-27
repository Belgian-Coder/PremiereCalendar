"""Step 5: Trivy vulnerability/misconfig/secret scan, Syft CycloneDX SBOM, and archive audit.

Python equivalent of eng/release/Invoke-Scans.ps1.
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

TRIVY_CACHE_PATH = "/root/.cache/trivy/db"
TRIVY_DB_METADATA = f"{TRIVY_CACHE_PATH}/metadata.json"


@dataclass(frozen=True)
class ScansPlan:
    context: rc.ReleaseContext
    ignore_unfixed: bool
    trivy_json: Path
    sbom_json: Path
    audit_json: Path
    summary_json: Path
    scanners_json: Path
    trivy_log: Path
    trivy_db_file: Path
    syft_log: Path
    inspect_file: Path
    names: dict[str, str]
    trivy_cache: rc.ReleaseCacheVolume
    staging: str
    steps: tuple[str, ...]


def plan_scans(
    bundle: str | Path,
    *,
    ignore_unfixed: bool = False,
    repo_root: Path | None = None,
) -> ScansPlan:
    ctx = rc.get_release_context(bundle, repo_root=repo_root)
    cfg = ctx.config
    v = ctx.version
    trivy_json = ctx.bundle / f"release-{v}-trivy.json"
    sbom_json = ctx.bundle / f"release-{v}-sbom.cdx.json"
    audit_json = ctx.bundle / f"release-{v}-audit.json"
    summary_json = ctx.bundle / f"release-{v}-scan-summary.json"
    scanners_json = ctx.bundle / f"release-{v}-scanners.json"
    trivy_log = ctx.bundle / "release-trivy.log"
    trivy_db_file = ctx.bundle / f"release-{v}-trivy-db-metadata.json"
    syft_log = ctx.bundle / "release-syft.log"
    inspect_file = ctx.private / "image-inspect.json"
    names = {
        "Trivy": f"{ctx.prefix}_trivy",
        "Syft": f"{ctx.prefix}_syft",
        "TrivyDb": f"{ctx.prefix}_trivy_db",
        "TrivyAge": f"{ctx.prefix}_trivy_db_age",
    }
    trivy_cache = rc.get_release_cache_volume("trivy")
    staging = f"/tmp/{ctx.prefix}-scan"
    ignore_note = ", --ignore-unfixed" if ignore_unfixed else ""
    steps = (
        f"Refuse if any scan evidence exists ({trivy_json}, {sbom_json}, {audit_json}, {summary_json}, "
        f"{trivy_db_file}) or the resources {names['Trivy']}, {names['Syft']}, {names['TrivyDb']}, "
        f"{names['TrivyAge']}, {staging} exist",
        "Discard the cached DB when this cache downloaded it more than 5 h ago, so the scan uses a DB as current "
        "as a fresh download",
        f"Check {ctx.bundle / 'release-nuget-audit.log'} exists (step 4) and copy the image archive to {staging} "
        "with a SHA-256 check against build-metadata.json",
        f"Create the persistent release cache volume {trivy_cache.name} ({trivy_cache.label}) if missing; "
        "it is mounted at Trivy's DB directory only (layer analysis stays disposable) and is never deleted",
        f"Run side by side on the same read-only staged archive: Trivy {cfg['trivyImage']} "
        f"(--scanners vuln,misconfig,secret{ignore_note}) and Syft {cfg['syftImage']} (CycloneDX JSON SBOM); "
        "each tool keeps its own log and exit code",
        f"Read the Trivy DB metadata (UpdatedAt/NextUpdate/DownloadedAt) from the cache into {trivy_db_file} "
        f"(embedded in {scanners_json}); summarize_scan.py fails when the DB is older than 48 h or was downloaded "
        "more than 6 h before the scan",
        "audit_image_archive.py (archive/labels/platform/source proof) and summarize_scan.py; fail on any finding",
        "Remove the temporary copy and the finished containers (the cache volume stays)",
    )
    return ScansPlan(
        context=ctx,
        ignore_unfixed=ignore_unfixed,
        trivy_json=trivy_json,
        sbom_json=sbom_json,
        audit_json=audit_json,
        summary_json=summary_json,
        scanners_json=scanners_json,
        trivy_log=trivy_log,
        trivy_db_file=trivy_db_file,
        syft_log=syft_log,
        inspect_file=inspect_file,
        names=names,
        trivy_cache=trivy_cache,
        staging=staging,
        steps=steps,
    )


def apply_scans(
    plan: ScansPlan,
    *,
    session: rc.ReleaseSession | None = None,
) -> dict[str, Any]:
    ctx = plan.context
    cfg = ctx.config
    v = ctx.version
    sess = rc.start_release_session(ctx, script_name=__file__, base_session=session)

    nuget_log = ctx.bundle / "release-nuget-audit.log"
    if not nuget_log.exists():
        raise rc.ReleaseError("Run invoke_nuget_audit.py first (release-nuget-audit.log is missing).")
    rc.assert_files_absent(
        [
            plan.trivy_json,
            plan.sbom_json,
            plan.audit_json,
            plan.summary_json,
            plan.scanners_json,
            plan.trivy_db_file,
            plan.trivy_log,
            plan.syft_log,
            plan.inspect_file,
        ]
    )
    rc.assert_local_docker_available(sess)
    rc.assert_docker_names_free(sess, containers=list(plan.names.values()))
    metadata = rc.read_json(ctx.bundle / "build-metadata.json")
    if (
        metadata.get("version") != v
        or metadata.get("os") != "linux"
        or metadata.get("architecture") != "amd64"
        or metadata.get("archive") != f"premierecalendar-{v}.tar"
    ):
        raise rc.ReleaseError("build-metadata.json does not describe this release archive.")
    if ctx.image_archive.stat().st_size != metadata.get("bytes"):
        raise rc.ReleaseError("The image archive differs from the build metadata.")

    archive_name = str(metadata["archive"])
    q_staging = rc.convert_to_shell_quoted(plan.staging)
    q_src = rc.convert_to_shell_quoted(rc.convert_to_wsl_path(ctx.image_archive))
    q_dst = rc.convert_to_shell_quoted(f"{plan.staging}/{archive_name}")
    stage_script = "\n".join(
        [
            "set -eu",
            f"if [ -e {q_staging} ]; then echo 'Refusing to reuse an existing scan staging directory.' >&2; exit 2; fi",
            f"mkdir -p {q_staging}",
            f"cp {q_src} {q_dst}",
            f"echo '{metadata['archiveSha256']}  {plan.staging}/{archive_name}' | sha256sum -c -",
        ]
    )

    rc.initialize_release_cache_volume(sess, "trivy")
    rc.invoke_local_docker(
        sess,
        "run",
        "--rm",
        "--name",
        plan.names["TrivyAge"],
        "-v",
        f"{plan.trivy_cache.name}:{TRIVY_CACHE_PATH}",
        "--entrypoint",
        "sh",
        str(cfg["trivyImage"]),
        "-c",
        f"stale=$(find {TRIVY_CACHE_PATH} -maxdepth 1 -name metadata.json -mmin +300) || stale=find-failed; "
        f'if [ -n "$stale" ]; then rm -f {TRIVY_CACHE_PATH}/trivy.db {TRIVY_CACHE_PATH}/metadata.json; fi',
    )

    stage_exit = rc.invoke_local_shell(sess, stage_script)
    if stage_exit != 0:
        if stage_exit != 2:
            rc.invoke_local_shell(sess, f"rm -rf {q_staging}")
        raise rc.ReleaseError(f"Staging the archive for the scan failed (exit {stage_exit}).")

    try:
        trivy_args = [
            "run",
            "--name",
            plan.names["Trivy"],
            "--rm",
            "-v",
            f"{plan.staging}:/in:ro",
            "-v",
            f"{ctx.bundle_wsl}:/out",
            "-v",
            f"{plan.trivy_cache.name}:{TRIVY_CACHE_PATH}",
            str(cfg["trivyImage"]),
            "image",
            "--input",
            f"/in/{archive_name}",
            "--scanners",
            "vuln,misconfig,secret",
            "--format",
            "json",
            "--output",
            f"/out/release-{v}-trivy.json",
            "--skip-version-check",
        ]
        if plan.ignore_unfixed:
            trivy_args.append("--ignore-unfixed")
        syft_args = [
            "run",
            "--name",
            plan.names["Syft"],
            "--rm",
            "-v",
            f"{plan.staging}:/in:ro",
            "-v",
            f"{ctx.bundle_wsl}:/out",
            str(cfg["syftImage"]),
            f"docker-archive:/in/{archive_name}",
            "-o",
            f"cyclonedx-json=/out/release-{v}-sbom.cdx.json",
        ]
        metadata_args = [
            "run",
            "--rm",
            "--name",
            plan.names["TrivyDb"],
            "-v",
            f"{plan.trivy_cache.name}:{TRIVY_CACHE_PATH}:ro",
            "--entrypoint",
            "cat",
            str(cfg["trivyImage"]),
            TRIVY_DB_METADATA,
        ]
        scan_script = rc.get_concurrent_scan_script(
            trivy_arguments=trivy_args,
            syft_arguments=syft_args,
            trivy_log=rc.convert_to_wsl_path(plan.trivy_log),
            syft_log=rc.convert_to_wsl_path(plan.syft_log),
            metadata_arguments=metadata_args,
            metadata_file=rc.convert_to_wsl_path(plan.trivy_db_file),
            cleanup_path=plan.staging,
        )
        scan_exit = rc.invoke_local_shell(sess, scan_script)
        if scan_exit in (11, 13) and plan.trivy_log.is_file():
            tail = "\n".join(plan.trivy_log.read_text(encoding="utf-8-sig", errors="replace").splitlines()[-30:])
            sys.stderr.write(tail + "\n")
        if scan_exit in (12, 13) and plan.syft_log.is_file():
            tail = "\n".join(plan.syft_log.read_text(encoding="utf-8-sig", errors="replace").splitlines()[-30:])
            sys.stderr.write(tail + "\n")
        if scan_exit == 11:
            raise rc.ReleaseError("The Trivy scan failed to run.")
        if scan_exit == 12:
            raise rc.ReleaseError("The Syft SBOM generation failed.")
        if scan_exit == 13:
            raise rc.ReleaseError("The Trivy scan and the Syft SBOM generation both failed.")
        if scan_exit == 14:
            raise rc.ReleaseError("The Trivy vulnerability DB metadata could not be read from the cache.")
        if scan_exit != 0:
            raise rc.ReleaseError(f"The scan step failed unexpectedly (exit {scan_exit}); resource cleanup is unconfirmed.")
        db_text = plan.trivy_db_file.read_text(encoding="utf-8-sig").strip()
        checked_at = rc.utc_now_iso()
    finally:
        rc.invoke_local_shell(sess, f"rm -rf {q_staging}")

    inspect_lines = rc.invoke_local_docker(sess, "image", "inspect", str(cfg["imageTag"]))
    rc.write_new_text(plan.inspect_file, "\n".join(inspect_lines) + "\n")
    scanner_ids = rc.invoke_local_docker(
        sess, "image", "inspect", "--format", "{{.Id}}", str(cfg["trivyImage"]), str(cfg["syftImage"])
    )
    if len(scanner_ids) != 2:
        raise rc.ReleaseError("Could not read the scanner image identities.")

    scanners_payload = {
        "trivyCacheVolume": plan.trivy_cache.name,
        "trivyDbMetadataRaw": db_text,
        "trivyDbCheckedAtUtc": checked_at,
        "trivyImage": cfg["trivyImage"],
        "trivyImageId": scanner_ids[0],
        "syftImage": cfg["syftImage"],
        "syftImageId": scanner_ids[1],
    }
    rc.write_new_json(plan.scanners_json, scanners_payload)
    rc.invoke_release_python(
        sess,
        [
            _RELEASE_DIR / "audit_image_archive.py",
            "--bundle",
            ctx.bundle,
            "--version",
            v,
            "--image-tag",
            cfg["imageTag"],
            "--image-inspect",
            plan.inspect_file,
        ],
    )
    summary_args: list[str | Path] = [_RELEASE_DIR / "summarize_scan.py", "--bundle", ctx.bundle, "--version", v]
    if plan.ignore_unfixed:
        summary_args.append("--ignore-unfixed")
    rc.invoke_release_python(sess, summary_args)
    return {
        "version": v,
        "scannersJson": str(plan.scanners_json),
        "auditJson": str(plan.audit_json),
        "summaryJson": str(plan.summary_json),
        "ignoreUnfixed": plan.ignore_unfixed,
    }


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Run Trivy scan, Syft SBOM, and archive audit.")
    parser.add_argument("--bundle", required=True)
    parser.add_argument("--ignore-unfixed", action="store_true")
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true")
    parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        plan = plan_scans(args.bundle, ignore_unfixed=args.ignore_unfixed)
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_USAGE

    if args.dry_run:
        rc.emit_plan("Invoke-Scans", plan.steps, as_json=args.json)
        return rc.EXIT_OK

    try:
        result = apply_scans(plan)
    except rc.ReleaseTimeoutError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_TIMEOUT
    except rc.ReleasePrerequisiteError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_MISSING
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_ERROR

    print(json.dumps(result, indent=2))
    return rc.EXIT_OK


if __name__ == "__main__":
    raise SystemExit(main())
