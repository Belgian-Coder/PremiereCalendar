#!/usr/bin/env python3
"""Standalone committed-source SSH release requests. Python 3.10+, stdlib only."""
from __future__ import annotations

import argparse
import base64
import contextlib
import errno
import fnmatch
import glob
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import platform
import re
import shutil
import shlex
import socket
import subprocess
import sys
import tempfile
import threading
import time
import uuid

HOSTS = {
    "windows11-vm": ("WINDOWS11-VM", "windows", "x64"),
    "pc-marc": ("PC-MARC", "windows", "x64"),
    "macbook-pro": ("MacBook-Pro", "macos", "arm64"),
}
# Owner priority for --host auto (2026-12-03): fastest first, VM last.
AUTO_ORDER = ("pc-marc", "macbook-pro", "windows11-vm")
MODES = ("validate", "package", "upload")
# Active runs per lane. Before a new run the oldest are pruned: upload evidence is
# archived in place (renamed, never deleted), other runs are deleted.
RETAIN_RUNS = 20
ARCHIVE_PREFIX = "archived-"
QUEUE_POLL_SECONDS = 60
# --host auto moves a host behind the others when its CPU load is at or above
# this percentage or its available memory is below this many GiB.
LOAD_LIMITS = {"cpu": 70.0, "freeGiB": 8.0}
# When every allowed host is over LOAD_LIMITS, wait up to this long (--load-wait-seconds)
# for one to calm down before starting on the least loaded one anyway.
LOAD_WAIT_SECONDS = 1800
# The workstation VM is by far the slowest executor (19 minutes instead of 2 for the same
# suite), so "auto" first waits FASTER_WAIT_SECONDS for a faster host that is only busy for now.
# While the slowest host is over LOAD_LIMITS itself, it waits on until the queue limit: a build
# there once took 95 minutes instead of 14 and held the only build slot of that host.
SLOWEST_HOST = "windows11-vm"
PINNED_MODES = ("validate", "package")
CLIENT_SOURCE = None  # set when a request starts, so an edit made while it waits cannot reach the executor
FASTER_WAIT_SECONDS = 900
# After a wait, the "sent" line is held back this long, so a quick busy refusal prints nothing (see dispatch_announced).
SENT_LINE_SECONDS = 60
MAX_JOBS = 16
# Targets that used --jobs auto before a target could declare "autoJobs". Remove an entry
# once that project's manifest declares it.
LEGACY_AUTO_JOBS = {("PremiereCalendar", "nas-linux-amd64")}
MAX_JSON = 1024 * 1024
MAX_RESULT = 8 * 1024 * 1024
FAILED_TESTS_BYTES = 8192
FAILED_TESTS_COUNT = 50
SECRET_WORD = r"(?:pass(?:word|wd|phrase)?|pwd|secret|token|(?:api|account|access|shared).?key|credentials?|bearer|authorization)"
SECRET_LINE = re.compile(rf"://[^/\s]*:[^/\s]*@|{SECRET_WORD}[\"']?\s*[=:]|--?{SECRET_WORD}\s|bearer\s+\S|gh[pousr]_|github_pat_|AKIA[0-9A-Z]|eyJ[\w-]{{10}}|\bsk-[\w-]{{10}}", re.IGNORECASE)
MAX_ARTIFACT = 16 * 1024**3
MARKER = {"owner": "request-release", "version": 1}
PARAM_NAME = r"[A-Za-z][A-Za-z0-9_]{0,39}"
PLACEHOLDER = re.compile(r"\{(output|target|commit|jobs|param:" + PARAM_NAME + r")\}")
LAUNCHER = "import sys; n=int(sys.stdin.buffer.readline()); s=sys.stdin.buffer.read(n); exec(compile(s,'request-release.py','exec'),{'__name__':'__remote__'})"
CONSOLE_PYTHON = {
    "windows11-vm": "C:/Users/marcp/AppData/Local/Programs/Python/Python312/python.exe",
    "pc-marc": "C:/Users/marcp/AppData/Roaming/uv/python/cpython-3.12.11-windows-x86_64-none/python.exe",
    "macbook-pro": "/Library/Frameworks/Python.framework/Versions/3.10/bin/python3",
}
BRIDGE_GUARD = "ps7-sha256-held-read-handle"
WINDOWS_BRIDGE_GUARD = r"""$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$config=ConvertFrom-Json -InputObject ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__CONFIG__')))
$handle=$null
$code=125
try {
    if($env:COMPUTERNAME -ine $config.expectedHost){throw 'Host mismatch'}
    $path=[IO.Path]::GetFullPath($config.path)
    if($path -ine $config.path.Replace('/','\')){throw 'Noncanonical bridge path'}
    $node=$path
    while($node){
        $item=Get-Item -LiteralPath $node -Force
        if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Linked bridge path'}
        $node=[IO.Path]::GetDirectoryName($node)
    }
    $handle=[IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    $hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($handle)).ToLowerInvariant()
    if($hash -cne $config.sha256){throw 'Bridge hash mismatch'}
    & $path -PythonExecutable $config.python -TimeoutSeconds ([int]$config.timeoutSeconds)
    $code=$LASTEXITCODE
    if($null -eq $code){throw 'Missing bridge exit code'}
} catch {
    [Console]::Out.WriteLine('{"exitCode":125,"error":"Pinned Windows bridge refused; verify host, protected path and SHA-256"}')
    $code=125
} finally {
    if($null -ne $handle){$handle.Dispose()}
}
exit $code
"""


class RequestError(Exception):
    pass


class HostUnavailable(RequestError):
    """Host could not start the request (offline, busy or refused); auto may try the next host."""


class HostBusy(HostUnavailable):
    """Every build slot (or this target's lane) on the host is in use; retrying later can succeed."""


class ConnectionLost(RequestError):
    """No readable result, and the host may still be working or may have uploaded. This is not
    HostUnavailable: no retry, no other host, no "notTaken"."""


class HostLoaded(Exception):
    """Every allowed host is over LOAD_LIMITS; waiting a while may give a calmer host."""


class FasterHostBusy(HostLoaded):
    """Only the slowest host is free; a faster one is reachable but loaded or busy for now."""

    def __init__(self, message, slowest_overloaded=False):
        super().__init__(message)
        self.slowest_overloaded = slowest_overloaded


def busy_refusal(message):
    return "busy:" in message or "Request lock exists" in message


def allowed_hosts(target):
    # Explicit "hosts" lists every host (any OS) that may run the target's commands.
    # Without it, every host whose native OS/architecture matches the target may
    # (explicit --host only; --host auto uses auto_hosts).
    if "hosts" in target:
        return list(target["hosts"])
    return [h for h in HOSTS if HOSTS[h][1:] == (target["platform"], target["architecture"])]


def auto_hosts(target, mode=None):
    # --host auto is opt-in per target: only hosts the manifest lists as verified.
    # Without "hosts" it stays on the declared host, because some targets have
    # host-bound side effects (for example a staging stack only one host serves).
    # "packageHosts" narrows package/upload, for example to the host holding the
    # signing identity, while validation may still run on faster hosts.
    hosts = list(target["hosts"]) if "hosts" in target else [target["host"]]
    if mode in ("package", "upload") and "packageHosts" in target:
        hosts = [h for h in hosts if h in target["packageHosts"]]
    return hosts


def require(condition, message):
    if not condition:
        raise RequestError(message)


def json_bytes(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":")).encode("utf-8")


def relative_path(value, label, pattern=False):
    require(isinstance(value, str) and value and len(value) <= 240,
            f"{label}: expected a nonempty relative path")
    require(not re.search(r"[\\:\x00-\x1f{}]", value), f"{label}: unsafe path")
    parts = value.split("/")
    require(not value.startswith("/") and all(p not in ("", ".", "..") for p in parts),
            f"{label}: traversal/absolute path forbidden")
    for part in parts:
        require(part.lower() != ".git" and not part.endswith((".", " ")),
                f"{label}: Git internals/ambiguous path forbidden")
        require(not re.match(r"^(con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\.|$)", part, re.I),
                f"{label}: reserved path")
    require(pattern or not re.search(r"[*?\[\]]", value), f"{label}: glob forbidden")
    return value


def within(root, path):
    root = Path(root).resolve()
    path = Path(path)
    # Refuse symlinks/junctions even if their resolved destination stays inside.
    absolute = Path(os.path.abspath(path))
    require(absolute.is_relative_to(root), f"Path escapes root: {path}")
    cursor = absolute
    while cursor != root:
        require(not cursor.is_symlink() and not (hasattr(cursor, "is_junction") and cursor.is_junction()),
                f"Linked path forbidden: {cursor}")
        # Python 3.10 Windows junction detection.
        if os.name == "nt" and cursor.exists():
            require(not (cursor.lstat().st_file_attributes & 0x400), f"Reparse point forbidden: {cursor}")
        cursor = cursor.parent
    require(absolute.resolve().is_relative_to(root), f"Path escapes root: {path}")
    return absolute


def load_manifest(raw):
    require(len(raw) <= MAX_JSON, "Manifest exceeds 1 MiB")
    try:
        manifest = json.loads(raw)
    except (ValueError, UnicodeError) as exc:
        raise RequestError(f"Invalid manifest JSON: {exc}") from exc
    require(isinstance(manifest, dict) and type(manifest.get("schemaVersion")) is int and manifest["schemaVersion"] == 1,
            "Expected manifest schemaVersion=1")
    fields = {"schemaVersion", "project", "stateDirectory", "worktreeDirectory", "targets"}
    require(set(manifest) == fields, "Manifest has missing or unknown fields")
    require(isinstance(manifest["project"], str) and re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9 _-]{0,79}", manifest["project"]),
            "project must be a stable safe folder name")
    relative_path(manifest["project"], "project")
    state = relative_path(manifest["stateDirectory"], "stateDirectory")
    worktrees = relative_path(manifest["worktreeDirectory"], "worktreeDirectory")
    require(not (state == worktrees or state.startswith(worktrees + "/") or worktrees.startswith(state + "/")),
            "State and worktree directories must not overlap")
    targets = manifest["targets"]
    require(isinstance(targets, dict) and targets, "targets must be a nonempty object")
    for name, target in targets.items():
        require(re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_-]{0,79}", name), "Unsafe target identifier")
        target_fields = {"host", "platform", "architecture", "commands", "artifacts", "uploadPolicy", "notes"}
        require(isinstance(target, dict) and target_fields <= set(target) <= target_fields | {"parameters", "hosts", "packageHosts", "autoJobs"},
            f"{name}: missing/unknown target fields")
        host = target["host"]
        require(isinstance(host, str) and host in HOSTS, f"{name}: unsupported host")
        require((target["platform"], target["architecture"]) == HOSTS[host][1:],
                f"{name}: host/platform/architecture mismatch")
        if "hosts" in target:
            hosts = target["hosts"]
            require(isinstance(hosts, list) and hosts and all(isinstance(h, str) and h in HOSTS for h in hosts) and
                    len(set(hosts)) == len(hosts) and host in hosts,
                    f"{name}: hosts must be a unique list of known hosts that includes host")
        if "packageHosts" in target:
            listed = target.get("hosts", [host])
            package_hosts = target["packageHosts"]
            require(isinstance(package_hosts, list) and package_hosts and len(set(package_hosts)) == len(package_hosts) and
                    all(isinstance(h, str) and h in listed for h in package_hosts),
                    f"{name}: packageHosts must be a unique nonempty subset of hosts")
        require(type(target.get("autoJobs", False)) is bool, f"{name}: autoJobs must be true or false")
        require(target["uploadPolicy"] in ("existing-gates", "draft-only", "unsupported"), "Invalid uploadPolicy")
        require(isinstance(target["notes"], list) and all(isinstance(x, str) for x in target["notes"]), "notes must be strings")
        parameters = target.get("parameters", {})
        require(isinstance(parameters, dict), "parameters must be an object")
        for key, definition in parameters.items():
            require(re.fullmatch(PARAM_NAME, key), "Parameter names must be safe identifiers")
            require(not re.search(r"TOKEN|PASSWORD|SECRET|PRIVATEKEY|SIGNINGKEY|CREDENTIAL", key.replace("_", "").upper()), "Secret parameters are forbidden")
            require(isinstance(definition, dict) and set(definition) <= {"default", "hostDefaults", "requiredModes", "pattern"}, "Invalid parameter definition")
            required = definition.get("requiredModes", [])
            require(isinstance(required, list) and all(p in MODES for p in required), "Invalid requiredModes")
            if "pattern" in definition:
                pattern = definition["pattern"]
                require(isinstance(pattern, str) and 0 < len(pattern) <= 256, "Parameter regex must have 1..256 characters")
                try:
                    re.compile(pattern)
                except re.error as exc:
                    raise RequestError("Invalid parameter regex") from exc
            if "default" in definition:
                validate_parameter(key, definition["default"], definition)
            # Per-executor defaults, for example a WSL distro name that differs per host.
            host_defaults = definition.get("hostDefaults", {})
            require(isinstance(host_defaults, dict) and all(h in HOSTS for h in host_defaults), "hostDefaults must map known hosts to values")
            for value in host_defaults.values():
                validate_parameter(key, value, definition)
        commands = target["commands"]
        require(isinstance(commands, dict) and commands and set(commands) <= set(MODES), "Invalid command modes")
        require("validate" in commands, f"{name}: validate commands required")
        require(not commands.get("upload") or ("package" in commands and target["uploadPolicy"] in ("existing-gates", "draft-only")),
                f"{name}: upload requires package and an explicit upload policy")
        for mode, steps in commands.items():
            require(isinstance(steps, list) and (steps or (mode == "upload" and target["uploadPolicy"] == "unsupported")),
                    f"{name}/{mode}: expected nonempty array of argv arrays")
            for argv in steps:
                require(isinstance(argv, list) and argv and all(isinstance(a, str) and a and not re.search(r"[\x00-\x1f]", a) for a in argv),
                        f"{name}/{mode}: malformed argv")
                executable = argv[0].replace("\\", "/").split("/")[-1].lower()
                require(executable not in {"sh", "bash", "zsh", "dash", "ksh", "fish", "cmd", "cmd.exe"}, "Shell command snippets are forbidden; invoke a script explicitly")
                require(not executable.endswith((".bat", ".cmd")), "Batch files require an explicit existing PowerShell adapter")
                lowered = [a.lower() for a in argv[1:]]
                if executable in {"pwsh", "pwsh.exe", "powershell", "powershell.exe"}:
                    require("-file" in lowered and not any(a in {"-c", "-command", "-encodedcommand", "-enc", "-e"} for a in lowered),
                            "PowerShell requires explicit -File, never inline commands")
                if re.fullmatch(r"(?:python[0-9.]*|py)(?:\.exe)?", executable):
                    require("-c" not in lowered, "Python inline code is forbidden; invoke a script/module explicitly")
                if executable in {"node", "node.exe", "ruby", "perl"}:
                    require(not any(a in {"-e", "--eval", "-p", "--print"} for a in lowered), "Inline code is forbidden")
                require(not PLACEHOLDER.search(argv[0]), "Executable must be a fixed command, not a placeholder")
                for arg in argv:
                    require(not re.search(r"[{}]", PLACEHOLDER.sub("", arg)), f"Unknown/unsafe placeholder in {arg!r}")
                    for match in PLACEHOLDER.finditer(arg):
                        name = match.group(1)
                        require(not name.startswith("param:") or name[6:] in parameters, f"Undeclared parameter in {arg!r}")
        require(isinstance(target["artifacts"], list), "artifacts must be an array")
        for pattern in target["artifacts"]:
            relative_path(pattern, "artifact pattern", pattern=True)
    return manifest


def validate_parameter(name, value, definition):
    require(isinstance(value, str) and 0 < len(value) <= 1024 and not re.search(r"[\x00-\x1f\x7f]", value),
            f"Parameter {name}: expected nonsecret single-line value of 1..1024 characters")
    require(not re.search(r"-----BEGIN|://[^/ ]+:[^/ ]+@", value), f"Parameter {name}: credential material forbidden")
    require("pattern" not in definition or re.fullmatch(definition["pattern"], value), f"Parameter {name}: value does not match declared pattern")


def resolve_parameters(target, supplied, phases, host=None):
    definitions = target.get("parameters", {})
    values = {key: d.get("hostDefaults", {}).get(host, d.get("default")) for key, d in definitions.items()
              if "default" in d or host in d.get("hostDefaults", {})}
    seen = set()
    for item in supplied:
        key, separator, value = item.partition("=")
        require(separator and key in definitions and key not in seen, "--parameter must name a declared, unique NAME=VALUE")
        validate_parameter(key, value, definitions[key])
        values[key] = value
        seen.add(key)
    missing = []
    for key, definition in definitions.items():
        if key in values:
            validate_parameter(key, values[key], definition)
        elif set(definition.get("requiredModes", [])) & set(phases):
            missing.append(key)
    for phase in phases:
        for argv in target["commands"].get(phase, []):
            for arg in argv:
                for match in PLACEHOLDER.finditer(arg):
                    name = match.group(1)
                    if name.startswith("param:") and name[6:] not in values:
                        missing.append(name[6:])
    return values, sorted(set(missing))


def interpolate(argv, variables, parameters):
    def substitute(match):
        name = match.group(1)
        return parameters[name[6:]] if name.startswith("param:") else variables[name]
    return [PLACEHOLDER.sub(substitute, arg) for arg in argv]


def run(argv, cwd=None, check=True):
    proc = subprocess.run(argv, cwd=cwd, stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=False)
    if check and proc.returncode:
        # Do not echo command stderr: Git/SSH diagnostics may contain access material.
        raise RequestError(f"{Path(str(argv[0])).name} failed with exit code {proc.returncode}")
    return proc


def git(root, *args, check=True):
    # Repository source is already explicitly selected; no persistent trust changes.
    return run(["git", "-c", f"safe.directory={Path(root).resolve().as_posix()}",
                "-c", "core.hooksPath=/dev/null", "-c", "gc.auto=0", "-c", "maintenance.auto=false",
                "-C", str(root), *args], check=check)


def ensure_ignored(root, manifest):
    for key in ("stateDirectory", "worktreeDirectory"):
        require(git(root, "check-ignore", "--no-index", "--quiet", "--", manifest[key] + "/probe", check=False).returncode == 0,
                f"{key} must be ignored in the pinned source: {manifest[key]}")


def clean_source(root):
    require(not git(root, "status", "--porcelain=v1", "--untracked-files=no").stdout,
            "Tracked/index changes present; commit or select a clean source checkout. Nothing was stashed/reset.")
    unknown = git(root, "ls-files", "--others", "--exclude-standard", "-z").stdout.split(b"\0")
    require(not any(unknown), "Untracked files present; commit relevant source or move unrelated files outside the selected checkout. Untracked source will not be transferred.")
    print("Committed source only; ignored files, caches, credentials and untracked files are omitted.", file=sys.stderr)


def sensitive_path(path):
    parts = PurePosixPath(path).parts
    return any(part.lower() in {".git", ".ssh", ".venv", "venv", "node_modules", "id_rsa", "id_ed25519", "credentials"}
               or part.lower().endswith((".pfx", ".p12", ".key", ".pem", ".jks", ".keystore"))
               or (part.lower().startswith(".env") and part.lower() not in {".env.example", ".env.sample", ".env.template"})
               for part in parts)


def check_source_history(root, commit):
    # Bundles include ancestry. Reject known credential/runtime paths in history,
    # not merely files in the selected tree. This is a guard, not a secret scanner.
    objects = git(root, "rev-list", "--objects", commit).stdout.decode("utf-8", "replace")
    for line in objects.splitlines():
        _, separator, path = line.partition(" ")
        require(not (separator and sensitive_path(path)),
                "Reachable Git history contains a prohibited credential/runtime path; no bundle transfer performed. Review history with the repository owner.")


def check_pinned_ignores(root, commit, manifest):
    # check-ignore must use pinned .gitignore files, not global excludes or the
    # remote editable checkout. An alternate work tree does not change any index.
    # Outside the checkout: a second request at the same moment would see it as unclean.
    with tempfile.TemporaryDirectory(prefix="ignore-check-") as scratch:
        shadow = Path(scratch).resolve()
        names = git(root, "ls-tree", "-r", "--name-only", "-z", commit).stdout.split(b"\0")
        for encoded in names:
            if not encoded:
                continue
            name = encoded.decode("utf-8")
            if PurePosixPath(name).name == ".gitignore":
                relative_path(name, "tracked ignore file")
                path = within(shadow, shadow / name)
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(git(root, "show", f"{commit}:{name}").stdout)
        for key in ("stateDirectory", "worktreeDirectory"):
            proc = git(root, "-c", "core.excludesFile=/dev/null", f"--work-tree={shadow}",
                       "check-ignore", "--no-index", "--verbose", "--", manifest[key] + "/probe", check=False)
            fields = proc.stdout.split(b"\t", 1)[0].rsplit(b":", 2)
            require(proc.returncode == 0 and len(fields) == 3 and
                    fields[0].decode("utf-8").replace("\\", "/").split("/")[-1] == ".gitignore" and
                    not fields[2].startswith(b"!"), f"{key} must be ignored by pinned source .gitignore files")


def auto_candidates(target, args):
    """Hosts --host auto may try, in owner priority order. Offline; no probing."""
    candidates = [h for h in AUTO_ORDER if h in auto_hosts(target, getattr(args, "mode", None))]
    bridge_config = getattr(args, "bridge_config", None)
    if bridge_config is not None:
        # An explicit bridge config never silently falls back to a default route:
        # Windows hosts without a pinned entry are not candidates.
        with Path(bridge_config).open("rb") as stream:
            listed = json.loads(stream.read(16385)).get("hosts", {})
        candidates = [h for h in candidates if HOSTS[h][1] != "windows" or h in listed]
    require(candidates, "No host is allowed for this target under --host auto")
    return candidates


def valid_jobs(jobs, mode):
    return (jobs == "auto" and mode == "validate") or (type(jobs) is int and 1 <= jobs <= MAX_JOBS)


def require_auto_jobs_declared(manifest, name, jobs):
    # "auto" reaches the project's own command as {jobs}; only a target whose command knows the word may get it.
    declared = manifest["targets"][name].get("autoJobs", (manifest["project"], name) in LEGACY_AUTO_JOBS)
    require(jobs != "auto" or declared,
            f'--jobs auto: target {name} does not declare "autoJobs": true in eng/release-targets.json; use a number')


def resolve_plan(root, args, host_override=None):
    commit_arg = args.commit or "HEAD"
    require(args.commit is None or re.fullmatch(r"[0-9a-fA-F]{40}", args.commit), "--commit requires an exact full 40-character Git SHA")
    commit = git(root, "rev-parse", "--verify", f"{commit_arg}^{{commit}}").stdout.decode().strip()
    require(re.fullmatch(r"[0-9a-f]{40}", commit), "Unsupported Git object format; expected SHA-1 repository")
    # Read capabilities from the exact source being transported, not mutable local config.
    manifest = load_manifest(git(root, "show", f"{commit}:eng/release-targets.json").stdout)
    require(args.target in manifest["targets"], f"Unsupported target: {args.target}")
    target = manifest["targets"][args.target]
    candidates = None
    if host_override is None and args.host == "auto":
        require(not args.remote_python and not args.remote_root,
                "--host auto uses per-host defaults; --remote-python/--remote-root need an explicit --host")
        candidates = auto_candidates(target, args)
        host = candidates[0]
    else:
        host = host_override or args.host or target["host"]
    require(host in HOSTS and host in allowed_hosts(target), "Host is not allowed for this target (platform/architecture or hosts list)")
    native_os = HOSTS[host][1]
    require(valid_jobs(args.jobs, args.mode), f"--jobs must be in 1..{MAX_JOBS}, or auto with --mode validate")
    require_auto_jobs_declared(manifest, args.target, args.jobs)
    require(1 <= args.timeout_seconds <= 86400, "--timeout-seconds must be in 1..86400")
    require(args.execution_context != "console" or 30 <= args.timeout_seconds <= 14400,
            "Console --timeout-seconds must be in 30..14400 (host bridge bound)")
    interpreter = args.remote_python or (CONSOLE_PYTHON.get(host) if args.execution_context == "console" else None)
    if interpreter:
        interpreter = validate_python_path(interpreter, native_os)
    bridge = None
    bridge_config = getattr(args, "bridge_config", None)
    if bridge_config is not None and not (args.host == "auto" and native_os != "windows"):
        require(args.execution_context == "console" and native_os == "windows",
                "--bridge-config requires Windows console execution")
        bridge = load_bridge_config(bridge_config, host)
    require(args.mode == "plan" or args.execution_context != "console" or interpreter,
            "Console execution on this host requires an explicit --remote-python native interpreter path")
    mode = args.mode
    phases = [] if mode == "plan" else list(MODES[:MODES.index(mode) + 1])
    require(all(target["commands"].get(p) for p in phases), f"Target does not support mode {mode} and its prerequisite phases")
    pinned_branch = getattr(args, "source_branch", None)
    require(pinned_branch is None or (args.commit and mode in PINNED_MODES), "--source-branch needs --commit and mode validate or package")
    source_branch = (git(root, "symbolic-ref", "--quiet", "--short", "HEAD", check=False).stdout.decode().strip()
                     if pinned_branch is None else "" if pinned_branch == "-" else pinned_branch)
    if mode == "upload":
        policy = target["uploadPolicy"]
        require(policy in ("existing-gates", "draft-only"), "Upload is unsupported")
        require(source_branch == "main" or (policy == "draft-only" and source_branch == "feature/ci-test"),
                "Upload requires main, except explicitly draft-only feature/ci-test candidates")
        require(commit == git(root, "rev-parse", "HEAD").stdout.decode().strip(), "Upload requires current source branch HEAD")
    parameters, missing = resolve_parameters(target, args.parameter, phases if mode != "plan" else list(target["commands"]), host)
    require(mode == "plan" or not missing, "Missing --parameter values: " + ", ".join(missing))
    remote_root = args.remote_root or (f"D:/Projects/{manifest['project']}" if native_os == "windows" else f"~/Projects/{manifest['project']}")
    validate_remote_root(remote_root, native_os)
    plan = {"schemaVersion": 1, "manifest": manifest, "commit": commit, "target": args.target,
            "host": host, "mode": mode, "phases": phases, "jobs": args.jobs,
            "reuse": not getattr(args, "no_reuse", False),
            "remoteRoot": remote_root, "retrieveArtifacts": bool(args.output_dir),
            "commands": {p: target["commands"][p] for p in phases or target["commands"]},
            "parameters": parameters, "unresolvedParameters": missing,
            "sourceBranch": source_branch or None,
            "executionContext": args.execution_context, "remotePython": interpreter,
            "timeoutSeconds": args.timeout_seconds,
            "expectedHost": HOSTS[host][0], "sourcePolicy": "committed-bundle-only"}
    if bridge is not None:
        plan.update(windowsBridge=bridge, bridgeGuard=BRIDGE_GUARD)
    if candidates is not None:
        plan["hostCandidates"] = candidates
    return plan


def validate_remote_root(value, os_name):
    require(isinstance(value, str) and not re.search(r"[\x00-\x1f\\]", value), "Invalid remote root")
    require((os_name == "windows" and re.fullmatch(r"[A-Za-z]:/[^:]+", value)) or
            (os_name == "macos" and (value.startswith("~/") or value.startswith("/"))),
            "Remote root must be an absolute native path (forward slashes; ~/ allowed on macOS)")
    tail = value[3:] if os_name == "windows" else value[2:] if value.startswith("~/") else value[1:]
    relative_path(tail, "remote root")


def validate_python_path(value, os_name):
    require(isinstance(value, str), "Interpreter must be an absolute native path")
    value = value.replace("\\", "/") if os_name == "windows" else value
    require(re.fullmatch(r"[A-Za-z0-9 :/._()+-]+", value), "Unsafe interpreter path characters")
    if os_name == "windows":
        # Allow the drive colon only, never shell operators, variables or quotes.
        require(re.fullmatch(r"[A-Za-z]:/(?:[A-Za-z0-9 ._()+-]+/)*python[0-9.]*\.exe", value, re.I), "Expected absolute Windows Python executable")
    else:
        require(re.fullmatch(r"/(?:[A-Za-z0-9 ._()+-]+/)*python[0-9.]*", value), "Expected absolute macOS Python executable")
    relative_path(value[3:] if os_name == "windows" else value[1:], "interpreter")
    return value


def validate_windows_bridge(value):
    require(isinstance(value, dict) and set(value) == {"path", "sha256"},
            "Windows bridge must contain exactly path and sha256")
    path, sha256 = value["path"], value["sha256"]
    require(isinstance(path, str) and len(path) <= 260 and ".." not in path and
            re.fullmatch(r"C:/ProgramData/BuildRelease/Invoke-NativeBuildJob[A-Za-z0-9._-]*\.ps1", path, re.I),
            "Bridge path must be a direct-child Invoke-NativeBuildJob*.ps1 under C:/ProgramData/BuildRelease")
    require(isinstance(sha256, str) and re.fullmatch(r"[0-9a-f]{64}", sha256),
            "Bridge sha256 must be exactly 64 lowercase hexadecimal characters")
    return {"path": path, "sha256": sha256}


def load_bridge_config(path, host):
    def unique_object(pairs):
        result = {}
        for key, value in pairs:
            require(key not in result, "Duplicate bridge-config key")
            result[key] = value
        return result

    with Path(path).open("rb") as stream:
        raw = stream.read(16385)
    require(len(raw) <= 16384, "Bridge config exceeds 16 KiB")
    config = json.loads(raw, object_pairs_hook=unique_object)
    require(isinstance(config, dict) and set(config) == {"schemaVersion", "hosts"} and
            type(config["schemaVersion"]) is int and config["schemaVersion"] == 1,
            "Bridge config requires schemaVersion 1 and hosts only")
    hosts = config["hosts"]
    require(isinstance(hosts, dict) and hosts and set(hosts) <= {"pc-marc", "windows11-vm"},
            "Bridge config hosts must be pc-marc or windows11-vm")
    selections = {name: validate_windows_bridge(value) for name, value in hosts.items()}
    require(host in selections, f"Bridge config has no entry for selected host: {host}")
    return selections[host]


def pinned_windows_command(plan, interpreter):
    require(plan.get("bridgeGuard") == BRIDGE_GUARD, "Unknown Windows bridge guard")
    bridge = validate_windows_bridge(plan["windowsBridge"])
    config = dict(bridge, expectedHost=HOSTS[plan["host"]][0], python=interpreter,
                  timeoutSeconds=plan["timeoutSeconds"])
    source = WINDOWS_BRIDGE_GUARD.replace("__CONFIG__", base64.b64encode(json_bytes(config)).decode("ascii"))
    command = subprocess.list2cmdline([
        "C:/Program Files/PowerShell/7/pwsh.exe", "-NoLogo", "-NoProfile", "-NonInteractive",
        "-EncodedCommand", base64.b64encode(source.encode("utf-16-le")).decode("ascii")])
    require(len(command) < 8191, "Pinned bridge command exceeds Windows cmd.exe limit")
    return command


def remote_command(plan, probed_python=None):
    native_os = HOSTS[plan["host"]][1]
    interpreter = plan["remotePython"]
    require("windowsBridge" not in plan or (plan["executionContext"] == "console" and native_os == "windows"),
            "Pinned Windows bridge requires Windows console execution")
    if plan["executionContext"] == "console":
        require(interpreter, "Console interpreter path is unresolved")
        interpreter = validate_python_path(interpreter, native_os)
        if native_os == "windows":
            if "windowsBridge" in plan:
                return pinned_windows_command(plan, interpreter)
            # OpenSSH's verified cmd.exe default shell starts PS7 directly.
            # No PowerShell 5 wrapper/pipeline may decode the binary protocol.
            return subprocess.list2cmdline([
                "C:/Program Files/PowerShell/7/pwsh.exe", "-NoLogo", "-NoProfile", "-NonInteractive",
                "-File", "C:/ProgramData/BuildRelease/Invoke-NativeBuildJob.ps1", "-PythonExecutable", interpreter.replace("/", "\\"),
                "-TimeoutSeconds", str(plan["timeoutSeconds"])])
        return shlex.join(["sudo", "-n", CONSOLE_PYTHON["macbook-pro"],
                           "/usr/local/libexec/build-release/invoke_native_build_job.py", "--python-executable", interpreter,
                           "--timeout-seconds", str(plan["timeoutSeconds"])])
    if interpreter:
        interpreter = validate_python_path(interpreter, native_os)
        if native_os == "windows":
            return subprocess.list2cmdline([interpreter, "-c", LAUNCHER])
        return shlex.join([interpreter, "-c", LAUNCHER])
    require(probed_python in ("py -3", "python", "python3"), "Unverified Python probe result")
    return f'{probed_python} -c "{LAUNCHER}"'


def verify_host(host, actual=None):
    if actual is None:
        os_name = platform.system()
        hostname = platform.node()
        if os_name == "Darwin":
            hostname = run(["scutil", "--get", "LocalHostName"]).stdout.decode().strip()
        process_arch = platform.machine().lower()
        # Windows environment is native OS architecture; reject emulated Python too.
        native_arch = os.environ.get("PROCESSOR_ARCHITEW6432", os.environ.get("PROCESSOR_ARCHITECTURE", process_arch)).lower() if os_name == "Windows" else process_arch
        actual = {"hostname": hostname, "system": os_name, "processArchitecture": process_arch, "nativeArchitecture": native_arch}
    expected, expected_os, expected_arch = HOSTS[host]
    normal_arch = lambda a: {"amd64": "x64", "x86_64": "x64", "aarch64": "arm64"}.get(a.lower(), a.lower())
    require(actual["hostname"].lower() == expected.lower(), f"Host mismatch: expected {expected}, received {actual['hostname']}")
    require(actual["system"] == ("Windows" if expected_os == "windows" else "Darwin"), "Native OS mismatch")
    require(normal_arch(actual["processArchitecture"]) == expected_arch and normal_arch(actual["nativeArchitecture"]) == expected_arch,
            "Native/process architecture mismatch; emulation is not supported")
    return dict(actual, canonicalHostname=expected)


def digest(path):
    h = hashlib.sha256()
    with open(path, "rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def process_alive(pid, created=None):
    """True when pid runs on this host and (Windows) started before `created`; unknown counts as alive."""
    if not isinstance(pid, int) or pid <= 0:
        return True
    if os.name == "nt":
        import ctypes
        from ctypes import wintypes
        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel32.OpenProcess.restype = wintypes.HANDLE
        kernel32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
        kernel32.GetExitCodeProcess.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.DWORD)]
        kernel32.GetProcessTimes.argtypes = [wintypes.HANDLE] + [ctypes.POINTER(wintypes.FILETIME)] * 4
        kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
        handle = kernel32.OpenProcess(0x1000, False, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
        if not handle:
            return ctypes.get_last_error() == 5  # access denied: it exists
        try:
            code = wintypes.DWORD()
            if not kernel32.GetExitCodeProcess(handle, ctypes.byref(code)) or code.value != 259:  # STILL_ACTIVE
                return False
            times = [wintypes.FILETIME() for _ in range(4)]
            if created is not None and kernel32.GetProcessTimes(handle, *[ctypes.byref(t) for t in times]):
                ticks = (times[0].dwHighDateTime << 32) | times[0].dwLowDateTime
                started = ticks / 10_000_000 - 11_644_473_600
                if started > float(created) + 5:
                    return False  # the pid was reused by a newer process
            return True
        finally:
            kernel32.CloseHandle(handle)
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    except OSError:
        return True
    return True


def set_aside_stale_lock(path):
    """Rename a lock whose owner process is gone; returns the new name, or None when it may still be owned."""
    try:
        owner = json.loads(Path(path).read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None
    if not isinstance(owner, dict) or process_alive(owner.get("pid"), owner.get("created")):
        return None
    stale = Path(path).with_name(f"{Path(path).name}.stale-{time.strftime('%Y%m%d-%H%M%S')}-{owner.get('pid')}")
    try:
        os.replace(path, stale)  # kept for inspection, never deleted
    except OSError:
        return None
    return stale


@contextlib.contextmanager
def lock(path):
    path = Path(path)
    try:
        descriptor = os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
    except FileExistsError as exc:
        stale = set_aside_stale_lock(path)
        if stale is None:
            raise RequestError(f"Request lock exists: {path}. Its owner process may still run; inspect it.") from exc
        print(json.dumps({"staleLock": str(stale)}), file=sys.stderr, flush=True)
        try:
            descriptor = os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
        except FileExistsError as again:
            raise RequestError(f"Request lock exists: {path}. Inspect its owner.") from again
    try:
        with os.fdopen(descriptor, "w") as stream:
            json.dump({"pid": os.getpid(), "created": time.time()}, stream)
        yield
    finally:
        path.unlink()  # This request's exclusive lock only.


def ownership(path, identity, create=False):
    marker = Path(path) / ".request-release-owner.json"
    expected = dict(MARKER, **identity)
    if marker.exists():
        require(marker.is_file() and not marker.is_symlink(), f"Unsafe ownership marker: {marker}")
        require(json.loads(marker.read_text("utf-8")) == expected, f"Unrelated ownership marker: {path}")
    else:
        require(create, f"Unknown existing workspace/state: {path}; no adoption/reset performed")
        # Complete before it is visible: a parallel request may read it at once.
        fresh = marker.with_name(f"{marker.name}.{os.getpid()}-{time.monotonic_ns()}")
        fresh.write_text(json.dumps(expected, sort_keys=True), encoding="utf-8")
        os.replace(fresh, marker)


def own_state(state, project):
    """Create the project's state folder, or accept the one that is already ours."""
    created = not state.exists()
    if created:
        try:
            state.mkdir(parents=True)
        except FileExistsError:
            created = False
    # A parallel request may have just made the folder and not yet its marker.
    deadline = time.monotonic() + 5
    while not created and not (state / ".request-release-owner.json").exists() and time.monotonic() < deadline:
        time.sleep(0.1)
    ownership(state, {"project": project}, create=created)


def exclude_owner_marker(path):
    # Called only for newly created native roots or verified task-owned clones.
    # Never alter an existing primary repository's excludes.
    excludes = within(path, path / ".git" / "info" / "exclude")
    excludes.parent.mkdir(exist_ok=True)
    existing = excludes.read_text("utf-8") if excludes.exists() else ""
    if "/.request-release-owner.json" not in existing.splitlines():
        with excludes.open("a", encoding="utf-8") as stream:
            stream.write("\n/.request-release-owner.json\n")


def validate_origin(origin):
    require(isinstance(origin, str) and origin and not re.search(r"[\x00-\x20]", origin) and not re.search(r"://[^/]*@", origin),
            "A credential-free origin URL is required for project identity")


def validate_source_branch(branch):
    if branch is None:
        return
    require(isinstance(branch, str) and branch and branch != "HEAD" and not re.search(r"[\x00-\x20]", branch), "Invalid source branch")
    checked = run(["git", "check-ref-format", "--branch", branch], check=False)
    require(checked.returncode == 0 and checked.stdout.strip() == branch.encode("utf-8"), "Invalid named Git source branch")


def read_exact(stream, size, destination=None):
    remaining = size
    chunks = []
    while remaining:
        chunk = stream.read(min(1024 * 1024, remaining))
        require(bool(chunk), "Truncated transport frame")
        remaining -= len(chunk)
        if destination:
            destination.write(chunk)
        else:
            chunks.append(chunk)
    return b"".join(chunks)


def read_json_line(stream, limit=MAX_JSON):
    line = stream.readline(limit + 1)
    require(len(line) <= limit and line.endswith(b"\n"), "Invalid/oversized JSON transport frame")
    try:
        return json.loads(line)
    except (ValueError, UnicodeError) as exc:
        raise RequestError("Invalid JSON transport frame") from exc


def verify_bundle(root, bundle, commit, expected_hash):
    require(digest(bundle) == expected_hash, "Bundle SHA-256 mismatch")
    git(root, "bundle", "verify", str(bundle))
    heads = git(root, "bundle", "list-heads", str(bundle)).stdout.decode().splitlines()
    require(heads == [f"{commit} refs/heads/request-release-source"], "Bundle source SHA/ref mismatch")


def prepare_worktree(root, manifest, target, commit, bundle, origin=None, main_context=False, older_ok=False):
    parent = within(root, root / manifest["worktreeDirectory"])
    parent.mkdir(parents=True, exist_ok=True)
    path = within(root, parent / ("release-" + target))
    identity = {"project": manifest["project"], "target": target, "root": str(root)}
    if path.exists():
        ownership(path, identity)
        require((path / ".git").is_dir() and not (path / ".git").is_symlink(), "Release workspace must be an independent owned clone")
        require(not git(path, "status", "--porcelain=v1", "--untracked-files=all").stdout.replace(b"?? .request-release-owner.json\n", b""),
                f"Dirty/unknown release worktree: {path}; nothing was reset or cleaned")
    else:
        path.mkdir()
        git(path, "init")
        ownership(path, identity, create=True)
    exclude_owner_marker(path)
    git(path, "fetch", "--no-tags", "--no-write-fetch-head", str(bundle), "refs/heads/request-release-source")
    require(not git(path, "ls-tree", "--name-only", commit, ".request-release-owner.json").stdout,
            "Pinned source must not track the workspace ownership marker")
    if origin:
        current_origin = git(path, "config", "--get", "remote.origin.url", check=False).stdout.decode().strip()
        require(not current_origin or current_origin == origin, "Owned clone has a different origin; preserved")
        if not current_origin:
            git(path, "remote", "add", "origin", origin)
    if main_context:
        require(origin, "Main context requires credential-free canonical origin")
        main_exists = git(path, "show-ref", "--verify", "--quiet", "refs/heads/main", check=False).returncode == 0
        newest = git(path, "rev-parse", "refs/heads/main").stdout.decode().strip() if main_exists else None
        if newest not in (None, commit) and older_ok and git(path, "merge-base", "--is-ancestor", commit, newest, check=False).returncode == 0:
            # A newer commit was built first while this request waited: build the older one beside main.
            git(path, "-c", "advice.detachedHead=false", "checkout", "--detach", commit)
        elif main_exists:
            require(git(path, "merge-base", "--is-ancestor", "refs/heads/main", commit, check=False).returncode == 0,
                    "Owned main cannot fast-forward to requested SHA; no reset performed")
            git(path, "checkout", "main")
            git(path, "merge", "--ff-only", commit)
        else:
            git(path, "checkout", "-b", "main", commit)
    else:
        git(path, "-c", "advice.detachedHead=false", "checkout", "--detach", commit)
    require(git(path, "rev-parse", "HEAD").stdout.decode().strip() == commit, "Worktree SHA mismatch")
    return path


def collect_artifacts(output, patterns):
    output = Path(output)
    require(not output.is_symlink() and output.resolve() == Path(os.path.abspath(output)), "Linked artifact output root forbidden")
    output = output.resolve()
    results = []
    seen = set()
    for pattern in patterns:
        for match in glob.iglob(str(output / pattern), recursive=True):
            path = within(output, Path(match))
            require(path.is_file(), f"Artifact must be an ordinary file: {path}")
            relative = path.relative_to(output).as_posix()
            relative_path(relative, "artifact")
            require(not sensitive_path(relative), "Sensitive/internal artifact path forbidden")
            require(path.stat().st_size <= MAX_ARTIFACT, "Artifact exceeds 16 GiB")
            if relative not in seen:
                require(len(results) < 10000, "Too many artifacts")
                results.append({"path": relative, "size": path.stat().st_size, "sha256": digest(path)})
                seen.add(relative)
    return sorted(results, key=lambda artifact: artifact["path"])


def read_failed_tests(path):
    """Names of failed tests that a project command wrote to BUILD_RELEASE_FAILED_TESTS, one per line.

    Names only: a line that could hold a credential is dropped, other unexpected characters become "?".
    A file with a private key, or in an encoding that would hide a credential, is ignored completely.
    """
    try:
        if path.is_symlink() or not path.is_file():
            return []
        with path.open("rb") as stream:
            raw = stream.read(FAILED_TESTS_BYTES + 1)
    except OSError:
        return []
    if len(raw) > FAILED_TESTS_BYTES:
        raw = raw[:raw.rfind(b"\n") + 1]  # a cut line can no longer be recognised as a credential
    text = raw.decode("utf-16" if raw[:2] in (b"\xff\xfe", b"\xfe\xff") else "utf-8-sig", "replace")
    if "\0" in text or "-----BEGIN" in text:
        return []
    names = []
    for line in text.splitlines():
        name = re.sub(r"[^\w .,:;()\[\]{}<>/\\+#'\"-]", "?", line.strip(), flags=re.ASCII)[:200]
        if name and not SECRET_LINE.search(line) and name not in names:
            names.append(name)
    return names[:FAILED_TESTS_COUNT]


def package_parameters(target, parameters):
    # Values that can change validate/package output; upload-only inputs are excluded.
    names = {m.group(1)[6:] for phase in ("validate", "package") for argv in target["commands"].get(phase, [])
             for arg in argv for m in PLACEHOLDER.finditer(arg) if m.group(1).startswith("param:")}
    return {k: v for k, v in parameters.items() if k in names}


def run_results(lane):
    """(run_dir, result-or-None) for every run in this lane, oldest first."""
    runs = []
    for run_dir in lane.glob("run-*"):
        if not run_dir.is_dir() or run_dir.is_symlink():
            continue
        try:
            result = json.loads((run_dir / "result.json").read_bytes())
        except (OSError, ValueError):
            result = None
        runs.append((run_dir.stat().st_mtime, run_dir, result))
    return [(d, r) for _, d, r in sorted(runs, key=lambda item: (item[0], item[1].name))]


def find_reusable_package(lane, worktree, request, target):
    """Newest successful package run for the same commit, branch context and package inputs."""
    wanted = package_parameters(target, request["parameters"])
    for run_dir, result in reversed(run_results(lane)):
        if not (isinstance(result, dict) and result.get("mode") == "package" and result.get("exitCode") == 0 and
                result.get("commit") == request["commit"] and result.get("sourceBranch", "?") == request["sourceBranch"] and
                isinstance(result.get("parameters"), dict) and package_parameters(target, result["parameters"]) == wanted):
            continue
        try:
            output = within(worktree, Path(result["output"]))
        except RequestError:
            continue
        if not output.is_dir():
            continue
        # Reuse only if every recorded artifact is still present and unchanged.
        current = {a["path"]: a for a in collect_artifacts(output, target["artifacts"])}
        if result.get("artifacts") and all(current.get(a["path"]) == a for a in result["artifacts"]):
            return run_dir, output
    return None


def prune_runs(lane, root):
    """Keep at most RETAIN_RUNS-1 older runs so a new run fits, oldest first.

    Upload runs are release evidence: they are renamed to archived-run-*, never deleted,
    and their clone-local output stays where result.json says it is. A run without a
    readable result may have published before it died, so it is archived too unless its
    request record says it was not an upload."""
    runs = run_results(lane)
    for run_dir, record in runs[:max(0, len(runs) - (RETAIN_RUNS - 1))]:
        within(lane, run_dir)
        if not isinstance(record, dict):
            try:
                record = json.loads((run_dir / "request.json").read_bytes())
            except (OSError, ValueError):
                record = None
        mode = record.get("mode") if isinstance(record, dict) else None
        if mode not in ("validate", "package"):
            archived = within(lane, lane / (ARCHIVE_PREFIX + run_dir.name))
            require(not archived.exists(), f"Archived evidence already exists; preserved: {archived}")
            run_dir.rename(archived)
            continue
        if isinstance(record.get("output"), str):
            clone_run = Path(record["output"]).parent
            with contextlib.suppress(RequestError, OSError):
                # Only the clone-local run folder of the same name inside this project root.
                if clone_run.name == run_dir.name and within(root, clone_run).is_dir():
                    shutil.rmtree(clone_run)
        shutil.rmtree(run_dir)


def execute_commands(worktree, output, request, project_root, phases=None):
    global EXECUTION_STARTED
    results = []
    original_root = Path(project_root).resolve()
    require(Path(worktree).resolve().is_relative_to(original_root), "Execution clone is outside the validated native project root")
    temporary = within(worktree, output.parent / "tmp")
    temporary.mkdir(exist_ok=True)
    # The bridge's own verified interpreter comes first on PATH, so adapters that
    # call plain `python` use it even when the console user's PATH has none.
    environment = dict(os.environ, TMPDIR=str(temporary), TEMP=str(temporary), TMP=str(temporary),
                       BUILD_RELEASE_PROJECT_ROOT=str(original_root),
                       BUILD_RELEASE_FAILED_TESTS=str(output.parent / "failed-tests.txt"),
                       PATH=str(Path(sys.executable).parent) + os.pathsep + os.environ.get("PATH", ""))
    variables = {"output": str(output), "target": request["target"], "commit": request["commit"], "jobs": str(request["jobs"])}
    target = request["manifest"]["targets"][request["target"]]
    for phase in request["phases"] if phases is None else phases:
        for index, argv in enumerate(target["commands"][phase]):
            resolved = interpolate(argv, variables, request["parameters"])
            if resolved[0] in ("python", "python3", "python.exe", "python3.exe"):
                resolved[0] = sys.executable
            started = time.monotonic()
            (output.parent / "failed-tests.txt").unlink(missing_ok=True)  # names belong to the command that fails
            log_path = output.parent / f"{phase}-{index}.log"
            # Drain continuously and retain bounded metadata; never echo logs over SSH.
            try:
                proc = subprocess.Popen(resolved, cwd=worktree, env=environment, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, shell=False)
            except OSError as exc:
                raise RequestError(f"Missing/unusable prerequisite executable: {resolved[0]} ({type(exc).__name__})") from exc
            EXECUTION_STARTED = True  # from here an error is no refusal: a command may have published
            output_hash = hashlib.sha256()
            output_bytes = 0
            with proc.stdout:
                for chunk in iter(lambda: proc.stdout.read(65536), b""):
                    output_hash.update(chunk)
                    output_bytes += len(chunk)
            code = proc.wait()
            with log_path.open("xb") as saved:
                # Adapters may print credentials. Retain diagnostics metadata only;
                # secret-safe detailed diagnostics belong to the canonical adapter.
                saved.write(json_bytes({"outputBytes": output_bytes, "outputSha256": output_hash.hexdigest(),
                                        "exitCode": code, "note": "Raw stdout/stderr omitted to avoid storing credentials"}) + b"\n")
            results.append({"mode": phase, "argv": resolved, "elapsedSeconds": round(time.monotonic() - started, 3), "exitCode": code, "log": str(log_path)})
            if code:
                return results, code
    return results, 0


def remote_main():
    global EXECUTION_STARTED
    EXECUTION_STARTED = False
    wire = sys.stdin.buffer
    request = read_json_line(wire)
    require(isinstance(request, dict), "Invalid request")
    require(sys.version_info >= (3, 10), "Python >=3.10 is required on the execution host")
    require(request["executionContext"] in ("current", "console"), "Invalid execution context")
    validate_origin(request["origin"])
    validate_source_branch(request["sourceBranch"])
    manifest = load_manifest(json_bytes(request["manifest"]))
    require(request["host"] in HOSTS and request["target"] in manifest["targets"], "Invalid request target")
    target = manifest["targets"][request["target"]]
    require(request["host"] in allowed_hosts(target), "Request target/host mismatch")
    native_os, native_arch = HOSTS[request["host"]][1:]
    require(request["mode"] in MODES and request["phases"] == list(MODES[:MODES.index(request["mode"]) + 1]), "Invalid phase sequence")
    require(all(target["commands"].get(p) for p in request["phases"]), "Unsupported mode")
    if request["mode"] == "upload":
        require(target["uploadPolicy"] in ("existing-gates", "draft-only"), "Unsupported upload")
        require(request["sourceBranch"] == "main" or (target["uploadPolicy"] == "draft-only" and request["sourceBranch"] == "feature/ci-test"),
                "Invalid upload source branch")
    require(valid_jobs(request["jobs"], request["mode"]), "Invalid jobs")
    require_auto_jobs_declared(manifest, request["target"], request["jobs"])
    values, missing = resolve_parameters(target, [f"{k}={v}" for k, v in request["parameters"].items()], request["phases"], request["host"])
    require(not missing and values == request["parameters"], "Invalid/unresolved parameters")
    require(re.fullmatch(r"[0-9a-f]{40}", request["commit"]), "Invalid commit")
    require(isinstance(request["bundleSize"], int) and 0 < request["bundleSize"] <= 8 * 1024**3, "Bundle size must be in 1..8 GiB")
    actual = verify_host(request["host"])
    validate_remote_root(request["remoteRoot"], native_os)
    root = Path(request["remoteRoot"]).expanduser()
    require(not root.is_symlink() and root.resolve() == Path(os.path.abspath(root)), "Linked remote project root forbidden")
    root = root.resolve()
    created = not root.exists()
    if created:
        root.mkdir(parents=True)
        git(root, "init")
        ownership(root, {"project": manifest["project"]}, create=True)
    else:
        require((root / ".git").exists() and git(root, "rev-parse", "--show-toplevel").stdout.decode().strip().replace("\\", "/").lower() == root.as_posix().lower(),
                "Existing remote root is not the exact native Git project; no adoption performed")
        require(git(root, "config", "--get", "remote.origin.url", check=False).stdout.strip() == request["origin"].encode() or
                (root / ".request-release-owner.json").exists(), "Existing project origin differs; refusing unrelated directory")
        if (root / ".request-release-owner.json").exists():
            ownership(root, {"project": manifest["project"]})
    if created:
        state = within(root, root / manifest["stateDirectory"])
        own_state(state, manifest["project"])
    else:
        state = prepare_state(root, manifest, request["mode"])
    # Lanes are per executing host OS/architecture, so cross-OS targets never share state.
    lane = within(root, state / (request["target"] + "-" + native_os + "-" + native_arch))
    lane.mkdir(exist_ok=True)
    with lock(lane / "request.lock"):
        # Owner decision 2026-12-03: prune automatically; upload evidence is only archived.
        prune_runs(lane, root)
        require(len(list(lane.glob("run-*"))) < RETAIN_RUNS, f"Request metadata limit reached: {lane}; old runs could not be pruned or archived")
        run_dir = lane / ("run-" + uuid.uuid4().hex)
        run_dir.mkdir()
        # Survives a killed request, so pruning can still tell uploads from builds.
        record = {k: request[k] for k in ("commit", "mode", "target")}
        (run_dir / "request.json").write_bytes(json_bytes(record) + b"\n")
        bundle = run_dir / "source.bundle"
        try:
            with bundle.open("xb") as stream:
                read_exact(wire, request["bundleSize"], stream)
            verify_bundle(root, bundle, request["commit"], request["bundleSha256"])
            # Validate capabilities against transported Git source, never just wire metadata.
            git(root, "fetch", "--no-tags", "--no-write-fetch-head", str(bundle), "refs/heads/request-release-source")
            pinned = load_manifest(git(root, "show", f"{request['commit']}:eng/release-targets.json").stdout)
            require(pinned == manifest, "Manifest differs from pinned source")
            check_pinned_ignores(root, request["commit"], manifest)
            if created:
                require(not git(root, "ls-tree", "--name-only", request["commit"], ".request-release-owner.json").stdout,
                        "Pinned source must not track the workspace ownership marker")
                git(root, "remote", "add", "origin", request["origin"])
                exclude_owner_marker(root)
                if request["sourceBranch"]:
                    git(root, "checkout", "-b", request["sourceBranch"], request["commit"])
                else:
                    git(root, "checkout", "--detach", request["commit"])
            # Check ignored state against pinned source without touching primary index.
            worktree = prepare_worktree(root, manifest, request["target"], request["commit"], bundle, request["origin"],
                                        request["sourceBranch"] == "main", older_ok=request["mode"] in PINNED_MODES)
            ensure_ignored(worktree, manifest)
            clone_state = within(worktree, worktree / manifest["stateDirectory"])
            new_clone_state = not clone_state.exists()
            clone_state.mkdir(parents=True, exist_ok=True)
            ownership(clone_state, {"project": manifest["project"], "target": request["target"]}, create=new_clone_state)
            clone_run = within(worktree, clone_state / run_dir.name)
            clone_run.mkdir()
            output = clone_run / "output"
            output.mkdir()
            (run_dir / "request.json").write_bytes(json_bytes(dict(record, output=str(output))) + b"\n")
            started = time.monotonic()
            phases = list(request["phases"])
            reused = None
            if request.get("reuse") is True and request["mode"] in ("package", "upload"):
                found = find_reusable_package(lane, worktree, request, target)
                if found:
                    # Build once: copy the verified earlier package output; skip validate/package.
                    reused = found[0].name
                    shutil.copytree(found[1], output, dirs_exist_ok=True)
                    phases = [p for p in phases if p == "upload"]
            commands, code = execute_commands(worktree, output, request, root, phases)
            within(worktree, output)
            artifacts = collect_artifacts(output, target["artifacts"]) if code == 0 else []
            require(code != 0 or request["mode"] == "validate" or artifacts,
                    "Package/upload succeeded but produced no allowlisted artifacts in the fresh output directory")
            result = {"schemaVersion": 1, "host": actual, "commit": request["commit"], "target": request["target"],
                      "mode": request["mode"], "commands": commands, "elapsedSeconds": round(time.monotonic() - started, 3),
                      "exitCode": code, "artifacts": artifacts, "output": str(output),
                      "executionContext": request["executionContext"], "pythonExecutable": sys.executable,
                      "parameters": request["parameters"], "sourceBranch": request["sourceBranch"],
                      "phasesExecuted": phases, "reusedFrom": reused}
            failed_tests = read_failed_tests(output.parent / "failed-tests.txt") if code else []
            if failed_tests:
                result["failedTests"] = failed_tests
            (output.parent / "failed-tests.txt").unlink(missing_ok=True)  # never keep the unfiltered file
            (run_dir / "result.json").write_bytes(json_bytes(result) + b"\n")
            sys.stdout.buffer.write(json_bytes(result) + b"\n")
            sys.stdout.buffer.flush()
            if request["retrieveArtifacts"]:
                for artifact in artifacts:
                    path = within(output, output / artifact["path"])
                    require(path.stat().st_size == artifact["size"] and digest(path) == artifact["sha256"], "Artifact changed before retrieval")
                    with path.open("rb") as stream:
                        shutil.copyfileobj(stream, sys.stdout.buffer)
            return code
        finally:
            # Proven request-owned transport only; keep logs/results/output and warm workspace.
            if bundle.exists():
                bundle.unlink()


def remote_entry():
    """Run remote_main on the host and turn a failure into an "error" result."""
    try:
        return remote_main()
    except (RequestError, OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError) as exc:
        error = {"exitCode": 2, "error": str(exc)}
        if EXECUTION_STARTED:
            error["started"] = True
        sys.stdout.buffer.write(json_bytes(error) + b"\n")
        sys.stdout.buffer.flush()
        return 2


def create_bundle(root, commit, path):
    # A temporary bare repo creates the named bundle ref without mutating source refs/index.
    check_source_history(root, commit)
    bare = path.parent / "transport.git"
    run(["git", "init", "--bare", str(bare)])
    git(bare, "-c", "protocol.file.allow=always", "fetch", "--no-tags", "--no-write-fetch-head", str(root), commit)
    git(bare, "update-ref", "refs/heads/request-release-source", commit)
    git(bare, "bundle", "create", str(path), "refs/heads/request-release-source")
    verify_bundle(bare, path, commit, digest(path))


def ssh_args(host, config=None):
    result = ["ssh"]
    if config:
        require(Path(config).is_file(), "--ssh-config must name an existing config file")
        result += ["-F", str(Path(config).resolve())]
    return result + ["-T", "-o", "BatchMode=yes", "-o", "IdentitiesOnly=yes", "-o", "StrictHostKeyChecking=yes",
                     "-o", "ConnectTimeout=15", "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3", host]


def is_local_host(host):
    """True when the selected executor is this machine (runner/dispatcher on a builder)."""
    expected = HOSTS[host][0]
    if platform.system() == "Darwin":
        actual = run(["scutil", "--get", "LocalHostName"], check=False).stdout.decode().strip()
    else:
        actual = os.environ.get("COMPUTERNAME") or platform.node()
    return actual.lower() == expected.lower()


def is_elevated():
    """True when this Windows process holds an elevated administrator token."""
    import ctypes
    return bool(ctypes.windll.shell32.IsUserAnAdmin())


def require_local_bridge_access(plan):
    """The Windows bridge folder is readable by administrators only. Without elevation PowerShell
    cannot open the bridge and prints its usage text, which would look like a corrupt result frame."""
    if (plan["executionContext"] == "console" and HOSTS[plan["host"]][1] == "windows" and
            is_local_host(plan["host"]) and not is_elevated()):
        raise HostUnavailable(f"{HOSTS[plan['host']][0]}: the local build bridge needs an elevated (Run as administrator) "
                              "terminal or agent session; nothing was started")


def transport_argv(ssh, host, command):
    """Run the fixed native command over strict SSH, or directly when the executor is local.
    Local Windows bridges accept an elevated local caller exactly like administrative SSH."""
    if ssh is None:
        return command if HOSTS[host][1] == "windows" else ["/bin/sh", "-c", command]
    return ssh + [command]


def probe_python(ssh, host):
    candidates = ("py -3", "python", "python3") if HOSTS[host][1] == "windows" else ("python3",)
    code = "import sys; print('REQUEST_RELEASE_PYTHON',sys.version_info.major,sys.version_info.minor)"
    findings = []
    for candidate in candidates:
        try:
            proc = subprocess.run(transport_argv(ssh, host, f'{candidate} -c "{code}"'), stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=25)
        except subprocess.TimeoutExpired:
            findings.append(candidate + ": probe timeout")
            continue
        if proc.returncode == 255:
            raise RequestError(f"{HOSTS[host][0]}: strict SSH transport failed (255); Python prerequisites were not verified")
        version = re.fullmatch(rb"REQUEST_RELEASE_PYTHON ([0-9]+) ([0-9]+)\r?\n", proc.stdout)
        if proc.returncode == 0 and version:
            major, minor = map(int, version.groups())
            if (major, minor) >= (3, 10):
                return candidate
            findings.append(f"{candidate}: Python {major}.{minor}")
        else:
            findings.append(f"{candidate}: unavailable/probe exit {proc.returncode}")
    raise RequestError(f"{HOSTS[host][0]}: native Python >=3.10 prerequisite missing ({'; '.join(findings)})")


def receive_artifact(stream, destination, artifact):
    relative_path(artifact["path"], "received artifact")
    require(not sensitive_path(artifact["path"]), "Sensitive/internal received artifact path forbidden")
    require(isinstance(artifact["size"], int) and 0 <= artifact["size"] <= MAX_ARTIFACT, "Invalid artifact size")
    require(isinstance(artifact["sha256"], str) and re.fullmatch(r"[0-9a-f]{64}", artifact["sha256"]), "Invalid artifact SHA-256")
    path = within(destination, Path(destination) / artifact["path"])
    path.parent.mkdir(parents=True, exist_ok=True)
    # Spool verified bytes in destination filesystem; exclusive link installs without overwriting.
    descriptor, name = tempfile.mkstemp(prefix=".request-release-", dir=path.parent)
    temporary = Path(name)
    try:
        with os.fdopen(descriptor, "wb") as output:
            read_exact(stream, artifact["size"], output)
        require(digest(temporary) == artifact["sha256"], "Retrieved artifact SHA-256 mismatch")
        if path.exists():
            require(path.is_file() and path.stat().st_size == artifact["size"] and digest(path) == artifact["sha256"],
                    f"Existing artifact conflicts; preserved: {path}")
        else:
            try:
                os.link(temporary, path)
            except FileExistsError as exc:
                raise RequestError(f"Concurrent artifact destination conflict: {path}") from exc
    finally:
        temporary.unlink()
    return str(path)


def artifact_allowed(path, patterns, casefold=False):
    def matches(parts, pattern):
        if not pattern:
            return not parts
        if pattern[0] == "**":
            return matches(parts, pattern[1:]) or (bool(parts) and not parts[0].startswith(".") and matches(parts[1:], pattern))
        return bool(parts) and (not parts[0].startswith(".") or pattern[0].startswith(".")) and fnmatch.fnmatchcase(parts[0], pattern[0]) and matches(parts[1:], pattern[1:])
    path = path.lower() if casefold else path
    return any(matches(path.split("/"), (p.lower() if casefold else p).split("/")) for p in patterns)


def validate_result(result, plan):
    require(isinstance(result, dict) and "exitCode" in result and "artifacts" in result, "Remote rejected request or returned invalid result")
    require(result["commit"] == plan["commit"] and result["target"] == plan["target"] and result["mode"] == plan["mode"], "Remote result identity mismatch")
    require(result["executionContext"] == plan["executionContext"], "Remote execution context mismatch")
    verify_host(plan["host"], result["host"])
    require(type(result["exitCode"]) is int, "Invalid remote exit code")
    names = result.get("failedTests", [])
    require(isinstance(names, list) and len(names) <= FAILED_TESTS_COUNT and
            all(isinstance(n, str) and 0 < len(n) <= 200 and n.isprintable() for n in names), "Invalid failed test names")
    require(isinstance(result["artifacts"], list) and len(result["artifacts"]) <= 10000, "Invalid artifact manifest")
    target = plan["manifest"]["targets"][plan["target"]]
    seen = set()
    for artifact in result["artifacts"]:
        require(isinstance(artifact, dict), "Invalid artifact record")
        path = relative_path(artifact["path"], "received artifact")
        require(path not in seen and not sensitive_path(path) and artifact_allowed(path, target["artifacts"], target["platform"] == "windows"),
                "Duplicate or non-allowlisted artifact in result")
        require(type(artifact["size"]) is int and 0 <= artifact["size"] <= MAX_ARTIFACT and
                isinstance(artifact["sha256"], str) and re.fullmatch(r"[0-9a-f]{64}", artifact["sha256"]), "Invalid artifact metadata")
        seen.add(path)
    require(result["exitCode"] != 0 or plan["mode"] == "validate" or result["artifacts"], "Successful package/upload returned no artifacts")


def start_deadline(proc, seconds):
    expired = threading.Event()
    def expire():
        if proc.poll() is None:
            expired.set()
            with contextlib.suppress(OSError):
                proc.kill()
    timer = threading.Timer(seconds, expire)
    timer.daemon = True
    timer.start()
    return timer, expired


def check_checkout(root, plan):
    clean_source(root)
    require(git(root, "rev-parse", "HEAD").stdout.decode().strip() == plan["commit"],
            "Non-plan requests require selected checkout HEAD to equal --commit; select a clean checkout at that commit")
    actual_branch = git(root, "symbolic-ref", "--quiet", "--short", "HEAD", check=False).stdout.decode().strip() or None
    require(actual_branch == plan["sourceBranch"], "Source branch changed after planning; submit a fresh request")


def pin_source(root, args, plan):
    """Check the checkout once, before any waiting; then only the exact commit counts.

    The bundle holds committed source only, so later edits cannot reach a validate or
    package build. An upload keeps the checks at the moment it starts."""
    if args.mode not in PINNED_MODES:
        return
    if getattr(args, "source_branch", None) is None:
        check_checkout(root, plan)
        args.commit, args.source_branch = plan["commit"], plan["sourceBranch"] or "-"
    prepare_state(root, plan["manifest"], plan["mode"])


def prepare_state(root, manifest, mode):
    """The project's state folder. A pinned request accepts an existing one on any branch: the
    checkout may have moved to a branch that does not ignore it, and the pinned commit is checked apart."""
    state = within(root, root / manifest["stateDirectory"])
    if mode not in PINNED_MODES or not state.exists():
        ensure_ignored(root, manifest)
    own_state(state, manifest["project"])
    return state


def dispatch(root, args, plan):
    require_local_bridge_access(plan)
    if getattr(args, "source_branch", None) is None:
        check_checkout(root, plan)
    origin = git(root, "config", "--get", "remote.origin.url", check=False).stdout.decode().strip()
    validate_origin(origin)
    # Copy only the credential-free identity; the owned clone's canonical uploader
    # remains responsible for authenticated upstream fetch and branch validation.
    check_pinned_ignores(root, plan["commit"], plan["manifest"])
    state = prepare_state(root, plan["manifest"], plan["mode"])
    with tempfile.TemporaryDirectory(prefix="transport-", dir=state) as scratch:
        within(state, Path(scratch))
        bundle = Path(scratch) / "source.bundle"
        create_bundle(root, plan["commit"], bundle)
        require(bundle.stat().st_size <= 8 * 1024**3, "Source bundle exceeds 8 GiB")
        request = dict(plan, bundleSize=bundle.stat().st_size, bundleSha256=digest(bundle), origin=origin)
        ssh = None if is_local_host(plan["host"]) else ssh_args(plan["host"], args.ssh_config)
        try:
            python = probe_python(ssh, plan["host"]) if plan["executionContext"] == "current" and not plan["remotePython"] else None
        except RequestError as exc:
            raise HostUnavailable(str(exc)) from exc
        command = remote_command(plan, python)
        source = CLIENT_SOURCE or Path(__file__).read_bytes()
        with tempfile.TemporaryFile(dir=scratch) as errors:
            proc = subprocess.Popen(transport_argv(ssh, plan["host"], command), stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=errors)
            started = time.monotonic()
            timer, expired = start_deadline(proc, plan["timeoutSeconds"])
            sent = False  # True once the whole request left this client
            try:
                try:
                    proc.stdin.write(str(len(source)).encode() + b"\n" + source + json_bytes(request) + b"\n")
                    with bundle.open("rb") as stream:
                        shutil.copyfileobj(stream, proc.stdin)
                    proc.stdin.close()
                    sent = True
                    if getattr(args, "request_sent", None):
                        args.request_sent()
                except OSError as exc:
                    # Host preflight can refuse before consuming the source frame.
                    # Windows can report that broken pipe as EINVAL.
                    if not isinstance(exc, BrokenPipeError) and exc.errno != errno.EINVAL:
                        raise
                    with contextlib.suppress(OSError):
                        proc.stdin.close()
                try:
                    result = read_json_line(proc.stdout, MAX_RESULT)
                except RequestError as exc:
                    if not expired.is_set() and time.monotonic() - started >= plan["timeoutSeconds"] - 30:
                        # The host bridge stops a job 10 seconds before the limit. Another host would hang as well.
                        raise RequestError(f"The job was stopped on {plan['host']}: it reached its time limit of "
                                           f"{plan['timeoutSeconds'] // 60} minutes. It was not started on another host.") from exc
                    # No result frame: SSH failed or the host bridge stopped.
                    # Name the exit code; stderr may hold access material and is never echoed.
                    try:
                        code = proc.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        code = None
                    status = "still running" if code is None else f"exit code {code}"
                    detail = f"no result frame ({exc}; transport {status})"
                    # A bridge refusal is only stderr text and exit 125, so after a full request only a
                    # lost SSH connection (255, or still running) or an upload counts as possibly running.
                    if sent and (plan["mode"] == "upload" or code in (None, 255)):
                        what = ("ended without a result; the upload may have run" if plan["mode"] == "upload"
                                else "connection lost; the build may still be running")
                        raise ConnectionLost(f"{HOSTS[plan['host']][0]}: {what} ({detail}). "
                                             "It was not started on another host; check that host before you retry.") from exc
                    raise HostUnavailable(f"{HOSTS[plan['host']][0]}: {detail}") from exc
                if isinstance(result, dict) and "error" in result and result.get("started"):
                    raise RequestError(f"{HOSTS[plan['host']][0]}: failed after its commands started: {result['error']}. "
                                       + ("The upload may have run. " if plan["mode"] == "upload" else "")
                                       + "It was not started on another host.")
                if isinstance(result, dict) and "error" in result:
                    # Refused before any command ran (busy lock, bridge refusal, prerequisite).
                    message = "Remote refusal: " + str(result["error"])
                    raise (HostBusy if busy_refusal(message) else HostUnavailable)(message)
                validate_result(result, plan)
                if args.output_dir:
                    destination = Path(args.output_dir).resolve()
                    destination.mkdir(parents=True, exist_ok=True)
                    for artifact in result["artifacts"]:
                        artifact["localPath"] = receive_artifact(proc.stdout, destination, artifact)
                require(proc.stdout.read(1) == b"", "Unexpected trailing artifact data")
                ssh_code = proc.wait(timeout=30)
                require(ssh_code == (result["exitCode"] & 255), f"SSH/remote exit status mismatch: {ssh_code}")
                return result
            except BaseException:
                with contextlib.suppress(OSError):
                    proc.kill()
                proc.wait()
                if expired.is_set():
                    # Never retried on another host: the remote job may still be running.
                    raise RequestError(f"Request timed out after {plan['timeoutSeconds']} seconds; only the owned SSH client was killed. Remote job may still need cancellation.")
                raise
            finally:
                timer.cancel()


def host_reachable(host, config=None, timeout=4):
    """Cheap TCP check of the host's resolved SSH endpoint; no login, no commands."""
    resolved = run(ssh_args(host, config)[:-1] + ["-G", host], check=False).stdout.decode("utf-8", "replace")
    values = dict(line.split(" ", 1) for line in resolved.splitlines() if " " in line)
    if is_local_host(host):
        return True
    try:
        with socket.create_connection((values.get("hostname", host), int(values.get("port", "22"))), timeout=timeout):
            return True
    except (OSError, ValueError):
        return False


WINDOWS_LOAD_SCRIPT = (
    "$c=1..3|%{(Get-CimInstance Win32_Processor|Measure-Object LoadPercentage -Average).Average;Start-Sleep -Milliseconds 400};"
    "$o=Get-CimInstance Win32_OperatingSystem;"
    "'REQUEST_RELEASE_LOAD {0} {1}' -f [int](($c|Measure-Object -Average).Average),[int]($o.FreePhysicalMemory/1024)")
MAC_LOAD_COMMAND = "sysctl -n hw.ncpu vm.loadavg; vm_stat"


def parse_load(os_name, text):
    """Return {"cpu": percent, "freeGiB": available memory} from a load probe, or None."""
    if os_name == "windows":
        found = re.search(r"REQUEST_RELEASE_LOAD (\d+) (\d+)", text)
        return {"cpu": float(found.group(1)), "freeGiB": round(int(found.group(2)) / 1024, 1)} if found else None
    lines = text.splitlines()
    try:
        cpus = int(lines[0].strip())
        load1 = float(lines[1].strip("{} \t").split()[0])
        page = int(re.search(r"page size of (\d+) bytes", text).group(1))
    except (IndexError, ValueError, AttributeError):
        return None
    pages = sum(int(m.group(2)) for m in re.finditer(r"Pages (free|inactive|speculative|purgeable):\s+(\d+)\.", text))
    return {"cpu": round(min(100.0, load1 * 100 / cpus), 1), "freeGiB": round(pages * page / 1024**3, 1)}


def host_load(host, config=None):
    """Read-only CPU/memory probe of a candidate executor; None when it cannot be measured."""
    os_name = HOSTS[host][1]
    if os_name == "windows":
        encoded = base64.b64encode(WINDOWS_LOAD_SCRIPT.encode("utf-16-le")).decode("ascii")
        command = f"powershell -NoProfile -NonInteractive -EncodedCommand {encoded}"
    else:
        command = MAC_LOAD_COMMAND
    ssh = None if is_local_host(host) else ssh_args(host, config)
    try:
        proc = subprocess.run(transport_argv(ssh, host, command), stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=30)
    except (OSError, subprocess.SubprocessError):
        return None
    return parse_load(os_name, proc.stdout.decode("utf-8", "replace")) if proc.returncode == 0 else None


def overloaded(load):
    return load is not None and (load["cpu"] >= LOAD_LIMITS["cpu"] or load["freeGiB"] < LOAD_LIMITS["freeGiB"])


def faster_wait_active(args):
    # Not tied to load_wait_over: after that wait, a loaded faster host may start, the slowest still comes last.
    return (getattr(args, "load_wait_seconds", 0) or 0) > 0 and not getattr(args, "faster_wait_over", False)


def load_wait_active(args):
    return (getattr(args, "load_wait_seconds", 0) or 0) > 0 and not getattr(args, "load_wait_over", False)


def queued(run_once, args, label):
    """Retry run_once while every candidate is busy, up to --queue-seconds (a local queue),
    and while every candidate is overloaded, up to --load-wait-seconds."""
    start = time.monotonic()
    deadline = start + max(0, getattr(args, "queue_seconds", 0) or 0)
    load_deadline = start + max(0, getattr(args, "load_wait_seconds", 0) or 0)
    faster_deadline = min(load_deadline, start + FASTER_WAIT_SECONDS)
    if deadline > start:
        faster_deadline = min(faster_deadline, deadline)
    announced = load_announced = faster_announced = False
    while True:
        args.waiting_since = start if announced or load_announced or faster_announced else None
        try:
            return run_once()
        except FasterHostBusy as exc:
            limit = max(faster_deadline, deadline) if exc.slowest_overloaded else faster_deadline
            if time.monotonic() + QUEUE_POLL_SECONDS > limit:
                args.faster_wait_over = True
                print(json.dumps({"fasterWaitOver": label, "reason": str(exc)}), file=sys.stderr)
                continue
            if not faster_announced:
                print(json.dumps({"waitingForFasterHost": label, "reason": str(exc), "pollSeconds": QUEUE_POLL_SECONDS}), file=sys.stderr)
                faster_announced = True
            time.sleep(QUEUE_POLL_SECONDS)
        except HostLoaded as exc:
            if time.monotonic() + QUEUE_POLL_SECONDS > load_deadline:
                args.load_wait_over = True
                print(json.dumps({"loadWaitOver": label, "reason": str(exc)}), file=sys.stderr)
                continue
            if not load_announced:
                print(json.dumps({"waitingForLoad": label, "reason": str(exc), "pollSeconds": QUEUE_POLL_SECONDS}), file=sys.stderr)
                load_announced = True
            time.sleep(QUEUE_POLL_SECONDS)
        except HostBusy as exc:
            if time.monotonic() + QUEUE_POLL_SECONDS > deadline:
                raise RequestError(f"{label}: still busy after the queue wait; nothing was started ({exc})") from exc
            if not announced:
                print(json.dumps({"queued": label, "reason": str(exc), "pollSeconds": QUEUE_POLL_SECONDS}), file=sys.stderr)
                announced = True
            time.sleep(QUEUE_POLL_SECONDS)


def dispatch_announced(root, args, plan):
    """Dispatch; when the request waited first, print one "sent" line naming the host.

    A bridge sends nothing back before the end, except a refusal. So nothing proves that the host
    started the request, and it may still refuse after this line. The line comes SENT_LINE_SECONDS
    after the host had everything, or with a result if that is earlier. When the host turns the
    request down after that line, a "notTaken" line withdraws it."""
    since = getattr(args, "waiting_since", None)
    if since is None:
        return dispatch(root, args, plan)
    line = json.dumps({"sent": HOSTS[plan["host"]][0], "afterSeconds": round(time.monotonic() - since)}) + "\n"
    announced = threading.Event()

    def announce():
        announced.set()
        sys.stderr.write(line)
        sys.stderr.flush()

    timer = threading.Timer(SENT_LINE_SECONDS, announce)
    timer.daemon = True
    args.request_sent = timer.start  # dispatch calls it; preparing and sending the source does not count
    try:
        try:
            result = dispatch(root, args, plan)
        finally:
            args.request_sent = None
            timer.cancel()
            if timer.ident is not None:
                timer.join()
    except HostUnavailable:
        if announced.is_set():
            sys.stderr.write(json.dumps({"notTaken": HOSTS[plan["host"]][0]}) + "\n")
            sys.stderr.flush()
        raise
    if not announced.is_set():
        announce()
    return result


def dispatch_auto(root, args, plan):
    return queued(lambda: dispatch_auto_once(root, args, plan), args, "all candidate hosts busy")


def dispatch_auto_once(root, args, plan):
    """Fastest host first (owner priority); skip hosts that are offline, too loaded or
    cannot start the request. When every reachable host is loaded, use the least loaded."""
    attempts = []
    reachable = []
    for host in plan["hostCandidates"]:
        if not host_reachable(host, args.ssh_config):
            attempts.append({"host": host, "status": "offline"})
            continue
        load = host_load(host, args.ssh_config)
        reachable.append((host, load))
    # Loaded hosts move to the end, least loaded first and the slowest last; they are used only when no
    # host with spare capacity could start the request.
    busy = sorted((x for x in reachable if overloaded(x[1])), key=lambda x: (x[0] == SLOWEST_HOST, x[1]["cpu"], -x[1]["freeGiB"]))
    if reachable and len(busy) == len(reachable) and load_wait_active(args):
        raise HostLoaded("every allowed host is over the load limit: " + json.dumps(dict(reachable)))
    order = [h for h, load in reachable if not overloaded(load)] + [h for h, _ in busy]
    loads = dict(reachable)
    for host, load in busy:
        print(json.dumps({"autoDeprioritized": host, "load": load}), file=sys.stderr)
    for host in order:
        waiting = [h for h, _ in busy if h != SLOWEST_HOST] + [a["host"] for a in attempts if a["status"] == "busy"]
        # After an unclear start on another host, trying again could run the same build twice there.
        unclear = any(a["status"] == "unavailable" for a in attempts)
        if host == SLOWEST_HOST and waiting and not unclear and faster_wait_active(args):
            raise FasterHostBusy(f"{', '.join(waiting)} is only busy for now: " + json.dumps({"load": loads, "attempts": attempts}),
                                 slowest_overloaded=overloaded(loads[host]))
        host_plan = resolve_plan(root, args, host_override=host)
        try:
            result = dispatch_announced(root, args, host_plan)
        except HostUnavailable as exc:
            status = "busy" if isinstance(exc, HostBusy) else "unavailable"
            attempts.append({"host": host, "status": status, "reason": str(exc), "load": loads[host]})
            print(json.dumps({"autoFallback": host, "reason": str(exc)}), file=sys.stderr)
            continue
        attempts.append({"host": host, "status": "selected", "load": loads[host], "loaded": overloaded(loads[host])})
        result["hostAttempts"] = attempts
        return result
    if any(a["status"] == "busy" for a in attempts):
        raise HostBusy("No free build slot: " + json.dumps(attempts))
    raise RequestError("No candidate host could start the request: " + json.dumps(attempts))


def dispatch_fixed_once(root, args, plan):
    """One allowed host: wait (via queued) while it is overloaded, then dispatch."""
    if load_wait_active(args):
        load = host_load(plan["host"], args.ssh_config)
        if overloaded(load):
            raise HostLoaded(f"{plan['host']} is over the load limit: " + json.dumps(load))
    return dispatch_announced(root, args, plan)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--target", required=True)
    parser.add_argument("--mode", choices=("plan",) + MODES, default="plan")
    parser.add_argument("--host", choices=tuple(HOSTS) + ("auto",),
                        help="Executor; 'auto' tries PC-MARC, then MacBook-Pro, then WINDOWS11-VM among the target's hosts, moving loaded hosts last")
    parser.add_argument("--queue-seconds", type=int, default=0,
                        help="When every allowed host is busy, wait and retry for up to this many seconds (0 = fail at once)")
    parser.add_argument("--load-wait-seconds", type=int, default=LOAD_WAIT_SECONDS,
                        help="When every allowed host is over the load limit, wait up to this many seconds for one to calm down, then start on the least loaded (0 = no wait)")
    parser.add_argument("--no-reuse", action="store_true",
                        help="Always run validate/package even if a matching earlier package exists on the executor")
    parser.add_argument("--commit")
    parser.add_argument("--source-branch", metavar="BRANCH",
                        help="With --commit, validate/package only: the caller already found the checkout clean at that commit on this branch ('-' = detached); build that commit even when the checkout changed since")
    parser.add_argument("--jobs", type=lambda value: value if value == "auto" else int(value), default=2, metavar="N|auto",
                        help=f"1..{MAX_JOBS}, or auto with --mode validate: only for a target that declares autoJobs")
    parser.add_argument("--output-dir")
    parser.add_argument("--ssh-config")
    parser.add_argument("--bridge-config", help="Explicit local JSON mapping Windows console hosts to protected bridge paths and SHA-256 pins")
    parser.add_argument("--execution-context", choices=("current", "console"), default="current")
    parser.add_argument("--remote-python", help="Exact absolute native interpreter path; console PC-MARC requires this explicitly")
    parser.add_argument("--timeout-seconds", type=int, default=3600, help="SSH execution deadline, 1..86400 seconds; remote job may still need cancellation")
    parser.add_argument("--parameter", action="append", default=[], metavar="NAME=VALUE", help="Declared nonsecret adapter input (repeatable)")
    parser.add_argument("--remote-root", help="Explicit existing native project root; default D:/Projects/<project> or ~/Projects/<project>")
    args = parser.parse_args(argv)
    try:
        global CLIENT_SOURCE
        CLIENT_SOURCE = Path(__file__).read_bytes()
        root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel").stdout.decode().strip()).resolve()
        plan = resolve_plan(root, args)
        pin_source(root, args, plan)
        if args.mode == "plan":
            result = plan
        elif "hostCandidates" in plan:
            result = dispatch_auto(root, args, plan)
        else:
            result = queued(lambda: dispatch_fixed_once(root, args, plan), args, f"{plan['host']} busy")
        print(json.dumps(result, sort_keys=True, indent=2))
        return result.get("exitCode", 0)
    except (RequestError, OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError) as exc:
        print(json.dumps({"exitCode": 2, "error": str(exc)}), file=sys.stderr)
        return 2


if __name__ == "__remote__":
    sys.exit(remote_entry())
elif __name__ == "__main__":
    sys.exit(main())
