"""Step 2b: restore the fresh backup once into the isolated PostgreSQL container.

Python equivalent of eng/release/Restore-Backup.ps1. Streams the dump read-only
into pg_restore via wsl.exe docker exec -i with full process-tree kill on timeout.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import subprocess
import sys
import threading
import time
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from pathlib import Path
from typing import Any, BinaryIO

_RELEASE_DIR = Path(__file__).resolve().parent
if str(_RELEASE_DIR) not in sys.path:
    sys.path.insert(0, str(_RELEASE_DIR))

import release_common as rc  # noqa: E402

PUBLIC_ALLOWLIST: tuple[str, ...] = (
    "version",
    "backupSha256",
    "backupBytes",
    "destinationContainer",
    "destinationDatabase",
    "destinationNetwork",
    "destinationInternalNetwork",
    "destinationPersistentMounts",
    "destinationPublishedPorts",
    "restoreExitCode",
    "elapsedMilliseconds",
    "inputPipeFailed",
    "timedOut",
    "stdoutBytes",
    "stderrLineCount",
    "dataPolicy",
)


@dataclass(frozen=True)
class RestoreBackupPlan:
    context: rc.ReleaseContext
    timeout_seconds: int
    destination_container: str
    destination_network: str
    label: str
    private_proof: Path
    public_proof: Path
    steps: tuple[str, ...]


def plan_restore_backup(
    bundle: str | Path,
    *,
    timeout_seconds: int = 900,
    repo_root: Path | None = None,
) -> RestoreBackupPlan:
    if not (30 <= timeout_seconds <= 3600):
        raise rc.ReleaseError("TimeoutSeconds must be between 30 and 3600.")
    ctx = rc.get_release_context(bundle, repo_root=repo_root)
    container = f"{ctx.prefix}_restore_db"
    network = f"{ctx.prefix}_restore_net"
    label = f"restore-{ctx.bundle_name}"
    private_proof = ctx.private / "backup-restore.json"
    public_proof = ctx.bundle / "backup-restore.json"
    steps = (
        f"Refuse if {public_proof} or {private_proof} already exist",
        f"Read the dump path, SHA-256 and byte count from {ctx.private / 'backup-summary.json'} "
        "and re-hash the dump (read-only)",
        f"Verify {container} is read-only, labelled, on internal network {network}, "
        "has no mounts or published ports and no tables",
        f"Stream the dump into pg_restore --exit-on-error inside {container} "
        f"(local WSL engine, deadline {timeout_seconds} s)",
        "Write the allow-listed public proof and the raw private proof",
    )
    return RestoreBackupPlan(
        context=ctx,
        timeout_seconds=timeout_seconds,
        destination_container=container,
        destination_network=network,
        label=label,
        private_proof=private_proof,
        public_proof=public_proof,
        steps=steps,
    )


def _docker_cmd(session: rc.ReleaseSession, docker_args: Sequence[str]) -> list[str]:
    return [
        session.wsl_exe,
        "-d",
        session.wsl_distribution,
        "--exec",
        "docker",
        "--host",
        "unix:///var/run/docker.sock",
        *[str(a) for a in docker_args],
    ]


def _open_dump_read_shared(path: Path) -> BinaryIO:
    """Open backup dump read-only with FILE_SHARE_READ on Windows (no write/delete sharing)."""
    if os.name == "nt":
        import ctypes
        import msvcrt
        from ctypes import wintypes

        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel32.CreateFileW.argtypes = [
            wintypes.LPCWSTR,
            wintypes.DWORD,
            wintypes.DWORD,
            wintypes.LPVOID,
            wintypes.DWORD,
            wintypes.DWORD,
            wintypes.HANDLE,
        ]
        kernel32.CreateFileW.restype = wintypes.HANDLE
        kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
        kernel32.CloseHandle.restype = wintypes.BOOL
        generic_read = 0x80000000
        file_share_read = 0x00000001
        open_existing = 3
        file_attribute_normal = 0x80
        invalid_handle = wintypes.HANDLE(-1).value
        handle = kernel32.CreateFileW(
            str(path),
            generic_read,
            file_share_read,
            None,
            open_existing,
            file_attribute_normal,
            None,
        )
        if not handle or handle == invalid_handle:
            err = ctypes.get_last_error()
            raise OSError(err, f"Could not open backup dump {path} read-only (Win32 error {err}).")
        try:
            fd = msvcrt.open_osfhandle(int(handle), os.O_RDONLY | getattr(os, "O_BINARY", 0))
        except Exception:
            kernel32.CloseHandle(handle)
            raise
        try:
            return os.fdopen(fd, "rb")
        except Exception:
            os.close(fd)
            raise
    return path.open("rb")


def _default_stream_restore(
    cmd: Sequence[str],
    source: BinaryIO | Path,
    timeout_seconds: float,
    *,
    popen_factory: Callable[..., Any] | None = None,
    tree_killer: Callable[..., bool] | None = None,
) -> dict[str, Any]:
    factory = popen_factory or subprocess.Popen
    killer = tree_killer or rc.kill_process_tree
    kwargs: dict[str, Any] = {
        "stdin": subprocess.PIPE,
        "stdout": subprocess.PIPE,
        "stderr": subprocess.PIPE,
        "shell": False,
    }
    if os.name == "nt":
        if rc.CREATE_NO_WINDOW:
            kwargs["creationflags"] = rc.CREATE_NO_WINDOW
    else:
        kwargs["start_new_session"] = True

    proc = factory([str(a) for a in cmd], **kwargs)
    stdout_chunks: list[bytes] = []
    stderr_chunks: list[bytes] = []
    pipe_state = {"failed": False}
    started = time.monotonic()

    def drain(stream: Any, chunks: list[bytes]) -> None:
        try:
            while True:
                data = stream.read(8192)
                if not data:
                    break
                chunks.append(data)
        except (OSError, ValueError):
            pass

    def copy_in() -> None:
        try:
            if isinstance(source, Path):
                with _open_dump_read_shared(source) as src:
                    while True:
                        chunk = src.read(81920)
                        if not chunk:
                            break
                        proc.stdin.write(chunk)
                    proc.stdin.flush()
            else:
                while True:
                    chunk = source.read(81920)
                    if not chunk:
                        break
                    proc.stdin.write(chunk)
                proc.stdin.flush()
        except (OSError, ValueError):
            pipe_state["failed"] = True
        finally:
            try:
                proc.stdin.close()
            except (OSError, ValueError):
                pass

    t_out = threading.Thread(target=drain, args=(proc.stdout, stdout_chunks), daemon=True)
    t_err = threading.Thread(target=drain, args=(proc.stderr, stderr_chunks), daemon=True)
    t_in = threading.Thread(target=copy_in, daemon=True)
    t_out.start()
    t_err.start()
    t_in.start()

    timed_out = False
    try:
        proc.wait(timeout=timeout_seconds)
    except subprocess.TimeoutExpired:
        timed_out = True
        killer(proc, grace_seconds=5.0)
    elapsed_ms = round((time.monotonic() - started) * 1000)

    join_deadline = time.monotonic() + 2.0
    for thread, stream in ((t_out, proc.stdout), (t_err, proc.stderr), (t_in, proc.stdin)):
        if thread.is_alive():
            thread.join(timeout=max(0.0, join_deadline - time.monotonic()))
        if not thread.is_alive() and stream is not None:
            try:
                stream.close()
            except (OSError, ValueError):
                pass

    stdout_bytes = b"".join(stdout_chunks)
    stderr_text = rc.decode_text_output(b"".join(stderr_chunks))
    return {
        "exitCode": rc.EXIT_TIMEOUT if timed_out else int(proc.returncode if proc.returncode is not None else 1),
        "elapsedMilliseconds": elapsed_ms,
        "inputPipeFailed": pipe_state["failed"],
        "timedOut": timed_out,
        "stdoutBytes": len(stdout_bytes),
        "stderrLineCount": sum(1 for line in stderr_text.splitlines() if line),
        "stderr": stderr_text,
    }


def apply_restore_backup(
    plan: RestoreBackupPlan,
    *,
    session: rc.ReleaseSession | None = None,
    docker_text_runner: Callable[[Sequence[str]], rc.SubprocessResult] | None = None,
    stream_restore_runner: Callable[[Sequence[str], BinaryIO, float], dict[str, Any]] | None = None,
    computer_name: str | None = None,
) -> dict[str, Any]:
    ctx = plan.context
    cfg = ctx.config
    sess = rc.start_release_session(ctx, script_name=__file__, base_session=session)
    req_computer = str(cfg.get("requiredComputerName") or "")
    actual_computer = os.environ.get("COMPUTERNAME", "") if computer_name is None else computer_name
    if req_computer and actual_computer != req_computer:
        raise rc.ReleaseError(f"Run the isolated restore from {req_computer}.")
    rc.assert_files_absent([plan.public_proof, plan.private_proof])

    summary = rc.read_json(ctx.private / "backup-summary.json")
    backup_path = Path(str(summary["DatabaseDumpPath"]))
    expected_sha256 = str(summary["DatabaseDumpSha256"])
    expected_bytes = int(summary["DatabaseDumpBytes"])
    if not rc.HEX64_CI_RE.fullmatch(expected_sha256):
        raise rc.ReleaseError("The backup summary has no valid SHA-256.")
    if expected_bytes <= 0:
        raise rc.ReleaseError("The backup summary has no valid byte count.")
    if not backup_path.is_file():
        raise rc.ReleaseError("The backup file named in the summary does not exist.")

    def run_docker_text(docker_args: Sequence[str]) -> str:
        cmd = _docker_cmd(sess, docker_args)
        if docker_text_runner is not None:
            res = docker_text_runner(cmd)
        else:
            res = rc.run_subprocess_with_tree_kill(cmd, timeout_seconds=30.0)
        if res.timed_out:
            raise rc.ReleaseTimeoutError("The local isolated Docker inspection exceeded its deadline.")
        if res.returncode != 0:
            detail = res.stderr.strip()
            msg = "The local isolated Docker inspection failed; no restore was started."
            if detail:
                msg += f" stderr: {detail}"
            raise rc.ReleaseError(msg)
        return res.stdout.strip()

    with _open_dump_read_shared(backup_path) as src:
        size = src.seek(0, os.SEEK_END)
        if size <= 0 or size != expected_bytes:
            raise rc.ReleaseError("The backup byte count does not match the preparation evidence.")
        src.seek(0)
        actual_hash = hashlib.file_digest(src, "sha256").hexdigest().upper()
        if actual_hash != expected_sha256.upper():
            raise rc.ReleaseError("Backup checksum mismatch; the restore was not started.")
        src.seek(0)

        template = (
            '{"name":{{json .Name}},"image":{{json .Config.Image}},'
            '"validation":{{json (index .Config.Labels "premierecalendar.validation")}},'
            '"readOnly":{{json .HostConfig.ReadonlyRootfs}},'
            '"networkMode":{{json .HostConfig.NetworkMode}},'
            '"portBindings":{{json .HostConfig.PortBindings}},'
            '"binds":{{json .HostConfig.Binds}},"mounts":{{json .Mounts}}}'
        )
        destination = json.loads(
            run_docker_text(["container", "inspect", "--format", template, plan.destination_container])
        )
        if (
            destination.get("name") != f"/{plan.destination_container}"
            or destination.get("image") != cfg["postgresImage"]
            or destination.get("validation") != plan.label
            or not destination.get("readOnly")
            or destination.get("networkMode") != plan.destination_network
        ):
            raise rc.ReleaseError("The destination identity/isolation differs from the prepared validation database.")

        binds = [b for b in (destination.get("binds") or []) if b is not None]
        mounts = [m for m in (destination.get("mounts") or []) if isinstance(m, dict) and m.get("Type") in ("bind", "volume")]
        port_bindings = destination.get("portBindings") or {}
        if binds or mounts or (isinstance(port_bindings, dict) and len(port_bindings) > 0):
            raise rc.ReleaseError("The restore destination unexpectedly has persistent mounts or published ports.")

        is_internal = run_docker_text(["network", "inspect", "--format", "{{.Internal}}", plan.destination_network])
        if is_internal != "true":
            raise rc.ReleaseError("The isolated restore network is not internal.")

        count = run_docker_text(
            [
                "exec",
                plan.destination_container,
                "psql",
                "-X",
                "-A",
                "-t",
                "-q",
                "-v",
                "ON_ERROR_STOP=1",
                "-U",
                "postgres",
                "-d",
                "premierecalendar",
                "-c",
                "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema='public' AND table_type='BASE TABLE';",
            ]
        )
        if count != "0":
            raise rc.ReleaseError("The isolated restore database is not empty; refusing to overwrite or clean it.")

        restore_cmd = _docker_cmd(
            sess,
            [
                "exec",
                "-i",
                plan.destination_container,
                "pg_restore",
                "--exit-on-error",
                "--no-owner",
                "--no-privileges",
                "-U",
                "postgres",
                "-d",
                "premierecalendar",
            ],
        )
        runner = stream_restore_runner or _default_stream_restore
        outcome = runner(restore_cmd, src, float(plan.timeout_seconds))

    report: dict[str, Any] = {
        "version": cfg["version"],
        "backupPath": str(backup_path),
        "backupSha256": actual_hash,
        "backupBytes": size,
        "destinationContainer": plan.destination_container,
        "destinationDatabase": "premierecalendar",
        "destinationNetwork": plan.destination_network,
        "destinationInternalNetwork": True,
        "destinationPersistentMounts": 0,
        "destinationPublishedPorts": 0,
        "restoreExitCode": int(outcome["exitCode"]),
        "elapsedMilliseconds": int(outcome["elapsedMilliseconds"]),
        "inputPipeFailed": bool(outcome["inputPipeFailed"]),
        "timedOut": bool(outcome["timedOut"]),
        "stdoutBytes": int(outcome["stdoutBytes"]),
        "stderrLineCount": int(outcome["stderrLineCount"]),
        "dataPolicy": "Raw dump streamed read-only; no database payload, configuration or restore output persisted.",
    }
    rc.write_new_json(plan.private_proof, report)
    public = {key: report[key] for key in PUBLIC_ALLOWLIST}
    rc.write_new_json(plan.public_proof, public)

    if report["timedOut"]:
        raise rc.ReleaseTimeoutError(
            "The isolated pg_restore timed out; preserve the source dump and inspect the isolated destination "
            "before any retry."
        )
    if report["restoreExitCode"] != 0 or report["inputPipeFailed"]:
        raise rc.ReleaseError(
            "The isolated pg_restore failed; preserve the source dump and inspect the isolated destination "
            "before any retry."
        )
    return public


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Restore fresh backup dump into isolated PostgreSQL.")
    parser.add_argument("--bundle", required=True)
    parser.add_argument("--timeout-seconds", type=int, default=900)
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true")
    parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        plan = plan_restore_backup(args.bundle, timeout_seconds=args.timeout_seconds)
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_USAGE

    if args.dry_run:
        rc.emit_plan("Restore-Backup", plan.steps, as_json=args.json)
        return rc.EXIT_OK

    try:
        public = apply_restore_backup(plan)
    except rc.ReleaseTimeoutError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_TIMEOUT
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_ERROR

    print(json.dumps(public))
    return rc.EXIT_OK


if __name__ == "__main__":
    raise SystemExit(main())
