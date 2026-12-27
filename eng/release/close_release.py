"""Step 11: close the release with sanitized record, checksummed bundle, and optional NAS copy.

Python equivalent of eng/release/Close-Release.ps1.
"""

from __future__ import annotations

import argparse
import json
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
import release_gates as rg  # noqa: E402


@dataclass(frozen=True)
class CloseReleasePlan:
    context: rc.ReleaseContext
    allow_nas_write: bool
    notes_path: Path
    record_in_repo: Path
    release_json: Path
    sums_path: Path
    bundle_notes: Path
    public_backup_file: Path
    nas_target: Path
    steps: tuple[str, ...]


def plan_close_release(
    bundle: str | Path,
    *,
    allow_nas_write: bool = False,
    repo_root: Path | None = None,
) -> CloseReleasePlan:
    ctx = rc.get_release_context(bundle, repo_root=repo_root)
    cfg = ctx.config
    v = ctx.version
    notes = ctx.repo / "docs" / "releases" / f"{v}.md"
    record_in_repo = ctx.repo / "docs" / "releases" / f"{v}.json"
    release_json = ctx.bundle / "release.json"
    sums = ctx.bundle / "SHA256SUMS"
    bundle_notes = ctx.bundle / "release-notes.md"
    public_backup_file = ctx.installed / "backup-summary-public.json"
    nas_target = Path(str(cfg["nasReleaseRoot"])) / ctx.bundle_name
    nas_step = (
        f"Copy the bundle to {nas_target} with SHA-256 readback of every file (resumes an interrupted copy)"
        if allow_nas_write
        else "No NAS copy (needs --allow-nas-write)"
    )
    steps = (
        f"Refuse if {release_json}, {sums}, {record_in_repo}, {bundle_notes} or {public_backup_file} already exist",
        "Re-validate all release gates and the installed evidence "
        "(activation, containers, health, HTTP checks, verification summary)",
        f"Require the committed release notes {notes}; copy them to the bundle",
        "Write the allow-listed public backup summary; reject any restricted backup locator in public JSON",
        f"Copy eng/release to {ctx.bundle / 'operations'} (an existing different copy stops the run)",
        f"Write {record_in_repo}, {release_json} and {sums} (SHA-256 of every bundle file)",
        nas_step,
        "Remove the restore-check container and network labelled for this bundle, or name what is left",
    )
    return CloseReleasePlan(
        context=ctx,
        allow_nas_write=allow_nas_write,
        notes_path=notes,
        record_in_repo=record_in_repo,
        release_json=release_json,
        sums_path=sums,
        bundle_notes=bundle_notes,
        public_backup_file=public_backup_file,
        nas_target=nas_target,
        steps=steps,
    )


def _complete_closure(
    session: rc.ReleaseSession,
    context: rc.ReleaseContext,
    *,
    emit_messages: bool = True,
) -> list[str]:
    import time

    session.step_started_monotonic = time.monotonic()
    messages = rc.remove_release_restore_resources(session, context)
    if emit_messages:
        for msg in messages:
            print(msg)
    return messages


def apply_close_release(
    plan: CloseReleasePlan,
    *,
    session: rc.ReleaseSession | None = None,
    operations_source: Path | None = None,
    emit_messages: bool = True,
) -> dict[str, Any]:
    ctx = plan.context
    cfg = ctx.config
    v = ctx.version
    sess = rc.start_release_session(ctx, script_name=__file__, base_session=session)

    # Resumable NAS copy path when closure already finished locally.
    if (
        plan.allow_nas_write
        and plan.release_json.is_file()
        and plan.sums_path.is_file()
        and plan.record_in_repo.is_file()
    ):
        files = rc.get_release_checksummed_files(ctx.bundle)
        rc.copy_release_artifacts(ctx.bundle, plan.nas_target, files)
        cleanup = _complete_closure(sess, ctx, emit_messages=emit_messages)
        return {"resumed": True, "nasFilesVerified": len(files), "cleanup": cleanup}

    rc.assert_files_absent(
        [plan.release_json, plan.sums_path, plan.record_in_repo, plan.bundle_notes, plan.public_backup_file]
    )
    build = rc.read_json(ctx.bundle / "build-metadata.json")
    rg.assert_release_source_evidence(sess, ctx, str(build["sourceRevision"]))
    gates = rg.assert_release_image_gates(ctx)
    binding = rg.assert_restore_evidence_binding(ctx, gates.compat)
    backup = binding.backup
    image_digest = gates.config_digest
    review = rc.read_json(ctx.bundle / "source-review.json")
    raw_tests = rc.read_json(ctx.bundle / "test-summary.json")
    tests = raw_tests if isinstance(raw_tests, list) else [raw_tests]

    activation = rc.read_json(ctx.installed / "activation.json")
    before_raw = rc.read_json(ctx.installed / "containers-before.json")
    after_raw = rc.read_json(ctx.installed / "containers-after.json")
    before = before_raw if isinstance(before_raw, list) else [before_raw]
    after = after_raw if isinstance(after_raw, list) else [after_raw]
    health_private = rc.read_json(ctx.installed / "health-private.json")
    health_direct = rc.read_json(ctx.installed / "health-direct.json")
    http_raw = rc.read_json(ctx.installed / "http-checks.json")
    http_checks = http_raw if isinstance(http_raw, list) else [http_raw]
    verification = rc.read_json(ctx.installed / "verification.json")
    expected_rev_after = int(cfg["expectedStackRevision"]) + 1

    if (
        activation.get("SourceRevision") != build.get("sourceRevision")
        or activation.get("ImageConfigurationDigest") != image_digest
        or activation.get("StackFileVersion") != expected_rev_after
    ):
        raise rc.ReleaseError("The activation record differs from the accepted image/source/stack revision.")
    if (
        verification.get("StackRevision") != expected_rev_after
        or not verification.get("DatabaseAndBackupUnchanged")
        or not verification.get("RuntimeHardeningPassed")
        or verification.get("BrusselsZoneChecked") is not True
    ):
        raise rc.ReleaseError("The installed verification summary is incomplete.")

    before_app = next((row for row in before if row.get("Name") == f"/{cfg['appContainer']}"), None)
    if before_app is None or before_app.get("Image") != cfg["oldImageDigest"]:
        raise rc.ReleaseError("The preserved pre-upgrade app is not the accepted previous image.")

    for health in (health_private, health_direct):
        perf = health.get("performanceDiagnostics", {})
        op_log = health.get("operationalLogging", {})
        if (
            health.get("version") != v
            or health.get("sourceRevision") != build.get("sourceRevision")
            or health.get("databaseSchemaVersion") != cfg.get("databaseSchemaVersion")
            or not health.get("database", {}).get("healthy")
            or not perf.get("healthy")
            or perf.get("droppedEvents") != 0
            or perf.get("writerFailures") != 0
            or op_log.get("failureCount") != 0
        ):
            raise rc.ReleaseError("The installed direct/private health evidence does not match the accepted release.")

    if len(http_checks) < 8 or any(row.get("Status") != 200 for row in http_checks):
        raise rc.ReleaseError("The installed HTTP checks are incomplete or failed.")

    for prior in before:
        if prior.get("Name") == f"/{cfg['appContainer']}":
            continue
        current = next((row for row in after if row.get("Name") == prior.get("Name")), None)
        if (
            current is None
            or current.get("Id") != prior.get("Id")
            or current.get("StartedAt") != prior.get("StartedAt")
        ):
            raise rc.ReleaseError(f"The installation did not preserve {prior.get('Name')} (id/start time).")

    app = next((row for row in after if row.get("Name") == f"/{cfg['appContainer']}"), None)
    if app is None or app.get("Image") != image_digest or app.get("Health") != "healthy":
        raise rc.ReleaseError("The installed app is not healthy on the exact accepted image.")

    setting_receipt = None
    if cfg.get("requiredSettingKey"):
        setting_receipt = rc.read_json(ctx.installed / "setting-verified.json")
        if (
            setting_receipt.get("key") != cfg["requiredSettingKey"]
            or setting_receipt.get("value") != cfg["requiredSettingValue"]
            or not setting_receipt.get("readOnly")
        ):
            raise rc.ReleaseError("The persisted-setting receipt is invalid.")

    try:
        rc.invoke_git(sess, ["ls-files", "--error-unmatch", "--", f"docs/releases/{v}.md"], repo_root=ctx.repo)
    except rc.ReleaseError as exc:
        raise rc.ReleaseError(
            f"The release notes docs/releases/{v}.md must exist and be committed before closure "
            "(they are never generated from inferred metrics)."
        ) from exc

    native_sha = str(backup.get("NativeSha256", ""))
    dump_bytes = int(backup.get("DatabaseDumpBytes", 0))
    if not rc.HEX64_CI_RE.fullmatch(native_sha) or dump_bytes <= 0:
        raise rc.ReleaseError("The public backup fields must be validated scalar counts and hashes.")

    dump_filename = str(backup["DatabaseDumpPath"]).replace("\\", "/").split("/")[-1]
    public_backup: dict[str, Any] = {
        "PreparedUtc": backup.get("PreparedUtc"),
        "StackId": backup.get("StackId"),
        "StackRevision": backup.get("StackRevision"),
        "PreviousImage": backup.get("PreviousImage"),
        "DatabaseDumpFileName": dump_filename,
        "DatabaseDumpBytes": dump_bytes,
        "DatabaseDumpSha256": backup.get("DatabaseDumpSha256"),
        "NativeEntries": backup.get("NativeEntries"),
        "NativeSha256": native_sha,
    }
    rc.write_new_json(plan.public_backup_file, public_backup)
    shutil.copy2(plan.notes_path, plan.bundle_notes)

    ops_src = operations_source or _RELEASE_DIR
    ops_dst = ctx.bundle / "operations"
    for src_file in sorted(p for p in ops_src.rglob("*") if p.is_file()):
        rel = src_file.relative_to(ops_src)
        if "__pycache__" in rel.parts or src_file.suffix == ".pyc":
            continue
        target = ops_dst / rel
        if target.exists():
            if rc.get_file_sha256(target) != rc.get_file_sha256(src_file):
                raise rc.ReleaseError(
                    f"An existing operations copy differs; preserve it and review before closure: {rel.as_posix()}"
                )
        else:
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(src_file, target)

    bundle_files = sorted(
        (p for p in ctx.bundle.rglob("*") if p.is_file() and p.name not in ("release.json", "SHA256SUMS")),
        key=lambda p: str(p).lower(),
    )
    assets = [
        {
            "name": p.relative_to(ctx.bundle).as_posix(),
            "bytes": p.stat().st_size,
            "sha256": rc.get_file_sha256(p),
        }
        for p in bundle_files
    ]
    schema_changed = cfg.get("databaseSchemaVersion") != cfg.get("oldSchemaVersion")
    before_db = next((row for row in before if row.get("Name") == f"/{cfg['databaseContainer']}"), {})
    before_bk = next((row for row in before if row.get("Name") == f"/{cfg['backupContainer']}"), {})
    perf_priv = health_private.get("performanceDiagnostics", {})
    op_priv = health_private.get("operationalLogging", {})
    record: dict[str, Any] = {
        "schemaVersion": 1,
        "version": v,
        "tag": f"v{v}",
        "sourceRevision": build["sourceRevision"],
        "createdUtc": build["buildTimeUtc"],
        "distribution": "docker-archive",
        "platform": "linux/amd64",
        "imageConfigurationDigest": image_digest,
        "ociIndexDigest": build.get("localImageIdentity"),
        "archive": build.get("archive"),
        "archiveBytes": build.get("bytes"),
        "archiveSha256": build.get("archiveSha256"),
        "databaseSchemaVersion": cfg["databaseSchemaVersion"],
        "status": "installed",
        "acceptance": {
            "tests": tests,
            "sourceReview": review,
            "scanSummary": gates.scan,
            "backupCompatibility": gates.compat,
            "backupRestore": rc.read_json(ctx.bundle / "backup-restore.json"),
            "persistedSetting": setting_receipt,
            "installedHealth": {"private": "passed", "direct": "passed"},
            "httpChecks": len(http_checks),
        },
        "installation": {
            "installedUtc": app.get("StartedAt"),
            "stackId": cfg["stackId"],
            "stackFileVersion": activation.get("StackFileVersion"),
            "appContainer": app.get("Id"),
            "previousAppContainer": before_app.get("Id"),
            "databaseContainer": before_db.get("Id"),
            "backupContainer": before_bk.get("Id"),
            "diagnosticDroppedEvents": perf_priv.get("droppedEvents"),
            "diagnosticWriterFailures": perf_priv.get("writerFailures"),
            "operationalLoggingFailures": op_priv.get("failureCount"),
        },
        "backup": public_backup,
        "rollback": {
            "previousVersion": cfg["oldVersion"],
            "previousImageConfigurationDigest": cfg["oldImageDigest"],
            "previousSchemaVersion": cfg["oldSchemaVersion"],
            "schemaChanged": schema_changed,
            "appOnlyRollbackSupported": not schema_changed,
            "automaticDatabaseRestorePerformed": False,
        },
        "assets": assets,
    }
    json_text = json.dumps(record, indent=2)
    json_lower = json_text.lower()
    for key in ("PrivateBackup", "BackupRoot", "DatabaseDumpPath"):
        restricted = str(backup.get(key) or "")
        if not restricted.strip():
            continue
        escaped = json.dumps(restricted)[1:-1]
        if restricted.lower() in json_lower or escaped.lower() in json_lower:
            raise rc.ReleaseError("A restricted backup locator was found in the public release JSON.")

    rc.write_new_text(plan.record_in_repo, json_text + "\n")
    rc.write_new_text(plan.release_json, json_text + "\n")

    all_for_sums = sorted(
        (p for p in ctx.bundle.rglob("*") if p.is_file() and p.name != "SHA256SUMS"),
        key=lambda p: str(p).lower(),
    )
    sums_lines = [f"{rc.get_file_sha256(p)}  {p.relative_to(ctx.bundle).as_posix()}" for p in all_for_sums]
    rc.write_new_text(plan.sums_path, "\n".join(sums_lines) + "\n")

    copied = 0
    if plan.allow_nas_write:
        rel_paths = [p.relative_to(ctx.bundle).as_posix() for p in all_for_sums] + ["SHA256SUMS"]
        rc.copy_release_artifacts(ctx.bundle, plan.nas_target, rel_paths)
        copied = len(rel_paths)

    cleanup = _complete_closure(sess, ctx, emit_messages=emit_messages)
    return {
        "Version": v,
        "SourceRevision": build["sourceRevision"],
        "ImageConfigurationDigest": image_digest,
        "TestsPassed": sum(int(row.get("passed", 0)) for row in tests),
        "TestsSkipped": sum(int(row.get("skipped", 0)) for row in tests),
        "Assets": len(assets),
        "NasFilesVerified": copied,
        "ReleaseRecord": str(plan.record_in_repo),
        "Cleanup": cleanup,
    }


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Close a verified release and optionally copy it to the NAS.")
    parser.add_argument("--bundle", required=True)
    parser.add_argument("--allow-nas-write", action="store_true")
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true")
    parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        plan = plan_close_release(args.bundle, allow_nas_write=args.allow_nas_write)
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_USAGE

    if args.dry_run:
        rc.emit_plan(f"Close-Release {plan.context.bundle_name}", plan.steps, as_json=args.json)
        return rc.EXIT_OK

    try:
        result = apply_close_release(plan, emit_messages=not args.json)
    except rc.ReleaseTimeoutError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_TIMEOUT
    except rc.ReleasePrerequisiteError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_MISSING
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_ERROR

    print(json.dumps(result))
    if not args.json and not result.get("resumed"):
        print(
            f"Commit {plan.record_in_repo} (and the installed section of the release notes) "
            "as the closure commit. Tag the build commit, not the closure commit."
        )
    return rc.EXIT_OK


if __name__ == "__main__":
    raise SystemExit(main())
