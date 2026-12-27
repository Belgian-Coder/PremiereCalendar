"""Unit tests for historical existing-restored-fixture compatibility and production guards.

Python migration of tests/ExistingRestoreFixture.Tests.ps1 covering:
- Historical mode dry-run/plan (zero external calls, no evidence written)
- Historical mode execution, report bindings, production gate rejection, immutable bindings, cleanup
- All 16 tamper/continuity mutations
- Startup-failure diagnostic non-collision with canonical diagnostics
- Default canonical compatibility mode (no empty read-only override token)
- Production same-backup binding rejection and deploy_release.py backup freshness guard

All external Docker, SQL, and comparison subprocess boundaries are doubled in-memory.
"""

from __future__ import annotations

import hashlib
import io
import json
import os
import shutil
import stat
import sys
import tempfile
import unittest
from contextlib import redirect_stdout
from dataclasses import dataclass, field
from datetime import UTC, datetime, timedelta
from pathlib import Path
from typing import Any
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parents[1]
RELEASE_DIR = REPO_ROOT / "eng" / "release"
ENG_DIR = REPO_ROOT / "eng"
for _path in (str(RELEASE_DIR), str(ENG_DIR)):
    if _path not in sys.path:
        sys.path.insert(0, _path)

import deploy_release as dr  # noqa: E402
import release_common as rc  # noqa: E402
import release_gates as rg  # noqa: E402
import test_backup_compatibility as tbc  # noqa: E402
import wsl_transport  # noqa: E402

ALL_MUTATIONS: tuple[str, ...] = (
    "missing",
    "replacement",
    "restart",
    "network-recreated",
    "paused",
    "persistent",
    "snapshot",
    "restart-after-attach",
    "hash",
    "receipt-binding",
    "phase-tamper",
    "terminal-tamper",
    "dump-binding",
    "failed-anchor",
    "candidate-image",
    "candidate-health",
)

PG_IMAGE = "postgres:fixture@sha256:" + ("b" * 64)
CANDIDATE_IMAGE_ID = "sha256:" + ("a" * 64)
PG_IMAGE_ID = "sha256:" + ("b" * 64)
DB_ID = "d" * 64
NET_ID = "e" * 64
CANDIDATE_ID = "c" * 64
DUMP_SHA = "f" * 64
OLD_REV = "1" * 40
NEW_REV = "2" * 40


def _remove_readonly(func: Any, path: str, _exc: BaseException) -> None:
    os.chmod(path, stat.S_IWRITE)
    func(path)


def _write_json(path: Path, value: Any) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value, indent=2) + "\n", encoding="utf-8", newline="\n")


def _sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest().lower()


def _extract_docker_args(words: tuple[str, ...]) -> list[str]:
    idx = words.index("docker")
    if words[idx + 1] != "--host" or words[idx + 2] != "unix:///var/run/docker.sock":
        raise AssertionError(f"Docker invocation missing explicit socket: {words}")
    return list(words[idx + 3 :])


@dataclass
class _FixtureDouble:
    old: Path
    new: Path
    descriptor: Path
    db: str
    network: str
    owner: str
    snapshot: str
    default: bool
    mutation: str = ""
    calls: list[list[str]] = field(default_factory=list)
    sql_calls: int = 0
    attached: bool = False

    def make_session(self) -> rc.ReleaseSession:
        def running_checker(_distro: str, **_kwargs: Any) -> None:
            return None

        def wsl_client(
            start_info: wsl_transport.WslStartInfo,
            input_text: str = "",
            timeout_seconds: float = 60.0,  # noqa: ARG001
            capture_output: bool = False,  # noqa: ARG001
            stdout_writer: Any = None,
            stderr_writer: Any = None,
        ) -> wsl_transport.WslClientResult:
            args = _extract_docker_args(start_info.arguments)
            self.calls.append(args)
            exit_code, out_text = self._handle_docker(args, input_text)
            if stdout_writer is not None and out_text:
                stdout_writer.write(out_text)
            return wsl_transport.WslClientResult(
                exit_code=exit_code,
                output=out_text,
                stderr="",
                timed_out=False,
                input_failed=False,
                output_drained=True,
                client_pid=1001,
                client_exited=True,
            )

        def python_runner(args: list[str]) -> rc.SubprocessResult:
            self.calls.append(list(args))
            out_idx = args.index("--output") + 1
            out_path = Path(args[out_idx])
            _write_json(
                out_path,
                {
                    "allChecksPass": True,
                    "checks": {"preserved": True},
                    "beforeSchemaVersion": 5,
                    "afterSchemaVersion": 6,
                    "backupSha256": DUMP_SHA,
                    "backupBytes": 1234,
                },
            )
            return rc.SubprocessResult(returncode=0, stdout="", stderr="")

        return rc.ReleaseSession(
            repo_root=REPO_ROOT,
            wsl_client_runner=wsl_client,
            wsl_running_checker=running_checker,
            python_runner=python_runner,
            sleep_fn=lambda _s: None,
        )

    def _handle_docker(self, args: list[str], input_text: str) -> tuple[int, str]:
        if args == ["info"]:
            return 0, "{}\n"
        if args[0] == "container" and args[1] == "inspect" and "--format" not in args:
            present = args[2] == self.db and self.mutation != "missing"
            return (0 if present else 1), ""
        if args[0] == "rm":
            self.attached = False
            return 0, ""
        if args[0] == "network" and args[1] == "inspect" and "{{.Internal}}" in args:
            return 0, "true\n"
        if args[0] == "inspect" and args[1] == self.db:
            payload = [{"Config": {"Labels": {"premierecalendar.validation": self.owner}}}]
            return 0, json.dumps(payload) + "\n"
        if args[0] == "image" and args[1] == "inspect" and args[2] == CANDIDATE_IMAGE_ID:
            revision = OLD_REV if self.mutation == "candidate-image" else NEW_REV
            payload = [
                {
                    "Id": CANDIDATE_IMAGE_ID,
                    "Os": "linux",
                    "Architecture": "amd64",
                    "Config": {
                        "Labels": {
                            "org.opencontainers.image.revision": revision,
                            "org.opencontainers.image.version": "2.0.0",
                        }
                    },
                }
            ]
            return 0, json.dumps(payload) + "\n"
        if args[0] in ("container", "network", "image") and "--format" in args:
            members: dict[str, Any] = {DB_ID: {"Name": self.db}}
            if self.attached:
                members[CANDIDATE_ID] = {"Name": "candidate-random_compat_app"}
            restarted = self.mutation == "restart" or (self.mutation == "restart-after-attach" and self.attached)
            started = "2026-01-01T01:00:00.000000001Z" if restarted else "2026-01-01T00:30:00.123456789Z"
            db_doc: dict[str, Any] = {
                "Id": ("9" * 64) if self.mutation == "replacement" else DB_ID,
                "Name": "/" + self.db,
                "Created": "2026-01-01T00:30:00Z",
                "Image": PG_IMAGE_ID,
                "Config.Image": PG_IMAGE,
                "Config.Labels": {"premierecalendar.validation": self.owner},
                "State.Running": True,
                "State.Paused": self.mutation == "paused",
                "State.Restarting": False,
                "State.Dead": False,
                "State.StartedAt": started,
                "RestartCount": 0,
                "HostConfig.ReadonlyRootfs": True,
                "HostConfig.Tmpfs": {"/var/lib/postgresql": "rw", "/tmp": "rw", "/run/postgresql": "rw"},
                "HostConfig.PortBindings": None,
                "Mounts": [{"Type": "volume"}] if self.mutation == "persistent" else [{"Type": "tmpfs"}],
                "NetworkSettings.Ports": {"5432/tcp": None},
                "NetworkSettings.Networks": {self.network: {"NetworkID": NET_ID, "Aliases": ["backup-db"]}},
            }
            net_doc: dict[str, Any] = {
                "Id": NET_ID,
                "Name": self.network,
                "Created": "2026-01-01T01:00:01Z" if self.mutation == "network-recreated" else "2026-01-01T00:29:00Z",
                "Driver": "bridge",
                "Internal": True,
                "Labels": {"premierecalendar.validation": self.owner},
                "Containers": members,
            }
            img_doc: dict[str, Any] = {"Id": PG_IMAGE_ID, "Os": "linux", "Architecture": "amd64"}
            doc = db_doc if args[0] == "container" else (net_doc if args[0] == "network" else img_doc)
            template = args[args.index("--format") + 1]
            import re

            lines = [json.dumps(doc[m.group(1)]) for m in re.finditer(r"\{\{println \(json \.([^)]*)\)\}\}", template)]
            return 0, "\n".join(lines) + "\n"
        if args[0] == "exec" and "-i" in args and "psql" in args:
            _ = input_text
            self.sql_calls += 1
            if self.mutation == "snapshot":
                return 0, "SCHEMA_VERSION|99\n"
            if not self.default and self.sql_calls == 1:
                return 0, self.snapshot
            if (self.default and self.sql_calls == 2) or (not self.default and self.sql_calls == 3):
                return 0, "SCHEMA_VERSION|6\n"
            return 0, "SCHEMA_VERSION|5\n"
        if args[0] == "run":
            self.attached = True
            return 0, CANDIDATE_ID + "\n"
        if args[0] == "exec" and "/health/ready" in " ".join(args):
            if self.mutation == "startup-failure":
                return 1, ""
            return 0, "ready\n"
        if args[0] == "exec" and "/health/version" in " ".join(args):
            revision = OLD_REV if self.mutation == "candidate-health" else NEW_REV
            health = {
                "version": "2.0.0",
                "sourceRevision": revision,
                "databaseSchemaVersion": 6,
                "database": {"currentSchemaVersion": 6, "targetSchemaVersion": 6, "healthy": True},
                "performanceDiagnostics": {"healthy": True},
                "operationalLogging": {"failureCount": 0},
            }
            return 0, json.dumps(health) + "\n"
        if args[0] == "inspect" and "--format" in args:
            fmt = args[args.index("--format") + 1]
            if "State.Status" in fmt:
                return 0, "running exit=0 oom=false\n"
            return 0, f"{CANDIDATE_IMAGE_ID} 1654:999 true [no-new-privileges:true] [ALL]\n"
        raise AssertionError(f"Unexpected Docker boundary call: {args}")


class ExistingRestoreFixtureTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp_base = Path(tempfile.gettempdir()).resolve()
        self.sandbox = Path(tempfile.mkdtemp(prefix="pc-existing-fixture-")).resolve()
        self.assertTrue(self.sandbox.is_relative_to(self._temp_base))

    def tearDown(self) -> None:
        resolved = self.sandbox.resolve()
        self.assertTrue(resolved.is_relative_to(self._temp_base))
        if resolved.exists():
            shutil.rmtree(resolved, onexc=_remove_readonly)

    def _new_case(self, mutation: str = "", *, default: bool = False) -> _FixtureDouble:
        case = Path(tempfile.mkdtemp(prefix="case-", dir=self.sandbox))
        old = case / "original"
        new = case / "candidate"
        for path in (old, Path(f"{old}.private"), new, Path(f"{new}.private")):
            path.mkdir(parents=True, exist_ok=True)
        old_config = {
            "schema": 1,
            "version": "1.0.0",
            "bundleName": "original",
            "resourcePrefix": "original-random",
            "imageTag": "old:local",
            "oldSchemaVersion": 4,
            "databaseSchemaVersion": 5,
            "postgresImage": PG_IMAGE,
            "endpointId": 2,
            "portainerApiScript": "UNUSED",
        }
        new_config = {
            "schema": 1,
            "version": "2.0.0",
            "bundleName": "candidate",
            "resourcePrefix": "candidate-random",
            "imageTag": "candidate:local",
            "oldSchemaVersion": 5,
            "databaseSchemaVersion": 6,
            "postgresImage": PG_IMAGE,
            "endpointId": 2,
            "portainerApiScript": "UNUSED",
        }
        _write_json(old / "release-config.json", old_config)
        _write_json(new / "release-config.json", new_config)

        db = "candidate-random_restore_db" if default else "original-random_restore_db"
        network = "candidate-random_restore_net" if default else "original-random_restore_net"
        owner = "restore-candidate" if default else "restore-original"
        backup = {
            "DatabaseDumpSha256": DUMP_SHA,
            "DatabaseDumpBytes": 1234,
            "PreparedUtc": "2026-01-01T00:00:00Z",
            "StackRevision": 10,
            "PreviousImage": "old-digest",
            "BackupRoot": "/fake-backup",
            "DatabaseDumpPath": "NEVER-READ.dump",
        }
        proof = {
            "restoreExitCode": 0,
            "inputPipeFailed": False,
            "timedOut": False,
            "backupSha256": DUMP_SHA,
            "backupBytes": 1234,
            "destinationContainer": db,
            "destinationNetwork": network,
            "destinationDatabase": "premierecalendar",
            "destinationInternalNetwork": True,
            "destinationPersistentMounts": 0,
            "destinationPublishedPorts": 0,
        }
        proof_bundle = new if default else old
        _write_json(proof_bundle / "backup-restore.json", proof)
        _write_json(Path(f"{proof_bundle}.private") / "backup-restore.json", proof)
        _write_json(Path(f"{proof_bundle}.private") / "backup-summary.json", backup)

        snapshot = "SCHEMA_VERSION|5\nfixture_rows|3\nMIGRATION_HISTORY|4|fixture|checksum\n"
        (old / "backup-schema-after.txt").write_text(snapshot, encoding="utf-8", newline="\n")
        _write_json(
            old / "schema-backup-compatibility.json",
            {
                "allChecksPass": True,
                "checks": {"preserved": True},
                "afterSchemaVersion": 5,
                "backupSha256": DUMP_SHA,
                "backupBytes": 1234,
            },
        )
        terminal = case / "terminal.json"
        _write_json(
            terminal,
            {
                "bundle": str(old.resolve()),
                "source": str(REPO_ROOT),
                "sourceRevision": OLD_REV,
                "stages": [
                    {"name": "offline-restore", "exitCode": 0},
                    {"name": "offline-backup-compatibility", "exitCode": 0},
                ],
                "offlineBackup": {
                    "sha256": DUMP_SHA,
                    "bytes": 1234,
                    "createdUtc": "2026-01-01T00:00:00Z",
                    "freshnessChecks": [
                        {
                            "checkpoint": "isolated-restore-and-compatibility-completed",
                            "checkedUtc": "2026-01-01T01:00:00Z",
                            "withinWindow": True,
                        }
                    ],
                },
            },
        )
        hash_entries = (
            ("terminalReceipt", terminal),
            ("config", old / "release-config.json"),
            ("publicRestoreProof", proof_bundle / "backup-restore.json"),
            ("privateRestoreProof", Path(f"{proof_bundle}.private") / "backup-restore.json"),
            ("backupSummary", Path(f"{proof_bundle}.private") / "backup-summary.json"),
            ("originalPostCompatibility", old / "backup-schema-after.txt"),
            ("originalCompatibility", old / "schema-backup-compatibility.json"),
            ("canonicalSql", RELEASE_DIR / "schema-state.sql"),
            ("canonicalParser", RELEASE_DIR / "compare_schema_state.py"),
        )
        hashes = {key: _sha256(path) for key, path in hash_entries}
        phase_path = case / "phase-one.json"
        _write_json(
            phase_path,
            {
                "state": "passed",
                "scope": "historical-existing-restored-fixture-continuity-only",
                "productionAcceptance": False,
                "freshBackupEvidence": False,
                "originalHashes": hashes,
                "anchorUtc": "2026-01-01T01:00:00Z",
                "originalMaxver": 4,
                "databaseId": DB_ID,
                "networkId": NET_ID,
                "snapshotSha256": hashes["originalPostCompatibility"],
                "sanitizedStateEqualsOriginalPostCompatibility": True,
            },
        )
        descriptor = case / "continuity.json"
        _write_json(
            descriptor,
            {
                "schema": 1,
                "descriptorCreatedUtc": (datetime.now(UTC) - timedelta(seconds=1))
                .isoformat()
                .replace("+00:00", "Z"),
                "originalBundle": str(old.resolve()),
                "terminalReceiptPath": str(terminal.resolve()),
                "phaseOneStatusPath": str(phase_path.resolve()),
                "phaseOneStatusSha256": _sha256(phase_path),
            },
        )
        _write_json(
            new / "build-metadata.json",
            {
                "version": "2.0.0",
                "sourceRevision": NEW_REV,
                "localImageIdentity": CANDIDATE_IMAGE_ID,
            },
        )
        return _FixtureDouble(
            old=old.resolve(),
            new=new.resolve(),
            descriptor=descriptor.resolve(),
            db=db,
            network=network,
            owner=owner,
            snapshot=snapshot,
            default=default,
            mutation=mutation,
        )

    def _run_historical(self, f: _FixtureDouble) -> dict[str, Any]:
        plan = tbc.plan_backup_compatibility(
            f.new,
            original_restore_bundle=str(f.old),
            continuity_proof=str(f.descriptor),
            repo_root=REPO_ROOT,
        )
        return tbc.apply_backup_compatibility(plan, session=f.make_session())

    def test_historical_section(self) -> None:
        """Historical section of ExistingRestoreFixture.Tests.ps1: dry-run, bindings, gate rejection, cleanup."""
        f = self._new_case()
        # Dry-run CLI invokes no external boundary and writes no evidence.
        buf = io.StringIO()
        with redirect_stdout(buf):
            code = tbc.main(
                [
                    "--bundle",
                    str(f.new),
                    "--original-restore-bundle",
                    str(f.old),
                    "--continuity-proof",
                    str(f.descriptor),
                    "--dry-run",
                ]
            )
        self.assertEqual(code, 0)
        self.assertEqual(len(f.calls), 0)
        self.assertFalse((f.new / "existing-fixture-compatibility.json").exists())
        self.assertIn("DRY RUN", buf.getvalue())

        self._run_historical(f)
        report = json.loads((f.new / "existing-fixture-compatibility.json").read_text(encoding="utf-8"))
        self.assertEqual(report["scope"], "historical-existing-restored-fixture-premerge-qualification")
        self.assertIs(report["productionAcceptance"], False)
        self.assertIs(report["freshBackupEvidence"], False)
        self.assertEqual(report["sourceRevision"], NEW_REV)
        self.assertEqual(report["originalSourceRevision"], OLD_REV)
        self.assertEqual(report["fixture"]["databaseId"], DB_ID)
        self.assertFalse((f.new / "schema-backup-compatibility.json").exists())
        self.assertFalse((f.new / "backup-restore.json").exists())
        self.assertEqual(report["continuityProofSha256"], _sha256(f.descriptor))
        self.assertEqual(
            report["originalHashes"]["originalPostCompatibility"],
            _sha256(f.old / "backup-schema-after.txt"),
        )
        self.assertTrue(report["originalBackupCreatedUtc"])

        # Production image gate must reject historical compatibility as canonical acceptance.
        _write_json(f.new / "release-2.0.0-audit.json", {})
        _write_json(f.new / "release-2.0.0-scan-summary.json", {})
        with self.assertRaises(rc.ReleaseError) as ctx_err:
            rg.assert_release_image_gates(rc.get_release_context(f.new, repo_root=REPO_ROOT))
        self.assertIn("schema-backup-compatibility.json", str(ctx_err.exception))

        # Candidate run command keeps immutable image/network binding and hardening flags.
        run_calls = [call for call in f.calls if call and call[0] == "run"]
        self.assertEqual(len(run_calls), 1)
        run_cmd = run_calls[0]
        for token in (NET_ID, CANDIDATE_IMAGE_ID, "--pull=never", "--read-only", "1654:999"):
            self.assertIn(token, run_cmd)

        # SQL calls preserve maxver=4 continuity snapshot and maxver=5 before/after checks against DB_ID.
        sql_calls = [call for call in f.calls if "psql" in call]
        self.assertEqual(len(sql_calls), 3)
        self.assertIn("maxver=4", sql_calls[0])
        self.assertIn("maxver=5", sql_calls[1])
        self.assertIn("maxver=5", sql_calls[2])
        self.assertIn(DB_ID, sql_calls[0])

        # Schema comparison uses original private restore receipts and explicit schema flags.
        comparisons = [call for call in f.calls if "--restore-proof" in call]
        self.assertEqual(len(comparisons), 1)
        comp = comparisons[0]
        self.assertIn(str(Path(f"{f.old}.private") / "backup-restore.json"), comp)
        self.assertIn(str(Path(f"{f.old}.private") / "backup-summary.json"), comp)
        self.assertIn("--old-schema", comp)
        self.assertIn("--new-schema", comp)

        # Cleanup targets only the owned candidate container ID.
        self.assertFalse(f.attached)
        removals = [call for call in f.calls if call and call[0] == "rm"]
        self.assertEqual(len(removals), 1)
        self.assertEqual(removals[0][2], CANDIDATE_ID)

    def test_all_16_mutations_rejected(self) -> None:
        """MutationsA + MutationsB sections of ExistingRestoreFixture.Tests.ps1: all 16 mutations."""
        for mutation in ALL_MUTATIONS:
            with self.subTest(mutation=mutation):
                f = self._new_case(mutation)
                if mutation == "hash":
                    target = f.old / "backup-schema-after.txt"
                    target.write_text(target.read_text(encoding="utf-8") + "changed", encoding="utf-8", newline="\n")
                if mutation == "receipt-binding":
                    descriptor = json.loads(f.descriptor.read_text(encoding="utf-8"))
                    descriptor["originalBundle"] = str(f.new)
                    _write_json(f.descriptor, descriptor)
                if mutation in ("phase-tamper", "terminal-tamper", "dump-binding", "failed-anchor"):
                    descriptor = json.loads(f.descriptor.read_text(encoding="utf-8"))
                    phase_path = Path(descriptor["phaseOneStatusPath"])
                    phase = json.loads(phase_path.read_text(encoding="utf-8"))
                    if mutation == "phase-tamper":
                        phase["databaseId"] = "0" * 64
                    if mutation == "terminal-tamper":
                        term_path = Path(descriptor["terminalReceiptPath"])
                        term_path.write_text(
                            term_path.read_text(encoding="utf-8") + " ",
                            encoding="utf-8",
                            newline="\n",
                        )
                    if mutation == "dump-binding":
                        summary_path = Path(f"{f.old}.private") / "backup-summary.json"
                        summary = json.loads(summary_path.read_text(encoding="utf-8"))
                        summary["DatabaseDumpSha256"] = "0" * 64
                        _write_json(summary_path, summary)
                        # Even a re-bound descriptor must not bypass cross-receipt binding.
                        phase["originalHashes"]["backupSummary"] = _sha256(summary_path)
                    if mutation == "failed-anchor":
                        term_path = Path(descriptor["terminalReceiptPath"])
                        terminal = json.loads(term_path.read_text(encoding="utf-8"))
                        terminal["stages"][0]["exitCode"] = 1
                        _write_json(term_path, terminal)
                        phase["originalHashes"]["terminalReceipt"] = _sha256(term_path)
                    _write_json(phase_path, phase)
                    if mutation in ("dump-binding", "failed-anchor"):
                        descriptor["phaseOneStatusSha256"] = _sha256(phase_path)
                        _write_json(f.descriptor, descriptor)

                with self.assertRaises(rc.ReleaseError, msg=f"Unsafe historical fixture accepted: {mutation}"):
                    self._run_historical(f)
                self.assertFalse(
                    (f.new / "existing-fixture-compatibility.json").exists(),
                    f"Rejected fixture wrote acceptance: {mutation}",
                )
                if mutation in ("restart-after-attach", "candidate-health"):
                    self.assertFalse(f.attached, f"Failed historical attachment left candidate running: {mutation}")
                else:
                    self.assertEqual(
                        len([call for call in f.calls if call and call[0] == "run"]),
                        0,
                        f"Rejected fixture attached candidate: {mutation}",
                    )

    def test_canonical_and_deploy_freshness_section(self) -> None:
        """Canonical section of ExistingRestoreFixture.Tests.ps1: startup diag, default mode, binding, freshness."""
        # Startup-failure diagnostic must not collide with canonical backup-compat-startup-state.txt.
        f_fail = self._new_case("startup-failure")
        canonical_startup = Path(f"{f_fail.new}.private") / "backup-compat-startup-state.txt"
        canonical_startup.write_text("preserve canonical diagnostic", encoding="utf-8", newline="\n")
        canonical_hash = _sha256(canonical_startup)
        with self.assertRaises(rc.ReleaseError):
            self._run_historical(f_fail)
        self.assertTrue((Path(f"{f_fail.new}.private") / "existing-fixture-startup-state.txt").is_file())
        self.assertEqual(_sha256(canonical_startup), canonical_hash)
        self.assertFalse(f_fail.attached)

        # Default canonical compatibility mode produces canonical report and no empty read-only token.
        f_def = self._new_case(default=True)
        plan = tbc.plan_backup_compatibility(f_def.new, repo_root=REPO_ROOT)
        tbc.apply_backup_compatibility(plan, session=f_def.make_session())
        self.assertTrue((f_def.new / "schema-backup-compatibility.json").is_file())
        self.assertFalse((f_def.new / "existing-fixture-compatibility.json").exists())
        self.assertEqual(f_def.sql_calls, 2)
        for call in f_def.calls:
            if "psql" in call:
                self.assertNotIn("", call)

        # Production same-backup binding rejects an unmatched fresh dump.
        context = rc.get_release_context(f_def.new, repo_root=REPO_ROOT)
        context.config["expectedStackRevision"] = 10
        context.config["oldImageDigest"] = "old-digest"
        with self.assertRaises(rc.ReleaseError):
            rg.assert_restore_evidence_binding(context, {"backupSha256": "0" * 64, "backupBytes": 1234})

        # Production deploy_release.py backup freshness guard rejects an expired historical backup.
        cfg = context.config
        cfg.update(
            {
                "stackId": 20,
                "backupContainer": "premierecalendar-backup-1",
                "databaseContainer": "premierecalendar-db-1",
                "appContainer": "premierecalendar-app-1",
                "imageTag": "candidate:local",
                "oldImageDigest": "sha256:" + ("0" * 64),
                "expectedStackRevision": 10,
                "requiredSettingKey": None,
                "requiredSettingValue": None,
            }
        )
        _write_json(f_def.new / "release-config.json", cfg)
        new_digest = "sha256:" + ("1" * 64)
        _write_json(f_def.new / "installed" / "image-load.json", {"ImageConfigurationDigest": new_digest, "SourceRevision": NEW_REV})
        _write_json(f_def.new / "installed" / "containers-before.json", [])

        def fake_api(path: str, **_kwargs: Any) -> Any:
            if path.endswith("/info"):
                return {"Name": "NAS"}
            if path == "/api/stacks/20":
                return {"StackFileVersion": 10, "Env": []}
            if path == "/api/stacks/20/file":
                return {"StackFileContent": f"image: {cfg['oldImageDigest']}\n"}
            if path.endswith(f"/images/{cfg['imageTag']}/json"):
                return {"Id": new_digest, "Config": {"Labels": {"org.opencontainers.image.revision": NEW_REV}}}
            raise AssertionError(f"Unexpected API call after freshness guard: {path}")

        deploy_plan = dr.plan_deploy_release(f_def.new, allow_mutation=True, maximum_backup_age_hours=26, repo_root=REPO_ROOT)
        deploy_session = rc.ReleaseSession(repo_root=REPO_ROOT, api_runner=fake_api)
        fake_gates = rg.ImageGateResult(
            build={"sourceRevision": NEW_REV},
            audit={},
            config_digest=new_digest,
            compat={},
            scan={},
            smoke={},
        )
        fake_binding = rg.RestoreBindingResult(
            backup={"PreparedUtc": "2026-01-01T00:00:00Z", "BackupRoot": "/fake-backup"},
            restore={},
        )
        with (
            mock.patch.object(rg, "assert_release_source_evidence", return_value=None),
            mock.patch.object(rg, "assert_release_image_gates", return_value=fake_gates),
            mock.patch.object(rg, "assert_restore_evidence_binding", return_value=fake_binding),
            self.assertRaises(rc.ReleaseError) as fresh_err,
        ):
            dr.apply_deploy_release(deploy_plan, session=deploy_session)
        self.assertIn("freshness window", str(fresh_err.exception))


if __name__ == "__main__":
    unittest.main()
