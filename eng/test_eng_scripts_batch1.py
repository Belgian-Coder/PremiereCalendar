"""Comprehensive offline unittest suite for PremiereCalendar Batch 1 Python eng/ scripts.

No live Docker, WSL, PostgreSQL, or PC-MARC calls are performed.
"""

from __future__ import annotations

import gzip
import io
import json
import os
import subprocess
import sys
import tarfile
import tempfile
import unittest
from datetime import UTC, datetime
from pathlib import Path
from unittest import mock

ENG_DIR = Path(__file__).resolve().parent
REPO_ROOT = ENG_DIR.parent
if str(ENG_DIR) not in sys.path:
    sys.path.insert(0, str(ENG_DIR))

import harness_common as hc  # noqa: E402
import invoke_static_checks  # noqa: E402
import invoke_validation  # noqa: E402
import python_common  # noqa: E402
import read_calendar_performance as rcp  # noqa: E402
import run_with_sdk_cache  # noqa: E402
import static_checks_common as scc  # noqa: E402
import test_docs  # noqa: E402
import test_on_old_code  # noqa: E402
import test_quick  # noqa: E402
import test_script_syntax  # noqa: E402
import test_with_postgres as twp  # noqa: E402
import workspace_maintenance as wm  # noqa: E402
import wsl_docker  # noqa: E402
import wsl_transport  # noqa: E402

CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
BATCH1_SCRIPTS: tuple[str, ...] = (
    "harness_common.py",
    "python_common.py",
    "static_checks_common.py",
    "wsl_transport.py",
    "wsl_docker.py",
    "run_with_sdk_cache.py",
    "invoke_static_checks.py",
    "invoke_validation.py",
    "read_calendar_performance.py",
    "test_docs.py",
    "test_on_old_code.py",
    "test_quick.py",
    "test_script_syntax.py",
    "test_with_postgres.py",
    "workspace_maintenance.py",
)


def _fake_git_for_repo(root: Path, common_dir: Path | None = None):
    common = common_dir or (root / ".git")

    def runner(_path: Path | str, args: list[str], **_kwargs: object) -> hc.GitMetadataResult:
        if args == ["rev-parse", "--git-common-dir"]:
            return hc.GitMetadataResult(0, f"{common}\n")
        return hc.GitMetadataResult(1, "")

    return runner


def _make_minimal_repo(base: Path) -> Path:
    repo = base / "repo"
    (repo / ".git").mkdir(parents=True)
    (repo / "eng").mkdir(parents=True)
    (repo / "PremiereCalendar").mkdir(parents=True)
    (repo / "tests" / "PremiereCalendar.UnitTests").mkdir(parents=True)
    (repo / "tests" / "PremiereCalendar.ComponentTests").mkdir(parents=True)
    (repo / "tests" / "PremiereCalendar.IntegrationTests").mkdir(parents=True)
    pg_digest = "postgres:18.0-alpine@sha256:" + ("a" * 64)
    (repo / "compose.yaml").write_text(f"services:\n  database:\n    image: {pg_digest}\n", encoding="utf-8")
    (repo / "compose.dev.yaml").write_text(f"services:\n  database:\n    image: {pg_digest}\n", encoding="utf-8")
    (repo / "compose.postgres19-candidate.yaml").write_text(
        f"services:\n  database:\n    image: postgres:19.0-alpine@sha256:{'b' * 64}\n", encoding="utf-8"
    )
    (repo / "global.json").write_text(json.dumps({"sdk": {"version": "11.0.100", "rollForward": "patch"}}), encoding="utf-8")
    return repo


class TestCliHelpAndEncoding(unittest.TestCase):
    def test_all_scripts_help_from_different_cwd(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            kwargs: dict[str, object] = {
                "cwd": tmp,
                "capture_output": True,
                "text": True,
                "encoding": "utf-8",
                "timeout": 30,
                "shell": False,
            }
            if CREATE_NO_WINDOW:
                kwargs["creationflags"] = CREATE_NO_WINDOW
            for name in BATCH1_SCRIPTS:
                with self.subTest(script=name):
                    completed = subprocess.run([sys.executable, "-B", str(ENG_DIR / name), "--help"], **kwargs)
                    self.assertEqual(completed.returncode, 0, completed.stderr)
                    self.assertIn("usage:", completed.stdout.lower())

    def test_all_scripts_utf8_no_bom_and_lf(self) -> None:
        for name in (*BATCH1_SCRIPTS, "test_eng_scripts_batch1.py"):
            with self.subTest(script=name):
                raw = (ENG_DIR / name).read_bytes()
                self.assertFalse(raw.startswith(b"\xef\xbb\xbf"), f"BOM found in {name}")
                self.assertNotIn(b"\r", raw, f"CR found in {name}")


class TestWslTransport(unittest.TestCase):
    def test_validate_wsl_distribution(self) -> None:
        self.assertEqual(wsl_transport.validate_wsl_distribution("PC-MARC-Dev"), "PC-MARC-Dev")
        self.assertEqual(wsl_transport.validate_wsl_distribution("Ubuntu-24.04"), "Ubuntu-24.04")
        for bad in ("", "-bad", "foo bar", "foo;id", "../x"):
            with self.assertRaises(wsl_transport.WslTransportError):
                wsl_transport.validate_wsl_distribution(bad)

    def test_build_wsl_invocation_normalizes_crlf_and_bounds(self) -> None:
        args, script, remaining = wsl_transport.build_wsl_invocation(
            "echo hi\r\necho bye\r\n",
            wsl_distribution="Ubuntu-24.04",
            timeout_seconds=120,
            cleanup_grace_seconds=20,
            elapsed_seconds=5.0,
        )
        self.assertEqual(args[:4], ["-d", "Ubuntu-24.04", "--exec", "timeout"])
        self.assertIn("--kill-after=20s", args)
        self.assertIn("90s", args)
        self.assertNotIn("\r", script)
        self.assertTrue(script.startswith("unset DOCKER_CONTEXT; export DOCKER_HOST=unix:///var/run/docker.sock\n"))
        self.assertTrue(script.endswith("# end of script\n"))
        self.assertAlmostEqual(remaining, 115.0, delta=0.5)

    def test_assert_wsl_running_handles_nul_padding(self) -> None:
        def fake_runner(_start, **_kwargs):
            return wsl_transport.WslClientResult(0, "\ufeffPC-MARC-Dev\x00\r\nUbuntu-24.04\r\n", "", False, False, True, 42, True)

        wsl_transport.assert_wsl_running("PC-MARC-Dev", client_runner=fake_runner, wsl_exe="wsl.exe")
        with self.assertRaises(wsl_transport.WslTransportError):
            wsl_transport.assert_wsl_running("Missing-Distro", client_runner=fake_runner, wsl_exe="wsl.exe")

    def test_assert_wsl_transport_completion_rejections(self) -> None:
        timed_out = wsl_transport.WslClientResult(None, "", "", True, False, False, 10, False)
        with self.assertRaises(wsl_transport.WslTransportError):
            wsl_transport.assert_wsl_transport_completion(timed_out, 30)
        input_err = wsl_transport.WslClientResult(0, "", "", False, True, True, 11, True)
        with self.assertRaises(wsl_transport.WslTransportError):
            wsl_transport.assert_wsl_transport_completion(input_err, 30)
        ok = wsl_transport.WslClientResult(7, "out", "", False, False, True, 12, True)
        self.assertEqual(wsl_transport.assert_wsl_transport_completion(ok, 30), 7)

    def test_invoke_wsl_client_real_child_pipes(self) -> None:
        start = wsl_transport.WslStartInfo(
            executable=sys.executable,
            arguments=("-B", "-c", "import sys; d=sys.stdin.read(); sys.stdout.write('OUT:'+d); sys.stderr.write('ERR')"),
            unicode_output=False,
        )
        result = wsl_transport.invoke_wsl_client(start, input_text="hello", timeout_seconds=15.0, capture_output=True)
        self.assertEqual(result.exit_code, 0)
        self.assertEqual(result.output, "OUT:hello")
        self.assertEqual(result.stderr, "ERR")
        self.assertTrue(result.output_drained)
        self.assertFalse(result.timed_out)
        self.assertFalse(result.input_failed)


class TestPythonCommon(unittest.TestCase):
    def test_store_stub_detection(self) -> None:
        self.assertTrue(python_common.is_python_store_stub(r"C:\Users\u\AppData\Local\Microsoft\WindowsApps\python.exe"))
        self.assertTrue(python_common.is_python_store_stub(r"C:\Users\u\AppData\Local\Microsoft\WindowsApps\python3.12.exe"))
        self.assertFalse(python_common.is_python_store_stub(r"C:\Users\u\.local\bin\python3.12.exe"))

    def test_select_candidate_skips_stubs_and_bad_probes(self) -> None:
        candidates = [
            r"C:\WindowsApps\python3.exe",
            r"C:\old\python3.exe",
            r"C:\good\python3.12.exe",
        ]
        selected = python_common.select_python_candidate(candidates, probe=lambda p: "good" in p)
        self.assertEqual(selected, r"C:\good\python3.12.exe")

    def test_real_interpreter_probe(self) -> None:
        self.assertTrue(python_common.test_python_interpreter(sys.executable, minimum=(3, 12)))
        self.assertFalse(python_common.test_python_interpreter(sys.executable, minimum=(99, 0)))

    def test_resolve_python_executable_with_fake_finder(self) -> None:
        found = python_common.resolve_python_executable(
            probe=lambda p: p == r"C:\real\python3.exe",
            which_all=lambda n: [r"C:\WindowsApps\python3.exe", r"C:\real\python3.exe"] if n == "python3" else [],
        )
        self.assertEqual(found, r"C:\real\python3.exe")


class TestRunWithSdkCache(unittest.TestCase):
    def test_invalid_owner_and_missing_command_exit_29(self) -> None:
        with self.assertRaises(run_with_sdk_cache.SdkCacheError) as ctx:
            run_with_sdk_cache.plan_sdk_cache(["echo"], owner="bad owner!")
        self.assertEqual(ctx.exception.exit_code, 29)
        with self.assertRaises(run_with_sdk_cache.SdkCacheError) as ctx2:
            run_with_sdk_cache.plan_sdk_cache([], owner="valid_owner-1")
        self.assertEqual(ctx2.exception.exit_code, 29)

    def test_dry_run_writes_nothing(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            cache = Path(tmp) / "build" / ".sdk-cache"
            buf = io.StringIO()
            with mock.patch.dict(os.environ, {"PC_SDK_CACHE_OWNER": "vol-1"}), mock.patch("sys.stdout", buf):
                rc = run_with_sdk_cache.main(["--cache-dir", str(cache), "--dry-run", "--json", "--", "dotnet", "--info"])
            self.assertEqual(rc, 0)
            self.assertFalse(cache.parent.exists())
            data = json.loads(buf.getvalue())
            self.assertTrue(data["dryRun"])
            self.assertEqual(data["expectedMarker"], "PremiereCalendarSdkCache:v1:vol-1")

    def test_apply_initializes_reuses_and_refuses_foreign_owner(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            cache = Path(tmp) / "build" / ".sdk-cache"
            captured: list[tuple[list[str], dict[str, str]]] = []

            def fake_runner(cmd: list[str], env: dict[str, str]) -> int:
                captured.append((cmd, env))
                return 0

            plan = run_with_sdk_cache.plan_sdk_cache(["dotnet", "build"], owner="owner-a", cache_dir=cache)
            self.assertEqual(run_with_sdk_cache.apply_sdk_cache(plan, runner=fake_runner), 0)
            self.assertEqual((cache / ".owner").read_bytes(), b"PremiereCalendarSdkCache:v1:owner-a")
            self.assertTrue((cache / "dotnet").is_dir())
            self.assertTrue((cache / "nuget-plugins").is_dir())
            self.assertEqual(captured[0][1]["DOTNET_CLI_HOME"], str(cache / "dotnet"))
            self.assertEqual(captured[0][1]["DOTNET_CLI_TELEMETRY_OPTOUT"], "1")

            # Reuse with matching owner succeeds.
            self.assertEqual(run_with_sdk_cache.apply_sdk_cache(plan, runner=fake_runner), 0)

            # Foreign owner is preserved and refused.
            foreign = run_with_sdk_cache.plan_sdk_cache(["dotnet", "build"], owner="owner-b", cache_dir=cache)
            with self.assertRaises(run_with_sdk_cache.SdkCacheError) as ctx:
                run_with_sdk_cache.apply_sdk_cache(foreign, runner=fake_runner)
            self.assertEqual(ctx.exception.exit_code, 29)
            self.assertEqual((cache / ".owner").read_bytes(), b"PremiereCalendarSdkCache:v1:owner-a")


class TestHarnessCommon(unittest.TestCase):
    def test_bash_literal_and_auto_budget(self) -> None:
        self.assertEqual(hc.bash_literal("a'b"), "'a'\\''b'")
        self.assertEqual(hc.get_auto_budget_from_cpus(1), "2")
        self.assertEqual(hc.get_auto_budget_from_cpus(12), "6")
        self.assertEqual(hc.get_auto_budget_from_cpus(256), "64")

    def test_context_storage_and_preflight(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = _make_minimal_repo(Path(tmp))
            ctx = hc.get_harness_context(repo, env={}, git_runner=_fake_git_for_repo(repo))
            self.assertEqual(ctx.compose_project, "premierecalendar-dev")
            storage = hc.get_harness_storage(ctx, cache_flavor="glibc", no_runtime_async=True, watcher=True)
            self.assertIn("glibc-sync-watch", storage.build_volume)
            self.assertEqual(storage.mirror_state_folder, "watch-mirror")
            pf = hc.get_harness_preflight("my-image:latest")
            self.assertIn("docker info", pf)
            self.assertIn("my-image:latest", pf)

    def test_manifest_roundtrip_and_diff(self) -> None:
        blob1 = "1" * 40
        blob2 = "2" * 40
        blob3 = "3" * 40
        old = {"a.cs": blob1, "b.cs": blob2}
        new = {"a.cs": blob1, "b.cs": blob3, "c.cs": blob1}
        text = hc.manifest_to_text(new)
        self.assertEqual(hc.manifest_from_text(text), new)
        self.assertIsNone(hc.manifest_from_text("invalid line"))
        diff = hc.compare_manifest(old, new)
        self.assertEqual(diff.changed, ("b.cs", "c.cs"))
        self.assertEqual(diff.deleted, ())
        self.assertEqual(diff.unchanged, 1)

    def test_source_tar_preserves_modes(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "script.sh").write_bytes(b"#!/bin/sh\necho ok\n")
            (root / "app.cs").write_bytes(b"class C {}\r\n")
            tar_path = root / "out.tar"
            hc.new_source_tar(root, tar_path, ["script.sh", "app.cs"])
            with tarfile.open(tar_path, "r") as tf:
                members = {m.name: m for m in tf.getmembers()}
                self.assertEqual(members["script.sh"].mode, 0o755)
                self.assertEqual(members["app.cs"].mode, 0o644)
                self.assertEqual(tf.extractfile("app.cs").read(), b"class C {}\r\n")

    def test_invoke_mirrored_wsl_retries_once_on_exit_51(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = _make_minimal_repo(Path(tmp))
            (repo / "a.txt").write_text("hello", encoding="utf-8")
            ctx = hc.get_harness_context(repo, env={}, git_runner=_fake_git_for_repo(repo))
            storage = hc.get_harness_storage(ctx)
            state_dir = hc.get_mirror_state_directory(repo)
            state_dir.mkdir(parents=True, exist_ok=True)
            (state_dir / "manifest.txt").write_text(f"{'0' * 40} a.txt\n", encoding="utf-8")
            calls: list[bool] = []

            def fake_manifest(_root):
                return {"a.txt": "1" * 40}

            def fake_wsl(script: str, **_kwargs) -> int:
                is_full = "mode=full" in script
                calls.append(is_full)
                if not is_full:
                    return 51
                run_dir = state_dir / "run-deadbeef01"
                (run_dir / "verified").write_text("", encoding="utf-8")
                (run_dir / "image-id.txt").write_text("sha256:" + "c" * 64, encoding="utf-8")
                return 0

            with mock.patch.object(hc, "get_source_manifest", fake_manifest):
                res = hc.invoke_mirrored_wsl(
                    lambda s: s.sync_script,
                    ctx,
                    storage,
                    "/mnt/d/repo",
                    "deadbeef01",
                    source_mount="Mirror",
                    wsl_distribution="Ubuntu-24.04",
                    remaining_seconds=lambda: 600,
                    wsl_runner=fake_wsl,
                )
            self.assertEqual(calls, [False, True])
            self.assertEqual(res.exit_code, 0)
            self.assertEqual(res.image_id, "sha256:" + "c" * 64)
            self.assertTrue((state_dir / "manifest.txt").is_file())
            self.assertFalse((state_dir / "run-deadbeef01").exists())

    def test_result_cache_helpers(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            results_root = Path(tmp) / "test-results"
            run_dir = results_root / "20261227-120000"
            run_dir.mkdir(parents=True)
            (run_dir / "Unit.ctrf.json").write_text(
                json.dumps({"results": {"summary": {"tests": 3, "failed": 0, "other": 0, "pending": 0}}}),
                encoding="utf-8",
            )
            inputs = {"a": 1, "b": "x"}
            h = hc.get_result_inputs_hash(inputs)
            img = "sha256:" + "d" * 64
            hc.write_result_key(run_dir, inputs, h, img, ["Unit"])
            found = hc.find_reusable_results(results_root, h, ["Unit"])
            self.assertEqual(len(found), 1)
            self.assertEqual(found[0].image_id, img)
            self.assertFalse(hc.results_passed(run_dir, ["Unit", "Integration"]))

    def test_native_lane_helpers_and_postgres_lifecycle(self) -> None:
        self.assertEqual(hc.resolve_host_lane("Auto", is_windows_host=True, env={}), "Wsl")
        self.assertEqual(hc.resolve_host_lane("Auto", is_windows_host=False, env={}), "Native")
        self.assertEqual(hc.resolve_host_lane("Auto", is_windows_host=True, env={"PC_HARNESS_LANE": "Native"}), "Native")
        req = hc.RequiredSdk("11.0.100", "patch")
        self.assertEqual(hc.select_sdk(["10.0.100", "11.0.100", "11.0.105", "11.0.200-preview.1"], req), "11.0.105")
        self.assertEqual(hc.select_sdk(["11.0.105"], hc.RequiredSdk("11.0.100", "disable")), None)

        with tempfile.TemporaryDirectory() as tmp:
            temp_root = Path(tmp)
            pg_bin = temp_root / "pgbin"
            pg_bin.mkdir()
            for tool in ("initdb", "pg_ctl", "postgres", "psql"):
                (pg_bin / tool).write_text("", encoding="utf-8")
            resolved = hc.resolve_postgres_bin(str(pg_bin))
            self.assertTrue(resolved.ok)

            with self.assertRaises(hc.HarnessError):
                hc.remove_native_postgres_directory(temp_root / "not-pcpg", temp_root)

            commands: list[str] = []
            started_ports: list[str] = []

            def fake_cmd(exe: str, args: list[str], **_kwargs):
                name = Path(exe).name
                commands.append(f"{name}:{args[0]}")
                if name == "pg_ctl" and args[0] == "start":
                    for arg in args:
                        if "-c port=" in arg:
                            started_ports.append(arg.split("-c port=", 1)[1].split()[0])
                return hc.NativeCommandResult(0, "1\n" if name == "psql" else "", False)

            value = hc.invoke_with_native_postgres(
                pg_bin,
                lambda env_vars: env_vars["PREMIERECALENDAR_TEST_POSTGRES"],
                temp_root=temp_root,
                command_runner=fake_cmd,
            )
            self.assertEqual(commands, ["initdb:-D", "pg_ctl:start", "psql:-h", "pg_ctl:stop"])
            self.assertEqual(len(started_ports), 1)
            self.assertIn(f"Host=127.0.0.1;Port={started_ports[0]};", value)

    def test_native_worktree_lock_contention_fails_closed(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            lock_path = Path(tmp) / "artifacts" / "check.lock"
            with twp.acquire_worktree_lock(lock_path):
                with self.assertRaises(RuntimeError) as ctx:
                    with twp.acquire_worktree_lock(lock_path):
                        pass
                self.assertIn("Another build/test check owns this worktree", str(ctx.exception))


class TestStaticChecksAndValidation(unittest.TestCase):
    def test_table_selection_and_grouping(self) -> None:
        table = scc.get_static_check_table()
        self.assertEqual(len(table), 19)
        selected = scc.select_static_checks(table, only=["Docs,Script*"], exclude=["ScriptSyntax"])
        self.assertEqual([c.name for c in selected], ["Docs"])
        with self.assertRaises(ValueError):
            scc.select_static_checks(table, only=["NoSuchCheck"])

        order: list[str] = []
        with tempfile.TemporaryDirectory() as tmp:
            cmds = [
                scc.StaticCheckCommand("A", "x", (), Path(tmp), 10, "timing"),
                scc.StaticCheckCommand("B", "x", (), Path(tmp), 5, "timing"),
            ]

            def fake_run(cmd, log_dir, _timeout):
                order.append(cmd.name)
                return scc.StaticCheckResult(cmd.name, "PASS", 0, 0.1, log_dir / f"{cmd.name}.log")

            results = scc.invoke_static_check_set(cmds, Path(tmp) / "logs", 4, runner=fake_run)
            self.assertEqual(len(results), 2)
            self.assertEqual(order, ["A", "B"])

    def test_change_classification_and_test_impact(self) -> None:
        cls_docs = scc.get_change_classification(["README.md", "docs/Testing.md"])
        self.assertTrue(cls_docs.docs_only)
        self.assertEqual(cls_docs.static_names, ("Docs", "GitDiffCheck"))

        cls_ui = scc.get_change_classification(["PremiereCalendar/Components/WeekView.razor"])
        self.assertTrue(cls_ui.build_app)
        self.assertTrue(cls_ui.browser_needed)
        self.assertEqual(cls_ui.suites, ("Component",))

        cls_unknown = scc.get_change_classification(["mystery.ext"])
        self.assertTrue(cls_unknown.run_all)

        index = [
            scc.TestImpactFile("PremiereCalendar/CalendarEngine.cs", "app", "", ("CalendarEngine",), ("CalendarEngine",), frozenset({"CalendarEngine"}), False, ""),
            scc.TestImpactFile("PremiereCalendar/CalendarRunner.cs", "app", "", ("CalendarRunner",), ("CalendarRunner",), frozenset({"CalendarEngine", "CalendarRunner"}), False, ""),
            scc.TestImpactFile("tests/PremiereCalendar.UnitTests/CalendarRunnerTests.cs", "test", "Unit", ("CalendarRunnerTests",), ("CalendarRunnerTests",), frozenset({"CalendarRunner", "CalendarRunnerTests"}), True, ""),
            scc.TestImpactFile("tests/PremiereCalendar.UnitTests/OtherTests.cs", "test", "Unit", ("OtherTests",), ("OtherTests",), frozenset({"OtherTests"}), True, ""),
        ]
        impact = scc.get_test_impact(REPO_ROOT, ["PremiereCalendar/CalendarEngine.cs"], index=index)
        self.assertEqual(len(impact.suites), 1)
        self.assertEqual(impact.suites[0].mode, "Classes")
        self.assertEqual(impact.suites[0].classes, ("CalendarRunnerTests",))
        self.assertEqual(scc.to_test_class_filter("CalendarRunnerTests"), ".CalendarRunnerTests.")

    def test_invoke_static_checks_plan_and_apply(self) -> None:
        buf = io.StringIO()
        with mock.patch("sys.stdout", buf):
            rc = invoke_static_checks.main(["--only", "Docs", "--dry-run", "--json"])
        self.assertEqual(rc, 0)
        data = json.loads(buf.getvalue())
        self.assertTrue(data["planOnly"])
        self.assertEqual([c["name"] for c in data["checks"]], ["Docs"])

        with tempfile.TemporaryDirectory() as tmp:
            plan = invoke_static_checks.plan_static_checks(root=Path(tmp), only=["Docs"], throttle_limit=2)
            results, _wall, _logs = invoke_static_checks.apply_static_checks(
                plan,
                pwsh_exe="pwsh",
                check_runner=lambda cmd, ld, _t: scc.StaticCheckResult(cmd.name, "FAIL", 1, 0.2, ld / f"{cmd.name}.log"),
                logs_dir=Path(tmp) / "logs",
            )
            self.assertEqual(results[0].status, "FAIL")

    def test_invoke_validation_plan_and_apply(self) -> None:
        with self.assertRaises(ValueError):
            invoke_validation.plan_validation(changed=True, all_checks=True)

        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp)
            plan = invoke_validation.plan_validation(
                root=repo,
                changed=True,
                changed_paths_provider=lambda _r, _b: ["PremiereCalendar/Foo.razor"],
                impact_index=[],
                test_counts={},
            )
            self.assertTrue(plan.classification and plan.classification.browser_needed)
            ran_follow_ups: list[str] = []
            seen_git_args: list[tuple[str, ...]] = []

            def fake_check(cmd, ld, _t):
                if cmd.name == "GitDiffCheck":
                    seen_git_args.append(cmd.arguments)
                return scc.StaticCheckResult(cmd.name, "PASS", 0, 0.1, ld / f"{cmd.name}.log")

            rc, outcome = invoke_validation.apply_validation(
                plan,
                run_follow_ups=True,
                is_windows_host=True,
                pwsh_exe="pwsh",
                python_resolver=lambda _r: sys.executable,
                merge_base_provider=lambda _r, _b: "abc123",
                check_runner=fake_check,
                follow_up_runner=lambda cmd: ran_follow_ups.append(cmd.label) or 0,
                logs_dir=repo / "logs",
            )
            self.assertEqual(rc, 0)
            self.assertEqual(seen_git_args[0][-1], "abc123")
            self.assertEqual(len(ran_follow_ups), 1)
            self.assertEqual(outcome["lane"], "wsl")


class TestWslDockerAndTestWithPostgres(unittest.TestCase):
    def test_wsl_docker_validation_and_dry_run_no_secret_written(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = _make_minimal_repo(Path(tmp))
            with self.assertRaises(ValueError):
                wsl_docker.plan_wsl_docker(wsl_docker.WslDockerOptions(action="check", filter_value="Foo"), root=repo, git_runner=_fake_git_for_repo(repo))
            with self.assertRaises(ValueError):
                wsl_docker.plan_wsl_docker(wsl_docker.WslDockerOptions(action="check", project="All"), root=repo, git_runner=_fake_git_for_repo(repo))
            with self.assertRaises(ValueError):
                wsl_docker.plan_wsl_docker(wsl_docker.WslDockerOptions(action="check", dev_image="custom:1"), root=repo, git_runner=_fake_git_for_repo(repo))
            with self.assertRaises(ValueError):
                wsl_docker.plan_wsl_docker(wsl_docker.WslDockerOptions(action="sync", source_mount="Windows"), root=repo, git_runner=_fake_git_for_repo(repo))
            with self.assertRaises(ValueError):
                wsl_docker.plan_wsl_docker(wsl_docker.WslDockerOptions(action="up", timeout_seconds=30), root=repo, git_runner=_fake_git_for_repo(repo))

            plan = wsl_docker.plan_wsl_docker(wsl_docker.WslDockerOptions(action="up"), root=repo, git_runner=_fake_git_for_repo(repo))
            self.assertFalse((repo / ".secrets").exists())
            self.assertIn("compose.dev.yaml", plan.payload["Command"])

            events: list[str] = []
            code = wsl_docker.apply_wsl_docker(
                plan,
                wsl_path_converter=lambda p, **_k: "/mnt/d/repo",
                wsl_runner=lambda script, **_k: events.append("wsl") or 0,
                mirrored_runner=lambda bs, *_a, **_k: events.append("mirror") or hc.MirroredWslResult(0, None, None, True, 0, 0),
                secret_writer=lambda _r: events.append("secret") or None,
            )
            self.assertEqual(code, 0)
            self.assertEqual(events, ["wsl", "secret", "mirror"])

            test_plan = wsl_docker.plan_wsl_docker(
                wsl_docker.WslDockerOptions(action="test", project="Unit", filter_value="ViewSync"),
                root=repo,
                git_runner=_fake_git_for_repo(repo),
                env={"PC_HARNESS_LANE": "Wsl"},
            )
            self.assertIsNotNone(test_plan.test_plan)
            self.assertEqual(test_plan.payload["Projects"], ["UnitTests"])
            with self.assertRaises(ValueError):
                wsl_docker.plan_wsl_docker(
                    wsl_docker.WslDockerOptions(action="test", project="Unit", filter_value="ViewSync"),
                    root=repo,
                    git_runner=_fake_git_for_repo(repo),
                    env={"PC_HARNESS_LANE": "Native"},
                )

    def test_test_with_postgres_plans_and_fake_runners(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = _make_minimal_repo(Path(tmp))
            gr = _fake_git_for_repo(repo)
            with self.assertRaises(ValueError):
                twp.plan_test_run(twp.TestRunOptions(filters=("a",), query_filters=("b",)), root=repo, git_runner=gr, is_windows_host=True)
            with self.assertRaises(ValueError):
                twp.plan_test_run(twp.TestRunOptions(filters=("a&b",)), root=repo, git_runner=gr, is_windows_host=True)
            with self.assertRaises(ValueError):
                twp.plan_test_run(twp.TestRunOptions(fresh_build=True, no_build=True), root=repo, git_runner=gr, is_windows_host=True)
            with self.assertRaises(ValueError):
                twp.plan_test_run(twp.TestRunOptions(projects=("Browser",), lane="Native"), root=repo, git_runner=gr)
            with self.assertRaises(ValueError):
                twp.plan_test_run(twp.TestRunOptions(postgres19_candidate=True, lane="Native"), root=repo, git_runner=gr)
            with self.assertRaises(ValueError):
                twp.plan_test_run(
                    twp.TestRunOptions(lane="Native", explicit_container_flags=frozenset({"--wsl-distribution"})),
                    root=repo,
                    git_runner=gr,
                )

            plan_wsl = twp.plan_test_run(twp.TestRunOptions(projects=("All",)), root=repo, git_runner=gr, is_windows_host=True)
            self.assertEqual(plan_wsl.timeout_seconds, 5100)  # 600 + 3*900 + 1800
            self.assertFalse((repo / "artifacts").exists())
            inner = twp.build_wsl_inner_script(plan_wsl)
            self.assertIn("pc-selected-tests.slnf", inner)
            self.assertIn("Total: 0", inner)

            # Reuse exit 60 path with fake runner
            results_dir = repo / "artifacts" / "test-results" / "20261227-100000"
            results_dir.mkdir(parents=True)
            (results_dir / "Unit.ctrf.json").write_text(
                json.dumps({"results": {"summary": {"tests": 2, "failed": 0, "other": 0, "pending": 0}}}),
                encoding="utf-8",
            )
            plan_unit = twp.plan_test_run(twp.TestRunOptions(projects=("Unit",)), root=repo, git_runner=gr, is_windows_host=True)
            with mock.patch.object(hc, "find_reusable_results") as mock_find:
                fake_reuse = hc.ReusableResult(results_dir, "20261227-100000", "sha256:" + "e" * 64, "k" * 64)
                mock_find.return_value = [fake_reuse]

                def fake_mirrored(build_script, *_a, **_k):
                    sync = hc.MirrorSyncInfo("true", "/mnt/d/repo/artifacts/mirror/run-x", "0" * 64, 1, 0, False)
                    script_text = build_script(sync)
                    self.assertIn("20261227-100000", script_text)
                    return hc.MirroredWslResult(60, "sha256:" + "e" * 64, "20261227-100000", True, 0, 1)

                rc = twp.apply_test_run(
                    plan_unit,
                    wsl_path_converter=lambda p, **_k: "/mnt/d/repo",
                    auto_budget_probe=lambda _d: "4",
                    mirrored_runner=fake_mirrored,
                )
            self.assertEqual(rc, 0)

            # Native lane plan + fake execution
            plan_native = twp.plan_test_run(
                twp.TestRunOptions(projects=("Unit",), lane="Native", no_cache=True),
                root=repo,
                git_runner=gr,
            )
            self.assertEqual(plan_native.host_lane, "Native")
            fake_pg_bin = repo / "pgbin"
            fake_pg_bin.mkdir()
            dotnet_res = hc.DotnetResolution(True, "dotnet", "/dn", "11.0.100", "11.0.100", None, ())
            pg_res = hc.PostgresResolution(True, fake_pg_bin, None, ())
            apphost = Path(plan_native.plan_payload["BuildOutput"]) / "bin" / "PremiereCalendar.UnitTests" / "release" / "PremiereCalendar.UnitTests"
            apphost.parent.mkdir(parents=True, exist_ok=True)
            apphost.write_text("", encoding="utf-8")

            def fake_native_cmd(_exe, args, log_path=None, **_k):
                if log_path is not None:
                    log_path.write_text("Total: 5, Errors: 0, Failed: 0, Skipped: 0\n", encoding="utf-8")
                return hc.NativeCommandResult(0, "postgres 18.0\n", False)

            rc_native = twp.apply_test_run(
                plan_native,
                dotnet_resolver=lambda *_a, **_k: dotnet_res,
                postgres_resolver=lambda *_a, **_k: pg_res,
                native_command_runner=fake_native_cmd,
                native_postgres_runner=lambda _bin, body: body({"PREMIERECALENDAR_TEST_POSTGRES": "fake"}),
            )
            self.assertEqual(rc_native, 0)


class TestReadCalendarPerformance(unittest.TestCase):
    def test_raw_precedence_index_skip_summary_and_cache_audit(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            log_dir = Path(tmp)
            raw_path = log_dir / "performance-20261227.ndjson"
            gz_shadow = log_dir / "performance-20261227.ndjson.gz"
            old_gz = log_dir / "performance-20261201.ndjson.gz"
            events = [
                {
                    "timestampUtc": "2026-12-27T10:00:00Z",
                    "event": "calendar.page.started",
                    "loadId": "11111111111111111111111111111111",
                    "instanceId": "i1",
                    "eventSequence": 1,
                    "details": {"stage": "cold", "weekStart": "2026-12-21"},
                },
                {
                    "timestampUtc": "2026-12-27T10:00:01Z",
                    "event": "calendar.job.attached",
                    "loadId": "11111111111111111111111111111111",
                    "jobId": "22222222222222222222222222222222",
                    "instanceId": "i1",
                    "eventSequence": 2,
                    "details": {},
                },
                {
                    "timestampUtc": "2026-12-27T10:00:02Z",
                    "event": "provider.headers.completed",
                    "jobId": "22222222222222222222222222222222",
                    "instanceId": "i1",
                    "eventSequence": 3,
                    "details": {"provider": "tmdb", "statusCode": 200, "durationMilliseconds": 150},
                },
                {
                    "timestampUtc": "2026-12-27T10:00:03Z",
                    "event": "calendar.page.finished",
                    "loadId": "11111111111111111111111111111111",
                    "instanceId": "i1",
                    "eventSequence": 4,
                    "details": {"outcome": "completed", "durationMilliseconds": 300},
                },
            ]
            raw_path.write_text("\n".join(json.dumps(e) for e in events) + "\n", encoding="utf-8")
            with gzip.open(gz_shadow, "wt", encoding="utf-8") as fh:
                fh.write(json.dumps(events[0]) + "\n")
            with gzip.open(old_gz, "wt", encoding="utf-8") as fh:
                fh.write(json.dumps(events[0]) + "\n")
            Path(str(old_gz) + ".index.json").write_text(
                json.dumps(
                    {
                        "version": 1,
                        "compressedBytes": old_gz.stat().st_size,
                        "complete": True,
                        "minimumTimestampUtc": "2026-12-01T00:00:00Z",
                        "maximumTimestampUtc": "2026-12-01T23:59:59Z",
                    }
                ),
                encoding="utf-8",
            )

            since = datetime(2026, 12, 27, 0, 0, tzinfo=UTC)
            until = datetime(2026, 12, 28, 0, 0, tzinfo=UTC)
            audit, warnings = rcp.analyze_performance_logs(
                rcp.TraceOptions(
                    log_directory=log_dir,
                    week_start="2026-12-21",
                    since_utc=since,
                    until_utc=until,
                    provider_response_budgets={"tmdb": 1},
                    cache_audit=True,
                )
            )
            self.assertEqual(warnings, [])
            self.assertEqual(audit["FileCount"], 2)
            self.assertEqual(audit["Evidence"]["SkippedIndexedFiles"], 1)
            self.assertEqual(audit["SelectedEvents"], 4)
            self.assertEqual(audit["Traffic"]["BudgetStatus"], "within_budget")
            self.assertEqual(audit["Pages"][0]["JobIds"], ["22222222222222222222222222222222"])

            # Exceeded budget + CLI clean JSON output with warning on stderr
            raw_path.write_text(raw_path.read_text(encoding="utf-8") + "{bad json\n", encoding="utf-8")
            stdout_buf = io.StringIO()
            stderr_buf = io.StringIO()
            with mock.patch("sys.stdout", stdout_buf), mock.patch("sys.stderr", stderr_buf):
                rc = rcp.main([
                    "--log-directory", str(log_dir),
                    "--since-utc", "2026-12-27T00:00:00Z",
                    "--until-utc", "2026-12-28T00:00:00Z",
                    "--provider-response-budget", "tmdb=0",
                    "--cache-audit",
                    "--json",
                ])
            self.assertEqual(rc, 0)
            parsed = json.loads(stdout_buf.getvalue())
            self.assertEqual(parsed["Traffic"]["BudgetStatus"], "exceeded")
            self.assertIn("WARNING:", stderr_buf.getvalue())

            # Summary mode
            summary, _ = rcp.analyze_performance_logs(
                rcp.TraceOptions(log_directory=log_dir, since_utc=since, until_utc=until, summary=True)
            )
            self.assertTrue(any("provider.headers.completed" in row["EventStageProviderOutcome"] for row in summary))


class TestDocsSyntaxOldCodeQuickMaintenance(unittest.TestCase):
    def test_docs_checker_and_source_only(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "docs" / "releases").mkdir(parents=True)
            (root / "eng").mkdir()
            (root / "README.md").write_text("# My Heading!\nSee [guide](docs/Guide.md#real-section).\n", encoding="utf-8")
            (root / "docs" / "Guide.md").write_text("# Real Section\nSQLite was removed.\n", encoding="utf-8")
            (root / "docs" / "releases" / "1.0.0.md").write_text(
                "See [log](../../artifacts/missing.log).\n", encoding="utf-8"
            )
            strict = test_docs.check_docs(root, source_only=False, main_root=root)
            self.assertEqual(len(strict.errors), 1)
            source_only = test_docs.check_docs(root, source_only=True, main_root=root)
            self.assertEqual(source_only.errors, ())
            self.assertEqual(len(source_only.unavailable_evidence), 1)

            # Detect stale statement, broken fragment, missing script ref
            (root / "docs" / "Guide.md").write_text(
                "# Real Section\nWe still use SQLite.\n[bad](#nope)\n`eng/missing.py`\n",
                encoding="utf-8",
            )
            missing_ref = "nope" + ".ps1"
            (root / "eng" / "a.ps1").write_text(
                f". (Join-Path $PSScriptRoot '{missing_ref}')\n", encoding="utf-8"
            )
            res = test_docs.check_docs(root, source_only=True, main_root=root)
            joined = "\n".join(res.errors)
            self.assertIn("SQLite", joined)
            self.assertIn("no heading matches", joined)
            self.assertIn("eng/missing.py", joined)
            self.assertIn(missing_ref, joined)

    def test_script_syntax_checker_in_memory(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            good_py = root / "good.py"
            bad_py = root / "bad.py"
            crlf_sh = root / "crlf.sh"
            bad_ps1 = root / "bad.ps1"
            good_py.write_bytes(b"def ok() -> int:\n    return 0\n")
            bad_py.write_bytes(b"def broken(:\n")
            crlf_sh.write_bytes(b"#!/bin/sh\r\necho hi\r\n")
            bad_ps1.write_bytes(b"[string[]]$args = if ($true) { 'a' } else { @() }\n")

            res = test_script_syntax.check_script_syntax(
                root,
                files=[good_py, bad_py, crlf_sh, bad_ps1],
                ps1_parser=lambda _files, _root: [],
            )
            self.assertEqual(res.ps_checked, 1)
            self.assertEqual(res.py_checked, 2)
            self.assertFalse((root / "__pycache__").exists())
            joined = "\n".join(res.problems)
            self.assertIn("bad.py", joined)
            self.assertIn("crlf.sh", joined)
            self.assertIn("typed array assigned from 'if'", joined)

    def test_on_old_code_dry_run_and_exit_codes(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = _make_minimal_repo(Path(tmp))
            created_worktrees: list[str] = []

            def fake_git(folder: Path, args: list[str]) -> list[str]:
                if args[:2] == ["rev-parse", "--path-format=absolute"]:
                    return [str(repo / ".git")]
                if args == ["rev-parse", "HEAD"]:
                    return ["1" * 40]
                if args[:2] == ["rev-parse", "--verify"]:
                    return ["0" * 40]
                if args[:2] == ["diff", "--name-only"]:
                    if "tests" in args:
                        return []
                    if "--diff-filter=A" in args:
                        return []
                    return ["PremiereCalendar/Foo.cs"]
                if args[:2] == ["ls-files", "--others"]:
                    return []
                if args[:2] == ["ls-tree", "--name-only"]:
                    return ["PremiereCalendar/Foo.cs"]
                if args[:2] == ["worktree", "add"]:
                    created_worktrees.append(args[3])
                    Path(args[3]).mkdir(parents=True, exist_ok=True)
                    return []
                if args[:2] == ["worktree", "remove"]:
                    p = Path(args[3])
                    if p.exists():
                        p.rmdir()
                    return []
                return []

            plan = test_on_old_code.plan_old_code_proof(
                base="main",
                project="Unit",
                old_paths=["PremiereCalendar"],
                root=repo,
                git_runner=fake_git,
            )
            self.assertEqual(created_worktrees, [])
            self.assertEqual(plan.changed_app_files, ("PremiereCalendar/Foo.cs",))

            rc0, msg0 = test_on_old_code.apply_old_code_proof(
                plan,
                git_runner=fake_git,
                test_runner=lambda _p: (1, "[FAIL] T1\nTotal: 2, Errors: 0, Failed: 2, Skipped: 0\n"),
            )
            self.assertEqual(rc0, 0)
            self.assertIn("Proved:", msg0)
            self.assertFalse(plan.proof_dir.exists())

            rc1, msg1 = test_on_old_code.apply_old_code_proof(
                plan,
                git_runner=fake_git,
                test_runner=lambda _p: (1, "Total: 2, Errors: 0, Failed: 1, Skipped: 0\n"),
            )
            self.assertEqual(rc1, 1)
            self.assertIn("NOT proved:", msg1)

            rc2, _ = test_on_old_code.apply_old_code_proof(
                plan,
                git_runner=fake_git,
                test_runner=lambda _p: (1, "error CS0103: missing symbol\n"),
            )
            self.assertEqual(rc2, 2)

    def test_quick_plan_and_apply(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = _make_minimal_repo(Path(tmp))
            (repo / "tests" / "PremiereCalendar.UnitTests" / "SampleTests.cs").write_text(
                "public class SampleTests { public void Works_Ok() {} }", encoding="utf-8"
            )
            with self.assertRaises(ValueError):
                test_quick.plan_quick_test(test_quick.QuickTestOptions(project="Unit"), root=repo)
            with self.assertRaises(ValueError):
                test_quick.plan_quick_test(test_quick.QuickTestOptions(project="Unit", classes=("Nope",)), root=repo)

            plan = test_quick.plan_quick_test(
                test_quick.QuickTestOptions(project="Unit", classes=("SampleTests",), methods=("Works_",)),
                root=repo,
            )
            self.assertTrue(plan.needs_postgres)
            self.assertFalse((repo / "artifacts").exists())

            docker_calls: list[str] = []
            code, output = test_quick.apply_quick_test(
                plan,
                build_runner=lambda _p: (0, "ok"),
                wsl_running_checker=lambda _d: None,
                docker_runner=lambda script, _d, _s: docker_calls.append(script) or "55433",
                test_runner=lambda _p, srv: (0, f"srv={srv}\nTotal: 1, Errors: 0, Failed: 0, Skipped: 0\n"),
            )
            self.assertEqual(code, 0)
            self.assertIn("55433", output)
            self.assertEqual(len(docker_calls), 2)
            self.assertIn("docker rm -f", docker_calls[1])

            # Total: 0 forces exit 1
            code_zero, _ = test_quick.apply_quick_test(
                plan,
                build_runner=lambda _p: (0, "ok"),
                wsl_running_checker=lambda _d: None,
                docker_runner=lambda script, _d, _s: "55433",
                test_runner=lambda _p, _s: (0, "Total: 0, Errors: 0, Failed: 0, Skipped: 0\n"),
            )
            self.assertEqual(code_zero, 1)

    def test_workspace_maintenance_check_dry_run_and_clean(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp) / "checkout"
            (root / "artifacts" / "build").mkdir(parents=True)
            (root / "artifacts" / "build" / "a.bin").write_bytes(b"x" * 1024)
            (root / "artifacts" / "test-results").mkdir(parents=True)
            (root / "src" / "bin").mkdir(parents=True)
            (root / ".wt" / "other" / "bin").mkdir(parents=True)  # pruned!

            check = wm.plan_maintenance(root=root, mode="Check")
            self.assertEqual(len(check.leaked), 1)
            self.assertEqual(check.leaked[0].name, "bin")
            self.assertEqual(wm.apply_maintenance(check)[1], 1)

            clean_plan = wm.plan_maintenance(root=root, mode="Clean")
            dry_targets, dry_rc = wm.apply_maintenance(clean_plan, dry_run=True)
            self.assertEqual(dry_rc, 0)
            self.assertTrue((root / "artifacts" / "build").exists())
            self.assertTrue((root / "src" / "bin").exists())
            self.assertEqual(len(dry_targets), 3)

            removed, clean_rc = wm.apply_maintenance(clean_plan, dry_run=False)
            self.assertEqual(clean_rc, 0)
            self.assertEqual(len(removed), 3)
            self.assertFalse((root / "artifacts" / "build").exists())
            self.assertFalse((root / "src" / "bin").exists())
            self.assertTrue((root / ".wt" / "other" / "bin").exists())


if __name__ == "__main__":
    unittest.main()
