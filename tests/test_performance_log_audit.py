"""Side-by-side migration of tests/PerformanceLogAudit.Tests.ps1.

Verifies eng/read_calendar_performance.py event correlation, loss/malformed
markers, rating clearing identities, raw+gz deduplication, archive indexes,
full calendar-month shared-job attribution, explicit response budgets, and
hidden-file discovery on Windows.
"""

from __future__ import annotations

import ctypes
import gzip
import json
import os
import shutil
import stat
import sys
import tempfile
import unittest
from collections.abc import Callable
from ctypes import wintypes
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent
ENG_DIR = REPO_ROOT / "eng"
if str(ENG_DIR) not in sys.path:
    sys.path.insert(0, str(ENG_DIR))

import read_calendar_performance as rcp  # noqa: E402

FILE_ATTRIBUTE_HIDDEN = 0x02


def _remove_readonly(func: Callable[[str], object], path: str, _exc: BaseException) -> None:
    os.chmod(path, stat.S_IWRITE)
    func(path)


def _utc(text: str) -> datetime:
    parsed = rcp.parse_utc_datetime(text)
    assert parsed is not None
    return parsed.astimezone(UTC)


def _set_hidden_windows(path: Path) -> None:
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.SetFileAttributesW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD]
    kernel32.SetFileAttributesW.restype = wintypes.BOOL
    ok = kernel32.SetFileAttributesW(str(path), FILE_ATTRIBUTE_HIDDEN)
    if not ok:
        raise OSError(ctypes.get_last_error(), f"SetFileAttributesW failed for {path}")


class PerformanceLogAuditTests(unittest.TestCase):
    """Preserves all 23 checks from tests/PerformanceLogAudit.Tests.ps1."""

    def setUp(self) -> None:
        self.temp_base = Path(tempfile.gettempdir()).resolve()
        self.sandbox = Path(tempfile.mkdtemp(prefix="pc-log-audit-")).resolve()
        self.addCleanup(self._cleanup_sandbox)

    def _cleanup_sandbox(self) -> None:
        full = self.sandbox.resolve()
        if full.exists() and full.is_relative_to(self.temp_base):
            shutil.rmtree(full, onexc=_remove_readonly)

    def test_correlation_archives_and_hidden_log_file(self) -> None:
        # PerformanceLogAudit.Tests.ps1: single-load cache audit, truncation, empty window, raw+gz, and archive indexes.
        instance = "11111111111111111111111111111111"
        load = "22222222222222222222222222222222"
        job = "33333333333333333333333333333333"
        log = self.sandbox / f"performance-20261103T170000Z-{instance}-000001.ndjson"
        rows: list[dict[str, Any]] = [
            {"event": "calendar.page.started", "loadId": load, "details": {"stage": "series", "weekStart": "2026-11-02"}},
            {"event": "calendar.job.attached", "loadId": load, "jobId": job, "details": {"outcome": "created"}},
            {"event": "calendar.page.first_nonempty_result", "loadId": load, "details": {"durationMilliseconds": 25, "count": 33}},
            {"event": "provider.headers.completed", "jobId": job, "details": {"provider": "omdb", "statusCode": 200}},
            {"event": "provider.attempt.completed", "jobId": job, "details": {"provider": "watchmode", "outcome": "failed"}},
            {
                "event": "provider.admission.deferred",
                "jobId": job,
                "details": {
                    "provider": "watchmode",
                    "outcome": "deferred",
                    "reason": "local_backoff",
                    "retryAtUtc": "2026-11-03T17:15:00Z",
                },
            },
            {
                "event": "item_cache.component",
                "jobId": job,
                "details": {
                    "provider": "omdb",
                    "stage": "external_ratings",
                    "outcome": "provider_verified_empty",
                    "reason": "verified_empty",
                    "itemId": 901,
                    "mediaType": "Movie",
                    "durationMilliseconds": 10,
                },
            },
            {
                "event": "item_cache.result",
                "jobId": job,
                "details": {
                    "stage": "ratings",
                    "outcome": "cleared",
                    "reason": "accepted_projection",
                    "itemId": 901,
                    "mediaType": "Movie",
                    "count": 1,
                    "total": 1,
                    "durationMilliseconds": 12,
                },
            },
            {
                "event": "item_cache.result",
                "jobId": job,
                "details": {
                    "stage": "ratings",
                    "outcome": "cleared",
                    "reason": "accepted_projection",
                    "itemId": 901,
                    "mediaType": "Series",
                    "count": 1,
                    "total": 1,
                    "durationMilliseconds": 12,
                },
            },
            {
                "event": "item_cache.write.component",
                "jobId": job,
                "details": {
                    "stage": "ratings",
                    "outcome": "accepted_projection",
                    "itemId": 901,
                    "mediaType": "Movie",
                    "durationMilliseconds": 12,
                },
            },
            {
                "event": "item_cache.reconcile.item",
                "jobId": job,
                "details": {
                    "stage": "Series",
                    "outcome": "discovery_required",
                    "reason": "canonical_date_changed",
                    "itemId": 902,
                },
            },
            {
                "event": "item_cache.write.item",
                "jobId": job,
                "details": {
                    "stage": "Series",
                    "outcome": "concurrency_rejected",
                    "reason": "metadata_generation_changed",
                    "itemId": 903,
                },
            },
            {"event": "calendar.page.finished", "loadId": load, "details": {"outcome": "partial", "durationMilliseconds": 100}},
            {"event": "diagnostics.loss", "details": {"count": 2}},
        ]
        lines = []
        for seq, row in enumerate(rows, start=1):
            record = dict(row)
            record["timestampUtc"] = "2026-11-03T17:00:00Z"
            record["instanceId"] = instance
            record["eventSequence"] = seq
            lines.append(json.dumps(record, separators=(",", ":")))
        lines.append('{"incomplete":')
        log.write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")
        if os.name == "nt":
            _set_hidden_windows(log)

        audit, _warnings = rcp.analyze_performance_logs(
            rcp.TraceOptions(
                log_directory=self.sandbox,
                load_id=load,
                instance_id=instance,
                since_utc=_utc("2026-11-03T16:00:00Z"),
                until_utc=_utc("2026-11-05T00:00:00Z"),
                cache_audit=True,
            )
        )
        self.assertEqual(audit["SelectedEvents"], len(rows))
        self.assertEqual(audit["StatusCodedResponses"], 1)
        self.assertEqual(audit["Evidence"]["MalformedOrIncompleteRecords"], 1)
        self.assertEqual(audit["Evidence"]["LossMarkers"], 1)
        self.assertEqual(len(audit["Pages"]), 1)
        self.assertEqual(audit["Pages"][0]["FirstNonemptyMilliseconds"], 25)
        self.assertIn(job, audit["Pages"][0]["JobIds"])
        self.assertEqual(
            len([r for r in audit["ComponentResults"] if r["Outcome"] == "provider_verified_empty"]),
            1,
        )
        self.assertEqual(
            len(
                [
                    r
                    for r in audit["RatingValueChanges"]
                    if r["Outcome"] == "cleared" and r["Reason"] == "accepted_projection"
                ]
            ),
            2,
        )
        self.assertEqual(
            len([r for r in audit["ComponentWrites"] if r["Outcome"] == "accepted_projection"]),
            1,
        )
        self.assertEqual(
            len([r for r in audit["ReconciliationReasons"] if r["Reason"] == "canonical_date_changed"]),
            1,
        )
        self.assertEqual(
            len([r for r in audit["Writes"] if r["Outcome"] == "concurrency_rejected"]),
            1,
        )
        self.assertEqual(len(audit["ProviderRetryDeadlines"]), 1)

        limited, _warnings = rcp.analyze_performance_logs(
            rcp.TraceOptions(
                log_directory=self.sandbox,
                load_id=load,
                since_utc=_utc("2026-11-03T16:00:00Z"),
                until_utc=_utc("2026-11-05T00:00:00Z"),
                maximum_events=2,
                cache_audit=True,
            )
        )
        self.assertEqual(limited["Evidence"]["OmittedEvents"], len(rows) - 2)

        empty, _warnings = rcp.analyze_performance_logs(
            rcp.TraceOptions(
                log_directory=self.sandbox,
                since_utc=_utc("2026-11-04T00:00:00Z"),
                until_utc=_utc("2026-11-05T00:00:00Z"),
                cache_audit=True,
            )
        )
        self.assertFalse(empty["Evidence"]["HasEvents"])
        self.assertEqual(empty["SelectedEvents"], 0)

        # Interrupted publication must not duplicate raw + gzip events.
        archive_path = Path(str(log) + ".gz")
        with log.open("rb") as src, gzip.open(archive_path, "wb", compresslevel=1) as dst:
            shutil.copyfileobj(src, dst)
        duplicate, _warnings = rcp.analyze_performance_logs(
            rcp.TraceOptions(
                log_directory=self.sandbox,
                since_utc=_utc("2026-11-03T16:00:00Z"),
                until_utc=_utc("2026-11-05T00:00:00Z"),
                cache_audit=True,
            )
        )
        self.assertEqual(duplicate["SelectedEvents"], len(rows))
        self.assertEqual(duplicate["Evidence"]["ArchivedFiles"], 0)

        # Legacy unindexed gzip archive fallback.
        log.unlink()
        archived, _warnings = rcp.analyze_performance_logs(
            rcp.TraceOptions(
                log_directory=self.sandbox,
                since_utc=_utc("2026-11-03T16:00:00Z"),
                until_utc=_utc("2026-11-05T00:00:00Z"),
                cache_audit=True,
            )
        )
        self.assertEqual(archived["SelectedEvents"], len(rows))
        self.assertEqual(archived["Evidence"]["MalformedOrIncompleteRecords"], 1)
        self.assertEqual(archived["Evidence"]["ArchivedFiles"], 1)
        self.assertEqual(archived["Evidence"]["UnindexedArchives"], 1)

        # Incomplete indexed archive remains visible evidence.
        Path(str(archive_path) + ".index.json").write_text(
            json.dumps(
                {
                    "version": 1,
                    "compressedBytes": archive_path.stat().st_size,
                    "complete": False,
                    "maximumTimestampUtc": "2026-11-03T17:00:00Z",
                },
                separators=(",", ":"),
            ),
            encoding="utf-8",
            newline="\n",
        )
        indexed, _warnings = rcp.analyze_performance_logs(
            rcp.TraceOptions(
                log_directory=self.sandbox,
                since_utc=_utc("2026-11-03T16:00:00Z"),
                until_utc=_utc("2026-11-05T00:00:00Z"),
                cache_audit=True,
            )
        )
        self.assertEqual(indexed["SelectedEvents"], len(rows))
        self.assertEqual(indexed["Evidence"]["IncompleteFiles"], 1)

        # Indexed trace outside the window is skipped without decompressing invalid gzip body.
        old_archive = self.sandbox / f"performance-20260101T1700000000000Z-{instance}-000002.ndjson.gz"
        old_archive.write_bytes(bytes([0, 1, 2, 3]))
        Path(str(old_archive) + ".index.json").write_text(
            json.dumps(
                {
                    "version": 1,
                    "compressedBytes": 4,
                    "complete": True,
                    "maximumTimestampUtc": "2026-01-01T17:00:00Z",
                },
                separators=(",", ":"),
            ),
            encoding="utf-8",
            newline="\n",
        )
        skipped, _warnings = rcp.analyze_performance_logs(
            rcp.TraceOptions(
                log_directory=self.sandbox,
                since_utc=_utc("2026-11-03T16:00:00Z"),
                until_utc=_utc("2026-11-05T00:00:00Z"),
                cache_audit=True,
            )
        )
        self.assertEqual(skipped["Evidence"]["SkippedIndexedFiles"], 1)
        self.assertEqual(skipped["SelectedEvents"], len(rows))

    def test_full_calendar_month_shared_jobs_and_budgets(self) -> None:
        # PerformanceLogAudit.Tests.ps1: bounded month window, shared-job attribution, and response budgets.
        instance = "11111111111111111111111111111111"
        month_dir = self.sandbox / "month"
        month_dir.mkdir()
        load_a = "a" * 32
        load_b = "b" * 32
        job_a = "c" * 32
        job_b = "d" * 32
        shared_job = "e" * 32
        month_log = month_dir / f"performance-20261101T0000000000000Z-{instance}-000001.ndjson"
        month_rows: list[dict[str, Any]] = [
            {"event": "calendar.page.started", "loadId": load_a, "details": {"weekStart": "2026-11-02", "stage": "series"}},
            {"event": "calendar.job.attached", "loadId": load_a, "jobId": job_a},
            {"event": "calendar.job.attached", "loadId": load_a, "jobId": shared_job},
            {
                "event": "calendar.page.finished",
                "loadId": load_a,
                "details": {"outcome": "deadline", "reason": "background_budget", "durationMilliseconds": 10000},
            },
            {"event": "calendar.page.started", "loadId": load_b, "details": {"weekStart": "2026-11-16", "stage": "series"}},
            {"event": "calendar.job.attached", "loadId": load_b, "jobId": job_b},
            {"event": "calendar.job.attached", "loadId": load_b, "jobId": shared_job},
            {
                "event": "calendar.page.finished",
                "loadId": load_b,
                "details": {"outcome": "canceled", "reason": "superseded", "durationMilliseconds": 2500},
            },
            {"event": "scheduler.execution.started", "jobId": job_a},
            {"event": "provider.request.started", "jobId": job_a, "details": {"provider": "watchmode"}},
            {"event": "provider.attempt.started", "jobId": job_a, "details": {"provider": "watchmode", "attempt": 1}},
            {"event": "provider.headers.completed", "jobId": job_a, "details": {"provider": "watchmode", "statusCode": 429}},
            {"event": "provider.attempt.completed", "jobId": job_a, "details": {"provider": "watchmode", "outcome": "throttled", "attempt": 1}},
            {"event": "provider.attempt.started", "jobId": job_a, "details": {"provider": "watchmode", "attempt": 2}},
            {"event": "provider.headers.completed", "jobId": job_a, "details": {"provider": "watchmode", "statusCode": 200}},
            {"event": "provider.attempt.completed", "jobId": job_a, "details": {"provider": "watchmode", "outcome": "success", "attempt": 2}},
            {"event": "provider.request.completed", "jobId": job_a, "details": {"provider": "watchmode", "outcome": "success"}},
            {"event": "provider.request.started", "jobId": job_a, "details": {"provider": "watchmode"}},
            {"event": "provider.admission.deferred", "jobId": job_a, "details": {"provider": "watchmode", "reason": "local_backoff"}},
            {"event": "provider.request.completed", "jobId": job_a, "details": {"provider": "watchmode", "outcome": "deferred"}},
            {"event": "scheduler.execution.finished", "jobId": job_a, "details": {"outcome": "completed", "durationMilliseconds": 5000}},
            {"event": "scheduler.job.completed", "jobId": job_a, "details": {"outcome": "completed", "stage": "durable", "durationMilliseconds": 12}},
            {"event": "scheduler.execution.started", "jobId": job_b},
            {"event": "provider.request.started", "jobId": job_b, "details": {"provider": "omdb"}},
            {"event": "provider.attempt.started", "jobId": job_b, "details": {"provider": "omdb"}},
            {"event": "provider.headers.completed", "jobId": job_b, "details": {"provider": "omdb", "statusCode": 401}},
            {"event": "provider.attempt.completed", "jobId": job_b, "details": {"provider": "omdb", "outcome": "authenticationfailure"}},
            {"event": "provider.request.completed", "jobId": job_b, "details": {"provider": "omdb", "outcome": "authenticationfailure"}},
            {"event": "provider.request.started", "jobId": job_b, "details": {"provider": "omdb"}},
            {"event": "provider.attempt.started", "jobId": job_b, "details": {"provider": "omdb"}},
            {"event": "provider.headers.completed", "jobId": job_b, "details": {"provider": "omdb", "outcome": "networkfailure"}},
            {"event": "provider.attempt.completed", "jobId": job_b, "details": {"provider": "omdb", "outcome": "networkfailure"}},
            {"event": "provider.request.completed", "jobId": job_b, "details": {"provider": "omdb", "outcome": "networkfailure"}},
            {"event": "scheduler.execution.finished", "jobId": job_b, "details": {"outcome": "partial", "durationMilliseconds": 8000}},
            {"event": "scheduler.job.completed", "jobId": job_b, "details": {"outcome": "partial", "stage": "durable", "durationMilliseconds": 15}},
            {"event": "scheduler.execution.started", "jobId": shared_job},
            {"event": "provider.request.started", "jobId": shared_job, "details": {"provider": "fanart"}},
            {"event": "provider.attempt.started", "jobId": shared_job, "details": {"provider": "fanart"}},
            {"event": "provider.headers.completed", "jobId": shared_job, "details": {"provider": "fanart", "statusCode": 403}},
            {"event": "provider.attempt.completed", "jobId": shared_job, "details": {"provider": "fanart", "outcome": "accessdenied"}},
            {"event": "provider.request.completed", "jobId": shared_job, "details": {"provider": "fanart", "outcome": "accessdenied"}},
            {"event": "scheduler.execution.finished", "jobId": shared_job, "details": {"outcome": "failed", "durationMilliseconds": 900}},
            {"event": "scheduler.job.failed", "jobId": shared_job, "details": {"outcome": "failed", "stage": "durable", "durationMilliseconds": 7}},
        ]
        lines = []
        for seq, row in enumerate(month_rows, start=1):
            record = dict(row)
            record["timestampUtc"] = "2026-11-03T12:00:00Z" if record.get("loadId") == load_a else "2026-11-20T12:00:00Z"
            record["instanceId"] = instance
            record["eventSequence"] = seq
            lines.append(json.dumps(record, separators=(",", ":")))
        # Upper boundary is exclusive.
        lines.append(
            json.dumps(
                {
                    "event": "provider.headers.completed",
                    "timestampUtc": "2026-12-01T00:00:00Z",
                    "jobId": job_b,
                    "details": {"provider": "omdb", "statusCode": 500},
                },
                separators=(",", ":"),
            )
        )
        month_log.write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")

        since = _utc("2026-11-01T00:00:00Z")
        until = _utc("2026-12-01T00:00:00Z")

        month, _warnings = rcp.analyze_performance_logs(
            rcp.TraceOptions(
                log_directory=month_dir,
                since_utc=since,
                until_utc=until,
                provider_response_budgets={"watchmode": 2, "omdb": 1, "fanart": 1},
                cache_audit=True,
            )
        )
        self.assertEqual(month["SelectedEvents"], len(month_rows))
        self.assertEqual(month["Traffic"]["BudgetStatus"], "within_budget")
        self.assertTrue(month["Evidence"]["CompleteObservedWindow"])

        by_provider = {p["Provider"]: p for p in month["Traffic"]["Providers"]}
        watch = by_provider["watchmode"]
        omdb = by_provider["omdb"]
        self.assertEqual(watch["ActualHttpResponses"], 2)
        self.assertEqual(watch["LogicalRequestsStarted"], 2)
        self.assertEqual(watch["AttemptsStarted"], 2)
        self.assertEqual(watch["LocalDeferrals"], 1)
        self.assertEqual(omdb["ActualHttpResponses"], 1)
        self.assertEqual(omdb["HeaderFailuresWithoutStatus"], 1)
        self.assertEqual(by_provider["fanart"]["ActualHttpResponses"], 1)

        by_load = {p["LoadId"]: p for p in month["Pages"]}
        page_a = by_load[load_a]
        page_b = by_load[load_b]
        page_a_prov = {p["Provider"]: p for p in page_a["ProviderTraffic"]}
        page_b_prov = {p["Provider"]: p for p in page_b["ProviderTraffic"]}
        self.assertNotIn("omdb", page_a_prov)
        self.assertNotIn("watchmode", page_b_prov)
        self.assertEqual(page_a_prov["fanart"]["ActualHttpResponses"], 1)
        self.assertEqual(page_b_prov["fanart"]["ActualHttpResponses"], 1)

        completion = month["Completion"]
        self.assertEqual(completion["BackgroundDeadlines"], 1)
        self.assertEqual(completion["NavigationCancellations"], 1)
        self.assertEqual(completion["ExecutionDurations"]["MaximumMilliseconds"], 8000)
        self.assertEqual(completion["DurableWriteDurations"]["MaximumMilliseconds"], 15)
        shared_entry = next(j for j in completion["Jobs"] if j["JobId"] == shared_job)
        self.assertEqual(len(shared_entry["LoadIds"]), 2)

        exceeded, _warnings = rcp.analyze_performance_logs(
            rcp.TraceOptions(
                log_directory=month_dir,
                since_utc=since,
                until_utc=until,
                provider_response_budgets={"watchmode": 1, "omdb": 1, "fanart": 1},
                cache_audit=True,
            )
        )
        self.assertEqual(exceeded["Traffic"]["BudgetStatus"], "exceeded")
        ex_watch = next(p for p in exceeded["Traffic"]["Providers"] if p["Provider"] == "watchmode")
        self.assertEqual(ex_watch["BudgetStatus"], "exceeded")

        unconfigured, _warnings = rcp.analyze_performance_logs(
            rcp.TraceOptions(log_directory=month_dir, since_utc=since, until_utc=until, cache_audit=True)
        )
        self.assertEqual(unconfigured["Traffic"]["BudgetStatus"], "not_configured")

        unknown, _warnings = rcp.analyze_performance_logs(
            rcp.TraceOptions(
                log_directory=month_dir,
                since_utc=since,
                until_utc=until,
                provider_response_budgets={"tmdb": 0},
                cache_audit=True,
            )
        )
        self.assertEqual(unknown["Traffic"]["BudgetStatus"], "unknown")

        with month_log.open("a", encoding="utf-8", newline="\n") as handle:
            handle.write(
                json.dumps(
                    {"event": "diagnostics.loss", "timestampUtc": "2026-11-20T12:01:00Z", "droppedEvents": 1},
                    separators=(",", ":"),
                )
                + "\n"
            )
        loss_budget, _warnings = rcp.analyze_performance_logs(
            rcp.TraceOptions(
                log_directory=month_dir,
                since_utc=since,
                until_utc=until,
                provider_response_budgets={"watchmode": 100, "omdb": 100, "fanart": 100},
                cache_audit=True,
            )
        )
        self.assertEqual(loss_budget["Traffic"]["BudgetStatus"], "unknown")
        self.assertTrue(loss_budget["Traffic"]["CountsAreLowerBounds"])

        omitted_budget, _warnings = rcp.analyze_performance_logs(
            rcp.TraceOptions(
                log_directory=month_dir,
                since_utc=since,
                until_utc=until,
                maximum_events=2,
                provider_response_budgets={"watchmode": 100},
                cache_audit=True,
            )
        )
        self.assertEqual(omitted_budget["Traffic"]["BudgetStatus"], "unknown")


if __name__ == "__main__":
    unittest.main()
