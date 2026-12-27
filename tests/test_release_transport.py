"""Unit tests for native release transport using tests/fixtures/harness_client.py.

Python migration of tests/ReleaseTransport.Tests.ps1 covering:
- JSON/argv with spaces and quotes + 262 KB stderr separation + exit 0
- Stdin 512 KB SQL + secret non-leakage in transport args, stdout, stderr
- Duplex combined log to file: exact bytes, no UTF-8 BOM, CreateNew collision refuses without starting process
- unicode_stdout and unicode_stderr supplementary scalar across 8191-char boundary with barrier writer
  confirming no incomplete scalar/surrogate and no corrupted Unicode
- early7 vs exit124 vs GNU wrapper exit125/126/127
- Early input rejection (early7) + secret non-leakage
- invoke_local_shell exit int, stream separation, secret non-leakage
- delay timeout bound (<2s)
- partial_delay preserves output before timeout
- wait_local_condition loop budget cap & restore caller state
- inherited_pipe drain timeout leaves descendant alive (cleaned up in finally)
- Expired total step budget starts no new call & no loop deadline leak
"""

from __future__ import annotations

import ctypes
import hashlib
import io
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
import uuid
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[1]
RELEASE_DIR = REPO_ROOT / "eng" / "release"
ENG_DIR = REPO_ROOT / "eng"
FIXTURE = Path(__file__).resolve().parent / "fixtures" / "harness_client.py"
for _path in (str(RELEASE_DIR), str(ENG_DIR)):
    if _path not in sys.path:
        sys.path.insert(0, _path)

import release_common as rc  # noqa: E402
import wsl_transport  # noqa: E402

CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
CREATE_NEW_PROCESS_GROUP: int = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0) if os.name == "nt" else 0
PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
STILL_ACTIVE = 259


def _remove_readonly(func: Any, path: str, _exc: BaseException) -> None:
    os.chmod(path, stat.S_IWRITE)
    func(path)


def _sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest().lower()


def _is_pid_alive(pid: int) -> bool:
    if os.name == "nt":
        from ctypes import wintypes

        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
        kernel32.OpenProcess.restype = wintypes.HANDLE
        kernel32.GetExitCodeProcess.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.DWORD)]
        kernel32.GetExitCodeProcess.restype = wintypes.BOOL
        kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
        kernel32.CloseHandle.restype = wintypes.BOOL
        handle = kernel32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, pid)
        if not handle:
            return False
        try:
            code = wintypes.DWORD(0)
            if not kernel32.GetExitCodeProcess(handle, ctypes.byref(code)):
                return False
            return int(code.value) == STILL_ACTIVE
        finally:
            kernel32.CloseHandle(handle)
    try:
        os.kill(pid, 0)
        return True
    except ProcessLookupError:
        return False
    except PermissionError:
        return True


def _kill_pid(pid: int) -> None:
    if os.name == "nt":
        subprocess.run(
            ["taskkill", "/PID", str(pid), "/F"],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            stdin=subprocess.DEVNULL,
            timeout=10,
            creationflags=CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP,
            check=False,
        )
    else:
        try:
            os.kill(pid, signal.SIGKILL)
        except OSError:
            pass


class _BoundaryWriter:
    """Barrier/recorder wrapping a UTF-8 writer around the real incremental pipe decoder."""

    def __init__(self, inner: Any, side: str, target: str, signal_path: Path, ack_path: Path, events: list[str]) -> None:
        self._inner = inner
        self._side = side
        self._target = target
        self._signal = signal_path
        self._ack = ack_path
        self._events = events
        self._prefix = "A" if target == "stdout" else "B"
        self._seen = 0
        self._signalled = False
        self.saw_incomplete_scalar = False

    def write(self, value: str) -> int:
        has_surrogate = any(0xD800 <= ord(ch) <= 0xDFFF for ch in value)
        self.saw_incomplete_scalar |= has_surrogate
        self._events.append(f"{self._side}:{len(value)}:{has_surrogate}")
        self._inner.write(value)
        if self._side != self._target or self._signalled:
            return len(value)
        self._seen += value.count(self._prefix)
        if self._seen < 8191:
            return len(value)
        self._signalled = True
        self._signal.write_text("ready", encoding="utf-8")
        deadline = time.monotonic() + 2.0
        while not self._ack.exists() and time.monotonic() < deadline:
            time.sleep(0.001)
        if not self._ack.exists():
            raise OSError("Native Unicode barrier did not acknowledge")
        time.sleep(0.05)
        return len(value)

    def flush(self) -> None:
        self._inner.flush()


class _TransportHarness:
    """Replaces only wsl.exe start-info construction; runs real harness_client.py child I/O."""

    def __init__(self) -> None:
        self.mode = "json_stderr"
        self.deadline = 0.0
        self.extra: list[str] = []
        self.native_starts = 0
        self.last_transport_arguments: list[str] = []
        self.last_client_budget = 0.0
        self.boundary_events: list[str] = []
        self.boundary_out: _BoundaryWriter | None = None
        self.boundary_err: _BoundaryWriter | None = None
        self._orig_start_info = wsl_transport.new_wsl_start_info

    def new_start_info(
        self,
        arguments: Any,
        *,
        unicode_output: bool = False,
        wsl_exe: str | None = None,  # noqa: ARG002
    ) -> wsl_transport.WslStartInfo:
        args = [str(a) for a in arguments]
        self.native_starts += 1
        self.last_transport_arguments = args
        if "docker" in args:
            docker_at = args.index("docker")
            first = docker_at + 3
            if args[first - 1] != "unix:///var/run/docker.sock":
                raise AssertionError(f"Explicit local socket missing: {args}")
            forward = args[first:]
        else:
            if args[-1] != "-s" or "bash" not in args or "timeout" not in args:
                raise AssertionError(f"Unexpected shell transport: {args}")
            forward = []
        return wsl_transport.WslStartInfo(
            executable=sys.executable,
            arguments=("-I", "-B", str(FIXTURE), self.mode, *self.extra, *forward),
            unicode_output=unicode_output,
        )

    def client_runner(
        self,
        start_info: wsl_transport.WslStartInfo,
        input_text: str = "",
        *,
        timeout_seconds: float = 60.0,
        capture_output: bool = False,
        stdout_writer: Any = None,
        stderr_writer: Any = None,
    ) -> wsl_transport.WslClientResult:
        self.last_client_budget = timeout_seconds
        effective_timeout = min(timeout_seconds, self.deadline) if self.deadline > 0 else timeout_seconds
        if self.mode in ("unicode_stdout", "unicode_stderr"):
            target = self.mode.removeprefix("unicode_")
            self.boundary_events = []
            sig_path, ack_path = Path(self.extra[0]), Path(self.extra[1])
            self.boundary_out = _BoundaryWriter(stdout_writer, "stdout", target, sig_path, ack_path, self.boundary_events)
            self.boundary_err = _BoundaryWriter(stderr_writer, "stderr", target, sig_path, ack_path, self.boundary_events)
            stdout_writer = self.boundary_out
            stderr_writer = self.boundary_err
        return wsl_transport.invoke_wsl_client(
            start_info,
            input_text=input_text,
            timeout_seconds=effective_timeout,
            capture_output=capture_output,
            stdout_writer=stdout_writer,
            stderr_writer=stderr_writer,
        )

    def make_session(self) -> rc.ReleaseSession:
        return rc.ReleaseSession(
            repo_root=REPO_ROOT,
            wsl_client_runner=self.client_runner,
            wsl_running_checker=lambda _d, **_kw: None,
        )


class ReleaseTransportTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp_base = Path(tempfile.gettempdir()).resolve()
        self.folder = Path(tempfile.mkdtemp(prefix="pc-transport-")).resolve()
        self.assertTrue(self.folder.is_relative_to(self._temp_base))
        self.harness = _TransportHarness()
        self._orig_new_start_info = wsl_transport.new_wsl_start_info
        wsl_transport.new_wsl_start_info = self.harness.new_start_info

    def tearDown(self) -> None:
        wsl_transport.new_wsl_start_info = self._orig_new_start_info
        resolved = self.folder.resolve()
        self.assertTrue(resolved.is_relative_to(self._temp_base))
        if resolved.exists():
            shutil.rmtree(resolved, onexc=_remove_readonly)

    def test_json_argv_stdin_secret_and_duplex_combined_log(self) -> None:
        """JSON/argv quoting + 262KB stderr separation, 512KB stdin secret, duplex log + CreateNew refusal."""
        sess = self.harness.make_session()
        err_buf = io.StringIO()
        with redirect_stderr(err_buf):
            data = rc.invoke_local_docker_json(sess, "image", "inspect", 'name with spaces,"quotes"', "--format", "{{json .Config.Labels}}")
            self.assertTrue(data["ok"])
            self.assertEqual(len(data["values"]), 10000)
            self.assertEqual(data["argv"][2], 'name with spaces,"quotes"')
            self.assertEqual(err_buf.getvalue(), ("E" * 262144) + "\nJSON_STDERR_END\n")

            secret = uuid.uuid4().hex
            sql = secret + ("x" * 524288)
            lines = rc.invoke_local_docker_input(sess, sql, ["exec", "-i", "owned-id", "psql", "-F", "|"])
            text = "\n".join(lines)
            state = json.loads(text)
            self.assertEqual(state["inputBytes"], len(sql.encode("utf-8")))
            self.assertEqual(state["argv"][1], "-i")
            self.assertEqual(state["argv"][-1], "|")
            self.assertNotIn(secret, " ".join(self.harness.last_transport_arguments) + text + err_buf.getvalue())

        # Duplex combined log exact bytes, no BOM, CreateNew collision refuses without starting a process.
        self.harness.mode = "duplex"
        combined = self.folder / "combined.log"
        code = rc.invoke_local_docker_to_file(sess, combined, "run", "fixture")
        self.assertEqual(code, 0)
        raw = combined.read_bytes()
        log_text = raw.decode("utf-8")
        markers = ("\nSTDOUT_END\n", "\nSTDERR_END\n", "INPUT_BYTES=0\n")
        payload_only = log_text
        for marker in markers:
            self.assertEqual(len(re.findall(re.escape(marker), log_text)), 1)
            payload_only = payload_only.replace(marker, "")
        self.assertEqual(len(payload_only.replace("E", "")), 262144)
        self.assertEqual(len(payload_only.replace("O", "")), 262144)
        self.assertRegex(payload_only, r"^[OE]+$")
        expected_len = 524288 + len("".join(markers).encode("utf-8"))
        self.assertEqual(len(raw), expected_len)
        self.assertFalse(raw.startswith(b"\xef\xbb\xbf"))

        before_hash = _sha256(combined)
        starts = self.harness.native_starts
        with self.assertRaises((rc.ReleaseError, FileExistsError)):
            rc.invoke_local_docker_to_file(sess, combined, "run", "fixture")
        self.assertEqual(self.harness.native_starts, starts)
        self.assertEqual(_sha256(combined), before_hash)

    def test_unicode_boundary_stdout_and_stderr(self) -> None:
        """unicode_stdout and unicode_stderr across 8191-char boundary with barrier writer."""
        sess = self.harness.make_session()
        for target in ("stdout", "stderr"):
            with self.subTest(target=target):
                self.harness.mode = f"unicode_{target}"
                sig = self.folder / f"{target}.signal"
                ack = self.folder / f"{target}.ack"
                self.harness.extra = [str(sig), str(ack)]
                log_path = self.folder / f"{self.harness.mode}.log"
                code = rc.invoke_local_docker_to_file(sess, log_path, "run", "fixture")
                text = log_path.read_bytes().decode("utf-8", errors="strict")
                prefix = "A" if target == "stdout" else "B"
                self.assertEqual(code, 0)
                self.assertNotIn("\ufffd", text)
                self.assertTrue(text.startswith(prefix * 8191))
                self.assertIn("\U0001f600", text)
                self.assertIn("BETWEEN_OTHER\n", text)
                self.assertIn("TARGET_END\n", text)
                self.assertLess(text.index("\U0001f600"), text.index("TARGET_END\n"))
                self.assertEqual(len(text), 8191 + len("BETWEEN_OTHER\n\U0001f600TARGET_END\n"))
                assert self.harness.boundary_out is not None and self.harness.boundary_err is not None
                self.assertFalse(self.harness.boundary_out.saw_incomplete_scalar)
                self.assertFalse(self.harness.boundary_err.saw_incomplete_scalar)
        self.harness.extra = []

    def test_exit_codes_early_rejection_and_local_shell(self) -> None:
        """early7, exit124, GNU wrapper exit125/126/127, early input rejection, and invoke_local_shell."""
        sess = self.harness.make_session()
        self.harness.mode = "early7"
        self.assertFalse(rc.test_local_docker(sess, "container", "inspect", "absent"))

        self.harness.mode = "exit124"
        with self.assertRaisesRegex(rc.ReleaseError, "deadline"):
            rc.test_local_docker(sess, "container", "inspect", "unknown")

        for wrapper_code in (125, 126, 127):
            with self.subTest(wrapper_code=wrapper_code):
                self.harness.mode = f"exit{wrapper_code}"
                with self.assertRaisesRegex(rc.ReleaseError, "transport"):
                    rc.assert_docker_names_free(sess, containers=["unknown"])

        # Early input rejection (early7) with 512 KB stdin secret does not leak secret.
        self.harness.mode = "early7"
        secret = uuid.uuid4().hex
        sql = secret + ("x" * 524288)
        err_buf = io.StringIO()
        with redirect_stderr(err_buf):
            with self.assertRaisesRegex(rc.ReleaseError, "transport") as rej:
                rc.invoke_local_docker_input(sess, sql, ["exec", "-i", "owned-id", "psql"])
        self.assertIn("exit 7", str(rej.exception))
        self.assertNotIn(secret, str(rej.exception) + err_buf.getvalue())

        # invoke_local_shell returns int exit code, separates stdout/stderr, hides secret script from argv/output.
        self.harness.mode = "duplex"
        shell_out = io.StringIO()
        shell_err = io.StringIO()
        with redirect_stdout(shell_out), redirect_stderr(shell_err):
            shell_code = rc.invoke_local_shell(sess, secret)
        self.assertIs(type(shell_code), int)
        self.assertEqual(shell_code, 0)
        self.assertIn("STDOUT_END\n", shell_out.getvalue())
        self.assertIn("STDERR_END\n", shell_err.getvalue())
        self.assertNotIn(
            secret,
            " ".join(self.harness.last_transport_arguments) + shell_out.getvalue() + shell_err.getvalue(),
        )

    def test_timeouts_partial_output_loop_budget_inherited_pipe_and_expired_step(self) -> None:
        """delay, partial_delay, wait_local_condition cap, inherited_pipe descendant alive, expired step budget."""
        sess = self.harness.make_session()
        err_sink = io.StringIO()

        with redirect_stderr(err_sink):
            # delay timeout bound
            self.harness.mode = "delay"
            self.harness.deadline = 0.4
            started = time.monotonic()
            with self.assertRaisesRegex(wsl_transport.WslTransportError, "unconfirmed"):
                rc.test_local_docker(sess, "container", "inspect", "unknown")
            self.assertLess(time.monotonic() - started, 2.0)

            # partial_delay preserves output before timeout
            self.harness.mode = "partial_delay"
            self.harness.deadline = 2.0
            partial = self.folder / "partial.log"
            with self.assertRaisesRegex(wsl_transport.WslTransportError, "unconfirmed"):
                rc.invoke_local_docker_to_file(sess, partial, "run", "fixture")
            partial_text = partial.read_text(encoding="utf-8")
            self.assertIn("OUT_BEFORE_TIMEOUT\n", partial_text)
            self.assertIn("ERR_BEFORE_TIMEOUT\n", partial_text)

            # wait_local_condition loop budget cap & restore caller state
            self.harness.mode = "delay"
            self.harness.deadline = 0.4
            started = time.monotonic()
            with self.assertRaisesRegex(wsl_transport.WslTransportError, "unconfirmed"):
                rc.wait_local_condition(
                    sess,
                    lambda: rc.test_local_docker(sess, "container", "inspect", "unknown"),
                    attempts=10,
                    delay_seconds=0,
                    message="fixture wait",
                )
            self.assertLessEqual(self.harness.last_client_budget, 10.0)
            self.assertLess(time.monotonic() - started, 2.0)
            self.assertIsNone(sess.loop_budget)

            # inherited_pipe drain timeout leaves descendant alive
            self.harness.mode = "inherited_pipe"
            self.harness.deadline = 4.0
            pid_file = self.folder / "retained.pid"
            self.harness.extra = [str(pid_file)]
            started = time.monotonic()
            with self.assertRaisesRegex(wsl_transport.WslTransportError, "unconfirmed"):
                rc.test_local_docker(sess, "container", "inspect", "unknown")
            self.assertLess(time.monotonic() - started, 10.0)
            wait_by = time.monotonic() + 10.0
            while not pid_file.exists() and time.monotonic() < wait_by:
                time.sleep(0.025)
            self.assertTrue(pid_file.exists(), "Descendant pid file did not appear")
            child_pid = int(pid_file.read_text(encoding="utf-8").strip())
            try:
                self.assertTrue(_is_pid_alive(child_pid), "A descendant tree was killed.")
            finally:
                _kill_pid(child_pid)

            # Expired total step budget starts no new call & no loop deadline leak.
            self.harness.extra = []
            self.harness.deadline = 0.0
            self.harness.mode = "early7"
            old_seconds = sess.step_seconds
            old_started = sess.step_started_monotonic
            try:
                sess.step_seconds = 0.01  # type: ignore[assignment]
                sess.step_started_monotonic = time.monotonic() - 0.05
                starts = self.harness.native_starts
                with self.assertRaisesRegex(rc.ReleaseTimeoutError, "deadline"):
                    rc.test_local_docker(sess, "container", "inspect", "unknown")
                self.assertEqual(self.harness.native_starts, starts)
            finally:
                sess.step_seconds = old_seconds
                sess.step_started_monotonic = old_started
            self.assertIsNone(sess.loop_budget)


if __name__ == "__main__":
    unittest.main()
