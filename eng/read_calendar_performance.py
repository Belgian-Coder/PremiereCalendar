"""Read NDJSON (plain or gzip) performance traces and summarize loads, jobs, or weeks.

Python equivalent of eng/Read-CalendarPerformance.ps1. Read-only.
"""

from __future__ import annotations

import argparse
import gzip
import json
import math
import re
import sys
import uuid
import zlib
from collections import defaultdict, deque
from collections.abc import Iterable, Mapping, Sequence
from dataclasses import dataclass
from datetime import UTC, datetime, timedelta
from pathlib import Path
from typing import Any

PROVIDER_NAME_RE = re.compile(r"^[a-zA-Z0-9._-]{1,64}$")
WEEK_START_RE = re.compile(r"^\d{4}-\d{2}-\d{2}$")
DURABLE_EVENTS: frozenset[str] = frozenset(
    {
        "scheduler.checkpoint.completed",
        "scheduler.cache.publish.completed",
        "scheduler.job.completed",
        "scheduler.job.failed",
        "scheduler.job.deferred",
        "scheduler.job.retry.scheduled",
        "scheduler.job.preempted",
    }
)
SCHEDULER_OUTCOME_EVENTS: frozenset[str] = frozenset(
    {
        "scheduler.execution.finished",
        "scheduler.job.completed",
        "scheduler.job.failed",
        "scheduler.job.deferred",
    }
)


@dataclass(frozen=True)
class TraceOptions:
    log_directory: Path
    load_id: str = ""
    job_id: str = ""
    instance_id: str = ""
    week_start: str = ""
    since_utc: datetime | None = None
    until_utc: datetime | None = None
    provider_response_budgets: Mapping[str, int] | None = None
    maximum_events: int = 100000
    summary: bool = False
    cache_audit: bool = False


def parse_utc_datetime(raw: Any) -> datetime | None:
    """Parse an ISO-8601 timestamp string into a timezone-aware UTC datetime, or None."""
    if raw is None or isinstance(raw, bool):
        return None
    if isinstance(raw, datetime):
        return raw.astimezone(UTC) if raw.tzinfo else raw.replace(tzinfo=UTC)
    text = str(raw).strip()
    if not text:
        return None
    try:
        dt = datetime.fromisoformat(text)
    except ValueError:
        return None
    return dt.astimezone(UTC) if dt.tzinfo else dt.replace(tzinfo=UTC)


def _format_utc(dt: datetime) -> str:
    return dt.astimezone(UTC).isoformat().replace("+00:00", "Z")


def _validate_budgets(raw_budgets: Mapping[str, Any] | None) -> dict[str, int]:
    budgets: dict[str, int] = {}
    if not raw_budgets:
        return budgets
    for provider, limit_raw in raw_budgets.items():
        name = str(provider)
        if not PROVIDER_NAME_RE.fullmatch(name):
            raise ValueError(
                "ProviderResponseBudgets must map provider identifiers to nonnegative whole response counts."
            )
        if isinstance(limit_raw, bool):
            raise ValueError(f"Invalid budget for provider '{name}'.")
        try:
            limit = int(str(limit_raw).strip())
        except ValueError as exc:
            raise ValueError(
                "ProviderResponseBudgets must map provider identifiers to nonnegative whole response counts."
            ) from exc
        if limit < 0:
            raise ValueError(
                "ProviderResponseBudgets must map provider identifiers to nonnegative whole response counts."
            )
        budgets[name] = limit
    return budgets


def _details(event: Mapping[str, Any]) -> Mapping[str, Any]:
    d = event.get("details")
    return d if isinstance(d, Mapping) else {}


def _event_week(event: Mapping[str, Any]) -> str:
    value = _details(event).get("weekStart")
    if value is None:
        return ""
    text = str(value)
    return text[:10] if len(text) >= 10 and "T" in text else text


def _discover_logical_files(log_directory: Path, instance_id: str) -> list[Path]:
    prefix = "performance-"
    suffix_filter = f"-{instance_id.lower()}-" if instance_id else ""
    all_files = sorted(
        (
            entry
            for entry in log_directory.iterdir()
            if entry.is_file()
            and entry.name.startswith(prefix)
            and ".ndjson" in entry.name
            and (not suffix_filter or suffix_filter in entry.name)
        ),
        key=lambda p: p.name,
    )
    raw_names = {str(p) for p in all_files if p.name.endswith(".ndjson")}
    return [
        p
        for p in all_files
        if p.name.endswith(".ndjson") or (p.name.endswith(".ndjson.gz") and str(p)[:-3] not in raw_names)
    ]


def _load_archive_indexes(
    files: Sequence[Path],
    since_utc: datetime,
    until_utc: datetime,
    stats: dict[str, int],
) -> tuple[set[Path], dict[Path, dict[str, Any]]]:
    skipped: set[Path] = set()
    archive_indexes: dict[Path, dict[str, Any]] = {}
    for file_path in files:
        if not file_path.name.endswith(".gz"):
            continue
        stats["ArchivedFiles"] += 1
        index_path = Path(str(file_path) + ".index.json")
        if not index_path.is_file():
            stats["UnindexedArchives"] += 1
            continue
        try:
            if index_path.stat().st_size > 4096:
                raise ValueError("Oversized trace index")
            index = json.loads(index_path.read_text(encoding="utf-8"))
            if not isinstance(index, dict) or index.get("version") != 1:
                raise ValueError("Incompatible trace index")
            if int(index.get("compressedBytes", -1)) != file_path.stat().st_size:
                raise ValueError("Compressed size mismatch")
            archive_indexes[file_path] = index
            maximum = parse_utc_datetime(index.get("maximumTimestampUtc"))
            minimum = (
                datetime.min.replace(tzinfo=UTC)
                if index.get("minimumTimestampUtc") is None
                else parse_utc_datetime(index.get("minimumTimestampUtc"))
            )
            if maximum is None or minimum is None:
                raise ValueError("Invalid index timestamps")
            if index.get("complete") is True and (maximum < since_utc or minimum >= until_utc):
                skipped.add(file_path)
                stats["SkippedIndexedFiles"] += 1
        except (OSError, ValueError, TypeError):
            stats["InvalidIndexes"] += 1
            stats["UnindexedArchives"] += 1
    return skipped, archive_indexes


def _iter_events(
    files: Sequence[Path],
    skipped: set[Path],
    archive_indexes: Mapping[Path, dict[str, Any]],
    since_utc: datetime,
    until_utc: datetime,
    stats: dict[str, int],
    *,
    collect_stats: bool,
) -> Iterable[dict[str, Any]]:
    for file_path in files:
        if file_path in skipped:
            continue
        is_gz = file_path.name.endswith(".gz")
        if collect_stats and file_path in archive_indexes and archive_indexes[file_path].get("complete") is not True:
            stats["IncompleteFiles"] += 1
        try:
            if is_gz:
                with gzip.open(file_path, "rt", encoding="utf-8", errors="replace") as handle:
                    for line in handle:
                        event = _parse_event_line(line, since_utc, until_utc, stats, collect_stats=collect_stats)
                        if event is not None:
                            yield event
            else:
                with file_path.open("rb") as raw:
                    for raw_line in raw:
                        line = raw_line.decode("utf-8", errors="replace")
                        event = _parse_event_line(line, since_utc, until_utc, stats, collect_stats=collect_stats)
                        if event is not None:
                            yield event
                    if collect_stats:
                        raw.seek(0, 2)
                        size = raw.tell()
                        if size > 0:
                            raw.seek(size - 1)
                            if raw.read(1) != b"\n":
                                stats["IncompleteFiles"] += 1
        except (gzip.BadGzipFile, EOFError, zlib.error):
            if collect_stats:
                stats["MalformedOrIncomplete"] += 1
        except OSError:
            if collect_stats:
                stats["RotatedFiles"] += 1


def _parse_event_line(
    line: str,
    since_utc: datetime,
    until_utc: datetime,
    stats: dict[str, int],
    *,
    collect_stats: bool,
) -> dict[str, Any] | None:
    stripped = line.rstrip("\r\n")
    if not stripped:
        return None
    try:
        event = json.loads(stripped)
        if not isinstance(event, dict):
            raise ValueError("Expected JSON object")
    except ValueError:
        if collect_stats:
            stats["MalformedOrIncomplete"] += 1
        return None
    ts = parse_utc_datetime(event.get("timestampUtc"))
    if ts is None:
        if collect_stats:
            stats["InvalidTimestamps"] += 1
        return None
    if since_utc <= ts < until_utc:
        return event
    return None


def _measure_durations(events: Sequence[dict[str, Any]], decimals: int = 3) -> dict[str, Any]:
    values: list[float] = []
    for event in events:
        raw = _details(event).get("durationMilliseconds")
        if raw is not None and not isinstance(raw, bool):
            try:
                values.append(float(raw))
            except (ValueError, TypeError):
                continue
    values.sort()
    count = len(values)
    if count == 0:
        return {"Samples": 0, "P50Milliseconds": None, "P95Milliseconds": None, "MaximumMilliseconds": None}
    return {
        "Samples": count,
        "P50Milliseconds": round(values[max(0, math.ceil(count * 0.50) - 1)], decimals),
        "P95Milliseconds": round(values[max(0, math.ceil(count * 0.95) - 1)], decimals),
        "MaximumMilliseconds": round(values[-1], decimals),
    }


def _group_decisions(events: Sequence[dict[str, Any]]) -> list[dict[str, Any]]:
    groups: dict[tuple[Any, ...], list[dict[str, Any]]] = defaultdict(list)
    for event in events:
        d = _details(event)
        key = (
            event.get("event"),
            d.get("mediaType"),
            d.get("stage"),
            d.get("provider"),
            d.get("outcome"),
            d.get("reason"),
        )
        groups[key].append(event)
    rows: list[dict[str, Any]] = []
    for group in groups.values():
        first = group[0]
        fd = _details(first)
        distinct_items = {
            f"{_details(ev).get('mediaType')}:{_details(ev).get('stage')}:{_details(ev).get('itemId')}"
            for ev in group
            if _details(ev).get("itemId") is not None
        }
        example_ids = sorted(
            {_details(ev).get("itemId") for ev in group if _details(ev).get("itemId") is not None},
            key=str,
        )[:10]
        rows.append(
            {
                "Event": first.get("event"),
                "MediaType": fd.get("mediaType"),
                "Stage": fd.get("stage"),
                "Provider": fd.get("provider"),
                "Outcome": fd.get("outcome"),
                "Reason": fd.get("reason"),
                "Count": len(group),
                "DistinctItems": len(distinct_items),
                "ExampleItemIds": example_ids,
                "Timings": _measure_durations(group, decimals=3),
            }
        )
    return rows


def _get_provider_traffic(
    events: Sequence[dict[str, Any]],
    budgets: Mapping[str, int],
    complete_window: bool,
    *,
    apply_budgets: bool = False,
) -> list[dict[str, Any]]:
    names: set[str] = {str(_details(ev).get("provider")) for ev in events if _details(ev).get("provider")}
    if apply_budgets:
        names.update(budgets.keys())
    rows: list[dict[str, Any]] = []
    for provider in sorted(names):
        records = [ev for ev in events if _details(ev).get("provider") == provider]
        responses = [
            ev
            for ev in records
            if ev.get("event") == "provider.headers.completed" and _details(ev).get("statusCode") is not None
        ]
        has_budget = apply_budgets and provider in budgets
        if not has_budget:
            status = "not_configured"
        elif len(responses) > budgets[provider]:
            status = "exceeded"
        elif not complete_window or not records:
            status = "unknown"
        else:
            status = "within_budget"
        status_counts: dict[int, int] = defaultdict(int)
        for resp in responses:
            status_counts[int(_details(resp)["statusCode"])] += 1
        rows.append(
            {
                "Provider": provider,
                "ActualHttpResponses": len(responses),
                "ResponseStatusCodes": [
                    {"StatusCode": code, "Responses": count} for code, count in sorted(status_counts.items())
                ],
                "HeaderFailuresWithoutStatus": sum(
                    1
                    for ev in records
                    if ev.get("event") == "provider.headers.completed" and _details(ev).get("statusCode") is None
                ),
                "LogicalRequestsStarted": sum(1 for ev in records if ev.get("event") == "provider.request.started"),
                "LogicalRequestsCompleted": sum(1 for ev in records if ev.get("event") == "provider.request.completed"),
                "AttemptsStarted": sum(1 for ev in records if ev.get("event") == "provider.attempt.started"),
                "AttemptsCompleted": sum(1 for ev in records if ev.get("event") == "provider.attempt.completed"),
                "LocalDeferrals": sum(1 for ev in records if ev.get("event") == "provider.admission.deferred"),
                "ResponseBudget": budgets[provider] if has_budget else None,
                "BudgetStatus": status,
            }
        )
    return rows


def _page_completion(finished: dict[str, Any] | None) -> str:
    if finished is None:
        return "unfinished"
    d = _details(finished)
    outcome = d.get("outcome")
    if outcome == "deadline":
        return "background_deadline"
    if outcome == "canceled":
        reason = d.get("reason")
        if reason == "superseded":
            return "navigation_canceled"
        if reason == "disposed":
            return "disposed_canceled"
        return "canceled"
    return str(outcome or "")


def analyze_performance_logs(options: TraceOptions) -> tuple[Any, list[str]]:
    """Read and summarize performance traces, returning (result_object, warnings)."""
    until_utc = options.until_utc or datetime.now(UTC)
    since_utc = options.since_utc or (until_utc - timedelta(days=7))
    if until_utc <= since_utc:
        raise ValueError("UntilUtc must be later than SinceUtc. The upper bound is exclusive.")
    if options.week_start and not WEEK_START_RE.fullmatch(options.week_start):
        raise ValueError("WeekStart must use YYYY-MM-DD format.")
    if not (1 <= options.maximum_events <= 500000):
        raise ValueError("MaximumEvents must be between 1 and 500000.")
    budgets = _validate_budgets(options.provider_response_budgets)
    if not options.log_directory.is_dir():
        raise FileNotFoundError(f"Log directory not found: {options.log_directory}")

    files = _discover_logical_files(options.log_directory, options.instance_id)
    read_stats = {
        "MalformedOrIncomplete": 0,
        "RotatedFiles": 0,
        "InvalidTimestamps": 0,
        "ArchivedFiles": 0,
        "SkippedIndexedFiles": 0,
        "InvalidIndexes": 0,
        "IncompleteFiles": 0,
        "UnindexedArchives": 0,
    }
    skipped, archive_indexes = _load_archive_indexes(files, since_utc, until_utc, read_stats)

    loads: set[str] = {options.load_id.lower()} if options.load_id else set()
    jobs: set[str] = {options.job_id.lower()} if options.job_id else set()
    scoped = bool(options.week_start or loads or jobs)

    if scoped:
        for event in _iter_events(
            files, skipped, archive_indexes, since_utc, until_utc, read_stats, collect_stats=False
        ):
            ev_load = str(event.get("loadId") or "").lower()
            ev_job = str(event.get("jobId") or "").lower()
            if options.week_start and _event_week(event) == options.week_start:
                if ev_load:
                    loads.add(ev_load)
                if ev_job:
                    jobs.add(ev_job)
            if ev_load and ev_load in loads and ev_job:
                jobs.add(ev_job)

    selected: deque[dict[str, Any]] = deque()
    omitted = 0
    for event in _iter_events(files, skipped, archive_indexes, since_utc, until_utc, read_stats, collect_stats=True):
        ev_load = str(event.get("loadId") or "").lower()
        ev_job = str(event.get("jobId") or "").lower()
        if (
            not scoped
            or event.get("event") == "diagnostics.loss"
            or (options.week_start and _event_week(event) == options.week_start)
            or (ev_load and ev_load in loads)
            or (ev_job and ev_job in jobs)
        ):
            if len(selected) == options.maximum_events:
                selected.popleft()
                omitted += 1
            selected.append(event)

    warnings: list[str] = []
    if any(
        read_stats[k]
        for k in ("MalformedOrIncomplete", "InvalidTimestamps", "RotatedFiles", "IncompleteFiles", "UnindexedArchives")
    ):
        warnings.append(
            "Trace evidence is incomplete: "
            f"malformed={read_stats['MalformedOrIncomplete']}, "
            f"invalid timestamps={read_stats['InvalidTimestamps']}, "
            f"rotated={read_stats['RotatedFiles']}, "
            f"unterminated files={read_stats['IncompleteFiles']}, "
            f"unindexed archives={read_stats['UnindexedArchives']}."
        )
    if omitted:
        warnings.append(
            f"Omitted {omitted} matching events; narrow the query or increase MaximumEvents. "
            "Summary covers retained events only."
        )

    filtered = sorted(
        selected,
        key=lambda ev: (
            str(ev.get("timestampUtc") or ""),
            str(ev.get("instanceId") or ""),
            ev.get("eventSequence") if ev.get("eventSequence") is not None else -1,
        ),
    )
    loss_markers = sum(1 for ev in filtered if ev.get("event") == "diagnostics.loss")
    if loss_markers:
        warnings.append(
            "Diagnostic loss markers exist in the requested time window; "
            "inspect them before treating the timeline as complete."
        )

    complete_window = (
        omitted == 0
        and read_stats["MalformedOrIncomplete"] == 0
        and read_stats["InvalidTimestamps"] == 0
        and read_stats["RotatedFiles"] == 0
        and read_stats["IncompleteFiles"] == 0
        and read_stats["UnindexedArchives"] == 0
        and loss_markers == 0
    )

    if options.cache_audit:
        pages_by_load: dict[str, list[dict[str, Any]]] = defaultdict(list)
        for ev in filtered:
            if str(ev.get("event") or "").startswith("calendar.page.") and ev.get("loadId"):
                pages_by_load[str(ev["loadId"])].append(ev)
        pages: list[dict[str, Any]] = []
        for load_id, evs in pages_by_load.items():
            started = next((e for e in evs if e.get("event") == "calendar.page.started"), None)
            first = next((e for e in evs if e.get("event") == "calendar.page.first_nonempty_result"), None)
            result_ev = next((e for e in reversed(evs) if e.get("event") == "calendar.page.result_completed"), None)
            finished = next((e for e in reversed(evs) if e.get("event") == "calendar.page.finished"), None)
            attached_jobs = sorted(
                {
                    str(e.get("jobId"))
                    for e in filtered
                    if e.get("loadId") == load_id and e.get("event") == "calendar.job.attached" and e.get("jobId")
                }
            )
            attached_set = set(attached_jobs)
            attributed = [
                e for e in filtered if e.get("loadId") == load_id or (e.get("jobId") and str(e["jobId"]) in attached_set)
            ]
            pages.append(
                {
                    "LoadId": load_id,
                    "StartedUtc": started.get("timestampUtc") if started else None,
                    "Profile": _details(started).get("stage") if started else None,
                    "WeekStart": _details(started).get("weekStart") if started else None,
                    "FirstNonemptyMilliseconds": _details(first).get("durationMilliseconds") if first else None,
                    "InitialRows": _details(first).get("count") if first else None,
                    "FinishedMilliseconds": _details(finished).get("durationMilliseconds") if finished else None,
                    "Outcome": _details(finished).get("outcome") if finished else None,
                    "Reason": _details(finished).get("reason") if finished else None,
                    "CompletionKind": _page_completion(finished),
                    "ProviderTraffic": _get_provider_traffic(attributed, budgets, complete_window),
                    "FinalRows": _details(result_ev).get("count") if result_ev else None,
                    "ResultOutcome": _details(result_ev).get("outcome") if result_ev else None,
                    "JobIds": attached_jobs,
                }
            )

        responses = [
            e
            for e in filtered
            if e.get("event") == "provider.headers.completed" and _details(e).get("statusCode") is not None
        ]
        http_counts: dict[tuple[Any, Any], int] = defaultdict(int)
        for resp in responses:
            d = _details(resp)
            http_counts[(d.get("provider"), d.get("statusCode"))] += 1
        http_rows = [
            {"Provider": prov, "StatusCode": code, "Responses": count}
            for (prov, code), count in http_counts.items()
        ]
        deferrals = [e for e in filtered if e.get("event") in ("provider.admission.deferred", "provider.outcome")]
        traffic = _get_provider_traffic(filtered, budgets, complete_window, apply_budgets=True)
        if not budgets:
            budget_status = "not_configured"
        elif any(t["BudgetStatus"] == "exceeded" for t in traffic):
            budget_status = "exceeded"
        elif any(t["BudgetStatus"] == "unknown" for t in traffic):
            budget_status = "unknown"
        else:
            budget_status = "within_budget"

        jobs_grouped: dict[str, list[dict[str, Any]]] = defaultdict(list)
        for ev in filtered:
            if ev.get("jobId") and str(ev.get("event") or "").startswith("scheduler."):
                jobs_grouped[str(ev["jobId"])].append(ev)
        job_summaries: list[dict[str, Any]] = []
        for jid, evs in jobs_grouped.items():
            last_final = next(
                (e for e in reversed(evs) if e.get("event") in ("scheduler.job.completed", "scheduler.job.failed")),
                None,
            )
            durable_evs = [e for e in evs if e.get("event") in DURABLE_EVENTS]
            job_summaries.append(
                {
                    "JobId": jid,
                    "HasFinalDurableTransition": last_final is not None,
                    "FinalDurableOutcome": _details(last_final).get("outcome") if last_final else None,
                    "LoadIds": sorted({str(e["loadId"]) for e in filtered if e.get("jobId") == jid and e.get("loadId")}),
                    "ExecutionStarts": sum(1 for e in evs if e.get("event") == "scheduler.execution.started"),
                    "ExecutionFinishes": sum(1 for e in evs if e.get("event") == "scheduler.execution.finished"),
                    "ExecutionDurations": _measure_durations(
                        [e for e in evs if e.get("event") == "scheduler.execution.finished"], decimals=3
                    ),
                    "DurableWriteDurations": _measure_durations(durable_evs, decimals=3),
                    "DurableOperations": [
                        {
                            "event": e.get("event"),
                            "Outcome": _details(e).get("outcome"),
                            "DurationMilliseconds": _details(e).get("durationMilliseconds"),
                        }
                        for e in durable_evs
                    ],
                    "Outcomes": _group_decisions([e for e in evs if e.get("event") in SCHEDULER_OUTCOME_EVENTS]),
                }
            )

        audit = {
            "CapturedUtc": _format_utc(datetime.now(UTC)),
            "SinceUtc": _format_utc(since_utc),
            "UntilUtc": _format_utc(until_utc),
            "FileCount": len(files),
            "SelectedEvents": len(filtered),
            "Evidence": {
                "HasEvents": bool(filtered),
                "OmittedEvents": omitted,
                "MalformedOrIncompleteRecords": read_stats["MalformedOrIncomplete"],
                "InvalidTimestampRecords": read_stats["InvalidTimestamps"],
                "RotatedFiles": read_stats["RotatedFiles"],
                "ArchivedFiles": read_stats["ArchivedFiles"],
                "SkippedIndexedFiles": read_stats["SkippedIndexedFiles"],
                "InvalidIndexes": read_stats["InvalidIndexes"],
                "IncompleteFiles": read_stats["IncompleteFiles"],
                "UnindexedArchives": read_stats["UnindexedArchives"],
                "CompleteObservedWindow": complete_window,
                "LossMarkers": loss_markers,
                "Note": (
                    "Missing refresh/clear events are not proof of correctness. Check health/version for writer health. "
                    "Timings are server-side; overlapping work is not additive."
                ),
            },
            "Pages": pages,
            "Traffic": {
                "Providers": traffic,
                "BudgetStatus": budget_status,
                "BudgetScope": "selected_time_window",
                "CountsAreLowerBounds": not complete_window,
                "Note": (
                    "HTTP responses count only status-coded header events. Attempts, logical requests and local "
                    "deferrals are separate observations. Per-load rows attribute shared jobs to each attached load "
                    "and must not be added together."
                ),
            },
            "Completion": {
                "EvidenceComplete": complete_window,
                "Pages": len(pages),
                "JobsWithFinalDurableTransition": sum(1 for j in job_summaries if j["HasFinalDurableTransition"]),
                "BackgroundDeadlines": sum(1 for p in pages if p["CompletionKind"] == "background_deadline"),
                "NavigationCancellations": sum(1 for p in pages if p["CompletionKind"] == "navigation_canceled"),
                "DisposalCancellations": sum(1 for p in pages if p["CompletionKind"] == "disposed_canceled"),
                "FailedPages": sum(1 for p in pages if p["CompletionKind"] == "failed"),
                "UnfinishedPages": sum(1 for p in pages if p["CompletionKind"] == "unfinished"),
                "Jobs": job_summaries,
                "ExecutionDurations": _measure_durations(
                    [e for e in filtered if e.get("event") == "scheduler.execution.finished"], decimals=3
                ),
                "DurableWriteDurations": _measure_durations(
                    [e for e in filtered if e.get("event") in DURABLE_EVENTS], decimals=3
                ),
                "Note": (
                    "Execution duration and durable-write operation duration are distinct. Writes can overlap or be "
                    "nested; these measurements are not an end-to-end sum. Missing terminals can be outside the "
                    "selected window."
                ),
            },
            "StatusCodedResponses": len(responses),
            "HttpResponses": http_rows,
            "ProviderDecisions": _group_decisions(deferrals),
            "ProviderRetryDeadlines": [
                {
                    "timestampUtc": e.get("timestampUtc"),
                    "Provider": _details(e).get("provider"),
                    "Reason": _details(e).get("reason"),
                    "RetryAtUtc": _details(e).get("retryAtUtc"),
                }
                for e in deferrals
                if _details(e).get("retryAtUtc")
            ],
            "ItemDecisions": _group_decisions([e for e in filtered if e.get("event") == "item_cache.item"]),
            "ComponentDecisions": _group_decisions([e for e in filtered if e.get("event") == "item_cache.decision"]),
            "ComponentResults": _group_decisions(
                [e for e in filtered if e.get("event") in ("item_cache.component", "item_cache.component.deferred")]
            ),
            "RatingValueChanges": _group_decisions([e for e in filtered if e.get("event") == "item_cache.result"]),
            "Writes": _group_decisions([e for e in filtered if e.get("event") == "item_cache.write.item"]),
            "ComponentWrites": _group_decisions([e for e in filtered if e.get("event") == "item_cache.write.component"]),
            "ReconciliationReasons": _group_decisions(
                [e for e in filtered if e.get("event") == "item_cache.reconcile.item"]
            ),
            "IncompleteWeeks": _group_decisions([e for e in filtered if e.get("event") == "calendar.cache.incomplete"]),
            "DegradedWeeks": _group_decisions([e for e in filtered if e.get("event") == "calendar.cache.degraded"]),
            "ValidatedPartialPublications": _group_decisions(
                [e for e in filtered if e.get("event") == "calendar.cache.validated_partial"]
            ),
            "SourceRetryPolicies": _group_decisions([e for e in filtered if e.get("event") == "source.retry.policy"]),
            "CacheOperations": _group_decisions(
                [e for e in filtered if e.get("event") in ("item_cache.read", "item_cache.write", "item_cache.reconcile")]
            ),
            "SchedulerOutcomes": _group_decisions(
                [e for e in filtered if e.get("event") == "scheduler.execution.finished"]
            ),
        }
        return audit, warnings

    if not options.summary:
        return filtered, warnings

    groups: dict[str, list[dict[str, Any]]] = defaultdict(list)
    for event in filtered:
        d = _details(event)
        key = f"{event.get('event') or ''} / {d.get('stage') or ''} / {d.get('provider') or ''} / {d.get('outcome') or ''}"
        groups[key].append(event)
    summary_rows: list[dict[str, Any]] = []
    for key, evs in groups.items():
        durations = _measure_durations(evs, decimals=2)
        total = 0.0
        has_dur = False
        for ev in evs:
            raw = _details(ev).get("durationMilliseconds")
            if raw is not None and not isinstance(raw, bool):
                try:
                    total += float(raw)
                    has_dur = True
                except (ValueError, TypeError):
                    continue
        summary_rows.append(
            {
                "EventStageProviderOutcome": key,
                "Count": len(evs),
                "TotalMilliseconds": round(total, 2) if has_dur else None,
                "P50Milliseconds": durations["P50Milliseconds"],
                "P95Milliseconds": durations["P95Milliseconds"],
                "MaximumMilliseconds": durations["MaximumMilliseconds"],
            }
        )
    return summary_rows, warnings


def _parse_guid_arg(value: str | None) -> str:
    if not value:
        return ""
    parsed = uuid.UUID(value)
    return parsed.hex if parsed.int != 0 else ""


def build_parser() -> argparse.ArgumentParser:
    default_dir = Path(__file__).resolve().parent.parent / ".local-data" / "logs" / "performance"
    parser = argparse.ArgumentParser(description="Analyze PremiereCalendar NDJSON performance traces.")
    parser.add_argument("--log-directory", type=Path, default=default_dir)
    parser.add_argument("--load-id", default="")
    parser.add_argument("--job-id", default="")
    parser.add_argument("--instance-id", default="")
    parser.add_argument("--week-start", default="")
    parser.add_argument("--since-utc", default=None, help="Inclusive ISO-8601 UTC start (default: now - 7d).")
    parser.add_argument("--until-utc", default=None, help="Exclusive ISO-8601 UTC end (default: now).")
    parser.add_argument(
        "--provider-response-budget", action="append", default=[],
        help="Repeatable provider=count budget constraint.",
    )
    parser.add_argument("--provider-response-budgets", default=None, help="JSON object mapping provider to count.")
    parser.add_argument("--maximum-events", type=int, default=100000)
    parser.add_argument("--summary", action="store_true")
    parser.add_argument("--cache-audit", action="store_true")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        budgets: dict[str, Any] = {}
        if args.provider_response_budgets:
            loaded = json.loads(args.provider_response_budgets)
            if not isinstance(loaded, dict):
                raise ValueError("--provider-response-budgets must be a JSON object.")
            budgets.update(loaded)
        for item in args.provider_response_budget:
            if "=" not in item:
                raise ValueError(f"Expected provider=count, got {item!r}.")
            k, v = item.split("=", 1)
            budgets[k.strip()] = v.strip()

        until_utc = parse_utc_datetime(args.until_utc) if args.until_utc else datetime.now(UTC)
        since_utc = parse_utc_datetime(args.since_utc) if args.since_utc else (until_utc - timedelta(days=7))
        if args.since_utc and since_utc is None:
            raise ValueError(f"Invalid --since-utc timestamp: {args.since_utc!r}")
        if args.until_utc and until_utc is None:
            raise ValueError(f"Invalid --until-utc timestamp: {args.until_utc!r}")

        options = TraceOptions(
            log_directory=args.log_directory,
            load_id=_parse_guid_arg(args.load_id),
            job_id=_parse_guid_arg(args.job_id),
            instance_id=_parse_guid_arg(args.instance_id),
            week_start=args.week_start,
            since_utc=since_utc,
            until_utc=until_utc,
            provider_response_budgets=budgets,
            maximum_events=args.maximum_events,
            summary=args.summary,
            cache_audit=args.cache_audit,
        )
        result, warnings = analyze_performance_logs(options)
    except FileNotFoundError as exc:
        print(str(exc), file=sys.stderr)
        return 4
    except ValueError as exc:
        print(str(exc), file=sys.stderr)
        return 2

    for warning in warnings:
        print(f"WARNING: {warning}", file=sys.stderr)
    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
