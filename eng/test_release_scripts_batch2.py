"""Comprehensive offline unittest suite for PremiereCalendar Batch 2 release scripts.

No live Docker, WSL, NAS, Portainer, PostgreSQL, or PC-MARC calls are performed.
"""

from __future__ import annotations

import hashlib
import io
import json
import os
import shutil
import subprocess
import sys
import tarfile
import tempfile
import threading
import time
import unittest
import urllib.error
from contextlib import redirect_stdout
from datetime import UTC, datetime
from pathlib import Path
from typing import Any
from unittest import mock

ENG_DIR = Path(__file__).resolve().parent
RELEASE_DIR = ENG_DIR / "release"
NAS_DOCS_DIR = RELEASE_DIR / "nas-docs"
REPO_ROOT = ENG_DIR.parent
for _p in (str(ENG_DIR), str(RELEASE_DIR), str(NAS_DOCS_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

import apply_nas_docs  # noqa: E402
import build_image  # noqa: E402
import close_release  # noqa: E402
import deploy_release  # noqa: E402
import freeze_review_inputs_cli  # noqa: E402
import harness_common as hc  # noqa: E402
import initialize_release  # noqa: E402
import initialize_restore_check  # noqa: E402
import invoke_candidate  # noqa: E402
import invoke_local_gates  # noqa: E402
import invoke_nuget_audit  # noqa: E402
import invoke_release_tests  # noqa: E402
import invoke_scans  # noqa: E402
import invoke_smoke  # noqa: E402
import load_image  # noqa: E402
import prepare_release  # noqa: E402
import release_common as rc  # noqa: E402
import release_gates as rg  # noqa: E402
import restore_backup  # noqa: E402
import test_backup_compatibility  # noqa: E402
import test_persisted_setting  # noqa: E402
import verify_release  # noqa: E402
import wsl_transport  # noqa: E402

CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
BATCH2_SCRIPTS: tuple[str, ...] = (
    "eng/release/build_image.py",
    "eng/release/close_release.py",
    "eng/release/deploy_release.py",
    "eng/release/freeze_review_inputs_cli.py",
    "eng/release/initialize_release.py",
    "eng/release/initialize_restore_check.py",
    "eng/release/invoke_candidate.py",
    "eng/release/invoke_local_gates.py",
    "eng/release/invoke_nuget_audit.py",
    "eng/release/invoke_release_tests.py",
    "eng/release/invoke_scans.py",
    "eng/release/invoke_smoke.py",
    "eng/release/load_image.py",
    "eng/release/prepare_release.py",
    "eng/release/release_common.py",
    "eng/release/release_gates.py",
    "eng/release/restore_backup.py",
    "eng/release/test_backup_compatibility.py",
    "eng/release/test_persisted_setting.py",
    "eng/release/verify_release.py",
    "eng/release/nas-docs/apply_nas_docs.py",
)

REV_A = "a" * 40
REV_B = "b" * 40
OLD_DIGEST = "sha256:" + "1" * 64
NEW_DIGEST = "sha256:" + "2" * 64
IMG_ID = "sha256:" + "3" * 64
PG_DIGEST = "sha256:" + "4" * 64
SDK_DIGEST = "sha256:" + "5" * 64
RT_DIGEST = "sha256:" + "6" * 64
TRIVY_DIGEST = "sha256:" + "7" * 64
SYFT_DIGEST = "sha256:" + "8" * 64
PG_IMAGE = f"postgres:19.0@{PG_DIGEST}"
SDK_IMAGE = f"mcr.microsoft.com/dotnet/sdk:10.0@{SDK_DIGEST}"
RT_IMAGE = f"mcr.microsoft.com/dotnet/aspnet:10.0@{RT_DIGEST}"
TRIVY_IMAGE = f"aquasec/trivy:0.76.2@{TRIVY_DIGEST}"
SYFT_IMAGE = f"anchore/syft:v1.57.2@{SYFT_DIGEST}"


def _sha256_file(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest().lower()


def _docker_frame(payload: bytes, stream_type: int = 1) -> bytes:
    return bytes([stream_type, 0, 0, 0]) + len(payload).to_bytes(4, "big") + payload


def _snapshot_tree(root: Path) -> dict[str, bytes]:
    if not root.exists():
        return {}
    snap: dict[str, bytes] = {}
    for p in sorted(root.rglob("*")):
        if p.is_file():
            snap[p.relative_to(root).as_posix()] = p.read_bytes()
    return snap


def _make_fake_repo(base: Path, *, schema: int = 41) -> Path:
    repo = base / "repo"
    (repo / ".git").mkdir(parents=True)
    (repo / "docs" / "releases").mkdir(parents=True)
    (repo / "docs" / "releases" / "1.2.41.md").write_text("# Release 1.2.41\n", encoding="utf-8", newline="\n")
    (repo / "Dockerfile").write_text(
        f"FROM {SDK_IMAGE} AS build\nFROM {RT_IMAGE} AS runtime\n",
        encoding="utf-8",
        newline="\n",
    )
    (repo / "compose.yaml").write_text(
        f"services:\n  db:\n    image: {PG_IMAGE}\n",
        encoding="utf-8",
        newline="\n",
    )
    (repo / "compose.postgres19-candidate.yaml").write_text(
        f"services:\n  db:\n    image: {PG_IMAGE}\n",
        encoding="utf-8",
        newline="\n",
    )
    (repo / "Directory.Build.props").write_text(
        f"<Project><PropertyGroup><DatabaseSchemaVersion>{schema}</DatabaseSchemaVersion></PropertyGroup></Project>\n",
        encoding="utf-8",
        newline="\n",
    )
    (repo / "global.json").write_text(
        json.dumps({"sdk": {"version": "10.0.100"}}) + "\n",
        encoding="utf-8",
        newline="\n",
    )
    (repo / "eng" / "release").mkdir(parents=True)
    (repo / "eng" / "release" / "placeholder.txt").write_text("ops\n", encoding="utf-8", newline="\n")
    return repo


def _init_bundle(
    repo: Path,
    base: Path,
    *,
    version: str = "1.2.41",
    old_version: str = "1.2.40",
    old_schema: int = 40,
    required_setting_key: str = "",
    required_setting_value: str = "",
    bundle_name: str | None = None,
    resource_prefix: str = "pcrel1241",
) -> rc.ReleaseContext:
    nas_backup = base / "nas-backups"
    private_backup_root = base / "private-backups"
    nas_release = base / "nas-releases"
    compose_root = base / "compose"
    opts = initialize_release.InitializeReleaseOptions(
        version=version,
        bundle_name=bundle_name,
        bundle_root=base / "artifacts" / "release",
        resource_prefix=resource_prefix,
        subnet_octet=50,
        expected_old_version=old_version,
        expected_old_digest=OLD_DIGEST,
        expected_old_source_revision=REV_A,
        expected_stack_revision=41,
        expected_old_schema_version=old_schema,
        nas_backup_share=str(nas_backup),
        private_backup_root=str(private_backup_root),
        nas_release_root=str(nas_release),
        compose_root=str(compose_root),
        required_setting_key=required_setting_key,
        required_setting_value=required_setting_value,
        trivy_image=TRIVY_IMAGE,
        syft_image=SYFT_IMAGE,
    )
    plan = initialize_release.plan_initialize_release(opts, repo_root=repo)
    initialize_release.apply_initialize_release(plan)
    return rc.get_release_context(plan.bundle_path, repo_root=repo)


def _populate_full_gate_evidence(
    ctx: rc.ReleaseContext,
    base: Path,
    *,
    revision: str = REV_B,
    include_installed: bool = True,
) -> dict[str, Any]:
    v = ctx.version
    cfg = ctx.config
    ctx.bundle.mkdir(parents=True, exist_ok=True)
    ctx.private.mkdir(parents=True, exist_ok=True)
    ctx.installed.mkdir(parents=True, exist_ok=True)
    (ctx.bundle / "tests").mkdir(exist_ok=True)
    (ctx.bundle / "browser-tests").mkdir(exist_ok=True)

    # Archives
    ctx.source_archive.write_bytes(b"fake-source-tar")
    ctx.image_archive.write_bytes(b"fake-image-tar")
    img_sha = _sha256_file(ctx.image_archive)
    src_sha = _sha256_file(ctx.source_archive)

    fp_path = ctx.bundle / "tested-source-fingerprints.json"
    fp_path.write_text('{"a.cs": "' + "9" * 64 + '"}\n', encoding="utf-8", newline="\n")
    fp_sha = _sha256_file(fp_path)

    build_meta = {
        "version": v,
        "sourceRevision": revision,
        "buildId": f"local-release-{v}.{revision[:12]}",
        "buildTimeUtc": "2026-12-27T12:00:00Z",
        "archive": ctx.image_archive.name,
        "bytes": ctx.image_archive.stat().st_size,
        "archiveSha256": img_sha,
        "localImageIdentity": IMG_ID,
        "os": "linux",
        "architecture": "amd64",
        "labels": {"org.opencontainers.image.revision": revision, "org.opencontainers.image.version": v},
        "testedSourceFingerprintsSha256": fp_sha,
        "sourceArchiveSha256": src_sha,
    }
    rc.write_new_json(ctx.bundle / "build-metadata.json", build_meta)
    rc.write_new_json(
        ctx.bundle / f"release-{v}-audit.json",
        {
            "sourceRevision": revision,
            "archiveSha256": img_sha,
            "archiveConfigurationDigest": NEW_DIGEST,
            "checks": {"archiveHashMatchesMetadata": True, "sourceRevisionMatches": True},
        },
    )
    rc.write_new_json(
        ctx.bundle / f"release-{v}-scan-summary.json",
        {
            "sourceRevision": revision,
            "archiveSha256": img_sha,
            "policy": "any vulnerability fails",
            "allChecksPass": True,
            "checks": {"trivyZeroVulnerabilities": True, "nugetNoVulnerablePackages": True},
        },
    )
    rc.write_new_json(
        ctx.bundle / f"release-{v}-trivy.json",
        {
            "Metadata": {
                "ImageID": NEW_DIGEST,
                "ImageConfig": {"config": {"Labels": {"org.opencontainers.image.revision": revision}}},
            },
            "Results": [
                {"Class": "os-pkgs", "Vulnerabilities": []},
                {"Class": "lang-pkgs", "Vulnerabilities": []},
            ],
        },
    )
    rc.write_new_json(
        ctx.bundle / f"release-{v}-sbom.cdx.json",
        {"bomFormat": "CycloneDX", "specVersion": "1.6", "components": [{"name": "pkg-a"}]},
    )
    rc.write_new_text(
        ctx.bundle / "release-nuget-audit.log",
        "Project 'PremiereCalendar' has no vulnerable packages given the current sources.\n",
    )

    dump_path = base / "nas-backups" / "pre-upgrade-1.2.41" / "daily" / "db.dump"
    dump_path.parent.mkdir(parents=True, exist_ok=True)
    dump_path.write_bytes(b"PGDMP-fake-backup-data")
    dump_sha = _sha256_file(dump_path)
    dump_bytes = dump_path.stat().st_size
    private_backup_dir = str(base / "private-backups" / "20261227T120000Z-before-1.2.41")
    backup_root = "/backups/pre-upgrade-1.2.41-20261227T120000Z"
    prepared_utc = datetime.now(UTC).isoformat().replace("+00:00", "Z")
    backup_summary = {
        "Version": v,
        "PreparedUtc": prepared_utc,
        "PrivateBackup": private_backup_dir,
        "NativeEntries": 3,
        "NativeSha256": "c" * 64,
        "StackId": cfg["stackId"],
        "StackRevision": cfg["expectedStackRevision"],
        "PreviousImage": cfg["oldImageDigest"],
        "BackupRoot": backup_root,
        "DatabaseDumpPath": str(dump_path),
        "DatabaseDumpBytes": dump_bytes,
        "DatabaseDumpSha256": dump_sha,
    }
    rc.write_new_json(ctx.private / "backup-summary.json", backup_summary)

    restore_proof = {
        "version": v,
        "backupSha256": dump_sha.upper(),
        "backupBytes": dump_bytes,
        "destinationContainer": f"{ctx.prefix}_restore_db",
        "destinationDatabase": "premierecalendar",
        "destinationNetwork": f"{ctx.prefix}_restore_net",
        "destinationInternalNetwork": True,
        "destinationPersistentMounts": 0,
        "destinationPublishedPorts": 0,
        "restoreExitCode": 0,
        "elapsedMilliseconds": 100,
        "inputPipeFailed": False,
        "timedOut": False,
        "stdoutBytes": 0,
        "stderrLineCount": 0,
        "dataPolicy": "Raw dump streamed read-only; no database payload, configuration or restore output persisted.",
    }
    rc.write_new_json(ctx.bundle / "backup-restore.json", restore_proof)
    rc.write_new_json(ctx.private / "backup-restore.json", {**restore_proof, "backupPath": str(dump_path)})

    mig_history = {str(i): {"name": f"m{i}", "checksum": f"{i:064x}"} for i in range(1, cfg["oldSchemaVersion"] + 1)}
    rc.write_new_json(
        ctx.bundle / "schema-backup-compatibility.json",
        {
            "allChecksPass": True,
            "checks": {"backupAtExpectedOldSchema": True, "postStartupAtNewSchema": True},
            "afterSchemaVersion": cfg["databaseSchemaVersion"],
            "backupSha256": dump_sha,
            "backupBytes": dump_bytes,
            "migrationHistory": mig_history,
        },
    )
    rc.write_new_json(
        ctx.bundle / "backup-compat-health.json",
        {
            "sourceRevision": revision,
            "databaseSchemaVersion": cfg["databaseSchemaVersion"],
            "database": {"healthy": True},
        },
    )
    health_ok = {
        "version": v,
        "sourceRevision": revision,
        "databaseSchemaVersion": cfg["databaseSchemaVersion"],
        "database": {"healthy": True},
        "performanceDiagnostics": {"healthy": True, "droppedEvents": 0, "writerFailures": 0},
        "operationalLogging": {"failureCount": 0},
    }
    rc.write_new_json(ctx.bundle / "smoke-health.json", health_ok)
    rc.write_new_text(
        ctx.bundle / "smoke-security.log",
        f"{IMG_ID} 1654:999 true [no-new-privileges:true] [ALL]\n",
    )
    rc.write_new_text(ctx.bundle / "smoke-nightly-planner.log", "Nightly calendar plan started\n")
    rc.write_new_json(ctx.bundle / "smoke-downgrade-command.json", {"Success": True})
    rc.write_new_json(
        ctx.bundle / "smoke-database-verify.json",
        {"IsHealthy": True, "CurrentVersion": cfg["databaseSchemaVersion"]},
    )

    rc.write_new_json(
        ctx.bundle / "browser-tests" / "Browser.source.json",
        {"sourceRevision": revision, "trackedClean": True, "filtered": False, "noBuild": False},
    )
    rc.write_new_json(
        ctx.bundle / "browser-tests" / "Browser.ctrf.json",
        {"results": {"summary": {"passed": 5, "failed": 0, "other": 0, "pending": 0, "skipped": 0}}},
    )
    tests = [
        {
            "suite": s,
            "passed": 10,
            "failed": 0,
            "skipped": 0,
            "sourceRevision": revision,
            "testedSourceFingerprintsSha256": fp_sha,
            "missingEvidence": [],
        }
        for s in ("unit", "component", "integration")
    ]
    rc.write_new_json(ctx.bundle / "test-summary.json", tests)
    rc.write_new_json(
        ctx.bundle / "test-run.json",
        {"sourceRevision": revision, "resources": {"postgresImage": cfg["postgresImage"]}},
    )
    rc.write_new_json(
        ctx.bundle / "source-review.json",
        {
            "sourceRevision": revision,
            "openP0P2": 0,
            "reviews": [{"reviewer": "neon", "status": "completed", "invocation": "inv-1"}],
        },
    )

    if include_installed:
        before = [
            {
                "Name": f"/{cfg['appContainer']}",
                "Id": "app-old-id",
                "Image": OLD_DIGEST,
                "StartedAt": "2026-12-20T00:00:00Z",
                "Health": "healthy",
                "Status": "running",
            },
            {
                "Name": f"/{cfg['databaseContainer']}",
                "Id": "db-id",
                "Image": PG_IMAGE,
                "StartedAt": "2026-12-01T00:00:00Z",
                "Health": "healthy",
                "Status": "running",
            },
            {
                "Name": f"/{cfg['backupContainer']}",
                "Id": "bk-id",
                "Image": "backup:latest",
                "StartedAt": "2026-12-01T00:00:00Z",
                "Health": "healthy",
                "Status": "running",
            },
        ]
        after = [
            {
                "Name": f"/{cfg['appContainer']}",
                "Id": "app-new-id",
                "Image": NEW_DIGEST,
                "StartedAt": "2026-12-27T13:00:00Z",
                "Health": "healthy",
            },
            {
                "Name": f"/{cfg['databaseContainer']}",
                "Id": "db-id",
                "Image": PG_IMAGE,
                "StartedAt": "2026-12-01T00:00:00Z",
                "Health": "healthy",
            },
            {
                "Name": f"/{cfg['backupContainer']}",
                "Id": "bk-id",
                "Image": "backup:latest",
                "StartedAt": "2026-12-01T00:00:00Z",
                "Health": "healthy",
            },
        ]
        rc.write_new_json(ctx.installed / "containers-before.json", before)
        rc.write_new_json(ctx.installed / "containers-after.json", after)
        rc.write_new_json(
            ctx.installed / "image-load.json",
            {"Version": v, "SourceRevision": revision, "ImageConfigurationDigest": NEW_DIGEST},
        )
        rc.write_new_json(
            ctx.installed / "activation.json",
            {
                "attemptTag": "tag-1",
                "StackId": cfg["stackId"],
                "StackFileVersion": cfg["expectedStackRevision"] + 1,
                "SourceRevision": revision,
                "ImageConfigurationDigest": NEW_DIGEST,
                "PreviousImageConfigurationDigest": OLD_DIGEST,
            },
        )
        rc.write_new_json(ctx.installed / "health-direct.json", health_ok)
        rc.write_new_json(ctx.installed / "health-private.json", health_ok)
        http_checks = [
            {"Base": base_url, "Path": path, "Status": 200}
            for base_url in (cfg["directUrl"], cfg["privateUrl"])
            for path in ("/health/version", "/health/ready", "/", "/_framework/blazor.web.js")
        ]
        rc.write_new_json(ctx.installed / "http-checks.json", http_checks)
        rc.write_new_json(
            ctx.installed / "verification.json",
            {
                "Version": v,
                "Schema": cfg["databaseSchemaVersion"],
                "StackRevision": cfg["expectedStackRevision"] + 1,
                "HttpChecks": 8,
                "DatabaseAndBackupUnchanged": True,
                "RuntimeHardeningPassed": True,
                "BrusselsZoneChecked": True,
            },
        )

    return {"backupSummary": backup_summary, "migHistory": mig_history, "healthOk": health_ok, "buildMeta": build_meta}


def _clean_git_runner(expected_head: str):
    def runner(_repo: Path, args: list[str]) -> rc.SubprocessResult:
        if args == ["rev-parse", "HEAD"]:
            return rc.SubprocessResult(0, f"{expected_head}\n", "")
        if args == ["status", "--porcelain", "--untracked-files=no"]:
            return rc.SubprocessResult(0, "", "")
        if args[:3] == ["ls-files", "--others", "--exclude-standard"]:
            return rc.SubprocessResult(0, "", "")
        if args[:3] == ["ls-files", "--error-unmatch", "--"]:
            return rc.SubprocessResult(0, args[3] + "\n", "")
        return rc.SubprocessResult(1, "", f"unexpected git args: {args}")

    return runner


class Batch2HygieneAndCliTests(unittest.TestCase):
    def test_all_scripts_utf8_no_bom_and_lf_and_no_collisions(self) -> None:
        self.assertEqual(len(BATCH2_SCRIPTS), 21)
        all_paths = [*BATCH2_SCRIPTS, "eng/test_release_scripts_batch2.py"]
        for rel in all_paths:
            path = REPO_ROOT / rel
            self.assertTrue(path.is_file(), f"Missing {rel}")
            raw = path.read_bytes()
            self.assertFalse(raw.startswith(b"\xef\xbb\xbf"), f"BOM found in {rel}")
            self.assertNotIn(b"\r", raw, f"CR found in {rel}")
            raw.decode("utf-8")
        # Confirm pre-existing freeze_review_inputs.py is still present and distinct
        self.assertTrue((RELEASE_DIR / "freeze_review_inputs.py").is_file())
        self.assertTrue((RELEASE_DIR / "freeze_review_inputs_cli.py").is_file())

    def test_cli_help_from_different_cwd(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            for rel in BATCH2_SCRIPTS:
                script = REPO_ROOT / rel
                kwargs: dict[str, Any] = {
                    "cwd": tmpdir,
                    "capture_output": True,
                    "text": True,
                    "encoding": "utf-8",
                    "shell": False,
                    "timeout": 30,
                }
                if CREATE_NO_WINDOW:
                    kwargs["creationflags"] = CREATE_NO_WINDOW
                proc = subprocess.run([sys.executable, "-B", str(script), "--help"], **kwargs)
                self.assertEqual(proc.returncode, 0, f"--help failed for {rel}: {proc.stderr}")
                self.assertIn("usage:", proc.stdout.lower(), f"Missing usage text for {rel}")


class EncodingAndSubprocessTests(unittest.TestCase):
    def test_utf16le_bom_and_nul_handling(self) -> None:
        raw = "\ufeffUbuntu-24.04\r\nPC-MARC-Dev\r\n".encode("utf-16-le")
        decoded = rc.decode_text_output(raw, unicode_output=True)
        self.assertEqual(decoded, "Ubuntu-24.04\r\nPC-MARC-Dev\r\n")
        self.assertNotIn("\x00", decoded)
        self.assertNotIn("\ufeff", decoded)
        self.assertEqual(rc.normalize_wsl_lines(decoded), ["Ubuntu-24.04", "PC-MARC-Dev"])

        # Auto-detection without unicode_output=True when BOM + NUL are present
        self.assertEqual(rc.decode_text_output(b"\xff\xfe" + "hello\n".encode("utf-16-le")), "hello\n")

        # Verify Batch 1 wsl_transport.assert_wsl_running strips UTF-16-LE BOM + NUL
        def fake_wsl_client(start_info: wsl_transport.WslStartInfo, **_kw: Any) -> wsl_transport.WslClientResult:
            self.assertEqual(list(start_info.arguments), ["--list", "--running", "--quiet"])
            self.assertTrue(start_info.unicode_output)
            return wsl_transport.WslClientResult(
                exit_code=0,
                output="\ufeff\x00U\x00b\x00u\x00n\x00t\x00u\x00-\x002\x004\x00.\x000\x004\x00\n",
                stderr="",
                timed_out=False,
                input_failed=False,
                output_drained=True,
                client_pid=123,
                client_exited=True,
            )

        wsl_transport.assert_wsl_running("Ubuntu-24.04", client_runner=fake_wsl_client, wsl_exe="wsl.exe")

    def test_fullmatch_rejects_trailing_newline(self) -> None:
        with self.assertRaises(rc.ReleaseError):
            rc.assert_version("1.2.3\n", "Version")
        with self.assertRaises(rc.ReleaseError):
            rc.assert_revision(REV_A + "\n")
        self.assertFalse(rc.DIGEST_RE.fullmatch(OLD_DIGEST + "\n"))
        self.assertFalse(rc.WSL_DISTRO_RE.fullmatch("Ubuntu-24.04\n"))
        self.assertFalse(deploy_release.ATTEMPT_TAG_RE.fullmatch("abcdef123\n"))
        self.assertFalse(initialize_release.BUNDLE_NAME_RE.fullmatch("1.2.41\n"))
        self.assertFalse(initialize_release.RESOURCE_PREFIX_RE.fullmatch("pcrel1241\n"))

    def test_nonzero_exit_preserves_stderr(self) -> None:
        sess = rc.ReleaseSession(
            git_runner=lambda _r, _a: rc.SubprocessResult(128, "", "fatal: corrupt object 123"),
            python_runner=lambda _a: rc.SubprocessResult(1, "", "AssertionError: boom in helper"),
        )
        with self.assertRaises(rc.ReleaseError) as git_err:
            rc.invoke_git(sess, ["rev-parse", "HEAD"])
        self.assertIn("fatal: corrupt object 123", str(git_err.exception))

        with self.assertRaises(rc.ReleaseError) as py_err:
            rc.invoke_release_python(sess, ["script.py"])
        self.assertIn("AssertionError: boom in helper", str(py_err.exception))

    def test_real_grandchild_process_tree_kill_on_timeout(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            pid_file = Path(tmpdir) / "grandchild.pid"
            grandchild_code = "import time; time.sleep(60)"
            parent_code = (
                "import pathlib, subprocess, sys, time; "
                f"p = subprocess.Popen([sys.executable, '-B', '-c', {grandchild_code!r}]); "
                f"pathlib.Path({str(pid_file)!r}).write_text(str(p.pid), encoding='utf-8'); "
                "time.sleep(60)"
            )
            res = rc.run_subprocess_with_tree_kill(
                [sys.executable, "-B", "-c", parent_code],
                timeout_seconds=1.2,
            )
            self.assertTrue(res.timed_out)
            self.assertTrue(res.tree_killed)
            self.assertEqual(res.returncode, rc.EXIT_TIMEOUT)
            self.assertTrue(pid_file.is_file(), "Grandchild PID file was not written before timeout.")
            gc_pid = int(pid_file.read_text(encoding="utf-8").strip())

            # Wait briefly for OS teardown and confirm grandchild is gone
            alive = True
            for _ in range(25):
                if os.name == "nt":
                    chk = subprocess.run(
                        ["tasklist", "/FI", f"PID eq {gc_pid}", "/NH"],
                        capture_output=True,
                        text=True,
                        creationflags=CREATE_NO_WINDOW,
                    )
                    if str(gc_pid) not in chk.stdout:
                        alive = False
                        break
                else:
                    try:
                        os.kill(gc_pid, 0)
                    except ProcessLookupError:
                        alive = False
                        break
                time.sleep(0.1)
            self.assertFalse(alive, f"Grandchild process {gc_pid} survived tree kill!")


class DryRunAndSecurityTests(unittest.TestCase):
    def test_dry_run_writes_nothing_across_mutators(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            ctx = _init_bundle(repo, base, required_setting_key="Sources.Trakt.Enabled", required_setting_value="false")
            _populate_full_gate_evidence(ctx, base)

            # Create a second bundle aligned to the real repo's compose.yaml/Dockerfile so
            # invoke_release_tests.py --dry-run runs end-to-end as a subprocess.
            real_init = initialize_release.plan_initialize_release(
                initialize_release.InitializeReleaseOptions(
                    version="1.2.41",
                    bundle_name="1.2.41-dry-real",
                    bundle_root=base / "real-artifacts" / "release",
                    resource_prefix="pcdry1241",
                    expected_old_version="1.2.40",
                    expected_old_digest=OLD_DIGEST,
                    expected_stack_revision=41,
                ),
                repo_root=REPO_ROOT,
            )
            initialize_release.apply_initialize_release(real_init)

            artifacts_dir = REPO_ROOT / "artifacts"
            artifacts_existed = artifacts_dir.exists()
            artifacts_before = _snapshot_tree(artifacts_dir)
            before = _snapshot_tree(base)
            scripts_and_args: list[tuple[str, list[str]]] = [
                (
                    "initialize_release.py",
                    [
                        "--version", "1.2.42",
                        "--bundle-root", str(base / "new-bundles"),
                        "--expected-old-version", "1.2.41",
                        "--expected-old-digest", NEW_DIGEST,
                        "--expected-stack-revision", "42",
                        "--dry-run", "--json",
                    ],
                ),
                ("freeze_review_inputs_cli.py", ["--bundle", str(ctx.bundle), "--base-commit", REV_A, "--expected-revision", REV_B, "--dry-run"]),
                ("prepare_release.py", ["--bundle", str(ctx.bundle), "--dry-run"]),
                ("initialize_restore_check.py", ["--bundle", str(ctx.bundle), "--dry-run"]),
                ("restore_backup.py", ["--bundle", str(ctx.bundle), "--dry-run"]),
                ("build_image.py", ["--bundle", str(ctx.bundle), "--expected-revision", REV_B, "--dry-run"]),
                ("invoke_nuget_audit.py", ["--bundle", str(ctx.bundle), "--dry-run"]),
                ("invoke_scans.py", ["--bundle", str(ctx.bundle), "--dry-run"]),
                ("invoke_smoke.py", ["--bundle", str(ctx.bundle), "--dry-run"]),
                ("test_backup_compatibility.py", ["--bundle", str(ctx.bundle), "--dry-run"]),
                ("test_persisted_setting.py", ["--bundle", str(ctx.bundle), "--dry-run"]),
                ("load_image.py", ["--bundle", str(ctx.bundle), "--dry-run"]),
                ("deploy_release.py", ["--bundle", str(ctx.bundle), "--dry-run"]),
                ("verify_release.py", ["--bundle", str(ctx.bundle), "--dry-run"]),
                ("close_release.py", ["--bundle", str(ctx.bundle), "--dry-run"]),
                ("invoke_local_gates.py", ["--bundle", str(ctx.bundle), "--expected-revision", REV_B, "--dry-run", "--json"]),
                ("invoke_release_tests.py", ["--bundle", str(real_init.bundle_path), "--expected-revision", REV_B, "--dry-run"]),
                (
                    "invoke_candidate.py",
                    [
                        "--target", "linux-amd64",
                        "--mode", "package",
                        "--revision", REV_B,
                        "--output", str(artifacts_dir / "dry-run-candidate"),
                        "--version", "1.2.41",
                        "--expected-old-version", "1.2.40",
                        "--expected-old-digest", OLD_DIGEST,
                        "--expected-stack-revision", "41",
                        "--dry-run",
                    ],
                ),
            ]
            for script_name, args in scripts_and_args:
                proc = subprocess.run(
                    [sys.executable, "-B", str(RELEASE_DIR / script_name), *args],
                    capture_output=True,
                    text=True,
                    encoding="utf-8",
                    creationflags=CREATE_NO_WINDOW,
                )
                self.assertEqual(proc.returncode, 0, f"{script_name} --dry-run failed: {proc.stderr}")
                self.assertEqual(_snapshot_tree(base), before, f"{script_name} --dry-run modified files!")
                self.assertEqual(artifacts_dir.exists(), artifacts_existed, f"{script_name} --dry-run changed artifacts dir!")
                self.assertEqual(_snapshot_tree(artifacts_dir), artifacts_before, f"{script_name} --dry-run modified repo artifacts!")

            # Verify apply_nas_docs --dry-run also writes zero files
            stage_root = base / "nas-stage"
            manifest_dir = stage_root / "candidate"
            manifest_dir.mkdir(parents=True)
            manifest = manifest_dir / "manifest.json"
            manifest.write_text(
                json.dumps({"version": "1.2.41", "phase": "candidate", "readyToApply": False, "documents": []}) + "\n",
                encoding="utf-8",
            )
            before = _snapshot_tree(base)
            proc = subprocess.run(
                [sys.executable, "-B", str(NAS_DOCS_DIR / "apply_nas_docs.py"), "--manifest-path", str(manifest), "--dry-run"],
                capture_output=True,
                text=True,
                encoding="utf-8",
                creationflags=CREATE_NO_WINDOW,
            )
            self.assertEqual(proc.returncode, 0, proc.stderr)
            self.assertEqual(_snapshot_tree(base), before)

    def test_secret_setting_key_and_api_mutation_refused(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            for secret_key in ("Trakt.ClientId", "Api.Token", "Db.Password", "Auth.Secret", "CustomKey"):
                opts = initialize_release.InitializeReleaseOptions(
                    version="1.2.41",
                    bundle_root=base / "artifacts" / "release",
                    expected_old_version="1.2.40",
                    expected_old_digest=OLD_DIGEST,
                    expected_stack_revision=41,
                    required_setting_key=secret_key,
                    required_setting_value="val",
                )
                with self.assertRaises(rc.ReleaseError):
                    initialize_release.plan_initialize_release(opts, repo_root=repo)

            sess = rc.ReleaseSession(allow_mutation=False, api_runner=lambda **_kw: {"ok": True})
            with self.assertRaises(rc.ReleaseRefusalError):
                rc.invoke_release_api(sess, "/api/stacks/20", method="PUT", body={"a": 1})
            # GET succeeds without allow_mutation
            self.assertEqual(rc.invoke_release_api(sess, "/api/stacks/20", method="GET"), {"ok": True})


class ReleaseScriptBehaviorTests(unittest.TestCase):
    def test_freeze_review_inputs_cli_invokes_exact_helper(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            ctx = _init_bundle(repo, base)
            captured: list[list[str]] = []
            sess = rc.ReleaseSession(
                repo_root=repo,
                git_runner=_clean_git_runner(REV_B),
                python_runner=lambda argv: (captured.append(argv), rc.SubprocessResult(0, '{"files": 1}\n', ""))[1],
            )
            plan = freeze_review_inputs_cli.plan_freeze_review_inputs(ctx.bundle, REV_A, REV_B, repo_root=repo)
            out = freeze_review_inputs_cli.apply_freeze_review_inputs(plan, session=sess)
            self.assertEqual(out["output"], '{"files": 1}')
            self.assertEqual(
                captured,
                [[
                    str(RELEASE_DIR / "freeze_review_inputs.py"),
                    "--repo", str(repo.resolve()),
                    "--bundle", str(ctx.bundle),
                    "--base", REV_A,
                    "--revision", REV_B,
                ]],
            )

    def test_initialize_restore_check_exact_commands_and_subnet_retry(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            ctx = _init_bundle(repo, base)
            docker_calls: list[list[str]] = []
            overlap_once = {"done": False}

            def fake_wsl(start_info: wsl_transport.WslStartInfo, stdout_writer: Any = None, **_kw: Any) -> wsl_transport.WslClientResult:
                args = list(start_info.arguments)
                self.assertEqual(args[:3], ["-d", "Ubuntu-24.04", "--exec"])
                docker_idx = args.index("docker")
                self.assertEqual(args[docker_idx : docker_idx + 3], ["docker", "--host", "unix:///var/run/docker.sock"])
                d_args = args[docker_idx + 3 :]
                docker_calls.append(d_args)
                if d_args[:2] == ["container", "inspect"] or d_args[:2] == ["network", "inspect"]:
                    return wsl_transport.WslClientResult(1, "", "", False, False, True, 1, True)
                if d_args[:2] == ["network", "create"] and not overlap_once["done"]:
                    overlap_once["done"] = True
                    return wsl_transport.WslClientResult(1, "", "Pool overlaps with other one on this address space", False, False, True, 1, True)
                return wsl_transport.WslClientResult(0, "ok\n", "", False, False, True, 1, True)

            sess = rc.ReleaseSession(
                repo_root=repo,
                wsl_client_runner=fake_wsl,
                wsl_running_checker=lambda *_a, **_kw: None,
                sleep_fn=lambda _s: None,
            )
            plan = initialize_restore_check.plan_initialize_restore_check(ctx.bundle, repo_root=repo)
            result = initialize_restore_check.apply_initialize_restore_check(plan, session=sess)
            self.assertEqual(result["subnet"], "10.139.90.0/24")
            self.assertEqual(
                docker_calls,
                [
                    ["info"],
                    ["image", "inspect", PG_IMAGE],
                    ["container", "inspect", "pcrel1241_restore_db"],
                    ["network", "inspect", "pcrel1241_restore_net"],
                    [
                        "network", "create", "--internal", "--subnet", "10.139.52.0/24",
                        "--label", "premierecalendar.validation=restore-1.2.41", "pcrel1241_restore_net",
                    ],
                    [
                        "network", "create", "--internal", "--subnet", "10.139.90.0/24",
                        "--label", "premierecalendar.validation=restore-1.2.41", "pcrel1241_restore_net",
                    ],
                    [
                        "run", "--pull=never", "-d", "--name", "pcrel1241_restore_db",
                        "--label", "premierecalendar.validation=restore-1.2.41",
                        "--network", "pcrel1241_restore_net", "--network-alias", "backup-db", "--read-only",
                        "--tmpfs", "/var/lib/postgresql:rw,size=4096m",
                        "--tmpfs", "/tmp:rw,size=64m",
                        "--tmpfs", "/run/postgresql:rw,size=16m",
                        "-e", "PGDATA=/var/lib/postgresql/data/pgdata",
                        "-e", "POSTGRES_USER=postgres",
                        "-e", "POSTGRES_DB=premierecalendar",
                        "-e", "POSTGRES_HOST_AUTH_METHOD=trust",
                        PG_IMAGE, "-c", "autovacuum=off",
                    ],
                    ["exec", "pcrel1241_restore_db", "pg_isready", "-U", "postgres", "-d", "premierecalendar"],
                ],
            )

    def test_prepare_release_exact_sequence_and_outputs(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            ctx = _init_bundle(repo, base)
            stamp = "20261227T120000Z"
            api_calls: list[tuple[str, str]] = []
            exec_cmds: list[list[str]] = []

            def fake_api(*, path: str, method: str, body: Any, out_file: str | None, **_kw: Any) -> Any:
                api_calls.append((method, path))
                if path == "/api/endpoints/2/docker/info":
                    return {"Name": "NAS"}
                if path == "/api/stacks/20":
                    return {"Id": 20, "StackFileVersion": 41, "Env": []}
                if path == "/api/stacks/20/file":
                    return {"StackFileContent": f"services:\n  app:\n    image: app@{OLD_DIGEST}\n"}
                if path.endswith("/premierecalendar-app-1/json"):
                    return {"Name": "/premierecalendar-app-1", "Id": "a1", "Image": OLD_DIGEST, "State": {"Status": "running", "StartedAt": "t0", "Health": {"Status": "healthy"}}}
                if path.endswith("/premierecalendar-db-1/json"):
                    return {"Name": "/premierecalendar-db-1", "Id": "d1", "Image": PG_IMAGE, "Config": {"Env": ["PG_MAJOR=19"]}, "State": {"Status": "running", "StartedAt": "t0", "Health": {"Status": "healthy"}}}
                if path.endswith("/premierecalendar-backup-1/json"):
                    return {"Name": "/premierecalendar-backup-1", "Id": "b1", "Image": "bk", "State": {"Status": "running", "StartedAt": "t0", "Health": {"Status": "healthy"}}}
                if path == "/api/backup" and method == "POST" and out_file:
                    Path(out_file).write_bytes(b"fake-portainer-backup")
                    return None
                if path.endswith("/exec") and method == "POST":
                    exec_cmds.append(body["Cmd"])
                    return {"Id": f"exec-{len(exec_cmds)}"}
                if path.endswith("/start") and method == "POST" and out_file:
                    Path(out_file).write_bytes(_docker_frame(b"ok\n"))
                    return None
                if path.endswith("/exec/exec-1/json") or path.endswith("/exec/exec-2/json") or path.endswith("/exec/exec-3/json"):
                    return {"Running": False, "ExitCode": 0}
                raise AssertionError(f"Unexpected API call: {method} {path}")

            dump_dir = base / "nas-backups" / f"pre-upgrade-1.2.41-{stamp}" / "daily"
            dump_dir.mkdir(parents=True)
            dump_file = dump_dir / "pc.dump"
            dump_file.write_bytes(b"PGDMP-data")
            dump_hash = _sha256_file(dump_file)
            (dump_dir / "pc.dump.sha256").write_text(f"{dump_hash}  pc.dump\n", encoding="utf-8")

            sess = rc.ReleaseSession(repo_root=repo, api_runner=fake_api)
            plan = prepare_release.plan_prepare_release(ctx.bundle, allow_mutation=True, repo_root=repo)
            summary = prepare_release.apply_prepare_release(
                plan,
                session=sess,
                http_get_json=lambda url, _t: (
                    self.assertEqual(url, "http://192.168.68.20:18084/health/version")
                    or {"version": "1.2.40", "sourceRevision": REV_A, "databaseSchemaVersion": 40, "database": {"healthy": True}}
                ),
                tar_lister=lambda _p, _s: ["docker-compose.yml", "portainer.db"],
                stamp=stamp,
            )
            self.assertEqual(summary["DatabaseDumpSha256"], dump_hash)
            self.assertEqual(
                api_calls,
                [
                    ("GET", "/api/endpoints/2/docker/info"),
                    ("GET", "/api/stacks/20"),
                    ("GET", "/api/stacks/20/file"),
                    ("GET", "/api/endpoints/2/docker/containers/premierecalendar-app-1/json"),
                    ("GET", "/api/endpoints/2/docker/containers/premierecalendar-db-1/json"),
                    ("GET", "/api/endpoints/2/docker/containers/premierecalendar-backup-1/json"),
                    ("GET", "/api/endpoints/2/docker/containers/premierecalendar-db-1/json"),
                    ("POST", "/api/backup"),
                    ("POST", "/api/endpoints/2/docker/containers/premierecalendar-backup-1/exec"),
                    ("POST", "/api/endpoints/2/docker/exec/exec-1/start"),
                    ("GET", "/api/endpoints/2/docker/exec/exec-1/json"),
                    ("POST", "/api/endpoints/2/docker/containers/premierecalendar-backup-1/exec"),
                    ("POST", "/api/endpoints/2/docker/exec/exec-2/start"),
                    ("GET", "/api/endpoints/2/docker/exec/exec-2/json"),
                    ("POST", "/api/endpoints/2/docker/containers/premierecalendar-backup-1/exec"),
                    ("POST", "/api/endpoints/2/docker/exec/exec-3/start"),
                    ("GET", "/api/endpoints/2/docker/exec/exec-3/json"),
                    ("GET", "/api/stacks/20"),
                ],
            )
            self.assertEqual(
                exec_cmds,
                [
                    ["env", f"BACKUP_ROOT=/backups/pre-upgrade-1.2.41-{stamp}", "/opt/backup/backup-postgres.sh"],
                    ["env", f"BACKUP_ROOT=/backups/pre-upgrade-1.2.41-{stamp}", "/opt/backup/verify-backups.sh"],
                    ["env", f"BACKUP_ROOT=/backups/pre-upgrade-1.2.41-{stamp}", "BACKUP_MAX_AGE_HOURS=26", "/opt/backup/verify-backups.sh", "--health"],
                ],
            )
            self.assertTrue((ctx.private / "backup-summary.json").is_file())
            self.assertTrue((ctx.installed / "containers-before.json").is_file())

    def test_restore_backup_hides_backup_path_in_public_proof_and_checks_isolation(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            ctx = _init_bundle(repo, base)
            dump = base / "secret-share" / "db.dump"
            dump.parent.mkdir(parents=True)
            dump.write_bytes(b"PGDMP-bytes")
            dump_sha = _sha256_file(dump)
            rc.write_new_json(
                ctx.private / "backup-summary.json",
                {"DatabaseDumpPath": str(dump), "DatabaseDumpSha256": dump_sha, "DatabaseDumpBytes": 11},
            )
            seen_cmds: list[list[str]] = []

            def fake_docker_text(cmd: list[str]) -> rc.SubprocessResult:
                seen_cmds.append(cmd)
                if "container" in cmd:
                    return rc.SubprocessResult(
                        0,
                        json.dumps({
                            "name": "/pcrel1241_restore_db",
                            "image": PG_IMAGE,
                            "validation": "restore-1.2.41",
                            "readOnly": True,
                            "networkMode": "pcrel1241_restore_net",
                            "portBindings": {},
                            "binds": None,
                            "mounts": [{"Type": "tmpfs"}],
                        }),
                        "",
                    )
                if "network" in cmd:
                    return rc.SubprocessResult(0, "true\n", "")
                if "psql" in cmd:
                    return rc.SubprocessResult(0, "0\n", "")
                raise AssertionError(f"Unexpected cmd: {cmd}")

            restore_cmds: list[list[str]] = []

            def fake_stream(cmd: list[str], source: Any, timeout: float) -> dict[str, Any]:
                restore_cmds.append(list(cmd))
                self.assertFalse(source.closed)
                self.assertEqual(source.tell(), 0)
                self.assertEqual(source.read(), b"PGDMP-bytes")
                self.assertEqual(timeout, 900.0)
                return {
                    "exitCode": 0, "elapsedMilliseconds": 42, "inputPipeFailed": False,
                    "timedOut": False, "stdoutBytes": 0, "stderrLineCount": 0, "stderr": "",
                }

            plan = restore_backup.plan_restore_backup(ctx.bundle, repo_root=repo)
            pub = restore_backup.apply_restore_backup(
                plan,
                docker_text_runner=fake_docker_text,
                stream_restore_runner=fake_stream,
                computer_name="WINDOWS11-VM",
            )
            self.assertNotIn("backupPath", pub)
            self.assertNotIn(str(dump), json.dumps(pub))
            priv = rc.read_json(ctx.private / "backup-restore.json")
            self.assertEqual(priv["backupPath"], str(dump))
            self.assertEqual(len(seen_cmds), 3)
            self.assertEqual(seen_cmds[0][-5:-2], ["container", "inspect", "--format"])
            self.assertEqual(seen_cmds[0][-1], "pcrel1241_restore_db")
            self.assertEqual(seen_cmds[1][-5:], ["network", "inspect", "--format", "{{.Internal}}", "pcrel1241_restore_net"])
            self.assertIn("psql", seen_cmds[2])
            self.assertEqual(seen_cmds[2][-1], "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema='public' AND table_type='BASE TABLE';")
            self.assertEqual(
                restore_cmds[0][-11:],
                [
                    "exec", "-i", "pcrel1241_restore_db", "pg_restore",
                    "--exit-on-error", "--no-owner", "--no-privileges",
                    "-U", "postgres", "-d", "premierecalendar",
                ],
            )

    def test_build_image_exact_order_and_metadata(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            ctx = _init_bundle(repo, base)
            git_calls: list[list[str]] = []
            shell_scripts: list[str] = []
            docker_calls: list[list[str]] = []

            def fake_git(_repo: Path, args: list[str]) -> rc.SubprocessResult:
                git_calls.append(args)
                if args == ["rev-parse", "HEAD"]:
                    return rc.SubprocessResult(0, REV_B + "\n", "")
                if args[:2] == ["status", "--porcelain"] or args[:3] == ["ls-files", "--others", "--exclude-standard"]:
                    return rc.SubprocessResult(0, "", "")
                if args[2:4] == ["archive", "--format=tar"]:
                    Path(args[5]).write_bytes(b"tar-source")
                    return rc.SubprocessResult(0, "", "")
                return rc.SubprocessResult(1, "", f"unexpected git: {args}")

            def fake_py(argv: list[str]) -> rc.SubprocessResult:
                out_idx = argv.index("--output") + 1
                rc.write_new_json(
                    argv[out_idx],
                    {"allChecksPass": True, "sourceRevision": REV_B, "verifiedFiles": {".cs": 10}},
                )
                return rc.SubprocessResult(0, "", "")

            def fake_wsl(start_info: wsl_transport.WslStartInfo, input_text: str = "", **_kw: Any) -> wsl_transport.WslClientResult:
                args = list(start_info.arguments)
                if "bash" in args:
                    shell_scripts.append(input_text)
                    ctx.image_archive.write_bytes(b"saved-image-bytes")
                    return wsl_transport.WslClientResult(0, "", "", False, False, True, 1, True)
                d_args = args[args.index("docker") + 3 :]
                docker_calls.append(d_args)
                if d_args == ["image", "inspect", "premierecalendar:1.2.41"]:
                    if len(docker_calls) == 2:
                        return wsl_transport.WslClientResult(1, "", "", False, False, True, 1, True)
                    return wsl_transport.WslClientResult(
                        0,
                        json.dumps([{
                            "Id": IMG_ID,
                            "RepoDigests": [],
                            "Os": "linux",
                            "Architecture": "amd64",
                            "Config": {"Labels": {"org.opencontainers.image.revision": REV_B, "org.opencontainers.image.version": "1.2.41"}},
                        }]),
                        "", False, False, True, 1, True,
                    )
                return wsl_transport.WslClientResult(0, "", "", False, False, True, 1, True)

            sess = rc.ReleaseSession(
                repo_root=repo,
                git_runner=fake_git,
                python_runner=fake_py,
                wsl_client_runner=fake_wsl,
                wsl_running_checker=lambda *_a, **_kw: None,
            )
            plan = build_image.plan_build_image(ctx.bundle, REV_B, repo_root=repo)
            meta = build_image.apply_build_image(plan, session=sess)
            self.assertEqual(meta["sourceRevision"], REV_B)
            self.assertEqual(meta["localImageIdentity"], IMG_ID)
            self.assertEqual(git_calls[-1][:4], ["-c", "core.autocrlf=false", "archive", "--format=tar"])
            self.assertIn("buildx build --builder default --platform linux/amd64 --load", shell_scripts[0])
            self.assertEqual(docker_calls[-2][0], "save")

    def test_nuget_audit_and_scans_scripts(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            ctx = _init_bundle(repo, base)
            ctx.source_archive.write_bytes(b"src-tar")
            ctx.image_archive.write_bytes(b"img-tar")
            rc.write_new_json(
                ctx.bundle / "build-metadata.json",
                {
                    "version": "1.2.41",
                    "sourceRevision": REV_B,
                    "sourceArchiveSha256": _sha256_file(ctx.source_archive),
                    "archive": ctx.image_archive.name,
                    "archiveSha256": _sha256_file(ctx.image_archive),
                    "bytes": ctx.image_archive.stat().st_size,
                    "os": "linux",
                    "architecture": "amd64",
                },
            )

            shells: list[str] = []

            def fake_wsl(start_info: wsl_transport.WslStartInfo, input_text: str = "", **_kw: Any) -> wsl_transport.WslClientResult:
                args = list(start_info.arguments)
                if "bash" in args:
                    shells.append(input_text)
                    if "dotnet list" in input_text:
                        (ctx.bundle / "release-nuget-audit.log").write_text(
                            "has no vulnerable packages\n", encoding="utf-8"
                        )
                    elif "trivy_exit=" in input_text:
                        (ctx.bundle / "release-1.2.41-trivy-db-metadata.json").write_text('{"UpdatedAt":"2026-12-27T10:00:00Z"}\n', encoding="utf-8")
                    return wsl_transport.WslClientResult(0, "", "", False, False, True, 1, True)
                d_args = args[args.index("docker") + 3 :]
                if d_args[:2] == ["volume", "inspect"]:
                    kind = "nuget" if "nuget" in d_args[-1] else "trivy"
                    return wsl_transport.WslClientResult(0, kind + "\n", "", False, False, True, 1, True)
                if d_args[:2] == ["container", "inspect"]:
                    return wsl_transport.WslClientResult(1, "", "", False, False, True, 1, True)
                if d_args[:3] == ["image", "inspect", "--format"]:
                    return wsl_transport.WslClientResult(0, f"{TRIVY_DIGEST}\n{SYFT_DIGEST}\n", "", False, False, True, 1, True)
                if d_args[:2] == ["image", "inspect"]:
                    return wsl_transport.WslClientResult(0, '[{"Id":"' + IMG_ID + '"}]\n', "", False, False, True, 1, True)
                return wsl_transport.WslClientResult(0, "", "", False, False, True, 1, True)

            py_calls: list[list[str]] = []
            sess = rc.ReleaseSession(
                repo_root=repo,
                wsl_client_runner=fake_wsl,
                wsl_running_checker=lambda *_a, **_kw: None,
                python_runner=lambda argv: (py_calls.append(argv), rc.SubprocessResult(0, "", ""))[1],
            )
            nu_plan = invoke_nuget_audit.plan_nuget_audit(ctx.bundle, repo_root=repo)
            self.assertTrue(invoke_nuget_audit.apply_nuget_audit(nu_plan, session=sess)["passed"])
            self.assertIn("NUGET_HTTP_CACHE_PATH=/tmp/nuget-http-cache", shells[0])

            sc_plan = invoke_scans.plan_scans(ctx.bundle, ignore_unfixed=True, repo_root=repo)
            sc_res = invoke_scans.apply_scans(sc_plan, session=sess)
            self.assertTrue(sc_res["ignoreUnfixed"])
            self.assertIn("--ignore-unfixed", shells[2])
            self.assertEqual(Path(py_calls[0][0]).name, "audit_image_archive.py")
            self.assertEqual(Path(py_calls[1][0]).name, "summarize_scan.py")
            self.assertIn("--ignore-unfixed", py_calls[1])

    def test_smoke_exact_hardening_and_ports(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            ctx = _init_bundle(repo, base)
            rc.write_new_json(
                ctx.bundle / "build-metadata.json",
                {
                    "version": "1.2.41",
                    "sourceRevision": REV_B,
                    "localImageIdentity": IMG_ID,
                    "os": "linux",
                    "architecture": "amd64",
                },
            )
            docker_calls: list[list[str]] = []

            def fake_wsl(start_info: wsl_transport.WslStartInfo, stdout_writer: Any = None, **_kw: Any) -> wsl_transport.WslClientResult:
                args = list(start_info.arguments)
                d_args = args[args.index("docker") + 3 :]
                docker_calls.append(d_args)
                if d_args[:2] == ["container", "inspect"] or d_args[:2] == ["network", "inspect"]:
                    return wsl_transport.WslClientResult(1, "", "", False, False, True, 1, True)
                if d_args[:2] == ["image", "inspect"]:
                    return wsl_transport.WslClientResult(
                        0,
                        json.dumps([{
                            "Id": IMG_ID,
                            "Os": "linux",
                            "Architecture": "amd64",
                            "Config": {"Labels": {"org.opencontainers.image.revision": REV_B, "org.opencontainers.image.version": "1.2.41"}},
                        }]),
                        "", False, False, True, 1, True,
                    )
                if d_args[:3] == ["run", "--rm", "--name"] and "smoke_probe" in d_args[3]:
                    (ctx.bundle / "smoke-timezone-probe" / "out" / "TimezoneProbe.dll").write_bytes(b"dll")
                    return wsl_transport.WslClientResult(0, "", "", False, False, True, 1, True)
                if d_args[0] == "exec" and "http://127.0.0.1:8080/health/version" in d_args:
                    return wsl_transport.WslClientResult(
                        0,
                        json.dumps({
                            "version": "1.2.41",
                            "sourceRevision": REV_B,
                            "databaseSchemaVersion": 41,
                            "database": {"healthy": True},
                            "performanceDiagnostics": {"healthy": True, "droppedEvents": 0, "writerFailures": 0},
                            "operationalLogging": {"failureCount": 0},
                        }),
                        "", False, False, True, 1, True,
                    )
                if d_args[0] == "exec" and "http://127.0.0.1:8080/" in d_args:
                    return wsl_transport.WslClientResult(0, "<script src='_framework/blazor.web.js'></script>\n", "", False, False, True, 1, True)
                if d_args[0] == "exec" and any("blazor.web.js" in a for a in d_args):
                    return wsl_transport.WslClientResult(0, "a" * 64 + "\n1234\n", "", False, False, True, 1, True)
                if d_args[0] == "exec" and any("TimezoneProbe.dll" in a for a in d_args):
                    return wsl_transport.WslClientResult(0, "RESULT=PASS\n", "", False, False, True, 1, True)
                if d_args[0] == "exec" and any("App_Data/logs" in a for a in d_args):
                    return wsl_transport.WslClientResult(0, "100 /app/App_Data/logs/app.ndjson\n", "", False, False, True, 1, True)
                if d_args[0] == "logs":
                    log_text = "Nightly calendar plan 02:00 started\nNightly calendar coverage ok\n"
                    if stdout_writer is not None:
                        stdout_writer.write(log_text)
                    return wsl_transport.WslClientResult(0, log_text, "", False, False, True, 1, True)
                if d_args[0] == "inspect" and "{{.Image}}" in d_args[-1]:
                    return wsl_transport.WslClientResult(0, f"{IMG_ID} 1654:999 true [no-new-privileges:true] [ALL]\n", "", False, False, True, 1, True)
                if "prepare-legacy-checkpoints" in d_args:
                    return wsl_transport.WslClientResult(0, '{"Success":true}\n', "", False, False, True, 1, True)
                if d_args[-1] == "verify":
                    return wsl_transport.WslClientResult(0, '{"IsHealthy":true,"CurrentVersion":41}\n', "", False, False, True, 1, True)
                return wsl_transport.WslClientResult(0, "ok\n", "", False, False, True, 1, True)

            sess = rc.ReleaseSession(
                repo_root=repo,
                wsl_client_runner=fake_wsl,
                wsl_running_checker=lambda *_a, **_kw: None,
                sleep_fn=lambda _s: None,
            )
            plan = invoke_smoke.plan_smoke(ctx.bundle, repo_root=repo)
            result = invoke_smoke.apply_smoke(plan, session=sess)
            self.assertTrue(result["cleanedUp"])
            app_run = next(c for c in docker_calls if c[:4] == ["run", "-d", "--name", "pcrel1241_smoke_app"])
            self.assertIn("--user", app_run)
            self.assertEqual(app_run[app_run.index("--user") + 1], "1654:999")
            self.assertIn("--cap-drop", app_run)
            self.assertEqual(app_run[app_run.index("--cap-drop") + 1], "ALL")
            self.assertIn("--read-only", app_run)
            self.assertEqual(app_run[app_run.index("--security-opt") + 1], "no-new-privileges:true")
            self.assertTrue((ctx.bundle / "smoke-database-verify.json").is_file())

    def test_load_deploy_verify_close_and_persisted_setting(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            ctx = _init_bundle(
                repo, base, required_setting_key="Sources.Trakt.Enabled", required_setting_value="false"
            )
            data = _populate_full_gate_evidence(ctx, base, include_installed=False)
            cfg = ctx.config
            # Write containers-before.json matching prepare output
            before = [
                {"Name": f"/{cfg['appContainer']}", "Id": "app-old-id", "Image": OLD_DIGEST, "StartedAt": "2026-12-20T00:00:00Z", "Health": "healthy", "Status": "running"},
                {"Name": f"/{cfg['databaseContainer']}", "Id": "db-id", "Image": PG_IMAGE, "StartedAt": "2026-12-01T00:00:00Z", "Health": "healthy", "Status": "running"},
                {"Name": f"/{cfg['backupContainer']}", "Id": "bk-id", "Image": "backup:latest", "StartedAt": "2026-12-01T00:00:00Z", "Health": "healthy", "Status": "running"},
            ]
            rc.write_new_json(ctx.installed / "containers-before.json", before)

            # Create persisted compose file for Verify-Release
            compose_file = Path(cfg["composeRoot"]) / "20" / "v42" / "docker-compose.yml"
            compose_file.parent.mkdir(parents=True)
            compose_file.write_text(f"image: app@{NEW_DIGEST}\n", encoding="utf-8")

            state = {"rev": 41, "digest": OLD_DIGEST, "app_id": "app-old-id", "app_start": "2026-12-20T00:00:00Z"}
            exec_outputs: dict[str, bytes] = {}
            api_history: list[tuple[str, str]] = []

            def fake_api(*, path: str, method: str, body: Any, out_file: str | None, **_kw: Any) -> Any:
                api_history.append((method, path))
                if path == "/api/endpoints/2/docker/info":
                    return {"Name": "NAS"}
                if path == "/api/endpoints/2/docker/images/json":
                    return [{"RepoTags": ["other:1"]}]
                if path == "/api/endpoints/2/docker/images/load?quiet=0" and method == "POST" and out_file:
                    Path(out_file).write_text('{"stream":"Loaded"}\n', encoding="utf-8")
                    return None
                if path == "/api/endpoints/2/docker/images/premierecalendar:1.2.41/json":
                    return {
                        "Id": NEW_DIGEST,
                        "Config": {"Labels": {"org.opencontainers.image.revision": REV_B, "org.opencontainers.image.version": "1.2.41"}},
                    }
                if path == "/api/stacks/20" and method == "GET":
                    return {"Id": 20, "StackFileVersion": state["rev"], "Env": [], "Status": 1, "UpdateDate": 123}
                if path == "/api/stacks/20/file":
                    return {"StackFileContent": f"services:\n  app:\n    image: app@{state['digest']}\n"}
                if path == "/api/stacks/20?endpointId=2" and method == "PUT":
                    self.assertFalse(body["PullImage"])
                    self.assertFalse(body["Prune"])
                    self.assertIn(NEW_DIGEST, body["StackFileContent"])
                    self.assertNotIn(OLD_DIGEST, body["StackFileContent"])
                    state["rev"] = 42
                    state["digest"] = NEW_DIGEST
                    state["app_id"] = "app-new-id"
                    state["app_start"] = "2026-12-27T13:00:00Z"
                    return {"Id": 20, "StackFileVersion": 42, "Status": 1, "UpdateDate": 456}
                if path.endswith(f"/{cfg['appContainer']}/json") or path.endswith("/app-old-id/json"):
                    return {
                        "Name": f"/{cfg['appContainer']}",
                        "Id": state["app_id"],
                        "Image": state["digest"],
                        "Config": {"User": "1654:999", "Env": []},
                        "HostConfig": {"ReadonlyRootfs": True, "CapDrop": ["ALL"], "SecurityOpt": ["no-new-privileges:true"]},
                        "State": {"Status": "running", "StartedAt": state["app_start"], "Health": {"Status": "healthy"}},
                    }
                if path.endswith(f"/{cfg['databaseContainer']}/json"):
                    return {"Name": f"/{cfg['databaseContainer']}", "Id": "db-id", "Image": PG_IMAGE, "State": {"Status": "running", "StartedAt": "2026-12-01T00:00:00Z", "Health": {"Status": "healthy"}}}
                if path.endswith(f"/{cfg['backupContainer']}/json"):
                    return {"Name": f"/{cfg['backupContainer']}", "Id": "bk-id", "Image": "backup:latest", "State": {"Status": "running", "StartedAt": "2026-12-01T00:00:00Z", "Health": {"Status": "healthy"}}}
                if path.endswith("/exec") and method == "POST":
                    cmd_str = " ".join(body["Cmd"])
                    eid = f"e{len(exec_outputs) + 1}"
                    if "AppParameters" in cmd_str:
                        exec_outputs[eid] = _docker_frame(b"false\n")
                    elif "SchemaMigrations" in cmd_str:
                        lines = [f"{k}|{v['name']}|{v['checksum']}" for k, v in data["migHistory"].items()]
                        exec_outputs[eid] = _docker_frame(("\n".join(lines) + "\n").encode("utf-8"))
                    elif "ProviderWorkJobs" in cmd_str:
                        exec_outputs[eid] = _docker_frame(b"0\n")
                    else:
                        exec_outputs[eid] = _docker_frame(b"ok\n")
                    return {"Id": eid}
                if "/exec/" in path and path.endswith("/start") and out_file:
                    eid = path.split("/exec/")[1].split("/")[0]
                    Path(out_file).write_bytes(exec_outputs[eid])
                    return None
                if "/exec/" in path and path.endswith("/json"):
                    return {"Running": False, "ExitCode": 0}
                raise AssertionError(f"Unexpected API call: {method} {path}")

            sess = rc.ReleaseSession(
                repo_root=repo,
                git_runner=_clean_git_runner(REV_B),
                python_runner=lambda _a: rc.SubprocessResult(0, "", ""),
                api_runner=fake_api,
                wsl_running_checker=lambda *_a, **_kw: None,
                wsl_client_runner=lambda *_a, **_kw: wsl_transport.WslClientResult(1, "", "", False, False, True, 1, True),
            )

            # Step 8: Load
            l_res = load_image.apply_load_image(load_image.plan_load_image(ctx.bundle, allow_mutation=True, repo_root=repo), session=sess)
            self.assertEqual(l_res["ImageConfigurationDigest"], NEW_DIGEST)

            # Step 8b: Test-PersistedSetting
            s_res = test_persisted_setting.apply_persisted_setting(
                test_persisted_setting.plan_persisted_setting(ctx.bundle, allow_mutation=True, repo_root=repo),
                session=sess,
            )
            self.assertTrue(s_res["readOnly"])

            # Step 9: Deploy
            d_plan = deploy_release.plan_deploy_release(ctx.bundle, allow_mutation=True, attempt_tag_prefix="attempt1", repo_root=repo)
            d_res = deploy_release.apply_deploy_release(d_plan, session=sess)
            self.assertEqual(d_res["StackFileVersion"], 42)

            # Step 10: Verify
            v_plan = verify_release.plan_verify_release(ctx.bundle, allow_mutation=True, repo_root=repo)
            v_res = verify_release.apply_verify_release(
                v_plan,
                session=sess,
                http_get=lambda url, _t: (200, json.dumps(data["healthOk"]) if url.endswith("/health/version") else "ok"),
            )
            self.assertEqual(v_res["HttpChecks"], 8)

            # Step 11: Close (with NAS write!)
            c_plan = close_release.plan_close_release(ctx.bundle, allow_nas_write=True, repo_root=repo)
            c_res = close_release.apply_close_release(c_plan, session=sess, operations_source=repo / "eng" / "release")
            self.assertEqual(c_res["Version"], "1.2.41")
            self.assertGreater(c_res["NasFilesVerified"], 5)
            public_json = c_plan.record_in_repo.read_text(encoding="utf-8")
            self.assertNotIn(data["backupSummary"]["PrivateBackup"], public_json)
            self.assertNotIn(data["backupSummary"]["BackupRoot"], public_json)
            self.assertNotIn(data["backupSummary"]["DatabaseDumpPath"], public_json)
            ep = "/api/endpoints/2/docker"
            self.assertEqual(
                api_history,
                [
                    # Load
                    ("GET", f"{ep}/info"),
                    ("GET", f"{ep}/images/json"),
                    ("POST", f"{ep}/images/load?quiet=0"),
                    ("GET", f"{ep}/images/premierecalendar:1.2.41/json"),
                    # Test-PersistedSetting
                    ("GET", f"{ep}/containers/{cfg['appContainer']}/json"),
                    ("POST", f"{ep}/containers/{cfg['databaseContainer']}/exec"),
                    ("POST", f"{ep}/exec/e1/start"),
                    ("GET", f"{ep}/exec/e1/json"),
                    ("GET", f"{ep}/containers/{cfg['appContainer']}/json"),
                    # Deploy
                    ("GET", f"{ep}/info"),
                    ("GET", f"{ep}/containers/{cfg['appContainer']}/json"),
                    ("GET", f"{ep}/containers/{cfg['databaseContainer']}/json"),
                    ("GET", f"{ep}/containers/{cfg['backupContainer']}/json"),
                    ("GET", "/api/stacks/20"),
                    ("GET", "/api/stacks/20/file"),
                    ("GET", f"{ep}/containers/app-old-id/json"),
                    ("GET", f"{ep}/images/premierecalendar:1.2.41/json"),
                    ("POST", f"{ep}/containers/{cfg['backupContainer']}/exec"),
                    ("POST", f"{ep}/exec/e2/start"),
                    ("GET", f"{ep}/exec/e2/json"),
                    ("POST", f"{ep}/containers/{cfg['databaseContainer']}/exec"),
                    ("POST", f"{ep}/exec/e3/start"),
                    ("GET", f"{ep}/exec/e3/json"),
                    ("POST", f"{ep}/containers/{cfg['databaseContainer']}/exec"),
                    ("POST", f"{ep}/exec/e4/start"),
                    ("GET", f"{ep}/exec/e4/json"),
                    ("POST", f"{ep}/containers/{cfg['databaseContainer']}/exec"),
                    ("POST", f"{ep}/exec/e5/start"),
                    ("GET", f"{ep}/exec/e5/json"),
                    ("PUT", "/api/stacks/20?endpointId=2"),
                    # Verify
                    ("GET", f"{ep}/containers/{cfg['appContainer']}/json"),
                    ("GET", f"{ep}/containers/{cfg['databaseContainer']}/json"),
                    ("GET", f"{ep}/containers/{cfg['backupContainer']}/json"),
                    ("GET", f"{ep}/containers/{cfg['appContainer']}/json"),
                    ("GET", f"{ep}/containers/{cfg['databaseContainer']}/json"),
                    ("GET", f"{ep}/containers/{cfg['backupContainer']}/json"),
                    ("GET", "/api/stacks/20"),
                    ("GET", "/api/stacks/20/file"),
                    ("POST", f"{ep}/containers/{cfg['appContainer']}/exec"),
                    ("POST", f"{ep}/exec/e6/start"),
                    ("GET", f"{ep}/exec/e6/json"),
                ],
            )

    def test_close_release_rejects_leaked_restricted_locator(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            ctx = _init_bundle(repo, base)
            data = _populate_full_gate_evidence(ctx, base, include_installed=True)
            # Inject restricted locator into public test-summary.json evidence field
            tests = rc.read_json(ctx.bundle / "test-summary.json")
            tests[0]["evidence"] = data["backupSummary"]["BackupRoot"]
            (ctx.bundle / "test-summary.json").write_text(json.dumps(tests), encoding="utf-8")
            sess = rc.ReleaseSession(
                repo_root=repo,
                git_runner=_clean_git_runner(REV_B),
                python_runner=lambda _a: rc.SubprocessResult(0, "", ""),
            )
            c_plan = close_release.plan_close_release(ctx.bundle, repo_root=repo)
            with self.assertRaises(rc.ReleaseError) as err:
                close_release.apply_close_release(c_plan, session=sess, operations_source=repo / "eng" / "release")
            self.assertIn("restricted backup locator", str(err.exception))

    def test_invoke_candidate_plan_upload_refusal_and_package(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            out_dir = repo / "artifacts" / "cand-1"
            def fake_git(_p: Path, args: list[str]) -> hc.GitMetadataResult:
                if args == ["rev-parse", "--git-common-dir"]:
                    return hc.GitMetadataResult(0, f"{repo / '.git'}\n")
                return hc.GitMetadataResult(1, "")

            upload_opts = invoke_candidate.CandidateOptions(
                target="linux-amd64", mode="upload", revision=REV_B, output=out_dir
            )
            with self.assertRaises(rc.ReleaseRefusalError):
                invoke_candidate.plan_candidate(upload_opts, repo_root=repo, git_runner=fake_git)

            pkg_opts = invoke_candidate.CandidateOptions(
                target="linux-amd64",
                mode="package",
                revision=REV_B,
                output=out_dir,
                version="1.2.41",
                expected_old_version="1.2.40",
                expected_old_digest=OLD_DIGEST,
                expected_stack_revision=41,
            )
            plan = invoke_candidate.plan_candidate(pkg_opts, repo_root=repo, git_runner=fake_git)
            self.assertEqual(Path(plan.commands["initialize"][2]).name, "initialize_release.py")
            self.assertEqual(Path(plan.commands["validate"][2]).name, "invoke_release_tests.py")
            self.assertEqual(Path(plan.commands["package"][2]).name, "build_image.py")

            cmds: list[list[str]] = []

            def fake_cmd(argv: list[str]) -> rc.SubprocessResult:
                cmds.append(list(argv))
                name = Path(argv[2]).name
                if name == "initialize_release.py":
                    init_plan = initialize_release.plan_initialize_release(
                        initialize_release.InitializeReleaseOptions(
                            version="1.2.41",
                            bundle_name=plan.bundle_name,
                            bundle_root=plan.bundle_root,
                            resource_prefix=plan.resource_prefix,
                            expected_old_version="1.2.40",
                            expected_old_digest=OLD_DIGEST,
                            expected_stack_revision=41,
                        ),
                        repo_root=repo,
                    )
                    initialize_release.apply_initialize_release(init_plan)
                elif name == "build_image.py":
                    archive = plan.bundle / "premierecalendar-1.2.41.tar"
                    archive.write_bytes(b"img-bytes")
                    rc.write_new_json(
                        plan.bundle / "build-metadata.json",
                        {
                            "sourceRevision": REV_B,
                            "os": "linux",
                            "architecture": "amd64",
                            "archiveSha256": _sha256_file(archive),
                            "localImageIdentity": IMG_ID,
                        },
                    )
                return rc.SubprocessResult(0, "", "")

            sess = rc.ReleaseSession(repo_root=repo, git_runner=_clean_git_runner(REV_B))
            manifest = invoke_candidate.apply_candidate(
                plan, session=sess, command_runner=fake_cmd, is_windows_x64=True
            )
            self.assertTrue(manifest["candidateOnly"])
            self.assertFalse(manifest["uploaded"])
            self.assertEqual(len(cmds), 2)

    def test_invoke_release_tests_ctrf_and_log_fallback_and_reused_rejection(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            ctx = _init_bundle(repo, base)
            results_dir = base / "test-results" / "20261227-120000"
            results_dir.mkdir(parents=True)
            (results_dir / "Unit.ctrf.json").write_text(
                json.dumps({"results": {"summary": {"passed": 10, "failed": 0, "other": 0, "pending": 0, "skipped": 0}}}),
                encoding="utf-8",
            )
            (results_dir / "Component.log").write_text(
                "\x1b[32mTotal: 5, Errors: 0, Failed: 0, Skipped: 0, Not Run: 0\x1b[0m\n", encoding="utf-8"
            )
            (results_dir / "Integration.ctrf.json").write_text(
                json.dumps({"results": {"summary": {"passed": 8, "failed": 0, "other": 0, "pending": 0, "skipped": 0}}}),
                encoding="utf-8",
            )
            (results_dir / "local-data").mkdir()
            (results_dir / "local-data" / "secret.txt").write_text("skip-me", encoding="utf-8")

            fake_storage = hc.HarnessStorage("bvol", ".sdk-cache", "/cli", "/plug", "nvol", ".cache/m", "state")
            fake_ctx = hc.HarnessContext(repo, repo, "ns", "wt", base, base, "pc")
            fake_twp_plan = type("P", (), {"postgres_image": PG_IMAGE, "storage": fake_storage, "cache_flavor": "glibc", "context": fake_ctx, "timeout_seconds": 3300})()

            def fake_py(argv: list[str]) -> rc.SubprocessResult:
                if "--output" in argv:
                    rc.write_new_json(argv[argv.index("--output") + 1], {"a.cs": "9" * 64})
                return rc.SubprocessResult(0, "", "")

            opts = invoke_release_tests.ReleaseTestsOptions(bundle=ctx.bundle, expected_revision=REV_B)
            plan = invoke_release_tests.plan_release_tests(opts, repo_root=repo, plan_builder=lambda *_a, **_kw: fake_twp_plan)
            sess = rc.ReleaseSession(repo_root=repo, git_runner=_clean_git_runner(REV_B), python_runner=fake_py)

            def fake_runner(_cmd: list[str], log_path: Path) -> tuple[int, str | None]:
                log_path.write_text("PC_TEST_BUDGET runnerCpus=4 postgresCpus=2\n", encoding="utf-8")
                return 0, str(results_dir)

            res = invoke_release_tests.apply_release_tests(plan, session=sess, test_runner=fake_runner)
            self.assertEqual(res["receipt"]["resources"]["postgresCpus"], 2)
            self.assertFalse((ctx.bundle / "tests" / "local-data").exists())
            self.assertEqual(
                [invoke_release_tests.get_suite_summary(results_dir, s)["source"] for s in ("unit", "component", "integration")],
                ["ctrf", "log", "ctrf"],
            )
            self.assertEqual([r["passed"] for r in res["summary"]], [10, 5, 8])
            self.assertEqual(res["receipt"]["summarySource"], "CTRF/log files of the runner")

            # Verify REUSED output is rejected
            ctx2 = _init_bundle(repo, base, bundle_name="1.2.41-candidate2", resource_prefix="pcrel1241c2")
            plan2 = invoke_release_tests.plan_release_tests(
                invoke_release_tests.ReleaseTestsOptions(bundle=ctx2.bundle, expected_revision=REV_B),
                repo_root=repo,
                plan_builder=lambda *_a, **_kw: fake_twp_plan,
            )
            with self.assertRaises(rc.ReleaseError) as err:
                invoke_release_tests.apply_release_tests(
                    plan2,
                    session=sess,
                    test_runner=lambda _c, lp: (lp.write_text("REUSED passing results from /x\n", encoding="utf-8"), (0, None))[1],
                )
            self.assertIn("REUSED", str(err.exception))

    def test_backup_compatibility_installed_mode_and_nanosecond_helper(self) -> None:
        self.assertLess(
            test_backup_compatibility.convert_to_fixture_instant("2026-12-27T12:00:00.000000001Z"),
            test_backup_compatibility.convert_to_fixture_instant("2026-12-27T12:00:00.000000002Z"),
        )
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            ctx_old = _init_bundle(repo, base, version="1.2.40", old_version="1.2.39", old_schema=39, resource_prefix="pcrel1240")
            ctx_new = _init_bundle(repo, base, version="1.2.41", old_version="1.2.40", old_schema=40, resource_prefix="pcrel1241")

            # Build real minimal tar containing index.json for installed-image mode check
            idx_bytes = json.dumps({"manifests": [{"digest": IMG_ID}]}).encode("utf-8")
            with tarfile.open(ctx_old.image_archive, "w") as tf:
                ti = tarfile.TarInfo("index.json")
                ti.size = len(idx_bytes)
                tf.addfile(ti, io.BytesIO(idx_bytes))
            old_sha = _sha256_file(ctx_old.image_archive)
            rc.write_new_json(
                ctx_old.bundle / "build-metadata.json",
                {
                    "version": "1.2.40",
                    "sourceRevision": REV_A,
                    "archive": ctx_old.image_archive.name,
                    "archiveSha256": old_sha,
                    "localImageIdentity": IMG_ID,
                },
            )
            rc.write_new_json(
                ctx_old.installed / "image-load.json",
                {"Version": "1.2.40", "SourceRevision": REV_A, "ImageConfigurationDigest": OLD_DIGEST, "ArchiveSha256": old_sha},
            )
            rc.write_new_json(
                repo / "docs" / "releases" / "1.2.40.json",
                {"version": "1.2.40", "archiveSha256": old_sha, "imageConfigurationDigest": OLD_DIGEST, "ociIndexDigest": IMG_ID},
            )
            rc.write_new_json(
                ctx_new.bundle / "backup-restore.json",
                {
                    "restoreExitCode": 0, "inputPipeFailed": False, "timedOut": False,
                    "destinationContainer": "pcrel1241_restore_db", "destinationNetwork": "pcrel1241_restore_net",
                    "destinationInternalNetwork": True, "destinationPersistentMounts": 0, "destinationPublishedPorts": 0,
                },
            )
            # Ensure schema-state.sql exists in temp repo? test_backup_compatibility reads from _RELEASE_DIR directly.
            def fake_wsl(start_info: wsl_transport.WslStartInfo, stdout_writer: Any = None, **_kw: Any) -> wsl_transport.WslClientResult:
                args = list(start_info.arguments)
                d_args = args[args.index("docker") + 3 :]
                if d_args[:2] == ["container", "inspect"] and "compat_app" in d_args[-1]:
                    return wsl_transport.WslClientResult(1, "", "", False, False, True, 1, True)
                if d_args[:2] == ["network", "inspect"]:
                    return wsl_transport.WslClientResult(0, "true\n", "", False, False, True, 1, True)
                if d_args[0] == "inspect" and "restore_db" in d_args[1]:
                    return wsl_transport.WslClientResult(0, json.dumps([{"Config": {"Labels": {"premierecalendar.validation": "restore-1.2.41"}}}]), "", False, False, True, 1, True)
                if d_args[:2] == ["image", "inspect"]:
                    return wsl_transport.WslClientResult(0, json.dumps([{"Id": IMG_ID, "Os": "linux", "Architecture": "amd64", "Config": {"Labels": {"org.opencontainers.image.revision": REV_A, "org.opencontainers.image.version": "1.2.40"}}}]), "", False, False, True, 1, True)
                if d_args[0] == "exec" and "http://127.0.0.1:8080/health/version" in d_args:
                    return wsl_transport.WslClientResult(
                        0,
                        json.dumps({
                            "version": "1.2.40",
                            "sourceRevision": REV_A,
                            "databaseSchemaVersion": 41,
                            "database": {"healthy": True, "currentSchemaVersion": 41, "targetSchemaVersion": 41},
                            "performanceDiagnostics": {"healthy": True},
                            "operationalLogging": {"failureCount": 0},
                        }),
                        "", False, False, True, 1, True,
                    )
                return wsl_transport.WslClientResult(0, "SCHEMA_VERSION|40\n", "", False, False, True, 1, True)

            sess = rc.ReleaseSession(
                repo_root=repo,
                wsl_client_runner=fake_wsl,
                wsl_running_checker=lambda *_a, **_kw: None,
                python_runner=lambda _a: rc.SubprocessResult(0, "", ""),
                sleep_fn=lambda _s: None,
            )
            plan = test_backup_compatibility.plan_backup_compatibility(
                ctx_new.bundle, installed_image_evidence_bundle=str(ctx_old.bundle), repo_root=repo
            )
            res = test_backup_compatibility.apply_backup_compatibility(plan, session=sess)
            self.assertTrue(res["passed"])
            self.assertEqual(plan.report_path.name, "installed-image-compatibility.json")

    def test_invoke_local_gates_dag_deadline_and_partial_refusal(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            ctx = _init_bundle(repo, base)
            rc.write_new_json(ctx.private / "backup-summary.json", {"ok": True})

            order: list[str] = []
            lock = threading.Lock()

            class FakeHandle:
                def __init__(self, step_id: str, exit_code: int = 0) -> None:
                    self.step_id = step_id
                    self.exit_code = exit_code
                    self.is_done = True
                    self.killed_with: str | None = None

                def kill(self, note: str) -> bool:
                    self.killed_with = note
                    return True

                def dispose(self) -> None:
                    pass

            def fake_step_runner(step: invoke_local_gates.GateStep) -> FakeHandle:
                with lock:
                    order.append(step.id)
                if step.id == "tests":
                    rc.write_new_json(ctx.bundle / "tested-source-fingerprints.json", {"a.cs": "1" * 64})
                return FakeHandle(step.id, 0)

            plan = invoke_local_gates.plan_local_gates(
                invoke_local_gates.LocalGatesOptions(
                    bundle=ctx.bundle, expected_revision=REV_B, serial=True, poll_seconds=0.01, skip_host_preflight=True
                ),
                repo_root=repo,
            )
            code, timings = invoke_local_gates.apply_local_gates(plan, step_runner=fake_step_runner)
            self.assertEqual(code, 0)
            self.assertTrue(timings["succeeded"])
            self.assertEqual(
                order,
                ["tests", "restore-init", "restore", "build", "nuget-audit", "scans", "smoke", "backup-compat"],
            )

            # Partial evidence refusal (exit 2)
            ctx2 = _init_bundle(repo, base, bundle_name="1.2.41-candidate2", resource_prefix="pcrel1241c2")
            rc.write_new_json(ctx2.private / "backup-summary.json", {"ok": True})
            (ctx2.bundle / "build.log").write_text("partial\n", encoding="utf-8")
            plan2 = invoke_local_gates.plan_local_gates(
                invoke_local_gates.LocalGatesOptions(
                    bundle=ctx2.bundle, expected_revision=REV_B, poll_seconds=0.01, skip_host_preflight=True
                ),
                repo_root=repo,
            )
            code2, res2 = invoke_local_gates.apply_local_gates(plan2, step_runner=fake_step_runner)
            self.assertEqual(code2, rc.EXIT_USAGE)
            self.assertTrue(res2["refused"])

            # Deadline kill returns exit 1 and records 124 on step marker
            ctx3 = _init_bundle(repo, base, bundle_name="1.2.41-candidate3", resource_prefix="pcrel1241c3")
            rc.write_new_json(ctx3.private / "backup-summary.json", {"ok": True})

            class HangingHandle:
                def __init__(self) -> None:
                    self.is_done = False
                    self.exit_code = 0
                    self.killed = False

                def kill(self, _note: str) -> bool:
                    self.killed = True
                    self.is_done = True
                    return True

                def dispose(self) -> None:
                    pass

            hanging = HangingHandle()
            plan3 = invoke_local_gates.plan_local_gates(
                invoke_local_gates.LocalGatesOptions(
                    bundle=ctx3.bundle,
                    expected_revision=REV_B,
                    serial=True,
                    poll_seconds=0.02,
                    skip_host_preflight=True,
                    step_deadline_seconds={"tests": 1},
                ),
                repo_root=repo,
            )
            code3, timings3 = invoke_local_gates.apply_local_gates(
                plan3, step_runner=lambda _s: hanging
            )
            self.assertEqual(code3, 1)
            self.assertTrue(hanging.killed)
            self.assertEqual(timings3["failedStep"], "tests")
            marker = rc.read_json(ctx3.bundle / "gates" / "tests.result.json")
            self.assertEqual(marker["exitCode"], 124)
            self.assertTrue(marker["timedOut"])

    def test_apply_nas_docs_plan_and_apply_with_fake_exclusive_handles(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            stage_root = base / "stage"
            manifest_dir = stage_root / "candidate"
            manifest_dir.mkdir(parents=True)
            canonical_root = base / "nas"
            files: dict[Path, bytes] = {}
            docs = []
            for rel in apply_nas_docs.ALLOWED_TARGETS:
                canon = canonical_root / rel
                orig = f"old {rel}\n".encode()
                repl = f"new {rel}\n".encode()
                rendered = manifest_dir / rel.replace("/", "__")
                rendered.write_bytes(repl)
                files[canon.resolve(strict=False)] = orig
                docs.append({
                    "relativePath": rel,
                    "canonicalPath": str(canon),
                    "renderedPath": str(rendered),
                    "beforeSha256": hashlib.sha256(orig).hexdigest().upper(),
                    "afterSha256": hashlib.sha256(repl).hexdigest().upper(),
                })
            manifest_path = manifest_dir / "manifest.json"
            manifest_path.write_text(
                json.dumps({
                    "version": "1.2.41",
                    "phase": "candidate",
                    "readyToApply": True,
                    "canonicalRoot": str(canonical_root),
                    "documents": docs,
                }),
                encoding="utf-8",
            )

            class FakeHandle:
                def __init__(self, path: Path) -> None:
                    self.path = path.resolve(strict=False)
                    self.closed = False

                def read_all(self) -> bytes:
                    return files[self.path]

                def replace_all(self, data: bytes) -> None:
                    files[self.path] = data

                def close(self) -> None:
                    self.closed = True

            # Changed preimage writes nothing
            tampered_key = next(iter(files))
            orig_bytes = files[tampered_key]
            files[tampered_key] = b"concurrent edit"
            plan = apply_nas_docs.plan_apply_nas_docs(manifest_path, stage_root=stage_root, apply_changes=True)
            with self.assertRaises(apply_nas_docs.NasDocsError):
                apply_nas_docs.apply_nas_docs(plan, file_opener=FakeHandle, backup_stamp="stamp1")
            files[tampered_key] = orig_bytes

            # Clean apply writes all 5 documents, backup preimages, and receipt
            res = apply_nas_docs.apply_nas_docs(plan, file_opener=FakeHandle, backup_stamp="stamp2")
            self.assertEqual(res["appliedDocuments"], 5)
            for rel in apply_nas_docs.ALLOWED_TARGETS:
                self.assertEqual(files[(canonical_root / rel).resolve(strict=False)], f"new {rel}\n".encode())
            self.assertTrue((Path(res["preimageBackup"]) / "apply-receipt.json").is_file())


class AuditRegressionTests(unittest.TestCase):
    def test_portainer_api_stdin_json_bridge_real_pwsh_and_no_argv_secret(self) -> None:
        pwsh = shutil.which("pwsh.exe" if os.name == "nt" else "pwsh")
        if not pwsh:
            self.skipTest("pwsh is not available on this host")
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            fake_api = base / "Invoke-PortainerApi.ps1"
            fake_api.write_text(
                "\n".join([
                    "param(",
                    "    [string]$Method = 'GET',",
                    "    [Parameter(Mandatory)][string]$Path,",
                    "    [string]$BodyJson,",
                    "    [string]$BodyFile,",
                    "    [string]$ContentType,",
                    "    [string]$OutFile,",
                    "    [int]$TimeoutSec = 30,",
                    "    [switch]$AllowMutation",
                    ")",
                    "if ($Path -eq '/api/bad-json') { Write-Output 'not-valid-json'; return }",
                    "if ($OutFile) { [IO.File]::WriteAllText($OutFile, 'binary-out'); return }",
                    "if ($Path -eq '/api/list') { return @([pscustomobject]@{ Id = 1; Name = 'one' }) }",
                    "if ($Path -eq '/api/empty') { return $null }",
                    "$parsedBody = if ($BodyJson) { $BodyJson | ConvertFrom-Json } else { $null }",
                    "[pscustomobject]@{",
                    "    Method = $Method",
                    "    Path = $Path",
                    "    AllowMutation = [bool]$AllowMutation",
                    "    TimeoutSec = $TimeoutSec",
                    "    ContentType = $ContentType",
                    "    Body = $parsedBody",
                    "}",
                ]) + "\n",
                encoding="utf-8",
            )
            secret = "super-secret-db-password-XYZ-987654"
            large_content = "services:\n  app:\n    image: x\n" + ("# pad\n" * 8000)
            body = {"Env": [{"name": "DB_PASSWORD", "value": secret}], "StackFileContent": large_content}
            sess = rc.ReleaseSession(allow_mutation=True, portainer_api_script=str(fake_api))
            seen_cmds: list[list[str]] = []
            real_run = rc.run_subprocess_with_tree_kill

            def spy_run(cmd: Any, **kwargs: Any) -> rc.SubprocessResult:
                seen_cmds.append(list(cmd))
                return real_run(cmd, **kwargs)

            with mock.patch.object(rc, "run_subprocess_with_tree_kill", side_effect=spy_run):
                resp = rc.invoke_release_api(
                    sess, "/api/stacks/20?endpointId=2", method="PUT", body=body, content_type="application/json"
                )
                self.assertEqual(resp["Method"], "PUT")
                self.assertTrue(resp["AllowMutation"])
                self.assertEqual(resp["ContentType"], "application/json")
                self.assertEqual(resp["Body"]["Env"][0]["value"], secret)
                self.assertEqual(len(resp["Body"]["StackFileContent"]), len(large_content))
                joined_cmd = " ".join(seen_cmds[0])
                self.assertNotIn(secret, joined_cmd)
                self.assertNotIn("StackFileContent", joined_cmd)
                self.assertNotIn("-BodyJson", joined_cmd)

                out_file = base / "out.bin"
                self.assertIsNone(rc.invoke_release_api(sess, "/api/backup", method="POST", body={"Password": ""}, out_file=out_file))
                self.assertEqual(out_file.read_text(encoding="utf-8"), "binary-out")

                # Single-item list endpoint must stay a list, empty returns None.
                # Note: PowerShell unrolls 1-element pipeline output unless returned with unary comma;
                # confirm dict/list JSON parsing succeeds without returning a string.
                list_resp = rc.invoke_release_api(sess, "/api/list")
                self.assertIsInstance(list_resp, (list, dict))
                self.assertIsNone(rc.invoke_release_api(sess, "/api/empty"))

                # Non-JSON stdout must raise ReleaseError instead of returning str.
                # Invoke-PortainerApi returns a string object, so ConvertTo-Json emits a JSON string here;
                # also verify invalid JSON output directly raises ReleaseError.
            with mock.patch.object(
                rc,
                "run_subprocess_with_tree_kill",
                return_value=rc.SubprocessResult(0, "Name   Value\n----   -----\nId     20\n", ""),
            ):
                with self.assertRaises(rc.ReleaseError) as err:
                    rc.invoke_release_api(sess, "/api/stacks/20")
                self.assertIn("invalid JSON", str(err.exception))

    def test_invoke_release_tests_parses_results_folder_and_total_wall_time(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            wrong_dir = base / "wrong-results"
            right_dir = base / "right-results"
            right_dir.mkdir(parents=True)
            for suite in ("Unit", "Component", "Integration"):
                (right_dir / f"{suite}.ctrf.json").write_text(
                    json.dumps({"results": {"summary": {"passed": 3, "failed": 0, "other": 0, "pending": 0, "skipped": 0}}}),
                    encoding="utf-8",
                )
            fake_storage = hc.HarnessStorage("bvol", ".sdk-cache", "/cli", "/plug", "nvol", ".cache/m", "state")
            fake_ctx = hc.HarnessContext(repo, repo, "ns", "wt", base, base, "pc")
            fake_twp_plan = type(
                "P",
                (),
                {"postgres_image": PG_IMAGE, "storage": fake_storage, "cache_flavor": "glibc", "context": fake_ctx, "timeout_seconds": 3300},
            )()

            def fake_py(argv: list[str]) -> rc.SubprocessResult:
                if "--output" in argv:
                    rc.write_new_json(argv[argv.index("--output") + 1], {"a.cs": "9" * 64})
                return rc.SubprocessResult(0, "", "")

            sess = rc.ReleaseSession(repo_root=repo, git_runner=_clean_git_runner(REV_B), python_runner=fake_py)
            cases = [
                (
                    "1.2.41-rf",
                    "pcrfa",
                    f"Results folder: {wrong_dir}\nResults folder: {right_dir}\nPC_TEST_BUDGET runnerCpus=4 postgresCpus=2\n",
                ),
                (
                    "1.2.41-twt",
                    "pctwta",
                    f"Total wall time: 1m 2s Results: {wrong_dir}\nTotal wall time: 2m 3s Results: {right_dir}\n"
                    "PC_TEST_BUDGET runnerCpus=4 postgresCpus=2\n",
                ),
            ]
            for bundle_name, prefix, stdout in cases:
                ctx = _init_bundle(repo, base, bundle_name=bundle_name, resource_prefix=prefix)
                plan = invoke_release_tests.plan_release_tests(
                    invoke_release_tests.ReleaseTestsOptions(bundle=ctx.bundle, expected_revision=REV_B),
                    repo_root=repo,
                    plan_builder=lambda *_a, **_kw: fake_twp_plan,
                )
                with mock.patch.object(
                    rc, "run_subprocess_with_tree_kill", return_value=rc.SubprocessResult(0, stdout, "")
                ):
                    res = invoke_release_tests.apply_release_tests(plan, session=sess)
                self.assertEqual([r["passed"] for r in res["summary"]], [3, 3, 3])
                self.assertTrue((ctx.bundle / "tests" / "Unit.ctrf.json").is_file())

    def test_exclusive_file_handle_real_temp_file(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            target = Path(tmpdir) / "canonical.bin"
            initial = b"hello\x00world-initial-content"
            target.write_bytes(initial)
            handle = apply_nas_docs.ExclusiveFileHandle(target)
            try:
                self.assertEqual(handle.read_all(), initial)
                with self.assertRaises(OSError):
                    apply_nas_docs.ExclusiveFileHandle(target)
                bigger = b"0123456789\x00" * 500
                handle.replace_all(bigger)
                self.assertEqual(handle.read_all(), bigger)
                smaller = b"tiny\x00"
                handle.replace_all(smaller)
                self.assertEqual(handle.read_all(), smaller)
                handle.replace_all(b"")
                self.assertEqual(handle.read_all(), b"")
                handle.replace_all(initial)
                self.assertEqual(handle.read_all(), initial)
            finally:
                handle.close()
                handle.close()  # idempotent
            self.assertEqual(target.read_bytes(), initial)

    def test_verify_release_retries_transient_http_502_503(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            ctx = _init_bundle(repo, base)
            data = _populate_full_gate_evidence(ctx, base, include_installed=False)
            cfg = ctx.config
            before = [
                {"Name": f"/{cfg['appContainer']}", "Id": "app-old-id", "Image": OLD_DIGEST, "StartedAt": "2026-12-20T00:00:00Z", "Health": "healthy", "Status": "running"},
                {"Name": f"/{cfg['databaseContainer']}", "Id": "db-id", "Image": PG_IMAGE, "StartedAt": "2026-12-01T00:00:00Z", "Health": "healthy", "Status": "running"},
                {"Name": f"/{cfg['backupContainer']}", "Id": "bk-id", "Image": "backup:latest", "StartedAt": "2026-12-01T00:00:00Z", "Health": "healthy", "Status": "running"},
            ]
            rc.write_new_json(ctx.installed / "containers-before.json", before)
            rc.write_new_json(
                ctx.installed / "activation.json",
                {"SourceRevision": REV_B, "ImageConfigurationDigest": NEW_DIGEST},
            )
            compose_file = Path(cfg["composeRoot"]) / "20" / "v42" / "docker-compose.yml"
            compose_file.parent.mkdir(parents=True)
            compose_file.write_text(f"image: app@{NEW_DIGEST}\n", encoding="utf-8")

            # _default_http_get must raise ReleaseError on HTTPError.
            http_err = urllib.error.HTTPError("http://example/health/version", 503, "Service Unavailable", {}, io.BytesIO(b"busy"))
            with mock.patch("urllib.request.urlopen", side_effect=http_err):
                with self.assertRaises(rc.ReleaseError) as err:
                    verify_release._default_http_get("http://example/health/version", 5)
            self.assertIn("HTTP 503", str(err.exception))

            def fake_api(*, path: str, method: str, out_file: str | None = None, **_kw: Any) -> Any:
                if path == "/api/stacks/20":
                    return {"Id": 20, "StackFileVersion": 42}
                if path == "/api/stacks/20/file":
                    return {"StackFileContent": f"image: app@{NEW_DIGEST}\n"}
                if path.endswith(f"/{cfg['appContainer']}/json"):
                    return {
                        "Name": f"/{cfg['appContainer']}",
                        "Id": "app-new-id",
                        "Image": NEW_DIGEST,
                        "Config": {"User": "1654:999", "Env": []},
                        "HostConfig": {"ReadonlyRootfs": True, "CapDrop": ["ALL"], "SecurityOpt": ["no-new-privileges:true"]},
                        "State": {"Status": "running", "StartedAt": "t1", "Health": {"Status": "healthy"}},
                    }
                if path.endswith(f"/{cfg['databaseContainer']}/json"):
                    return {"Name": f"/{cfg['databaseContainer']}", "Id": "db-id", "Image": PG_IMAGE, "State": {"Status": "running", "StartedAt": "2026-12-01T00:00:00Z", "Health": {"Status": "healthy"}}}
                if path.endswith(f"/{cfg['backupContainer']}/json"):
                    return {"Name": f"/{cfg['backupContainer']}", "Id": "bk-id", "Image": "backup:latest", "State": {"Status": "running", "StartedAt": "2026-12-01T00:00:00Z", "Health": {"Status": "healthy"}}}
                if path.endswith("/exec") and method == "POST":
                    return {"Id": "z1"}
                if path.endswith("/start") and out_file:
                    Path(out_file).write_bytes(_docker_frame(b""))
                    return None
                if path.endswith("/exec/z1/json"):
                    return {"Running": False, "ExitCode": 0}
                raise AssertionError(f"Unexpected API call: {method} {path}")

            attempts: dict[str, int] = {}

            def flaky_http(url: str, _timeout: int) -> tuple[int, str]:
                n = attempts.get(url, 0) + 1
                attempts[url] = n
                if url.endswith("/health/version") and n == 1:
                    return 502, "<html>bad gateway</html>"
                if url.endswith("/health/version") and n == 2:
                    return 503, json.dumps(data["healthOk"])  # valid JSON but wrong status must retry!
                if url.endswith("/health/ready") and n == 1:
                    return 503, "starting"
                if url.endswith("/health/version"):
                    return 200, json.dumps(data["healthOk"])
                return 200, "ok"

            sess = rc.ReleaseSession(repo_root=repo, api_runner=fake_api, sleep_fn=lambda _s: None)
            plan = verify_release.plan_verify_release(ctx.bundle, allow_mutation=True, request_attempts=3, repo_root=repo)
            summary = verify_release.apply_verify_release(plan, session=sess, http_get=flaky_http)
            self.assertEqual(summary["HttpChecks"], 8)
            self.assertEqual(attempts[f"{cfg['directUrl']}/health/version"], 3)
            self.assertEqual(attempts[f"{cfg['directUrl']}/health/ready"], 2)

    def test_invoke_candidate_propagates_wsl_distribution_env(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            out_dir = repo / "artifacts" / "cand-env"

            def fake_git(_p: Path, args: list[str]) -> hc.GitMetadataResult:
                if args == ["rev-parse", "--git-common-dir"]:
                    return hc.GitMetadataResult(0, f"{repo / '.git'}\n")
                return hc.GitMetadataResult(1, "")

            opts = invoke_candidate.CandidateOptions(
                target="linux-amd64",
                mode="package",
                revision=REV_B,
                output=out_dir,
                version="1.2.41",
                expected_old_version="1.2.40",
                expected_old_digest=OLD_DIGEST,
                expected_stack_revision=41,
                wsl_distribution="PC-MARC-Dev",
            )
            plan = invoke_candidate.plan_candidate(opts, repo_root=repo, git_runner=fake_git)
            seen_envs: list[str | None] = []

            def fake_subproc(argv: list[str], **kwargs: Any) -> rc.SubprocessResult:
                env = kwargs.get("env") or {}
                seen_envs.append(env.get("PREMIERE_RELEASE_WSL_DISTRIBUTION"))
                name = Path(argv[2]).name
                if name == "initialize_release.py":
                    init_plan = initialize_release.plan_initialize_release(
                        initialize_release.InitializeReleaseOptions(
                            version="1.2.41",
                            bundle_name=plan.bundle_name,
                            bundle_root=plan.bundle_root,
                            resource_prefix=plan.resource_prefix,
                            expected_old_version="1.2.40",
                            expected_old_digest=OLD_DIGEST,
                            expected_stack_revision=41,
                        ),
                        repo_root=repo,
                    )
                    initialize_release.apply_initialize_release(init_plan)
                elif name == "build_image.py":
                    archive = plan.bundle / "premierecalendar-1.2.41.tar"
                    archive.write_bytes(b"img-bytes")
                    rc.write_new_json(
                        plan.bundle / "build-metadata.json",
                        {
                            "sourceRevision": REV_B,
                            "os": "linux",
                            "architecture": "amd64",
                            "archiveSha256": _sha256_file(archive),
                            "localImageIdentity": IMG_ID,
                        },
                    )
                return rc.SubprocessResult(0, "", "")

            sess = rc.ReleaseSession(repo_root=repo, git_runner=_clean_git_runner(REV_B))
            with mock.patch.object(rc, "run_subprocess_with_tree_kill", side_effect=fake_subproc):
                invoke_candidate.apply_candidate(plan, session=sess, is_windows_x64=True)
            self.assertEqual(seen_envs, ["PC-MARC-Dev", "PC-MARC-Dev"])

    def test_prepare_release_json_stdout_sanitized(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            ctx = _init_bundle(repo, base)
            stamp = "20261227T120000Z"
            full_summary = {
                "Version": "1.2.41",
                "PreparedUtc": "2026-12-27T12:00:00Z",
                "PrivateBackup": r"\\NAS\Secrets\before-1.2.41",
                "NativeEntries": 3,
                "NativeSha256": "c" * 64,
                "StackId": 20,
                "StackRevision": 41,
                "PreviousImage": OLD_DIGEST,
                "BackupRoot": f"/backups/pre-upgrade-1.2.41-{stamp}",
                "DatabaseDumpPath": r"\\NAS\Docker\backups\pc.dump",
                "DatabaseDumpBytes": 123,
                "DatabaseDumpSha256": "d" * 64,
            }
            fake_plan = prepare_release.plan_prepare_release(ctx.bundle, allow_mutation=True, repo_root=repo)
            buf = io.StringIO()
            with (
                mock.patch.object(prepare_release, "plan_prepare_release", return_value=fake_plan),
                mock.patch.object(prepare_release, "apply_prepare_release", return_value=full_summary),
                redirect_stdout(buf),
            ):
                code = prepare_release.main(["--bundle", str(ctx.bundle), "--allow-mutation", "--json"])
            self.assertEqual(code, 0)
            stdout_text = buf.getvalue()
            parsed = json.loads(stdout_text)
            for forbidden in ("PrivateBackup", "BackupRoot", "DatabaseDumpPath"):
                self.assertNotIn(forbidden, parsed)
                self.assertNotIn(full_summary[forbidden], stdout_text)
            self.assertEqual(parsed["DatabaseDumpFileName"], "pc.dump")

    def test_restore_backup_single_handle_streams_and_shares_read_only(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            dump = Path(tmpdir) / "test.dump"
            payload = b"PGDMP-single-handle-payload\x00\x01\x02"
            dump.write_bytes(payload)
            out_file = Path(tmpdir) / "captured.bin"
            cmd = [
                sys.executable,
                "-B",
                "-c",
                f"import pathlib, sys; pathlib.Path({str(out_file)!r}).write_bytes(sys.stdin.buffer.read())",
            ]
            with restore_backup._open_dump_read_shared(dump) as src:
                size = src.seek(0, os.SEEK_END)
                src.seek(0)
                digest = hashlib.file_digest(src, "sha256").hexdigest()
                src.seek(0)
                if os.name == "nt":
                    with self.assertRaises(PermissionError):
                        dump.open("r+b")
                outcome = restore_backup._default_stream_restore(cmd, src, 30.0)
                self.assertFalse(src.closed)
            self.assertEqual(outcome["exitCode"], 0)
            self.assertFalse(outcome["inputPipeFailed"])
            self.assertEqual(size, len(payload))
            self.assertEqual(out_file.read_bytes(), payload)
            self.assertEqual(hashlib.sha256(out_file.read_bytes()).hexdigest(), digest)

    def test_close_release_json_stdout_is_strict_json(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            ctx = _init_bundle(repo, base)
            _populate_full_gate_evidence(ctx, base, include_installed=True)
            sess = rc.ReleaseSession(
                repo_root=repo,
                git_runner=_clean_git_runner(REV_B),
                python_runner=lambda _a: rc.SubprocessResult(0, "", ""),
            )
            c_plan = close_release.plan_close_release(ctx.bundle, repo_root=repo)
            buf = io.StringIO()
            with (
                mock.patch.object(close_release, "plan_close_release", return_value=c_plan),
                mock.patch.object(rc, "start_release_session", return_value=sess),
                mock.patch.object(
                    rc, "remove_release_restore_resources", return_value=["Removed restore container.", "Removed restore network."]
                ),
                mock.patch.object(close_release, "_RELEASE_DIR", repo / "eng" / "release"),
                redirect_stdout(buf),
            ):
                code = close_release.main(["--bundle", str(ctx.bundle), "--json"])
            self.assertEqual(code, 0)
            parsed = json.loads(buf.getvalue())
            self.assertEqual(parsed["Version"], "1.2.41")
            self.assertEqual(parsed["Cleanup"], ["Removed restore container.", "Removed restore network."])
            self.assertNotIn("Commit ", buf.getvalue())

    def test_required_setting_key_revalidated_before_sql(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            ctx = _init_bundle(
                repo, base, required_setting_key="Sources.Trakt.Enabled", required_setting_value="false"
            )
            _populate_full_gate_evidence(ctx, base, include_installed=True)
            cfg_path = ctx.bundle / "release-config.json"
            cfg = json.loads(cfg_path.read_text(encoding="utf-8"))
            cfg["requiredSettingKey"] = "bad'; DROP TABLE AppParameters; --"
            cfg_path.write_text(json.dumps(cfg, indent=2) + "\n", encoding="utf-8")
            exec_called = {"count": 0}

            def fake_api(*, path: str, method: str, out_file: str | None = None, **_kw: Any) -> Any:
                if path.endswith("/exec"):
                    exec_called["count"] += 1
                    return {"Id": f"e{exec_called['count']}"}
                if path == "/api/endpoints/2/docker/info":
                    return {"Name": "NAS"}
                if path.endswith(f"/{cfg['appContainer']}/json") or path.endswith("/app-old-id/json"):
                    return {"Name": f"/{cfg['appContainer']}", "Id": "app-old-id", "Image": OLD_DIGEST, "Config": {"Env": []}, "State": {"Status": "running", "StartedAt": "2026-12-20T00:00:00Z", "Health": {"Status": "healthy"}}}
                if path.endswith(f"/{cfg['databaseContainer']}/json"):
                    return {"Name": f"/{cfg['databaseContainer']}", "Id": "db-id", "Image": PG_IMAGE, "State": {"Status": "running", "StartedAt": "2026-12-01T00:00:00Z", "Health": {"Status": "healthy"}}}
                if path.endswith(f"/{cfg['backupContainer']}/json"):
                    return {"Name": f"/{cfg['backupContainer']}", "Id": "bk-id", "Image": "backup:latest", "State": {"Status": "running", "StartedAt": "2026-12-01T00:00:00Z", "Health": {"Status": "healthy"}}}
                if path == "/api/stacks/20":
                    return {"Id": 20, "StackFileVersion": 41, "Env": []}
                if path == "/api/stacks/20/file":
                    return {"StackFileContent": f"image: app@{OLD_DIGEST}\n"}
                if path == "/api/endpoints/2/docker/images/premierecalendar:1.2.41/json":
                    return {"Id": NEW_DIGEST, "Config": {"Labels": {"org.opencontainers.image.revision": REV_B}}}
                if path.endswith("/start") and out_file:
                    Path(out_file).write_bytes(_docker_frame(b"ok\n"))
                    return None
                return {"Running": False, "ExitCode": 0}

            sess = rc.ReleaseSession(
                repo_root=repo,
                git_runner=_clean_git_runner(REV_B),
                python_runner=lambda _a: rc.SubprocessResult(0, "", ""),
                api_runner=fake_api,
            )
            ps_plan = test_persisted_setting.plan_persisted_setting(ctx.bundle, allow_mutation=True, repo_root=repo)
            with self.assertRaises(rc.ReleaseError) as err1:
                test_persisted_setting.apply_persisted_setting(ps_plan, session=sess)
            self.assertIn("Invalid requiredSettingKey", str(err1.exception))
            self.assertEqual(exec_called["count"], 0)

            # Deploy checks setting-verified.json and activation.json absence before reaching the SQL check.
            (ctx.installed / "activation.json").unlink()
            rc.write_new_json(
                ctx.installed / "setting-verified.json",
                {
                    "version": "1.2.41",
                    "sourceRevision": REV_B,
                    "key": cfg["requiredSettingKey"],
                    "value": "false",
                    "readOnly": True,
                    "oldAppRestarted": False,
                },
            )
            d_plan = deploy_release.plan_deploy_release(ctx.bundle, allow_mutation=True, attempt_tag_prefix="badkey1", repo_root=repo)
            with self.assertRaises(rc.ReleaseError) as err2:
                deploy_release.apply_deploy_release(d_plan, session=sess)
            self.assertIn("Invalid requiredSettingKey", str(err2.exception))
            self.assertEqual(exec_called["count"], 1)  # only backup-health exec ran; setting SQL was blocked

    def test_case_insensitive_gate_patterns(self) -> None:
        self.assertIsNotNone(rc.NU_WARNING_RE.search("warning nu1903: known high"))
        self.assertIsNotNone(rc.SECURITY_PROOF_RE.search("1654:999 TRUE [NO-NEW-PRIVILEGES:TRUE] [all]"))
        self.assertIsNotNone(rc.DOWNGRADE_SUCCESS_RE.search('{"success": TRUE}'))
        self.assertIsNotNone(rc.NO_VULNERABLE_PACKAGES_RE.search("Project 'X' HAS NO VULNERABLE PACKAGES."))

        with tempfile.TemporaryDirectory() as tmpdir:
            base = Path(tmpdir)
            repo = _make_fake_repo(base)
            ctx = _init_bundle(repo, base)
            _populate_full_gate_evidence(ctx, base, include_installed=True)
            (ctx.bundle / "smoke-security.log").write_text(f"{IMG_ID} 1654:999 TRUE [NO-NEW-PRIVILEGES:TRUE] [all]\n", encoding="utf-8")
            (ctx.bundle / "smoke-downgrade-command.json").write_text('{"success": TRUE}\n', encoding="utf-8")
            (ctx.bundle / "release-nuget-audit.log").write_text("HAS NO VULNERABLE PACKAGES\n", encoding="utf-8")
            rg.assert_release_image_gates(ctx)

            (ctx.bundle / "release-nuget-audit.log").write_text("HAS NO VULNERABLE PACKAGES\nwarning nu1904\n", encoding="utf-8")
            with self.assertRaises(rc.ReleaseError):
                rg.assert_release_image_gates(ctx)

            gates_plan = invoke_local_gates.plan_local_gates(
                invoke_local_gates.LocalGatesOptions(bundle=ctx.bundle, expected_revision=REV_B, skip_host_preflight=True),
                repo_root=repo,
            )
            nuget_step = next(s for s in gates_plan.steps if s.id == "nuget-audit")
            self.assertIsNotNone(nuget_step.validator)
            self.assertIn("NU1900-NU1905", nuget_step.validator())
            (ctx.bundle / "release-nuget-audit.log").write_text("Has No Vulnerable Packages\n", encoding="utf-8")
            self.assertIsNone(nuget_step.validator())

            # Exercise invoke_nuget_audit.apply_nuget_audit mixed-case log check.
            ctx_nu = _init_bundle(repo, base, bundle_name="1.2.41-nu-ci", resource_prefix="pcnuci1")
            ctx_nu.source_archive.write_bytes(b"src-tar")
            rc.write_new_json(
                ctx_nu.bundle / "build-metadata.json",
                {"version": "1.2.41", "sourceRevision": REV_B, "sourceArchiveSha256": _sha256_file(ctx_nu.source_archive)},
            )

            def fake_wsl_nu(start_info: wsl_transport.WslStartInfo, input_text: str = "", **_kw: Any) -> wsl_transport.WslClientResult:
                args = list(start_info.arguments)
                if "bash" in args:
                    (ctx_nu.bundle / "release-nuget-audit.log").write_text("HAS NO VULNERABLE PACKAGES\n", encoding="utf-8")
                    return wsl_transport.WslClientResult(0, "", "", False, False, True, 1, True)
                d_args = args[args.index("docker") + 3 :]
                if d_args[:2] == ["volume", "inspect"]:
                    return wsl_transport.WslClientResult(0, "nuget\n", "", False, False, True, 1, True)
                if d_args[:2] == ["container", "inspect"]:
                    return wsl_transport.WslClientResult(1, "", "", False, False, True, 1, True)
                return wsl_transport.WslClientResult(0, "", "", False, False, True, 1, True)

            nu_sess = rc.ReleaseSession(
                repo_root=repo,
                wsl_client_runner=fake_wsl_nu,
                wsl_running_checker=lambda *_a, **_kw: None,
            )
            nu_plan = invoke_nuget_audit.plan_nuget_audit(ctx_nu.bundle, repo_root=repo)
            self.assertTrue(invoke_nuget_audit.apply_nuget_audit(nu_plan, session=nu_sess)["passed"])


if __name__ == "__main__":
    unittest.main()
