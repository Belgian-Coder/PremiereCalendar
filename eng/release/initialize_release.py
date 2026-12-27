"""Step 0 of a local release: create the evidence bundle and release-config.json.

Python equivalent of eng/release/Initialize-Release.ps1. Reads pinned images
from Dockerfile and compose.yaml, and schema version from Directory.Build.props.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import sys
from collections.abc import Sequence
from dataclasses import dataclass
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

_RELEASE_DIR = Path(__file__).resolve().parent
_REPO_ROOT = _RELEASE_DIR.parent.parent
if str(_RELEASE_DIR) not in sys.path:
    sys.path.insert(0, str(_RELEASE_DIR))

import release_common as rc  # noqa: E402

BUNDLE_NAME_RE = re.compile(r"^[0-9A-Za-z][0-9A-Za-z._-]{0,63}$")
IMAGE_TAG_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}(:[A-Za-z0-9_.-]{1,64})?$")
RESOURCE_PREFIX_RE = re.compile(r"^[a-z][a-z0-9]{2,23}$")
SUBNET_PREFIX_RE = re.compile(r"^10\.(13[0-9]|14[0-9])$")
CONTAINER_NAME_RE = re.compile(r"^[A-Za-z0-9_.-]+$")
REQUIRED_SETTING_KEY_RE = re.compile(r"^[A-Za-z0-9_.:-]*$")
SECRET_SETTING_KEY_RE = re.compile(r"(?i)(key|secret|token|password|pwd|credential|clientid|connectionstring)$")
PINNED_REF_RE = re.compile(r"^.+@sha256:[0-9a-f]{64}$")

DEFAULT_TRIVY_IMAGE = (
    "aquasec/trivy:0.76.2@sha256:8f6bb947dbc528902e11f2f5be52f7b519f6a39d5d148f41166f2040499768fb"
)
DEFAULT_SYFT_IMAGE = (
    "anchore/syft:v1.57.2@sha256:e97e20b6e6d1699c60296b66ab337941724f9bd06ac279d893eda89601fc4b2a"
)


@dataclass(frozen=True)
class InitializeReleaseOptions:
    version: str
    expected_old_version: str
    expected_old_digest: str
    expected_stack_revision: int
    bundle_name: str | None = None
    bundle_root: Path | None = None
    image_tag: str | None = None
    resource_prefix: str | None = None
    subnet_prefix: str = "10.139"
    subnet_octet: int = 0
    expected_old_source_revision: str | None = None
    expected_old_schema_version: int = -1
    stack_id: int = 20
    endpoint_id: int = 2
    app_container: str = "premierecalendar-app-1"
    database_container: str = "premierecalendar-db-1"
    backup_container: str = "premierecalendar-backup-1"
    direct_url: str = "http://192.168.68.20:18084"
    private_url: str = "https://premiere.home.belgiancoder.be"
    required_computer_name: str = "WINDOWS11-VM"
    required_setting_key: str = ""
    required_setting_value: str = ""
    nas_backup_share: str | None = None
    private_backup_root: str | None = None
    nas_release_root: str | None = None
    compose_root: str | None = None
    portainer_api_script: str | None = None
    postgres19_candidate: bool = False
    trivy_image: str = DEFAULT_TRIVY_IMAGE
    syft_image: str = DEFAULT_SYFT_IMAGE


@dataclass(frozen=True)
class InitializeReleasePlan:
    bundle_path: Path
    private_path: Path
    installed_path: Path
    config: dict[str, Any]
    steps: tuple[str, ...]


def plan_initialize_release(
    options: InitializeReleaseOptions,
    *,
    repo_root: Path | None = None,
) -> InitializeReleasePlan:
    root = (repo_root or _REPO_ROOT).resolve()
    rc.assert_version(options.version, "Version")
    rc.assert_version(options.expected_old_version, "ExpectedOldVersion")
    if not rc.DIGEST_RE.fullmatch(options.expected_old_digest):
        raise rc.ReleaseError("ExpectedOldDigest must match ^sha256:[0-9a-f]{64}$.")
    if not (1 <= options.expected_stack_revision <= 1_000_000):
        raise rc.ReleaseError("ExpectedStackRevision must be between 1 and 1000000.")
    if not SUBNET_PREFIX_RE.fullmatch(options.subnet_prefix):
        raise rc.ReleaseError("SubnetPrefix must be in 10.130-10.149.")
    if not (0 <= options.subnet_octet <= 240):
        raise rc.ReleaseError("SubnetOctet must be between 0 and 240.")
    if options.expected_old_source_revision and not rc.HEX40_RE.fullmatch(options.expected_old_source_revision):
        raise rc.ReleaseError("ExpectedOldSourceRevision must be a 40-character lowercase commit SHA.")
    if not (-1 <= options.expected_old_schema_version <= 100_000):
        raise rc.ReleaseError("ExpectedOldSchemaVersion must be between -1 and 100000.")
    if not (1 <= options.stack_id <= 100_000) or not (1 <= options.endpoint_id <= 100_000):
        raise rc.ReleaseError("StackId and EndpointId must be between 1 and 100000.")
    for label, value in (
        ("AppContainer", options.app_container),
        ("DatabaseContainer", options.database_container),
        ("BackupContainer", options.backup_container),
    ):
        if not CONTAINER_NAME_RE.fullmatch(value):
            raise rc.ReleaseError(f"{label} contains unsafe characters: {value!r}")
    if not REQUIRED_SETTING_KEY_RE.fullmatch(options.required_setting_key):
        raise rc.ReleaseError("RequiredSettingKey contains unsafe characters.")
    if not PINNED_REF_RE.fullmatch(options.trivy_image) or not PINNED_REF_RE.fullmatch(options.syft_image):
        raise rc.ReleaseError("TrivyImage and SyftImage must be digest-pinned (@sha256:...).")

    bundle_name = options.bundle_name.strip() if options.bundle_name else options.version
    if not BUNDLE_NAME_RE.fullmatch(bundle_name):
        raise rc.ReleaseError(f"Invalid BundleName: {bundle_name!r}")
    if not bundle_name.startswith(options.version):
        raise rc.ReleaseError(
            f"-BundleName/--bundle-name must start with the version ({options.version}), "
            f"for example {options.version}-candidate2."
        )

    image_tag = options.image_tag.strip() if options.image_tag else f"premierecalendar:{bundle_name}"
    if not IMAGE_TAG_RE.fullmatch(image_tag):
        raise rc.ReleaseError(f"Invalid ImageTag: {image_tag!r}")

    resource_prefix = (
        options.resource_prefix.strip()
        if options.resource_prefix
        else "pcrel" + re.sub(r"[^0-9a-zA-Z]", "", bundle_name).lower()
    )
    if len(resource_prefix) > 24:
        raise rc.ReleaseError(
            f"The derived resource prefix '{resource_prefix}' is longer than 24 characters; pass --resource-prefix."
        )
    if not RESOURCE_PREFIX_RE.fullmatch(resource_prefix):
        raise rc.ReleaseError(f"Invalid ResourcePrefix: {resource_prefix!r}")

    if SECRET_SETTING_KEY_RE.search(options.required_setting_key):
        raise rc.ReleaseError(
            f"RequiredSettingKey '{options.required_setting_key}' looks like a secret; "
            "its value would be published in the release records."
        )
    if bool(options.required_setting_key) != bool(options.required_setting_value):
        raise rc.ReleaseError("RequiredSettingKey and RequiredSettingValue must be given together.")

    defaults = rc.get_release_defaults()
    subnet_octet = options.subnet_octet
    if subnet_octet == 0:
        name_hash = hashlib.sha256(bundle_name.encode("utf-8")).digest()
        subnet_octet = 20 + (name_hash[0] % 70) * 3

    images = rc.get_pinned_images(root, postgres19_candidate=options.postgres19_candidate)
    schema = rc.get_database_schema_version(root)
    old_schema = schema if options.expected_old_schema_version < 0 else options.expected_old_schema_version
    if old_schema > schema:
        raise rc.ReleaseError(f"The installed schema ({old_schema}) is newer than this source's schema ({schema}).")

    bundle_root = (options.bundle_root or (root / "artifacts" / "release")).resolve(strict=False)
    bundle_path = Path(os.path.abspath(str(bundle_root / bundle_name))).resolve(strict=False)
    config: dict[str, Any] = {
        "schema": 1,
        "createdUtc": datetime.now(UTC).isoformat().replace("+00:00", "Z"),
        "version": options.version,
        "bundleName": bundle_name,
        "imageTag": image_tag,
        "resourcePrefix": resource_prefix,
        "subnetPrefix": options.subnet_prefix,
        "subnetOctet": subnet_octet,
        "oldVersion": options.expected_old_version,
        "oldImageDigest": options.expected_old_digest,
        "oldSourceRevision": options.expected_old_source_revision or None,
        "oldSchemaVersion": old_schema,
        "databaseSchemaVersion": schema,
        "stackId": options.stack_id,
        "endpointId": options.endpoint_id,
        "expectedStackRevision": options.expected_stack_revision,
        "appContainer": options.app_container,
        "databaseContainer": options.database_container,
        "backupContainer": options.backup_container,
        "directUrl": options.direct_url.rstrip("/"),
        "privateUrl": options.private_url.rstrip("/"),
        "requiredComputerName": options.required_computer_name,
        "requiredSettingKey": options.required_setting_key or None,
        "requiredSettingValue": options.required_setting_value if options.required_setting_key else None,
        "nasBackupShare": options.nas_backup_share or defaults["NasBackupShare"],
        "privateBackupRoot": options.private_backup_root or defaults["PrivateBackupRoot"],
        "nasReleaseRoot": options.nas_release_root or defaults["NasReleaseRoot"],
        "composeRoot": options.compose_root or defaults["ComposeRoot"],
        "portainerApiScript": options.portainer_api_script or defaults["PortainerApi"],
        "sdkImage": images.sdk,
        "runtimeImage": images.runtime,
        "postgresImage": images.postgres,
        "postgres19Candidate": bool(options.postgres19_candidate),
        "trivyImage": options.trivy_image,
        "syftImage": options.syft_image,
    }
    subnet0 = rc.get_release_subnet(config, 0)
    private_path = Path(f"{bundle_path}.private")
    installed_path = bundle_path / "installed"
    steps = (
        f"Create the evidence bundle {bundle_path} (public evidence), {private_path} (restricted evidence) "
        f"and {installed_path}",
        f"Write {bundle_path / 'release-config.json'} (refuses to overwrite an existing one)",
        f"Version {options.version}, image tag {image_tag}, resource prefix {resource_prefix}, "
        f"subnets {subnet0}, .../1, .../2 (explicit /24s)",
        f"Replaces v{options.expected_old_version} ({options.expected_old_digest}) in stack {options.stack_id} "
        f"revision {options.expected_stack_revision} on endpoint {options.endpoint_id}; schema {old_schema} -> {schema}",
        f"Pins read from the repository: SDK {images.sdk}; PostgreSQL {images.postgres} "
        f"(candidate mode: {bool(options.postgres19_candidate)})",
    )
    return InitializeReleasePlan(
        bundle_path=bundle_path,
        private_path=private_path,
        installed_path=installed_path,
        config=config,
        steps=steps,
    )


def apply_initialize_release(plan: InitializeReleasePlan) -> dict[str, Any]:
    config_path = plan.bundle_path / "release-config.json"
    rc.assert_files_absent([config_path])
    plan.bundle_path.mkdir(parents=True, exist_ok=True)
    plan.private_path.mkdir(parents=True, exist_ok=True)
    plan.installed_path.mkdir(parents=True, exist_ok=True)
    rc.write_new_json(config_path, plan.config)
    return {"bundle": str(plan.bundle_path), "configPath": str(config_path), "config": plan.config}


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Create a release evidence bundle and release-config.json.")
    parser.add_argument("--version", required=True)
    parser.add_argument("--bundle-name", default=None)
    parser.add_argument("--bundle-root", type=Path, default=None)
    parser.add_argument("--image-tag", default=None)
    parser.add_argument("--resource-prefix", default=None)
    parser.add_argument("--subnet-prefix", default="10.139")
    parser.add_argument("--subnet-octet", type=int, default=0)
    parser.add_argument("--expected-old-version", required=True)
    parser.add_argument("--expected-old-digest", required=True)
    parser.add_argument("--expected-old-source-revision", default=None)
    parser.add_argument("--expected-stack-revision", type=int, required=True)
    parser.add_argument("--expected-old-schema-version", type=int, default=-1)
    parser.add_argument("--stack-id", type=int, default=20)
    parser.add_argument("--endpoint-id", type=int, default=2)
    parser.add_argument("--app-container", default="premierecalendar-app-1")
    parser.add_argument("--database-container", default="premierecalendar-db-1")
    parser.add_argument("--backup-container", default="premierecalendar-backup-1")
    parser.add_argument("--direct-url", default="http://192.168.68.20:18084")
    parser.add_argument("--private-url", default="https://premiere.home.belgiancoder.be")
    parser.add_argument("--required-computer-name", default="WINDOWS11-VM")
    parser.add_argument("--required-setting-key", default="")
    parser.add_argument("--required-setting-value", default="")
    parser.add_argument("--nas-backup-share", default=None)
    parser.add_argument("--private-backup-root", default=None)
    parser.add_argument("--nas-release-root", default=None)
    parser.add_argument("--compose-root", default=None)
    parser.add_argument("--portainer-api-script", default=None)
    parser.add_argument("--postgres19-candidate", action="store_true")
    parser.add_argument("--trivy-image", default=DEFAULT_TRIVY_IMAGE)
    parser.add_argument("--syft-image", default=DEFAULT_SYFT_IMAGE)
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true")
    parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    opts = InitializeReleaseOptions(
        version=args.version,
        expected_old_version=args.expected_old_version,
        expected_old_digest=args.expected_old_digest,
        expected_stack_revision=args.expected_stack_revision,
        bundle_name=args.bundle_name,
        bundle_root=args.bundle_root,
        image_tag=args.image_tag,
        resource_prefix=args.resource_prefix,
        subnet_prefix=args.subnet_prefix,
        subnet_octet=args.subnet_octet,
        expected_old_source_revision=args.expected_old_source_revision,
        expected_old_schema_version=args.expected_old_schema_version,
        stack_id=args.stack_id,
        endpoint_id=args.endpoint_id,
        app_container=args.app_container,
        database_container=args.database_container,
        backup_container=args.backup_container,
        direct_url=args.direct_url,
        private_url=args.private_url,
        required_computer_name=args.required_computer_name,
        required_setting_key=args.required_setting_key,
        required_setting_value=args.required_setting_value,
        nas_backup_share=args.nas_backup_share,
        private_backup_root=args.private_backup_root,
        nas_release_root=args.nas_release_root,
        compose_root=args.compose_root,
        portainer_api_script=args.portainer_api_script,
        postgres19_candidate=args.postgres19_candidate,
        trivy_image=args.trivy_image,
        syft_image=args.syft_image,
    )
    try:
        plan = plan_initialize_release(opts)
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_USAGE

    if args.dry_run:
        rc.emit_plan("Initialize-Release", plan.steps, as_json=args.json, extra={"bundle": str(plan.bundle_path)})
        return rc.EXIT_OK

    try:
        result = apply_initialize_release(plan)
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_ERROR

    if args.json:
        print(json.dumps(result, indent=2))
    else:
        print(f"Release bundle created: {result['bundle']}")
        print("Use this value as --bundle in every following script:")
        print(f"  {result['bundle']}")
    return rc.EXIT_OK


if __name__ == "__main__":
    raise SystemExit(main())
