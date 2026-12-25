#!/usr/bin/env python3
"""GitHub Actions entry point for the build-release bridge. Python 3.10+, stdlib only.

Runs on a self-hosted `build-dispatch` runner. It builds nothing itself: for every
selected target it calls the vendored eng/request-release.py with --host auto, so
the build runs once on the best available machine (PC-MARC, then MacBook-Pro, then
WINDOWS11-VM) and a later release reuses that package output on the same machine.

Inputs come from environment variables set by .github/workflows/build.yml:
  CI_TARGET      target name or "all" (default all)
  CI_MODE        validate | package | upload | release (default release)
                 release = upload where the target supports it, else package; on a
                 tag, a target that needs a value this run does not have is skipped,
                 because the project's own release command builds and publishes it
  CI_VERSION     optional version; a tag push (GITHUB_REF_TYPE=tag) supplies it
  CI_PARAMETERS  optional extra NAME=VALUE pairs separated by ';'
  GITHUB_TOKEN   read-only token of the run; a tag whose release is already
                 published is not built again
"""
from __future__ import annotations

import json
import os
from pathlib import Path
import re
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request

CLIENT = Path("eng/request-release.py")
SSH_CONFIG = Path.home() / ".ssh" / "build-release" / "config"
STEPS = ("validate", "package", "upload")


def fail(message):
    print(f"::error::{message}", flush=True)
    sys.exit(2)


def git(*args):
    return subprocess.run(["git", *args], check=True, stdout=subprocess.PIPE, text=True).stdout.strip()


def summary(text):
    path = os.environ.get("GITHUB_STEP_SUMMARY")
    if path:
        with open(path, "a", encoding="utf-8") as stream:
            stream.write(text + "\n")
    print(text, flush=True)


def missing_values(target, step, given):
    """Parameters that this step requires and that have neither a value nor a default."""
    phases = STEPS[:STEPS.index(step) + 1]
    # A default for some hosts only is no value: "auto" may pick another host.
    placeholders = re.findall(r"\{param:([^{}]+)\}", json.dumps([target["commands"].get(phase, []) for phase in phases]))
    return sorted(name for name, definition in target.get("parameters", {}).items()
                  if name not in given and "default" not in definition and
                  (name in placeholders or set(definition.get("requiredModes", [])) & set(phases)))


def already_released(tag, token):
    """True only when GitHub says that this tag has a published release. A draft or any doubt means: build."""
    api, repository = os.environ.get("GITHUB_API_URL"), os.environ.get("GITHUB_REPOSITORY")
    if not (token and api and repository):
        return False
    request = urllib.request.Request(f"{api}/repos/{repository}/releases/tags/{urllib.parse.quote(tag, safe='')}",
                                     headers={"Authorization": f"Bearer {token}", "Accept": "application/vnd.github+json"})
    try:
        with urllib.request.urlopen(request, timeout=30) as reply:
            release = json.load(reply)
        return isinstance(release, dict) and release.get("tag_name") == tag and release.get("draft") is False
    except (OSError, ValueError) as error:
        if getattr(error, "code", None) != 404:
            print(f"::warning::Could not look up the release of {tag} ({type(error).__name__}); building", flush=True)
        return False


def version_value(definition, raw):
    # Try the tag as-is (v1.2.3), then without the leading v (1.2.3).
    pattern = definition.get("pattern")
    for value in (raw, raw[1:] if raw[:1] in "vV" else raw):
        if not pattern or re.fullmatch(pattern, value):
            return value
    fail(f"Version {raw!r} does not match the target's version pattern {pattern!r}")


def main():
    manifest = json.loads(Path("eng/release-targets.json").read_text(encoding="utf-8"))
    targets = manifest["targets"]
    wanted = os.environ.get("CI_TARGET", "").strip() or "all"
    mode = os.environ.get("CI_MODE", "").strip() or "release"
    if mode not in ("validate", "package", "upload", "release"):
        fail(f"Unknown mode {mode}")
    version = os.environ.get("CI_VERSION", "").strip()
    is_tag = os.environ.get("GITHUB_REF_TYPE") == "tag"
    token = os.environ.pop("GITHUB_TOKEN", "")  # the builds below never see it
    if is_tag:
        version = version or os.environ["GITHUB_REF_NAME"]
        if mode == "release" and already_released(os.environ["GITHUB_REF_NAME"], token):
            summary(f"Skipped: release {os.environ['GITHUB_REF_NAME']} is already published, so there is nothing to build.")
            sys.exit(0)
    extra = [p.strip() for p in os.environ.get("CI_PARAMETERS", "").split(";") if p.strip()]
    names = list(targets) if wanted == "all" else [wanted]
    for name in names:
        if name not in targets:
            fail(f"Unknown target {name}; choose one of {', '.join(targets)}")

    commit = git("rev-parse", "HEAD")
    # actions/checkout stores the origin without ".git"; builder clones use the
    # canonical ".git" form and the bridge refuses a differing origin.
    origin = git("remote", "get-url", "origin")
    if origin.startswith("https://github.com/") and not origin.endswith(".git"):
        git("remote", "set-url", "origin", origin + ".git")
    needs_main = mode in ("upload", "release")
    if needs_main:
        # Upload gates require local main at the requested commit and that commit on origin/main.
        git("fetch", "--no-tags", "origin", "main")
        if subprocess.run(["git", "merge-base", "--is-ancestor", commit, "origin/main"]).returncode:
            fail(f"{commit} is not on origin/main; releases are built from main only")
        git("checkout", "-q", "-B", "main", commit)

    summary(f"### Build {manifest['project']} `{commit[:12]}` ({mode})\n")
    summary("| Target | Mode | Host | Reused build | Result |\n|---|---|---|---|---|")
    failed = False
    for name in names:
        target = targets[name]
        commands = target["commands"]
        if mode == "release":
            step = "upload" if commands.get("upload") and target["uploadPolicy"] in ("existing-gates", "draft-only") else "package"
        else:
            step = mode
        if not commands.get(step):
            summary(f"| {name} | {step} | - | - | skipped (not supported) |")
            continue
        if is_tag and mode == "release":
            named = {p.partition("=")[0] for p in extra}
            given = named | ({"version"} if version else set())
            missing = missing_values(target, step, given)
            if step == "package":
                # A default for some hosts can still be enough here; the client decides.
                missing = [name for name in missing if not target["parameters"][name].get("hostDefaults")]
            # A misspelled name must still fail, and so must an upload without a package value.
            if missing and named <= set(target.get("parameters", {})) and (
                    step == "package" or not missing_values(target, "package", given)):
                summary(f"| {name} | {step} | - | - | skipped (needs {', '.join(missing)}; use the project's own release command) |")
                continue
        argv = [sys.executable, "-B", str(CLIENT), "--target", name, "--mode", step, "--host", "auto",
                "--execution-context", "console", "--commit", commit,
                # A hung build must not hold a place for hours. An upload is never cut off early.
                "--timeout-seconds", "14400" if step == "upload" else "4500",
                "--queue-seconds", "21600"]
        if SSH_CONFIG.is_file():
            argv += ["--ssh-config", str(SSH_CONFIG)]
        parameters = target.get("parameters", {})
        if version and "version" in parameters:
            argv += ["--parameter", "version=" + version_value(parameters["version"], version)]
        for pair in extra:
            argv += ["--parameter", pair]
        print("::group::" + name, flush=True)
        proc = subprocess.run(argv, stdout=subprocess.PIPE, text=True)
        print(proc.stdout, flush=True)
        print("::endgroup::", flush=True)
        try:
            result = json.loads(proc.stdout)
        except ValueError:
            result = {}
        host = (result.get("host") or {}).get("canonicalHostname", "-") if isinstance(result.get("host"), dict) else "-"
        reused = result.get("reusedFrom") or "no"
        ok = proc.returncode == 0 and result.get("exitCode") == 0
        failed |= not ok
        summary(f"| {name} | {step} | {host} | {reused} | {'ok' if ok else 'FAILED (exit ' + str(proc.returncode) + ')'} |")
        if not ok and result.get("failedTests"):
            print("Failed tests:\n- " + "\n- ".join(result["failedTests"]), flush=True)
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
