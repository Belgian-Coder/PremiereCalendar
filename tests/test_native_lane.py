"""Side-by-side migration of tests/NativeLane.Tests.ps1.

Tests the native feedback lane across eng/harness_common.py,
eng/test_with_postgres.py, and eng/static_checks_common.py without needing
an SDK, PostgreSQL, WSL, or Docker.
"""

from __future__ import annotations

import os
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import time
import unittest
from collections.abc import Callable
from pathlib import Path
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parent.parent
ENG_DIR = REPO_ROOT / "eng"
if str(ENG_DIR) not in sys.path:
    sys.path.insert(0, str(ENG_DIR))

import harness_common as hc  # noqa: E402
import static_checks_common as scc  # noqa: E402
import test_with_postgres as twp  # noqa: E402


def _remove_readonly(func: Callable[[str], object], path: str, _exc: BaseException) -> None:
    os.chmod(path, stat.S_IWRITE)
    func(path)


class NativeLaneTests(unittest.TestCase):
    """Maps to sections 1-8 of tests/NativeLane.Tests.ps1."""

    def setUp(self) -> None:
        self._saved_env = {k: os.environ.get(k) for k in ("BUILD_RELEASE_PROJECT_ROOT", "PC_HARNESS_LANE")}
        for key in self._saved_env:
            os.environ.pop(key, None)
        self.addCleanup(self._restore_env)

        self.temp_base = Path(tempfile.gettempdir()).resolve()
        self.sandbox = Path(tempfile.mkdtemp(prefix="pc-native-")).resolve()
        self.addCleanup(self._cleanup_sandbox)

    def _restore_env(self) -> None:
        for key, value in self._saved_env.items():
            if value is not None:
                os.environ[key] = value
            else:
                os.environ.pop(key, None)

    def _cleanup_sandbox(self) -> None:
        full = self.sandbox.resolve()
        if full.exists() and full.is_relative_to(self.temp_base):
            shutil.rmtree(full, onexc=_remove_readonly)

    def test_host_lane_platform_storage_and_budget(self) -> None:
        # NativeLane.Tests.ps1: section 1
        self.assertEqual(hc.resolve_host_lane("Auto", is_windows_host=True, env={}), "Wsl")
        self.assertEqual(hc.resolve_host_lane("Auto", is_windows_host=False, env={}), "Native")
        self.assertEqual(hc.resolve_host_lane("Wsl", is_windows_host=False, env={}), "Wsl")
        self.assertEqual(hc.resolve_host_lane("Native", is_windows_host=True, env={}), "Native")

        platform = hc.get_native_platform("macos", "arm64")
        self.assertEqual(platform.rid, "osx-arm64")
        self.assertEqual(platform.name, "macos-arm64")
        self.assertEqual(hc.get_native_platform("linux", "x64").rid, "linux-x64")

        context = hc.get_harness_context(REPO_ROOT)
        storage = hc.get_native_storage(context, platform)
        linux_storage = hc.get_native_storage(context, hc.get_native_platform("linux", "x64"))
        self.assertNotEqual(storage.build_directory, linux_storage.build_directory)
        self.assertRegex(str(storage.build_directory), r"native-macos-arm64$")
        self.assertTrue(storage.build_directory.is_relative_to(context.root / "artifacts"))

        self.assertEqual(hc.get_native_budget("auto", cpu_count=12), 6)
        self.assertEqual(hc.get_native_budget("auto", cpu_count=2), 2)
        self.assertEqual(hc.get_native_budget("auto", cpu_count=200), 64)
        self.assertEqual(hc.get_native_budget("3", cpu_count=12), 3)

    def test_native_plan_fields_and_refusals(self) -> None:
        # NativeLane.Tests.ps1: section 2
        plan = twp.plan_test_run(
            twp.TestRunOptions(projects=("Unit",), filters=("ViewSync",), lane="Native"),
            root=REPO_ROOT,
            env={},
        )
        payload = plan.plan_payload
        self.assertEqual(payload["Lane"], "native")
        self.assertIn("UnitTests", payload["Projects"])
        for prop in (
            "Dotnet",
            "Sdk",
            "SdkRequired",
            "PostgresBin",
            "BuildOutput",
            "RuntimeIdentifier",
            "Results",
            "Acceptance",
        ):
            self.assertIn(prop, payload, f"Native plan missing {prop}.")
        for forbidden in ("WslDistribution", "DevImage", "PostgreSqlImage", "SourceMount"):
            self.assertNotIn(forbidden, payload, f"Native plan unexpectedly contains {forbidden}.")
        self.assertRegex(" ".join(payload["RunnerArguments"]), r"-method \*ViewSync\* -maxThreads \d+$")
        self.assertRegex(payload["BuildOutput"], r"artifacts[\\/]build[\\/]native-")
        self.assertRegex(" ".join(payload["BuildArguments"]), r"-maxcpucount:\d+")
        self.assertIn("feedback only", payload["Acceptance"])

        with self.assertRaisesRegex(ValueError, "Browser"):
            twp.plan_test_run(
                twp.TestRunOptions(projects=("Browser",), lane="Native"),
                root=REPO_ROOT,
                env={},
            )
        with self.assertRaisesRegex(ValueError, "WSL/container lane only"):
            twp.plan_test_run(
                twp.TestRunOptions(
                    lane="Native",
                    wsl_distribution="X",
                    explicit_container_flags=frozenset({"--wsl-distribution"}),
                ),
                root=REPO_ROOT,
                env={},
            )

    def test_postgres_bin_resolution(self) -> None:
        # NativeLane.Tests.ps1: section 3
        good = self.sandbox / "pg" / "bin"
        partial = self.sandbox / "partial" / "bin"
        for directory in (good, partial):
            directory.mkdir(parents=True)
            for tool in ("initdb", "pg_ctl", "postgres", "psql"):
                (directory / tool).write_text("", encoding="utf-8", newline="\n")
        (partial / "psql").unlink()

        found = hc.resolve_postgres_bin(candidates=[str(self.sandbox / "none"), str(partial), str(good)])
        self.assertTrue(found.ok)
        self.assertEqual(found.bin, good.resolve())
        self.assertTrue(hc.resolve_postgres_bin(str(self.sandbox / "pg")).ok)

        missing = hc.resolve_postgres_bin(candidates=[str(partial)])
        self.assertFalse(missing.ok)
        self.assertIsNotNone(missing.error)
        assert missing.error is not None
        self.assertIn("missing psql", missing.error)
        self.assertIn("Nothing is installed", missing.error)

        explicit = hc.resolve_postgres_bin(str(self.sandbox / "nowhere"))
        self.assertFalse(explicit.ok)
        self.assertIsNotNone(explicit.error)
        assert explicit.error is not None
        self.assertIn("nowhere", explicit.error)

    def test_sdk_selection_from_global_json(self) -> None:
        # NativeLane.Tests.ps1: section 4
        required = hc.get_required_sdk(REPO_ROOT)
        self.assertRegex(required.version, r"^\d+\.\d+\.\d+$")
        major, minor, patch = (int(part) for part in required.version.split("."))
        newer = f"{major}.{minor}.{patch + 100}"
        chosen = hc.select_sdk(
            [f"{major - 1}.0.100", f"{major}.{minor}.{patch}-preview.1", required.version, newer, f"{major}.{minor + 1}.0"],
            required,
        )
        self.assertEqual(chosen, newer)
        self.assertIsNone(hc.select_sdk([f"{major - 1}.0.100", f"{major}.{minor + 1}.100"], required))

        fake_dotnet = self.sandbox / "dotnet"
        fake_dotnet.write_text("", encoding="utf-8", newline="\n")
        sdk_ok = hc.resolve_dotnet(
            REPO_ROOT,
            candidates=[str(fake_dotnet)],
            probe=True,
            list_sdks=lambda _p: [required.version],
        )
        self.assertTrue(sdk_ok.ok)
        self.assertEqual(sdk_ok.sdk, required.version)
        self.assertEqual(sdk_ok.path, str(fake_dotnet))

        sdk_bad = hc.resolve_dotnet(
            REPO_ROOT,
            candidates=[str(fake_dotnet), str(self.sandbox / "absent")],
            probe=True,
            list_sdks=lambda _p: ["9.0.100"],
        )
        self.assertFalse(sdk_bad.ok)
        self.assertIsNotNone(sdk_bad.error)
        assert sdk_bad.error is not None
        self.assertIn("global.json", sdk_bad.error)
        self.assertIn("Nothing is installed", sdk_bad.error)

        planned = hc.resolve_dotnet(REPO_ROOT, candidates=[str(self.sandbox / "absent")])
        self.assertFalse(planned.ok)

    def test_native_cache_identity_and_reuse(self) -> None:
        # NativeLane.Tests.ps1: section 5
        id_a = hc.get_native_environment_id("11.0.100", "osx-arm64", "postgres 18.6")
        self.assertRegex(id_a, r"^sha256:[0-9a-f]{64}$")
        self.assertNotEqual(id_a, hc.get_native_environment_id("11.0.101", "osx-arm64", "postgres 18.6"))
        self.assertNotEqual(id_a, hc.get_native_environment_id("11.0.100", "linux-x64", "postgres 18.6"))
        self.assertNotEqual(id_a, hc.get_native_environment_id("11.0.100", "osx-arm64", "postgres 18.7"))

        inputs = hc.new_native_cache_inputs(
            "a" * 64, ["Unit", "Component"], ["X"], [], "", [], "Release", True, "11.0.100", "osx-arm64"
        )
        other = hc.new_native_cache_inputs(
            "a" * 64, ["Component", "Unit"], ["X"], [], "", [], "Release", True, "11.0.100", "osx-arm64"
        )
        self.assertEqual(hc.get_result_inputs_hash(inputs), hc.get_result_inputs_hash(other))

        mutations = [
            ("manifest", "b" * 64),
            ("configuration", "Debug"),
            ("runtimeAsync", False),
            ("sdk", "11.0.101"),
            ("rid", "linux-arm64"),
            ("filter", ["Y"]),
            ("lane", "wsl"),
            ("maxThreads", "2"),
            ("utcDate", "2026-01-01"),
        ]
        for field_name, new_value in mutations:
            baseline = hc.new_native_cache_inputs(
                "a" * 64, ["Unit", "Component"], ["X"], [], "", [], "Release", True, "11.0.100", "osx-arm64"
            )
            changed = dict(baseline)
            changed[field_name] = new_value
            self.assertNotEqual(
                hc.get_result_inputs_hash(changed),
                hc.get_result_inputs_hash(baseline),
                f"Cache input '{field_name}' did not affect hash.",
            )

        dated = hc.new_native_cache_inputs(
            "a" * 64, ["Unit"], [], [], "", [], "Release", True, "11.0.100", "osx-arm64", "4", "2026-11-22"
        )
        self.assertEqual(dated["maxThreads"], "4")
        self.assertEqual(dated["utcDate"], "2026-11-22")
        self.assertEqual(dated["schema"], 2)
        default_dated = hc.new_native_cache_inputs(
            "a" * 64, ["Unit"], [], [], "", [], "Release", True, "11.0.100", "osx-arm64"
        )
        self.assertEqual(default_dated["utcDate"], hc.get_cache_utc_date())

        results_dir = self.sandbox / "test-results"
        folder = results_dir / "20261122-010203"
        folder.mkdir(parents=True)
        (folder / "Unit.ctrf.json").write_text(
            '{"results":{"summary":{"tests":3,"failed":0,"other":0,"pending":0}}}',
            encoding="utf-8",
            newline="\n",
        )
        key_hash = hc.get_result_inputs_hash(other)
        hc.write_result_key(folder, other, key_hash, id_a, ["Unit"])
        hits = hc.find_reusable_results(results_dir, key_hash, ["Unit"])
        self.assertEqual(len(hits), 1)
        self.assertEqual(hits[0].image_id, id_a)
        other_sdk_id = hc.get_native_environment_id("11.0.101", "osx-arm64", "postgres 18.6")
        self.assertEqual([h for h in hits if h.image_id == other_sdk_id], [])

    def test_select_runnable_follow_ups(self) -> None:
        # NativeLane.Tests.ps1: section 6
        commands = [
            scc.FollowUpCommand("App", Path("/r/eng/wsl-docker.ps1"), ("check",)),
            scc.FollowUpCommand("Tests", Path("/r/eng/Test-WithPostgres.ps1"), ("-Project", "Unit")),
        ]
        mac = scc.select_runnable_follow_ups(commands, is_windows_host=False)
        self.assertEqual(mac.lane, "native")
        self.assertEqual(len(mac.run), 1)
        self.assertEqual(mac.run[0].label, "Tests")
        self.assertEqual(len(mac.skipped), 1)
        self.assertEqual(len(scc.select_runnable_follow_ups(commands, is_windows_host=True).run), 2)

    def test_throwaway_postgres_cleanup_order_and_failures(self) -> None:
        # NativeLane.Tests.ps1: section 7
        calls: list[str] = []
        directory_at_stop: bool | None = None
        fail_step: str | None = None
        last_initdb_dir: Path | None = None

        def stub_runner(
            file: str,
            args: list[str] | tuple[str, ...] = (),
            *,
            environment=None,
            timeout_seconds: int = 60,
            log_path=None,
            echo: bool = False,
            working_directory=None,
        ) -> hc.NativeCommandResult:
            tool = Path(file).stem
            step = f"pg_ctl-{args[0]}" if tool == "pg_ctl" else tool
            calls.append(step)
            nonlocal directory_at_stop, last_initdb_dir
            if step == "initdb":
                data_dir = Path(args[1])
                last_initdb_dir = data_dir.parent
                data_dir.mkdir(parents=True, exist_ok=True)
            if step == "pg_ctl-stop":
                directory_at_stop = Path(args[2]).parent.exists()
            code = 1 if fail_step == step else 0
            return hc.NativeCommandResult(exit_code=code, output="1\n" if step == "psql" else "", timed_out=False)

        seen: dict[str, str] = {}
        password_text = ""
        mode_int = 0
        folder: Path | None = None

        def body(variables: dict[str, str]) -> None:
            nonlocal seen, password_text, mode_int, folder
            seen = dict(variables)
            pw_path = Path(variables["PREMIERECALENDAR_TEST_POSTGRES_PASSWORD_FILE"])
            password_text = pw_path.read_text(encoding="utf-8")
            mode_int = 0o600 if os.name == "nt" else stat.S_IMODE(pw_path.stat().st_mode)
            folder = pw_path.parent

        hc.invoke_with_native_postgres("/nonexistent/bin", body, temp_root=self.sandbox, command_runner=stub_runner)
        self.assertEqual(calls, ["initdb", "pg_ctl-start", "psql", "pg_ctl-stop"])
        self.assertIs(directory_at_stop, True)
        assert folder is not None
        self.assertFalse(folder.exists())
        self.assertRegex(
            seen["PREMIERECALENDAR_TEST_POSTGRES"],
            r"^Host=127\.0\.0\.1;Port=\d+;Database=postgres;Username=premierecalendar;",
        )
        self.assertRegex(password_text, r"^[0-9a-f]{32}$")
        self.assertNotIn(password_text, seen["PREMIERECALENDAR_TEST_POSTGRES"])
        self.assertEqual(mode_int, 0o600)

        # Exercise POSIX chmod(0600) call even on Windows hosts.
        pw_probe = self.sandbox / "pw-probe"
        with mock.patch("harness_common.os.name", "posix"), mock.patch("harness_common.os.chmod") as chmod_mock:
            hc.set_private_file(pw_probe, "secret-value")
        chmod_mock.assert_called_once()
        self.assertEqual(str(chmod_mock.call_args.args[0]).replace("/", os.sep), str(pw_probe))
        self.assertEqual(chmod_mock.call_args.args[1], stat.S_IRUSR | stat.S_IWUSR)

        # Failing body still stops the server and removes its folder.
        calls.clear()
        folder = None

        def exploding_body(variables: dict[str, str]) -> None:
            nonlocal folder
            folder = Path(variables["PREMIERECALENDAR_TEST_POSTGRES_PASSWORD_FILE"]).parent
            raise RuntimeError("suite exploded")

        with self.assertRaisesRegex(RuntimeError, "suite exploded"):
            hc.invoke_with_native_postgres(
                "/nonexistent/bin", exploding_body, temp_root=self.sandbox, command_runner=stub_runner
            )
        self.assertEqual(calls, ["initdb", "pg_ctl-start", "psql", "pg_ctl-stop"])
        assert folder is not None
        self.assertFalse(folder.exists())

        # Readiness failure times out within bound and still stops and removes folder.
        calls.clear()
        fail_step = "psql"
        t0 = time.monotonic()
        with self.assertRaisesRegex(hc.HarnessError, "did not become ready"):
            hc.invoke_with_native_postgres(
                "/nonexistent/bin",
                lambda _vars: self.fail("body must not run"),
                ready_seconds=1,
                temp_root=self.sandbox,
                command_runner=stub_runner,
            )
        self.assertLess(time.monotonic() - t0, 20.0)
        self.assertIn("pg_ctl-stop", calls)

        # initdb failure: nothing to stop, no leftover pcpg-* folder.
        calls.clear()
        last_initdb_dir = None
        fail_step = "initdb"
        with self.assertRaisesRegex(hc.HarnessError, "initdb failed"):
            hc.invoke_with_native_postgres(
                "/nonexistent/bin",
                lambda _vars: self.fail("body must not run"),
                temp_root=self.sandbox,
                command_runner=stub_runner,
            )
        self.assertEqual(calls, ["initdb"])
        self.assertIsNotNone(last_initdb_dir)
        assert last_initdb_dir is not None
        self.assertFalse(last_initdb_dir.exists())
        effective_root = Path("/tmp") if (len(str(self.sandbox)) + 40 > 100 and Path("/tmp").is_dir()) else self.sandbox
        if effective_root == self.sandbox:
            self.assertEqual(list(self.sandbox.glob("pcpg-*")), [])

        fail_step = None
        with self.assertRaisesRegex(hc.HarnessError, "Refusing"):
            hc.remove_native_postgres_directory(self.sandbox, self.sandbox.parent)

    @unittest.skipUnless(os.name == "nt", "Windows refusal check")
    def test_native_command_refused_on_windows(self) -> None:
        with self.assertRaisesRegex(hc.HarnessError, "macOS or Linux"):
            hc.invoke_native_command(sys.executable, ["-B", "-c", "pass"])

    @unittest.skipIf(os.name == "nt", "POSIX watchdog and native process boundary only run on macOS/Linux")
    def test_posix_watchdog_and_process_boundary(self) -> None:
        # NativeLane.Tests.ps1: section 8
        orphan_dir = self.sandbox / "pcpg-0123456789ab"
        (orphan_dir / "data").mkdir(parents=True)
        parent = subprocess.Popen(["/bin/sh", "-c", "sleep 60"], shell=False, start_new_session=True)
        dog = hc.start_native_watchdog(parent.pid, orphan_dir, "/usr/bin/true", orphan_dir / "data")
        self.assertIsNotNone(dog)
        assert dog is not None
        try:
            time.sleep(1.5)
            self.assertIsNone(dog.poll(), "Watchdog exited while parent was still alive.")
            self.assertTrue(orphan_dir.exists(), "Watchdog removed folder while parent was alive.")
            parent.kill()
            parent.wait(timeout=5)
            deadline = time.monotonic() + 15.0
            while orphan_dir.exists() and time.monotonic() < deadline:
                time.sleep(0.2)
            self.assertFalse(orphan_dir.exists(), "Watchdog did not remove folder after parent died.")
            dog.wait(timeout=5)
            self.assertIsNotNone(dog.poll(), "Watchdog kept running after cleanup.")
        finally:
            if parent.poll() is None:
                parent.kill()
                parent.wait(timeout=5)
            if dog.poll() is None:
                dog.kill()
                dog.wait(timeout=5)

        run = hc.invoke_native_command(
            "/bin/sh",
            ["-c", 'echo out; echo err 1>&2; echo "$PC_NATIVE_PROBE"; exit 3'],
            environment={"PC_NATIVE_PROBE": "probe-value"},
            timeout_seconds=20,
        )
        self.assertEqual(run.exit_code, 3)
        self.assertIn("out", run.output)
        self.assertIn("err", run.output)
        self.assertIn("probe-value", run.output)
        self.assertFalse(run.timed_out)

        log_path = self.sandbox / "run.log"
        slow = hc.invoke_native_command(
            "/bin/sh",
            ["-c", "echo started; sleep 30"],
            timeout_seconds=1,
            log_path=log_path,
        )
        self.assertTrue(slow.timed_out)
        self.assertEqual(slow.exit_code, 124)
        self.assertIn("TIMEOUT", log_path.read_text(encoding="utf-8"))
        self.assertIsNotNone(re.search(r"started", log_path.read_text(encoding="utf-8")))


if __name__ == "__main__":
    unittest.main()
