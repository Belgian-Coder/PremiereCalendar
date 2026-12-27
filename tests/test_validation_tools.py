"""Side-by-side migration of tests/ValidationTools.Tests.ps1.

Tests eng/test_docs.py, eng/test_script_syntax.py,
eng/release/invoke_candidate.py, eng/release/invoke_release_tests.py runner
argv propagation, eng/request-release.py + eng/release-targets.json contract,
and candidate request binding without SDK, WSL, Docker, or database.
"""

from __future__ import annotations

import json
import os
import re
import runpy
import shutil
import signal
import stat
import subprocess
import sys
import tempfile
import unittest
import uuid
from collections.abc import Callable
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
ENG_DIR = REPO_ROOT / "eng"
RELEASE_DIR = ENG_DIR / "release"
for _p in (str(ENG_DIR), str(RELEASE_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

import invoke_candidate as ic  # noqa: E402
import invoke_release_tests as irt  # noqa: E402
import release_common as rc  # noqa: E402
import test_docs  # noqa: E402
import test_script_syntax  # noqa: E402

CREATE_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
CREATE_NEW_PROCESS_GROUP = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0) if os.name == "nt" else 0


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


class ValidationToolsTests(unittest.TestCase):
    """Maps to Docs, Syntax, and Candidate sections of tests/ValidationTools.Tests.ps1."""

    def setUp(self) -> None:
        self._saved_env = {k: os.environ.get(k) for k in ("BUILD_RELEASE_PROJECT_ROOT", "PC_HARNESS_LANE")}
        for key in self._saved_env:
            os.environ.pop(key, None)
        self.addCleanup(self._restore_env)
        self.temp_base = Path(tempfile.gettempdir()).resolve()
        self.sandbox = Path(tempfile.mkdtemp(prefix="pc-validation-")).resolve()
        self.addCleanup(self._cleanup_sandbox)
        self.hooks = self.sandbox / "empty-hooks"
        self.templates = self.sandbox / "empty-templates"
        self.hooks.mkdir()
        self.templates.mkdir()
        self.repo = self.sandbox / "repo"
        (self.repo / "eng").mkdir(parents=True)
        code, out, err = _run_hidden(
            [
                "git",
                "--no-optional-locks",
                "-c",
                f"core.hooksPath={self.hooks}",
                "-C",
                str(self.repo),
                "init",
                "--quiet",
                f"--template={self.templates}",
            ]
        )
        self.assertEqual(code, 0, err or out)
        self._write("README.md", "# Fixture")
        self._write("AGENTS.md", "# Guidance")
        self._write("docs/Present.md", "# Existing heading")
        self._write("docs/Evidence-20261115.md", "[missing historical output](../artifacts/missing.json)")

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

    def _write(self, relative: str, text: str) -> Path:
        destination = self.repo / relative
        destination.parent.mkdir(parents=True, exist_ok=True)
        destination.write_text(text.replace("\r\n", "\n"), encoding="utf-8", newline="\n")
        return destination

    def test_docs_section(self) -> None:
        # ValidationTools.Tests.ps1: Section 'Docs'
        strict = test_docs.check_docs(self.repo, source_only=False)
        self.assertEqual(len(strict.errors), 1)
        cli_rc, _cli_out, cli_err = _run_hidden(
            [sys.executable, "-B", str(ENG_DIR / "test_docs.py"), "--root", str(self.repo)]
        )
        self.assertEqual(cli_rc, 1)
        self.assertIn("1 documentation problem", cli_err)

        source_only = test_docs.check_docs(self.repo, source_only=True)
        self.assertEqual(source_only.errors, ())
        self.assertEqual(len(source_only.unavailable_evidence), 1)

        self._write("docs/Evidence-20261115.md", "[missing source](Missing.md)")
        self.assertEqual(len(test_docs.check_docs(self.repo, source_only=True).errors), 1)

        self._write("docs/Evidence-20261115.md", "[wrong anchor](Present.md#missing)")
        self.assertEqual(len(test_docs.check_docs(self.repo, source_only=True).errors), 1)

        self._write("docs/Evidence-20261115.md", "[partial anchor](Present.md#existing)")
        self.assertEqual(len(test_docs.check_docs(self.repo, source_only=True).errors), 1)

        self._write("docs/Present.md", "No headings")
        self.assertEqual(len(test_docs.check_docs(self.repo, source_only=True).errors), 1)

        self._write("docs/Present.md", "# Existing heading")
        self._write("docs/Evidence-20261115.md", "[valid source](Present.md#existing-heading)")
        self._write("README.md", "[missing evidence](artifacts/missing.json)")
        self.assertEqual(len(test_docs.check_docs(self.repo, source_only=True).errors), 1)

        self._write("README.md", "[valid source](docs/Present.md#existing-heading)")
        self.assertEqual(test_docs.check_docs(self.repo, source_only=True).errors, ())

    def test_syntax_section(self) -> None:
        # ValidationTools.Tests.ps1: Section 'Syntax'
        self._write("eng/invalid.ps1", "function Broken {")
        res = test_script_syntax.check_script_syntax(self.repo, python_executable=sys.executable)
        self.assertGreaterEqual(len(res.problems), 1)

        self._write("eng/invalid.ps1", "[string[]]$pull = if ($x) { @('--pull=never') } else { @() }")
        res = test_script_syntax.check_script_syntax(self.repo, python_executable=sys.executable)
        self.assertGreaterEqual(len(res.problems), 1)

        self._write("eng/invalid.ps1", "# valid PowerShell")
        self._write("eng/one.py", "value = 1")
        self._write("eng/two.py", "value = 2")
        res = test_script_syntax.check_script_syntax(self.repo, python_executable=sys.executable)
        self.assertEqual(res.problems, ())

        self._write("eng/two.py", "def broken(")
        res = test_script_syntax.check_script_syntax(self.repo, python_executable=sys.executable)
        self.assertGreaterEqual(len(res.problems), 1)

        self._write("eng/two.py", "value = 2")
        res = test_script_syntax.check_script_syntax(self.repo, python_executable=sys.executable)
        self.assertEqual(res.problems, ())
        self.assertEqual(list(self.repo.rglob("*.pyc")), [], "Python syntax check wrote bytecode.")

    def test_candidate_section(self) -> None:
        # ValidationTools.Tests.ps1: Section 'Candidate'
        code, rev_out, rev_err = _run_hidden(["git", "--no-optional-locks", "-C", str(REPO_ROOT), "rev-parse", "HEAD"])
        self.assertEqual(code, 0, rev_err)
        revision = rev_out.strip()
        candidate_output = REPO_ROOT / "artifacts" / "release" / f"plan-only-{uuid.uuid4().hex}"

        plan = ic.plan_candidate(
            ic.CandidateOptions(target="linux-amd64", mode="plan", revision=revision, output=candidate_output),
            repo_root=REPO_ROOT,
        )
        self.assertFalse(plan.payload["ReleaseAccepted"])
        self.assertFalse(plan.payload["UploadSupported"])
        self.assertIn(revision, plan.commands["package"])

        dry_rc, _dry_out, dry_err = _run_hidden(
            [
                sys.executable,
                "-B",
                str(RELEASE_DIR / "invoke_candidate.py"),
                "--target",
                "linux-amd64",
                "--mode",
                "package",
                "--revision",
                revision,
                "--output",
                str(candidate_output),
                "--dry-run",
            ]
        )
        self.assertEqual(dry_rc, 0, dry_err)
        self.assertFalse(candidate_output.exists(), "Candidate dry-run created output.")

        with self.assertRaisesRegex(rc.ReleaseRefusalError, "Candidate upload is unsupported"):
            ic.plan_candidate(
                ic.CandidateOptions(target="linux-amd64", mode="upload", revision=revision, output=candidate_output),
                repo_root=REPO_ROOT,
            )
        with self.assertRaisesRegex(rc.ReleaseError, "must stay under"):
            ic.plan_candidate(
                ic.CandidateOptions(target="linux-amd64", mode="package", revision=revision, output=REPO_ROOT),
                repo_root=REPO_ROOT,
            )

        default_plan = ic.plan_candidate(
            ic.CandidateOptions(target="linux-amd64", mode="plan", revision=revision, output=candidate_output),
            repo_root=REPO_ROOT,
        )
        for flag in ("--cpus", "--max-threads", "--build-max-cpu-count"):
            argv = default_plan.commands["validate"]
            self.assertEqual(argv[argv.index(flag) + 1], "auto")

        bounded_plan = ic.plan_candidate(
            ic.CandidateOptions(
                target="linux-amd64", mode="plan", revision=revision, output=candidate_output, jobs="3"
            ),
            repo_root=REPO_ROOT,
        )
        for flag in ("--cpus", "--max-threads", "--build-max-cpu-count"):
            argv = bounded_plan.commands["validate"]
            self.assertEqual(argv[argv.index(flag) + 1], "3")

        # Release test runner argv crosses boundary with stubbed test_runner (no DB/build/Docker).
        compose_text = (REPO_ROOT / "compose.yaml").read_text(encoding="utf-8")
        pg_match = re.search(r"(?m)^\s*image:\s*(postgres:\S+@sha256:[0-9a-f]{64})\s*$", compose_text)
        assert pg_match is not None
        bundle = self.sandbox / "bundle"
        bundle.mkdir()
        (bundle / "release-config.json").write_text(
            json.dumps(
                {
                    "schema": 1,
                    "version": "1.2.24",
                    "bundleName": "1.2.24-fixture",
                    "imageTag": "premierecalendar:1.2.24",
                    "resourcePrefix": "pcfix123",
                    "postgresImage": pg_match.group(1),
                    "postgres19Candidate": False,
                    "endpointId": 2,
                    "portainerApiScript": rc.DEFAULT_PORTAINER_API,
                },
                indent=2,
            ),
            encoding="utf-8",
            newline="\n",
        )
        release_plan = irt.plan_release_tests(
            irt.ReleaseTestsOptions(
                bundle=bundle,
                expected_revision=revision,
                wsl_distribution="PC-MARC-Dev",
                cpus="3",
                max_threads="5",
                build_max_cpu_count="2",
                timeout_seconds=1800,
                build_volume="fixture-linux-amd64-build",
                nuget_volume="fixture-linux-amd64-nuget",
            ),
            repo_root=REPO_ROOT,
        )
        results_dir = self.sandbox / "fixture-results"
        results_dir.mkdir()
        (results_dir / "local-data").mkdir()
        (results_dir / "local-data" / "secret.log").write_text("exclude me\n", encoding="utf-8", newline="\n")
        for suite_title in ("Unit", "Component", "Integration"):
            (results_dir / f"{suite_title}.ctrf.json").write_text(
                json.dumps({"results": {"summary": {"passed": 2, "failed": 0, "other": 0, "pending": 0, "skipped": 0}}}),
                encoding="utf-8",
                newline="\n",
            )
        captured_cmd: list[str] = []

        def fake_git(_root: Path, argv: list[str]) -> rc.SubprocessResult:
            if "rev-parse" in argv:
                return rc.SubprocessResult(0, revision + "\n", "")
            return rc.SubprocessResult(0, "", "")

        def fake_python(argv: list[str]) -> rc.SubprocessResult:
            if "--output" in argv:
                out_file = Path(argv[argv.index("--output") + 1])
                out_file.write_text('{"schema":1,"files":{}}\n', encoding="utf-8", newline="\n")
            return rc.SubprocessResult(0, "", "")

        def fake_runner(argv: tuple[str, ...] | list[str], log_path: Path) -> tuple[int, str | None]:
            captured_cmd.extend(str(a) for a in argv)
            log_path.write_text(
                "PC_TEST_BUDGET engineCpus=8 runnerCpus=3 maxThreads=5 buildMaxCpuCount=2 postgresCpus=2 timeoutSeconds=1800\n"
                f"Results folder: {results_dir}\n",
                encoding="utf-8",
                newline="\n",
            )
            return 0, str(results_dir)

        session = rc.ReleaseSession(repo_root=REPO_ROOT, git_runner=fake_git, python_runner=fake_python)
        outcome = irt.apply_release_tests(release_plan, session=session, test_runner=fake_runner)
        self.assertEqual(captured_cmd[0], sys.executable)
        self.assertEqual(captured_cmd[1], "-B")
        self.assertTrue(captured_cmd[2].endswith("test_with_postgres.py"))
        self.assertIn("--no-cache", captured_cmd)
        self.assertEqual(captured_cmd[captured_cmd.index("--lane") + 1], "Wsl")
        self.assertEqual(captured_cmd[captured_cmd.index("--cpus") + 1], "3")
        self.assertEqual(captured_cmd[captured_cmd.index("--max-threads") + 1], "5")
        self.assertEqual(captured_cmd[captured_cmd.index("--build-max-cpu-count") + 1], "2")
        self.assertEqual(captured_cmd[captured_cmd.index("--wsl-distribution") + 1], "PC-MARC-Dev")
        self.assertEqual(captured_cmd[captured_cmd.index("--timeout-seconds") + 1], "1800")
        self.assertEqual(captured_cmd[captured_cmd.index("--build-volume") + 1], "fixture-linux-amd64-build")
        self.assertEqual(captured_cmd[captured_cmd.index("--nuget-volume") + 1], "fixture-linux-amd64-nuget")
        self.assertNotIn("--filter", captured_cmd)
        self.assertNotIn("--query-filter", captured_cmd)
        self.assertFalse(outcome["receipt"]["reusedResults"])
        self.assertEqual(outcome["receipt"]["resources"]["postgresCpus"], 2)
        self.assertFalse((bundle / "tests" / "local-data").exists(), "local-data must be excluded from bundle.")

        # Shared client contract validates eng/release-targets.json offline.
        client = runpy.run_path(str(ENG_DIR / "request-release.py"), run_name="contract_test")
        manifest = client["load_manifest"]((ENG_DIR / "release-targets.json").read_bytes())
        target = manifest["targets"]["nas-linux-amd64"]
        self.assertEqual(
            set(target["parameters"]),
            {
                "version",
                "expectedOldVersion",
                "expectedOldDigest",
                "expectedStackRevision",
                "wslDistribution",
                "postgres19Candidate",
            },
        )
        self.assertEqual(target["parameters"]["wslDistribution"]["default"], "Ubuntu-24.04")
        self.assertEqual(target["parameters"]["wslDistribution"]["hostDefaults"]["pc-marc"], "PC-MARC-Dev")
        self.assertEqual(target["parameters"]["postgres19Candidate"]["default"], "false")
        self.assertEqual(target["parameters"]["postgres19Candidate"]["pattern"], "^(true|false)$")
        self.assertEqual(target["uploadPolicy"], "unsupported")
        self.assertEqual(target["commands"]["upload"], [])
        for phase in ("validate", "package"):
            argv = client["interpolate"](
                target["commands"][phase][0],
                {"commit": "a" * 40, "output": "fixture-output", "target": "nas-linux-amd64", "jobs": "2"},
                {
                    "version": "0.0.2",
                    "expectedOldVersion": "0.0.1",
                    "expectedOldDigest": "sha256:" + ("b" * 64),
                    "expectedStackRevision": "1",
                    "wslDistribution": "PC-MARC-Dev",
                    "postgres19Candidate": "true",
                },
            )
            self.assertEqual(argv[0], r"C:\Program Files\PowerShell\7\pwsh.exe")
            self.assertEqual(argv[argv.index("-ExpectedOldVersion") + 1], "0.0.1")
            self.assertEqual(argv[argv.index("-ExpectedStackRevision") + 1], "1")
            self.assertEqual(argv[argv.index("-WslDistribution") + 1], "PC-MARC-Dev")
            self.assertEqual(argv[argv.index("-Postgres19Candidate") + 1], "true")

        # Candidate request binding preserves selected WSL distribution and postgres19Candidate flag.
        common_kwargs = {
            "target": "linux-amd64",
            "mode": "validate",
            "revision": "a" * 40,
            "output": candidate_output,
            "version": "1.2.24",
            "expected_old_version": "1.2.23",
            "expected_old_digest": "sha256:" + ("b" * 64),
            "expected_stack_revision": 22,
            "jobs": "auto",
        }
        ubuntu = ic.new_candidate_request_binding(
            ic.CandidateOptions(**common_kwargs, wsl_distribution="Ubuntu-24.04", postgres19_candidate=False)
        )
        pc_marc = ic.new_candidate_request_binding(
            ic.CandidateOptions(**common_kwargs, wsl_distribution="PC-MARC-Dev", postgres19_candidate=False)
        )
        pg19 = ic.new_candidate_request_binding(
            ic.CandidateOptions(**common_kwargs, wsl_distribution="PC-MARC-Dev", postgres19_candidate=True)
        )
        self.assertEqual(ubuntu["schema"], 3)
        self.assertEqual(ubuntu["wslDistribution"], "Ubuntu-24.04")
        self.assertEqual(pc_marc["wslDistribution"], "PC-MARC-Dev")
        self.assertEqual(ubuntu["sourceRevision"], pc_marc["sourceRevision"])
        self.assertIs(ubuntu["postgres19Candidate"], False)
        self.assertIs(pg19["postgres19Candidate"], True)


if __name__ == "__main__":
    unittest.main()
