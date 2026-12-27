"""Side-by-side migration of tests/StaticChecks.Tests.ps1.

Tests eng/python_common.py, eng/static_checks_common.py, and
eng/invoke_static_checks.py: Store-stub discovery, check table integrity and
selection, concurrent runner with fake Python subprocesses, entry script
flags, change classifier, and test impact selection.
"""

from __future__ import annotations

import json
import os
import re
import shutil
import signal
import stat
import subprocess
import sys
import tempfile
import time
import unittest
from collections.abc import Callable
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
ENG_DIR = REPO_ROOT / "eng"
if str(ENG_DIR) not in sys.path:
    sys.path.insert(0, str(ENG_DIR))

import python_common as pc  # noqa: E402
import static_checks_common as scc  # noqa: E402
import test_with_postgres as twp  # noqa: E402

CREATE_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
CREATE_NEW_PROCESS_GROUP = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0) if os.name == "nt" else 0

# Explicit mapping for the 14 Batch 3 side-by-side Python unittest modules.
# During side-by-side migration, eng/static_checks_common.py remains aligned
# with eng/StaticChecks.Common.ps1 (declaring the .Tests.ps1 entry points).
# Any unmapped tests/*.Tests.ps1 or tests/test_*.py file must still be
# declared directly in get_static_check_table().
BATCH3_SIDE_BY_SIDE_MAP: dict[str, str] = {
    "test_existing_restore_fixture.py": "ExistingRestoreFixture.Tests.ps1",
    "test_harness.py": "Harness.Tests.ps1",
    "test_harness_cache_root.py": "HarnessCacheRoot.Tests.ps1",
    "test_harness_policy.py": "HarnessPolicy.Tests.ps1",
    "test_harness_process.py": "HarnessProcess.Tests.ps1",
    "test_native_lane.py": "NativeLane.Tests.ps1",
    "test_performance_log_audit.py": "PerformanceLogAudit.Tests.ps1",
    "test_release_docker_arguments.py": "ReleaseDockerArguments.Tests.ps1",
    "test_release_orchestrator.py": "ReleaseOrchestrator.Tests.ps1",
    "test_release_speed.py": "ReleaseSpeed.Tests.ps1",
    "test_release_transport.py": "ReleaseTransport.Tests.ps1",
    "test_sdk_cache.py": "SdkCache.Tests.ps1",
    "test_static_checks.py": "StaticChecks.Tests.ps1",
    "test_validation_tools.py": "ValidationTools.Tests.ps1",
}


def _remove_readonly(func: Callable[[str], object], path: str, _exc: BaseException) -> None:
    os.chmod(path, stat.S_IWRITE)
    func(path)


def _kill_process_tree(proc: subprocess.Popen[bytes]) -> None:
    if os.name == "nt":
        subprocess.run(
            ["taskkill", "/PID", str(proc.pid), "/T", "/F"],
            stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            timeout=10,
            check=False,
            shell=False,
            creationflags=CREATE_NO_WINDOW,
        )
    else:
        try:
            os.killpg(proc.pid, signal.SIGKILL)
        except OSError:
            pass
    try:
        proc.wait(timeout=5)
    except subprocess.TimeoutExpired:
        pass


def _run_hidden(argv: list[str], *, timeout: float = 60.0) -> tuple[int, str, str]:
    kwargs: dict[str, object] = {
        "stdin": subprocess.DEVNULL,
        "stdout": subprocess.PIPE,
        "stderr": subprocess.PIPE,
        "shell": False,
    }
    if os.name == "nt":
        kwargs["creationflags"] = CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP
    else:
        kwargs["start_new_session"] = True
    proc = subprocess.Popen(argv, **kwargs)
    try:
        out_b, err_b = proc.communicate(timeout=timeout)
        return int(proc.returncode), out_b.decode("utf-8", errors="replace"), err_b.decode("utf-8", errors="replace")
    except subprocess.TimeoutExpired:
        _kill_process_tree(proc)
        raise


class StaticChecksTests(unittest.TestCase):
    """Maps to all sections of tests/StaticChecks.Tests.ps1."""

    def setUp(self) -> None:
        self.temp_base = Path(tempfile.gettempdir()).resolve()
        self.sandbox = Path(tempfile.mkdtemp(prefix="pc-static-checks-")).resolve()
        self.addCleanup(self._cleanup_sandbox)

    def _cleanup_sandbox(self) -> None:
        full = self.sandbox.resolve()
        if full.exists() and full.is_relative_to(self.temp_base):
            shutil.rmtree(full, onexc=_remove_readonly)

    def _new_fake(self, name: str, code: str, *, group: str = "", weight: float = 1.0) -> scc.StaticCheckCommand:
        return scc.StaticCheckCommand(
            name=name,
            file_name=sys.executable,
            arguments=("-B", "-c", code),
            working_directory=self.sandbox,
            weight=weight,
            group=group,
        )

    @staticmethod
    def _get_span(folder: Path, name: str) -> tuple[int, int]:
        text = (folder / f"{name}.log").read_text(encoding="utf-8")
        match = re.search(r"SPAN (\d+) (\d+)", text)
        if not match:
            raise AssertionError(f"No span in log of {name}: {text}")
        return int(match.group(1)), int(match.group(2))

    def test_python_discovery(self) -> None:
        # StaticChecks.Tests.ps1: Python discovery
        for stub in (
            r"C:\Users\a\AppData\Local\Microsoft\WindowsApps\python.exe",
            r"C:\Users\a\AppData\Local\Microsoft\WindowsApps\python3.exe",
            r"C:\Users\a\AppData\Local\Microsoft\WindowsApps\python3.12.exe",
        ):
            self.assertTrue(pc.is_python_store_stub(stub), f"Store alias stub not recognised: {stub}")
        self.assertFalse(
            pc.is_python_store_stub(
                r"C:\Users\a\AppData\Local\Microsoft\WindowsApps\PythonSoftwareFoundation.Python.3.12_x\python.exe"
            )
        )
        self.assertFalse(pc.is_python_store_stub("/opt/homebrew/bin/python3"))

        probed: list[str] = []

        def probe(path: str) -> bool:
            probed.append(path)
            return "old" not in path.lower()

        picked = pc.select_python_candidate(
            [
                r"C:\x\WindowsApps\python.exe",
                r"C:\x\old\python3.exe",
                r"C:\x\new\python3.exe",
                r"C:\x\other\python.exe",
            ],
            probe=probe,
        )
        self.assertEqual(picked, r"C:\x\new\python3.exe")
        self.assertIsInstance(picked, str)
        self.assertEqual(probed, [r"C:\x\old\python3.exe", r"C:\x\new\python3.exe"])
        self.assertIsNone(pc.select_python_candidate([r"C:\x\WindowsApps\python.exe"], probe=probe))
        self.assertIsNone(pc.select_python_candidate([], probe=probe))

        with self.assertRaises(FileNotFoundError):
            pc.resolve_python_executable(str(self.sandbox / "missing-python"))

        pwsh = scc.get_pwsh_executable()
        with self.assertRaises(RuntimeError):
            pc.resolve_python_executable(pwsh)

        real_python = pc.resolve_python_executable(sys.executable)
        self.assertIsInstance(real_python, str)
        assert real_python is not None
        self.assertTrue(Path(real_python).is_file())
        self.assertEqual(pc.resolve_python_executable(real_python), real_python)

    def test_table_integrity_and_selection(self) -> None:
        # StaticChecks.Tests.ps1: table integrity and selection
        table = scc.get_static_check_table()
        self.assertEqual(len({c.name for c in table}), len(table), "Static check names must be unique.")
        for check in table:
            if check.path:
                self.assertTrue((REPO_ROOT / check.path).exists(), f"Missing table path: {check.path}")

        declared = {c.path for c in table}
        tests_dir = REPO_ROOT / "tests"
        for entry in sorted(tests_dir.iterdir()):
            if not entry.is_file():
                continue
            if entry.name.endswith(".Tests.ps1"):
                self.assertIn(f"tests/{entry.name}", declared, f"tests/{entry.name} missing from static check table.")
            elif entry.name.startswith("test_") and entry.name.endswith(".py"):
                paired_ps1 = BATCH3_SIDE_BY_SIDE_MAP.get(entry.name)
                if paired_ps1 is not None:
                    self.assertIn(
                        f"tests/{paired_ps1}",
                        declared,
                        f"Paired tests/{paired_ps1} for side-by-side tests/{entry.name} missing from table.",
                    )
                else:
                    self.assertIn(
                        f"tests/{entry.name}",
                        declared,
                        f"tests/{entry.name} missing from static check table.",
                    )

        pwsh_path = scc.get_pwsh_executable()
        self.assertTrue(Path(pwsh_path).is_file())
        self.assertEqual(Path(pwsh_path).stem.lower(), "pwsh")

        only = scc.select_static_checks(table, ["Harness*", "Docs"], ["HarnessCacheRoot"])
        self.assertEqual(",".join(sorted(c.name for c in only)), "Docs,Harness,HarnessPolicy,HarnessProcess")

        comma_only = scc.select_static_checks(table, ["Harness,Docs"], ["HarnessCacheRoot,HarnessProcess"])
        self.assertEqual(",".join(sorted(c.name for c in comma_only)), "Docs,Harness")

        with self.assertRaises(ValueError):
            scc.select_static_checks(table, ["NoSuchCheck"], None)

    def test_parallel_runner_summary_and_entry_script(self) -> None:
        # StaticChecks.Tests.ps1: parallel runner with fake checks, summary, and entry scripts
        stamp = (
            "import time; a=time.time_ns(); time.sleep(0.9); b=time.time_ns(); print(f'SPAN {a} {b}')"
        )
        bad_code = (
            "import sys\n"
            "for i in range(1, 41): print(f'line{i}')\n"
            "print('boom', file=sys.stderr)\n"
            "sys.exit(3)\n"
        )
        m1 = self.sandbox / "p1.marker"
        m2 = self.sandbox / "p2.marker"

        def barrier_code(mine: Path, theirs: Path) -> str:
            return (
                "import pathlib, time\n"
                f"me = pathlib.Path({str(mine)!r}); other = pathlib.Path({str(theirs)!r})\n"
                "me.write_text('1', encoding='utf-8')\n"
                "t = time.monotonic()\n"
                "while not other.exists() and (time.monotonic() - t) < 45:\n"
                "    time.sleep(0.05)\n"
                "print('MET' if other.exists() else 'ALONE')\n"
            )

        commands = [
            self._new_fake("ok", "print('fine')"),
            self._new_fake("bad", bad_code),
            self._new_fake("g1", stamp, group="pair"),
            self._new_fake("g2", stamp, group="pair"),
            self._new_fake("p1", barrier_code(m1, m2)),
            self._new_fake("p2", barrier_code(m2, m1)),
        ]
        logs = self.sandbox / "logs"
        results = scc.invoke_static_check_set(commands, logs, throttle_limit=8, timeout_seconds=120)
        by_name = {r.name: r for r in results}
        self.assertEqual(len(results), 6)
        self.assertEqual(by_name["ok"].status, "PASS")
        self.assertEqual(by_name["ok"].exit_code, 0)
        self.assertEqual(by_name["bad"].status, "FAIL")
        self.assertEqual(by_name["bad"].exit_code, 3)

        t0 = time.monotonic()
        hung = scc.invoke_static_check_set(
            [self._new_fake("slow", "import time; time.sleep(60)")],
            self.sandbox / "timeout",
            throttle_limit=2,
            timeout_seconds=3,
        )
        elapsed = time.monotonic() - t0
        self.assertEqual(hung[0].status, "TIMEOUT")
        self.assertLess(elapsed, 40.0)
        results.extend(hung)

        bad_log = (logs / "bad.log").read_text(encoding="utf-8")
        self.assertIn("line40", bad_log)
        self.assertIn("boom", bad_log)

        g1_start, g1_end = self._get_span(logs, "g1")
        g2_start, g2_end = self._get_span(logs, "g2")
        self.assertTrue(g1_end <= g2_start or g2_end <= g1_start, "Checks in same serial group overlapped.")

        self.assertIn("MET", (logs / "p1.log").read_text(encoding="utf-8"))
        self.assertIn("MET", (logs / "p2.log").read_text(encoding="utf-8"))

        serial_logs = self.sandbox / "serial"
        scc.invoke_static_check_set(
            [self._new_fake("s1", stamp), self._new_fake("s2", stamp)],
            serial_logs,
            throttle_limit=1,
            timeout_seconds=30,
        )
        s1_start, s1_end = self._get_span(serial_logs, "s1")
        s2_start, s2_end = self._get_span(serial_logs, "s2")
        self.assertTrue(s1_end <= s2_start or s2_end <= s1_start, "throttle_limit=1 ran checks concurrently.")

        summary = scc.format_static_check_summary(results, 12.3, tail_lines=30)
        self.assertRegex(summary, r"Total wall time 12\.3 s")
        self.assertIn("2 failed", summary)
        self.assertRegex(summary, r"(?m)^bad\s+FAIL")
        self.assertRegex(summary, r"(?m)^ok\s+PASS")
        self.assertRegex(summary, r"(?m)^slow\s+TIMEOUT")
        self.assertIn("line40", summary)
        self.assertIsNone(re.search(r"line10\b", summary))
        self.assertLess(summary.index("bad  "), summary.index("ok  "))
        self.assertLess(summary.index("ok  "), summary.index("slow  "))

        entry = ENG_DIR / "invoke_static_checks.py"
        bad_rc, _bad_out, _bad_err = _run_hidden([sys.executable, "-B", str(entry), "--only", "NoSuchCheck"])
        self.assertNotEqual(bad_rc, 0)

        plan_rc, plan_out, plan_err = _run_hidden(
            [sys.executable, "-B", str(entry), "--plan", "--only", "GitDiffCheck"]
        )
        self.assertEqual(plan_rc, 0, plan_err)
        self.assertIn("Plan only", plan_out)
        self.assertIn("GitDiffCheck", plan_out)

        json_rc, json_out, json_err = _run_hidden(
            [sys.executable, "-B", str(entry), "--plan", "--json", "--only", "GitDiffCheck"]
        )
        self.assertEqual(json_rc, 0, json_err)
        payload = json.loads(json_out)
        self.assertTrue(payload["planOnly"])
        self.assertEqual([c["name"] for c in payload["checks"]], ["GitDiffCheck"])

    def test_change_classifier(self) -> None:
        # StaticChecks.Tests.ps1: change classifier
        docs = scc.get_change_classification(["docs/Testing.md", "README.md"])
        self.assertTrue(docs.docs_only)
        self.assertFalse(docs.build_app)
        self.assertFalse(docs.run_all)
        self.assertEqual(sorted(docs.static_names), ["Docs", "GitDiffCheck"])

        sdk = scc.get_change_classification(["eng/run-with-sdk-cache.sh"])
        self.assertFalse(sdk.run_all)
        self.assertIn("SdkCache", sdk.static_names)
        self.assertIn("ScriptSyntax", sdk.static_names)
        self.assertNotIn("HarnessCacheRoot", sdk.static_names)
        self.assertFalse(sdk.build_app)

        static = scc.get_change_classification(["eng/Invoke-StaticChecks.ps1"])
        self.assertIn("StaticChecks", static.static_names)
        self.assertNotIn("HarnessCacheRoot", static.static_names)
        self.assertNotIn("SourceFingerprints", static.static_names)

        release = scc.get_change_classification(["eng/release/Invoke-Candidate.ps1"])
        self.assertIn("HarnessCacheRoot", release.static_names)
        self.assertIn("ValidationTools", release.static_names)
        self.assertIn("SourceFingerprints", release.static_names)

        test_py = scc.get_change_classification(["tests/test_review_inputs.py"])
        self.assertIn("ReviewInputs", test_py.static_names)
        self.assertIn("ScriptSyntax", test_py.static_names)
        self.assertFalse(test_py.run_all)

        unknown_test = scc.get_change_classification(["tests/NewThing.Tests.ps1"])
        self.assertIn("ScriptSyntax", unknown_test.static_names)
        self.assertFalse(unknown_test.run_all)

        unsure = scc.get_change_classification(["eng/something.dat"])
        self.assertTrue(unsure.run_all)

        cs = scc.get_change_classification(["PremiereCalendar/Services/Thing.cs"])
        self.assertTrue(cs.build_app)
        self.assertEqual(cs.suites, ("Unit", "Component", "Integration"))
        self.assertFalse(cs.browser_needed)
        self.assertFalse(cs.docs_only)

        razor = scc.get_change_classification(
            ["PremiereCalendar/Components/Card.razor", "PremiereCalendar/wwwroot/app.css"]
        )
        self.assertTrue(razor.build_app)
        self.assertEqual(razor.suites, ("Component",))
        self.assertTrue(razor.browser_needed)

        test_project = scc.get_change_classification(["tests/PremiereCalendar.UnitTests/ThingTests.cs"])
        self.assertEqual(test_project.suites, ("Unit",))
        self.assertTrue(test_project.build_app)

        mixed = scc.get_change_classification(
            [
                "tests/PremiereCalendar.IntegrationTests/A.cs",
                "tests/PremiereCalendar.ComponentTests/B.cs",
                "docs/Testing.md",
            ]
        )
        self.assertEqual(mixed.suites, ("Component", "Integration"))
        self.assertFalse(mixed.docs_only)

        browser = scc.get_change_classification(["tests/PremiereCalendar.BrowserTests/Thing.cs"])
        self.assertTrue(browser.browser_project)
        self.assertTrue(browser.browser_needed)
        self.assertEqual(browser.suites, ())

        docker = scc.get_change_classification(["Dockerfile"])
        self.assertTrue(docker.build_app)
        self.assertEqual(docker.suites, ("Unit", "Component", "Integration"))
        self.assertFalse(docker.run_all)

        none = scc.get_change_classification([])
        self.assertFalse(none.docs_only)
        self.assertEqual(none.static_names, ("GitDiffCheck",))

        commands = scc.get_app_follow_up_commands(mixed, REPO_ROOT)
        self.assertEqual(len(commands), 1)
        self.assertEqual(" ".join(commands[0].arguments), "-Project Component,Integration")

        app_only = scc.ChangeClassification(
            paths=("PremiereCalendar/Services/Thing.cs",),
            docs_only=False,
            run_all=False,
            static_names=(),
            build_app=True,
            suites=(),
            browser_needed=False,
            browser_project=False,
            reasons=(),
        )
        app_commands = scc.get_app_follow_up_commands(app_only, REPO_ROOT)
        self.assertEqual(len(app_commands), 1)
        self.assertEqual(" ".join(app_commands[0].arguments), "check -Project App")
        self.assertEqual(scc.get_app_follow_up_commands(docs, REPO_ROOT), [])

    def test_test_impact_selection(self) -> None:
        # StaticChecks.Tests.ps1: test impact selection on a small fixture tree
        fx = self.sandbox / "impact"

        def add_fixture(relative: str, text: str) -> None:
            target = fx / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_text(text, encoding="utf-8", newline="\n")

        def test_class(name: str, body: str) -> str:
            return (
                f"namespace PremiereCalendar.UnitTests;\npublic sealed class {name}\n"
                f"{{\n    [Fact]\n    public void Works() {{ {body} }}\n}}\n"
            )

        unit_dir = "tests/PremiereCalendar.UnitTests"
        add_fixture("PremiereCalendar/Services/IWidget.cs", "namespace PremiereCalendar.Services;\npublic interface IWidget { }\n")
        add_fixture("PremiereCalendar/Services/Widget.cs", "namespace PremiereCalendar.Services;\npublic sealed class Widget : IWidget { }\n")
        add_fixture("PremiereCalendar/Services/WidgetBar.cs", "namespace PremiereCalendar.Services;\npublic sealed class WidgetBar { }\n")
        add_fixture(
            "PremiereCalendar/Services/WidgetConsumer.cs",
            "namespace PremiereCalendar.Services;\npublic sealed class WidgetConsumer { private readonly Widget _foo = new(); }\n",
        )
        add_fixture("PremiereCalendar/Services/Lonely.cs", "namespace PremiereCalendar.Services;\npublic sealed class LonelyThing { }\n")
        add_fixture("PremiereCalendar/Services/Options.cs", "namespace PremiereCalendar.Services;\npublic sealed class Options { }\n")
        add_fixture("PremiereCalendar/Services/Popular.cs", "namespace PremiereCalendar.Services;\npublic sealed class PopularService { }\n")
        add_fixture(
            "PremiereCalendar/Components/Shared/WeatherCard.razor",
            "<div>@Title</div>\n@code { [Parameter] public string Title { get; set; } }\n",
        )
        add_fixture("PremiereCalendar/Hosting/Wiring.cs", "namespace PremiereCalendar.Hosting;\npublic static class Wiring { }\n")
        add_fixture("PremiereCalendar/Program.cs", "var app = 1;\n")
        add_fixture(f"{unit_dir}/WidgetTests.cs", test_class("WidgetTests", "new Widget();"))
        add_fixture(f"{unit_dir}/WidgetBarTests.cs", test_class("WidgetBarTests", "new WidgetBar();"))
        add_fixture(f"{unit_dir}/WidgetConsumerTests.cs", test_class("WidgetConsumerTests", "new WidgetConsumer();"))
        add_fixture(f"{unit_dir}/IWidgetUserTests.cs", test_class("IWidgetUserTests", "IWidget x = null;"))
        add_fixture(f"{unit_dir}/OtherTests.cs", test_class("OtherTests", "var x = 1;"))
        for n in range(1, 31):
            add_fixture(f"{unit_dir}/Popular{n}Tests.cs", test_class(f"Popular{n}Tests", "new PopularService();"))
        add_fixture(
            "tests/PremiereCalendar.ComponentTests/WeatherCardTests.cs",
            "namespace PremiereCalendar.ComponentTests;\npublic sealed class WeatherCardTests\n{\n    [Fact]\n    public void Renders() { Render<WeatherCard>(); }\n}\n",
        )
        add_fixture(
            "tests/PremiereCalendar.IntegrationTests/WidgetIntegrationTests.cs",
            "namespace PremiereCalendar.IntegrationTests;\npublic sealed class WidgetIntegrationTests\n{\n    [Fact]\n    public void Runs() { new Widget(); }\n}\n",
        )

        index = scc.new_test_impact_index(fx)

        def impact(paths: list[str]) -> scc.TestImpactResult:
            return scc.get_test_impact(fx, paths, {}, max_percent=40, max_classes=60, index=index)

        def row_for(result: scc.TestImpactResult, suite: str) -> scc.TestImpactRow | None:
            return next((r for r in result.suites if r.suite == suite), None)

        direct = impact(["PremiereCalendar/Services/WidgetBar.cs"])
        row = row_for(direct, "Unit")
        assert row is not None
        self.assertEqual(row.mode, "Classes")
        self.assertEqual(row.classes, ("WidgetBarTests",))
        self.assertIsNone(row_for(direct, "Component"))
        self.assertIsNone(row_for(direct, "Integration"))

        both = impact(["PremiereCalendar/Services/Widget.cs"])
        hop = row_for(both, "Unit")
        assert hop is not None
        self.assertEqual(sorted(hop.classes), ["IWidgetUserTests", "WidgetConsumerTests", "WidgetTests"])
        int_row = row_for(both, "Integration")
        assert int_row is not None
        self.assertIn("WidgetIntegrationTests", int_row.classes)

        iface = row_for(impact(["PremiereCalendar/Services/IWidget.cs"]), "Unit")
        assert iface is not None
        self.assertIn("IWidgetUserTests", iface.classes)
        self.assertIn("WidgetTests", iface.classes)
        self.assertNotIn("WidgetConsumerTests", iface.classes)
        self.assertNotIn("OtherTests", iface.classes)

        changed_test = row_for(impact([f"{unit_dir}/OtherTests.cs"]), "Unit")
        assert changed_test is not None
        self.assertEqual(changed_test.mode, "Classes")
        self.assertEqual(changed_test.classes, ("OtherTests",))

        razor = impact(["PremiereCalendar/Components/Shared/WeatherCard.razor"])
        comp = row_for(razor, "Component")
        assert comp is not None
        self.assertIn("WeatherCardTests", comp.classes)
        self.assertIsNone(row_for(razor, "Unit"))

        shared = impact(["PremiereCalendar/Program.cs", "PremiereCalendar/Services/WidgetBar.cs"])
        for suite in ("Unit", "Component", "Integration"):
            s_row = row_for(shared, suite)
            assert s_row is not None
            self.assertEqual(s_row.mode, "Full")
        shared_unit = row_for(shared, "Unit")
        assert shared_unit is not None
        self.assertRegex(" ".join(shared_unit.reasons), r"Program\.cs: shared infrastructure")

        wiring_unit = row_for(impact(["PremiereCalendar/Hosting/Wiring.cs"]), "Unit")
        assert wiring_unit is not None
        self.assertEqual(wiring_unit.mode, "Full")

        csproj_int = row_for(
            impact(["PremiereCalendar/PremiereCalendar.csproj", "tests/Shared/Helper.cs"]),
            "Integration",
        )
        assert csproj_int is not None
        self.assertEqual(csproj_int.mode, "Full")

        crowd = row_for(impact(["PremiereCalendar/Services/Popular.cs"]), "Unit")
        assert crowd is not None
        self.assertEqual(crowd.mode, "Full")
        self.assertIn("30 of 35 Unit test classes", " ".join(crowd.reasons))

        generic = row_for(impact(["PremiereCalendar/Services/Options.cs"]), "Unit")
        assert generic is not None
        self.assertEqual(generic.mode, "Full")
        self.assertIn("'Options' is too generic", " ".join(generic.reasons))

        lonely = impact(["PremiereCalendar/Services/Lonely.cs"])
        lonely_unit = row_for(lonely, "Unit")
        lonely_int = row_for(lonely, "Integration")
        assert lonely_unit is not None and lonely_int is not None
        self.assertEqual(lonely_unit.mode, "Full")
        self.assertEqual(lonely_int.mode, "Full")
        self.assertIn("no test references", " ".join(lonely_unit.reasons))

        for unknown in (
            "eng/Test-WithPostgres.ps1",
            "eng/run-with-sdk-cache.sh",
            ".editorconfig",
            "Directory.Packages.props",
        ):
            mixed_unknown = impact(["PremiereCalendar/Services/WidgetBar.cs", unknown])
            for suite in ("Unit", "Component", "Integration"):
                u_row = row_for(mixed_unknown, suite)
                assert u_row is not None
                self.assertEqual(u_row.mode, "Full", f"{unknown} must force whole {suite} suite.")
            u_unit = row_for(mixed_unknown, "Unit")
            assert u_unit is not None
            self.assertIn(f"{unknown}: unclassified", " ".join(u_unit.reasons))

        mixed_benign = impact(
            [
                "PremiereCalendar/Services/WidgetBar.cs",
                "docs/Testing.md",
                "eng/release/Invoke-ReleaseTests.ps1",
                "tests/Harness.Tests.ps1",
                "tests/fixtures/x.json",
                ".gitignore",
            ]
        )
        benign_unit = row_for(mixed_benign, "Unit")
        assert benign_unit is not None
        self.assertEqual(benign_unit.mode, "Classes")
        self.assertIsNone(row_for(mixed_benign, "Component"))

        browser_only = impact(["tests/PremiereCalendar.BrowserTests/Thing.cs"])
        self.assertEqual(browser_only.suites, ())

        heavy = scc.get_test_impact(
            fx,
            ["PremiereCalendar/Services/Widget.cs"],
            {"Unit|WidgetTests": 90, "Unit|OtherTests": 10},
            max_percent=40,
            max_classes=60,
            index=index,
        )
        heavy_unit = row_for(heavy, "Unit")
        assert heavy_unit is not None
        self.assertEqual(heavy_unit.mode, "Full")
        self.assertIn("narrowing saves too little", " ".join(heavy_unit.reasons))

        light = scc.get_test_impact(
            fx,
            ["PremiereCalendar/Services/Widget.cs"],
            {"Unit|WidgetTests": 5, "Unit|OtherTests": 95},
            max_percent=40,
            max_classes=60,
            index=index,
        )
        light_unit = row_for(light, "Unit")
        assert light_unit is not None
        self.assertEqual(light_unit.mode, "Classes")
        self.assertEqual(light_unit.estimated_tests, 5)
        self.assertEqual(light_unit.full_tests, 100)

        names = [
            "PremiereCalendar.UnitTests.WidgetTests.Works",
            "PremiereCalendar.UnitTests.WidgetBarTests.Works",
            "PremiereCalendar.UnitTests.MyWidgetTests.Works",
            "PremiereCalendar.UnitTests.WidgetTestsExtra.Works",
        ]
        token = scc.to_test_class_filter("WidgetTests")
        matched = [name for name in names if token in name]
        self.assertEqual(matched, ["PremiereCalendar.UnitTests.WidgetTests.Works"])

        fake_root = self.sandbox / "repo"
        impact_commands = scc.get_test_impact_commands(both, fake_root)
        self.assertEqual(len(impact_commands), 1)
        self.assertRegex(
            " ".join(impact_commands[0].arguments),
            r"^-Project Unit,Integration -Filter \.IWidgetUserTests\.,\.WidgetConsumerTests\.,\.WidgetTests\.,\.WidgetIntegrationTests\.$",
        )
        mixed_commands = scc.get_test_impact_commands(
            impact(["PremiereCalendar/Services/Popular.cs", "PremiereCalendar/Components/Shared/WeatherCard.razor"]),
            fake_root,
        )
        self.assertEqual(len(mixed_commands), 2)
        self.assertEqual(" ".join(mixed_commands[0].arguments), "-Project Unit")
        self.assertRegex(" ".join(mixed_commands[1].arguments), r"^-Project Component -Filter \.WeatherCardTests\.$")

        # Verify generated filter is accepted by test_with_postgres.plan_test_run.
        runner_plan = twp.plan_test_run(
            twp.TestRunOptions(projects=("Unit",), filters=(impact_commands[0].arguments[-1],), lane="Wsl"),
            root=REPO_ROOT,
            env={"PC_HARNESS_LANE": "Wsl"},
        )
        self.assertIn("-method *.IWidgetUserTests.*", " ".join(runner_plan.runner_arguments))


if __name__ == "__main__":
    unittest.main()
