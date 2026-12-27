"""Step 10: verify the activated release on the NAS and on both HTTP endpoints.

Python equivalent of eng/release/Verify-Release.ps1.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
import time
import urllib.error
import urllib.request
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from pathlib import Path
from typing import Any

_RELEASE_DIR = Path(__file__).resolve().parent
if str(_RELEASE_DIR) not in sys.path:
    sys.path.insert(0, str(_RELEASE_DIR))

import release_common as rc  # noqa: E402
import release_gates as rg  # noqa: E402

UNEXPECTED_ENV_RE = re.compile(
    r"^(CalendarCache__WeekCacheHours|CalendarWarmup__Nightly[^=]*|ItemEnrichmentCache__[^=]*)="
)
OUTPUT_NAMES: tuple[str, ...] = (
    "containers-after.json",
    "health-direct.json",
    "health-private.json",
    "http-checks.json",
    "verification.json",
)


@dataclass(frozen=True)
class VerifyReleasePlan:
    context: rc.ReleaseContext
    allow_mutation: bool
    healthy_within_minutes: int
    stack_healthy_within_minutes: int
    request_timeout_seconds: int
    request_attempts: int
    expected_revision_after: int
    outputs: tuple[Path, ...]
    steps: tuple[str, ...]


def plan_verify_release(
    bundle: str | Path,
    *,
    allow_mutation: bool = False,
    healthy_within_minutes: int = 3,
    stack_healthy_within_minutes: int = 30,
    request_timeout_seconds: int = 30,
    request_attempts: int = 3,
    repo_root: Path | None = None,
) -> VerifyReleasePlan:
    if not (1 <= healthy_within_minutes <= 30):
        raise rc.ReleaseError("HealthyWithinMinutes must be between 1 and 30.")
    if not (1 <= stack_healthy_within_minutes <= 120):
        raise rc.ReleaseError("StackHealthyWithinMinutes must be between 1 and 120.")
    if not (5 <= request_timeout_seconds <= 120):
        raise rc.ReleaseError("RequestTimeoutSeconds must be between 5 and 120.")
    if not (1 <= request_attempts <= 10):
        raise rc.ReleaseError("RequestAttempts must be between 1 and 10.")

    ctx = rc.get_release_context(bundle, repo_root=repo_root)
    cfg = ctx.config
    outputs = tuple(ctx.installed / name for name in OUTPUT_NAMES)
    rev_after = int(cfg["expectedStackRevision"]) + 1
    steps = (
        f"Refuse if the installed evidence ({', '.join(OUTPUT_NAMES)}) exists",
        f"Read-only Portainer checks: {cfg['appContainer']} healthy within {healthy_within_minutes} min on the "
        f"audited digest with production hardening; database and backup containers healthy within "
        f"{stack_healthy_within_minutes} min and unchanged",
        f"GET /health/version, /health/ready, / and /_framework/blazor.web.js on {cfg['directUrl']} and "
        f"{cfg['privateUrl']} ({request_attempts} attempts, {request_timeout_seconds} s each)",
        f"version {cfg['version']}, schema {cfg['databaseSchemaVersion']}, healthy database, "
        "zero dropped events / writer failures / logging failures",
        f"Stack {cfg['stackId']} at revision {rev_after} pins the new digest; the compose file under "
        f"{cfg['composeRoot']} pins it too",
        "Time-zone file check through a read-only exec POST (needs --allow-mutation)",
        "Write the evidence only when everything passed",
    )
    return VerifyReleasePlan(
        context=ctx,
        allow_mutation=allow_mutation,
        healthy_within_minutes=healthy_within_minutes,
        stack_healthy_within_minutes=stack_healthy_within_minutes,
        request_timeout_seconds=request_timeout_seconds,
        request_attempts=request_attempts,
        expected_revision_after=rev_after,
        outputs=outputs,
        steps=steps,
    )


def _default_http_get(url: str, timeout_sec: int) -> tuple[int, str]:
    try:
        with urllib.request.urlopen(url, timeout=timeout_sec) as resp:
            return int(resp.status), resp.read().decode("utf-8-sig", errors="replace")
    except urllib.error.HTTPError as exc:
        code = int(exc.code)
        exc.close()
        raise rc.ReleaseError(f"HTTP {code} for {url}") from exc
    except (urllib.error.URLError, TimeoutError) as exc:
        raise rc.ReleaseError(str(exc)) from exc


def apply_verify_release(
    plan: VerifyReleasePlan,
    *,
    session: rc.ReleaseSession | None = None,
    http_get: Callable[[str, int], tuple[int, str]] | None = None,
) -> dict[str, Any]:
    if not plan.allow_mutation:
        raise rc.ReleaseRefusalError(
            "Closure requires the time-zone file check, a read-only exec POST; run this step with --allow-mutation."
        )
    ctx = plan.context
    cfg = ctx.config
    sess = rc.start_release_session(ctx, allow_mutation=True, script_name=__file__, base_session=session)
    rc.assert_files_absent(plan.outputs)

    build = rc.read_json(ctx.bundle / "build-metadata.json")
    audit = rc.read_json(ctx.bundle / f"release-{cfg['version']}-audit.json")
    expected_digest = rg.get_archive_configuration_digest(audit)
    activation = rc.read_json(ctx.installed / "activation.json")
    if (
        activation.get("ImageConfigurationDigest") != expected_digest
        or activation.get("SourceRevision") != build.get("sourceRevision")
    ):
        raise rc.ReleaseError("The activation receipt does not describe the audited image.")

    endpoint = f"/api/endpoints/{cfg['endpointId']}/docker"
    deadline = time.monotonic() + plan.healthy_within_minutes * 60
    while True:
        app_container = rc.invoke_release_api(sess, f"{endpoint}/containers/{cfg['appContainer']}/json")
        if app_container.get("Image") != expected_digest:
            raise rc.ReleaseError("The activated app image differs from the audited candidate.")
        state = app_container.get("State", {})
        if state.get("Status") != "running":
            raise rc.ReleaseError("The activated app is not running.")
        if (state.get("Health") or {}).get("Status") == "healthy":
            break
        if time.monotonic() >= deadline:
            raise rc.ReleaseError(
                f"The activated app did not become healthy within {plan.healthy_within_minutes} minutes."
            )
        sess.sleep_fn(2.0)

    for name in (str(cfg["databaseContainer"]), str(cfg["backupContainer"])):
        rc.wait_release_container_healthy(sess, name, timeout_seconds=plan.stack_healthy_within_minutes * 60)

    before_raw = rc.read_json(ctx.installed / "containers-before.json")
    before = before_raw if isinstance(before_raw, list) else [before_raw]
    after: list[dict[str, Any]] = []
    for prior in before:
        prior_name = str(prior["Name"])
        c = rc.invoke_release_api(sess, f"{endpoint}/containers/{prior_name.lstrip('/')}/json")
        if prior_name != f"/{cfg['appContainer']}" and (
            c.get("Id") != prior.get("Id") or c.get("State", {}).get("StartedAt") != prior.get("StartedAt")
        ):
            raise rc.ReleaseError(f"The database/backup container changed: {prior_name}")
        if prior_name == f"/{cfg['appContainer']}":
            host_cfg = c.get("HostConfig") or {}
            c_cfg = c.get("Config") or {}
            if (
                c_cfg.get("User") != "1654:999"
                or not host_cfg.get("ReadonlyRootfs")
                or "ALL" not in (host_cfg.get("CapDrop") or [])
                or "no-new-privileges:true" not in (host_cfg.get("SecurityOpt") or [])
            ):
                raise rc.ReleaseError("The running container does not have the expected hardening.")
            if any(UNEXPECTED_ENV_RE.search(str(e)) for e in (c_cfg.get("Env") or [])):
                raise rc.ReleaseError("An unexpected nightly/cache environment override requires inspection.")
        after.append(
            {
                "Name": c.get("Name"),
                "Id": c.get("Id"),
                "Image": c.get("Image"),
                "StartedAt": c.get("State", {}).get("StartedAt"),
                "Health": (c.get("State", {}).get("Health") or {}).get("Status"),
            }
        )

    getter = http_get or _default_http_get

    def invoke_verified_request(uri: str) -> tuple[int, str]:
        last_err: Exception | None = None
        for attempt in range(1, plan.request_attempts + 1):
            try:
                code, body = getter(uri, plan.request_timeout_seconds)
                if int(code) != 200:
                    raise rc.ReleaseError(f"HTTP {code} for {uri}")
                return int(code), body
            except Exception as exc:
                last_err = exc
                if attempt == plan.request_attempts:
                    raise rc.ReleaseError(
                        f"Request failed after {plan.request_attempts} attempts: {uri} ({last_err})"
                    ) from exc
                sess.sleep_fn(10.0)
        raise rc.ReleaseError(f"Request failed: {uri}")

    health_docs: dict[str, Any] = {}
    http_checks: list[dict[str, Any]] = []
    for target_name, base in (("direct", str(cfg["directUrl"])), ("private", str(cfg["privateUrl"]))):
        status, body = invoke_verified_request(f"{base}/health/version")
        if status != 200:
            raise rc.ReleaseError(f"The installed HTTP gate failed: {base}/health/version (status {status})")
        try:
            health = json.loads(body)
        except ValueError as exc:
            raise rc.ReleaseError(f"Invalid JSON from {base}/health/version: {exc}") from exc
        if (
            health.get("version") != cfg["version"]
            or health.get("sourceRevision") != build.get("sourceRevision")
            or not health.get("database", {}).get("healthy")
            or health.get("databaseSchemaVersion") != cfg["databaseSchemaVersion"]
        ):
            raise rc.ReleaseError(f"The installed identity/schema/database gate failed on {target_name}.")
        perf = health.get("performanceDiagnostics", {})
        op_log = health.get("operationalLogging", {})
        if (
            not perf.get("healthy")
            or perf.get("droppedEvents") != 0
            or perf.get("writerFailures") != 0
            or op_log.get("failureCount") != 0
        ):
            raise rc.ReleaseError(f"The installed diagnostics/logging gate failed on {target_name}.")
        health_docs[target_name] = health
        http_checks.append({"Base": base, "Path": "/health/version", "Status": int(status)})
        for path in ("/health/ready", "/", "/_framework/blazor.web.js"):
            code, _ = invoke_verified_request(f"{base}{path}")
            if code != 200:
                raise rc.ReleaseError(f"The installed HTTP gate failed: {base}{path}")
            http_checks.append({"Base": base, "Path": path, "Status": int(code)})

    stack = rc.invoke_release_api(sess, f"/api/stacks/{cfg['stackId']}")
    source = rc.invoke_release_api(sess, f"/api/stacks/{cfg['stackId']}/file")
    if (
        stack.get("StackFileVersion") != plan.expected_revision_after
        or expected_digest not in str(source.get("StackFileContent", ""))
    ):
        raise rc.ReleaseError("The persisted stack revision or pin differs from the activation.")

    compose_path = Path(str(cfg["composeRoot"])) / str(cfg["stackId"]) / f"v{plan.expected_revision_after}" / "docker-compose.yml"
    if expected_digest not in compose_path.read_text(encoding="utf-8-sig"):
        raise rc.ReleaseError("The persisted Compose file on the NAS disk does not pin the new digest.")

    rc.invoke_release_exec(
        sess,
        container=str(cfg["appContainer"]),
        directory=ctx.private,
        tag=f"{ctx.prefix}-verify-zone-present",
        command=["test", "-f", "/usr/share/zoneinfo/Europe/Brussels"],
    )

    rc.write_new_json(ctx.installed / "containers-after.json", after)
    rc.write_new_json(ctx.installed / "health-direct.json", health_docs["direct"])
    rc.write_new_json(ctx.installed / "health-private.json", health_docs["private"])
    rc.write_new_json(ctx.installed / "http-checks.json", http_checks)
    summary: dict[str, Any] = {
        "Version": cfg["version"],
        "Schema": cfg["databaseSchemaVersion"],
        "StackRevision": plan.expected_revision_after,
        "HttpChecks": len(http_checks),
        "DatabaseAndBackupUnchanged": True,
        "RuntimeHardeningPassed": True,
        "BrusselsZoneChecked": True,
        "VerifiedUtc": rc.utc_now_iso(),
    }
    rc.write_new_json(ctx.installed / "verification.json", summary)
    return summary


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Verify the activated release on NAS and HTTP endpoints.")
    parser.add_argument("--bundle", required=True)
    parser.add_argument("--allow-mutation", action="store_true")
    parser.add_argument("--healthy-within-minutes", type=int, default=3)
    parser.add_argument("--stack-healthy-within-minutes", type=int, default=30)
    parser.add_argument("--request-timeout-seconds", type=int, default=30)
    parser.add_argument("--request-attempts", type=int, default=3)
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true")
    parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        plan = plan_verify_release(
            args.bundle,
            allow_mutation=args.allow_mutation,
            healthy_within_minutes=args.healthy_within_minutes,
            stack_healthy_within_minutes=args.stack_healthy_within_minutes,
            request_timeout_seconds=args.request_timeout_seconds,
            request_attempts=args.request_attempts,
        )
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_USAGE

    if args.dry_run:
        rc.emit_plan(f"Verify-Release {plan.context.bundle_name}", plan.steps, as_json=args.json)
        return rc.EXIT_OK

    try:
        summary = apply_verify_release(plan)
    except rc.ReleaseRefusalError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_REFUSED
    except rc.ReleaseTimeoutError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_TIMEOUT
    except rc.ReleasePrerequisiteError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_MISSING
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_ERROR

    print(json.dumps(summary, indent=2))
    return rc.EXIT_OK


if __name__ == "__main__":
    raise SystemExit(main())
