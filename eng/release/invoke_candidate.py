"""Plan, validate, or package an exact committed linux/amd64 release candidate.

Python equivalent of eng/release/Invoke-Candidate.ps1.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import platform
import re
import sys
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from pathlib import Path
from typing import Any

_RELEASE_DIR = Path(__file__).resolve().parent
_ENG_DIR = _RELEASE_DIR.parent
_REPO_ROOT = _ENG_DIR.parent
for _p in (str(_RELEASE_DIR), str(_ENG_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

import harness_common as hc  # noqa: E402
import release_common as rc  # noqa: E402

SHORT_VERSION_RE = re.compile(r"^[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}$")
JOBS_RE = re.compile(r"^(auto|[1-9]|1[0-6])$")
FILE_ATTRIBUTE_REPARSE_POINT = 0x0400


@dataclass(frozen=True)
class CandidateOptions:
    target: str
    mode: str
    revision: str
    output: str | Path
    version: str | None = None
    expected_old_version: str | None = None
    expected_old_digest: str | None = None
    expected_stack_revision: int = 0
    jobs: str = "auto"
    wsl_distribution: str = "Ubuntu-24.04"
    postgres19_candidate: bool = False


@dataclass(frozen=True)
class CandidatePlan:
    options: CandidateOptions
    repo_root: Path
    output_path: Path
    bundle_name: str
    bundle_root: Path
    bundle: Path
    resource_prefix: str
    commands: dict[str, list[str]]
    payload: dict[str, Any]


def new_candidate_request_binding(options: CandidateOptions) -> dict[str, Any]:
    return {
        "schema": 3,
        "sourceRevision": options.revision,
        "target": options.target,
        "version": options.version,
        "oldVersion": options.expected_old_version,
        "oldDigest": options.expected_old_digest,
        "stackRevision": options.expected_stack_revision,
        "jobs": options.jobs,
        "wslDistribution": options.wsl_distribution,
        "postgres19Candidate": bool(options.postgres19_candidate),
    }


def _has_reparse_or_symlink(path: Path) -> bool:
    if path.is_symlink():
        return True
    try:
        st = os.lstat(path)
    except OSError:
        return False
    return bool(getattr(st, "st_file_attributes", 0) & FILE_ATTRIBUTE_REPARSE_POINT)


def _acquire_exclusive_lock(path: Path) -> Any:
    handle = path.open("a+b")
    try:
        if os.name == "nt":
            import msvcrt

            handle.seek(0)
            msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl

            fcntl.flock(handle.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
    except OSError as exc:
        handle.close()
        raise rc.ReleaseError(f"Candidate output directory is already locked: {path}") from exc
    return handle


def _release_lock(handle: Any) -> None:
    try:
        if os.name == "nt":
            import msvcrt

            handle.seek(0)
            msvcrt.locking(handle.fileno(), msvcrt.LK_UNLCK, 1)
        else:
            import fcntl

            fcntl.flock(handle.fileno(), fcntl.LOCK_UN)
    except OSError:
        pass
    finally:
        handle.close()


def plan_candidate(
    options: CandidateOptions,
    *,
    repo_root: Path | None = None,
    git_runner: Callable[..., hc.GitMetadataResult] | None = None,
    is_windows: bool | None = None,
) -> CandidatePlan:
    if options.target != "linux-amd64":
        raise rc.ReleaseError(f"Unsupported target: {options.target!r}")
    if options.mode not in ("plan", "validate", "package", "upload"):
        raise rc.ReleaseError(f"Unsupported mode: {options.mode!r}")
    rc.assert_revision(options.revision, "Revision")
    if options.version is not None and not SHORT_VERSION_RE.fullmatch(options.version):
        raise rc.ReleaseError("Version must match 1.2.3 (1-6 digits per component).")
    if options.expected_old_version is not None and not SHORT_VERSION_RE.fullmatch(options.expected_old_version):
        raise rc.ReleaseError("ExpectedOldVersion must match 1.2.3.")
    if options.expected_old_digest is not None and not rc.DIGEST_RE.fullmatch(options.expected_old_digest):
        raise rc.ReleaseError("ExpectedOldDigest must match ^sha256:[0-9a-f]{64}$.")
    if not (0 <= options.expected_stack_revision <= 1_000_000):
        raise rc.ReleaseError("ExpectedStackRevision must be between 0 and 1000000.")
    if not JOBS_RE.fullmatch(options.jobs):
        raise rc.ReleaseError("Jobs must be auto or 1-16.")
    if not rc.WSL_DISTRO_RE.fullmatch(options.wsl_distribution):
        raise rc.ReleaseError(f"Invalid WSL distribution: {options.wsl_distribution!r}")

    raw_output = str(options.output)
    if not os.path.isabs(raw_output) and not rc.WINDOWS_DRIVE_RE.fullmatch(raw_output):
        raise rc.ReleaseError("-Output/--output must be an absolute request-directory path.")

    root = (repo_root or _REPO_ROOT).resolve()
    hc.get_harness_context(root, git_runner=git_runner)

    win = (os.name == "nt") if is_windows is None else is_windows
    output_path = Path(os.path.abspath(raw_output))
    artifacts_prefix = str((root / "artifacts").resolve(strict=False)).rstrip("\\/") + os.sep
    out_cmp = str(output_path).lower() if win else str(output_path)
    pref_cmp = artifacts_prefix.lower() if win else artifacts_prefix
    if not out_cmp.startswith(pref_cmp):
        raise rc.ReleaseError("-Output/--output must stay under this checkout's artifacts directory.")

    if options.mode == "upload":
        raise rc.ReleaseRefusalError(
            "Candidate upload is unsupported: no draft destination exists. Use the separately authorized "
            "production load_image.py runbook with all existing gates; feature/ci-test must not upload "
            "production artifacts."
        )

    identity = str(output_path).lower() if win else str(output_path)
    hash_input = f"{identity}{options.revision}|pg19={options.postgres19_candidate}".encode()
    suffix = hashlib.sha256(hash_input).hexdigest()[:12]
    bundle_version = options.version or "<version>"
    bundle_name = f"{bundle_version}-candidate-{suffix}"
    bundle_root = output_path / "release"
    bundle = bundle_root / bundle_name
    resource_prefix = f"pcc{suffix}"
    py_exe = sys.executable

    init_cmd = [
        py_exe,
        "-B",
        str(_RELEASE_DIR / "initialize_release.py"),
        "--version",
        options.version or "",
        "--bundle-name",
        bundle_name,
        "--bundle-root",
        str(bundle_root),
        "--resource-prefix",
        resource_prefix,
        "--expected-old-version",
        options.expected_old_version or "",
        "--expected-old-digest",
        options.expected_old_digest or "",
        "--expected-stack-revision",
        str(options.expected_stack_revision),
    ]
    if options.postgres19_candidate:
        init_cmd.append("--postgres19-candidate")

    commands: dict[str, list[str]] = {
        "initialize": init_cmd,
        "validate": [
            py_exe,
            "-B",
            str(_RELEASE_DIR / "invoke_release_tests.py"),
            "--bundle",
            str(bundle),
            "--expected-revision",
            options.revision,
            "--cpus",
            options.jobs,
            "--max-threads",
            options.jobs,
            "--build-max-cpu-count",
            options.jobs,
            "--wsl-distribution",
            options.wsl_distribution,
        ],
        "package": [
            py_exe,
            "-B",
            str(_RELEASE_DIR / "build_image.py"),
            "--bundle",
            str(bundle),
            "--expected-revision",
            options.revision,
        ],
    }
    payload: dict[str, Any] = {
        "Target": options.target,
        "Revision": options.revision,
        "Output": str(output_path),
        "Builder": f"Windows x64 / {options.wsl_distribution} WSL / local Docker socket",
        "RequiredInput": "Version, ExpectedOldVersion, ExpectedOldDigest and ExpectedStackRevision "
        "(real version/installed baseline)",
        "Commands": commands,
        "Jobs": options.jobs,
        "Postgres19Candidate": bool(options.postgres19_candidate),
        "UploadSupported": False,
        "ReleaseAccepted": False,
        "ArtifactManifest": str(bundle / "candidate-artifacts.json"),
    }
    return CandidatePlan(
        options=options,
        repo_root=root,
        output_path=output_path,
        bundle_name=bundle_name,
        bundle_root=bundle_root,
        bundle=bundle,
        resource_prefix=resource_prefix,
        commands=commands,
        payload=payload,
    )


def apply_candidate(
    plan: CandidatePlan,
    *,
    session: rc.ReleaseSession | None = None,
    command_runner: Callable[[Sequence[str]], rc.SubprocessResult] | None = None,
    is_windows_x64: bool | None = None,
) -> dict[str, Any]:
    opts = plan.options
    win_x64 = (
        (os.name == "nt" and platform.machine().lower() in ("amd64", "x86_64"))
        if is_windows_x64 is None
        else is_windows_x64
    )
    if not win_x64:
        raise rc.ReleasePrerequisiteError(
            "Candidate execution requires the supported Windows x64 / Ubuntu-24.04 WSL builder. "
            "Native macOS/ARM64 execution is not qualified; use --mode plan for a read-only preview."
        )
    if (
        not opts.version
        or not opts.expected_old_version
        or not opts.expected_old_digest
        or opts.expected_stack_revision < 1
    ):
        raise rc.ReleaseError(
            "Supply --version, --expected-old-version, --expected-old-digest and --expected-stack-revision "
            "using the real version and installed baseline."
        )

    ancestor = plan.output_path
    while not ancestor.exists():
        parent = ancestor.parent
        if parent == ancestor:
            break
        ancestor = parent
    root_cmp = str(plan.repo_root).lower() if os.name == "nt" else str(plan.repo_root)
    while True:
        anc_cmp = str(ancestor).lower() if os.name == "nt" else str(ancestor)
        if anc_cmp == root_cmp:
            break
        if _has_reparse_or_symlink(ancestor):
            raise rc.ReleaseError("Candidate output must not traverse a linked directory.")
        parent = ancestor.parent
        if parent == ancestor:
            break
        ancestor = parent

    sess = (
        rc.ReleaseSession(repo_root=plan.repo_root, wsl_distribution=opts.wsl_distribution)
        if session is None
        else session
    )
    sess.repo_root = plan.repo_root
    sess.wsl_distribution = opts.wsl_distribution
    rc.assert_clean_source_at_revision(sess, opts.revision, repo_root=plan.repo_root)

    def run_cmd(argv: Sequence[str]) -> None:
        child_env = {**os.environ, "PREMIERE_RELEASE_WSL_DISTRIBUTION": opts.wsl_distribution}
        if command_runner is not None:
            res = command_runner(argv)
        else:
            res = rc.run_subprocess_with_tree_kill(argv, env=child_env, timeout_seconds=3600.0)
        if res.timed_out:
            raise rc.ReleaseTimeoutError(f"Command timed out (tree killed: {res.tree_killed}): {argv[0]}")
        if res.returncode != 0:
            detail = res.stderr.strip()
            msg = f"Command failed (exit {res.returncode}): {' '.join(str(a) for a in argv)}"
            if detail:
                msg += f" stderr: {detail}"
            raise rc.ReleaseError(msg)

    plan.output_path.mkdir(parents=True, exist_ok=True)
    lock_handle = _acquire_exclusive_lock(plan.output_path / "candidate.lock")
    try:
        binding = new_candidate_request_binding(opts)
        binding_path = plan.output_path / "candidate-request.json"
        if binding_path.exists():
            existing = rc.read_json(binding_path)
            for key, expected_val in binding.items():
                if str(existing.get(key)) != str(expected_val):
                    raise rc.ReleaseError(f"Request output is already bound to different {key}.")
        else:
            if plan.bundle_root.exists():
                raise rc.ReleaseError("Request output already contains release data without a matching source binding.")
            rc.write_new_json(binding_path, binding)
            run_cmd(plan.commands["initialize"])

        ctx = rc.get_release_context(plan.bundle, repo_root=plan.repo_root)
        manifest_path = plan.bundle / "candidate-artifacts.json"
        cfg = ctx.config
        if (
            cfg.get("version") != opts.version
            or cfg.get("oldVersion") != opts.expected_old_version
            or cfg.get("oldImageDigest") != opts.expected_old_digest
            or cfg.get("expectedStackRevision") != opts.expected_stack_revision
            or bool(cfg.get("postgres19Candidate")) != bool(opts.postgres19_candidate)
        ):
            raise rc.ReleaseError("Initialized release configuration differs from the request parameters.")

        postgres_image = str(cfg["postgresImage"])
        if opts.mode == "validate" and not rc.test_local_docker(sess, "image", "inspect", postgres_image):
            rc.invoke_local_docker(sess, "pull", "--quiet", postgres_image)

        if opts.mode == "validate":
            sdk_version = str(rc.read_json(plan.repo_root / "global.json")["sdk"]["version"])
            dev_image = "premierecalendar-dev-app:latest"
            if rc.test_local_docker(sess, "image", "inspect", dev_image):
                env_json = "".join(
                    rc.invoke_local_docker(sess, "image", "inspect", "--format", "{{json .Config.Env}}", dev_image)
                )
                dev_settings = json.loads(env_json) if env_json else []
            else:
                dev_settings = []
            if f"DOTNET_SDK_VERSION={sdk_version}" not in dev_settings:
                run_cmd(
                    [
                        sys.executable,
                        "-B",
                        str(_ENG_DIR / "wsl_docker.py"),
                        "build",
                        "--wsl-distribution",
                        opts.wsl_distribution,
                    ]
                )

        if opts.mode == "package":
            rc.assert_files_absent([manifest_path])

        run_cmd(plan.commands[opts.mode])

        if opts.mode == "package":
            metadata = rc.read_json(plan.bundle / "build-metadata.json")
            archive_hash = rc.get_file_sha256(ctx.image_archive)
            if (
                metadata.get("sourceRevision") != opts.revision
                or metadata.get("os") != "linux"
                or metadata.get("architecture") != "amd64"
                or metadata.get("archiveSha256") != archive_hash
            ):
                raise rc.ReleaseError("Candidate artifact identity does not match the requested source/platform/hash.")
            manifest = {
                "schema": 1,
                "target": opts.target,
                "sourceRevision": opts.revision,
                "candidateOnly": True,
                "releaseAccepted": False,
                "uploaded": False,
                "postgres19Candidate": bool(opts.postgres19_candidate),
                "artifacts": [
                    {
                        "path": ctx.image_archive.name,
                        "bytes": ctx.image_archive.stat().st_size,
                        "sha256": archive_hash,
                        "imageIdentity": metadata.get("localImageIdentity"),
                    }
                ],
                "buildEvidence": "build-metadata.json",
                "acceptance": "Separate full regression/browser, vulnerability/SBOM, review, backup and "
                "exact-image runtime gates remain required.",
            }
            rc.write_new_json(manifest_path, manifest)
            return manifest

        return {"mode": opts.mode, "bundle": str(plan.bundle), "status": "ok"}
    finally:
        _release_lock(lock_handle)


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Plan, validate, or package a linux/amd64 release candidate.")
    parser.add_argument("--target", required=True, choices=["linux-amd64"])
    parser.add_argument("--mode", required=True, choices=["plan", "validate", "package", "upload"])
    parser.add_argument("--revision", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument("--version", default=None)
    parser.add_argument("--expected-old-version", default=None)
    parser.add_argument("--expected-old-digest", default=None)
    parser.add_argument("--expected-stack-revision", type=int, default=0)
    parser.add_argument("--jobs", default="auto")
    parser.add_argument("--wsl-distribution", default="Ubuntu-24.04")
    parser.add_argument("--postgres19-candidate", choices=["false", "true"], default="false")
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true")
    parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    opts = CandidateOptions(
        target=args.target,
        mode=args.mode,
        revision=args.revision,
        output=args.output,
        version=args.version,
        expected_old_version=args.expected_old_version,
        expected_old_digest=args.expected_old_digest,
        expected_stack_revision=args.expected_stack_revision,
        jobs=args.jobs,
        wsl_distribution=args.wsl_distribution,
        postgres19_candidate=(args.postgres19_candidate == "true"),
    )
    try:
        plan = plan_candidate(opts)
    except rc.ReleaseRefusalError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_REFUSED
    except (rc.ReleaseError, hc.HarnessError) as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_USAGE

    if opts.mode == "plan" or args.dry_run:
        print(json.dumps(plan.payload, indent=2))
        return rc.EXIT_OK

    try:
        result = apply_candidate(plan)
    except rc.ReleaseRefusalError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_REFUSED
    except rc.ReleaseTimeoutError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_TIMEOUT
    except rc.ReleasePrerequisiteError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_MISSING
    except (rc.ReleaseError, hc.HarnessError) as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_ERROR

    print(json.dumps(result, indent=2))
    return rc.EXIT_OK


if __name__ == "__main__":
    raise SystemExit(main())
