"""Shared text-only WSL transport (Python equivalent of eng/Wsl.Transport.ps1).

No Git, cache, path helpers, or binary restore. Only owns the launched wsl.exe
client process handle; never kills wslhost/conhost descendants as a tree.
"""

from __future__ import annotations

import argparse
import codecs
import json
import math
import os
import queue
import re
import shutil
import subprocess
import sys
import threading
import time
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from typing import Any, TextIO

CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
DEFAULT_WSL_DISTRIBUTION = "Ubuntu-24.04"
WSL_DISTRIBUTION_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.-]*$")


class WslTransportError(RuntimeError):
    """Raised when WSL transport validation, execution, or cleanup fails."""


@dataclass(frozen=True)
class WslStartInfo:
    """Process launch specification for wsl.exe."""

    executable: str
    arguments: tuple[str, ...]
    unicode_output: bool = False


@dataclass(frozen=True)
class WslClientResult:
    """Outcome of a single owned wsl.exe client invocation."""

    exit_code: int | None
    output: str
    stderr: str
    timed_out: bool
    input_failed: bool
    output_drained: bool
    client_pid: int | None
    client_exited: bool


def validate_wsl_distribution(name: str) -> str:
    """Validate that a WSL distribution name matches the harness pattern."""
    if not WSL_DISTRIBUTION_RE.fullmatch(name):
        raise WslTransportError(f"Invalid WSL distribution name: {name!r}")
    return name


def new_wsl_start_info(
    arguments: Sequence[str],
    *,
    unicode_output: bool = False,
    wsl_exe: str | None = None,
) -> WslStartInfo:
    """Build a WslStartInfo targeting wsl.exe with explicit arguments."""
    executable = wsl_exe or shutil.which("wsl.exe")
    if not executable:
        raise FileNotFoundError("Could not locate wsl.exe on PATH.")
    return WslStartInfo(
        executable=executable,
        arguments=tuple(str(arg) for arg in arguments),
        unicode_output=unicode_output,
    )


def _read_stream_to_queue(
    stream: Any,
    side: str,
    encoding: str,
    out_queue: queue.Queue[tuple[str, str | None]],
) -> None:
    decoder = codecs.getincrementaldecoder(encoding)(errors="replace")
    try:
        while True:
            chunk = stream.read1(8192) if hasattr(stream, "read1") else stream.read(8192)
            if not chunk:
                tail = decoder.decode(b"", final=True)
                if tail:
                    out_queue.put((side, tail))
                break
            text = decoder.decode(chunk, final=False)
            if text:
                out_queue.put((side, text))
    except OSError:
        tail = decoder.decode(b"", final=True)
        if tail:
            out_queue.put((side, tail))
    finally:
        out_queue.put((side, None))


def _write_stdin(
    stream: Any,
    payload: bytes,
    status: dict[str, bool],
) -> None:
    try:
        if payload:
            stream.write(payload)
            stream.flush()
    except OSError:
        status["failed"] = True
    finally:
        try:
            stream.close()
        except OSError:
            pass
        status["closed"] = True


def invoke_wsl_client(
    start_info: WslStartInfo,
    input_text: str = "",
    *,
    timeout_seconds: float = 60.0,
    capture_output: bool = False,
    stdout_writer: TextIO | None = None,
    stderr_writer: TextIO | None = None,
    popen_factory: Callable[..., Any] | None = None,
) -> WslClientResult:
    """Run one owned wsl.exe client, draining both pipes before closing them.

    Never closes a pipe while its reader or writer thread is still alive.
    """
    factory = popen_factory or subprocess.Popen
    popen_kwargs: dict[str, Any] = {
        "stdin": subprocess.PIPE,
        "stdout": subprocess.PIPE,
        "stderr": subprocess.PIPE,
        "shell": False,
    }
    if CREATE_NO_WINDOW:
        popen_kwargs["creationflags"] = CREATE_NO_WINDOW

    proc = factory([start_info.executable, *start_info.arguments], **popen_kwargs)
    if proc is None:
        raise WslTransportError("Could not start the owned WSL client.")

    deadline = time.monotonic() + timeout_seconds
    stdout_encoding = "utf-16-le" if start_info.unicode_output else "utf-8"
    out_queue: queue.Queue[tuple[str, str | None]] = queue.Queue()
    stdin_status: dict[str, bool] = {"failed": False, "closed": False}

    stdout_thread = threading.Thread(
        target=_read_stream_to_queue,
        args=(proc.stdout, "stdout", stdout_encoding, out_queue),
        daemon=True,
    )
    stderr_thread = threading.Thread(
        target=_read_stream_to_queue,
        args=(proc.stderr, "stderr", "utf-8", out_queue),
        daemon=True,
    )
    stdin_thread = threading.Thread(
        target=_write_stdin,
        args=(proc.stdin, input_text.encode("utf-8"), stdin_status),
        daemon=True,
    )

    stdout_parts: list[str] = []
    stderr_parts: list[str] = []
    stdout_done = False
    stderr_done = False
    timed_out = False

    def handle_chunk(side: str, chunk: str | None) -> None:
        nonlocal stdout_done, stderr_done
        if chunk is None:
            if side == "stdout":
                stdout_done = True
            else:
                stderr_done = True
            return
        if side == "stdout":
            if capture_output:
                stdout_parts.append(chunk)
            if stdout_writer is not None:
                stdout_writer.write(chunk)
            elif not capture_output:
                sys.stdout.write(chunk)
                sys.stdout.flush()
        else:
            if capture_output:
                stderr_parts.append(chunk)
            if stderr_writer is not None:
                stderr_writer.write(chunk)
            elif not capture_output:
                sys.stderr.write(chunk)
                sys.stderr.flush()

    try:
        stdout_thread.start()
        stderr_thread.start()
        stdin_thread.start()

        while True:
            while True:
                try:
                    side, chunk = out_queue.get_nowait()
                except queue.Empty:
                    break
                handle_chunk(side, chunk)

            exited = proc.poll() is not None
            if exited and stdout_done and stderr_done and stdin_status["closed"]:
                break
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                while True:
                    try:
                        side, chunk = out_queue.get_nowait()
                    except queue.Empty:
                        break
                    handle_chunk(side, chunk)
                timed_out = True
                break
            try:
                side, chunk = out_queue.get(timeout=min(0.05, max(0.005, remaining)))
                handle_chunk(side, chunk)
            except queue.Empty:
                pass

        exit_code = proc.poll()
        return WslClientResult(
            exit_code=exit_code,
            output="".join(stdout_parts),
            stderr="".join(stderr_parts),
            timed_out=timed_out,
            input_failed=stdin_status["failed"],
            output_drained=stdout_done and stderr_done,
            client_pid=getattr(proc, "pid", None),
            client_exited=exit_code is not None,
        )
    finally:
        if proc.poll() is None:
            try:
                proc.kill()
            except OSError:
                sys.stderr.write(f"Owned WSL client {getattr(proc, 'pid', '?')} could not be stopped.\n")
            sys.stderr.write(
                f"WSL client {getattr(proc, 'pid', '?')} did not finish normally. "
                "Windows descendants and Linux resources may remain; cleanup is unconfirmed.\n"
            )
            try:
                proc.wait(timeout=2.0)
            except (subprocess.TimeoutExpired, OSError):
                pass

        join_deadline = time.monotonic() + 1.0
        for thread, stream in (
            (stdout_thread, proc.stdout),
            (stderr_thread, proc.stderr),
            (stdin_thread, proc.stdin),
        ):
            if thread.is_alive():
                thread.join(timeout=max(0.0, join_deadline - time.monotonic()))
            if not thread.is_alive() and stream is not None:
                try:
                    stream.close()
                except OSError:
                    pass


def assert_wsl_transport_completion(result: WslClientResult, timeout_seconds: float) -> int:
    """Validate that a WSL client finished cleanly with drained pipes and consumed stdin."""
    if result.timed_out or not result.output_drained:
        raise WslTransportError(
            f"WSL client {result.client_pid} did not complete input/process/output within {timeout_seconds}s. "
            "Windows descendants and Linux resources may remain; cleanup is unconfirmed."
        )
    if result.input_failed and result.exit_code == 0:
        raise WslTransportError(
            f"WSL client {result.client_pid} did not consume its input; a zero exit is not accepted."
        )
    if result.input_failed:
        sys.stderr.write(
            f"WSL client {result.client_pid} exited {result.exit_code} before consuming its input; "
            "guest cleanup is unconfirmed.\n"
        )
    if result.exit_code is None:
        raise WslTransportError(f"WSL client {result.client_pid} returned no exit code.")
    return int(result.exit_code)


def assert_wsl_running(
    wsl_distribution: str,
    *,
    timeout_seconds: float = 60.0,
    client_runner: Callable[..., WslClientResult] | None = None,
    wsl_exe: str | None = None,
) -> None:
    """Assert the target WSL distribution is already running without starting it."""
    validate_wsl_distribution(wsl_distribution)
    bounded_timeout = min(60.0, timeout_seconds)
    run_client = client_runner or invoke_wsl_client
    start_info = new_wsl_start_info(["--list", "--running", "--quiet"], unicode_output=True, wsl_exe=wsl_exe)
    result = run_client(start_info, timeout_seconds=bounded_timeout, capture_output=True)
    if result.timed_out or not result.output_drained or result.input_failed or result.exit_code != 0:
        raise WslTransportError(
            "Could not inspect running WSL distributions within its bound. "
            "Check wsl.exe --list --running --quiet before retrying."
        )
    names = {line.replace("\x00", "").lstrip("\ufeff").strip().casefold() for line in result.output.splitlines()}
    if wsl_distribution.casefold() not in names:
        raise WslTransportError(f"WSL distribution '{wsl_distribution}' must already be running; helpers never start it.")


def build_wsl_invocation(
    script: str,
    *,
    wsl_distribution: str = DEFAULT_WSL_DISTRIBUTION,
    timeout_seconds: int = 1800,
    cleanup_grace_seconds: int = 15,
    elapsed_seconds: float = 0.0,
) -> tuple[list[str], str, float]:
    """Compute the wsl.exe arguments, stdin script text, and remaining timeout."""
    validate_wsl_distribution(wsl_distribution)
    if not (26 <= timeout_seconds <= 86400):
        raise ValueError("timeout_seconds must be between 26 and 86400.")
    if not (15 <= cleanup_grace_seconds <= 300):
        raise ValueError("cleanup_grace_seconds must be between 15 and 300.")
    remaining = timeout_seconds - elapsed_seconds
    cleanup_and_drain = cleanup_grace_seconds + 5
    if remaining < (cleanup_and_drain + 1):
        raise WslTransportError("Insufficient total deadline remains for guest execution, cleanup and drain.")
    guest_seconds = math.floor(remaining) - cleanup_and_drain
    wsl_args = [
        "-d",
        wsl_distribution,
        "--exec",
        "timeout",
        "--signal=TERM",
        f"--kill-after={cleanup_grace_seconds}s",
        f"{guest_seconds}s",
        "bash",
        "-s",
    ]
    local_engine = "unset DOCKER_CONTEXT; export DOCKER_HOST=unix:///var/run/docker.sock\n"
    normalized = (local_engine + script.replace("\r\n", "\n")).rstrip() + "\n# end of script\n"
    return wsl_args, normalized, remaining


def invoke_wsl(
    script: str,
    *,
    return_exit_code: bool = False,
    wsl_distribution: str = DEFAULT_WSL_DISTRIBUTION,
    timeout_seconds: int = 1800,
    cleanup_grace_seconds: int = 15,
    client_runner: Callable[..., WslClientResult] | None = None,
    running_checker: Callable[..., None] | None = None,
    wsl_exe: str | None = None,
) -> int:
    """Execute a Bash script via stdin inside an already-running WSL distribution."""
    started = time.monotonic()
    validate_wsl_distribution(wsl_distribution)
    if not (26 <= timeout_seconds <= 86400):
        raise ValueError("timeout_seconds must be between 26 and 86400.")
    if not (15 <= cleanup_grace_seconds <= 300):
        raise ValueError("cleanup_grace_seconds must be between 15 and 300.")
    check_running = running_checker or assert_wsl_running
    check_running(wsl_distribution, timeout_seconds=timeout_seconds, client_runner=client_runner, wsl_exe=wsl_exe)
    elapsed = time.monotonic() - started
    wsl_args, input_text, remaining = build_wsl_invocation(
        script,
        wsl_distribution=wsl_distribution,
        timeout_seconds=timeout_seconds,
        cleanup_grace_seconds=cleanup_grace_seconds,
        elapsed_seconds=elapsed,
    )
    run_client = client_runner or invoke_wsl_client
    start_info = new_wsl_start_info(wsl_args, wsl_exe=wsl_exe)
    result = run_client(start_info, input_text=input_text, timeout_seconds=remaining)
    exit_code = assert_wsl_transport_completion(result, timeout_seconds)
    if return_exit_code:
        return exit_code
    if exit_code != 0:
        raise WslTransportError(
            f"WSL command failed (exit {exit_code}); inspect resource cleanup evidence. Docker must already be running."
        )
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Shared text-only WSL transport helper.")
    parser.add_argument("--check-running", metavar="DISTRO", help="Verify a WSL distribution is already running.")
    parser.add_argument("--timeout-seconds", type=int, default=60, help="Bound for --check-running (max 60s).")
    parser.add_argument("--dry-run", action="store_true", help="Print the planned action without invoking wsl.exe.")
    parser.add_argument("--json", action="store_true", help="Emit machine-readable JSON output.")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    if not args.check_running:
        payload = {"module": "wsl_transport", "defaultDistribution": DEFAULT_WSL_DISTRIBUTION}
        if args.json:
            print(json.dumps(payload))
        else:
            print("Shared WSL transport module ready. Pass --check-running <distro> to probe.")
        return 0

    try:
        validate_wsl_distribution(args.check_running)
        if args.dry_run:
            payload = {
                "action": "check-running",
                "distribution": args.check_running,
                "timeoutSeconds": min(60, args.timeout_seconds),
                "dryRun": True,
            }
            if args.json:
                print(json.dumps(payload))
            else:
                print(f"Dry run: would verify WSL distribution '{args.check_running}' is running.")
            return 0
        assert_wsl_running(args.check_running, timeout_seconds=float(args.timeout_seconds))
        if args.json:
            print(json.dumps({"distribution": args.check_running, "running": True}))
        else:
            print(f"WSL distribution '{args.check_running}' is running.")
        return 0
    except FileNotFoundError as exc:
        print(str(exc), file=sys.stderr)
        return 4
    except WslTransportError as exc:
        print(str(exc), file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
