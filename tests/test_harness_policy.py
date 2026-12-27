"""Side-by-side migration of tests/HarnessPolicy.Tests.ps1.

Enforces harness speed, ext4 mirror, native feedback-lane isolation, release
gate policy, Trivy DB fail-closed check, and AGENTS.md teaching invariants.
No WSL, Docker, SDK, or network is used; plans are evaluated read-only.
"""

from __future__ import annotations

import os
import re
import subprocess
import sys
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
ENG_DIR = REPO_ROOT / "eng"
RELEASE_DIR = ENG_DIR / "release"
for _p in (str(ENG_DIR), str(RELEASE_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

import harness_common as hc  # noqa: E402
import static_checks_common as scc  # noqa: E402
import test_with_postgres as twp  # noqa: E402
import wsl_docker  # noqa: E402

CREATE_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
CREATE_NEW_PROCESS_GROUP = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0) if os.name == "nt" else 0
SOURCE_MOUNT_RE = re.compile(r"-v\s+(?P<source>[^\s]+?):/src(?=[\s:\"'`]|$)")
MNT_SRC_RE = re.compile(r"/mnt/[a-z]/[^\s\"']*:/src")
DOTNET_CLI_HOME_RE = re.compile(r"DOTNET_CLI_HOME[\"']?\s*[=:]")
DOTNET_TOOLS_PATH_FALSE_RE = re.compile(r"DOTNET_ADD_GLOBAL_TOOLS_TO_PATH[\"']?\s*[=:]\s*[\"']?false")


def _read_repo(relative: str) -> str:
    return (REPO_ROOT / relative).read_text(encoding="utf-8")


def _iter_eng_files(*suffixes: str) -> list[Path]:
    wanted = {s.lower() for s in suffixes}
    found: list[Path] = []
    for root_dir, dirnames, filenames in os.walk(ENG_DIR, followlinks=False):
        dirnames[:] = sorted(d for d in dirnames if d != "__pycache__")
        for name in sorted(filenames):
            candidate = Path(root_dir) / name
            if candidate.suffix.lower() in wanted:
                found.append(candidate)
    return found


def _iter_release_files(*suffixes: str) -> list[Path]:
    wanted = {s.lower() for s in suffixes}
    found: list[Path] = []
    for root_dir, dirnames, filenames in os.walk(RELEASE_DIR, followlinks=False):
        dirnames[:] = sorted(d for d in dirnames if d != "__pycache__")
        for name in sorted(filenames):
            candidate = Path(root_dir) / name
            if candidate.suffix.lower() in wanted:
                found.append(candidate)
    return found


class HarnessPolicyTests(unittest.TestCase):
    """Maps to sections 1, 2, 2b, 3, 4, and 5 of tests/HarnessPolicy.Tests.ps1."""

    def setUp(self) -> None:
        self._saved_lane = os.environ.get("PC_HARNESS_LANE")
        self._had_lane = "PC_HARNESS_LANE" in os.environ
        self.addCleanup(self._restore_lane)

    def _restore_lane(self) -> None:
        if self._had_lane and self._saved_lane is not None:
            os.environ["PC_HARNESS_LANE"] = self._saved_lane
        else:
            os.environ.pop("PC_HARNESS_LANE", None)

    def test_source_mounts_and_no_tracked_symlinks(self) -> None:
        # HarnessPolicy.Tests.ps1: section 1
        for file_path in _iter_eng_files(".ps1", ".sh", ".py"):
            rel = file_path.relative_to(REPO_ROOT).as_posix()
            text = file_path.read_text(encoding="utf-8")
            for match in SOURCE_MOUNT_RE.finditer(text):
                source = match.group("source")
                allowed = bool(
                    re.search(r"pc_src|__SRC__|\$\(ConvertTo-ShellQuoted \$staging\)|\{q_staging\}", source)
                )
                self.assertTrue(allowed, f"{rel} mounts '{source}' as /src instead of the ext4 source mirror.")
            self.assertIsNone(MNT_SRC_RE.search(text), f"{rel} bind-mounts a /mnt/<drive> path as /src.")

        compose_text = _read_repo("compose.dev.yaml")
        self.assertRegex(compose_text, r"\$\{PREMIERECALENDAR_SOURCE_DIR:[^}]+\}:/src:ro")

        clean_env = {k: v for k, v in os.environ.items() if not k.upper().startswith("GIT_")}
        clean_env["GIT_OPTIONAL_LOCKS"] = "0"
        clean_env["GIT_TERMINAL_PROMPT"] = "0"
        kwargs: dict[str, object] = {
            "capture_output": True,
            "text": True,
            "encoding": "utf-8",
            "env": clean_env,
            "timeout": 30,
            "shell": False,
        }
        if CREATE_NO_WINDOW:
            kwargs["creationflags"] = CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP
        completed = subprocess.run(["git", "--no-optional-locks", "-C", str(REPO_ROOT), "ls-files", "-s"], **kwargs)
        self.assertEqual(completed.returncode, 0, completed.stderr)
        tracked_links = [line for line in completed.stdout.splitlines() if line.startswith("120000 ")]
        self.assertEqual(tracked_links, [], f"Tracked symlinks are unsupported by source mirror: {tracked_links}")

    def test_wsl_helper_defaults_and_plans(self) -> None:
        # HarnessPolicy.Tests.ps1: section 2
        wsl_env = {"PC_HARNESS_LANE": "Wsl"}
        test_plan = twp.plan_test_run(twp.TestRunOptions(projects=("Unit",)), root=REPO_ROOT, env=wsl_env)
        self.assertEqual(test_plan.plan_payload["SourceMount"], "Mirror")
        self.assertRegex(str(test_plan.plan_payload["SourceStorage"]), r"^wsl:.*mirror")

        test_py_text = _read_repo("eng/test_with_postgres.py")
        self.assertIn("--no-cache", test_py_text)
        self.assertIn("REUSED passing results", test_py_text)
        test_ps1_text = _read_repo("eng/Test-WithPostgres.ps1")
        self.assertRegex(test_ps1_text, r"\[switch\]\s*\$NoCache")
        self.assertIn("REUSED passing results", test_ps1_text)

        roster_plan = twp.plan_test_run(twp.TestRunOptions(), root=REPO_ROOT, env=wsl_env)
        self.assertEqual(test_plan.plan_payload["Cpus"], "auto")
        self.assertEqual(test_plan.plan_payload["BuildMaxCpuCount"], "auto")
        self.assertEqual(test_plan.plan_payload["TimeoutSeconds"], 1500)
        self.assertEqual(roster_plan.plan_payload["TimeoutSeconds"], 3300)

        check_plan = wsl_docker.plan_wsl_docker(
            wsl_docker.WslDockerOptions(action="check", project="App"),
            root=REPO_ROOT,
            env=wsl_env,
        )
        self.assertRegex(str(check_plan.payload["Command"]), r"__SRC__|pc_src")
        self.assertRegex(str(check_plan.payload["Command"]), r"maxcpucount:\$pc_budget")

    def test_native_lane_feedback_only_and_isolation(self) -> None:
        # HarnessPolicy.Tests.ps1: section 2b
        self.assertEqual(hc.resolve_host_lane("Auto", is_windows_host=False, env={}), "Native")
        self.assertEqual(hc.resolve_host_lane("Auto", is_windows_host=True, env={}), "Wsl")

        files_to_check = [*_iter_eng_files(".ps1", ".sh", ".py"), REPO_ROOT / "compose.dev.yaml"]
        for file_path in files_to_check:
            content = file_path.read_text(encoding="utf-8")
            if DOTNET_CLI_HOME_RE.search(content):
                self.assertRegex(
                    content,
                    DOTNET_TOOLS_PATH_FALSE_RE,
                    f"{file_path.name} sets DOTNET_CLI_HOME without DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false.",
                )

        native_plan = twp.plan_test_run(
            twp.TestRunOptions(projects=("Unit",), lane="Native"),
            root=REPO_ROOT,
            env={},
        )
        payload = native_plan.plan_payload
        self.assertEqual(payload["Lane"], "native")
        self.assertIn("feedback only", payload["Acceptance"])
        self.assertIn("container builder", payload["Acceptance"])
        self.assertNotIn("WslDistribution", payload)
        self.assertNotIn("DevImage", payload)

        # Native block in Python test_with_postgres.py (plan + apply).
        test_py_text = _read_repo("eng/test_with_postgres.py")
        plan_start = test_py_text.index('if host_lane == "Native":')
        plan_end = test_py_text.index("def build_wsl_inner_script", plan_start)
        apply_start = test_py_text.index("def _apply_native(")
        apply_end = test_py_text.index("def _apply_wsl(", apply_start)
        py_native_block = test_py_text[plan_start:plan_end] + "\n" + test_py_text[apply_start:apply_end]
        forbidden_py = (
            r"invoke_mirrored_wsl|convert_to_wsl_path|invoke_wsl|assert_wsl_running"
            r"|wsl\.exe|docker\s+(run|exec|create|network|info|image)"
        )
        self.assertGreater(len(py_native_block), 500)
        self.assertIsNone(re.search(forbidden_py, py_native_block))
        self.assertIn("Browser", py_native_block)
        self.assertIn("invoke_with_native_postgres", py_native_block)

        # Native block in legacy Test-WithPostgres.ps1.
        test_ps1_text = _read_repo("eng/Test-WithPostgres.ps1")
        ps_start = test_ps1_text.index("if ($hostLane -eq 'Native')")
        ps_end = test_ps1_text.index("\nif ($Plan) {", ps_start)
        ps_native_block = test_ps1_text[ps_start:ps_end]
        forbidden_ps = (
            r"Invoke-HarnessMirroredWsl|ConvertTo-WslPath|Invoke-HarnessWsl|Assert-HarnessWslRunning"
            r"|wsl\.exe|docker\s+(run|exec|create|network|info|image)"
        )
        self.assertGreater(len(ps_native_block), 500)
        self.assertIsNone(re.search(forbidden_ps, ps_native_block))
        self.assertIn("Browser", ps_native_block)
        self.assertIn("Invoke-HarnessWithNativePostgres", ps_native_block)

        # eng/release/ must never use the native feedback lane.
        release_forbidden = re.compile(
            r"Lane\s+Native|Resolve-HarnessHostLane|Invoke-HarnessWithNativePostgres|Get-HarnessNativePlatform"
            r"|-PostgresBin|resolve_host_lane|invoke_with_native_postgres|get_native_platform|--postgres-bin"
        )
        for rel_file in _iter_release_files(".ps1", ".py", ".sh"):
            text = rel_file.read_text(encoding="utf-8")
            self.assertIsNone(
                release_forbidden.search(text),
                f"{rel_file.name} uses the native feedback lane; release acceptance stays on Windows/WSL.",
            )

        with self.assertRaises(ValueError):
            twp.plan_test_run(
                twp.TestRunOptions(
                    lane="Native",
                    wsl_distribution="Ubuntu-24.04",
                    explicit_container_flags=frozenset({"--wsl-distribution"}),
                ),
                root=REPO_ROOT,
                env={},
            )

    def test_change_aware_validation_policy(self) -> None:
        # HarnessPolicy.Tests.ps1: section 3
        self.assertTrue(callable(getattr(scc, "get_test_impact", None)))
        validation_py = _read_repo("eng/invoke_validation.py")
        self.assertIn("full_suites", validation_py)
        self.assertRegex(validation_py, r"get_test_impact|TestImpact")

        cls = scc.ChangeClassification(
            paths=("PremiereCalendar/Services/X.cs",),
            docs_only=False,
            run_all=False,
            static_names=("GitDiffCheck",),
            build_app=True,
            suites=("Unit",),
            browser_needed=False,
            browser_project=False,
            reasons=(),
        )
        follow_ups = scc.get_app_follow_up_commands(cls, REPO_ROOT)
        app_checks = [cmd for cmd in follow_ups if " ".join(cmd.arguments) == "check -Project App"]
        self.assertEqual(app_checks, [], "A separate App build must not run before a test run that compiles the app.")

    def test_release_gates_cache_cleanup_and_scan_policy(self) -> None:
        # HarnessPolicy.Tests.ps1: section 4
        self.assertTrue((RELEASE_DIR / "invoke_local_gates.py").is_file())
        self.assertTrue((RELEASE_DIR / "Invoke-LocalGates.ps1").is_file())

        release_tests_py = _read_repo("eng/release/invoke_release_tests.py")
        self.assertIn("reusedResults", release_tests_py)
        self.assertIn('"--no-cache"', release_tests_py)
        self.assertIn('"--lane"', release_tests_py)
        self.assertIn('"Wsl"', release_tests_py)
        self.assertIn('lane="Wsl"', release_tests_py)
        self.assertIn("no_cache=True", release_tests_py)
        self.assertIn("^REUSED passing results from", release_tests_py)
        self.assertIn('"reusedResults": False', release_tests_py)
        self.assertIn(r"postgresCpus=(\d+)", release_tests_py)
        self.assertNotIn('"postgresCpus": 2', release_tests_py)
        self.assertIn('"local-data"', release_tests_py)

        # Result cache gating and source re-hash checks in test_with_postgres.py.
        test_py_text = _read_repo("eng/test_with_postgres.py")
        self.assertRegex(
            test_py_text,
            r"cache_enabled\s*=\s*\(\s*not opts\.no_cache\s+and not opts\.no_build\s+"
            r"and not opts\.fresh_build\s+and opts\.source_mount == \"Mirror\"\s*\)",
        )
        self.assertIn("cache_enabled = not opts.no_cache and not opts.no_build and not opts.fresh_build", test_py_text)
        self.assertEqual(len(re.findall(r"is_source_unchanged", test_py_text)), 2)

        # Cleanup bounds: 45 s per-call limit, 300 s guest grace, 120 s release docker-info probe.
        self.assertIn("timeout --kill-after=1s 45s docker", test_py_text)
        self.assertNotIn("timeout --kill-after=1s 18s", test_py_text)
        self.assertIn("min(300, max(30, plan.timeout_seconds // 3))", test_py_text)
        self.assertIn("15 <= cleanup_grace_seconds <= 300", _read_repo("eng/wsl_transport.py"))
        release_common_py = _read_repo("eng/release/release_common.py")
        self.assertRegex(release_common_py, r"def assert_local_docker_available[\s\S]{0,400}call_limit=120\.0")
        self.assertIn('jobs: str = "auto"', _read_repo("eng/release/invoke_candidate.py"))

        # Trivy DB age check fails closed on a failing find.
        scans_py = _read_repo("eng/release/invoke_scans.py")
        self.assertRegex(scans_py, r"stale=\$\(find .* -mmin \+300\) \|\| stale=find-failed")
        self.assertNotIn('-n "$(find', scans_py)

        # Every gate step has a deadline and deadline stopper.
        gates_py = _read_repo("eng/release/invoke_local_gates.py")
        self.assertIn("step_deadline_seconds", gates_py)
        self.assertIn("stop_at_deadline", gates_py)

    def test_agents_md_preserves_policy_guidance(self) -> None:
        # HarnessPolicy.Tests.ps1: section 5
        agents = re.sub(r"\s+", " ", _read_repo("AGENTS.md"))
        for phrase in (
            "Invoke-Validation.ps1 -Changed",
            "Invoke-StaticChecks.ps1",
            "Invoke-LocalGates",
            "ext4 source mirror",
            "NoCache",
            "impact",
            "once per release candidate",
            "auto",
            "release gates always run their own tests with `-NoCache`",
        ):
            self.assertIn(phrase, agents, f"AGENTS.md no longer mentions '{phrase}'.")


if __name__ == "__main__":
    unittest.main()
