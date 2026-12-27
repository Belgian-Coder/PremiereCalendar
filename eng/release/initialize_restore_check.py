"""Step 2a: create the isolated, empty PostgreSQL container for backup restore checks.

Python equivalent of eng/release/Initialize-RestoreCheck.ps1.
"""

from __future__ import annotations

import argparse
import json
import sys
from collections.abc import Sequence
from dataclasses import dataclass
from pathlib import Path
from typing import Any

_RELEASE_DIR = Path(__file__).resolve().parent
if str(_RELEASE_DIR) not in sys.path:
    sys.path.insert(0, str(_RELEASE_DIR))

import release_common as rc  # noqa: E402


@dataclass(frozen=True)
class InitializeRestoreCheckPlan:
    context: rc.ReleaseContext
    network: str
    db_container: str
    label: str
    subnet: str
    postgres_image: str
    steps: tuple[str, ...]


def plan_initialize_restore_check(
    bundle: str | Path,
    *,
    repo_root: Path | None = None,
) -> InitializeRestoreCheckPlan:
    ctx = rc.get_release_context(bundle, repo_root=repo_root)
    cfg = ctx.config
    network = f"{ctx.prefix}_restore_net"
    db = f"{ctx.prefix}_restore_db"
    label = f"premierecalendar.validation=restore-{ctx.bundle_name}"
    subnet = rc.get_release_subnet(ctx, 2)
    pg_image = str(cfg["postgresImage"])
    steps = (
        f"Refuse if container {db} or network {network} already exist",
        f"docker network create --internal --subnet {subnet} {network} "
        "(local WSL engine only; on an address overlap up to 5 alternative derived subnets are tried)",
        "docker run --read-only, tmpfs-only (4 GiB data, autovacuum off), no published ports, "
        f"trust auth inside the internal network: {db} from {pg_image}",
        "Wait until pg_isready succeeds",
    )
    return InitializeRestoreCheckPlan(
        context=ctx,
        network=network,
        db_container=db,
        label=label,
        subnet=subnet,
        postgres_image=pg_image,
        steps=steps,
    )


def apply_initialize_restore_check(
    plan: InitializeRestoreCheckPlan,
    *,
    session: rc.ReleaseSession | None = None,
) -> dict[str, Any]:
    sess = rc.start_release_session(plan.context, script_name=__file__, base_session=session)
    rc.assert_local_docker_available(sess)
    if not rc.test_local_docker(sess, "image", "inspect", plan.postgres_image):
        raise rc.ReleasePrerequisiteError(
            f"The pinned PostgreSQL image is not present locally; run: "
            f"wsl.exe -d {sess.wsl_distribution} --exec docker pull {plan.postgres_image}"
        )
    rc.assert_docker_names_free(sess, containers=[plan.db_container], networks=[plan.network])
    used_subnet = rc.new_release_network(
        sess,
        plan.context,
        offset=2,
        label=plan.label,
        name=plan.network,
        internal=True,
    )
    rc.invoke_local_docker(
        sess,
        "run",
        "--pull=never",
        "-d",
        "--name",
        plan.db_container,
        "--label",
        plan.label,
        "--network",
        plan.network,
        "--network-alias",
        "backup-db",
        "--read-only",
        "--tmpfs",
        "/var/lib/postgresql:rw,size=4096m",
        "--tmpfs",
        "/tmp:rw,size=64m",
        "--tmpfs",
        "/run/postgresql:rw,size=16m",
        "-e",
        "PGDATA=/var/lib/postgresql/data/pgdata",
        "-e",
        "POSTGRES_USER=postgres",
        "-e",
        "POSTGRES_DB=premierecalendar",
        "-e",
        "POSTGRES_HOST_AUTH_METHOD=trust",
        plan.postgres_image,
        "-c",
        "autovacuum=off",
    )
    rc.wait_local_condition(
        sess,
        lambda: rc.test_local_docker(
            sess, "exec", plan.db_container, "pg_isready", "-U", "postgres", "-d", "premierecalendar"
        ),
        attempts=45,
        message="The isolated PostgreSQL did not become ready.",
    )
    return {"container": plan.db_container, "network": plan.network, "subnet": used_subnet}


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Create isolated PostgreSQL container for backup restore check.")
    parser.add_argument("--bundle", required=True, help="Full path of the release bundle.")
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true")
    parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        plan = plan_initialize_restore_check(args.bundle)
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_USAGE

    if args.dry_run:
        rc.emit_plan("Initialize-RestoreCheck", plan.steps, as_json=args.json)
        return rc.EXIT_OK

    try:
        result = apply_initialize_restore_check(plan)
    except rc.ReleaseTimeoutError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_TIMEOUT
    except rc.ReleasePrerequisiteError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_MISSING
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_ERROR

    if args.json:
        print(json.dumps(result, indent=2))
    else:
        print(f"Isolated PostgreSQL ready: {result['container']} on internal network {result['network']} ({result['subnet']})")
    return rc.EXIT_OK


if __name__ == "__main__":
    raise SystemExit(main())
