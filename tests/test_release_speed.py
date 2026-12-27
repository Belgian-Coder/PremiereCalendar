"""Unit tests for release speed, cache volumes, scan gates, Dockerfile, and closure helpers.

Python migration of tests/ReleaseSpeed.Tests.ps1 covering:
- Shared cache volume names/labels, refuse-foreign-volume, refuse-unlabelled-after-create
- Trivy database age gate (summarize_scan.py): fresh, old-download, stale, unreadable, future,
  missing scanners, vulnerable with fresh DB, NU1900 audit failure
- Deploy startup blockers (get_app_database_startup_blockers)
- Concurrent Trivy/Syft bash script rendezvous overlap, exit codes 0/11/12/13/14, cleanup, refuse overwrite
- Dry-run plans for invoke_scans.py and invoke_nuget_audit.py + NuGet audit hardening args
- Dockerfile NuGet cache mounts, dev stage isolation, runtime ICU + globalization flag
- write_release_failed_tests dedupe, broken CTRF isolation, missing dir, empty path, invoke_release_tests wiring
- assert_release_postgres_major (match, mismatch, unknown)
- compare_schema_state.py schema raise (5 rows ok, 6 rows fails)
- Release gates: browser results, known skips, database verify, Trivy coverage
- wait_release_container_healthy (unhealthy timeout, healthy pass)
- complete_release_activation (unapplied vs applied live state)
- initialize_release.py secret key refusals & digest-pinned scanner images
- close_release helpers: resumed partial copy, refuse overwrite, checksum tamper,
  labelled-only restore cleanup, and normal-closure _complete_closure invocation
"""

from __future__ import annotations

import ast
import hashlib
import io
import json
import os
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[1]
RELEASE_DIR = REPO_ROOT / "eng" / "release"
ENG_DIR = REPO_ROOT / "eng"
for _path in (str(RELEASE_DIR), str(ENG_DIR)):
    if _path not in sys.path:
        sys.path.insert(0, _path)

import harness_common as hc  # noqa: E402
import release_common as rc  # noqa: E402
import release_gates as rg  # noqa: E402
import wsl_transport  # noqa: E402

CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
CREATE_NEW_PROCESS_GROUP: int = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0) if os.name == "nt" else 0
GIT_BASH_WINDOWS = Path(os.environ.get("ProgramFiles", r"C:\Program Files")) / "Git" / "bin" / "bash.exe"


def _remove_readonly(func: Any, path: str, _exc: BaseException) -> None:
    os.chmod(path, stat.S_IWRITE)
    func(path)


def _write_json(path: Path, value: Any) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value, indent=2) + "\n", encoding="utf-8", newline="\n")


def _sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest().lower()


def _resolve_bash() -> str | None:
    if os.name == "nt":
        return str(GIT_BASH_WINDOWS) if GIT_BASH_WINDOWS.is_file() else None
    return shutil.which("bash")


def _run_hidden(cmd: list[str], *, env: dict[str, str] | None = None, timeout: int = 60) -> subprocess.CompletedProcess[str]:
    kwargs: dict[str, Any] = {
        "capture_output": True,
        "text": True,
        "encoding": "utf-8",
        "errors": "replace",
        "timeout": timeout,
        "shell": False,
        "env": env,
    }
    if CREATE_NO_WINDOW:
        kwargs["creationflags"] = CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP
    return subprocess.run(cmd, **kwargs)


def _extract_docker_args(words: tuple[str, ...]) -> list[str]:
    idx = words.index("docker")
    return list(words[idx + 3 :])


class ReleaseSpeedTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp_base = Path(tempfile.gettempdir()).resolve()
        self.work = Path(tempfile.mkdtemp(prefix="pc-speed-")).resolve()
        self.assertTrue(self.work.is_relative_to(self._temp_base))

    def tearDown(self) -> None:
        resolved = self.work.resolve()
        self.assertTrue(resolved.is_relative_to(self._temp_base))
        if resolved.exists():
            shutil.rmtree(resolved, onexc=_remove_readonly)

    def test_shared_cache_volumes_and_refuse_foreign(self) -> None:
        """Cache volume names/labels, refuse-foreign-volume, and refuse-unlabelled-after-create."""
        trivy = rc.get_release_cache_volume("trivy")
        nuget = rc.get_release_cache_volume("nuget")
        self.assertEqual(trivy.name, "premierecalendar-release-trivy-db")
        self.assertEqual(trivy.label, "premierecalendar.release-cache=trivy")
        self.assertEqual(nuget.name, "premierecalendar-release-nuget-packages")
        self.assertEqual(nuget.label, "premierecalendar.release-cache=nuget")

        calls: list[str] = []
        existing: dict[str, str] = {}
        hide_from_probe = False

        def wsl_client(
            start_info: wsl_transport.WslStartInfo,
            input_text: str = "",  # noqa: ARG001
            timeout_seconds: float = 60.0,  # noqa: ARG001
            capture_output: bool = False,  # noqa: ARG001
            stdout_writer: Any = None,
            stderr_writer: Any = None,  # noqa: ARG001
        ) -> wsl_transport.WslClientResult:
            args = _extract_docker_args(start_info.arguments)
            calls.append(" ".join(args))
            name = args[-1]
            if args[:2] == ["volume", "inspect"]:
                if name in existing:
                    out = existing[name] + "\n"
                    if stdout_writer is not None:
                        stdout_writer.write(out)
                    return wsl_transport.WslClientResult(0, out, "", False, False, True, 1, True)
                return wsl_transport.WslClientResult(1, "", "", False, False, True, 1, True)
            if args[:2] == ["volume", "create"]:
                if name not in existing and not hide_from_probe:
                    existing[name] = args[3].split("=", 1)[1]
                return wsl_transport.WslClientResult(0, name + "\n", "", False, False, True, 1, True)
            raise AssertionError(f"Unexpected docker call: {args}")

        sess = rc.ReleaseSession(
            repo_root=REPO_ROOT,
            wsl_client_runner=wsl_client,
            wsl_running_checker=lambda _d, **_kw: None,
        )

        rc.initialize_release_cache_volume(sess, "trivy")
        self.assertEqual(
            sum(
                1
                for c in calls
                if c == "volume create --label premierecalendar.release-cache=trivy premierecalendar-release-trivy-db"
            ),
            1,
        )
        self.assertEqual(sum(1 for c in calls if c.startswith("volume inspect ")), 2)

        calls.clear()
        existing["premierecalendar-release-trivy-db"] = "trivy"
        rc.initialize_release_cache_volume(sess, "trivy")
        self.assertEqual(len(calls), 1)
        self.assertTrue(calls[0].startswith("volume inspect "))

        existing["premierecalendar-release-nuget-packages"] = ""
        with self.assertRaisesRegex(rc.ReleaseError, "lacks the label"):
            rc.initialize_release_cache_volume(sess, "nuget")

        del existing["premierecalendar-release-nuget-packages"]
        hide_from_probe = True
        with self.assertRaisesRegex(rc.ReleaseError, "after create"):
            rc.initialize_release_cache_volume(sess, "nuget")

    def test_trivy_db_age_gate_and_nu1900_in_summarize_scan(self) -> None:
        """Trivy DB age gate and NU1900 check in eng/release/summarize_scan.py."""

        def scanners_json(
            updated_at: str,
            checked_at: str = "2026-11-22T12:00:00Z",
            downloaded_at: str = "2026-11-22T09:00:00Z",
        ) -> str:
            raw = json.dumps(
                {"Version": 2, "UpdatedAt": updated_at, "NextUpdate": "2026-11-23T00:00:00Z", "DownloadedAt": downloaded_at}
            )
            return json.dumps({"trivyDbMetadataRaw": raw, "trivyDbCheckedAtUtc": checked_at})

        def make_fixture(name: str, scanners: str | None, *, vulnerable: bool = False) -> Path:
            d = self.work / name
            d.mkdir(parents=True)
            results = [{"Vulnerabilities": [{"Severity": "HIGH", "FixedVersion": "1.2"}]}] if vulnerable else [{"Vulnerabilities": None}]
            _write_json(d / "release-9.9.9-trivy.json", {"Results": results})
            _write_json(
                d / "release-9.9.9-sbom.cdx.json",
                {"bomFormat": "CycloneDX", "specVersion": "1.6", "components": [{"name": "x"}]},
            )
            _write_json(
                d / "release-9.9.9-audit.json",
                {"sourceRevision": "r", "archiveSha256": "a", "checks": {"ok": True}},
            )
            (d / "release-nuget-audit.log").write_text("Project has no vulnerable packages\n", encoding="utf-8")
            if scanners is not None:
                (d / "release-9.9.9-scanners.json").write_text(scanners, encoding="utf-8")
            return d

        def run_summary(folder: Path) -> tuple[int, dict[str, Any] | None]:
            proc = _run_hidden(
                [sys.executable, "-I", "-B", str(RELEASE_DIR / "summarize_scan.py"), "--bundle", str(folder), "--version", "9.9.9"]
            )
            report_path = folder / "release-9.9.9-scan-summary.json"
            report = json.loads(report_path.read_text(encoding="utf-8")) if report_path.is_file() else None
            return proc.returncode, report

        code, fresh = run_summary(make_fixture("fresh", scanners_json("2026-11-21T20:00:00.123456789Z")))
        assert fresh is not None
        self.assertEqual(code, 0)
        self.assertIs(fresh["checks"]["trivyDbFresh"], True)
        self.assertEqual(fresh["trivy"]["database"]["ageHours"], 16.0)

        code, old_dl = run_summary(
            make_fixture("old-download", scanners_json("2026-11-21T20:00:00Z", downloaded_at="2026-11-22T05:30:00Z"))
        )
        assert old_dl is not None
        self.assertEqual(code, 1)
        self.assertIs(old_dl["checks"]["trivyDbFresh"], False)
        self.assertEqual(old_dl["trivy"]["database"]["downloadAgeHours"], 6.5)

        code, stale = run_summary(make_fixture("stale", scanners_json("2026-11-19T11:59:00Z")))
        assert stale is not None
        self.assertEqual(code, 1)
        self.assertIs(stale["checks"]["trivyDbFresh"], False)

        code, unread = run_summary(
            make_fixture("unreadable", json.dumps({"trivyDbMetadataRaw": "not json", "trivyDbCheckedAtUtc": "2026-11-22T12:00:00Z"}))
        )
        assert unread is not None
        self.assertEqual(code, 1)
        self.assertIs(unread["checks"]["trivyDbFresh"], False)

        code, _future = run_summary(make_fixture("future", scanners_json("2026-11-23T12:00:00Z")))
        self.assertEqual(code, 1)

        missing = make_fixture("missing", None)
        code, miss_rep = run_summary(missing)
        self.assertNotEqual(code, 0)
        self.assertIsNone(miss_rep)

        code, vuln = run_summary(make_fixture("vulnerable", scanners_json("2026-11-21T20:00:00Z"), vulnerable=True))
        assert vuln is not None
        self.assertEqual(code, 1)
        self.assertIs(vuln["checks"]["trivyZeroVulnerabilities"], False)
        self.assertIs(vuln["checks"]["trivyDbFresh"], True)

        nu_dir = make_fixture("nu1900", scanners_json("2026-11-21T20:00:00Z"))
        (nu_dir / "release-nuget-audit.log").write_text(
            "warning NU1900: Error occurred while getting package vulnerability data\nProject has no vulnerable packages\n",
            encoding="utf-8",
        )
        code, nu_rep = run_summary(nu_dir)
        assert nu_rep is not None
        self.assertEqual(code, 1)
        self.assertIs(nu_rep["checks"]["nugetAuditDataComplete"], False)

    def test_app_database_startup_blockers(self) -> None:
        """Deploy guard: get_app_database_startup_blockers."""
        self.assertEqual(
            len(
                rc.get_app_database_startup_blockers(
                    [
                        "      AppDatabase__Provider: PostgreSql",
                        "AppDatabase__Provider=PostgreSql",
                        "AppDatabase__PasswordFile=/run/secrets/x",
                        "AppDatabase__Path=",
                    ]
                )
            ),
            0,
        )
        self.assertEqual(
            len(rc.get_app_database_startup_blockers(["      AppDatabase__Path: /app/App_Data/premierecalendar.db"])),
            1,
        )
        self.assertEqual(
            len(rc.get_app_database_startup_blockers(["AppDatabase__Provider=Sqlite", '- "AppDatabase:Provider=Sqlite"'])),
            2,
        )
        self.assertEqual(
            len(rc.get_app_database_startup_blockers(["      AppDatabase__Provider: PostgreSql  # required"])),
            0,
        )

    def test_concurrent_scan_script_with_git_bash(self) -> None:
        """Concurrent Trivy/Syft script overlap, exit codes 0/11/12/13/14, cleanup, refuse overwrite."""
        bash = _resolve_bash()
        if not bash:
            self.skipTest("Git Bash not found")

        stub = (
            'pc_meet() { : > "$PC_SYNC/$1"; i=0; while [ ! -e "$PC_SYNC/$2" ]; do '
            "i=$((i+1)); [ $i -le 300 ] || return 70; sleep 0.1; done; }\n"
            'docker() { case "$*" in '
            "*trivy-fixture*) pc_meet trivy syft || return 70; echo trivy-out; return ${TRIVY_EXIT:-0};; "
            "*syft-fixture*) pc_meet syft trivy || return 70; echo syft-out; return ${SYFT_EXIT:-0};; "
            "*meta-fixture*) echo meta-out; return ${META_EXIT:-0};; "
            "esac; return 99; }"
        )

        def run_scan(trivy_exit: int, syft_exit: int, name: str, meta_exit: int = 0) -> tuple[int, Path, Path, Path]:
            d = self.work / name
            d.mkdir(parents=True)
            staged = d / "staged"
            staged.mkdir()
            posix = d.as_posix()
            script_text = rc.get_concurrent_scan_script(
                trivy_arguments=["run", "trivy-fixture", "it's"],
                syft_arguments=["run", "syft-fixture"],
                trivy_log=f"{posix}/t.log",
                syft_log=f"{posix}/s.log",
                metadata_arguments=["run", "meta-fixture"],
                metadata_file=f"{posix}/meta.json",
                cleanup_path=f"{posix}/staged",
                docker_definition=stub,
            )
            script_path = d / "scan.sh"
            script_path.write_text(script_text.replace("\r\n", "\n"), encoding="utf-8", newline="\n")
            sync = d / "sync"
            sync.mkdir()
            env = dict(os.environ)
            env.update(
                PC_SYNC=sync.as_posix(),
                TRIVY_EXIT=str(trivy_exit),
                SYFT_EXIT=str(syft_exit),
                META_EXIT=str(meta_exit),
            )
            proc = _run_hidden([bash, script_path.as_posix()], env=env, timeout=60)
            return proc.returncode, d, script_path, staged

        code, both_dir, both_script, both_staged = run_scan(0, 0, "scan-ok")
        self.assertEqual(code, 0)
        self.assertEqual((both_dir / "t.log").read_text(encoding="utf-8").strip(), "trivy-out")
        self.assertEqual((both_dir / "s.log").read_text(encoding="utf-8").strip(), "syft-out")
        self.assertFalse(both_staged.exists())
        self.assertEqual((both_dir / "meta.json").read_text(encoding="utf-8").strip(), "meta-out")

        code_t, t_dir, _t_script, t_staged = run_scan(3, 0, "scan-trivy")
        self.assertEqual(code_t, 11)
        self.assertFalse((t_dir / "meta.json").exists())
        self.assertFalse(t_staged.exists())

        self.assertEqual(run_scan(0, 0, "scan-meta", meta_exit=5)[0], 14)
        self.assertEqual(run_scan(0, 4, "scan-syft")[0], 12)
        self.assertEqual(run_scan(3, 4, "scan-both")[0], 13)

        rerun_sync = both_dir / "sync-rerun"
        rerun_sync.mkdir()
        env = dict(os.environ)
        env.update(PC_SYNC=rerun_sync.as_posix(), TRIVY_EXIT="0", SYFT_EXIT="0", META_EXIT="0")
        rerun = _run_hidden([bash, both_script.as_posix()], env=env, timeout=60)
        self.assertEqual(rerun.returncode, 13)

    def test_dry_run_plans_audit_hardening_and_dockerfile(self) -> None:
        """Dry-run plans for invoke_scans.py / invoke_nuget_audit.py, hardening args, and Dockerfile checks."""
        bundle = self.work / "plan-bundle"
        bundle.mkdir()
        _write_json(
            bundle / "release-config.json",
            {
                "schema": 1,
                "version": "9.9.9",
                "bundleName": "plan-bundle",
                "imageTag": "premierecalendar:plan",
                "resourcePrefix": "planprefix",
                "sdkImage": "sdk-fixture",
                "runtimeImage": "rt-fixture",
                "trivyImage": "trivy-fixture",
                "syftImage": "syft-fixture",
            },
        )
        scans_proc = _run_hidden([sys.executable, "-B", str(RELEASE_DIR / "invoke_scans.py"), "--bundle", str(bundle), "--dry-run"])
        self.assertEqual(scans_proc.returncode, 0, scans_proc.stderr)
        scans_out = scans_proc.stdout
        for needle in ("premierecalendar-release-trivy-db", "DB directory only", "never deleted", "side by side", "older than 48 h"):
            self.assertIn(needle, scans_out)
        self.assertNotIn("scan cache volume", scans_out)

        audit_proc = _run_hidden(
            [sys.executable, "-B", str(RELEASE_DIR / "invoke_nuget_audit.py"), "--bundle", str(bundle), "--dry-run"]
        )
        self.assertEqual(audit_proc.returncode, 0, audit_proc.stderr)
        audit_out = audit_proc.stdout
        for needle in ("premierecalendar-release-nuget-packages", "never deleted", "HTTP cache on tmpfs"):
            self.assertIn(needle, audit_out)
        self.assertFalse((bundle / "release-nuget-audit.log").exists())

        audit_script = (RELEASE_DIR / "invoke_nuget_audit.py").read_text(encoding="utf-8")
        self.assertIn("--read-only", audit_script)
        self.assertIn("NUGET_HTTP_CACHE_PATH=/tmp/", audit_script)
        self.assertIn("NUGET_PACKAGES=/nuget-packages", audit_script)
        self.assertNotIn("NUGET_PACKAGES=/tmp", audit_script)

        dockerfile = (REPO_ROOT / "Dockerfile").read_text(encoding="utf-8")
        mounts = re.findall(
            r"(?m)^RUN --mount=type=cache,id=premierecalendar-nuget,target=/nuget-packages,sharing=locked \\\r?\n\s+dotnet (restore|publish)",
            dockerfile,
        )
        self.assertEqual(sorted(mounts), ["publish", "restore"])
        self.assertRegex(dockerfile, r"(?m)^ENV NUGET_PACKAGES=/nuget-packages\s*$")
        stages = re.split(r"(?m)^FROM ", dockerfile)
        self.assertNotIn("nuget-packages", stages[2])
        self.assertRegex(stages[3], r"(?m)^\s+'icu-libs'")
        self.assertIn("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false", stages[3])

    def test_failed_tests_postgres_major_and_schema_compare(self) -> None:
        """write_release_failed_tests, assert_release_postgres_major, and compare_schema_state.py."""
        failed_run = self.work / "failed-names"
        failed_run.mkdir()
        failed_names = failed_run / "failed-tests.txt"
        (failed_run / "Component.ctrf.json").write_text("{ broken", encoding="utf-8")
        (failed_run / "Unit.ctrf.json").write_text(
            json.dumps(
                {
                    "results": {
                        "tests": [
                            {"name": "A.Good", "status": "passed"},
                            {"name": "A.Bad(value: 1)", "status": "failed", "message": "text"},
                            {"name": "A.Bad(value: 2)", "status": "failed"},
                            {"name": "A.Later", "status": "skipped"},
                            {"name": "A.Broken", "status": "other"},
                        ]
                    }
                }
            ),
            encoding="utf-8",
        )
        with redirect_stderr(io.StringIO()):
            rc.write_release_failed_tests(failed_run, failed_names)
            self.assertEqual(failed_names.read_text(encoding="utf-8").splitlines(), ["A.Bad", "A.Broken"])
            rc.write_release_failed_tests(self.work / "missing", failed_names)
            rc.write_release_failed_tests(failed_run, "")
        self.assertIn(
            "rc.write_release_failed_tests(results_folder)",
            (RELEASE_DIR / "invoke_release_tests.py").read_text(encoding="utf-8"),
        )

        live19 = {"Config": {"Env": ["PG_MAJOR=19", "PG_VERSION=19.0"]}}
        rc.assert_release_postgres_major(live19, "postgres:19.0-alpine3.24@sha256:aa")
        with self.assertRaisesRegex(rc.ReleaseError, "runs PostgreSQL 19"):
            rc.assert_release_postgres_major(live19, "postgres:18.7-alpine3.24@sha256:aa")
        with self.assertRaisesRegex(rc.ReleaseError, "unknown"):
            rc.assert_release_postgres_major({"Config": {"Env": []}}, "postgres:19.0@sha256:aa")

        def run_compare(name: str, rows_after: int) -> int:
            d = self.work / name
            d.mkdir()
            tables = (
                "appparameters",
                "calendarfilterusage",
                "viewsyncgroups",
                "viewsyncdevices",
                "viewsyncgroupstate",
                "simklsyncstate",
            )
            for fname, schema, rows in (("before.txt", 4, 4), ("after.txt", 5, rows_after)):
                lines = [
                    f"SCHEMA_VERSION|{schema}",
                    f"schemamigrations|{rows}",
                    *[f"MIGRATION_HISTORY|{i}|m{i}|c{i}" for i in range(1, 5)],
                    *[f"PREF_FINGERPRINT|{t}|0|x" for t in tables],
                    "RETAINED_ITEM_ENRICHMENTS|0|x",
                ]
                (d / fname).write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")
            _write_json(
                d / "restore.json",
                {"restoreExitCode": 0, "inputPipeFailed": False, "timedOut": False, "backupSha256": "aa", "backupBytes": 1},
            )
            _write_json(d / "summary.json", {"DatabaseDumpSha256": "aa", "DatabaseDumpBytes": 1})
            proc = _run_hidden(
                [
                    sys.executable,
                    "-I",
                    "-B",
                    str(RELEASE_DIR / "compare_schema_state.py"),
                    "--before",
                    str(d / "before.txt"),
                    "--after",
                    str(d / "after.txt"),
                    "--output",
                    str(d / "report.json"),
                    "--restore-proof",
                    str(d / "restore.json"),
                    "--backup-summary",
                    str(d / "summary.json"),
                    "--old-schema",
                    "4",
                    "--new-schema",
                    "5",
                ]
            )
            return proc.returncode

        self.assertEqual(run_compare("schema-up", 5), 0)
        self.assertEqual(run_compare("schema-up-extra", 6), 1)

    def test_release_gates_wait_healthy_and_activation_completion(self) -> None:
        """Browser/skip/db-verify/trivy-coverage gates, wait_release_container_healthy, complete_release_activation."""
        gate = self.work / "gates"
        (gate / "browser-tests").mkdir(parents=True)
        (gate / "tests").mkdir(parents=True)
        commit = "a" * 40
        _write_json(
            gate / "browser-tests" / "Browser.ctrf.json",
            {"results": {"summary": {"passed": 2, "failed": 0, "other": 0, "pending": 0, "skipped": 0}}},
        )
        with self.assertRaisesRegex(rc.ReleaseError, "missing"):
            rg.assert_release_browser_results(gate, commit)

        hc.write_browser_source(
            gate / "browser-tests",
            {"head": commit, "clean": True},
            {"head": commit, "clean": True},
            False,
            False,
        )
        rg.assert_release_browser_results(gate, commit)
        with self.assertRaisesRegex(rc.ReleaseError, "release commit"):
            rg.assert_release_browser_results(gate, "b" * 40)

        hc.write_browser_source(
            gate / "browser-tests",
            {"head": commit, "clean": True},
            {"head": commit, "clean": True},
            True,
            False,
        )
        with self.assertRaisesRegex(rc.ReleaseError, "filtered"):
            rg.assert_release_browser_results(gate, commit)

        known = "PremiereCalendar.IntegrationTests.FileImageCacheTests.GetOrAddAsync_ReadOnlyMetadataKeepsThePlatformCommitAndBodyPairConsistent"
        skip_rows = [{"suite": "integration", "skipped": 1}]
        _write_json(gate / "tests" / "Integration.ctrf.json", {"results": {"tests": [{"name": known, "status": "skipped"}]}})
        with redirect_stdout(io.StringIO()):
            rg.assert_release_skipped_tests(gate, skip_rows)
        _write_json(gate / "tests" / "Integration.ctrf.json", {"results": {"tests": [{"name": "A.Other", "status": "skipped"}]}})
        with self.assertRaisesRegex(rc.ReleaseError, r"A\.Other"):
            rg.assert_release_skipped_tests(gate, skip_rows)

        with self.assertRaisesRegex(rc.ReleaseError, "missing"):
            rg.assert_release_database_verify(gate, 4)
        _write_json(gate / "smoke-database-verify.json", {"CurrentVersion": 4, "IsHealthy": True})
        rg.assert_release_database_verify(gate, 4)
        with self.assertRaisesRegex(rc.ReleaseError, "database verify"):
            rg.assert_release_database_verify(gate, 5)

        rg.assert_release_trivy_coverage({"Results": [{"Class": "os-pkgs"}, {"Class": "lang-pkgs"}]})
        with self.assertRaisesRegex(rc.ReleaseError, "empty"):
            rg.assert_release_trivy_coverage({"Results": None})

        # Unhealthy container wait fails after bounded timeout; healthy passes.
        health_state = {"status": "unhealthy"}
        sess = rc.ReleaseSession(
            repo_root=REPO_ROOT,
            api_runner=lambda **_kw: {"State": {"Status": "running", "Health": {"Status": health_state["status"]}}},
            sleep_fn=lambda _s: __import__("time").sleep(0.05),
        )
        with self.assertRaisesRegex(rc.ReleaseError, "not running and healthy"):
            rc.wait_release_container_healthy(sess, "backup", timeout_seconds=1, delay_seconds=1)
        health_state["status"] = "healthy"
        rc.wait_release_container_healthy(sess, "backup", timeout_seconds=1, delay_seconds=1)

        # Lost stack-update reply: complete_release_activation writes only when live state matches.
        installed = self.work / "installed"
        lost_ctx = rc.ReleaseContext(
            config={"stackId": 20, "expectedStackRevision": 32},
            version="1.0.0",
            bundle_name="lost",
            image_tag="lost:local",
            prefix="lost",
            bundle=self.work,
            bundle_wsl="/mnt/tmp",
            private=self.work / "private",
            installed=installed,
            repo=REPO_ROOT,
            source_archive=self.work / "s.tar",
            image_archive=self.work / "i.tar",
        )
        lost_req = {
            "attemptTag": "t",
            "SourceRevision": "s",
            "ImageConfigurationDigest": "sha256:new",
            "PreviousImageConfigurationDigest": "sha256:old",
            "ActivationRequestedUtc": "u",
        }
        live = {"rev": 32, "pin": "sha256:old"}

        def lost_api(path: str, **_kw: Any) -> Any:
            if path.endswith("/file"):
                return {"StackFileContent": f"image: {live['pin']}"}
            return {"Id": 20, "StackFileVersion": live["rev"], "Status": 1, "UpdateDate": 2}

        lost_sess = rc.ReleaseSession(repo_root=REPO_ROOT, api_runner=lost_api)
        self.assertIsNone(rc.complete_release_activation(lost_sess, lost_ctx, lost_req))
        self.assertFalse((installed / "activation.json").exists())
        live["rev"] = 33
        live["pin"] = "sha256:new"
        rc.complete_release_activation(lost_sess, lost_ctx, lost_req)
        self.assertEqual(json.loads((installed / "activation.json").read_text(encoding="utf-8"))["StackFileVersion"], 33)

    def test_initialize_release_secrets_and_close_release_helpers(self) -> None:
        """initialize_release.py secret refusals + pinned scanners, and close_release helpers + AST check."""

        def init_plan(key: str) -> subprocess.CompletedProcess[str]:
            return _run_hidden(
                [
                    sys.executable,
                    "-B",
                    str(RELEASE_DIR / "initialize_release.py"),
                    "--version",
                    "9.9.9",
                    "--expected-old-version",
                    "9.9.8",
                    "--expected-old-digest",
                    "sha256:" + ("a" * 64),
                    "--expected-stack-revision",
                    "1",
                    "--bundle-root",
                    str(self.work / "init"),
                    "--required-setting-key",
                    key,
                    "--required-setting-value",
                    "x",
                    "--dry-run",
                ]
            )

        self.assertEqual(init_plan("Sources.Trakt.Enabled").returncode, 0)
        for secret in (
            "Sources.Tmdb.BearerToken",
            "Sources.Simkl.ClientSecret",
            "Sources.Omdb.ApiKey",
            "Sources.Trakt.ClientId",
        ):
            with self.subTest(secret=secret):
                res = init_plan(secret)
                self.assertNotEqual(res.returncode, 0)
                self.assertIn("looks like a secret", res.stderr)

        init_text = (RELEASE_DIR / "initialize_release.py").read_text(encoding="utf-8")
        pinned = re.findall(r'"(aquasec/trivy|anchore/syft):[^"@]+@sha256:[0-9a-f]{64}"', init_text)
        self.assertEqual(len(pinned), 2)

        # Closure copy resume, overwrite refusal, checksum tamper refusal.
        closed = self.work / "closed"
        nas = self.work / "nas"
        closed.mkdir()
        nas.mkdir()
        (closed / "a.txt").write_text("evidence\n", encoding="utf-8", newline="\n")
        (closed / "SHA256SUMS").write_text(f"{_sha256(closed / 'a.txt')}  a.txt\n", encoding="utf-8", newline="\n")
        (nas / "a.txt.partial").write_text("evid", encoding="utf-8", newline="\n")
        rc.copy_release_artifacts(closed, nas, rc.get_release_checksummed_files(closed))
        self.assertEqual(_sha256(nas / "a.txt"), _sha256(closed / "a.txt"))
        self.assertFalse((nas / "a.txt.partial").exists())

        (nas / "a.txt").write_text("other\n", encoding="utf-8", newline="\n")
        with self.assertRaisesRegex(rc.ReleaseError, "refusing to overwrite"):
            rc.copy_release_artifacts(closed, nas, ["a.txt"])

        (closed / "a.txt").write_text("changed\n", encoding="utf-8", newline="\n")
        with self.assertRaisesRegex(rc.ReleaseError, "changed or is missing"):
            rc.get_release_checksummed_files(closed)

        # Labelled-only restore resource cleanup.
        removed: list[str] = []

        def cleanup_client(
            start_info: wsl_transport.WslStartInfo,
            input_text: str = "",  # noqa: ARG001
            timeout_seconds: float = 60.0,  # noqa: ARG001
            capture_output: bool = False,  # noqa: ARG001
            stdout_writer: Any = None,
            stderr_writer: Any = None,  # noqa: ARG001
        ) -> wsl_transport.WslClientResult:
            args = _extract_docker_args(start_info.arguments)
            if "inspect" in args:
                kind = args[0]
                label = "restore-mine" if kind == "container" else "restore-other"
                out = f"id-{kind} {label}\n"
                if stdout_writer is not None:
                    stdout_writer.write(out)
                return wsl_transport.WslClientResult(0, out, "", False, False, True, 1, True)
            removed.append(" ".join(args))
            return wsl_transport.WslClientResult(0, "", "", False, False, True, 1, True)

        cleanup_ctx = rc.ReleaseContext(
            config={},
            version="1.0.0",
            bundle_name="mine",
            image_tag="m:local",
            prefix="p",
            bundle=closed,
            bundle_wsl="/mnt/tmp",
            private=self.work / "closed.private",
            installed=closed / "installed",
            repo=REPO_ROOT,
            source_archive=closed / "s.tar",
            image_archive=closed / "i.tar",
        )
        cleanup_sess = rc.ReleaseSession(
            repo_root=REPO_ROOT,
            wsl_client_runner=cleanup_client,
            wsl_running_checker=lambda _d, **_kw: None,
        )
        with redirect_stderr(io.StringIO()):
            report = rc.remove_release_restore_resources(cleanup_sess, cleanup_ctx)
        self.assertEqual(removed, ["rm -f id-container"])
        self.assertIn("Not removed (label is not restore-mine): network p_restore_net", ";".join(report))

        # Normal (not resumed) closure calls _complete_closure at top level of apply_close_release.
        tree = ast.parse((RELEASE_DIR / "close_release.py").read_text(encoding="utf-8"))
        apply_fn = next(
            node for node in tree.body if isinstance(node, ast.FunctionDef) and node.name == "apply_close_release"
        )
        top_level_calls = [
            stmt.value.func.id
            for stmt in apply_fn.body
            if isinstance(stmt, ast.Assign)
            and isinstance(stmt.value, ast.Call)
            and isinstance(stmt.value.func, ast.Name)
        ]
        self.assertEqual(top_level_calls.count("_complete_closure"), 1)


if __name__ == "__main__":
    unittest.main()
