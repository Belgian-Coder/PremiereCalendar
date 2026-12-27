"""Native process pipe/deadline checks (migrated from tests/HarnessProcess.Tests.ps1).

Uses the real tests/fixtures/harness_client.py child via sys.executable -I -B.
Never invokes WSL, Docker, or any SDK command.
"""

from __future__ import annotations

import ctypes
import dataclasses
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
import uuid
from ctypes import wintypes
from pathlib import Path
from typing import Any
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parent.parent
ENG_DIR = REPO_ROOT / "eng"
if str(ENG_DIR) not in sys.path:
    sys.path.insert(0, str(ENG_DIR))

import wsl_transport  # noqa: E402

FIXTURE_PATH = REPO_ROOT / "tests" / "fixtures" / "harness_client.py"
CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
STILL_ACTIVE = 259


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


def _is_pid_alive(pid: int | None) -> bool:
    if pid is None or pid <= 0:
        return False
    if os.name == "nt":
        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
        kernel32.OpenProcess.restype = ctypes.c_void_p
        kernel32.GetExitCodeProcess.argtypes = [ctypes.c_void_p, ctypes.POINTER(wintypes.DWORD)]
        kernel32.GetExitCodeProcess.restype = wintypes.BOOL
        kernel32.CloseHandle.argtypes = [ctypes.c_void_p]
        kernel32.CloseHandle.restype = wintypes.BOOL
        handle = kernel32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, pid)
        if not handle:
            return False
        try:
            exit_code = wintypes.DWORD()
            if not kernel32.GetExitCodeProcess(handle, ctypes.byref(exit_code)):
                return False
            return exit_code.value == STILL_ACTIVE
        finally:
            kernel32.CloseHandle(handle)
    try:
        os.kill(pid, 0)
        return True
    except ProcessLookupError:
        return False
    except PermissionError:
        return True


def _stop_pid_tree(pid: int) -> None:
    if pid <= 0:
        return
    if os.name == "nt":
        subprocess.run(
            ["taskkill", "/PID", str(pid), "/T", "/F"],
            capture_output=True,
            timeout=5,
            check=False,
            creationflags=CREATE_NO_WINDOW,
            shell=False,
        )
    else:
        import signal

        try:
            os.kill(pid, signal.SIGKILL)
        except OSError:
            pass


def _new_fixture_start(mode: str, extra: tuple[str, ...] = ()) -> wsl_transport.WslStartInfo:
    return wsl_transport.WslStartInfo(
        executable=sys.executable,
        arguments=("-I", "-B", str(FIXTURE_PATH), mode, *extra),
        unicode_output=False,
    )


def _invoke_captured_fixture(
    start_info: wsl_transport.WslStartInfo,
    input_text: str,
    timeout_seconds: float,
) -> tuple[wsl_transport.WslClientResult, str, str, float]:
    out = io.StringIO()
    err = io.StringIO()
    t0 = time.monotonic()
    result = wsl_transport.invoke_wsl_client(
        start_info,
        input_text,
        timeout_seconds=timeout_seconds,
        capture_output=False,
        stdout_writer=out,
        stderr_writer=err,
    )
    elapsed = time.monotonic() - t0
    return result, out.getvalue(), err.getvalue(), elapsed


class TestHarnessProcess(unittest.TestCase):
    """Parity tests for tests/HarnessProcess.Tests.ps1 against eng/wsl_transport.py."""

    @classmethod
    def setUpClass(cls) -> None:
        # Absorb one-off cold interpreter start before measuring any tight deadline.
        start = _new_fixture_start("argv")
        result, _out, _err, elapsed = _invoke_captured_fixture(start, "", 60.0)
        if result.exit_code != 0 or not result.output_drained:
            raise AssertionError(f"Interpreter warm-up fixture failed: {result}")
        cls.cold_start_seconds = elapsed

    def setUp(self) -> None:
        self.temp_base = Path(tempfile.gettempdir())
        self.folder = Path(tempfile.mkdtemp(prefix="pc-harness-proc-"))
        self.secret = uuid.uuid4().hex
        self.input_text = self.secret + ("x" * 524288)

    def tearDown(self) -> None:
        _cleanup_temp_dir(self.folder, self.temp_base)

    def _detail(self, result: wsl_transport.WslClientResult, seconds: float) -> str:
        return f" | last fixture: {json.dumps(dataclasses.asdict(result))} seconds={seconds:.2f}"

    def test_duplex_concurrent_pipes_and_secret_non_leakage(self) -> None:
        # Maps to HarnessProcess.Tests.ps1: duplex 262KB stdout/stderr + 512KB stdin.
        start = _new_fixture_start("duplex")
        result, out, err, elapsed = _invoke_captured_fixture(start, self.input_text, 30.0)
        detail = self._detail(result, elapsed)
        self.assertEqual(result.exit_code, 0, f"Concurrent pipe/slow-input fixture failed.{detail}")
        self.assertFalse(result.timed_out, f"Duplex fixture timed out.{detail}")
        self.assertFalse(result.input_failed, f"Duplex fixture failed writing stdin.{detail}")
        self.assertTrue(result.output_drained, f"Duplex fixture did not drain output.{detail}")
        expected_bytes = len(self.input_text.encode("utf-8"))
        self.assertEqual(
            out,
            ("O" * 262144) + f"\nSTDOUT_END\nINPUT_BYTES={expected_bytes}\n",
            f"Stdout was lost, duplicated or changed.{detail}",
        )
        self.assertEqual(
            err,
            ("E" * 262144) + "\nSTDERR_END\n",
            f"Stderr was lost, duplicated or changed.{detail}",
        )
        combined = out + err + " ".join(start.arguments) + json.dumps(dataclasses.asdict(result))
        self.assertNotIn(self.secret, combined, "Input secret escaped into output, arguments or receipt.")

    def test_delay_timeout_kills_owned_client(self) -> None:
        # Maps to HarnessProcess.Tests.ps1: delay fixture with 0.4s deadline.
        start = _new_fixture_start("delay")
        result, _out, _err, elapsed = _invoke_captured_fixture(start, self.input_text, 0.4)
        detail = self._detail(result, elapsed)
        self.assertTrue(result.timed_out, f"Blocked input/process did not respect its deadline.{detail}")
        self.assertFalse(result.output_drained, f"Timed-out process reported output drained.{detail}")
        self.assertLess(elapsed, 2.0, f"Timed-out process exceeded 2s bound.{detail}")
        # Wait briefly for OS process table teardown after kill.
        kill_deadline = time.monotonic() + 1.0
        while _is_pid_alive(result.client_pid) and time.monotonic() < kill_deadline:
            time.sleep(0.05)
        self.assertFalse(_is_pid_alive(result.client_pid), f"Owned timed-out client remains live.{detail}")

    def test_inherited_pipe_respects_drain_deadline_and_leaves_descendant(self) -> None:
        # Maps to HarnessProcess.Tests.ps1: inherited_pipe drain deadline + descendant untouched.
        pid_file = self.folder / "child.pid"
        child_pid = 0
        try:
            result, out, _err, elapsed = _invoke_captured_fixture(
                _new_fixture_start("inherited_pipe", (str(pid_file),)),
                "",
                8.0,
            )
            detail = self._detail(result, elapsed)
            self.assertEqual(result.exit_code, 0, f"Inherited pipe parent exit mismatch.{detail}")
            self.assertTrue(
                result.timed_out,
                f"An inherited pipe handle bypassed the drain deadline (warm-up start {self.cold_start_seconds:.1f}s)."
                f"{detail}",
            )
            self.assertFalse(result.output_drained, f"Inherited pipe falsely reported drained.{detail}")
            self.assertLess(elapsed, 13.0, f"Inherited pipe drain deadline bypassed.{detail}")
            self.assertEqual(out, "PARENT_END\n", f"Parent output was not preserved before drain timeout.{detail}")
            child_pid = int(pid_file.read_text(encoding="utf-8").strip())
            self.assertTrue(
                _is_pid_alive(child_pid),
                f"Client ownership killed an unrelated descendant tree (pid={child_pid}).",
            )
        finally:
            if child_pid > 0:
                _stop_pid_tree(child_pid)

    def test_exit7_and_early7_distinction(self) -> None:
        # Maps to HarnessProcess.Tests.ps1: exit7 and early7 fixtures.
        result, out, _err, elapsed = _invoke_captured_fixture(_new_fixture_start("exit7"), self.secret, 15.0)
        detail = self._detail(result, elapsed)
        self.assertEqual(result.exit_code, 7, f"Native failure exit code changed.{detail}")
        self.assertFalse(result.timed_out, f"exit7 timed out.{detail}")
        self.assertTrue(result.output_drained, f"exit7 did not drain output.{detail}")
        self.assertEqual(out, "EXPECTED_FAILURE\n")
        self.assertNotIn(self.secret, json.dumps(dataclasses.asdict(result)) + out)

        result, out, _err, elapsed = _invoke_captured_fixture(_new_fixture_start("early7"), self.input_text, 15.0)
        detail = self._detail(result, elapsed)
        self.assertEqual(result.exit_code, 7, f"Early native failure exit changed.{detail}")
        self.assertTrue(result.input_failed, f"Early native failure lost input_failed.{detail}")
        self.assertTrue(result.output_drained, f"Early native failure lost output_drained.{detail}")
        self.assertFalse(result.timed_out, f"Early native failure timed out.{detail}")

    def test_invoke_wsl_return_exit_code_and_default_failure_secret_safety(self) -> None:
        # Maps to HarnessProcess.Tests.ps1: Invoke-HarnessWsl -ReturnExitCode on exit7/early7 and default throw.
        noop_running = lambda *_a, **_kw: None  # noqa: E731
        with mock.patch.object(wsl_transport, "new_wsl_start_info", lambda *_a, **_kw: _new_fixture_start("exit7")):
            code = wsl_transport.invoke_wsl(
                self.secret,
                return_exit_code=True,
                timeout_seconds=30,
                running_checker=noop_running,
            )
        self.assertEqual(code, 7, "return_exit_code no longer preserves a native failure.")

        with mock.patch.object(wsl_transport, "new_wsl_start_info", lambda *_a, **_kw: _new_fixture_start("early7")):
            code = wsl_transport.invoke_wsl(
                self.input_text,
                return_exit_code=True,
                timeout_seconds=30,
                running_checker=noop_running,
            )
        self.assertEqual(code, 7, "An early input rejection replaced the original nonzero native exit.")

        with (
            mock.patch.object(wsl_transport, "new_wsl_start_info", lambda *_a, **_kw: _new_fixture_start("exit7")),
            self.assertRaises(wsl_transport.WslTransportError) as ctx,
        ):
            wsl_transport.invoke_wsl(self.secret, timeout_seconds=30, running_checker=noop_running)
        message = str(ctx.exception)
        self.assertRegex(message, r"exit 7", "Default failure behavior changed.")
        self.assertNotIn(self.secret, message, "Secret leaked in default failure diagnostic.")

    def test_cleanup_grace_budget_math_and_insufficient_deadline(self) -> None:
        # Maps to HarnessProcess.Tests.ps1: cleanup_grace 15/40 and insufficient total deadline error.
        noop_running = lambda *_a, **_kw: None  # noqa: E731
        for grace in (15, 40):
            captured: dict[str, Any] = {}

            def fake_start_info(args: list[str], **_kw: Any) -> wsl_transport.WslStartInfo:
                return wsl_transport.WslStartInfo(executable="wsl.exe", arguments=tuple(args))

            def fake_client(
                start_info: wsl_transport.WslStartInfo,
                input_text: str = "",
                *,
                timeout_seconds: float = 60.0,
                _cap: dict[str, Any] = captured,
                **_kw: Any,
            ) -> wsl_transport.WslClientResult:
                _cap["arguments"] = list(start_info.arguments)
                _cap["total"] = timeout_seconds
                return wsl_transport.WslClientResult(
                    exit_code=0,
                    output="",
                    stderr="",
                    timed_out=False,
                    input_failed=False,
                    output_drained=True,
                    client_pid=0,
                    client_exited=True,
                )

            with mock.patch.object(wsl_transport, "new_wsl_start_info", fake_start_info):
                code = wsl_transport.invoke_wsl(
                    "true",
                    return_exit_code=True,
                    timeout_seconds=60,
                    cleanup_grace_seconds=grace,
                    running_checker=noop_running,
                    client_runner=fake_client,
                )
            args = captured["arguments"]
            total = captured["total"]
            guest_seconds = int(args[6].removesuffix("s"))
            self.assertEqual(code, 0)
            self.assertEqual(args[5], f"--kill-after={grace}s")
            self.assertGreater(guest_seconds, 0)
            self.assertLessEqual(guest_seconds + grace + 5, total)
            self.assertLessEqual(total, 60.0)

        def fail_start(*_a: Any, **_kw: Any) -> wsl_transport.WslStartInfo:
            raise AssertionError("A guest was launched without its cleanup reserve.")

        with (
            mock.patch.object(wsl_transport, "new_wsl_start_info", fail_start),
            self.assertRaises(wsl_transport.WslTransportError) as ctx,
        ):
            wsl_transport.invoke_wsl(
                "true",
                timeout_seconds=30,
                cleanup_grace_seconds=40,
                running_checker=noop_running,
            )
        self.assertIn("Insufficient total deadline", str(ctx.exception))


if __name__ == "__main__":
    unittest.main()
