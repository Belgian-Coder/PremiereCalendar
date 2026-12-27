"""Step 7b: start the candidate image on the restored production backup and prove preservation.

Python equivalent of eng/release/Test-BackupCompatibility.ps1.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import sys
from collections.abc import Sequence
from dataclasses import dataclass
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

_RELEASE_DIR = Path(__file__).resolve().parent
if str(_RELEASE_DIR) not in sys.path:
    sys.path.insert(0, str(_RELEASE_DIR))

import release_common as rc  # noqa: E402

ISO_NS_TS_RE = re.compile(
    r"^(?P<whole>\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2})(?:\.(?P<fraction>\d{1,9}))?(?P<zone>Z|[+-]\d{2}:\d{2})$"
)


@dataclass(frozen=True)
class BackupCompatibilityPlan:
    context: rc.ReleaseContext
    restore_context: rc.ReleaseContext
    historical: bool
    installed_image_mode: bool
    keep_resources: bool
    original_restore_bundle: str | None
    continuity_proof: str | None
    installed_image_evidence_bundle: str | None
    network: str
    db_container: str
    app_container: str
    label: str
    before_path: Path
    after_path: Path
    health_file: Path
    image_file: Path
    report_path: Path
    security_file: Path
    continuity_snapshot: Path | None
    comparison_report: Path | None
    outputs: tuple[Path, ...]
    steps: tuple[str, ...]


def convert_to_fixture_instant(value: str) -> int:
    """Convert an RFC3339 timestamp with up to nanoseconds precision to integer epoch nanoseconds."""
    match = ISO_NS_TS_RE.fullmatch(value)
    if not match:
        raise rc.ReleaseError("Invalid fixture evidence timestamp.")
    zone = "+00:00" if match.group("zone") == "Z" else match.group("zone")
    whole = datetime.fromisoformat(match.group("whole") + zone)
    frac = (match.group("fraction") or "").ljust(9, "0")
    return int(whole.timestamp()) * 1_000_000_000 + int(frac)


def plan_backup_compatibility(
    bundle: str | Path,
    *,
    keep_resources: bool = False,
    original_restore_bundle: str | None = None,
    continuity_proof: str | None = None,
    installed_image_evidence_bundle: str | None = None,
    repo_root: Path | None = None,
) -> BackupCompatibilityPlan:
    ctx = rc.get_release_context(bundle, repo_root=repo_root)
    cfg = ctx.config
    historical = bool(original_restore_bundle)
    installed_image_mode = bool(installed_image_evidence_bundle)
    if historical != bool(continuity_proof):
        raise rc.ReleaseError("-OriginalRestoreBundle and -ContinuityProof must be supplied together.")
    if historical and installed_image_mode:
        raise rc.ReleaseError("Installed-image evidence cannot be combined with historical-fixture qualification.")

    restore_ctx = rc.get_release_context(original_restore_bundle, repo_root=repo_root) if historical else ctx
    if historical and (restore_ctx.bundle == ctx.bundle or restore_ctx.prefix == ctx.prefix):
        raise rc.ReleaseError("Historical compatibility requires a distinct candidate bundle and resource prefix.")

    network = f"{restore_ctx.prefix}_restore_net"
    db = f"{restore_ctx.prefix}_restore_db"
    app = f"{ctx.prefix}_compat_app"
    label = f"restore-{restore_ctx.bundle_name}"

    if installed_image_mode:
        before = ctx.bundle / "installed-image-schema-before.txt"
        after = ctx.bundle / "installed-image-schema-after.txt"
        health = ctx.bundle / "installed-image-compat-health.json"
        image_file = ctx.bundle / "installed-image-compat-image.json"
        report = ctx.bundle / "installed-image-compatibility.json"
        security = ctx.bundle / "installed-image-compat-security.txt"
        continuity_snapshot = None
        comparison_report = None
    elif historical:
        before = ctx.bundle / "existing-fixture-schema-before.txt"
        after = ctx.bundle / "existing-fixture-schema-after.txt"
        health = ctx.bundle / "existing-fixture-health.json"
        image_file = ctx.bundle / "existing-fixture-image.json"
        report = ctx.bundle / "existing-fixture-compatibility.json"
        security = ctx.bundle / "existing-fixture-security.txt"
        continuity_snapshot = ctx.bundle / "existing-fixture-continuity-state.txt"
        comparison_report = ctx.bundle / "existing-fixture-schema-comparison.json"
    else:
        before = ctx.bundle / "backup-schema-before.txt"
        after = ctx.bundle / "backup-schema-after.txt"
        health = ctx.bundle / "backup-compat-health.json"
        image_file = ctx.bundle / "backup-compat-image.json"
        report = ctx.bundle / "schema-backup-compatibility.json"
        security = ctx.bundle / "backup-compat-security.txt"
        continuity_snapshot = None
        comparison_report = None

    outputs = [before, after, health, image_file, report, security]
    if historical and continuity_snapshot and comparison_report:
        outputs.extend([continuity_snapshot, comparison_report])

    image_plan = (
        f"the installed image from {Path(installed_image_evidence_bundle).name}, "
        "after rechecking its archive and image-load receipt"
        if installed_image_evidence_bundle
        else "the release candidate from build-metadata.json"
    )
    steps = [
        f"Refuse if compatibility evidence or the container {app} exist; "
        f"require the restored database {db} on the internal network {network}",
        f"Record the sanitized state of the restored database (schema {cfg['oldSchemaVersion']} expected) "
        "with schema-state.sql",
        f"Start {image_plan} against it, hardened, background services disabled",
        f"Require readiness, version/revision, schema {cfg['databaseSchemaVersion']} "
        "and a healthy database from /health/version",
        "Record the state again; compare_schema_state.py must pass every check",
        f"Write {report} (and the other backup-compat-* files); remove the candidate container",
    ]
    if historical:
        steps.append(
            "Historical premerge qualification only: revalidate the explicit continuity proof, "
            "original hashes and post-state; never create canonical release compatibility evidence."
        )
    return BackupCompatibilityPlan(
        context=ctx,
        restore_context=restore_ctx,
        historical=historical,
        installed_image_mode=installed_image_mode,
        keep_resources=keep_resources,
        original_restore_bundle=original_restore_bundle,
        continuity_proof=continuity_proof,
        installed_image_evidence_bundle=installed_image_evidence_bundle,
        network=network,
        db_container=db,
        app_container=app,
        label=label,
        before_path=before,
        after_path=after,
        health_file=health,
        image_file=image_file,
        report_path=report,
        security_file=security,
        continuity_snapshot=continuity_snapshot,
        comparison_report=comparison_report,
        outputs=tuple(outputs),
        steps=tuple(steps),
    )


def _read_fixture_docker_fields(
    session: rc.ReleaseSession, kind: str, name: str, fields: Sequence[str]
) -> dict[str, Any]:
    template = "".join(f"{{{{println (json .{f})}}}}" for f in fields)
    rows = [line for line in rc.invoke_local_docker(session, kind, "inspect", "--format", template, name) if line.strip()]
    if len(rows) != len(fields):
        raise rc.ReleaseError("Incomplete fixture Docker inspection.")
    return {field: json.loads(row) for field, row in zip(fields, rows, strict=True)}


def apply_backup_compatibility(
    plan: BackupCompatibilityPlan,
    *,
    session: rc.ReleaseSession | None = None,
) -> dict[str, Any]:
    ctx = plan.context
    restore_ctx = plan.restore_context
    cfg = ctx.config
    sess = rc.start_release_session(ctx, script_name=__file__, base_session=session)
    rc.assert_files_absent(plan.outputs)

    fixture_descriptor: dict[str, Any] | None = None
    fixture_phase: dict[str, Any] | None = None
    fixture_terminal: dict[str, Any] | None = None
    fixture_paths: dict[str, Path] = {}
    fixture_summary: dict[str, Any] | None = None
    fixture_restore: dict[str, Any] | None = None
    fixture_anchor = 0
    descriptor_hash = ""
    postgres_identity: dict[str, Any] | None = None
    fixture_observation: dict[str, Any] | None = None

    def assert_fixture_hashes() -> None:
        assert fixture_phase is not None and fixture_descriptor is not None and plan.continuity_proof is not None
        orig_hashes = fixture_phase.get("originalHashes") or {}
        for key, path in fixture_paths.items():
            expected = str(orig_hashes.get(key) or "")
            if not rc.HEX64_CI_RE.fullmatch(expected) or rc.get_file_sha256(path).lower() != expected.lower():
                raise rc.ReleaseError(f"Original fixture evidence hash mismatch: {key}")
        if (
            rc.get_file_sha256(plan.continuity_proof).lower() != descriptor_hash.lower()
            or rc.get_file_sha256(fixture_descriptor["phaseOneStatusPath"]).lower()
            != str(fixture_descriptor["phaseOneStatusSha256"]).lower()
        ):
            raise rc.ReleaseError("The continuity descriptor or phase-one receipt changed.")

    def assert_existing_fixture(candidate_id: str = "") -> dict[str, Any]:
        assert fixture_phase is not None and postgres_identity is not None
        assert_fixture_hashes()
        d = _read_fixture_docker_fields(
            sess,
            "container",
            plan.db_container,
            [
                "Id",
                "Name",
                "Created",
                "Image",
                "Config.Image",
                "Config.Labels",
                "State.Running",
                "State.Paused",
                "State.Restarting",
                "State.Dead",
                "State.StartedAt",
                "RestartCount",
                "HostConfig.ReadonlyRootfs",
                "HostConfig.Tmpfs",
                "HostConfig.PortBindings",
                "Mounts",
                "NetworkSettings.Ports",
                "NetworkSettings.Networks",
            ],
        )
        n = _read_fixture_docker_fields(
            sess,
            "network",
            plan.network,
            ["Id", "Name", "Created", "Driver", "Internal", "Labels", "Containers"],
        )
        if (
            d["Id"] != fixture_phase["databaseId"]
            or n["Id"] != fixture_phase["networkId"]
            or d["Name"] != f"/{plan.db_container}"
            or n["Name"] != plan.network
            or d["Image"] != postgres_identity["Id"]
            or d["Config.Image"] != restore_ctx.config["postgresImage"]
            or (d["Config.Labels"] or {}).get("premierecalendar.validation") != plan.label
            or (n["Labels"] or {}).get("premierecalendar.validation") != plan.label
        ):
            raise rc.ReleaseError("Historical fixture identity/ownership changed.")
        if (
            d["State.Running"] is not True
            or d["State.Paused"] is not False
            or d["State.Restarting"] is not False
            or d["State.Dead"] is not False
        ):
            raise rc.ReleaseError("The historical fixture is not continuously running.")
        for stamp in (d["Created"], d["State.StartedAt"], n["Created"]):
            inst = convert_to_fixture_instant(str(stamp))
            if inst <= 0 or inst > fixture_anchor:
                raise rc.ReleaseError("Historical fixture was created/restarted after the completion anchor.")
        tmpfs_keys = "|".join(sorted((d["HostConfig.Tmpfs"] or {}).keys()))
        non_tmpfs_mounts = [m for m in (d["Mounts"] or []) if m.get("Type") != "tmpfs"]
        port_bindings = d["HostConfig.PortBindings"] or {}
        net_ports = [v for v in (d["NetworkSettings.Ports"] or {}).values() if v]
        if (
            d["HostConfig.ReadonlyRootfs"] is not True
            or tmpfs_keys != "/run/postgresql|/tmp|/var/lib/postgresql"
            or non_tmpfs_mounts
            or port_bindings
            or net_ports
        ):
            raise rc.ReleaseError("Historical fixture storage/port isolation changed.")
        attachments = d["NetworkSettings.Networks"] or {}
        if (
            len(attachments) != 1
            or plan.network not in attachments
            or attachments[plan.network].get("NetworkID") != n["Id"]
            or "backup-db" not in (attachments[plan.network].get("Aliases") or [])
            or n["Internal"] is not True
            or n["Driver"] != "bridge"
        ):
            raise rc.ReleaseError("Historical fixture network isolation/alias changed.")
        members = n["Containers"] or {}
        expected_members = sorted([d["Id"], *([candidate_id] if candidate_id else [])])
        if (
            sorted(members.keys()) != expected_members
            or members[d["Id"]].get("Name") != plan.db_container
            or (candidate_id and members[candidate_id].get("Name") != plan.app_container)
        ):
            raise rc.ReleaseError("Unexpected historical fixture network member.")
        state = {
            "databaseId": d["Id"],
            "networkId": n["Id"],
            "postgresImageId": d["Image"],
            "databaseCreatedUtc": d["Created"],
            "databaseStartedUtc": d["State.StartedAt"],
            "networkCreatedUtc": n["Created"],
            "restartCount": d["RestartCount"],
        }
        if fixture_observation is not None and json.dumps(state, sort_keys=True) != json.dumps(
            fixture_observation, sort_keys=True
        ):
            raise rc.ReleaseError("Historical fixture continuity changed during qualification.")
        return state

    if plan.historical:
        assert plan.continuity_proof is not None
        descriptor_hash = rc.get_file_sha256(plan.continuity_proof)
        fixture_descriptor = rc.read_json(plan.continuity_proof)
        term_path = str(fixture_descriptor.get("terminalReceiptPath", ""))
        p1_path = str(fixture_descriptor.get("phaseOneStatusPath", ""))
        if (
            fixture_descriptor.get("schema") != 1
            or fixture_descriptor.get("originalBundle") != str(restore_ctx.bundle)
            or not os.path.isabs(term_path)
            or not os.path.isabs(p1_path)
            or not rc.HEX64_CI_RE.fullmatch(str(fixture_descriptor.get("phaseOneStatusSha256", "")))
            or rc.get_file_sha256(p1_path).lower() != str(fixture_descriptor["phaseOneStatusSha256"]).lower()
        ):
            raise rc.ReleaseError("Invalid or mismatched historical continuity descriptor.")
        fixture_phase = rc.read_json(p1_path)
        if (
            fixture_phase.get("state") != "passed"
            or fixture_phase.get("scope") != "historical-existing-restored-fixture-continuity-only"
            or fixture_phase.get("productionAcceptance") is not False
            or fixture_phase.get("freshBackupEvidence") is not False
            or fixture_phase.get("sanitizedStateEqualsOriginalPostCompatibility") is not True
            or not rc.HEX64_RE.fullmatch(str(fixture_phase.get("databaseId", "")))
            or not rc.HEX64_RE.fullmatch(str(fixture_phase.get("networkId", "")))
        ):
            raise rc.ReleaseError("Phase-one historical fixture continuity did not pass.")
        if rc.get_file_sha256(term_path).lower() != str(fixture_phase["originalHashes"]["terminalReceipt"]).lower():
            raise rc.ReleaseError("Historical terminal receipt hash mismatch.")
        fixture_terminal = rc.read_json(term_path)
        if fixture_terminal.get("bundle") != str(restore_ctx.bundle) or not rc.HEX40_RE.fullmatch(
            str(fixture_terminal.get("sourceRevision", ""))
        ):
            raise rc.ReleaseError("The terminal receipt identifies another original bundle/source.")
        anchors = [
            chk
            for chk in (fixture_terminal.get("offlineBackup", {}).get("freshnessChecks") or [])
            if chk.get("checkpoint") == "isolated-restore-and-compatibility-completed"
        ]
        if len(anchors) != 1 or anchors[0].get("withinWindow") is not True:
            raise rc.ReleaseError("Missing unique historical restore/compatibility completion anchor.")
        fixture_anchor = convert_to_fixture_instant(str(anchors[0]["checkedUtc"]))
        backup_created = convert_to_fixture_instant(str(fixture_terminal["offlineBackup"]["createdUtc"]))
        descriptor_inst = convert_to_fixture_instant(str(fixture_descriptor["descriptorCreatedUtc"]))
        now_inst = convert_to_fixture_instant(datetime.now(UTC).isoformat().replace("+00:00", "Z"))
        if (
            backup_created <= 0
            or backup_created > fixture_anchor
            or fixture_anchor != convert_to_fixture_instant(str(fixture_phase["anchorUtc"]))
            or descriptor_inst < fixture_anchor
            or descriptor_inst > now_inst
        ):
            raise rc.ReleaseError("Historical anchor/descriptor timestamps are inconsistent.")
        for stage_name in ("offline-restore", "offline-backup-compatibility"):
            completed = [s for s in (fixture_terminal.get("stages") or []) if s.get("name") == stage_name]
            if len(completed) != 1 or completed[0].get("exitCode") != 0:
                raise rc.ReleaseError("Historical restore/compatibility did not complete successfully.")
        src_root = Path(str(fixture_terminal["source"]))
        fixture_paths = {
            "terminalReceipt": Path(term_path),
            "config": restore_ctx.bundle / "release-config.json",
            "publicRestoreProof": restore_ctx.bundle / "backup-restore.json",
            "privateRestoreProof": restore_ctx.private / "backup-restore.json",
            "backupSummary": restore_ctx.private / "backup-summary.json",
            "originalPostCompatibility": restore_ctx.bundle / "backup-schema-after.txt",
            "originalCompatibility": restore_ctx.bundle / "schema-backup-compatibility.json",
            "canonicalSql": src_root / "eng" / "release" / "schema-state.sql",
            "canonicalParser": src_root / "eng" / "release" / "compare_schema_state.py",
        }
        assert_fixture_hashes()
        if (
            rc.get_file_sha256(_RELEASE_DIR / "schema-state.sql").lower()
            != str(fixture_phase["originalHashes"]["canonicalSql"]).lower()
            or rc.get_file_sha256(_RELEASE_DIR / "compare_schema_state.py").lower()
            != str(fixture_phase["originalHashes"]["canonicalParser"]).lower()
        ):
            raise rc.ReleaseError("Canonical schema tools differ from the historical comparison; review is required.")
        original_comp = rc.read_json(fixture_paths["originalCompatibility"])
        fixture_summary = rc.read_json(fixture_paths["backupSummary"])
        fixture_restore = rc.read_json(fixture_paths["privateRestoreProof"])
        if (
            original_comp.get("allChecksPass") is not True
            or not rc.all_checks_true(original_comp)
            or original_comp.get("afterSchemaVersion") != restore_ctx.config.get("databaseSchemaVersion")
            or cfg.get("oldSchemaVersion") != original_comp.get("afterSchemaVersion")
            or fixture_phase.get("originalMaxver") != restore_ctx.config.get("oldSchemaVersion")
            or str(fixture_phase.get("snapshotSha256", "")).lower()
            != str(fixture_phase["originalHashes"]["originalPostCompatibility"]).lower()
        ):
            raise rc.ReleaseError("Historical post-state or candidate old-schema contract is inconsistent.")
        if (
            str(fixture_summary.get("DatabaseDumpSha256", "")).lower()
            != str(fixture_terminal["offlineBackup"]["sha256"]).lower()
            or fixture_summary.get("DatabaseDumpBytes") != fixture_terminal["offlineBackup"]["bytes"]
            or str(original_comp.get("backupSha256", "")).lower()
            != str(fixture_summary["DatabaseDumpSha256"]).lower()
            or original_comp.get("backupBytes") != fixture_summary.get("DatabaseDumpBytes")
        ):
            raise rc.ReleaseError("Historical backup/compatibility receipts identify different dumps.")

    rc.assert_local_docker_available(sess)
    rc.assert_docker_names_free(sess, containers=[plan.app_container])
    if not rc.test_local_docker(sess, "container", "inspect", plan.db_container):
        raise rc.ReleaseError(
            f"Missing the restored database container: {plan.db_container} "
            "(run initialize_restore_check.py and restore_backup.py)."
        )
    net_internal = rc.invoke_local_docker(sess, "network", "inspect", plan.network, "--format", "{{.Internal}}")
    if (net_internal[0] if net_internal else "") != "true":
        raise rc.ReleaseError("The validation network is not internal.")
    db_inspect = rc.invoke_local_docker_json(sess, "inspect", plan.db_container)[0]
    if ((db_inspect.get("Config") or {}).get("Labels") or {}).get("premierecalendar.validation") != plan.label:
        raise rc.ReleaseError("Unexpected isolated database ownership label.")

    restore_public = rc.read_json(restore_ctx.bundle / "backup-restore.json")
    if (
        restore_public.get("restoreExitCode") != 0
        or restore_public.get("inputPipeFailed")
        or restore_public.get("timedOut")
        or restore_public.get("destinationContainer") != plan.db_container
        or restore_public.get("destinationNetwork") != plan.network
    ):
        raise rc.ReleaseError("The restore proof does not describe this isolated database.")
    if (
        not restore_public.get("destinationInternalNetwork")
        or restore_public.get("destinationPersistentMounts") != 0
        or restore_public.get("destinationPublishedPorts") != 0
    ):
        raise rc.ReleaseError("The restore destination was not isolated.")

    if plan.historical:
        assert fixture_restore is not None and fixture_summary is not None
        for proof in (restore_public, fixture_restore):
            if (
                proof.get("restoreExitCode") != 0
                or proof.get("inputPipeFailed") is not False
                or proof.get("timedOut") is not False
                or proof.get("destinationContainer") != plan.db_container
                or proof.get("destinationNetwork") != plan.network
                or proof.get("destinationDatabase") != "premierecalendar"
                or proof.get("destinationInternalNetwork") is not True
                or proof.get("destinationPersistentMounts") != 0
                or proof.get("destinationPublishedPorts") != 0
                or str(proof.get("backupSha256", "")).lower() != str(fixture_summary["DatabaseDumpSha256"]).lower()
                or proof.get("backupBytes") != fixture_summary["DatabaseDumpBytes"]
            ):
                raise rc.ReleaseError("Historical restore proof/backup binding failed.")
        postgres_identity = _read_fixture_docker_fields(
            sess, "image", str(restore_ctx.config["postgresImage"]), ["Id", "Os", "Architecture"]
        )
        if (
            postgres_identity.get("Os") != "linux"
            or postgres_identity.get("Architecture") != "amd64"
            or not rc.DIGEST_RE.fullmatch(str(postgres_identity.get("Id", "")))
        ):
            raise rc.ReleaseError("Historical PostgreSQL image identity/platform is invalid.")
        fixture_observation = assert_existing_fixture()

    image_evidence: dict[str, Any] | None = None
    metadata_path = ctx.bundle / "build-metadata.json"
    if plan.installed_image_mode:
        assert plan.installed_image_evidence_bundle is not None
        img_ctx = rc.get_release_context(plan.installed_image_evidence_bundle, repo_root=ctx.repo)
        metadata_path = img_ctx.bundle / "build-metadata.json"
        image_load_path = img_ctx.installed / "image-load.json"
        metadata_hash = rc.get_file_sha256(metadata_path)
        image_load_hash = rc.get_file_sha256(image_load_path)
        installed_img = rc.read_json(image_load_path)
        source_archive = img_ctx.image_archive
        if not source_archive.is_file():
            raise rc.ReleaseError("The installed-image source archive is missing.")
        source_archive_hash = rc.get_file_sha256(source_archive)
        metadata = rc.read_json(metadata_path)
        if (
            source_archive_hash.lower() != str(installed_img.get("ArchiveSha256", "")).lower()
            or installed_img.get("Version") != cfg["oldVersion"]
            or img_ctx.config.get("version") != cfg["oldVersion"]
            or installed_img.get("SourceRevision") != metadata.get("sourceRevision")
            or metadata.get("version") != cfg["oldVersion"]
            or installed_img.get("ImageConfigurationDigest") != cfg["oldImageDigest"]
        ):
            raise rc.ReleaseError("The source bundle does not prove the configured installed image digest/version/source.")
        closure = rc.read_json(ctx.repo / "docs" / "releases" / f"{cfg['oldVersion']}.json")
        if (
            closure.get("version") != cfg["oldVersion"]
            or str(closure.get("archiveSha256", "")).lower() != source_archive_hash.lower()
            or closure.get("imageConfigurationDigest") != cfg["oldImageDigest"]
            or closure.get("ociIndexDigest") != metadata.get("localImageIdentity")
        ):
            raise rc.ReleaseError("The source bundle differs from the committed release record of the installed version.")
        image_evidence = {
            "bundle": img_ctx.bundle_name,
            "sourceRevision": installed_img["SourceRevision"],
            "imageConfigurationDigest": installed_img["ImageConfigurationDigest"],
            "archiveSha256": source_archive_hash,
            "buildMetadataSha256": metadata_hash,
            "imageLoadReceiptSha256": image_load_hash,
        }
        img_meta_archive = metadata_path.parent / str(metadata["archive"])
        if (
            metadata.get("version") != cfg["oldVersion"]
            or metadata.get("sourceRevision") != image_evidence["sourceRevision"]
            or str(metadata.get("archiveSha256", "")).lower() != source_archive_hash.lower()
            or rc.get_file_sha256(img_meta_archive).lower() != source_archive_hash.lower()
        ):
            raise rc.ReleaseError("The build metadata does not match the verified installed-image receipts.")
        tar_exe = shutil.which("tar")
        if not tar_exe:
            raise rc.ReleasePrerequisiteError("tar is required to inspect the installed-image archive.")
        tar_res = rc.run_subprocess_with_tree_kill([tar_exe, "-xOf", str(img_meta_archive), "index.json"])
        if tar_res.returncode != 0:
            raise rc.ReleaseError(
                f"Could not read index.json from installed-image archive. stderr: {tar_res.stderr.strip()}"
            )
        archive_index = json.loads(tar_res.stdout)
        manifests = archive_index.get("manifests") or []
        if len(manifests) != 1 or manifests[0].get("digest") != metadata.get("localImageIdentity"):
            raise rc.ReleaseError("The local image identity is not the image in the verified installed-image archive.")
    else:
        metadata = rc.read_json(metadata_path)

    image = rc.invoke_local_docker_json(sess, "image", "inspect", str(metadata["localImageIdentity"]))[0]
    expected_version = cfg["oldVersion"] if image_evidence else cfg["version"]
    if (
        metadata.get("version") != expected_version
        or image.get("Id") != metadata.get("localImageIdentity")
        or image.get("Os") != "linux"
        or image.get("Architecture") != "amd64"
    ):
        raise rc.ReleaseError("The candidate image differs from the build metadata.")
    img_labels = (image.get("Config") or {}).get("Labels") or {}
    if (
        img_labels.get("org.opencontainers.image.revision") != metadata.get("sourceRevision")
        or img_labels.get("org.opencontainers.image.version") != expected_version
    ):
        raise rc.ReleaseError("The candidate image labels differ from the build metadata.")

    rc.write_new_json(
        plan.image_file,
        {
            "version": expected_version,
            "sourceRevision": metadata["sourceRevision"],
            "imageId": image["Id"],
            "platform": "linux/amd64",
            "installedImageEvidence": image_evidence,
        },
    )

    def capture_schema_state(out_path: Path, max_version: int | None = None) -> None:
        mv = int(cfg["oldSchemaVersion"]) if max_version is None else max_version
        sql = (_RELEASE_DIR / "schema-state.sql").read_text(encoding="utf-8-sig")
        ro_args = ["-e", "PGOPTIONS=-c default_transaction_read_only=on"] if plan.historical else []
        schema_db = fixture_observation["databaseId"] if (plan.historical and fixture_observation) else plan.db_container
        lines = rc.invoke_local_docker_input(
            sess,
            sql + "\n",
            [
                "exec",
                "-i",
                *ro_args,
                schema_db,
                "psql",
                "-X",
                "-A",
                "-t",
                "-F",
                "|",
                "-q",
                "-v",
                "ON_ERROR_STOP=1",
                "-v",
                f"maxver={mv}",
                "-U",
                "postgres",
                "-d",
                "premierecalendar",
            ],
        )
        rc.write_new_text(out_path, "\n".join(lines) + "\n")

    if plan.historical:
        assert plan.continuity_snapshot is not None and fixture_phase is not None
        capture_schema_state(plan.continuity_snapshot, max_version=int(fixture_phase["originalMaxver"]))
        if (
            rc.get_file_sha256(plan.continuity_snapshot).lower()
            != str(fixture_phase["originalHashes"]["originalPostCompatibility"]).lower()
        ):
            raise rc.ReleaseError(
                "The current sanitized fixture state differs from the original post-compatibility snapshot."
            )
        assert_existing_fixture()

    capture_schema_state(plan.before_path)
    if plan.historical:
        assert_existing_fixture()

    connection = "Host=backup-db;Database=premierecalendar;Username=postgres;GSS Encryption Mode=Disable"
    network_target = fixture_observation["networkId"] if (plan.historical and fixture_observation) else plan.network
    pull_policy = ["--pull=never"] if plan.historical else []
    candidate_started = False
    candidate_id = ""
    try:
        out_lines = rc.invoke_local_docker(
            sess,
            "run",
            *pull_policy,
            "-d",
            "--name",
            plan.app_container,
            "--label",
            f"premierecalendar.validation=compat-{ctx.bundle_name}",
            "--network",
            network_target,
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
            "-e",
            "AppDatabase__Provider=PostgreSql",
            "-e",
            f"AppDatabase__ConnectionString={connection}",
            "-e",
            "ProviderScheduler__Enabled=false",
            "-e",
            "ProviderDeltaSync__Enabled=false",
            "-e",
            "CalendarWarmup__Enabled=false",
            "-e",
            "CalendarCache__Enabled=false",
            "-e",
            "CalendarCache__AdjacentWeekPrefetchEnabled=false",
            "-e",
            "ItemEnrichmentCache__Enabled=false",
            "-e",
            "ImdbDataset__Enabled=false",
            str(image["Id"]),
        )
        candidate_started = True
        if plan.historical:
            candidate_id = "".join(out_lines).strip()
            if not rc.HEX64_RE.fullmatch(candidate_id):
                raise rc.ReleaseError("The candidate did not return an immutable container identity.")
            assert_existing_fixture(candidate_id)

        try:
            rc.wait_local_condition(
                sess,
                lambda: rc.test_local_docker(
                    sess, "exec", plan.app_container, "wget", "-qO-", "http://127.0.0.1:8080/health/ready"
                ),
                attempts=90,
                message="The candidate app did not become ready against the restored backup.",
            )
        except Exception:
            state_lines = rc.invoke_local_docker(
                sess,
                "inspect",
                plan.app_container,
                "--format",
                "{{.State.Status}} exit={{.State.ExitCode}} oom={{.State.OOMKilled}}",
            )
            startup_name = "existing-fixture-startup-state.txt" if plan.historical else "backup-compat-startup-state.txt"
            rc.write_new_text(ctx.private / startup_name, " ".join(state_lines) + "\n")
            raise

        health_text = "\n".join(
            rc.invoke_local_docker(
                sess, "exec", plan.app_container, "wget", "-qO-", "http://127.0.0.1:8080/health/version"
            )
        )
        health = json.loads(health_text)
        new_schema = cfg["databaseSchemaVersion"]
        if health.get("version") != expected_version or health.get("sourceRevision") != metadata.get("sourceRevision"):
            raise rc.ReleaseError("The running identity differs from the build metadata.")
        db_health = health.get("database", {})
        if (
            health.get("databaseSchemaVersion") != new_schema
            or db_health.get("currentSchemaVersion") != new_schema
            or db_health.get("targetSchemaVersion") != new_schema
            or not db_health.get("healthy")
        ):
            raise rc.ReleaseError("The candidate did not reach a healthy target schema on the restored backup.")
        if not health.get("performanceDiagnostics", {}).get("healthy") or health.get(
            "operationalLogging", {}
        ).get("failureCount") != 0:
            raise rc.ReleaseError("Diagnostics or operational logging are unhealthy.")
        rc.write_new_text(plan.health_file, health_text + "\n")

        capture_schema_state(plan.after_path)
        if plan.historical:
            assert_existing_fixture(candidate_id)

        schema_report = plan.comparison_report if (plan.historical and plan.comparison_report) else plan.report_path
        rc.invoke_release_python(
            sess,
            [
                _RELEASE_DIR / "compare_schema_state.py",
                "--before",
                plan.before_path,
                "--after",
                plan.after_path,
                "--output",
                schema_report,
                "--restore-proof",
                restore_ctx.private / "backup-restore.json",
                "--backup-summary",
                restore_ctx.private / "backup-summary.json",
                "--old-schema",
                cfg["oldSchemaVersion"],
                "--new-schema",
                new_schema,
            ],
        )
        sec_text = "\n".join(
            rc.invoke_local_docker(
                sess,
                "inspect",
                plan.app_container,
                "--format",
                "{{.Image}} {{.Config.User}} {{.HostConfig.ReadonlyRootfs}} "
                "{{.HostConfig.SecurityOpt}} {{.HostConfig.CapDrop}}",
            )
        )
        rc.write_new_text(plan.security_file, sec_text + "\n")

        if plan.historical:
            assert fixture_descriptor is not None and fixture_phase is not None
            assert fixture_terminal is not None and fixture_summary is not None
            assert plan.comparison_report is not None
            final_obs = assert_existing_fixture(candidate_id)
            hist_report = {
                "schema": 1,
                "scope": "historical-existing-restored-fixture-premerge-qualification",
                "productionAcceptance": False,
                "freshBackupEvidence": False,
                "version": cfg["version"],
                "sourceRevision": metadata["sourceRevision"],
                "imageId": image["Id"],
                "candidateContainerId": candidate_id,
                "descriptorCreatedUtc": fixture_descriptor["descriptorCreatedUtc"],
                "continuityProofSha256": descriptor_hash,
                "phaseOneStatusSha256": fixture_descriptor["phaseOneStatusSha256"],
                "originalBundleName": restore_ctx.bundle_name,
                "originalSourceRevision": fixture_terminal["sourceRevision"],
                "originalHashes": fixture_phase["originalHashes"],
                "completionAnchorUtc": fixture_phase["anchorUtc"],
                "originalBackupCreatedUtc": fixture_terminal["offlineBackup"]["createdUtc"],
                "backupSha256": fixture_summary["DatabaseDumpSha256"],
                "backupBytes": fixture_summary["DatabaseDumpBytes"],
                "fixture": final_obs,
                "schemaComparisonSha256": rc.get_file_sha256(plan.comparison_report),
                "comparison": rc.read_json(plan.comparison_report),
                "continuityAssumptions": "Trusted Docker metadata/clock; monitored canonical "
                "counts/migrations/fingerprints, not proof of all row bytes.",
            }
            rc.write_new_json(plan.report_path, hist_report)
            return hist_report

        if not plan.keep_resources:
            rc.test_local_docker(sess, "rm", "-f", plan.app_container)
        return {"reportPath": str(plan.report_path), "passed": True}
    finally:
        if plan.historical and candidate_started and not plan.keep_resources and rc.HEX64_RE.fullmatch(candidate_id):
            if not rc.test_local_docker(sess, "rm", "-f", candidate_id):
                raise rc.ReleaseError(
                    "Could not remove the owned historical-qualification candidate container; "
                    "preserve the fixture and inspect that candidate ID."
                )


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Test candidate image compatibility against the restored backup.")
    parser.add_argument("--bundle", required=True)
    parser.add_argument("--keep-resources", action="store_true")
    parser.add_argument("--original-restore-bundle", default=None)
    parser.add_argument("--continuity-proof", default=None)
    parser.add_argument("--installed-image-evidence-bundle", default=None)
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true")
    parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        plan = plan_backup_compatibility(
            args.bundle,
            keep_resources=args.keep_resources,
            original_restore_bundle=args.original_restore_bundle,
            continuity_proof=args.continuity_proof,
            installed_image_evidence_bundle=args.installed_image_evidence_bundle,
        )
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_USAGE

    if args.dry_run:
        rc.emit_plan("Test-BackupCompatibility", plan.steps, as_json=args.json)
        return rc.EXIT_OK

    try:
        result = apply_backup_compatibility(plan)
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
        print("The candidate image preserved the restored backup (all compatibility checks passed).")
    return rc.EXIT_OK


if __name__ == "__main__":
    raise SystemExit(main())
