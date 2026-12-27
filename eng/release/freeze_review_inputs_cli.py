"""CLI wrapper to freeze exact base-to-release review inputs for a release bundle.

Python equivalent of eng/release/Freeze-ReviewInputs.ps1 (named
freeze_review_inputs_cli.py to avoid colliding with the pre-existing tracked
eng/release/freeze_review_inputs.py helper that this wrapper invokes).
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
class FreezeReviewInputsPlan:
    context: rc.ReleaseContext
    base_commit: str
    expected_revision: str
    steps: tuple[str, ...]
    helper_args: tuple[str, ...]


def plan_freeze_review_inputs(
    bundle: str | Path,
    base_commit: str,
    expected_revision: str,
    *,
    repo_root: Path | None = None,
) -> FreezeReviewInputsPlan:
    rc.assert_revision(base_commit, "BaseCommit")
    rc.assert_revision(expected_revision, "ExpectedRevision")
    ctx = rc.get_release_context(bundle, repo_root=repo_root)
    steps = (
        f"Require HEAD = {expected_revision} and a clean tracked tree",
        f"Refuse if review-source.patch or review-inputs-manifest.json already exist in {ctx.bundle}",
        f"Write the exact diff {base_commit}..{expected_revision} and the committed blob inventory "
        "(freeze_review_inputs.py)",
    )
    helper_args = (
        str(_RELEASE_DIR / "freeze_review_inputs.py"),
        "--repo",
        str(ctx.repo),
        "--bundle",
        str(ctx.bundle),
        "--base",
        base_commit,
        "--revision",
        expected_revision,
    )
    return FreezeReviewInputsPlan(
        context=ctx,
        base_commit=base_commit,
        expected_revision=expected_revision,
        steps=steps,
        helper_args=helper_args,
    )


def apply_freeze_review_inputs(
    plan: FreezeReviewInputsPlan,
    *,
    session: rc.ReleaseSession | None = None,
) -> dict[str, Any]:
    sess = rc.start_release_session(plan.context, script_name=__file__, base_session=session)
    rc.assert_clean_source_at_revision(sess, plan.expected_revision, repo_root=plan.context.repo)
    res = rc.invoke_release_python(sess, plan.helper_args)
    return {
        "bundle": str(plan.context.bundle),
        "baseCommit": plan.base_commit,
        "expectedRevision": plan.expected_revision,
        "output": res.stdout.strip(),
    }


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Freeze review inputs (diff and blob inventory) for a release bundle.")
    parser.add_argument("--bundle", required=True, help="Full path of the release bundle.")
    parser.add_argument("--base-commit", required=True, help="Previous release 40-char commit SHA.")
    parser.add_argument("--expected-revision", required=True, help="Exact 40-char release commit SHA.")
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true", help="Print plan only.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        plan = plan_freeze_review_inputs(args.bundle, args.base_commit, args.expected_revision)
    except rc.ReleaseError as exc:
        print(str(exc), file=sys.stderr)
        return rc.EXIT_USAGE

    if args.dry_run:
        rc.emit_plan("Freeze-ReviewInputs", plan.steps, as_json=args.json)
        return rc.EXIT_OK

    try:
        result = apply_freeze_review_inputs(plan)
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
    elif result["output"]:
        print(result["output"])
    return rc.EXIT_OK


if __name__ == "__main__":
    raise SystemExit(main())
