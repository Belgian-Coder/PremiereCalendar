"""SDK cache guard tests (migrated from tests/SdkCache.Tests.ps1).

Tests both the real eng/run-with-sdk-cache.sh launcher via Git Bash in a
disposable temp sandbox and the Python equivalent eng/run_with_sdk_cache.py.
No SDK, WSL, Docker, credential provider, or certificate command runs.
"""

from __future__ import annotations

import hashlib
import json
import os
import shutil
import stat
import subprocess
import sys
import tempfile
import threading
import unittest
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent
ENG_DIR = REPO_ROOT / "eng"
if str(ENG_DIR) not in sys.path:
    sys.path.insert(0, str(ENG_DIR))

import run_with_sdk_cache as sdk_cache  # noqa: E402

CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
CREATE_NEW_PROCESS_GROUP: int = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0) if os.name == "nt" else 0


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
    found = shutil.which("bash")
    return found


def _shell_path(path: Path) -> str:
    raw = str(path.resolve(strict=False))
    if os.name == "nt" and len(raw) >= 3 and raw[1] == ":" and raw[2] in ("\\", "/"):
        return "/" + raw[0].lower() + "/" + raw[3:].replace("\\", "/")
    return raw


def _file_sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def _kill_process_tree(proc: subprocess.Popen[bytes]) -> None:
    if os.name == "nt":
        subprocess.run(
            ["taskkill", "/PID", str(proc.pid), "/T", "/F"],
            capture_output=True,
            timeout=5,
            check=False,
            creationflags=CREATE_NO_WINDOW,
            shell=False,
        )
    else:
        import signal

        try:
            os.killpg(proc.pid, signal.SIGKILL)
        except OSError:
            pass


def _run_hidden(
    cmd: list[str],
    *,
    env: dict[str, str],
    timeout_seconds: float = 30.0,
) -> tuple[int, str, str]:
    kwargs: dict[str, Any] = {
        "stdin": subprocess.DEVNULL,
        "stdout": subprocess.PIPE,
        "stderr": subprocess.PIPE,
        "env": env,
        "shell": False,
    }
    if os.name == "nt":
        kwargs["creationflags"] = CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP
    else:
        kwargs["start_new_session"] = True

    proc = subprocess.Popen(cmd, **kwargs)
    out_chunks: list[bytes] = []
    err_chunks: list[bytes] = []

    def _drain(stream: Any, target: list[bytes]) -> None:
        try:
            while True:
                data = stream.read(8192)
                if not data:
                    break
                target.append(data)
        except OSError:
            pass

    t_out = threading.Thread(target=_drain, args=(proc.stdout, out_chunks), daemon=True)
    t_err = threading.Thread(target=_drain, args=(proc.stderr, err_chunks), daemon=True)
    t_out.start()
    t_err.start()
    try:
        rc = proc.wait(timeout=timeout_seconds)
    except subprocess.TimeoutExpired as exc:
        _kill_process_tree(proc)
        try:
            proc.wait(timeout=5.0)
        except subprocess.TimeoutExpired:
            pass
        raise AssertionError(f"Cache launcher fixture exceeded its {timeout_seconds}s deadline.") from exc
    finally:
        t_out.join(timeout=2.0)
        t_err.join(timeout=2.0)
        if not t_out.is_alive() and proc.stdout is not None:
            proc.stdout.close()
        if not t_err.is_alive() and proc.stderr is not None:
            proc.stderr.close()

    return (
        int(rc),
        b"".join(out_chunks).decode("utf-8", errors="replace"),
        b"".join(err_chunks).decode("utf-8", errors="replace"),
    )


class TestSdkCacheShell(unittest.TestCase):
    """Parity tests against eng/run-with-sdk-cache.sh (tests/SdkCache.Tests.ps1)."""

    def setUp(self) -> None:
        self.temp_base = Path(tempfile.gettempdir())
        self.sandbox = Path(tempfile.mkdtemp(prefix="pc-sdk-cache-"))
        self.bash = _resolve_bash()
        if self.bash is None:
            if os.name == "nt":
                self.fail("Git Bash (C:\\Program Files\\Git\\bin\\bash.exe) is required on Windows.")
            self.skipTest("bash is not available on this host.")

    def tearDown(self) -> None:
        _cleanup_temp_dir(self.sandbox, self.temp_base)

    def _invoke_cache(
        self,
        folder: Path,
        owner: str,
        cache_parent: Path | None = None,
        command: list[str] | None = None,
    ) -> tuple[int, str, str]:
        assert self.bash is not None
        parent = folder if cache_parent is None else cache_parent
        target = parent / ".sdk-cache"
        copy = folder / "launcher.sh"
        script_text = (ENG_DIR / "run-with-sdk-cache.sh").read_text(encoding="utf-8")
        quoted_target = "'" + _shell_path(target).replace("'", "'\\''") + "'"
        # The sole substitution redirects the literal mount path to this test's directory.
        script_text = script_text.replace("cache=/build/.sdk-cache", f"cache={quoted_target}")
        copy.write_text(script_text, encoding="utf-8", newline="\n")

        env = dict(os.environ)
        env["PC_SDK_CACHE_OWNER"] = owner
        env["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "true"
        env["NUGET_EXE_NO_PROMPT"] = "false"
        env["NuGetInteractive"] = "true"

        probe_cmd = (
            [
                "sh",
                "-c",
                'printf "%s|%s|%s|%s|%s" "$DOTNET_CLI_HOME" "$NUGET_PLUGINS_CACHE_PATH" '
                '"$DOTNET_GENERATE_ASPNET_CERTIFICATE" "$NUGET_EXE_NO_PROMPT" "$NuGetInteractive"',
            ]
            if command is None
            else command
        )
        return _run_hidden([self.bash, _shell_path(copy), *probe_cmd], env=env)

    def test_shell_sdk_cache_lifecycle_and_refusals(self) -> None:
        # Maps to tests/SdkCache.Tests.ps1: known init, repeat, foreign, unknown, invalid, missing-parent.
        known = self.sandbox / "known"
        known.mkdir()

        rc, out, err = self._invoke_cache(known, "fixture-linux-amd64-musl-async-check")
        self.assertEqual(rc, 0, f"Fresh owned SDK cache initialization failed: {err}")
        self.assertTrue(
            out.endswith("|false|true|false"),
            f"Inherited prompting/certificate flags were not disabled: {out!r}",
        )
        cache = known / ".sdk-cache"
        marker = cache / ".owner"
        self.assertEqual(
            marker.read_text(encoding="utf-8"),
            "PremiereCalendarSdkCache:v1:fixture-linux-amd64-musl-async-check",
            "SDK cache marker lost exact build identity.",
        )
        self.assertIn("/.sdk-cache/dotnet|", out, "CLI path escaped the selected build view.")
        self.assertIn("/.sdk-cache/nuget-plugins|", out, "Plugin path escaped the selected build view.")

        canary = cache / "dotnet" / "existing-state"
        canary.write_text("retain owned state", encoding="utf-8", newline="")
        digest = _file_sha256(canary)

        rc, out, err = self._invoke_cache(known, "fixture-linux-amd64-musl-async-check")
        self.assertEqual(rc, 0, f"Matching repeat failed: {err}")
        self.assertEqual(_file_sha256(canary), digest, "Matching use replaced persistent SDK state.")

        rc, out, err = self._invoke_cache(known, "fixture-linux-amd64-glibc-async-check")
        self.assertEqual(rc, 29, "Foreign ABI owner was adopted or executed the command.")
        self.assertIn("unknown-preserved", err)
        self.assertEqual(out, "")
        self.assertEqual(_file_sha256(canary), digest, "Foreign-owner refusal changed old SDK state.")

        unknown = self.sandbox / "unknown"
        unknown_cache = unknown / ".sdk-cache"
        unknown_cache.mkdir(parents=True)
        old = unknown_cache / "unknown-state"
        old.write_text("preserve unknown state", encoding="utf-8", newline="")
        old_hash = _file_sha256(old)

        rc, out, err = self._invoke_cache(unknown, "fixture-linux-amd64-musl-async-check")
        self.assertEqual(rc, 29, "Unmarked SDK state was silently adopted.")
        self.assertIn("unknown-preserved", err)
        self.assertEqual(out, "")
        self.assertEqual(_file_sha256(old), old_hash)
        self.assertFalse((unknown_cache / ".owner").exists(), "Unknown-state refusal created .owner.")
        self.assertFalse((unknown_cache / "dotnet").exists(), "Unknown-state refusal created dotnet/.")

        rc, out, err = self._invoke_cache(known, "foreign/route")
        self.assertEqual(rc, 29, "A non-volume owner token was accepted.")
        self.assertIn("invalid-owner", err)

        rc, out, err = self._invoke_cache(known, "fixture-linux-amd64-musl-async-check", command=[])
        self.assertEqual(rc, 29, "Missing command was accepted.")
        self.assertIn("missing-command", err)

        fresh = self.sandbox / "fresh-build"
        fresh.mkdir()
        missing_parent = fresh / "build"
        self.assertFalse(missing_parent.exists(), "Missing-parent fixture unexpectedly has a build directory.")

        rc, out, err = self._invoke_cache(fresh, "container-local", cache_parent=missing_parent)
        self.assertEqual(rc, 0, f"FreshBuild did not create absent parent and marked cache: {err}")
        self.assertEqual(
            (missing_parent / ".sdk-cache" / ".owner").read_text(encoding="utf-8"),
            "PremiereCalendarSdkCache:v1:container-local",
        )


class TestSdkCachePython(unittest.TestCase):
    """Parity tests for eng/run_with_sdk_cache.py mirroring tests/SdkCache.Tests.ps1."""

    def setUp(self) -> None:
        self.temp_base = Path(tempfile.gettempdir())
        self.sandbox = Path(tempfile.mkdtemp(prefix="pc-sdk-cache-py-"))

    def tearDown(self) -> None:
        _cleanup_temp_dir(self.sandbox, self.temp_base)

    def _run_py_cache(
        self,
        owner: str,
        cache_dir: Path,
        command: list[str] | None = None,
    ) -> tuple[int, str, str]:
        probe_script = (
            "import os, sys; "
            "keys = ['DOTNET_CLI_HOME', 'NUGET_PLUGINS_CACHE_PATH', "
            "'DOTNET_GENERATE_ASPNET_CERTIFICATE', 'NUGET_EXE_NO_PROMPT', 'NuGetInteractive']; "
            "sys.stdout.write('|'.join(os.environ.get(k, '') for k in keys))"
        )
        cmd = [sys.executable, "-I", "-B", "-c", probe_script] if command is None else command
        env = dict(os.environ)
        env["PC_SDK_CACHE_OWNER"] = owner
        env["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "true"
        env["NUGET_EXE_NO_PROMPT"] = "false"
        env["NuGetInteractive"] = "true"
        return _run_hidden(
            [sys.executable, "-B", str(ENG_DIR / "run_with_sdk_cache.py"), "--cache-dir", str(cache_dir), "--", *cmd],
            env=env,
        )

    def test_python_sdk_cache_lifecycle_and_refusals(self) -> None:
        # Maps every tests/SdkCache.Tests.ps1 assertion to eng/run_with_sdk_cache.py.
        known = self.sandbox / "known"
        known.mkdir()
        cache = known / ".sdk-cache"

        rc, out, err = self._run_py_cache("fixture-linux-amd64-musl-async-check", cache)
        self.assertEqual(rc, 0, f"Fresh owned SDK cache initialization failed: {err}")
        self.assertTrue(out.endswith("|false|true|false"), f"Env flags not disabled: {out!r}")
        self.assertEqual(
            (cache / ".owner").read_text(encoding="utf-8"),
            "PremiereCalendarSdkCache:v1:fixture-linux-amd64-musl-async-check",
        )
        normalized_out = out.replace("\\", "/")
        self.assertIn("/.sdk-cache/dotnet|", normalized_out)
        self.assertIn("/.sdk-cache/nuget-plugins|", normalized_out)

        canary = cache / "dotnet" / "existing-state"
        canary.write_text("retain owned state", encoding="utf-8", newline="")
        digest = _file_sha256(canary)

        rc, out, err = self._run_py_cache("fixture-linux-amd64-musl-async-check", cache)
        self.assertEqual(rc, 0, f"Matching repeat failed: {err}")
        self.assertEqual(_file_sha256(canary), digest)

        rc, out, err = self._run_py_cache("fixture-linux-amd64-glibc-async-check", cache)
        self.assertEqual(rc, 29)
        self.assertIn("unknown-preserved", err)
        self.assertEqual(out, "")
        self.assertEqual(_file_sha256(canary), digest)

        unknown = self.sandbox / "unknown"
        unknown_cache = unknown / ".sdk-cache"
        unknown_cache.mkdir(parents=True)
        old = unknown_cache / "unknown-state"
        old.write_text("preserve unknown state", encoding="utf-8", newline="")
        old_hash = _file_sha256(old)

        rc, out, err = self._run_py_cache("fixture-linux-amd64-musl-async-check", unknown_cache)
        self.assertEqual(rc, 29)
        self.assertIn("unknown-preserved", err)
        self.assertEqual(out, "")
        self.assertEqual(_file_sha256(old), old_hash)
        self.assertFalse((unknown_cache / ".owner").exists())
        self.assertFalse((unknown_cache / "dotnet").exists())

        rc, out, err = self._run_py_cache("foreign/route", cache)
        self.assertEqual(rc, 29)
        self.assertIn("invalid-owner", err)

        rc, out, err = self._run_py_cache("", cache)
        self.assertEqual(rc, 29)
        self.assertIn("invalid-owner", err)

        rc, out, err = self._run_py_cache("fixture-linux-amd64-musl-async-check", cache, command=[])
        self.assertEqual(rc, 29)
        self.assertIn("missing-command", err)

        fresh = self.sandbox / "fresh-build"
        fresh.mkdir()
        missing_parent = fresh / "build"
        self.assertFalse(missing_parent.exists())

        rc, out, err = self._run_py_cache("container-local", missing_parent / ".sdk-cache")
        self.assertEqual(rc, 0, f"FreshBuild failed to create absent parent: {err}")
        self.assertEqual(
            (missing_parent / ".sdk-cache" / ".owner").read_text(encoding="utf-8"),
            "PremiereCalendarSdkCache:v1:container-local",
        )

    def test_dry_run_json_creates_nothing(self) -> None:
        missing_parent = self.sandbox / "dry-build"
        cache_dir = missing_parent / ".sdk-cache"
        env = dict(os.environ)
        env["PC_SDK_CACHE_OWNER"] = "fixture-owner"
        rc, out, err = _run_hidden(
            [
                sys.executable,
                "-B",
                str(ENG_DIR / "run_with_sdk_cache.py"),
                "--cache-dir",
                str(cache_dir),
                "--dry-run",
                "--json",
                "--",
                "dotnet",
                "--info",
            ],
            env=env,
        )
        self.assertEqual(rc, 0, err)
        payload = json.loads(out)
        self.assertTrue(payload["dryRun"])
        self.assertEqual(payload["owner"], "fixture-owner")
        self.assertEqual(payload["expectedMarker"], "PremiereCalendarSdkCache:v1:fixture-owner")
        self.assertEqual(payload["command"], ["dotnet", "--info"])
        self.assertEqual(payload["env"]["DOTNET_GENERATE_ASPNET_CERTIFICATE"], "false")
        self.assertEqual(payload["env"]["NUGET_EXE_NO_PROMPT"], "true")
        self.assertEqual(payload["env"]["NuGetInteractive"], "false")
        self.assertFalse(missing_parent.exists(), "--dry-run created directories.")

    def test_non_directory_and_file_obstacles_refused(self) -> None:
        # Ensure non-directory build parent or dotnet file obstacle fails closed with exit 29.
        file_parent = self.sandbox / "file-parent"
        file_parent.write_text("not a dir", encoding="utf-8")
        plan = sdk_cache.plan_sdk_cache(["echo"], owner="fixture-owner", cache_dir=file_parent / ".sdk-cache")
        with self.assertRaises(sdk_cache.SdkCacheError) as ctx:
            sdk_cache.ensure_sdk_cache(plan)
        self.assertEqual(ctx.exception.exit_code, 29)
        self.assertIn("unknown-preserved", str(ctx.exception))

        obs = self.sandbox / "obs"
        obs_cache = obs / ".sdk-cache"
        obs_cache.mkdir(parents=True)
        (obs_cache / ".owner").write_text("PremiereCalendarSdkCache:v1:fixture-owner", encoding="utf-8", newline="")
        (obs_cache / "dotnet").write_text("not a dir", encoding="utf-8")
        obs_plan = sdk_cache.plan_sdk_cache(["echo"], owner="fixture-owner", cache_dir=obs_cache)
        with self.assertRaises(sdk_cache.SdkCacheError) as ctx2:
            sdk_cache.ensure_sdk_cache(obs_plan)
        self.assertEqual(ctx2.exception.exit_code, 29)
        self.assertIn("unknown-preserved", str(ctx2.exception))


if __name__ == "__main__":
    unittest.main()
