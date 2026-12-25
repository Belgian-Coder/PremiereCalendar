#!/usr/bin/env python3
"""Short entry point for agents and people: build this project's targets on the best machine.

    python -B eng/build.py where                      # which machines each target may use (offline)
    python -B eng/build.py validate [--target T]      # full validation, off this machine when possible
    python -B eng/build.py package --version X.Y.Z    # validate + package (reuses an earlier identical package)
    python -B eng/build.py runs                       # recent GitHub build runs (queued, running, done)
    python -B eng/build.py cancel <run-id>            # cancel a queued or running GitHub build run

Queue: when every allowed machine is busy, validate/package wait (default 120 minutes,
--queue-minutes) and print one "queued" line; nothing has started while it waits, so
stopping the command (Ctrl+C) cancels it cleanly. The folder must be clean when you start
the command; after that you may go on editing and committing, because every target builds
the commit from that moment. Once a build has started on a machine,
stopping this command does not stop that build; it finishes or hits its time limit
(default 75 minutes, --limit-minutes). A build that hangs keeps other projects waiting.
Load: when every allowed machine is over the load limit (70% CPU or under 8 GiB free),
it first waits for one to calm down (default 30 minutes, --load-wait-minutes), then
starts on the least loaded one anyway. After a wait, a SENT line names the machine the
build was sent to, about a minute later. It does not prove that the build started: the
machine may still refuse, and auto then sends it to another one.

Wraps eng/request-release.py with the standard options (--host auto, console context,
the build-release SSH config) and prints one short line per target instead of the full
JSON. The full result of each run is saved under the manifest's stateDirectory as
last-<target>-<mode>.json. Exit code 0 only when every selected target passed.
Python 3.10+, standard library only. Shared source: Infrastructure/Scripts/build-release.
"""
from __future__ import annotations

import argparse
import json
import shutil
import subprocess
import sys
import tempfile
import threading
from pathlib import Path

HERE = Path(__file__).resolve().parent
CLIENT = HERE / "request-release.py"
SSH_CONFIG = Path.home() / ".ssh" / "build-release" / "config"


def git_root() -> Path:
    out = subprocess.run(["git", "rev-parse", "--show-toplevel"], cwd=HERE, capture_output=True, text=True, check=True)
    return Path(out.stdout.strip())


def manifest(root: Path) -> dict:
    return json.loads((root / "eng" / "release-targets.json").read_text(encoding="utf-8"))


def short_error(text: str) -> str:
    for line in reversed(text.strip().splitlines()):
        try:
            value = json.loads(line)
        except ValueError:
            continue
        if isinstance(value, dict) and value.get("error"):
            return str(value["error"])
    return (text.strip().splitlines() or ["no output"])[-1][:300]


def pinned_source(root: Path) -> list[str]:
    """Options that pin every target to the commit of this moment, or stop when the folder is not clean."""
    def git(*args: str) -> str:
        done = subprocess.run(["git", "-c", f"safe.directory={root.resolve().as_posix()}", *args], cwd=root,
                              capture_output=True, text=True, encoding="utf-8", errors="replace")
        if done.returncode:
            sys.exit(f"git {args[0]} failed with exit code {done.returncode}; nothing was started.")
        return done.stdout.strip()
    # One call, so the commit, its branch and the changes belong to the same moment.
    status = git("status", "--porcelain=v2", "--branch", "--untracked-files=normal").splitlines()
    head = dict(line[2:].split(" ", 1) for line in status if line.startswith("# branch."))
    lines = [line for line in status if not line.startswith("# ")]
    if lines:
        more = f" and {len(lines) - 5} more" if len(lines) > 5 else ""
        sys.exit("Uncommitted or untracked files; commit them or build from a clean checkout. Nothing was started.\n  "
                 + "\n  ".join(lines[:5]) + more)
    return ["--commit", head["branch.oid"], "--source-branch", "-" if head["branch.head"] == "(detached)" else head["branch.head"]]


def run_client(command: list[str], root: Path, name: str) -> tuple[str, str]:
    """Run the request client; print its waiting notices live and return (stdout, stderr)."""
    proc = subprocess.Popen(command, cwd=root, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
                            errors="replace")  # an undecodable byte must not stop a reader and block the child
    lines = []

    def drain_stderr() -> None:
        for line in proc.stderr:
            lines.append(line)
            if line.startswith('{"waitingForLoad"'):
                print(f"{name:24} WAITING every allowed machine is overloaded; waiting for one to calm down (Ctrl+C cancels, nothing started yet)", flush=True)
            if line.startswith('{"waitingForFasterHost"'):
                print(f"{name:24} WAITING a faster machine is busy for a moment; waiting for it; this slow machine starts after 15 minutes only when it has room (Ctrl+C cancels, nothing started yet)", flush=True)
            if line.startswith('{"queued"'):
                print(f"{name:24} QUEUED all allowed machines busy; waiting (Ctrl+C cancels, nothing started yet)", flush=True)
            if line.startswith('{"notTaken"'):
                print(f"{name:24} NOT TAKEN by {json.loads(line)['notTaken']}; it did not take this build after all", flush=True)
            if line.startswith('{"sent"'):
                sent = json.loads(line)
                print(f"{name:24} SENT to {sent['sent']} after {sent['afterSeconds']}s", flush=True)

    # Both pipes must be read at once: reading stderr to its end first deadlocks when
    # the result JSON is larger than the stdout pipe buffer (about 4 KB on Windows).
    drain = threading.Thread(target=drain_stderr, daemon=True)
    drain.start()
    stdout = proc.stdout.read()
    drain.join()
    proc.wait()
    return stdout, "".join(lines)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("mode", choices=("where", "validate", "package", "runs", "cancel"))
    parser.add_argument("run_id", nargs="?", help="GitHub run id for cancel")
    parser.add_argument("--queue-minutes", type=int, default=120, help="wait this long for a free machine (0 = fail at once)")
    parser.add_argument("--load-wait-minutes", type=int, default=30, help="wait this long for an overloaded machine to calm down (0 = start at once)")
    parser.add_argument("--limit-minutes", type=int, default=75, choices=range(1, 241), metavar="1..240",
                        help="the machine stops a started build after this long (longest good build in 2026: 38 minutes)")
    parser.add_argument("--target", action="append", help="target name (repeatable); default: every target")
    parser.add_argument("--version", help="release version for targets that declare a version parameter")
    parser.add_argument("--host", default="auto", help="auto (default) or an explicit host name")
    parser.add_argument("--parameter", action="append", default=[], metavar="NAME=VALUE")
    parser.add_argument("--jobs", choices=("auto",), help="validate only: let the project's own command choose how much runs at once "
                        "(default: 2); only for a target that declares autoJobs")
    args = parser.parse_args(argv)
    if args.jobs and args.mode != "validate":
        parser.error("--jobs auto works only with validate")

    root = git_root()
    if args.mode in ("runs", "cancel"):
        if args.mode == "cancel" and not (args.run_id or "").isdigit():
            print("cancel needs the numeric run id from: python -B eng/build.py runs")
            return 2
        command = (["gh", "run", "list", "--workflow", "build.yml", "--limit", "10"] if args.mode == "runs"
                   else ["gh", "run", "cancel", args.run_id])
        return subprocess.run(command, cwd=root).returncode
    data = manifest(root)
    targets = args.target or list(data["targets"])
    unknown = [t for t in targets if t not in data["targets"]]
    if unknown:
        print(f"Unknown target(s): {', '.join(unknown)}. Known: {', '.join(data['targets'])}")
        return 2

    if args.mode == "where":
        for name in targets:
            t = data["targets"][name]
            hosts = t.get("hosts", [t["host"]])
            print(f"{name:24} {', '.join(hosts)}")
        return 0

    source = pinned_source(root)
    with tempfile.TemporaryDirectory(prefix="build-client-") as folder:
        # Every target uses the client of this moment, also after an edit or a branch switch here.
        client = Path(shutil.copy2(CLIENT, folder))
        return run_targets(args, root, data, targets, source, client)


def run_targets(args: argparse.Namespace, root: Path, data: dict, targets: list[str], source: list[str], client: Path) -> int:
    state = root / data["stateDirectory"]
    failures = 0
    for name in targets:
        t = data["targets"][name]
        if args.mode == "package" and "package" not in t["commands"]:
            print(f"{name:24} SKIP  no package step")
            continue
        command = [sys.executable, "-B", str(client), "--target", name, "--mode", args.mode,
                   "--host", args.host, "--execution-context", "console", "--timeout-seconds", str(args.limit_minutes * 60),
                   "--queue-seconds", str(max(0, args.queue_minutes) * 60),
                   "--load-wait-seconds", str(max(0, args.load_wait_minutes) * 60)]
        if args.jobs:
            command += ["--jobs", args.jobs]
        command += source
        if SSH_CONFIG.is_file():
            command += ["--ssh-config", str(SSH_CONFIG)]
        params = list(args.parameter)
        if args.version and "version" in t.get("parameters", {}):
            params.append(f"version={args.version}")
        for p in params:
            command += ["--parameter", p]
        stdout, stderr = run_client(command, root, name)
        try:
            result = json.loads(stdout)
        except ValueError:
            result = None
        if not isinstance(result, dict):
            failures += 1
            print(f"{name:24} FAIL  {short_error(stderr or stdout)}")
            continue
        state.mkdir(parents=True, exist_ok=True)
        (state / f"last-{name}-{args.mode}.json").write_text(json.dumps(result, indent=2, sort_keys=True), encoding="utf-8")
        host = (result.get("host") or {}).get("canonicalHostname", "?")
        seconds = result.get("elapsedSeconds", "?")
        reused = f" reused {result['reusedFrom']}" if result.get("reusedFrom") else ""
        if result.get("exitCode") == 0:
            print(f"{name:24} PASS  on {host} in {seconds}s{reused}")
            continue
        failures += 1
        failed = next((c for c in result.get("commands", []) if c.get("exitCode")), {})
        step = " ".join(failed.get("argv", [])[:4]) or "?"
        print(f"{name:24} FAIL  on {host}: step '{step}' exit {failed.get('exitCode')}; log on {host}: {failed.get('log')}")
        for test in result.get("failedTests", []):
            print(f"{'':24}       failed test: {test}")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
