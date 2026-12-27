"""Release gates shared by load_image, deploy_release, and close_release.

Python equivalent of eng/release/ReleaseGates.ps1. Every check raises
ReleaseError on the first failed gate and never prints secrets.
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

RELEASE_KNOWN_SKIPS: tuple[str, ...] = (
    "PremiereCalendar.IntegrationTests.FileImageCacheTests.GetOrAddAsync_ReadOnlyMetadataKeepsThePlatformCommitAndBodyPairConsistent",
)


@dataclass(frozen=True)
class ImageGateResult:
    build: dict[str, Any]
    audit: dict[str, Any]
    config_digest: str
    compat: dict[str, Any]
    scan: dict[str, Any]
    smoke: dict[str, Any]


@dataclass(frozen=True)
class RestoreBindingResult:
    backup: dict[str, Any]
    restore: dict[str, Any]


def _suite_title(suite: str) -> str:
    return suite[:1].upper() + suite[1:].lower() if suite else suite


def assert_release_skipped_tests(bundle: str | Path, tests: Sequence[dict[str, Any]]) -> list[str]:
    bundle_path = Path(bundle)
    reported: list[str] = []
    for entry in tests:
        skipped_count = int(entry.get("skipped", 0))
        if skipped_count == 0:
            continue
        suite_name = str(entry["suite"])
        report = rc.read_json(bundle_path / "tests" / f"{_suite_title(suite_name)}.ctrf.json")
        names = [
            str(item.get("name", ""))
            for item in report.get("results", {}).get("tests", [])
            if item.get("status") == "skipped"
        ]
        unknown = [n for n in names if n.split("(", 1)[0] not in RELEASE_KNOWN_SKIPS]
        if len(names) != skipped_count or unknown:
            raise rc.ReleaseError(
                f"Test suite '{suite_name}' skipped tests that are not on the known list: "
                f"{', '.join(unknown)} ({skipped_count} counted, {len(names)} named)."
            )
        msg = f"Known skipped test(s) in '{suite_name}': {', '.join(names)}"
        print(msg)
        reported.append(msg)
    return reported


def assert_release_browser_results(bundle: str | Path, expected_revision: str) -> None:
    bundle_path = Path(bundle)
    source = rc.read_json(bundle_path / "browser-tests" / "Browser.source.json")
    if source.get("sourceRevision") != expected_revision or source.get("trackedClean") is not True:
        raise rc.ReleaseError("The Browser suite results were not produced from the clean release commit.")
    if source.get("filtered") is not False or source.get("noBuild") is not False:
        raise rc.ReleaseError("The Browser suite results come from a filtered or -NoBuild run.")
    summary = rc.read_json(bundle_path / "browser-tests" / "Browser.ctrf.json").get("results", {}).get("summary", {})
    if (
        int(summary.get("passed", 0)) < 1
        or int(summary.get("failed", 0)) != 0
        or int(summary.get("other", 0)) != 0
        or int(summary.get("pending", 0)) != 0
        or int(summary.get("skipped", 0)) != 0
    ):
        raise rc.ReleaseError("The Browser suite has failed, skipped, pending or no passed tests.")


def assert_release_database_verify(bundle: str | Path, schema_version: int) -> None:
    verify = rc.read_json(Path(bundle) / "smoke-database-verify.json")
    if verify.get("IsHealthy") is not True or verify.get("CurrentVersion") != schema_version:
        raise rc.ReleaseError("The exact-image database verify did not report a healthy database at the release schema.")


def assert_release_trivy_coverage(report: dict[str, Any]) -> None:
    results = report.get("Results") or []
    classes = [item.get("Class") for item in results if item is not None]
    if "os-pkgs" not in classes or "lang-pkgs" not in classes:
        raise rc.ReleaseError("The vulnerability report is empty or lacks the OS or application packages.")


def assert_release_source_evidence(
    session: rc.ReleaseSession,
    context: rc.ReleaseContext,
    expected_revision: str,
) -> None:
    rc.assert_revision(expected_revision, "ExpectedRevision")
    bundle = context.bundle
    rc.assert_clean_source_at_revision(session, expected_revision, repo_root=context.repo)

    assert_release_browser_results(bundle, expected_revision)
    fingerprints = bundle / "tested-source-fingerprints.json"
    fingerprint_hash = rc.get_file_sha256(fingerprints)
    raw_tests = rc.read_json(bundle / "test-summary.json")
    tests = raw_tests if isinstance(raw_tests, list) else [raw_tests]
    for suite in ("unit", "component", "integration"):
        if sum(1 for entry in tests if entry.get("suite") == suite) != 1:
            raise rc.ReleaseError(f"Exactly one executed '{suite}' test suite is required in test-summary.json.")
    for entry in tests:
        missing = entry.get("missingEvidence") or []
        if int(entry.get("passed", 0)) < 1 or int(entry.get("failed", 0)) != 0 or len(missing) > 0:
            raise rc.ReleaseError(
                f"Test suite '{entry.get('suite')}' failed, ran no cases or has missing evidence."
            )
        if entry.get("sourceRevision") != expected_revision or entry.get("testedSourceFingerprintsSha256") != fingerprint_hash:
            raise rc.ReleaseError(
                f"Test suite '{entry.get('suite')}' is not bound to this commit and the recorded source fingerprints."
            )
    assert_release_skipped_tests(bundle, tests)
    rc.invoke_release_python(
        session,
        [_RELEASE_DIR / "freeze_test_source.py", "--repo", context.repo, "--revision", expected_revision, "--verify", fingerprints],
    )

    receipt = rc.read_json(bundle / "test-run.json")
    resources = receipt.get("resources", {}) if isinstance(receipt, dict) else {}
    if receipt.get("sourceRevision") != expected_revision or resources.get("postgresImage") != context.config.get("postgresImage"):
        raise rc.ReleaseError("The tests ran on another commit or PostgreSQL image than this bundle requires.")

    review = rc.read_json(bundle / "source-review.json")
    if review.get("sourceRevision") != expected_revision or review.get("openP0P2") != 0:
        raise rc.ReleaseError("The source review identifies another commit or has open (or unknown) P0-P2 findings.")
    reviews = review.get("reviews") or []
    if sum(1 for item in reviews if item.get("status") == "completed") < 1:
        raise rc.ReleaseError("At least one completed adversarial source review is required.")
    for item in reviews:
        status = item.get("status")
        if status == "completed":
            if not str(item.get("reviewer") or "").strip() or not str(item.get("invocation") or "").strip():
                raise rc.ReleaseError("A completed review must record its reviewer and invocation.")
        elif status == "not-performed":
            if not str(item.get("reason") or "").strip():
                raise rc.ReleaseError("A review recorded as not-performed must state the reason.")
        else:
            raise rc.ReleaseError(f"Unsupported review status '{status}'; use completed or not-performed.")
    rc.invoke_release_python(
        session,
        [_RELEASE_DIR / "verify_reviewed_source.py", "--repo", context.repo, "--bundle", bundle, "--revision", expected_revision],
    )


def get_archive_configuration_digest(audit: dict[str, Any]) -> str:
    digest = str(audit.get("archiveConfigurationDigest") or "")
    if not rc.DIGEST_RE.fullmatch(digest):
        raise rc.ReleaseError("The archive audit has no valid image configuration digest.")
    return digest


def assert_release_image_gates(context: rc.ReleaseContext) -> ImageGateResult:
    bundle = context.bundle
    v = context.version
    cfg = context.config
    build = rc.read_json(bundle / "build-metadata.json")
    audit = rc.read_json(bundle / f"release-{v}-audit.json")
    scan = rc.read_json(bundle / f"release-{v}-scan-summary.json")
    compat = rc.read_json(bundle / "schema-backup-compatibility.json")
    compat_health = rc.read_json(bundle / "backup-compat-health.json")
    smoke = rc.read_json(bundle / "smoke-health.json")

    if build.get("version") != v or build.get("os") != "linux" or build.get("architecture") != "amd64":
        raise rc.ReleaseError("Build metadata is for another version or platform.")
    if (
        not rc.all_checks_true(audit)
        or audit.get("sourceRevision") != build.get("sourceRevision")
        or audit.get("archiveSha256") != build.get("archiveSha256")
    ):
        raise rc.ReleaseError("The archive identity audit is incomplete or failed.")
    config_digest = get_archive_configuration_digest(audit)
    if not scan.get("allChecksPass") or not rc.all_checks_true(scan):
        raise rc.ReleaseError("The vulnerability scan, SBOM or NuGet audit gate is not complete.")
    if (
        not compat.get("allChecksPass")
        or not rc.all_checks_true(compat)
        or compat.get("afterSchemaVersion") != cfg.get("databaseSchemaVersion")
    ):
        raise rc.ReleaseError("The restored-backup compatibility gate is not complete.")
    if (
        compat_health.get("sourceRevision") != build.get("sourceRevision")
        or compat_health.get("databaseSchemaVersion") != cfg.get("databaseSchemaVersion")
        or not compat_health.get("database", {}).get("healthy")
    ):
        raise rc.ReleaseError("The candidate was not healthy on the restored backup.")
    if (
        smoke.get("version") != v
        or smoke.get("sourceRevision") != build.get("sourceRevision")
        or smoke.get("databaseSchemaVersion") != cfg.get("databaseSchemaVersion")
        or not smoke.get("database", {}).get("healthy")
    ):
        raise rc.ReleaseError("The exact-image smoke identity or schema gate failed.")
    perf = smoke.get("performanceDiagnostics", {})
    op_log = smoke.get("operationalLogging", {})
    if (
        not perf.get("healthy")
        or perf.get("droppedEvents") != 0
        or perf.get("writerFailures") != 0
        or op_log.get("failureCount") != 0
    ):
        raise rc.ReleaseError("The exact-image smoke diagnostics gate failed.")

    for proof in ("smoke-security.log", "smoke-nightly-planner.log", "smoke-downgrade-command.json"):
        if not (bundle / proof).is_file():
            raise rc.ReleaseError(f"Required exact-image smoke evidence is missing: {proof}")
    sec_text = (bundle / "smoke-security.log").read_text(encoding="utf-8-sig", errors="replace")
    dg_text = (bundle / "smoke-downgrade-command.json").read_text(encoding="utf-8-sig", errors="replace")
    if not rc.SECURITY_PROOF_RE.search(sec_text) or not rc.DOWNGRADE_SUCCESS_RE.search(dg_text):
        raise rc.ReleaseError("The hardened-runtime or checkpoint-command smoke proof failed.")
    nuget_text = (bundle / "release-nuget-audit.log").read_text(encoding="utf-8-sig", errors="replace")
    if not rc.NO_VULNERABLE_PACKAGES_RE.search(nuget_text):
        raise rc.ReleaseError("The NuGet audit gate failed.")
    if rc.NU_WARNING_RE.search(nuget_text):
        raise rc.ReleaseError(
            "The NuGet audit log reports NU1900-NU1905 (vulnerability data unavailable or a vulnerable package)."
        )
    assert_release_database_verify(bundle, int(cfg["databaseSchemaVersion"]))
    if rc.get_file_sha256(context.image_archive).lower() != str(build.get("archiveSha256", "")).lower():
        raise rc.ReleaseError("The image archive SHA-256 differs from the build metadata.")

    trivy = rc.read_json(bundle / f"release-{v}-trivy.json")
    trivy_meta = trivy.get("Metadata", {})
    trivy_labels = trivy_meta.get("ImageConfig", {}).get("config", {}).get("Labels", {})
    if (
        trivy_meta.get("ImageID") != config_digest
        or trivy_labels.get("org.opencontainers.image.revision") != build.get("sourceRevision")
    ):
        raise rc.ReleaseError("The vulnerability report identifies a different image.")
    assert_release_trivy_coverage(trivy)
    ignore_unfixed = "ignore-unfixed" in str(scan.get("policy", "")).lower()
    findings = [
        vuln
        for result in (trivy.get("Results") or [])
        if isinstance(result, dict)
        for vuln in (result.get("Vulnerabilities") or [])
        if vuln is not None and (not ignore_unfixed or vuln.get("FixedVersion"))
    ]
    if findings:
        raise rc.ReleaseError("The vulnerability gate failed.")
    mis_or_sec = [
        item
        for result in (trivy.get("Results") or [])
        if isinstance(result, dict)
        for key in ("Misconfigurations", "Secrets")
        for item in (result.get(key) or [])
        if item is not None
    ]
    if mis_or_sec:
        raise rc.ReleaseError("The image secret/misconfiguration gate failed.")
    sbom = rc.read_json(bundle / f"release-{v}-sbom.cdx.json")
    if sbom.get("bomFormat") != "CycloneDX" or len(sbom.get("components") or []) < 1:
        raise rc.ReleaseError("The SBOM gate failed.")
    return ImageGateResult(
        build=build,
        audit=audit,
        config_digest=config_digest,
        compat=compat,
        scan=scan,
        smoke=smoke,
    )


def assert_restore_evidence_binding(context: rc.ReleaseContext, compat: dict[str, Any]) -> RestoreBindingResult:
    backup = rc.read_json(context.private / "backup-summary.json")
    restore = rc.read_json(context.bundle / "backup-restore.json")
    dump_sha = str(backup.get("DatabaseDumpSha256", "")).lower()
    dump_bytes = backup.get("DatabaseDumpBytes")
    if (
        restore.get("restoreExitCode") != 0
        or restore.get("inputPipeFailed") is not False
        or restore.get("timedOut") is not False
        or str(restore.get("backupSha256", "")).lower() != dump_sha
        or restore.get("backupBytes") != dump_bytes
        or str(compat.get("backupSha256", "")).lower() != dump_sha
        or compat.get("backupBytes") != dump_bytes
    ):
        raise rc.ReleaseError(
            "The fresh backup, the isolated restore and the exact-image compatibility run identify different dumps, "
            "or the restore failed."
        )
    if (
        backup.get("StackRevision") != context.config.get("expectedStackRevision")
        or backup.get("PreviousImage") != context.config.get("oldImageDigest")
        or not backup.get("BackupRoot")
    ):
        raise rc.ReleaseError("The pre-upgrade backup baseline does not match the accepted installed release.")
    return RestoreBindingResult(backup=backup, restore=restore)


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Shared release gate checks.")
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true")
    parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    payload = {"module": "release_gates", "knownSkips": list(RELEASE_KNOWN_SKIPS), "dryRun": bool(args.dry_run)}
    if args.json:
        print(json.dumps(payload, indent=2))
    else:
        print(f"Release gates module ready ({len(RELEASE_KNOWN_SKIPS)} known skip(s)).")
    return rc.EXIT_OK


if __name__ == "__main__":
    raise SystemExit(main())
