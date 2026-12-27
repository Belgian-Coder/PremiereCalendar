"""Step 3: build the release image from the exact committed source archive.

Python equivalent of eng/release/Build-Image.ps1.
"""

from __future__ import annotations

import argparse
import json
import sys
import time
from collections.abc import Sequence
from dataclasses import dataclass
from pathlib import Path
from typing import Any

_RELEASE_DIR = Path(__file__).resolve().parent
if str(_RELEASE_DIR) not in sys.path:
    sys.path.insert(0, str(_RELEASE_DIR))

import release_common as rc  # noqa: E402


@dataclass(frozen=True)
class BuildImagePlan:
    context: rc.ReleaseContext
    expected_revision: str
    verification_path: Path
    build_log_path: Path
    metadata_path: Path
    fingerprints_path: Path
    steps: tuple[str, ...]


def plan_build_image(
    bundle: str | Path,
    expected_revision: str,
    *,
    repo_root: Path | None = None,
) -> BuildImagePlan:
    rc.assert_revision(expected_revision, "ExpectedRevision")
    ctx = rc.get_release_context(bundle, repo_root=repo_root)
    cfg = ctx.config
    verification = ctx.bundle / "source-archive-verification.json"
    build_log = ctx.bundle / "build.log"
    metadata = ctx.bundle / "build-metadata.json"
    fingerprints = ctx.bundle / "tested-source-fingerprints.json"
    steps = (
        f"Require HEAD = {expected_revision}, a clean tracked tree and no untracked source files",
        f"Refuse if {ctx.source_archive}, {verification}, {ctx.image_archive}, {build_log} or {metadata} "
        f"already exist, or if the local tag {cfg['imageTag']} exists",
        f"git -c core.autocrlf=false archive the commit to {ctx.source_archive}, "
        "then verify_source_archive.py against the committed blobs",
        f"docker buildx build --platform linux/amd64 --load -t {cfg['imageTag']} from that archive on stdin "
        f"(local WSL engine), VERSION={cfg['version']}",
        f"docker save -o {ctx.image_archive}; check the revision/version labels; write {metadata}",
    )
    return BuildImagePlan(
        context=ctx,
        expected_revision=expected_revision,
        verification_path=verification,
        build_log_path=build_log,
        metadata_path=metadata,
        fingerprints_path=fingerprints,
        steps=steps,
    )


def apply_build_image(
    plan: BuildImagePlan,
    *,
    session: rc.ReleaseSession | None = None,
) -> dict[str, Any]:
    ctx = plan.context
    cfg = ctx.config
    sess = rc.start_release_session(ctx, script_name=__file__, base_session=session)
    rc.assert_clean_source_at_revision(sess, plan.expected_revision, repo_root=ctx.repo)
    rc.assert_files_absent(
        [ctx.source_archive, plan.verification_path, ctx.image_archive, plan.build_log_path, plan.metadata_path]
    )
    rc.assert_local_docker_available(sess)
    if rc.test_local_docker(sess, "image", "inspect", str(cfg["imageTag"])):
        raise rc.ReleaseError(f"The local candidate tag already exists; refusing to replace it: {cfg['imageTag']}")

    build_id = f"local-release-{cfg['version']}.{plan.expected_revision[:12]}"
    build_time = rc.utc_now_iso()
    rc.invoke_git(
        sess,
        ["-c", "core.autocrlf=false", "archive", "--format=tar", "-o", str(ctx.source_archive), plan.expected_revision],
        repo_root=ctx.repo,
    )

    verify_args: list[str | Path] = [
        _RELEASE_DIR / "verify_source_archive.py",
        "--repo",
        ctx.repo,
        "--revision",
        plan.expected_revision,
        "--archive",
        ctx.source_archive,
        "--output",
        plan.verification_path,
        "--version",
        str(cfg["version"]),
    ]
    if plan.fingerprints_path.exists():
        verify_args.extend(["--tested-fingerprints", plan.fingerprints_path])
    rc.invoke_release_python(sess, verify_args)

    proof = rc.read_json(plan.verification_path)
    if (
        not proof.get("allChecksPass")
        or proof.get("sourceRevision") != plan.expected_revision
        or int((proof.get("verifiedFiles") or {}).get(".cs", 0)) < 1
    ):
        raise rc.ReleaseError("The source archive differs from the committed blobs; the build was not started.")

    wsl_archive = rc.convert_to_wsl_path(ctx.source_archive)
    wsl_log = rc.convert_to_wsl_path(plan.build_log_path)
    started = time.monotonic()
    script = (
        "set -u\n"
        "docker --host unix:///var/run/docker.sock buildx build --builder default --platform linux/amd64 --load \\\n"
        f"  --build-arg VERSION={cfg['version']} --build-arg SOURCE_REVISION={plan.expected_revision} "
        f"--build-arg BUILD_ID={build_id} \\\n"
        f"  --build-arg BUILD_TIME_UTC={build_time} -t {rc.convert_to_shell_quoted(str(cfg['imageTag']))} - "
        f"< {rc.convert_to_shell_quoted(wsl_archive)} > {rc.convert_to_shell_quoted(wsl_log)} 2>&1\n"
    )
    exit_code = rc.invoke_local_shell(sess, script)
    if exit_code != 0:
        if plan.build_log_path.is_file():
            tail = "\n".join(plan.build_log_path.read_text(encoding="utf-8-sig", errors="replace").splitlines()[-45:])
            sys.stderr.write(tail + "\n")
        raise rc.ReleaseError(f"The image build failed (exit {exit_code}).")
    build_ms = round((time.monotonic() - started) * 1000)

    rc.invoke_local_docker(sess, "save", "-o", rc.convert_to_wsl_path(ctx.image_archive), str(cfg["imageTag"]))
    images = rc.invoke_local_docker_json(sess, "image", "inspect", str(cfg["imageTag"]))
    image = images[0]
    labels = (image.get("Config") or {}).get("Labels") or {}
    if (
        labels.get("org.opencontainers.image.revision") != plan.expected_revision
        or labels.get("org.opencontainers.image.version") != cfg["version"]
    ):
        raise rc.ReleaseError("The image source/version labels do not match the release.")

    archive_stat = ctx.image_archive.stat()
    metadata: dict[str, Any] = {
        "version": cfg["version"],
        "sourceRevision": plan.expected_revision,
        "buildId": build_id,
        "buildTimeUtc": build_time,
        "archive": ctx.image_archive.name,
        "bytes": archive_stat.st_size,
        "archiveSha256": rc.get_file_sha256(ctx.image_archive),
        "localImageIdentity": image["Id"],
        "repoDigests": image.get("RepoDigests"),
        "os": image.get("Os"),
        "architecture": image.get("Architecture"),
        "labels": labels,
        "buildMilliseconds": build_ms,
        "buildAndExportMilliseconds": round((time.monotonic() - started) * 1000),
        "localStagingTag": cfg["imageTag"],
        "testedSourceFingerprintsSha256": (
            rc.get_file_sha256(plan.fingerprints_path) if plan.fingerprints_path.exists() else None
        ),
        "sourceArchiveVerificationSha256": rc.get_file_sha256(plan.verification_path),
        "sourceArchiveSha256": rc.get_file_sha256(ctx.source_archive),
        "sdkImage": cfg["sdkImage"],
        "runtimeImage": cfg["runtimeImage"],
    }
    rc.write_new_json(plan.metadata_path, metadata)
    return metadata


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Build the release Docker image from the committed source archive.")
    parser.add_argument("--bundle", required=True)
    parser.add_argument("--expected-revision", required=True)
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true")
    parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        plan = plan_build_image(args.bundle, args.expected_revision)
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_USAGE

    if args.dry_run:
        rc.emit_plan(f"Build-Image {plan.context.bundle_name}", plan.steps, as_json=args.json)
        return rc.EXIT_OK

    try:
        metadata = apply_build_image(plan)
    except rc.ReleaseTimeoutError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_TIMEOUT
    except rc.ReleasePrerequisiteError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_MISSING
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_ERROR

    print(json.dumps(metadata, indent=2))
    return rc.EXIT_OK


if __name__ == "__main__":
    raise SystemExit(main())
