"""Unit tests for eng/release/invoke_local_gates.py orchestrator and GateProcessHandle.

Python migration of tests/ReleaseOrchestrator.Tests.ps1 covering:
- Section 1: default parallel run (ordering, concurrency 2..3, fingerprint ordering, timings, critical path, 8 logs)
- Section 2: serial deterministic order and max concurrency 1
- Section 3: parallel_runtime_checks overlaps smoke and backup-compat but never tests
- Section 3b: per-step deadline hang kill (exit 124), marker, no later steps, unknown step rejection
- Section 4: stop on first failure (no retry, running steps finish, child exit code, not-started rows)
- Section 4b: slow-audit reverse guard prevents scans overlapping smoke or backup-compat
- Section 5 / 5a / 5b / 5c / 5d: resume complete bound evidence, failed marker refusal + repair,
  restore skips restore-init, NU1900 refused, other revision / unbound build refused,
  postgres image mismatch refused
- Section 6: partial evidence refused with no log created
- Section 7: failed nuget audit and failed restore proof refused
- Section 8: retry after failed step preserves old logs, creates numbered log and second timings file
- Section 9: fingerprint wait is bounded
- Section 10: budget forwarding and no parameter leakage; wsl_distribution forwarding & parent env untouched
- Section 10b: unreadable compat/smoke evidence refused vs readable passing reused
- Section 11: dry-run prints plan and writes nothing
- Section 12: real child-process launcher (stdout/stderr/exit-code/running child finishes)
- Section 13: real deadline kill (exit 124, PC_GATE_DEADLINE + docker ps hint in log),
  late output after dispose(), and Kill() exit confirmation
"""

from __future__ import annotations

import hashlib
import io
import json
import os
import shutil
import stat
import subprocess
import sys
import tempfile
import time
import unittest
from contextlib import redirect_stderr, redirect_stdout
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[1]
RELEASE_DIR = REPO_ROOT / "eng" / "release"
ENG_DIR = REPO_ROOT / "eng"
for _path in (str(RELEASE_DIR), str(ENG_DIR)):
    if _path not in sys.path:
        sys.path.insert(0, _path)

import invoke_local_gates as ilg  # noqa: E402
import release_common as rc  # noqa: E402

REVISION = "0123456789abcdef0123456789abcdef01234567"
OTHER_REVISION = "fedcba9876543210fedcba9876543210fedcba98"
CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
CREATE_NEW_PROCESS_GROUP: int = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0) if os.name == "nt" else 0


def _remove_readonly(func: Any, path: str, _exc: BaseException) -> None:
    os.chmod(path, stat.S_IWRITE)
    func(path)


def _sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest().lower()


def _write_json(path: Path, value: Any) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value, indent=2) + "\n", encoding="utf-8", newline="\n")


def _happy_scenario() -> dict[str, dict[str, Any]]:
    return {
        "tests": {"Ms": 60, "Exit": 0, "FingerprintAtMs": 4},
        "restore-init": {"Ms": 3, "Exit": 0},
        "restore": {"Ms": 5, "Exit": 0},
        "build": {"Ms": 12, "Exit": 0},
        "nuget-audit": {"Ms": 5, "Exit": 0},
        "scans": {"Ms": 8, "Exit": 0},
        "smoke": {"Ms": 6, "Exit": 0},
        "backup-compat": {"Ms": 6, "Exit": 0},
    }


@dataclass
class _StubRecord:
    step_id: str
    arguments: list[str]
    start: float
    log_path: Path
    done: float | None = None


class _StubHandle:
    def __init__(self, record: _StubRecord, plan: dict[str, Any], fingerprint_file: Path, on_fp: Any) -> None:
        self.record = record
        self.plan = plan
        self.fingerprint_file = fingerprint_file
        self._on_fp = on_fp
        self.polls = 0
        self.killed = False
        self.kill_note = ""
        self.exit_code = int(plan.get("Exit", 0))

    def kill(self, note: str) -> bool:
        self.killed = True
        self.kill_note = note
        return True

    @property
    def is_done(self) -> bool:
        fp_at = self.plan.get("FingerprintAtMs")
        if fp_at is not None and not self.fingerprint_file.exists() and self.polls >= fp_at:
            self.fingerprint_file.write_text('{"a":"b"}', encoding="utf-8", newline="\n")
            self._on_fp(time.monotonic())
        self.polls += 1
        done = self.killed if self.plan.get("Hang") else (self.polls >= self.plan.get("Ms", 4))
        if done and self.record.done is None:
            self.record.done = time.monotonic()
        return bool(done)

    def dispose(self) -> None:
        return None


@dataclass
class _RunResult:
    exit_code: int
    payload: dict[str, Any]
    stdout: str
    stderr: str
    timings_files: list[Path]
    calls: list[_StubRecord] = field(default_factory=list)
    fingerprint_created: float | None = None

    def call(self, step_id: str) -> _StubRecord | None:
        return next((c for c in self.calls if c.step_id == step_id), None)

    def overlaps(self, id_a: str, id_b: str) -> bool:
        a = self.call(id_a)
        b = self.call(id_b)
        assert a is not None and b is not None and a.done is not None and b.done is not None
        return a.start < b.done and b.start < a.done

    def max_concurrency(self) -> int:
        best = 0
        for rec in self.calls:
            active = sum(
                1 for other in self.calls if other.start <= rec.start and (other.done or 0.0) > rec.start
            )
            best = max(best, active)
        return best


def _write_bound_evidence(bundle: Path, revision: str, *, unbound: bool = False) -> None:
    fp = bundle / "tested-source-fingerprints.json"
    fp.write_text('{"tested":true}', encoding="utf-8", newline="\n")
    fp_hash = _sha256(fp)
    (bundle / "test-run.log").write_text("log", encoding="utf-8", newline="\n")
    (bundle / "tests").mkdir(exist_ok=True)
    _write_json(bundle / "test-run.json", {"sourceRevision": revision})
    _write_json(
        bundle / "test-summary.json",
        [{"suite": s, "passed": 1, "failed": 0, "sourceRevision": revision} for s in ("unit", "component", "integration")],
    )
    for name in ("source-1.2.20.tar", "source-archive-verification.json", "premierecalendar-1.2.20.tar", "build.log"):
        (bundle / name).write_text("x", encoding="utf-8", newline="\n")
    _write_json(
        bundle / "build-metadata.json",
        {"sourceRevision": revision, "testedSourceFingerprintsSha256": None if unbound else fp_hash},
    )
    (bundle / "release-nuget-audit.log").write_text(
        "Project 'x' has no vulnerable packages given the current sources.\n",
        encoding="utf-8",
        newline="\n",
    )


def _step_by_id(timings: dict[str, Any], step_id: str) -> dict[str, Any]:
    return next(s for s in timings["steps"] if s["id"] == step_id)


def _kill_pid(pid: int) -> None:
    if os.name == "nt":
        subprocess.run(
            ["taskkill", "/PID", str(pid), "/T", "/F"],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            stdin=subprocess.DEVNULL,
            timeout=10,
            creationflags=CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP,
            check=False,
        )
    else:
        import signal

        try:
            os.kill(pid, signal.SIGKILL)
        except OSError:
            pass


class ReleaseOrchestratorTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp_base = Path(tempfile.gettempdir()).resolve()
        self.work = Path(tempfile.mkdtemp(prefix="pc-orch-")).resolve()
        self.assertTrue(self.work.is_relative_to(self._temp_base))
        self._case_num = 0

    def tearDown(self) -> None:
        resolved = self.work.resolve()
        self.assertTrue(resolved.is_relative_to(self._temp_base))
        if resolved.exists():
            shutil.rmtree(resolved, onexc=_remove_readonly)

    def _new_bundle(self, extra_config: dict[str, Any] | None = None) -> Path:
        self._case_num += 1
        bundle = self.work / f"bundle{self._case_num}"
        private = Path(f"{bundle}.private")
        bundle.mkdir(parents=True)
        private.mkdir(parents=True)
        cfg: dict[str, Any] = {"schema": 1, "version": "1.2.20", "bundleName": "stub", "resourcePrefix": "stub"}
        if extra_config:
            cfg.update(extra_config)
        _write_json(bundle / "release-config.json", cfg)
        _write_json(private / "backup-summary.json", {})
        return bundle

    def _run_gates(
        self,
        bundle: Path,
        scenario: dict[str, dict[str, Any]] | None = None,
        **kwargs: Any,
    ) -> _RunResult:
        plan_scenario = _happy_scenario() if scenario is None else scenario
        calls: list[_StubRecord] = []
        fp_created: list[float] = []
        fp_file = bundle / "tested-source-fingerprints.json"

        def runner(step: ilg.GateStep) -> _StubHandle:
            assert step.log_path is not None
            plan = plan_scenario.get(step.id, {"Ms": 4, "Exit": 0})
            rec = _StubRecord(step_id=step.id, arguments=list(step.arguments), start=time.monotonic(), log_path=step.log_path)
            calls.append(rec)
            step.log_path.write_text(f"stub {step.id}\n", encoding="utf-8", newline="\n")
            return _StubHandle(rec, plan, fp_file, fp_created.append)

        opts = ilg.LocalGatesOptions(
            bundle=bundle,
            expected_revision=REVISION,
            poll_seconds=kwargs.pop("poll_seconds", 0.02),
            skip_host_preflight=True,
            **kwargs,
        )
        out_buf = io.StringIO()
        err_buf = io.StringIO()
        with redirect_stdout(out_buf), redirect_stderr(err_buf):
            plan = ilg.plan_local_gates(opts, repo_root=REPO_ROOT)
            exit_code, payload = ilg.apply_local_gates(plan, step_runner=runner)
        gates_dir = bundle / "gates"
        timings = sorted(gates_dir.glob("stage-timings*.json"), key=lambda p: p.name) if gates_dir.is_dir() else []
        return _RunResult(
            exit_code=exit_code,
            payload=payload,
            stdout=out_buf.getvalue(),
            stderr=err_buf.getvalue(),
            timings_files=timings,
            calls=calls,
            fingerprint_created=fp_created[0] if fp_created else None,
        )

    def test_default_parallel_run_invariants(self) -> None:
        """Section 1: ordering, concurrency 2..3, fingerprint ordering, timings, critical path, 8 logs."""
        bundle = self._new_bundle()
        r = self._run_gates(bundle)
        self.assertEqual(r.exit_code, 0)
        self.assertEqual(len(r.calls), 8)
        deps = {
            "restore": ("restore-init",),
            "nuget-audit": ("build",),
            "scans": ("nuget-audit",),
            "smoke": ("build",),
            "backup-compat": ("build", "restore"),
        }
        for step_id, prereqs in deps.items():
            call = r.call(step_id)
            assert call is not None
            for dep in prereqs:
                dep_call = r.call(dep)
                assert dep_call is not None and dep_call.done is not None
                self.assertGreaterEqual(call.start, dep_call.done, f"{step_id} started before {dep} finished")

        self.assertEqual(r.calls[0].step_id, "tests")
        tests = r.call("tests")
        build = r.call("build")
        smoke = r.call("smoke")
        compat = r.call("backup-compat")
        assert tests and build and smoke and compat and tests.done and r.fingerprint_created is not None
        self.assertGreaterEqual(build.start, r.fingerprint_created)
        self.assertLess(build.start, tests.done)
        self.assertTrue(r.overlaps("tests", "build"))
        self.assertTrue(r.overlaps("tests", "scans") or r.overlaps("tests", "nuget-audit"))
        self.assertFalse(r.overlaps("tests", "smoke"))
        self.assertFalse(r.overlaps("tests", "backup-compat"))
        self.assertGreaterEqual(smoke.start, tests.done)
        self.assertGreaterEqual(compat.start, tests.done)
        self.assertFalse(r.overlaps("smoke", "backup-compat"))
        for heavy in ("scans", "restore"):
            for timing in ("smoke", "backup-compat"):
                self.assertFalse(r.overlaps(heavy, timing), f"{timing} overlapped {heavy}")
        self.assertGreaterEqual(r.max_concurrency(), 2)
        self.assertLessEqual(r.max_concurrency(), 3)

        self.assertEqual(len(r.timings_files), 1)
        self.assertEqual(r.timings_files[0].name, "stage-timings.json")
        t = json.loads(r.timings_files[0].read_text(encoding="utf-8"))
        self.assertEqual(t["schema"], 1)
        self.assertEqual(t["mode"], "parallel")
        self.assertIs(t["succeeded"], True)
        self.assertEqual(len(t["steps"]), 8)
        for row in t["steps"]:
            self.assertEqual(row["status"], "passed")
            self.assertEqual(row["exitCode"], 0)
            self.assertTrue(row["startUtc"])
            self.assertTrue(row["endUtc"])
            self.assertGreater(row["seconds"], 0)
            self.assertTrue(row["log"])
        self.assertGreater(t["wallSeconds"], 0)
        self.assertLessEqual(t["criticalPathSeconds"], t["sumOfStepSeconds"] + 0.001)
        self.assertLessEqual(t["criticalPathSeconds"], t["wallSeconds"] + 0.05)
        self.assertEqual(len(list((bundle / "gates").glob("*.log"))), 8)

    def test_serial_and_parallel_runtime_checks(self) -> None:
        """Sections 2 and 3: serial deterministic order and parallel_runtime_checks opt-in."""
        bundle_s = self._new_bundle()
        rs = self._run_gates(bundle_s, serial=True)
        self.assertEqual(rs.exit_code, 0)
        self.assertEqual(rs.max_concurrency(), 1)
        self.assertEqual(
            [c.step_id for c in rs.calls],
            ["tests", "restore-init", "restore", "build", "nuget-audit", "scans", "smoke", "backup-compat"],
        )
        self.assertEqual(json.loads(rs.timings_files[0].read_text(encoding="utf-8"))["mode"], "serial")

        bundle_p = self._new_bundle()
        rp = self._run_gates(bundle_p, parallel_runtime_checks=True)
        self.assertEqual(rp.exit_code, 0)
        self.assertTrue(rp.overlaps("smoke", "backup-compat"))
        self.assertFalse(rp.overlaps("tests", "smoke"))

    def test_step_deadline_and_unknown_step_rejection(self) -> None:
        """Section 3b: hung step killed at deadline (exit 124), marker written, unknown step rejected."""
        scenario = _happy_scenario()
        scenario["restore-init"] = {"Ms": 1, "Exit": 0, "Hang": True}
        bundle = self._new_bundle()
        r = self._run_gates(bundle, scenario=scenario, step_deadline_seconds={"restore-init": 1}, serial=True)
        t = json.loads(r.timings_files[0].read_text(encoding="utf-8"))
        hung = _step_by_id(t, "restore-init")
        self.assertEqual(r.exit_code, 1)
        self.assertEqual(t["failedStep"], "restore-init")
        self.assertEqual(hung["exitCode"], 124)
        self.assertEqual(hung["deadlineSeconds"], 1)
        self.assertIn("deadline", hung["note"])
        self.assertIn("exceeded its deadline of 1 s", hung["note"])
        self.assertTrue((bundle / "gates" / "restore-init.result.json").is_file())
        self.assertEqual(sum(1 for s in t["steps"] if s["status"] == "not-started"), 6)
        self.assertIsNone(r.call("restore"))

        bundle_bad = self._new_bundle()
        with self.assertRaisesRegex(rc.ReleaseError, "unknown step"):
            ilg.plan_local_gates(
                ilg.LocalGatesOptions(
                    bundle=bundle_bad,
                    expected_revision=REVISION,
                    step_deadline_seconds={"nonsense": 5},
                    skip_host_preflight=True,
                ),
                repo_root=REPO_ROOT,
            )

    def test_stop_on_first_failure_and_slow_audit_reverse_guard(self) -> None:
        """Sections 4 and 4b: stop on first failure (no retry, running finishes) and slow-audit reverse guard."""
        scenario = _happy_scenario()
        scenario["build"] = {"Ms": 6, "Exit": 7}
        bundle = self._new_bundle()
        r = self._run_gates(bundle, scenario=scenario)
        self.assertEqual(r.exit_code, 1)
        self.assertEqual(sum(1 for c in r.calls if c.step_id == "build"), 1)
        for later in ("nuget-audit", "scans", "smoke", "backup-compat"):
            self.assertIsNone(r.call(later))
        tests = r.call("tests")
        build = r.call("build")
        assert tests and build and tests.done and build.done
        self.assertGreaterEqual(tests.done, build.done)
        t = json.loads(r.timings_files[0].read_text(encoding="utf-8"))
        self.assertEqual(t["failedStep"], "build")
        self.assertIs(t["succeeded"], False)
        self.assertEqual(_step_by_id(t, "smoke")["status"], "not-started")
        self.assertEqual(_step_by_id(t, "tests")["status"], "passed")
        self.assertEqual(_step_by_id(t, "build")["exitCode"], 7)
        self.assertIn("Evidence present after the stop", r.stderr)

        # 4b. Slow audit finishes while smoke runs -> scans must wait for smoke and backup-compat.
        slow_audit = {
            "tests": {"Ms": 8, "Exit": 0, "FingerprintAtMs": 2},
            "restore-init": {"Ms": 2, "Exit": 0},
            "restore": {"Ms": 3, "Exit": 0},
            "build": {"Ms": 4, "Exit": 0},
            "nuget-audit": {"Ms": 12, "Exit": 0},
            "scans": {"Ms": 6, "Exit": 0},
            "smoke": {"Ms": 30, "Exit": 0},
            "backup-compat": {"Ms": 30, "Exit": 0},
        }
        rs = self._run_gates(self._new_bundle(), scenario=slow_audit)
        self.assertEqual(rs.exit_code, 0)
        self.assertIsNotNone(rs.call("scans"))
        self.assertFalse(rs.overlaps("scans", "smoke"))
        self.assertFalse(rs.overlaps("scans", "backup-compat"))
        smoke = rs.call("smoke")
        audit = rs.call("nuget-audit")
        assert smoke and audit and smoke.done and audit.done
        self.assertLess(smoke.start, audit.done)
        self.assertLess(audit.done, smoke.done)

    def test_resume_evidence_validation_and_refusals(self) -> None:
        """Sections 5, 5a, 5b, 5c, 5d, 6, 7: resume, markers, NU1900, revision, postgres, partial, invalid."""
        # 5. Complete bound evidence skips tests, build, nuget-audit.
        bundle = self._new_bundle()
        _write_bound_evidence(bundle, REVISION)
        r = self._run_gates(bundle)
        self.assertEqual(r.exit_code, 0)
        for skipped in ("tests", "build", "nuget-audit"):
            self.assertIsNone(r.call(skipped))
        self.assertEqual(len(r.calls), 5)
        t = json.loads(r.timings_files[0].read_text(encoding="utf-8"))
        self.assertEqual(_step_by_id(t, "build")["status"], "skipped")
        self.assertEqual(_step_by_id(t, "tests")["status"], "skipped")
        self.assertIs(t["succeeded"], True)

        # 5a. Failed latest marker refuses resume; newer exitCode=0 marker repairs it.
        bundle_m = self._new_bundle()
        _write_bound_evidence(bundle_m, REVISION)
        (bundle_m / "gates").mkdir()
        (bundle_m / "gates" / "nuget-audit.result.json").write_text('{"exitCode":1}', encoding="utf-8")
        r_fail = self._run_gates(bundle_m)
        self.assertEqual(r_fail.exit_code, 2)
        self.assertEqual(len(r_fail.calls), 0)
        self.assertIn("the latest run of this step failed", r_fail.stderr)
        (bundle_m / "gates" / "nuget-audit.2.result.json").write_text('{"exitCode":0}', encoding="utf-8")
        r_rep = self._run_gates(bundle_m)
        self.assertEqual(r_rep.exit_code, 0)
        self.assertIsNone(r_rep.call("nuget-audit"))
        self.assertIsNone(r_rep.call("build"))

        # Completed restore skips restore-init too.
        bundle_r = self._new_bundle()
        (bundle_r / "backup-restore.json").write_text(
            '{"restoreExitCode":0,"timedOut":false,"inputPipeFailed":false}', encoding="utf-8"
        )
        (Path(f"{bundle_r}.private") / "backup-restore.json").write_text("{}", encoding="utf-8")
        r_rest = self._run_gates(bundle_r)
        self.assertEqual(r_rest.exit_code, 0)
        self.assertIsNone(r_rest.call("restore-init"))
        self.assertIsNone(r_rest.call("restore"))

        # 5c. NU1900 audit log refused on resume.
        bundle_nu = self._new_bundle()
        _write_bound_evidence(bundle_nu, REVISION)
        audit_log = bundle_nu / "release-nuget-audit.log"
        audit_log.write_text(
            audit_log.read_text(encoding="utf-8") + "warning NU1900: Error occurred while getting package vulnerability data\n",
            encoding="utf-8",
            newline="\n",
        )
        r_nu = self._run_gates(bundle_nu)
        self.assertEqual(r_nu.exit_code, 2)
        self.assertEqual(len(r_nu.calls), 0)
        self.assertIn("NU1900-NU1905", r_nu.stderr)

        # 5b. Other revision and unbound build refused.
        for name, rev, unbound, needle in (
            ("other revision", OTHER_REVISION, False, "another source revision"),
            ("unbound build", REVISION, True, "not bound to the tested source fingerprints"),
        ):
            with self.subTest(case=name):
                b = self._new_bundle()
                _write_bound_evidence(b, rev, unbound=unbound)
                res = self._run_gates(b)
                self.assertEqual(res.exit_code, 2)
                self.assertEqual(len(res.calls), 0)
                self.assertIn(needle, res.stderr)

        # 5d. PostgreSQL image mismatch refused; matching accepted.
        for tested, expected_exit in (("postgres:18", 2), ("postgres:19", 0)):
            with self.subTest(postgres=tested):
                b = self._new_bundle({"postgresImage": "postgres:19"})
                _write_bound_evidence(b, REVISION)
                _write_json(b / "test-run.json", {"sourceRevision": REVISION, "resources": {"postgresImage": tested}})
                res = self._run_gates(b)
                self.assertEqual(res.exit_code, expected_exit)
                if expected_exit != 0:
                    self.assertEqual(len(res.calls), 0)
                    self.assertIn("another PostgreSQL image", res.stderr)

        # 6. Partial evidence refused without creating any step log.
        b_part = self._new_bundle()
        (b_part / "build-metadata.json").write_text("x", encoding="utf-8")
        r_part = self._run_gates(b_part)
        self.assertEqual(r_part.exit_code, 2)
        self.assertEqual(len(r_part.calls), 0)
        self.assertIn("REFUSED: build: partial", r_part.stderr)
        self.assertFalse((b_part / "gates" / "build.log").exists())

        # 7. Failed nuget audit and failed restore proof refused.
        b_nuf = self._new_bundle()
        (b_nuf / "release-nuget-audit.log").write_text("Project 'x' has the following vulnerable packages\n", encoding="utf-8")
        r_nuf = self._run_gates(b_nuf)
        self.assertEqual(r_nuf.exit_code, 2)
        self.assertEqual(len(r_nuf.calls), 0)
        self.assertIn("REFUSED: nuget-audit: invalid", r_nuf.stderr)

        b_rf = self._new_bundle()
        (b_rf / "backup-restore.json").write_text('{"restoreExitCode":1}', encoding="utf-8")
        (Path(f"{b_rf}.private") / "backup-restore.json").write_text("{}", encoding="utf-8")
        r_rf = self._run_gates(b_rf)
        self.assertEqual(r_rf.exit_code, 2)
        self.assertIn("REFUSED: restore: invalid", r_rf.stderr)

    def test_retry_preserves_logs_and_fingerprint_wait_bounded(self) -> None:
        """Sections 8 and 9: retry preserves old logs / numbered log / 2nd timings; bounded fingerprint wait."""
        scenario = _happy_scenario()
        scenario["restore"] = {"Ms": 4, "Exit": 5}
        scenario["tests"] = {"Ms": 10, "Exit": 0}
        bundle = self._new_bundle()
        r1 = self._run_gates(bundle, scenario=scenario)
        self.assertEqual(r1.exit_code, 1)
        first_hash = _sha256(r1.timings_files[0])

        r2 = self._run_gates(bundle, scenario=_happy_scenario())
        self.assertEqual(r2.exit_code, 0)
        self.assertIsNone(r2.call("restore-init"))
        rest_call = r2.call("restore")
        assert rest_call is not None
        self.assertTrue(rest_call.log_path.name.endswith("restore.2.log"))
        self.assertTrue((bundle / "gates" / "restore.log").is_file())
        self.assertEqual(len(r2.timings_files), 2)
        self.assertEqual(_sha256(bundle / "gates" / "stage-timings.json"), first_hash)

        # 9. Fingerprint wait is bounded.
        fp_scenario = _happy_scenario()
        fp_scenario["tests"] = {"Ms": 400, "Exit": 0}
        b_fp = self._new_bundle()
        r_fp = self._run_gates(b_fp, scenario=fp_scenario, fingerprint_wait_seconds=1, poll_seconds=0.01)
        self.assertEqual(r_fp.exit_code, 1)
        self.assertIsNone(r_fp.call("build"))
        self.assertIn("did not appear", str(r_fp.payload.get("error", "")))

    def test_budget_forwarding_unreadable_evidence_and_dry_run(self) -> None:
        """Sections 10, 10b, and 11: budget forwarding, unreadable vs passing evidence, dry-run."""
        b = self._new_bundle()
        r = self._run_gates(
            b,
            cpus=3,
            max_threads=2,
            build_max_cpu_count=2,
            timeout_seconds=900,
            ignore_unfixed=True,
            restore_timeout_seconds=600,
        )
        self.assertEqual(r.exit_code, 0)
        tests_cmd = " ".join(r.call("tests").arguments)  # type: ignore[union-attr]
        scans_cmd = " ".join(r.call("scans").arguments)  # type: ignore[union-attr]
        rest_cmd = " ".join(r.call("restore").arguments)  # type: ignore[union-attr]
        build_cmd = " ".join(r.call("build").arguments)  # type: ignore[union-attr]
        smoke_cmd = " ".join(r.call("smoke").arguments)  # type: ignore[union-attr]
        self.assertIn("--cpus 3 --max-threads 2 --build-max-cpu-count 2 --timeout-seconds 900", tests_cmd)
        self.assertIn(f"--expected-revision {REVISION}", tests_cmd)
        self.assertIn("--ignore-unfixed", scans_cmd)
        self.assertIn("--timeout-seconds 600", rest_cmd)
        self.assertNotIn("cpus", build_cmd)
        self.assertNotIn("ignore-unfixed", smoke_cmd)

        b_def = self._new_bundle()
        r_def = self._run_gates(b_def)
        tests_def = " ".join(r_def.call("tests").arguments)  # type: ignore[union-attr]
        scans_def = " ".join(r_def.call("scans").arguments)  # type: ignore[union-attr]
        for absent in ("--cpus", "--max-threads", "--timeout-seconds"):
            self.assertNotIn(absent, tests_def)
        self.assertNotIn("--ignore-unfixed", scans_def)

        # 10b. Unreadable compat/smoke evidence refused; readable passing reused.
        b_ev = self._new_bundle()
        for name in (
            "backup-schema-before.txt",
            "backup-schema-after.txt",
            "backup-compat-health.json",
            "backup-compat-image.json",
            "schema-backup-compatibility.json",
            "backup-compat-security.txt",
            "smoke-health.json",
            "smoke-assets.json",
            "smoke-zoneinfo.log",
            "smoke-timezone-probe.log",
            "smoke-runtime.log",
            "smoke-nightly-planner.log",
            "smoke-security.log",
            "smoke-logfiles.log",
            "smoke-downgrade-command.json",
            "smoke-database-verify.json",
            "smoke-timezone-probe",
        ):
            (b_ev / name).write_text("not json", encoding="utf-8")
        r_bad = self._run_gates(b_ev)
        self.assertEqual(r_bad.exit_code, 2)
        self.assertIn("REFUSED: smoke: invalid", r_bad.stderr)
        self.assertIn("REFUSED: backup-compat: invalid", r_bad.stderr)
        self.assertEqual(len(r_bad.calls), 0)

        (b_ev / "schema-backup-compatibility.json").write_text('{"allChecksPass":true}', encoding="utf-8")
        (b_ev / "smoke-health.json").write_text(
            json.dumps({"sourceRevision": REVISION, "database": {"healthy": True}}), encoding="utf-8"
        )
        (b_ev / "smoke-database-verify.json").write_text('{"IsHealthy":true}', encoding="utf-8")
        (b_ev / "smoke-downgrade-command.json").write_text('{"Success":true}', encoding="utf-8")
        r_ok = self._run_gates(b_ev)
        self.assertEqual(r_ok.exit_code, 0)
        self.assertIsNone(r_ok.call("smoke"))
        self.assertIsNone(r_ok.call("backup-compat"))

        # 11. --dry-run prints plan and writes nothing.
        b_dry = self._new_bundle()
        buf = io.StringIO()
        with redirect_stdout(buf):
            code = ilg.main(["--bundle", str(b_dry), "--expected-revision", REVISION, "--dry-run"])
        self.assertEqual(code, 0)
        self.assertFalse((b_dry / "gates").exists())
        self.assertIn("build_image.py", buf.getvalue())

    def test_real_child_launcher_wsl_forwarding_and_deadline_kill(self) -> None:
        """Sections 10 (wsl_distribution), 12, and 13: real child Python launcher & GateProcessHandle."""
        fake_eng = self.work / "fakerepo" / "eng"
        fake_rel = fake_eng / "release"
        fake_rel.mkdir(parents=True)
        for name in ("python_common.py", "wsl_transport.py"):
            shutil.copy2(ENG_DIR / name, fake_eng / name)
        for name in ("invoke_local_gates.py", "release_common.py"):
            shutil.copy2(RELEASE_DIR / name, fake_rel / name)

        scripts = (
            "invoke_release_tests",
            "initialize_restore_check",
            "restore_backup",
            "build_image",
            "invoke_nuget_audit",
            "invoke_scans",
            "invoke_smoke",
            "test_backup_compatibility",
        )
        for name in scripts:
            lines = [
                "import os, pathlib, sys, time",
                "bundle = pathlib.Path(sys.argv[sys.argv.index('--bundle') + 1])",
                f"print('out {name}', flush=True)",
                f"print('err {name}', file=sys.stderr, flush=True)",
                "print('DISTRO=' + os.environ.get('PREMIERE_RELEASE_WSL_DISTRIBUTION', ''), flush=True)",
            ]
            if name == "invoke_release_tests":
                lines.append("(bundle / 'tested-source-fingerprints.json').write_text('{}', encoding='utf-8')")
                lines.append("time.sleep(3)")
            if name == "restore_backup":
                lines.append("raise SystemExit(3)")
            (fake_rel / f"{name}.py").write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")

        # 12 + wsl_distribution forwarding check: invoke real copied orchestrator in a child process.
        bundle = self._new_bundle()
        driver = (
            "import json, os, sys; "
            f"sys.path.insert(0, {str(fake_rel)!r}); "
            "import invoke_local_gates as m; "
            "before = os.environ.get('PREMIERE_RELEASE_WSL_DISTRIBUTION'); "
            f"opts = m.LocalGatesOptions(bundle={str(bundle)!r}, expected_revision={REVISION!r}, "
            "skip_host_preflight=True, poll_seconds=0.02, cpus=2, wsl_distribution='Other-Distro'); "
            "plan = m.plan_local_gates(opts); "
            "code, timings = m.apply_local_gates(plan); "
            "after = os.environ.get('PREMIERE_RELEASE_WSL_DISTRIBUTION'); "
            "print(json.dumps({'code': code, 'before': before, 'after': after, 'failedStep': timings.get('failedStep')}))"
        )
        kwargs: dict[str, Any] = {
            "capture_output": True,
            "text": True,
            "encoding": "utf-8",
            "timeout": 120,
            "shell": False,
        }
        if CREATE_NO_WINDOW:
            kwargs["creationflags"] = CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP
        env = {k: v for k, v in os.environ.items() if k != "PREMIERE_RELEASE_WSL_DISTRIBUTION"}
        proc = subprocess.run([sys.executable, "-B", "-c", driver], env=env, **kwargs)
        self.assertEqual(proc.returncode, 0, proc.stderr)
        res = json.loads(proc.stdout.strip().splitlines()[-1])
        self.assertEqual(res["code"], 1)
        self.assertEqual(res["failedStep"], "restore")
        self.assertIsNone(res["before"])
        self.assertIsNone(res["after"])
        rest_log = (bundle / "gates" / "restore.log").read_text(encoding="utf-8")
        self.assertIn("out restore_backup", rest_log)
        self.assertIn("err restore_backup", rest_log)
        self.assertIn("DISTRO=Other-Distro", rest_log)
        timings = json.loads((bundle / "gates" / "stage-timings.json").read_text(encoding="utf-8"))
        self.assertEqual(_step_by_id(timings, "restore")["exitCode"], 3)
        self.assertEqual(_step_by_id(timings, "smoke")["status"], "not-started")
        tests_log = (bundle / "gates" / "tests.log").read_text(encoding="utf-8")
        self.assertIn("out invoke_release_tests", tests_log)
        self.assertIn("DISTRO=Other-Distro", tests_log)

        # 13. Real deadline kill through GateProcessHandle.
        (fake_rel / "initialize_restore_check.py").write_text(
            "import time\nprint('out hang', flush=True)\ntime.sleep(600)\n",
            encoding="utf-8",
            newline="\n",
        )
        bundle_hang = self._new_bundle()
        hang_driver = (
            "import json, sys; "
            f"sys.path.insert(0, {str(fake_rel)!r}); "
            "import invoke_local_gates as m; "
            f"opts = m.LocalGatesOptions(bundle={str(bundle_hang)!r}, expected_revision={REVISION!r}, "
            "skip_host_preflight=True, poll_seconds=0.02, step_deadline_seconds={'restore-init': 2}); "
            "code, _ = m.apply_local_gates(m.plan_local_gates(opts)); "
            "print(code)"
        )
        started = time.monotonic()
        proc_hang = subprocess.run([sys.executable, "-B", "-c", hang_driver], env=env, **kwargs)
        elapsed = time.monotonic() - started
        self.assertEqual(proc_hang.returncode, 0, proc_hang.stderr)
        self.assertEqual(int(proc_hang.stdout.strip().splitlines()[-1]), 1)
        self.assertLess(elapsed, 120.0)
        timings_h = json.loads((bundle_hang / "gates" / "stage-timings.json").read_text(encoding="utf-8"))
        hung = _step_by_id(timings_h, "restore-init")
        self.assertEqual(hung["exitCode"], 124)
        self.assertIn("process tree was killed", hung["note"])
        hang_log = (bundle_hang / "gates" / "restore-init.log").read_text(encoding="utf-8")
        self.assertIn("PC_GATE_DEADLINE", hang_log)
        self.assertIn("Docker cleanup is unconfirmed", hang_log)
        self.assertIn("docker ps -a --filter", hang_log)
        self.assertIn("filter label=premierecalendar.test", hang_log)

        # Late output after dispose() must not crash or write to the closed log.
        late_log = self.work / "late.log"
        cmd_late = [sys.executable, "-B", "-c", "import time; time.sleep(1); print('late', flush=True); time.sleep(600)"]
        gate = ilg.GateProcessHandle(cmd_late, late_log)
        late_pid = gate.proc.pid
        gate.dispose()
        try:
            time.sleep(2.0)
        finally:
            _kill_pid(late_pid)
            gate.proc.wait(timeout=5.0)
            gate.dispose()
        self.assertNotIn("late", late_log.read_text(encoding="utf-8"))

        # Kill() reports that the real process actually exited.
        gate2 = ilg.GateProcessHandle(cmd_late, self.work / "kill.log")
        try:
            killed_real = gate2.kill("kill note")
            done_by = time.monotonic() + 3.0
            while not gate2.is_done and time.monotonic() < done_by:
                time.sleep(0.05)
            self.assertTrue(killed_real)
            self.assertTrue(gate2.is_done)
        finally:
            gate2.dispose()


if __name__ == "__main__":
    unittest.main()
