#!/usr/bin/env python3
"""Short entry point for agents and people: build this project's targets on the best machine.

    python -B eng/build.py where                      # which machines each target may use (offline)
    python -B eng/build.py validate [--target T]      # full validation, off this machine when possible
    python -B eng/build.py package --version X.Y.Z    # validate + package (reuses an earlier identical package)

Wraps eng/request-release.py with the standard options (--host auto, console context,
the build-release SSH config) and prints one short line per target instead of the full
JSON. The full result of each run is saved under the manifest's stateDirectory as
last-<target>-<mode>.json. Exit code 0 only when every selected target passed.
Python 3.10+, standard library only. Shared source: Infrastructure/Scripts/build-release.
"""
from __future__ import annotations

import argparse
import json
import subprocess
import sys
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


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("mode", choices=("where", "validate", "package"))
    parser.add_argument("--target", action="append", help="target name (repeatable); default: every target")
    parser.add_argument("--version", help="release version for targets that declare a version parameter")
    parser.add_argument("--host", default="auto", help="auto (default) or an explicit host name")
    parser.add_argument("--parameter", action="append", default=[], metavar="NAME=VALUE")
    args = parser.parse_args(argv)

    root = git_root()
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

    state = root / data["stateDirectory"]
    failures = 0
    for name in targets:
        t = data["targets"][name]
        if args.mode == "package" and "package" not in t["commands"]:
            print(f"{name:24} SKIP  no package step")
            continue
        command = [sys.executable, "-B", str(CLIENT), "--target", name, "--mode", args.mode,
                   "--host", args.host, "--execution-context", "console", "--timeout-seconds", "14400"]
        if SSH_CONFIG.is_file():
            command += ["--ssh-config", str(SSH_CONFIG)]
        params = list(args.parameter)
        if args.version and "version" in t.get("parameters", {}):
            params.append(f"version={args.version}")
        for p in params:
            command += ["--parameter", p]
        proc = subprocess.run(command, cwd=root, capture_output=True, text=True)
        try:
            result = json.loads(proc.stdout)
        except ValueError:
            result = None
        if not isinstance(result, dict):
            failures += 1
            print(f"{name:24} FAIL  {short_error(proc.stderr or proc.stdout)}")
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
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
