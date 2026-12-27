"""Standalone harness tests (migrated from tests/Harness.Tests.ps1).

No real SDK, Docker, WSL, credentials, SSH, or test database are used.
Every mutating test runs in a disposable OS temp sandbox; the real worktree
is never mutated.
"""

from __future__ import annotations

import base64
import hashlib
import inspect
import json
import os
import re
import shutil
import stat
import subprocess
import sys
import tarfile
import tempfile
import unittest
import xml.etree.ElementTree as ET
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from typing import Any
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parent.parent
ENG_DIR = REPO_ROOT / "eng"
RELEASE_DIR = ENG_DIR / "release"
for _entry in (str(ENG_DIR), str(RELEASE_DIR)):
    if _entry not in sys.path:
        sys.path.insert(0, _entry)

import harness_common as hc  # noqa: E402
import invoke_release_tests as irt  # noqa: E402
import release_common as rc  # noqa: E402
import test_with_postgres as twp  # noqa: E402
import wsl_docker as wd  # noqa: E402
import wsl_transport as wt  # noqa: E402

CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
CREATE_NEW_PROCESS_GROUP: int = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0) if os.name == "nt" else 0
FILTER_EXPR = "FullyQualifiedName~Calendar.A'B$(touch NEVER)"
RUNNER_FILTER = "*Calendar.A'B$(touch NEVER)*"


def _remove_readonly(func: Any, path: str, _exc: BaseException) -> None:
    os.chmod(path, stat.S_IWRITE | stat.S_IREAD)
    func(path)


def _cleanup_temp_dir(path: Path, temp_base: Path) -> None:
    resolved = path.resolve(strict=False)
    base_resolved = temp_base.resolve(strict=False)
    if not resolved.is_relative_to(base_resolved) or resolved == base_resolved:
        raise RuntimeError(f"Refusing to remove unexpected temp path: {resolved}")
    if path.is_symlink():
        raise RuntimeError(f"Refusing to remove symlinked temp path: {path}")
    if resolved.exists():
        shutil.rmtree(resolved, onexc=_remove_readonly)


def _resolve_bash() -> str | None:
    if os.name == "nt":
        git_bash = Path(os.environ.get("ProgramFiles", r"C:\Program Files")) / "Git" / "bin" / "bash.exe"
        return str(git_bash) if git_bash.is_file() else None
    return shutil.which("bash")


def _to_msys_path(path: Path) -> str:
    raw = str(path.resolve(strict=False))
    if os.name == "nt" and len(raw) >= 3 and raw[1] == ":" and raw[2] in ("\\", "/"):
        return "/" + raw[0].lower() + "/" + raw[3:].replace("\\", "/")
    return raw


def _to_mock_wsl_path(path: Path) -> str:
    raw = str(path.resolve(strict=False)).replace("\\", "/")
    if os.name == "nt" and len(raw) >= 3 and raw[1] == ":" and raw[2] == "/":
        return "/mnt/" + raw[0].lower() + "/" + raw[3:]
    return raw


def _raw_blob_id(data: bytes) -> str:
    header = f"blob {len(data)}\0".encode("ascii")
    return hashlib.sha1(header + data).hexdigest()


def _run_bash(
    bash: str,
    args: list[str],
    script_text: str,
    *,
    env: dict[str, str] | None = None,
    timeout_seconds: float = 30.0,
) -> tuple[int, str, str]:
    kwargs: dict[str, Any] = {
        "stdin": subprocess.PIPE,
        "stdout": subprocess.PIPE,
        "stderr": subprocess.PIPE,
        "env": env,
        "shell": False,
    }
    if os.name == "nt":
        kwargs["creationflags"] = CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP
    else:
        kwargs["start_new_session"] = True
    proc = subprocess.Popen([bash, *args], **kwargs)
    try:
        out_b, err_b = proc.communicate(
            input=script_text.replace("\r\n", "\n").encode("utf-8"),
            timeout=timeout_seconds,
        )
        return (
            int(proc.returncode),
            out_b.decode("utf-8", errors="replace"),
            err_b.decode("utf-8", errors="replace"),
        )
    except subprocess.TimeoutExpired as exc:
        if os.name == "nt":
            subprocess.run(
                ["taskkill", "/PID", str(proc.pid), "/T", "/F"],
                capture_output=True,
                timeout=5,
                check=False,
                creationflags=CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP,
                shell=False,
            )
        else:
            import signal

            os.killpg(proc.pid, signal.SIGKILL)
        proc.communicate(timeout=5.0)
        raise AssertionError(f"Bash invocation exceeded {timeout_seconds}s deadline.") from exc


def _init_git_repo(repo_dir: Path, *, copy_compose: bool = False) -> None:
    repo_dir.mkdir(parents=True, exist_ok=True)
    if copy_compose:
        shutil.copy2(REPO_ROOT / "compose.yaml", repo_dir / "compose.yaml")
        shutil.copy2(REPO_ROOT / "compose.dev.yaml", repo_dir / "compose.dev.yaml")
        (repo_dir / ".gitignore").write_text("artifacts/\n.secrets/\n", encoding="utf-8", newline="\n")
    git_exe = shutil.which("git")
    if not git_exe:
        raise RuntimeError("git executable is required for harness fixture repo.")
    clean_env = {k: v for k, v in os.environ.items() if not k.upper().startswith("GIT_")}
    clean_env["GIT_OPTIONAL_LOCKS"] = "0"
    clean_env["GIT_TERMINAL_PROMPT"] = "0"
    kwargs: dict[str, Any] = {"env": clean_env, "shell": False, "capture_output": True, "timeout": 30}
    if CREATE_NO_WINDOW:
        kwargs["creationflags"] = CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP
    for git_args in (
        ["init", "-q"],
        ["add", "-A"],
    ):
        res = subprocess.run([git_exe, "-C", str(repo_dir), "-c", "core.autocrlf=true", *git_args], **kwargs)
        if res.returncode != 0:
            raise RuntimeError(f"git {git_args} failed: {res.stderr.decode('utf-8', errors='replace')}")


def _git_cmd(repo_dir: Path, args: list[str]) -> None:
    git_exe = shutil.which("git")
    assert git_exe is not None
    clean_env = {k: v for k, v in os.environ.items() if not k.upper().startswith("GIT_")}
    clean_env["GIT_OPTIONAL_LOCKS"] = "0"
    clean_env["GIT_TERMINAL_PROMPT"] = "0"
    kwargs: dict[str, Any] = {"env": clean_env, "shell": False, "capture_output": True, "timeout": 30}
    if CREATE_NO_WINDOW:
        kwargs["creationflags"] = CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP
    res = subprocess.run(
        [git_exe, "-C", str(repo_dir), "-c", "core.autocrlf=true", "-c", "user.name=t", "-c", "user.email=t@t", *args],
        **kwargs,
    )
    if res.returncode != 0:
        raise RuntimeError(f"git {args} failed: {res.stderr.decode('utf-8', errors='replace')}")


class FakeWslGuest:
    """In-process interceptor for wsl_transport.new_wsl_start_info & invoke_wsl_client."""

    def __init__(self) -> None:
        self.wsl_calls = 0
        self.captured_argv: list[list[str]] = []
        self.captured_scripts: list[str] = []
        self.running_distros: list[str] = ["Ubuntu-24.04", "PC-MARC-Dev"]
        self.running_list_exit = 0
        self.wsl_exit_code = 0
        self.question_limits: list[float] = []
        self.hook: Any = None

    def new_start_info(
        self,
        arguments: Any,
        *,
        unicode_output: bool = False,
        wsl_exe: str | None = None,
    ) -> wt.WslStartInfo:
        return wt.WslStartInfo(executable="wsl.exe", arguments=tuple(str(a) for a in arguments), unicode_output=unicode_output)

    def invoke_client(
        self,
        start_info: wt.WslStartInfo,
        input_text: str = "",
        *,
        timeout_seconds: float = 60.0,
        capture_output: bool = False,
        **_kw: Any,
    ) -> wt.WslClientResult:
        words = list(start_info.arguments)
        self.wsl_calls += 1
        self.captured_argv.append(words)
        if "--running" in words or "wslpath" in words:
            self.question_limits.append(timeout_seconds)

        output = ""
        exit_code = self.wsl_exit_code
        self.wsl_exit_code = 0
        if "--list" in words:
            if self.running_list_exit != 0:
                exit_code = self.running_list_exit
            else:
                output = "\n".join(self.running_distros) + ("\n" if self.running_distros else "")
        elif "wslpath" in words:
            raw = words[-1]
            m = re.match(r"^([A-Za-z]):/(.*)$", raw)
            if m:
                output = f"/mnt/{m.group(1).lower()}/{m.group(2)}"
            elif raw.startswith("/"):
                output = raw
            else:
                raise AssertionError(f"Unexpected mock path: {raw}")
        elif "nproc" in words:
            output = "8"
        elif "-s" in words:
            self.captured_scripts.append(input_text)
            if self.hook is not None:
                hook_rc = self.hook(input_text)
                if hook_rc is not None:
                    exit_code = int(hook_rc)
                elif self.wsl_exit_code != 0:
                    exit_code = self.wsl_exit_code
                    self.wsl_exit_code = 0
        else:
            raise AssertionError(f"Unexpected WSL operation: {words}")

        return wt.WslClientResult(
            exit_code=exit_code,
            output=output,
            stderr="",
            timed_out=False,
            input_failed=False,
            output_drained=True,
            client_pid=0,
            client_exited=True,
        )


class TestHarnessSyntaxAndContext(unittest.TestCase):
    """Maps to tests/Harness.Tests.ps1 lines 14-35 and 985-987."""

    def setUp(self) -> None:
        self._saved_env = {k: os.environ.get(k) for k in ("BUILD_RELEASE_PROJECT_ROOT", "PC_HARNESS_LANE")}
        for key in self._saved_env:
            os.environ.pop(key, None)
        self.addCleanup(self._restore_env)

    def _restore_env(self) -> None:
        for key, value in self._saved_env.items():
            if value is not None:
                os.environ[key] = value
            else:
                os.environ.pop(key, None)

    def test_eng_python_scripts_compile_without_pyc(self) -> None:
        # Replaces PowerShell AST parse check on eng/*.ps1 with Python compile() check.
        py_files = sorted(ENG_DIR.glob("*.py")) + [RELEASE_DIR / "invoke_release_tests.py"]
        self.assertGreater(len(py_files), 0)
        for path in py_files:
            source = path.read_text(encoding="utf-8")
            compile(source, str(path), "exec")

    def test_context_storage_primary_worktree_and_bash_literal(self) -> None:
        self.assertEqual(hc.resolve_host_lane("Auto", env={"PC_HARNESS_LANE": "Wsl"}), "Wsl")
        context = hc.get_harness_context(REPO_ROOT)
        storage = hc.get_harness_storage(context)
        self.assertRegex(
            storage.build_volume,
            r"^pc-[0-9a-f]{10}-[0-9a-f]{10}-linux-amd64-musl-async-check$",
            "Build storage lost its owned checkout/ABI/mode/lane identity.",
        )
        common = hc.get_git_scalar(REPO_ROOT, ["rev-parse", "--path-format=absolute", "--git-common-dir"])
        primary = Path(common).parent
        primary_context = hc.get_harness_context(primary)
        self.assertEqual(storage.nuget_volume, hc.get_harness_storage(primary_context).nuget_volume)
        self.assertEqual(primary_context.compose_project, "premierecalendar-dev")
        if REPO_ROOT.resolve() != primary.resolve():
            self.assertNotEqual(context.compose_project, primary_context.compose_project)
            self.assertNotEqual(context.build_root, primary_context.build_root)
        self.assertEqual(hc.bash_literal("a'b"), "'a'\\''b'")

    def test_compose_dev_yaml_and_directory_build_props(self) -> None:
        # Maps to tests/Harness.Tests.ps1 lines 311-317 and 985-986.
        compose = (REPO_ROOT / "compose.dev.yaml").read_text(encoding="utf-8")
        self.assertRegex(compose, r"NUGET_SCRATCH: /root/\.nuget/packages/\.scratch")
        self.assertIn("DOTNET_CLI_HOME: /build/.sdk-cache/dotnet", compose)
        self.assertIn("NUGET_PLUGINS_CACHE_PATH: /build/.sdk-cache/nuget-plugins", compose)
        self.assertIn("PC_SDK_CACHE_OWNER: ${PREMIERECALENDAR_BUILD_VOLUME:", compose)
        self.assertIn("/src/eng/run-with-sdk-cache.sh", compose)
        self.assertIn('DOTNET_GENERATE_ASPNET_CERTIFICATE: "false"', compose)
        self.assertRegex(compose, r"NUGET_HTTP_CACHE_PATH: /root/\.nuget/packages/\.http-cache")
        self.assertRegex(compose, r"(?s)nuget-cache:\s+external: true\s+name: \$\{PREMIERECALENDAR_NUGET_VOLUME:")
        self.assertRegex(compose, r"(?s)watch-build:\s+external: true\s+name: \$\{PREMIERECALENDAR_BUILD_VOLUME:")

        props = ET.parse(REPO_ROOT / "Directory.Build.props").getroot()
        artifacts_path = props.findtext("./PropertyGroup/ArtifactsPath") or ""
        self.assertTrue(
            artifacts_path.endswith("artifacts/build/host"),
            f"Native build output escaped the checkout: {artifacts_path!r}",
        )


class TestHarnessPlans(unittest.TestCase):
    """Maps to tests/Harness.Tests.ps1 planSpecs matrix and rejections (lines 118-246)."""

    def setUp(self) -> None:
        self._saved_env = {k: os.environ.get(k) for k in ("BUILD_RELEASE_PROJECT_ROOT", "PC_HARNESS_LANE")}
        for key in self._saved_env:
            os.environ.pop(key, None)
        self.addCleanup(self._restore_env)

    def _restore_env(self) -> None:
        for key, value in self._saved_env.items():
            if value is not None:
                os.environ[key] = value
            else:
                os.environ.pop(key, None)

    def test_all_21_plan_specs_and_no_wsl_calls(self) -> None:
        wsl_calls: list[list[str]] = []

        def forbid_wsl(*args: Any, **kwargs: Any) -> Any:
            wsl_calls.append([str(a) for a in args])
            raise AssertionError("-Plan invoked WSL.")

        context = hc.get_harness_context(REPO_ROOT)
        primary_context = hc.get_harness_context(context.primary_root)
        mirror_name = hc.get_harness_storage(context).source_mirror
        wsl_env = {k: v for k, v in os.environ.items() if k != "BUILD_RELEASE_PROJECT_ROOT"}
        wsl_env["PC_HARNESS_LANE"] = "Wsl"

        with (
            mock.patch.object(wt, "invoke_wsl_client", forbid_wsl),
            mock.patch.object(wt, "new_wsl_start_info", forbid_wsl),
            mock.patch.dict(os.environ, {"PC_HARNESS_LANE": "Wsl"}, clear=False),
        ):
            def plan_twp(**kw: Any) -> dict[str, Any]:
                return twp.plan_test_run(twp.TestRunOptions(**kw), root=REPO_ROOT, env=wsl_env).plan_payload

            def plan_wd(**kw: Any) -> dict[str, Any]:
                return wd.plan_wsl_docker(wd.WslDockerOptions(**kw), root=REPO_ROOT, env=wsl_env).payload

            planned = {
                "plan": plan_twp(projects=("ComponentTests",), filters=(FILTER_EXPR,)),
                "check": plan_wd(action="check"),
                "alternate": plan_twp(projects=("UnitTests",), no_runtime_async=True),
                "default": plan_twp(),
                "suiteAlias": plan_twp(
                    projects=("Unit", "Integration"),
                    filters=("ViewSync", "Wikimedia"),
                    parallel="none",
                    max_threads="2",
                ),
                "query": plan_twp(
                    projects=("Unit",),
                    query_filters=("/*/*/PostgresResponseCacheTests/*",),
                    runner_arguments=("-longRunning", "30"),
                    fresh_build=True,
                    no_restore=True,
                ),
                "viaDocker": plan_wd(action="test", project="Unit", filter_value="ViewSync"),
                "bounded": plan_twp(projects=("All",), cpus="3", build_max_cpu_count="3", max_threads="3"),
                "sharedCacheA": plan_twp(projects=("Unit",), nuget_volume="fixture-linux-amd64-nuget"),
                "sharedCacheB": plan_twp(
                    projects=("Component",),
                    nuget_volume="fixture-linux-amd64-nuget",
                    no_runtime_async=True,
                ),
                "portable": plan_wd(
                    action="test",
                    project="All",
                    wsl_distribution="PC-MARC-Dev",
                    dev_image="prepared-browser:local",
                    cache_flavor="glibc",
                    no_runtime_async=True,
                    cpus="3",
                    build_max_cpu_count="3",
                    max_threads="3",
                    timeout_seconds=2400,
                ),
                "watch": plan_wd(action="up"),
                "watchSync": plan_wd(action="sync"),
                "watchWindows": plan_wd(action="up", source_mount="Windows"),
                "dockerBuild": plan_wd(action="build"),
                "checkPortable": plan_wd(
                    action="check",
                    wsl_distribution="PC-MARC-Dev",
                    build_volume="fixture-build",
                    nuget_volume="fixture-packages",
                    cpus="3",
                    build_max_cpu_count="3",
                ),
                "windowsMount": plan_twp(projects=("Unit",), source_mount="Windows"),
                "checkWindows": plan_wd(action="check", source_mount="Windows"),
                "noCache": plan_twp(projects=("Unit",), no_cache=True),
                "noBuildPlan": plan_twp(projects=("Unit",), no_build=True),
                "viaDockerWindows": plan_wd(
                    action="test",
                    project="Unit",
                    source_mount="Windows",
                    no_cache=True,
                ),
            }

            # Local WSL distribution defaults per COMPUTERNAME.
            for host_name, expected_distro in (("PC-MARC", "PC-MARC-Dev"), ("WINDOWS11-VM", "Ubuntu-24.04")):
                with mock.patch.dict(os.environ, {"COMPUTERNAME": host_name, "PC_HARNESS_LANE": "Wsl"}):
                    watch_plan = wd.plan_wsl_docker(wd.WslDockerOptions(action="sync"), root=REPO_ROOT, env=os.environ)
                    test_plan = twp.plan_test_run(
                        twp.TestRunOptions(projects=("Unit",), lane="Wsl"),
                        root=REPO_ROOT,
                        env=os.environ,
                    )
                    self.assertEqual(watch_plan.wsl_distribution, expected_distro)
                    self.assertEqual(test_plan.wsl_distribution, expected_distro)

            explicit = plan_twp(
                projects=("Unit",),
                cpus="3",
                max_threads="4",
                build_max_cpu_count="5",
                timeout_seconds=90,
            )
            all_plan = plan_twp(projects=("All",))
            browser_plan = plan_twp(projects=("Browser",))

            # Reject custom image without explicit ABI and reject VSTest filter expressions.
            with self.assertRaises(ValueError):
                twp.plan_test_run(
                    twp.TestRunOptions(projects=("Browser",), dev_image="prepared-browser:local"),
                    root=REPO_ROOT,
                    env=wsl_env,
                )
            with self.assertRaises(ValueError):
                twp.plan_test_run(
                    twp.TestRunOptions(filters=("FullyQualifiedName~A&Name~B",)),
                    root=REPO_ROOT,
                    env=wsl_env,
                )

            # Release plan check inside OS temp sandbox (never writes evidence).
            temp_base = Path(tempfile.gettempdir())
            sandbox = Path(tempfile.mkdtemp(prefix="pc-rel-plan-"))
            try:
                (sandbox / "release-config.json").write_text(
                    json.dumps(
                        {
                            "schema": 1,
                            "bundleName": "fixture",
                            "version": "0.0.0",
                            "imageTag": "fixture",
                            "resourcePrefix": "fixture",
                        }
                    ),
                    encoding="utf-8",
                    newline="\n",
                )
                release_plan = irt.plan_release_tests(
                    irt.ReleaseTestsOptions(
                        bundle=sandbox,
                        expected_revision="a" * 40,
                        wsl_distribution="PC-MARC-Dev",
                    ),
                    repo_root=REPO_ROOT,
                )
                self.assertEqual(len(list(sandbox.iterdir())), 1)
                release_plan_text = "\n".join(release_plan.steps)
                self.assertIn(planned["plan"]["BuildStorage"], release_plan_text)
                self.assertIn(planned["plan"]["PackageStorage"], release_plan_text)
                self.assertIn("WslDistribution=PC-MARC-Dev", release_plan_text)
            finally:
                _cleanup_temp_dir(sandbox, temp_base)

        self.assertEqual(len(wsl_calls), 0, "-Plan invoked WSL.")
        self.assertEqual(len(planned), 21)

        plan = planned["plan"]
        check = planned["check"]
        alternate = planned["alternate"]
        default = planned["default"]
        suite_alias = planned["suiteAlias"]
        query = planned["query"]
        via_docker = planned["viaDocker"]
        bounded = planned["bounded"]
        shared_a = planned["sharedCacheA"]
        shared_b = planned["sharedCacheB"]
        portable = planned["portable"]
        watch = planned["watch"]
        check_portable = planned["checkPortable"]

        self.assertRegex(mirror_name, r"^\.cache/premierecalendar/mirror/[0-9a-f]{10}$")
        self.assertTrue(mirror_name.endswith(context.worktree_namespace))
        self.assertEqual(plan["SourceMount"], "Mirror")
        self.assertEqual(plan["SourceStorage"], f"wsl:~/{mirror_name}")
        self.assertEqual(check["SourceStorage"], plan["SourceStorage"])
        self.assertEqual(default["SourceStorage"], plan["SourceStorage"])
        self.assertEqual(planned["windowsMount"]["SourceStorage"], "windows")
        self.assertEqual(planned["windowsMount"]["SourceMount"], "Windows")
        self.assertEqual(planned["checkWindows"]["SourceStorage"], "windows")
        self.assertEqual(planned["viaDockerWindows"]["SourceStorage"], "windows")
        # Python CLI uses --no-cache / --no-build rather than PowerShell -NoCache / -NoBuild.
        self.assertEqual(planned["viaDockerWindows"]["ResultCache"], "off (--no-cache)")
        self.assertIn('-v "$pc_src":/src', check["Command"])
        self.assertIn("-v __ROOT__:/src", planned["checkWindows"]["Command"])
        self.assertEqual(watch["SourceStorage"], f"wsl:~/{mirror_name}-watch")
        self.assertEqual(planned["watchSync"]["SourceStorage"], watch["SourceStorage"])
        self.assertEqual(planned["dockerBuild"]["SourceStorage"], watch["SourceStorage"])
        self.assertEqual(planned["watchWindows"]["SourceStorage"], "windows")
        self.assertEqual(plan["ResultCache"], "on")
        self.assertEqual(planned["noCache"]["ResultCache"], "off (--no-cache)")
        self.assertEqual(planned["noBuildPlan"]["ResultCache"], "off (--no-build)")
        self.assertEqual(plan["Projects"], ["ComponentTests"])
        self.assertIn(RUNNER_FILTER, plan["RunnerArguments"])
        self.assertTrue(plan["Build"])
        self.assertNotIn("--no-restore", plan["BuildArguments"])
        results_prefix = str((REPO_ROOT / "artifacts" / "test-results").resolve()) + os.sep
        self.assertTrue(plan["Results"].startswith(results_prefix))
        self.assertFalse(Path(plan["Results"]).exists(), "Plan created its result directory.")
        self.assertEqual(",".join(default["Projects"]), "UnitTests,ComponentTests,IntegrationTests")
        self.assertEqual(",".join(suite_alias["Projects"]), "UnitTests,IntegrationTests")
        self.assertEqual(
            " ".join(suite_alias["RunnerArguments"]),
            "-method *ViewSync* -method *Wikimedia* -parallelMode none -maxThreads 2",
        )
        self.assertEqual(
            " ".join(query["RunnerArguments"]),
            "-filter /*/*/PostgresResponseCacheTests/* -maxThreads auto -longRunning 30",
        )
        self.assertIn("--no-restore", query["BuildArguments"])
        self.assertTrue(query["BuildStorage"].startswith("container-local"))
        self.assertEqual(via_docker["Projects"], ["UnitTests"])
        self.assertIn("*ViewSync*", via_docker["RunnerArguments"])
        self.assertEqual(len(bounded["Projects"]), 4)
        self.assertEqual(bounded["Cpus"], "3")
        self.assertIn("-maxcpucount:3", bounded["BuildArguments"])
        self.assertIn("3", bounded["RunnerArguments"])
        self.assertEqual(shared_a["PackageStorage"], shared_b["PackageStorage"])
        self.assertEqual(shared_a["NugetScratch"], shared_b["NugetScratch"])
        self.assertEqual(shared_a["NugetScratch"], plan["NugetScratch"])
        self.assertEqual(shared_a["NugetHttpCache"], shared_b["NugetHttpCache"])
        self.assertEqual(shared_a["NugetHttpCache"], "/root/.nuget/packages/.http-cache")
        self.assertEqual(check["NugetHttpCache"], plan["NugetHttpCache"])
        self.assertIn(f"NUGET_SCRATCH={plan['NugetScratch']}", check["Command"])
        self.assertEqual(plan["BuildStorage"], check["BuildStorage"])
        self.assertRegex(plan["BuildStorage"], r"-linux-amd64-musl-async-check$")
        self.assertEqual(default["Cpus"], "auto")
        self.assertIn("-maxcpucount:auto", default["BuildArguments"])
        self.assertIn("auto", default["RunnerArguments"])
        self.assertEqual(len(portable["Projects"]), 4)
        self.assertEqual(portable["WslDistribution"], "PC-MARC-Dev")
        self.assertEqual(portable["CacheFlavor"], "glibc")
        self.assertEqual(portable["Cpus"], "3")
        self.assertIn("-maxcpucount:3", portable["BuildArguments"])
        self.assertIn("3", portable["RunnerArguments"])
        self.assertNotEqual(portable["BuildStorage"], plan["BuildStorage"])
        self.assertEqual(portable["PackageStorage"], plan["PackageStorage"])
        self.assertRegex(portable["BuildStorage"], r"-glibc-sync-check$")
        self.assertIn("-p:UseRuntimeAsync=false", portable["BuildArguments"])
        self.assertEqual(default["TimeoutSeconds"], 3300)
        self.assertEqual(plan["TimeoutSeconds"], 1500)
        self.assertEqual(check["TimeoutSeconds"], 1800)
        self.assertEqual(portable["TimeoutSeconds"], 2400)
        self.assertNotEqual(watch["BuildStorage"], plan["BuildStorage"])
        self.assertRegex(watch["BuildStorage"], r"-watch$")
        self.assertEqual(watch["PackageStorage"], plan["PackageStorage"])
        self.assertEqual(check_portable["BuildStorage"], "fixture-build")
        self.assertEqual(check_portable["PackageStorage"], "fixture-packages")
        self.assertIn("--cpus=3", check_portable["Command"])
        self.assertIn("-maxcpucount:3", check_portable["Command"])
        self.assertIn("--cpus=$pc_budget", check["Command"])
        self.assertIn("-maxcpucount:$pc_budget", check["Command"])
        self.assertEqual(check["Cpus"], "auto")
        self.assertEqual(hc.get_harness_storage(context).build_volume, plan["BuildStorage"])
        self.assertEqual(hc.get_harness_storage(primary_context).nuget_volume, plan["PackageStorage"])
        if REPO_ROOT.resolve() != context.primary_root.resolve():
            self.assertNotEqual(hc.get_harness_storage(primary_context).build_volume, plan["BuildStorage"])
        self.assertNotEqual(alternate["BuildStorage"], plan["BuildStorage"])
        self.assertIn("dotnet build PremiereCalendar/PremiereCalendar.csproj", check["Command"])
        # SDK cache view assertions.
        self.assertEqual(alternate["SdkCacheStorage"]["BuildStorage"], alternate["BuildStorage"])
        self.assertEqual(alternate["SdkCacheStorage"]["Subdirectory"], ".sdk-cache")
        self.assertEqual(plan["SdkCacheStorage"]["BuildStorage"], plan["BuildStorage"])
        self.assertEqual(query["SdkCacheStorage"]["BuildStorage"], "container-local (discarded)")
        self.assertEqual(portable["SdkCacheStorage"]["BuildStorage"], portable["BuildStorage"])
        self.assertEqual(watch["SdkCacheStorage"]["BuildStorage"], watch["BuildStorage"])
        self.assertNotEqual(watch["SdkCacheStorage"]["BuildStorage"], check["BuildStorage"])
        # Explicit overrides and scaled defaults.
        self.assertEqual(explicit["Cpus"], "3")
        self.assertIn("-maxcpucount:5", explicit["BuildArguments"])
        self.assertIn("4", explicit["RunnerArguments"])
        self.assertEqual(explicit["TimeoutSeconds"], 90)
        self.assertEqual(all_plan["TimeoutSeconds"], 5100)
        self.assertEqual(browser_plan["TimeoutSeconds"], 2400)


class TestHarnessReleaseWrapper(unittest.TestCase):
    """Maps to tests/Harness.Tests.ps1 Invoke-ReleaseTests forwarding check (lines 413-448)."""

    def setUp(self) -> None:
        self.temp_base = Path(tempfile.gettempdir())
        self.sandbox = Path(tempfile.mkdtemp(prefix="pc-rel-wrap-"))

    def tearDown(self) -> None:
        _cleanup_temp_dir(self.sandbox, self.temp_base)

    def test_release_wrapper_forwards_flags_and_parses_results(self) -> None:
        bundle = self.sandbox / "bundle"
        bundle.mkdir()
        (bundle / "release-config.json").write_text(
            json.dumps(
                {
                    "schema": 1,
                    "bundleName": "fixture",
                    "version": "0.0.0",
                    "imageTag": "fixture",
                    "resourcePrefix": "fixture",
                }
            ),
            encoding="utf-8",
            newline="\n",
        )
        results_dir = self.sandbox / "fixture-results"
        results_dir.mkdir()
        for title in ("Unit", "Component", "Integration"):
            (results_dir / f"{title}.ctrf.json").write_text(
                json.dumps(
                    {
                        "results": {
                            "summary": {"tests": 2, "passed": 2, "failed": 0, "skipped": 0, "pending": 0, "other": 0}
                        }
                    }
                ),
                encoding="utf-8",
                newline="\n",
            )
        plan = irt.plan_release_tests(
            irt.ReleaseTestsOptions(
                bundle=bundle,
                expected_revision="a" * 40,
                wsl_distribution="PC-MARC-Dev",
                cpus="3",
                max_threads="3",
                build_max_cpu_count="3",
                timeout_seconds=2400,
                build_volume="fixture-build",
                nuget_volume="fixture-packages",
            ),
            repo_root=REPO_ROOT,
        )
        captured_cmd: list[str] = []

        def fake_runner(cmd: Any, log_path: Path) -> tuple[int, str | None]:
            captured_cmd.extend(cmd)
            log_path.write_text(
                f"PC_TEST_BUDGET engineCpus=8 runnerCpus=3 maxThreads=3 buildMaxCpuCount=3 postgresCpus=2\n"
                f"Total wall time: 0 s. Results: {results_dir}\n",
                encoding="utf-8",
                newline="\n",
            )
            return 0, str(results_dir)

        def fake_freeze(_sess: Any, argv: Any) -> None:
            if "--output" in argv:
                out_path = Path(argv[argv.index("--output") + 1])
                out_path.write_text("{}", encoding="utf-8", newline="\n")

        fake_sess = rc.ReleaseSession(repo_root=REPO_ROOT, allow_mutation=False)
        with (
            mock.patch.object(rc, "start_release_session", return_value=fake_sess),
            mock.patch.object(rc, "assert_clean_source_at_revision"),
            mock.patch.object(rc, "invoke_release_python", fake_freeze),
        ):
            outcome = irt.apply_release_tests(plan, test_runner=fake_runner)

        self.assertEqual(outcome["receipt"]["exitCode"], 0)
        joined = "|".join(captured_cmd)
        self.assertIn("--wsl-distribution|PC-MARC-Dev", joined)
        self.assertIn("--build-volume|fixture-build", joined)
        self.assertIn("--nuget-volume|fixture-packages", joined)
        self.assertIn("--cpus|3", joined)
        self.assertIn("--max-threads|3", joined)
        self.assertIn("--build-max-cpu-count|3", joined)
        self.assertNotIn("--project", captured_cmd)
        self.assertIn("--timeout-seconds|2400", joined)
        self.assertIn("--no-cache", captured_cmd)
        self.assertIn("--lane|Wsl", joined)


class TestHarnessTransportAndGeneratedBash(unittest.TestCase):
    """Maps to tests/Harness.Tests.ps1 lines 247-690 (intercepted WSL, bash, cache, secrets)."""

    def setUp(self) -> None:
        self._saved_env = {k: os.environ.get(k) for k in ("BUILD_RELEASE_PROJECT_ROOT", "PC_HARNESS_LANE")}
        for key in self._saved_env:
            os.environ.pop(key, None)
        self.addCleanup(self._restore_env)
        self.temp_base = Path(tempfile.gettempdir())
        self.sandbox = Path(tempfile.mkdtemp(prefix="pc-harness-"))
        self.repo = self.sandbox / "repo"
        _init_git_repo(self.repo, copy_compose=True)
        self.wsl_root = _to_mock_wsl_path(self.repo)
        self.guest = FakeWslGuest()
        self.bash = _resolve_bash()
        self.env = {k: v for k, v in os.environ.items() if k != "BUILD_RELEASE_PROJECT_ROOT"}
        self.env["PC_HARNESS_LANE"] = "Wsl"

    def _restore_env(self) -> None:
        for key, value in self._saved_env.items():
            if value is not None:
                os.environ[key] = value
            else:
                os.environ.pop(key, None)

    def tearDown(self) -> None:
        _cleanup_temp_dir(self.sandbox, self.temp_base)

    def _run_with_guest(self) -> tuple[Any, Any]:
        return (
            mock.patch.object(wt, "new_wsl_start_info", self.guest.new_start_info),
            mock.patch.object(wt, "invoke_wsl_client", self.guest.invoke_client),
        )

    def test_generated_scripts_transport_guards_and_bash_checks(self) -> None:
        p1, p2 = self._run_with_guest()
        with p1, p2, mock.patch.dict(os.environ, {"PC_HARNESS_LANE": "Wsl"}, clear=False):
            check_plan = wd.plan_wsl_docker(wd.WslDockerOptions(action="check"), root=self.repo, env=self.env)
            self.assertEqual(wd.apply_wsl_docker(check_plan), 0)

            test_plan = twp.plan_test_run(
                twp.TestRunOptions(
                    projects=("ComponentTests",),
                    filters=(FILTER_EXPR,),
                    wsl_distribution="PC-MARC-Dev",
                    max_threads="2",
                ),
                root=self.repo,
                env=self.env,
            )
            self.assertEqual(twp.apply_test_run(test_plan), 0)

            self.assertEqual(len(self.guest.captured_scripts), 2)
            check_script = self.guest.captured_scripts[0]
            test_script = self.guest.captured_scripts[1]
            self.assertEqual(len(self.guest.captured_argv), 8)
            default_distro = "PC-MARC-Dev" if os.environ.get("COMPUTERNAME") == "PC-MARC" else "Ubuntu-24.04"
            self.assertEqual(
                "|".join(self.guest.captured_argv[1][:5]),
                f"-d|{default_distro}|--|wslpath|-a",
            )
            self.assertEqual(
                "|".join(self.guest.captured_argv[3][:5]),
                f"-d|{default_distro}|--exec|timeout|--signal=TERM",
            )
            self.assertEqual("|".join(self.guest.captured_argv[3][-2:]), "bash|-s")
            self.assertEqual("|".join(self.guest.captured_argv[5][:5]), "-d|PC-MARC-Dev|--|wslpath|-a")
            self.assertEqual("|".join(self.guest.captured_argv[7][:5]), "-d|PC-MARC-Dev|--exec|timeout|--signal=TERM")
            self.assertEqual(self.guest.captured_argv[3][5], "--kill-after=15s")
            self.assertEqual(self.guest.captured_argv[7][5], "--kill-after=300s")

            alt_plan = twp.plan_test_run(
                twp.TestRunOptions(projects=("Unit",), no_runtime_async=True, no_build=True),
                root=self.repo,
                env=self.env,
            )
            self.assertEqual(twp.apply_test_run(alt_plan), 0)
            alt_script = self.guest.captured_scripts[2]

            test_win_plan = twp.plan_test_run(
                twp.TestRunOptions(
                    projects=("ComponentTests",),
                    filters=(FILTER_EXPR,),
                    wsl_distribution="PC-MARC-Dev",
                    source_mount="Windows",
                ),
                root=self.repo,
                env=self.env,
            )
            self.assertEqual(twp.apply_test_run(test_win_plan), 0)
            test_script_windows = self.guest.captured_scripts[-1]

            check_win_plan = wd.plan_wsl_docker(
                wd.WslDockerOptions(action="check", source_mount="Windows"),
                root=self.repo,
                env=self.env,
            )
            self.assertEqual(wd.apply_wsl_docker(check_win_plan), 0)
            check_script_windows = self.guest.captured_scripts[-1]

            # Multi-suite inner script check.
            multi_plan = twp.plan_test_run(
                twp.TestRunOptions(projects=("Unit", "Component", "Integration"), wsl_distribution="PC-MARC-Dev"),
                root=self.repo,
                env=self.env,
            )
            self.assertEqual(twp.apply_test_run(multi_plan), 0)
            multi_script = self.guest.captured_scripts[-1]

        # Mirror / mount / lock / SDK cache assertions.
        self.assertIn(":/src/.local-data", test_script)
        self.assertRegex(test_script, r"test-results/[0-9-]+/local-data")
        self.assertIn('-v "$pc_src":/src', test_script)
        self.assertIn(f"-v '{self.wsl_root}/artifacts':/src/artifacts", test_script)
        self.assertIn("PC_SOURCE_MIRROR", test_script)
        self.assertIn("tar -x -m --no-same-owner", test_script)
        self.assertNotIn(f"-v '{self.wsl_root}':/src", test_script)
        self.assertIn('-v "$pc_src":/src', check_script)
        self.assertIn("PC_SOURCE_MIRROR", check_script)
        self.assertIn("git hash-object --no-filters --stdin-paths", check_script)
        self.assertLess(check_script.index("flock -n 9"), check_script.index("pc_mirror_sync()"))
        self.assertLess(test_script.index("flock -n 9"), test_script.index("pc_mirror_sync()"))
        self.assertLess(test_script.index("pc_mirror_sync()"), test_script.index("docker network create"))
        self.assertRegex(test_script, r"exit 5[12]")
        self.assertIn(f"pc_src='{self.wsl_root}'", test_script_windows)
        self.assertIn('-v "$pc_src":/src', test_script_windows)
        self.assertNotIn("PC_SOURCE_MIRROR", test_script_windows)
        self.assertNotIn(":/src/artifacts", test_script_windows)
        self.assertIn(f"-v '{self.wsl_root}':/src", check_script_windows)
        self.assertNotIn("PC_SOURCE_MIRROR", check_script_windows)
        self.assertRegex(check_script_windows, r"flock -n 9")
        self.assertIn("flock -w 500 9", test_script)

        for lane_script in (check_script, test_script, alt_script):
            self.assertIn("DOTNET_CLI_HOME=/build/.sdk-cache/dotnet", lane_script)
            self.assertIn("NUGET_PLUGINS_CACHE_PATH=/build/.sdk-cache/nuget-plugins", lane_script)
            self.assertIn("DOTNET_GENERATE_ASPNET_CERTIFICATE=false", lane_script)
            self.assertIn("NUGET_SCRATCH=/root/.nuget/packages/.scratch", lane_script)
            self.assertIn("NUGET_HTTP_CACHE_PATH=/root/.nuget/packages/.http-cache", lane_script)
            self.assertIn("sh /src/eng/run-with-sdk-cache.sh", lane_script)
            self.assertIn("PC_SDK_CACHE_OWNER=", lane_script)
            self.assertNotRegex(lane_script, r"docker (volume rm|volume prune|system prune)")

        self.assertIn(f"'{alt_plan.storage.build_volume}':/build", alt_script)
        for captured in (check_script, test_script):
            self.assertTrue(
                captured.startswith("unset DOCKER_CONTEXT; export DOCKER_HOST=unix:///var/run/docker.sock"),
                "Docker calls can inherit a remote context.",
            )
            self.assertRegex(captured, r"flock -n 9")
            self.assertIn("--pull=never", captured)

        self.assertNotIn("/tmp/pcpg-env", test_script)
        pw_match = re.search(r"export POSTGRES_PASSWORD='([0-9a-f]{32})'", test_script)
        self.assertIsNotNone(pw_match, "Disposable test password is not confined to the input script.")
        assert pw_match is not None
        test_password = pw_match.group(1)
        all_argv_text = "\n".join(" ".join(a) for a in self.guest.captured_argv)
        self.assertNotIn(test_password, all_argv_text, "Test password escaped into native command arguments.")

        inner_match = re.search(r"PC_INNER_SCRIPT='([^']+)'", test_script)
        self.assertIsNotNone(inner_match, "Encoded inner test script is missing.")
        assert inner_match is not None
        inner = base64.b64decode(inner_match.group(1)).decode("utf-8")
        self.assertIn(hc.bash_literal(RUNNER_FILTER), inner)
        self.assertIn('exe="/build/bin/$name/release/$name"', inner)
        self.assertIn("for suite in Component; do", inner)
        self.assertIn("-result-ctrf", inner)
        self.assertIn("NO TESTS RAN", inner)

        self.assertIn(f"'{test_plan.storage.build_volume}':/build", test_script)
        self.assertIn(f"'{test_plan.storage.nuget_volume}':/root/.nuget/packages", test_script)
        self.assertNotRegex(test_script, r"/artifacts/(build|packages)/linux")
        self.assertIn('"$dev_image" sh /src/eng/run-with-sdk-cache.sh sh -c', test_script)
        self.assertIn('"$postgres_image" -c', test_script)
        self.assertIn('"$dev_image" sh /src/eng/run-with-sdk-cache.sh dotnet build', check_script)

        # Multi-suite inner script & auto budget assertions.
        multi_match = re.search(r"PC_INNER_SCRIPT='([^']+)'", multi_script)
        self.assertIsNotNone(multi_match)
        assert multi_match is not None
        multi_inner = base64.b64decode(multi_match.group(1)).decode("utf-8")
        self.assertIn("for suite in Unit Component Integration; do", multi_inner)
        self.assertIn("--cpus=$pc_budget", multi_script)
        self.assertIn("-e PC_BUDGET=$pc_budget", multi_script)
        self.assertIn('"-maxcpucount:$PC_BUDGET"', multi_inner)
        self.assertIn('\'-maxThreads\' "$PC_BUDGET"', multi_inner)
        self.assertIn("PC_TEST_BUDGET engineCpus", multi_script)
        self.assertIn("--cpus=$pc_pg_cpus", multi_script)
        self.assertIn("pc_pg_cpus=$(( $pc_budget / 2 ))", multi_script)
        self.assertIn("Command Timeout=120", multi_script)
        self.assertIn("deadline=$((SECONDS + 180))", multi_script)
        self.assertIn("sleep 0.2", multi_script)
        self.assertNotRegex(multi_script, r"sleep 2\b")
        self.assertLess(multi_script.index("docker create"), multi_script.index("psql -h 127.0.0.1"))
        self.assertIn("touch /tmp/pc-postgres-ready", multi_script)

        if self.bash is None:
            if os.name == "nt":
                self.fail("Git Bash is required on Windows for syntax/lifecycle/preflight/timeout checks.")
            self.skipTest("bash is absent.")

        self._check_budget_and_inner_bash(multi_script, multi_inner)
        self._check_bash_matrix(check_script, test_script, test_script_windows, inner)

    def _check_budget_and_inner_bash(self, multi_script: str, multi_inner: str) -> None:
        assert self.bash is not None
        budget_lines = "\n".join(ln for ln in multi_script.splitlines() if re.match(r"^pc_(ncpu|budget)=", ln))
        for engine_cpus, expected in ((12, 6), (4, 2), (2, 2), (1, 2), (256, 64)):
            rc, out, err = _run_bash(
                self.bash,
                ["-s"],
                f"nproc() {{ echo {engine_cpus}; }}\n{budget_lines}\necho $pc_budget\n",
            )
            self.assertEqual(rc, 0, err)
            self.assertEqual(int(out.strip()), expected, f"Auto budget for {engine_cpus} CPUs was {out!r}.")

        for fail_mode, label in (("", "combined"), ("combined", "per-project")):
            sb = Path(tempfile.mkdtemp(dir=self.sandbox, prefix="inner-"))
            linux_sb = _to_msys_path(sb)
            sim = (
                multi_inner.replace("/tmp/", f"{linux_sb}/")
                .replace("/src/", f"{linux_sb}/src/")
                .replace("/build/bin/", f"{linux_sb}/bin/")
            )
            double = f"""mkdir -p '{linux_sb}/src' '{linux_sb}/bin'
for n in Unit Component Integration; do
  d='{linux_sb}/bin/PremiereCalendar.'$n'Tests/release'; mkdir -p "$d"
  printf '#!/bin/sh\\necho "Total: 1"\\n' > "$d/PremiereCalendar.$n"Tests; chmod +x "$d/PremiereCalendar.$n"Tests
done
touch '{linux_sb}/pc-postgres-ready'
dotnet() {{
  echo "$*" >> '{linux_sb}/builds.txt'
  case "$2" in *.slnf) cat "$2" >> '{linux_sb}/builds.txt'; [ '{fail_mode}' != combined ] || return 1 ;; esac
}}
"""
            rc, out, err = _run_bash(self.bash, ["-s"], double + "\n" + sim)
            self.assertEqual(rc, 0, f"Inner script failed ({label}): {out}\n{err}")
            builds = (sb / "builds.txt").read_text(encoding="utf-8").splitlines()
            invocations = [ln for ln in builds if ln.startswith("build ")]
            joined_builds = "".join(builds)
            if label == "combined":
                self.assertEqual(len(invocations), 1)
                self.assertIn(".slnf ", invocations[0])
                listed = ",".join(re.findall(r"tests/PremiereCalendar\.(\w+)Tests/", joined_builds))
                self.assertEqual(listed, "Unit,Component,Integration")
                self.assertIn('"PremiereCalendar/PremiereCalendar.csproj"', joined_builds)
            else:
                self.assertEqual(len(invocations), 4)
                self.assertEqual(sum(1 for ln in invocations if ".csproj " in ln), 3)
            self.assertIn("IntegrationTests: exit 0", out)

    def _check_bash_matrix(
        self,
        check_script: str,
        test_script: str,
        test_script_windows: str,
        inner: str,
    ) -> None:
        assert self.bash is not None
        jobs: list[dict[str, Any]] = []

        def add_job(
            kind: str,
            script: str,
            args: list[str],
            case: dict[str, Any] | None = None,
            sb: Path | None = None,
        ) -> None:
            jobs.append({"index": len(jobs), "kind": kind, "script": script, "args": args, "case": case, "sb": sb})

        for shell_script in (check_script, test_script, inner):
            add_job("syntax", shell_script, ["-n"])

        # Lifecycle cases (8 total).
        lifecycle_cases = [
            {"test_exit": 0, "cleanup": "ok", "expected": 0, "unready": False},
            {"test_exit": 7, "cleanup": "ok", "expected": 7, "unready": False},
            {"test_exit": 7, "cleanup": "fail", "expected": 7, "unready": False},
            {"test_exit": 0, "cleanup": "fail", "expected": 75, "unready": False},
            {"test_exit": 0, "cleanup": "foreign", "expected": 75, "unready": False},
            {"test_exit": 0, "cleanup": "timeout", "expected": 75, "unready": False},
            {"test_exit": 0, "cleanup": "creation", "expected": 9, "unready": False},
            {"test_exit": 0, "cleanup": "ok", "expected": 24, "unready": True},
        ]
        label_match = re.search(r"premierecalendar\.test=([0-9a-f]{10})", test_script_windows)
        self.assertIsNotNone(label_match, "Test run label missing.")
        assert label_match is not None
        label = label_match.group(1)
        runner_id = "a" * 64
        server_id = "b" * 64
        network_id = "c" * 64

        for case in lifecycle_cases:
            sb = Path(tempfile.mkdtemp(dir=self.sandbox, prefix="lifecycle-"))
            linux_sb = _to_msys_path(sb)
            sim = test_script_windows.replace(self.wsl_root, linux_sb)
            if case["unready"]:
                sim = sim.replace("SECONDS + 180", "SECONDS + 1")
            unready_flag = "True" if case["unready"] else "False"
            double = f"""flock() {{ return 0; }}
timeout() {{
  [ "$1" = --kill-after=1s ] && [ "$2" = 45s ] || return 99
  shift 2
  if [ '{case["cleanup"]}' = timeout ] && [ "$3" = inspect ]; then return 124; fi
  "$@"
}}
docker() {{
  printf '%s %s\\n' "$1" "${{2-}}" >> '{linux_sb}/docker-calls.txt'
  if [ "$1" = info ]; then echo linux/amd64; return 0; fi
  if [ "$1" = image ]; then echo 'linux/amd64 sha256:{"a" * 64}'; return 0; fi
  if [ "$1" = network ] && [ "$2" = create ]; then echo '{network_id}'; return 0; fi
  if [ "$1" = run ]; then if [ '{case["cleanup"]}' = creation ]; then return 9; fi; echo '{server_id}'; return 0; fi
  if [ "$1" = create ]; then echo '{runner_id}'; return 0; fi
  if [ "$1" = exec ] && [ '{unready_flag}' = True ]; then return 1; fi
  if [ "$1" = start ]; then [ '{unready_flag}' != True ] || sleep 3; return {case["test_exit"]}; fi
  if [ "${{2-}}" = inspect ]; then
    if [ '{case["cleanup"]}' = foreign ]; then echo "${{!#}}|foreign-run"; else echo "${{!#}}|{label}"; fi
    return 0
  fi
  if [ "${{2-}}" = rm ] && [ '{case["cleanup"]}' = fail ]; then return 1; fi
  return 0
}}
"""
            add_job("lifecycle", double + "\n" + sim, ["-s"], case, sb)

        # Real GNU coreutils timeout cases (3 total).
        cleanup_start = test_script_windows.index("cleanup() {")
        cleanup_end = test_script_windows.index("runner_id=''")
        cleanup_funcs = test_script_windows[cleanup_start:cleanup_end]
        rc_gnu, _, _ = _run_bash(self.bash, ["-c", "timeout --version 2>/dev/null | grep -q 'GNU coreutils'"], "")
        if rc_gnu != 0:
            if os.name == "nt":
                self.fail("GNU coreutils timeout is absent on Windows.")
        else:
            timeout_cases = [
                {"profile": "current", "mode": "slow", "expected": 0, "removals": 3},
                {"profile": "old-1s", "mode": "slow", "expected": 75, "removals": 0},
                {"profile": "current", "mode": "foreign", "expected": 75, "removals": 0},
            ]
            fake_docker = """#!/bin/sh
printf '%s %s\\n' "$1" "$2" >> "$PC_FAKE_LOG"
if [ "$2" = inspect ]; then
  sleep 1.5
  for id do :; done
  label="$PC_FAKE_LABEL"
  [ "$PC_FAKE_MODE" != foreign ] || label=foreign-run
  printf '%s|%s\\n' "$id" "$label"
  exit 0
fi
[ "$2" = rm ] && exit 0
exit 99
"""
            for case in timeout_cases:
                sb = Path(tempfile.mkdtemp(dir=self.sandbox, prefix="real-timeout-"))
                bin_dir = sb / "bin"
                bin_dir.mkdir()
                (bin_dir / "docker").write_text(fake_docker, encoding="utf-8", newline="\n")
                linux_sb = _to_msys_path(sb)
                funcs = (
                    cleanup_funcs.replace("--kill-after=1s 45s docker", "--kill-after=1s 1s docker")
                    if case["profile"] == "old-1s"
                    else cleanup_funcs
                )
                script = f"""set -eu
export PATH='{linux_sb}/bin:/usr/bin:/bin'
timeout --version | grep 'GNU coreutils' >/dev/null
chmod +x '{linux_sb}/bin/docker'
export PC_FAKE_LOG='{linux_sb}/calls.txt' PC_FAKE_LABEL='{label}' PC_FAKE_MODE='{case["mode"]}'
{funcs}
runner_id='{runner_id}'; server_id='{server_id}'; network_id='{network_id}'
runner_attempted=1; server_attempted=1; network_attempted=1
trap cleanup EXIT
exit 0
"""
                add_job("timeout", script, ["-s"], case, sb)

        # Preflight rejection matrix (2 scripts x 7 rejections = 14 cases).
        valid_image = "linux/amd64 sha256:" + ("a" * 64)
        rejections = [
            {"engine": "windows/amd64", "image": valid_image, "info_exit": 0, "image_exit": 0, "code": 26},
            {"engine": "linux/aarch64", "image": valid_image, "info_exit": 0, "image_exit": 0, "code": 26},
            {"engine": "", "image": valid_image, "info_exit": 1, "image_exit": 0, "code": 25},
            {
                "engine": "linux/amd64",
                "image": "windows/amd64 sha256:" + ("a" * 64),
                "info_exit": 0,
                "image_exit": 0,
                "code": 27,
            },
            {
                "engine": "linux/amd64",
                "image": "linux/arm64 sha256:" + ("a" * 64),
                "info_exit": 0,
                "image_exit": 0,
                "code": 27,
            },
            {
                "engine": "linux/amd64",
                "image": "linux/amd64 sha256:" + ("z" * 64),
                "info_exit": 0,
                "image_exit": 0,
                "code": 27,
            },
            {"engine": "linux/amd64", "image": "", "info_exit": 0, "image_exit": 1, "code": 20},
        ]
        for captured in (check_script, test_script):
            for rejection in rejections:
                sb = Path(tempfile.mkdtemp(dir=self.sandbox, prefix="preflight-"))
                linux_sb = _to_msys_path(sb)
                sim = captured.replace(self.wsl_root, linux_sb)
                docker_double = f"""docker() {{
  printf '%s\\n' "$1" >> '{linux_sb}/docker-calls.txt'
  if [ "$1" = info ]; then echo '{rejection["engine"]}'; return {rejection["info_exit"]}; fi
  if [ "$1" = image ]; then echo '{rejection["image"]}'; return {rejection["image_exit"]}; fi
  echo 'Unexpected project resource operation' >&2; return 99
}}
"""
                add_job("preflight", docker_double + "\n" + sim, ["-s"], rejection, sb)

        def exec_job(job: dict[str, Any]) -> tuple[int, int, str, str]:
            assert self.bash is not None
            rc, out, err = _run_bash(self.bash, job["args"], job["script"])
            return job["index"], rc, out, err

        with ThreadPoolExecutor(max_workers=8) as pool:
            results = {idx: (rc, out, err) for idx, rc, out, err in pool.map(exec_job, jobs)}

        self.assertEqual(len(results), len(jobs))
        for job in jobs:
            rc, out, err = results[job["index"]]
            observed = out + "\n" + err
            case = job["case"]
            sb = job["sb"]
            kind = job["kind"]
            if kind == "syntax":
                self.assertEqual(rc, 0, f"Generated bash failed syntax validation: {err}")
            elif kind == "lifecycle":
                self.assertEqual(
                    rc,
                    case["expected"],
                    f"Lifecycle status mismatch for {case}: rc={rc}\n{observed}",
                )
                calls = (sb / "docker-calls.txt").read_text(encoding="utf-8").splitlines()
                if case["cleanup"] == "creation":
                    self.assertEqual(sum(1 for c in calls if c == "container rm"), 0)
                    self.assertEqual(calls[-1], "network rm")
                    self.assertIn("state=unresolved-creation", observed)
                elif case["cleanup"] in ("foreign", "timeout"):
                    self.assertEqual(sum(1 for c in calls if c.endswith(" rm")), 0)
                    self.assertIn("state=unresolved-identity", observed)
                else:
                    self.assertEqual(sum(1 for c in calls if c == "container rm"), 2)
                    self.assertEqual(calls[-1], "network rm")
                    expected_state = "state=removed" if case["cleanup"] == "ok" else "state=unresolved-removal"
                    self.assertIn(expected_state, observed)
            elif kind == "timeout":
                self.assertEqual(rc, case["expected"], f"Timeout case {case} failed: rc={rc}\n{observed}")
                calls = (sb / "calls.txt").read_text(encoding="utf-8").splitlines()
                self.assertEqual(sum(1 for c in calls if c.endswith(" rm")), case["removals"])
            elif kind == "preflight":
                self.assertEqual(rc, case["code"], f"Preflight rejection mismatch for {case}: rc={rc}")
                calls = (sb / "docker-calls.txt").read_text(encoding="utf-8").splitlines()
                self.assertEqual([c for c in calls if c not in ("info", "image")], [])
                self.assertFalse((sb / "artifacts").exists())

    def test_stopped_distro_normalization_question_limits_and_list_failure(self) -> None:
        # Maps to tests/Harness.Tests.ps1 lines 286-308.
        p1, p2 = self._run_with_guest()
        with p1, p2:
            calls_before = self.guest.wsl_calls
            self.guest.running_distros = []
            with self.assertRaises(wt.WslTransportError):
                hc.convert_to_wsl_path(self.repo, wsl_distribution="PC-MARC-Dev")
            with self.assertRaises(wt.WslTransportError):
                wt.invoke_wsl("true", wsl_distribution="PC-MARC-Dev")
            self.assertEqual(self.guest.wsl_calls, calls_before + 2)
            self.assertEqual("|".join(self.guest.captured_argv[-1]), "--list|--running|--quiet")

            # Verify default timeout limit matches real invoke_wsl_client signature.
            default_limit = inspect.signature(wt.invoke_wsl_client).parameters["timeout_seconds"].default
            self.assertEqual(default_limit, 60.0)

            self.guest.running_distros = ["Ubuntu-24.04", "PC-MARC-Dev"]
            self.guest.question_limits.clear()
            hc.convert_to_wsl_path(self.repo, wsl_distribution="PC-MARC-Dev")
            wt.invoke_wsl("true", wsl_distribution="PC-MARC-Dev")
            wt.assert_wsl_running("PC-MARC-Dev", timeout_seconds=10.0)
            self.assertEqual(self.guest.question_limits, [60.0, 60.0, 60.0, 10.0])

            # Failed running-distro query must fail without invoking transport.
            self.guest.running_list_exit = 1
            calls_before_fail = self.guest.wsl_calls
            with self.assertRaises(wt.WslTransportError) as ctx:
                hc.convert_to_wsl_path(self.repo, wsl_distribution="PC-MARC-Dev")
            self.assertIn("--list --running --quiet", str(ctx.exception))
            self.assertEqual(self.guest.wsl_calls, calls_before_fail + 1)
            self.guest.running_list_exit = 0

            # NUL/BOM + case-insensitive running-distro match (Harness.Tests.ps1 lines 295-302).
            self.guest.running_distros = ["pC-mARC-dEV\0"]
            normalized = hc.convert_to_wsl_path(self.repo, wsl_distribution="PC-MARC-Dev")
            self.assertTrue(normalized.strip(), "Running-distro matching lost NUL/case normalization.")

    def test_result_cache_end_to_end_and_small_timeout(self) -> None:
        # Maps to tests/Harness.Tests.ps1 lines 369-412.
        state: dict[str, Any] = {
            "image": "sha256:" + ("d" * 64),
            "created": [],
            "run_exit": 0,
            "ctrf_failed": 0,
        }

        def guest_hook(text: str) -> int:
            m = re.search(r"PC_INNER_SCRIPT='([^']+)'", text)
            if not m:
                return 0
            inner = base64.b64decode(m.group(1)).decode("utf-8")
            win_root = str(self.repo).replace("\\", "/")
            run_dir: Path | None = None
            im = re.search(r'printf %s "\$dev_image" > \'([^\']+/image-id\.txt)\'', text)
            if im:
                run_dir = Path(im.group(1).replace(self.wsl_root, win_root)).parent
                run_dir.mkdir(parents=True, exist_ok=True)
                (run_dir / "image-id.txt").write_text(state["image"], encoding="utf-8", newline="")
            cm = re.search(r"(?m)^for pc_candidate in (.+); do\r?$", text)
            if cm and run_dir is not None:
                for word in re.findall(r"'([^']+)'", cm.group(1)):
                    name, img = word.split("|", 1)
                    if img == state["image"]:
                        (run_dir / "reuse.txt").write_text(name, encoding="utf-8", newline="")
                        return 60
            fm = re.search(r"mkdir -p '/src/(artifacts/test-results/[0-9-]+)'", inner)
            assert fm is not None
            folder = self.repo / fm.group(1)
            folder.mkdir(parents=True, exist_ok=True)
            state["created"].append(folder)
            sm = re.search(r"for suite in ([A-Za-z ]+); do", inner)
            assert sm is not None
            for suite in sm.group(1).split(" "):
                failed = state["ctrf_failed"]
                (folder / f"{suite}.ctrf.json").write_text(
                    json.dumps(
                        {
                            "results": {
                                "summary": {
                                    "tests": 3,
                                    "passed": 3 - failed,
                                    "failed": failed,
                                    "skipped": 0,
                                    "pending": 0,
                                    "other": 0,
                                }
                            }
                        }
                    ),
                    encoding="utf-8",
                    newline="\n",
                )
            return int(state["run_exit"])

        self.guest.hook = guest_hook

        def cache_run(**kw: Any) -> tuple[int, str, str]:
            import io
            from contextlib import redirect_stdout

            before = len(self.guest.captured_scripts)
            buf = io.StringIO()
            plan = twp.plan_test_run(twp.TestRunOptions(**kw), root=self.repo, env=self.env)
            with redirect_stdout(buf):
                rc = twp.apply_test_run(plan)
            script = self.guest.captured_scripts[before]
            return rc, buf.getvalue(), script

        p1, p2 = self._run_with_guest()
        with p1, p2, mock.patch.dict(os.environ, {"PC_HARNESS_LANE": "Wsl"}, clear=False):
            rc1, out1, script1 = cache_run(projects=("Unit",), filters=("ViewSync",))
            self.assertEqual(rc1, 0)
            self.assertNotIn("REUSED", out1)
            self.assertIn("/image-id.txt", script1)
            self.assertNotIn("pc_candidate", script1)
            first_folder = state["created"][0]
            first_record = json.loads((first_folder / "result-key.json").read_text(encoding="utf-8"))
            self.assertEqual(first_record["imageId"], state["image"])

            rc2, out2, script2 = cache_run(projects=("Unit",), filters=("ViewSync",))
            self.assertEqual(rc2, 0)
            self.assertIn(f"REUSED passing results from {first_folder} (key ", out2)
            self.assertEqual(len(state["created"]), 1)

            # Guest reuse loop check in Git Bash.
            if self.bash is not None:
                loop_match = re.search(r"(?ms)^for pc_candidate in .+?^done\r?$", script2)
                self.assertIsNotNone(loop_match)
                assert loop_match is not None
                loop_sb = Path(tempfile.mkdtemp(dir=self.sandbox, prefix="reuse-loop-"))
                linux_loop = _to_msys_path(loop_sb)
                loop_text = loop_match.group(0).replace(f"{self.wsl_root}/artifacts/mirror/", f"{linux_loop}/")
                run_dir_match = re.search(r"'([^']+/run-[^'/]+)/reuse\.txt'", loop_match.group(0))
                self.assertIsNotNone(run_dir_match)
                assert run_dir_match is not None
                run_subdir = loop_sb / Path(run_dir_match.group(1)).name
                run_subdir.mkdir(parents=True, exist_ok=True)
                for img in (state["image"], "sha256:" + ("e" * 64)):
                    rc_l, out_l, _err_l = _run_bash(
                        self.bash,
                        ["-s"],
                        f"dev_image='{img}'\n{loop_text}\necho fell-through\n",
                    )
                    if img == state["image"]:
                        self.assertEqual(rc_l, 60)
                        self.assertNotIn("fell-through", out_l)
                        self.assertEqual((run_subdir / "reuse.txt").read_text(encoding="utf-8"), first_folder.name)
                    else:
                        self.assertEqual(rc_l, 0)
                        self.assertIn("fell-through", out_l)

            rc_f, out_f, script_f = cache_run(projects=("Unit",), filters=("ViewSync",), no_cache=True)
            self.assertEqual(rc_f, 0)
            self.assertNotIn("REUSED", out_f)
            self.assertNotRegex(script_f, r"pc_candidate|image-id")
            self.assertEqual(len(state["created"]), 2)
            self.assertFalse((state["created"][1] / "result-key.json").exists())

            rc_o, out_o, script_o = cache_run(projects=("Unit",), filters=("Wikimedia",))
            self.assertEqual(rc_o, 0)
            self.assertNotIn("REUSED", out_o)
            self.assertNotIn("pc_candidate", script_o)
            self.assertEqual(len(state["created"]), 3)

            state["run_exit"] = 1
            state["ctrf_failed"] = 2
            rc_b, _out_b, _script_b = cache_run(projects=("Unit",), filters=("Broken",))
            self.assertEqual(rc_b, 1)
            self.assertFalse((state["created"][3] / "result-key.json").exists())

            state["run_exit"] = 0
            state["ctrf_failed"] = 0
            rc_a, out_a, script_a = cache_run(projects=("Unit",), filters=("Broken",))
            self.assertEqual(rc_a, 0)
            self.assertNotIn("pc_candidate", script_a)
            self.assertNotIn("REUSED", out_a)

            state["image"] = "sha256:" + ("f" * 64)
            rc_m, out_m, script_m = cache_run(projects=("Unit",), filters=("ViewSync",))
            self.assertEqual(rc_m, 0)
            self.assertNotIn("REUSED", out_m)
            self.assertIn("pc_candidate", script_m)

            state["image"] = "sha256:" + ("d" * 64)
            rc_rec, _out_rec, _script_rec = cache_run(projects=("Unit",), filters=("ViewSync",))
            self.assertEqual(rc_rec, 0)
            recorded_folder = state["created"][-1]
            self.assertTrue((recorded_folder / "result-key.json").exists())

            for uncached in ({"source_mount": "Windows"}, {"fresh_build": True}):
                before_cnt = len(state["created"])
                rc_u, out_u, script_u = cache_run(projects=("Unit",), filters=("ViewSync",), **uncached)
                self.assertEqual(rc_u, 0)
                self.assertNotIn("REUSED", out_u)
                self.assertNotRegex(script_u, r"pc_candidate|image-id")
                self.assertEqual(len(state["created"]), before_cnt + 1)
                self.assertFalse((state["created"][-1] / "result-key.json").exists())

            # Small explicit timeout scales cleanup grace (120 // 3 == 40) and flock wait (flock -w 40 9).
            rc_s, _out_s, _script_s = cache_run(
                projects=("Unit",),
                filters=("ViewSync",),
                no_cache=True,
                timeout_seconds=120,
                max_threads="2",
            )
            self.assertEqual(rc_s, 0)
            execute_argv = [a for a in self.guest.captured_argv if "--signal=TERM" in a][-1]
            self.assertIn("flock -w 40 9", "\n".join(self.guest.captured_scripts))
            self.assertIn("--kill-after=40s", execute_argv)

            with self.assertRaises(ValueError) as ctx:
                twp.plan_test_run(
                    twp.TestRunOptions(projects=("Unit",), no_cache=True, timeout_seconds=45),
                    root=self.repo,
                    env=self.env,
                )
            self.assertRegex(str(ctx.exception), r"(?:at least|between)\s+60")

            day_inputs = json.loads((recorded_folder / "result-key.json").read_text(encoding="utf-8"))
            self.assertEqual(day_inputs["inputs"]["utcDate"], hc.get_cache_utc_date())
            self.assertEqual(day_inputs["inputs"]["maxThreads"], "4")
            self.assertEqual(day_inputs["inputs"]["schema"], 3)

            # Harness.Tests.ps1 line 440 expects the reuse output to include "Total wall time: <n> s. Results: <dir>".
            self.assertRegex(
                out2,
                rf"(?m)^Total wall time: \d+ s\. Results: {re.escape(str(first_folder))}\r?$",
                "Reuse output missing Total wall time / Results summary line.",
            )

    def test_wsl_docker_build_does_not_create_secret_and_up_preserves_existing(self) -> None:
        # Maps to tests/Harness.Tests.ps1 lines 449-475.
        p1, p2 = self._run_with_guest()
        with p1, p2, mock.patch.dict(os.environ, {"PC_HARNESS_LANE": "Wsl"}, clear=False):
            build_plan = wd.plan_wsl_docker(wd.WslDockerOptions(action="build"), root=self.repo, env=self.env)
            self.assertEqual(wd.apply_wsl_docker(build_plan), 0)
            self.assertFalse((self.repo / ".secrets").exists(), "Image-only build created development secrets.")

            up_plan = wd.plan_wsl_docker(wd.WslDockerOptions(action="up"), root=self.repo, env=self.env)
            self.assertEqual(wd.apply_wsl_docker(up_plan), 0)
            secret = self.repo / ".secrets" / "dev-postgres-password"
            self.assertEqual(secret.stat().st_size, 48)
            secret_hash = hashlib.sha256(secret.read_bytes()).hexdigest()

            self.assertEqual(wd.apply_wsl_docker(up_plan), 0)
            self.assertEqual(hashlib.sha256(secret.read_bytes()).hexdigest(), secret_hash)


class TestHarnessMirrorAndResultCache(unittest.TestCase):
    """Maps to tests/Harness.Tests.ps1 lines 691-984 (mirror sync, tar, manifest, result cache)."""

    def setUp(self) -> None:
        self.temp_base = Path(tempfile.gettempdir())
        self.sandbox = Path(tempfile.mkdtemp(prefix="pc-mirror-"))
        self.bash = _resolve_bash()

    def tearDown(self) -> None:
        _cleanup_temp_dir(self.sandbox, self.temp_base)

    def test_manifest_diff_tar_and_guest_mirror_sync(self) -> None:
        diff_old = hc.manifest_from_text(f"{'1' * 40} a.txt\n{'2' * 40} dir/b.txt\n{'3' * 40} gone.txt\n")
        diff_new = hc.manifest_from_text(f"{'1' * 40} a.txt\n{'4' * 40} dir/b.txt\n{'5' * 40} new.txt\n")
        assert diff_old is not None and diff_new is not None
        diff = hc.compare_manifest(diff_old, diff_new)
        self.assertEqual(",".join(diff.changed), "dir/b.txt,new.txt")
        self.assertEqual(",".join(diff.deleted), "gone.txt")
        self.assertEqual(diff.unchanged, 1)
        self.assertEqual(len(hc.compare_manifest(diff_old, diff_old).changed), 0)
        self.assertEqual(len(hc.compare_manifest(None, diff_new).changed), 3)
        self.assertEqual(
            hc.manifest_to_text(diff_new),
            f"{'1' * 40} a.txt\n{'4' * 40} dir/b.txt\n{'5' * 40} new.txt\n",
        )
        self.assertIsNone(hc.manifest_from_text("not a manifest line\n"))

        checkout = self.sandbox / "mirror-checkout"
        checkout.mkdir()
        _git_cmd(checkout, ["init", "-q"])
        (checkout / ".gitignore").write_text("ignored/\nartifacts/\n", encoding="utf-8", newline="\n")
        (checkout / "src").mkdir()
        (checkout / "ignored").mkdir()
        (checkout / "artifacts").mkdir()
        (checkout / "src" / "crlf.txt").write_bytes(b"line1\r\nline2\r\n")
        (checkout / "src" / "tracked file.cs").write_text("class A {}", encoding="utf-8", newline="")
        (checkout / "run.sh").write_text("#!/bin/sh\necho hi\n", encoding="utf-8", newline="\n")
        (checkout / "will-delete.txt").write_text("x", encoding="utf-8", newline="")
        _git_cmd(checkout, ["add", "-A"])
        _git_cmd(checkout, ["commit", "-q", "-m", "init"])
        (checkout / "untracked.txt").write_text("new", encoding="utf-8", newline="")
        (checkout / "ignored" / "skip.txt").write_text("nope", encoding="utf-8", newline="")
        (checkout / "artifacts" / "out.txt").write_text("nope", encoding="utf-8", newline="")
        (checkout / "will-delete.txt").unlink()

        manifest = hc.get_source_manifest(checkout)
        self.assertEqual(
            "|".join(manifest.keys()),
            ".gitignore|run.sh|src/crlf.txt|src/tracked file.cs|untracked.txt",
        )
        self.assertEqual(manifest["src/crlf.txt"], _raw_blob_id((checkout / "src" / "crlf.txt").read_bytes()))

        tar_path = checkout / "delta.tar"
        hc.new_source_tar(checkout, tar_path, ["run.sh", "src/crlf.txt"])
        entries: dict[str, tuple[bytes, int, int]] = {}
        with tarfile.open(tar_path, mode="r") as archive:
            for member in archive.getmembers():
                stream = archive.extractfile(member)
                assert stream is not None
                entries[member.name] = (stream.read(), member.mode, member.mtime)
        self.assertEqual(len(entries), 2)
        self.assertEqual(len(entries["src/crlf.txt"][0]), 14)
        self.assertEqual(entries["run.sh"][1], 0o755)
        self.assertEqual(entries["src/crlf.txt"][1], 0o644)
        self.assertLess(abs(entries["run.sh"][2] - int((checkout / "run.sh").stat().st_mtime)), 2)
        tar_path.unlink()

        if self.bash is None:
            if os.name == "nt":
                self.fail("Git Bash is required on Windows for mirror guest-sync checks.")
            self.skipTest("bash is absent.")
        rc_tools, _, _ = _run_bash(
            self.bash,
            ["-c", 'tar --version | grep -q "GNU tar" && command -v comm find sort cmp git >/dev/null'],
            "",
        )
        if rc_tools != 0:
            if os.name == "nt":
                self.fail("GNU tar/comm/find/sort/cmp/git are required on Windows.")
            self.skipTest("GNU tar/tools absent.")

        guest_home = self.sandbox / "mirror-home"
        guest_home.mkdir()
        guest_home_posix = _to_msys_path(guest_home)
        guest_root = _to_msys_path(checkout)
        storage = hc.HarnessStorage(
            build_volume="fixture-build",
            sdk_cache_subdirectory=".sdk-cache",
            dotnet_cli_home="/build/.sdk-cache/dotnet",
            nuget_plugins_cache="/build/.sdk-cache/nuget-plugins",
            nuget_volume="fixture-nuget",
            source_mirror=".cache/premierecalendar/mirror/0123456789",
            mirror_state_folder="mirror",
        )
        mirror_dir = guest_home / ".cache" / "premierecalendar" / "mirror" / "0123456789"
        root_ctx = hc.HarnessContext(
            root=checkout,
            primary_root=checkout,
            project_namespace="pc-0000000000",
            worktree_namespace="0123456789",
            build_root=checkout / "artifacts" / "build" / "linux",
            package_root=checkout / "artifacts" / "packages" / "linux",
            compose_project="premierecalendar-dev",
        )
        bash_env = {**os.environ, "HOME": guest_home_posix}
        sync_runs = 0
        sync_log: list[str] = []
        seen: list[hc.MirrorSyncInfo] = []

        def fake_wsl(script: str, **_kw: Any) -> int:
            nonlocal sync_runs
            assert self.bash is not None
            sync_runs += 1
            rc, out, err = _run_bash(self.bash, ["-s"], script, env=bash_env)
            sync_log.append(out + err)
            return rc

        def capture(sync: hc.MirrorSyncInfo) -> str:
            seen.append(sync)
            return f"set -eu\n{sync.sync_script}\n"

        # 1. Full copy.
        run = hc.invoke_mirrored_wsl(
            capture,
            root_ctx,
            storage,
            guest_root,
            "aaaa000001",
            source_mount="Mirror",
            wsl_distribution="x",
            remaining_seconds=lambda: 600,
            wsl_runner=fake_wsl,
        )
        self.assertEqual(run.exit_code, 0, "".join(sync_log))
        self.assertTrue(seen[0].full)
        self.assertEqual(seen[0].changed, 5)
        self.assertIn("PC_SOURCE_MIRROR mode=full files=5 changed=5", "".join(sync_log))
        for rel in manifest:
            self.assertEqual((mirror_dir / rel).read_bytes(), (checkout / rel).read_bytes())
        self.assertTrue((checkout / "artifacts" / "mirror" / "manifest.txt").is_file())
        self.assertFalse((checkout / "artifacts" / "mirror" / "run-aaaa000001").exists())
        self.assertFalse((mirror_dir / "ignored").exists())
        self.assertFalse((mirror_dir / "will-delete.txt").exists())

        # 2. Unchanged delta.
        sync_log.clear()
        seen.clear()
        run = hc.invoke_mirrored_wsl(
            capture,
            root_ctx,
            storage,
            guest_root,
            "aaaa000002",
            source_mount="Mirror",
            wsl_distribution="x",
            remaining_seconds=lambda: 600,
            wsl_runner=fake_wsl,
        )
        self.assertEqual(run.exit_code, 0, "".join(sync_log))
        self.assertFalse(seen[0].full)
        self.assertEqual(seen[0].changed, 0)
        self.assertIn("mode=delta files=5 changed=0", "".join(sync_log))

        # 3. Edit, add, delete, stray file, artifacts + .local-data preserved.
        (checkout / "untracked.txt").write_text("changed", encoding="utf-8", newline="")
        (checkout / "added.txt").write_text("added", encoding="utf-8", newline="")
        (checkout / "src" / "crlf.txt").unlink()
        (mirror_dir / "stray-build-product.dll").write_text("junk", encoding="utf-8", newline="")
        (mirror_dir / "artifacts").mkdir(exist_ok=True)
        (mirror_dir / "artifacts" / "keep.txt").write_text("overlay", encoding="utf-8", newline="")
        (mirror_dir / ".local-data" / "logs").mkdir(parents=True, exist_ok=True)
        (mirror_dir / ".local-data" / "logs" / "runtime.ndjson").write_text("{}", encoding="utf-8", newline="")
        sync_log.clear()
        seen.clear()
        run = hc.invoke_mirrored_wsl(
            capture,
            root_ctx,
            storage,
            guest_root,
            "aaaa000003",
            source_mount="Mirror",
            wsl_distribution="x",
            remaining_seconds=lambda: 600,
            wsl_runner=fake_wsl,
        )
        self.assertEqual(run.exit_code, 0, "".join(sync_log))
        self.assertEqual(seen[0].changed, 2)
        self.assertIn("mode=delta files=5 changed=2", "".join(sync_log))
        self.assertEqual((mirror_dir / "untracked.txt").read_text(encoding="utf-8"), "changed")
        self.assertFalse((mirror_dir / "src" / "crlf.txt").exists())
        self.assertFalse((mirror_dir / "stray-build-product.dll").exists())
        self.assertTrue((mirror_dir / "artifacts" / "keep.txt").is_file())
        self.assertTrue((mirror_dir / ".local-data" / "logs" / "runtime.ndjson").is_file())

        # 4. Tampered file triggers verification failure + full repair.
        (mirror_dir / "run.sh").write_text("tampered", encoding="utf-8", newline="")
        sync_log.clear()
        seen.clear()
        before = sync_runs
        run = hc.invoke_mirrored_wsl(
            capture,
            root_ctx,
            storage,
            guest_root,
            "aaaa000004",
            source_mount="Mirror",
            wsl_distribution="x",
            remaining_seconds=lambda: 600,
            wsl_runner=fake_wsl,
        )
        self.assertEqual(run.exit_code, 0, "".join(sync_log))
        self.assertEqual(sync_runs, before + 2)
        self.assertFalse(seen[0].full)
        self.assertTrue(seen[1].full)
        self.assertIn("state=verification-failed mode=delta", "".join(sync_log))
        self.assertTrue((mirror_dir / "run.sh").read_text(encoding="utf-8").startswith("#!/bin/sh"))

        # 5. Unremovable extra rejected (51) and healed in full.
        (mirror_dir / "stray-unremovable.dll").write_text("junk", encoding="utf-8", newline="")

        def capture_stuck(sync: hc.MirrorSyncInfo) -> str:
            seen.append(sync)
            return (
                'set -eu\nrm() { case "$*" in *stray-unremovable*) return 1 ;; *) command rm "$@" ;; esac; }\n'
                f"{sync.sync_script}\n"
            )

        sync_log.clear()
        seen.clear()
        before = sync_runs
        run = hc.invoke_mirrored_wsl(
            capture_stuck,
            root_ctx,
            storage,
            guest_root,
            "aaaa000041",
            source_mount="Mirror",
            wsl_distribution="x",
            remaining_seconds=lambda: 600,
            wsl_runner=fake_wsl,
        )
        self.assertEqual(run.exit_code, 0, "".join(sync_log))
        self.assertEqual(sync_runs, before + 2)
        self.assertFalse(seen[0].full)
        self.assertTrue(seen[1].full)
        self.assertIn("state=verification-failed mode=delta", "".join(sync_log))
        self.assertFalse((mirror_dir / "stray-unremovable.dll").exists())

        # 6. Directory/file type clash repaired.
        (mirror_dir / "untracked.txt").unlink()
        (mirror_dir / "untracked.txt").mkdir()
        (mirror_dir / "untracked.txt" / "inner.txt").write_text("nested", encoding="utf-8", newline="")
        (checkout / "untracked.txt").write_text("changed again", encoding="utf-8", newline="")
        shutil.rmtree(mirror_dir / "src", onexc=_remove_readonly)
        (mirror_dir / "src").write_text("a file where the manifest has a directory", encoding="utf-8", newline="")
        (checkout / "src" / "tracked file.cs").write_text("class A { int changed; }", encoding="utf-8", newline="")
        sync_log.clear()
        seen.clear()
        before = sync_runs
        run = hc.invoke_mirrored_wsl(
            capture,
            root_ctx,
            storage,
            guest_root,
            "aaaa000042",
            source_mount="Mirror",
            wsl_distribution="x",
            remaining_seconds=lambda: 600,
            wsl_runner=fake_wsl,
        )
        self.assertEqual(run.exit_code, 0, "".join(sync_log))
        self.assertLessEqual(sync_runs, before + 2)
        self.assertTrue((mirror_dir / "untracked.txt").is_file())
        self.assertTrue((mirror_dir / "src" / "tracked file.cs").is_file())
        self.assertFalse((mirror_dir / "untracked.txt" / "inner.txt").exists())
        for rel in hc.get_source_manifest(checkout):
            self.assertEqual((mirror_dir / rel).read_bytes(), (checkout / rel).read_bytes())

        # 7. Failing full copy exits 52 and discards recorded manifest.
        (mirror_dir / "run.sh").write_text("tampered", encoding="utf-8", newline="")

        def capture_broken(sync: hc.MirrorSyncInfo) -> str:
            seen.append(sync)
            prefix = "find() { return 1; }\n" if sync.full else ""
            return f"set -eu\n{prefix}{sync.sync_script}\n"

        state_file = checkout / "artifacts" / "mirror" / "manifest.txt"
        self.assertTrue(state_file.is_file())
        sync_log.clear()
        seen.clear()
        run = hc.invoke_mirrored_wsl(
            capture_broken,
            root_ctx,
            storage,
            guest_root,
            "aaaa000043",
            source_mount="Mirror",
            wsl_distribution="x",
            remaining_seconds=lambda: 600,
            wsl_runner=fake_wsl,
        )
        self.assertEqual(run.exit_code, 52, "".join(sync_log))
        self.assertFalse(state_file.exists())
        self.assertIn("verification-failed mode=full", "".join(sync_log))

        # 8. Wiped mirror rebuilt in full.
        shutil.rmtree(mirror_dir, onexc=_remove_readonly)
        sync_log.clear()
        seen.clear()
        run = hc.invoke_mirrored_wsl(
            capture,
            root_ctx,
            storage,
            guest_root,
            "aaaa000005",
            source_mount="Mirror",
            wsl_distribution="x",
            remaining_seconds=lambda: 600,
            wsl_runner=fake_wsl,
        )
        self.assertEqual(run.exit_code, 0, "".join(sync_log))
        self.assertTrue(seen[-1].full)
        self.assertTrue((mirror_dir / "untracked.txt").is_file())

        # 9. Corrupted blobs.txt rejected on full (52) and delta (51) without verified marker.
        bad_plan = hc.new_mirror_plan(checkout, "bbbb000001", pack=True, full=True)
        (bad_plan.run_directory / "blobs.txt").write_text(
            "\n".join("0" * 40 for _ in bad_plan.manifest) + "\n",
            encoding="utf-8",
            newline="\n",
        )
        bad_script = "set -eu\n" + hc.get_mirror_sync_script(bad_plan, storage, guest_root, "bbbb000001")
        rc_bad, _, _ = _run_bash(self.bash, ["-s"], bad_script, env=bash_env)
        self.assertEqual(rc_bad, 52)
        self.assertFalse((bad_plan.run_directory / "verified").exists())

        delta_plan = hc.new_mirror_plan(checkout, "bbbb000002", pack=True, full=False)
        (delta_plan.run_directory / "blobs.txt").write_text(
            "\n".join("0" * 40 for _ in delta_plan.manifest) + "\n",
            encoding="utf-8",
            newline="\n",
        )
        delta_script = "set -eu\n" + hc.get_mirror_sync_script(delta_plan, storage, guest_root, "bbbb000002")
        rc_delta, _, _ = _run_bash(self.bash, ["-s"], delta_script, env=bash_env)
        self.assertEqual(rc_delta, 51)
        self.assertFalse((delta_plan.run_directory / "verified").exists())

        # 10. Windows opt-out records nothing and uses live root.
        state_file.unlink()
        sync_log.clear()
        seen.clear()
        run = hc.invoke_mirrored_wsl(
            capture,
            root_ctx,
            storage,
            guest_root,
            "aaaa000006",
            source_mount="Windows",
            wsl_distribution="x",
            remaining_seconds=lambda: 600,
            wsl_runner=fake_wsl,
        )
        self.assertEqual(run.exit_code, 0)
        self.assertFalse(state_file.exists())
        self.assertEqual(seen[0].sync_script, f"pc_src='{guest_root}'")

    def test_result_cache_hashing_validation_and_malformed_records(self) -> None:
        # Maps to tests/Harness.Tests.ps1 lines 886-980.
        cache_inputs: dict[str, Any] = {
            "schema": 2,
            "maxThreads": "auto",
            "utcDate": "2026-11-22",
            "manifest": "a" * 64,
            "suites": ["Unit"],
            "filter": ["ViewSync"],
            "queryFilter": [],
            "parallel": "",
            "runnerArguments": [],
            "configuration": "Release",
            "runtimeAsync": True,
            "postgresImage": "postgres:x",
            "cacheFlavor": "musl",
        }
        base_hash = hc.get_result_inputs_hash(cache_inputs)
        reordered = {k: cache_inputs[k] for k in sorted(cache_inputs.keys(), reverse=True)}
        self.assertEqual(base_hash, hc.get_result_inputs_hash(reordered))
        self.assertRegex(base_hash, r"^[0-9a-f]{64}$")

        mutations = [
            {"manifest": "b" * 64},
            {"suites": ["Unit", "Component"]},
            {"filter": ["Other"]},
            {"queryFilter": ["/*/*/X/*"]},
            {"parallel": "none"},
            {"runnerArguments": ["-longRunning", "30"]},
            {"configuration": "Debug"},
            {"runtimeAsync": False},
            {"maxThreads": "2"},
            {"utcDate": "2026-11-23"},
        ]
        for mutation in mutations:
            changed = {**cache_inputs, **mutation}
            self.assertNotEqual(
                hc.get_result_inputs_hash(changed),
                base_hash,
                f"Result key ignores {list(mutation.keys())}.",
            )

        self.assertEqual(hc.get_auto_budget_from_cpus(1), "2")
        self.assertEqual(hc.get_auto_budget_from_cpus(8), "4")
        self.assertEqual(hc.get_auto_budget_from_cpus(200), "64")

        twp_text = (ENG_DIR / "test_with_postgres.py").read_text(encoding="utf-8")
        self.assertIn('"schema": 3', twp_text)
        self.assertIn('"manifest": sync.manifest_sha256', twp_text)
        self.assertIn('"maxThreads": hc.get_cache_max_threads(opts.max_threads, resolved_auto)', twp_text)

        self.assertEqual(hc.get_cache_max_threads("auto", "6"), "6")
        self.assertEqual(hc.get_cache_max_threads("3", "6"), "3")
        self.assertRegex(hc.get_cache_utc_date(), r"^\d{4}-\d{2}-\d{2}$")
        self.assertNotEqual(
            hc.get_result_key(base_hash, "sha256:" + ("a" * 64)),
            hc.get_result_key(base_hash, "sha256:" + ("b" * 64)),
        )

        results_root = self.sandbox / "cache-results"
        results_root.mkdir()

        def make_fake(name: str, suites: list[str], tests: int = 5, failed: int = 0, other: int = 0) -> Path:
            folder = results_root / name
            folder.mkdir(parents=True, exist_ok=True)
            for suite in suites:
                (folder / f"{suite}.ctrf.json").write_text(
                    json.dumps(
                        {
                            "results": {
                                "summary": {
                                    "tests": tests,
                                    "passed": tests - failed,
                                    "failed": failed,
                                    "skipped": 0,
                                    "pending": 0,
                                    "other": other,
                                }
                            }
                        }
                    ),
                    encoding="utf-8",
                    newline="\n",
                )
            return folder

        image_a = "sha256:" + ("a" * 64)
        good = make_fake("20261101-000001", ["Unit"])
        hc.write_result_key(good, cache_inputs, base_hash, image_a, ["Unit"])
        found = hc.find_reusable_results(results_root, base_hash, ["Unit"])
        self.assertEqual(len(found), 1)
        self.assertEqual(found[0].name, "20261101-000001")
        self.assertEqual(found[0].image_id, image_a)
        self.assertEqual(found[0].key, hc.get_result_key(base_hash, image_a))

        other_hash = hc.get_result_inputs_hash({**cache_inputs, "filter": ["Other"]})
        self.assertEqual(hc.find_reusable_results(results_root, other_hash, ["Unit"]), [])
        self.assertEqual(hc.find_reusable_results(results_root, base_hash, ["Unit", "Component"]), [])

        # Reject failed, empty, errored, partial, unrecorded, forged, and passed=False runs.
        failed_run = make_fake("20261101-000002", ["Unit"], failed=1)
        hc.write_result_key(failed_run, cache_inputs, base_hash, image_a, ["Unit"])
        empty_run = make_fake("20261101-000003", ["Unit"], tests=0)
        hc.write_result_key(empty_run, cache_inputs, base_hash, image_a, ["Unit"])
        errored_run = make_fake("20261101-000004", ["Unit"], other=1)
        hc.write_result_key(errored_run, cache_inputs, base_hash, image_a, ["Unit"])
        partial_run = make_fake("20261101-000005", ["Unit"])
        hc.write_result_key(partial_run, cache_inputs, base_hash, image_a, ["Unit"])
        (partial_run / "Unit.ctrf.json").unlink()
        make_fake("20261101-000006", ["Unit"])
        forged = make_fake("20261101-000007", ["Unit"])
        hc.write_result_key(forged, cache_inputs, base_hash, image_a, ["Unit"])
        forged_rec = json.loads((forged / "result-key.json").read_text(encoding="utf-8"))
        forged_rec["key"] = "0" * 64
        (forged / "result-key.json").write_text(json.dumps(forged_rec), encoding="utf-8", newline="\n")
        not_passed = make_fake("20261101-000008", ["Unit"])
        hc.write_result_key(not_passed, cache_inputs, base_hash, image_a, ["Unit"])
        np_rec = json.loads((not_passed / "result-key.json").read_text(encoding="utf-8"))
        np_rec["passed"] = False
        (not_passed / "result-key.json").write_text(json.dumps(np_rec), encoding="utf-8", newline="\n")

        found = hc.find_reusable_results(results_root, base_hash, ["Unit"])
        self.assertEqual([f.name for f in found], ["20261101-000001"])

        # Malformed records and CTRF summaries (7 cases).
        malformed_cases: dict[str, tuple[str | None, str | None]] = {
            "20261101-000011": ('{"schema":1}', None),
            "20261101-000012": ("{}", None),
            "20261101-000013": ("[1,2]", None),
            "20261101-000014": ("not json", None),
            "20261101-000015": (None, '{"results":{"summary":{"tests":3}}}'),
            "20261101-000016": (None, '{"results":{}}'),
            "20261101-000017": (None, '{"results":{"summary":{"tests":"x","failed":0,"other":0,"pending":0}}}'),
        }
        for name, (record_text, ctrf_text) in sorted(malformed_cases.items()):
            folder = make_fake(name, ["Unit"])
            if ctrf_text is not None:
                hc.write_result_key(folder, cache_inputs, base_hash, image_a, ["Unit"])
                (folder / "Unit.ctrf.json").write_text(ctrf_text, encoding="utf-8", newline="\n")
                self.assertFalse(hc.results_passed(folder, ["Unit"]), f"Malformed CTRF accepted: {name}")
            else:
                assert record_text is not None
                (folder / "result-key.json").write_text(record_text, encoding="utf-8", newline="\n")

        found = hc.find_reusable_results(results_root, base_hash, ["Unit"])
        self.assertEqual([f.name for f in found], ["20261101-000001"])

        # Native source-unchanged check.
        checkout = self.sandbox / "unchanged-repo"
        checkout.mkdir()
        _git_cmd(checkout, ["init", "-q"])
        (checkout / "untracked.txt").write_text("v1", encoding="utf-8", newline="")
        unchanged_hash = hc.text_sha256(hc.manifest_to_text(hc.get_source_manifest(checkout)))
        self.assertTrue(hc.is_source_unchanged(checkout, unchanged_hash))
        (checkout / "untracked.txt").write_text("edited while the tests ran", encoding="utf-8", newline="")
        self.assertFalse(hc.is_source_unchanged(checkout, unchanged_hash))

        self.assertFalse(hc.results_passed(good, ()))
        self.assertTrue(hc.results_passed(good, ("Unit",)))
        self.assertFalse(hc.results_passed(results_root / "missing", ("Unit",)))


if __name__ == "__main__":
    unittest.main()
