"""Publish or preview staged canonical NAS documents produced by render_nas_docs.py.

Python equivalent of eng/release/nas-docs/Apply-NasDocs.ps1. Without --apply it
prints the manifest preview and never opens canonical files for writing.
"""

from __future__ import annotations

import argparse
import ctypes
import hashlib
import json
import os
import sys
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

ALLOWED_TARGETS: tuple[str, ...] = (
    "services/premierecalendar/README.md",
    "README.md",
    "08-applications-and-services.md",
    "04-change-management.md",
    "CHANGELOG.md",
)


class NasDocsError(RuntimeError):
    """Raised when NAS document manifest validation or publication fails."""


class ExclusiveFileHandle:
    """In-place exclusive read/write file handle keeping ownership and ACLs intact."""

    def __init__(self, path: Path) -> None:
        self.path = path
        self._handle: Any = None
        self._fd: int | None = None
        self._closed = False
        if os.name == "nt":
            self._open_windows(path)
        else:
            self._open_posix(path)

    def _open_windows(self, path: Path) -> None:
        from ctypes import wintypes

        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel32.CreateFileW.argtypes = [
            wintypes.LPCWSTR,
            wintypes.DWORD,
            wintypes.DWORD,
            wintypes.LPVOID,
            wintypes.DWORD,
            wintypes.DWORD,
            wintypes.HANDLE,
        ]
        kernel32.CreateFileW.restype = wintypes.HANDLE
        kernel32.GetFileSizeEx.argtypes = [
            wintypes.HANDLE,
            ctypes.POINTER(wintypes.LARGE_INTEGER),
        ]
        kernel32.GetFileSizeEx.restype = wintypes.BOOL
        kernel32.SetFilePointerEx.argtypes = [
            wintypes.HANDLE,
            wintypes.LARGE_INTEGER,
            ctypes.POINTER(wintypes.LARGE_INTEGER),
            wintypes.DWORD,
        ]
        kernel32.SetFilePointerEx.restype = wintypes.BOOL
        kernel32.ReadFile.argtypes = [
            wintypes.HANDLE,
            wintypes.LPVOID,
            wintypes.DWORD,
            ctypes.POINTER(wintypes.DWORD),
            wintypes.LPVOID,
        ]
        kernel32.ReadFile.restype = wintypes.BOOL
        kernel32.WriteFile.argtypes = [
            wintypes.HANDLE,
            wintypes.LPVOID,
            wintypes.DWORD,
            ctypes.POINTER(wintypes.DWORD),
            wintypes.LPVOID,
        ]
        kernel32.WriteFile.restype = wintypes.BOOL
        kernel32.SetEndOfFile.argtypes = [wintypes.HANDLE]
        kernel32.SetEndOfFile.restype = wintypes.BOOL
        kernel32.FlushFileBuffers.argtypes = [wintypes.HANDLE]
        kernel32.FlushFileBuffers.restype = wintypes.BOOL
        kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
        kernel32.CloseHandle.restype = wintypes.BOOL
        generic_read = 0x80000000
        generic_write = 0x40000000
        open_existing = 3
        file_attribute_normal = 0x80
        invalid_handle = wintypes.HANDLE(-1).value
        handle = kernel32.CreateFileW(
            str(path),
            generic_read | generic_write,
            0,  # FILE_SHARE_NONE
            None,
            open_existing,
            file_attribute_normal,
            None,
        )
        if not handle or handle == invalid_handle:
            err = ctypes.get_last_error()
            raise OSError(err, f"Could not open {path} exclusively (Win32 error {err}).")
        self._handle = handle
        self._kernel32 = kernel32

    def _open_posix(self, path: Path) -> None:
        import fcntl

        fd = os.open(str(path), os.O_RDWR)
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError:
            os.close(fd)
            raise
        self._fd = fd

    def read_all(self) -> bytes:
        if os.name == "nt":
            from ctypes import wintypes

            size = wintypes.LARGE_INTEGER(0)
            if not self._kernel32.GetFileSizeEx(self._handle, ctypes.byref(size)):
                err = ctypes.get_last_error()
                raise OSError(err, f"GetFileSizeEx failed on {self.path} (Win32 error {err}).")
            total = int(size.value)
            if total < 0:
                raise OSError(f"Invalid file size {total} for {self.path}.")
            self._seek_windows(0)
            buf = ctypes.create_string_buffer(total)
            read_bytes = wintypes.DWORD(0)
            offset = 0
            while offset < total:
                chunk_size = min(1024 * 1024, total - offset)
                chunk_buf = ctypes.create_string_buffer(chunk_size)
                ok = self._kernel32.ReadFile(self._handle, chunk_buf, chunk_size, ctypes.byref(read_bytes), None)
                if not ok:
                    err = ctypes.get_last_error()
                    raise OSError(err, f"ReadFile failed on {self.path} (Win32 error {err}).")
                if read_bytes.value == 0:
                    raise OSError(f"Unexpected EOF while reading {self.path}.")
                buf[offset : offset + read_bytes.value] = chunk_buf.raw[: read_bytes.value]
                offset += read_bytes.value
            return buf.raw
        os.lseek(self._fd, 0, os.SEEK_SET)
        chunks: list[bytes] = []
        while True:
            chunk = os.read(self._fd, 65536)
            if not chunk:
                break
            chunks.append(chunk)
        return b"".join(chunks)

    def _seek_windows(self, pos: int) -> None:
        from ctypes import wintypes

        dist = wintypes.LARGE_INTEGER(pos)
        ok = self._kernel32.SetFilePointerEx(self._handle, dist, None, 0)
        if not ok:
            err = ctypes.get_last_error()
            raise OSError(err, f"SetFilePointerEx failed on {self.path} (Win32 error {err}).")

    def replace_all(self, data: bytes) -> None:
        if os.name == "nt":
            from ctypes import wintypes

            self._seek_windows(0)
            offset = 0
            written = wintypes.DWORD(0)
            while offset < len(data):
                chunk = data[offset : offset + 1024 * 1024]
                ok = self._kernel32.WriteFile(self._handle, chunk, len(chunk), ctypes.byref(written), None)
                if not ok:
                    err = ctypes.get_last_error()
                    raise OSError(err, f"WriteFile failed on {self.path} (Win32 error {err}).")
                if written.value == 0:
                    raise OSError(f"WriteFile wrote 0 bytes to {self.path}.")
                offset += written.value
            if not self._kernel32.SetEndOfFile(self._handle):
                err = ctypes.get_last_error()
                raise OSError(err, f"SetEndOfFile failed on {self.path} (Win32 error {err}).")
            if not self._kernel32.FlushFileBuffers(self._handle):
                err = ctypes.get_last_error()
                raise OSError(err, f"FlushFileBuffers failed on {self.path} (Win32 error {err}).")
            return
        os.lseek(self._fd, 0, os.SEEK_SET)
        view = memoryview(data)
        offset = 0
        while offset < len(data):
            offset += os.write(self._fd, view[offset:])
        os.ftruncate(self._fd, len(data))
        os.fsync(self._fd)

    def close(self) -> None:
        if self._closed:
            return
        self._closed = True
        if os.name == "nt" and self._handle is not None:
            self._kernel32.CloseHandle(self._handle)
            self._handle = None
        elif self._fd is not None:
            os.close(self._fd)
            self._fd = None


@dataclass(frozen=True)
class ApplyNasDocsPlan:
    manifest_file: Path
    stage_root: Path
    manifest: dict[str, Any]
    apply_requested: bool
    preview: dict[str, Any]


def _normalize_prefix(path: Path) -> str:
    text = str(path.resolve(strict=False)).rstrip("\\/")
    sep = "\\" if "\\" in text and "/" not in text else os.sep
    return text + sep


def _is_under_stage(candidate: Path, stage_prefix: str) -> bool:
    cand_text = str(candidate.resolve(strict=False))
    if os.name == "nt":
        return cand_text.lower().startswith(stage_prefix.lower())
    return cand_text.startswith(stage_prefix)


def _paths_equal(left: Path, right: Path) -> bool:
    l_str = str(left.resolve(strict=False))
    r_str = str(right.resolve(strict=False))
    return l_str.lower() == r_str.lower() if os.name == "nt" else l_str == r_str


def _sha256_upper(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest().upper()


def _utc_now_stamp() -> str:
    now = datetime.now(UTC)
    return now.strftime("%Y%m%dT%H%M%S") + f"{now.microsecond:06d}0Z"


def plan_apply_nas_docs(
    manifest_path: str | Path,
    *,
    stage_root: str | Path | None = None,
    apply_changes: bool = False,
) -> ApplyNasDocsPlan:
    manifest_file = Path(os.path.abspath(str(manifest_path))).resolve(strict=False)
    resolved_stage = (
        Path(os.path.abspath(str(stage_root))).resolve(strict=False)
        if stage_root
        else manifest_file.parent.parent
    )
    stage_prefix = _normalize_prefix(resolved_stage)
    if not _is_under_stage(manifest_file, stage_prefix):
        raise NasDocsError("The manifest must be inside the staging root.")
    if not manifest_file.is_file():
        raise NasDocsError(f"Manifest file does not exist: {manifest_file}")
    manifest = json.loads(manifest_file.read_text(encoding="utf-8-sig"))
    if not isinstance(manifest, dict) or manifest.get("phase") not in ("candidate", "installed"):
        raise NasDocsError("Unexpected staged release manifest.")
    preview = {
        "version": manifest.get("version"),
        "phase": manifest.get("phase"),
        "readyToApply": manifest.get("readyToApply"),
        "documents": manifest.get("documents"),
    }
    return ApplyNasDocsPlan(
        manifest_file=manifest_file,
        stage_root=resolved_stage,
        manifest=manifest,
        apply_requested=apply_changes,
        preview=preview,
    )


def apply_nas_docs(
    plan: ApplyNasDocsPlan,
    *,
    file_opener: Callable[[Path], Any] | None = None,
    backup_stamp: str | None = None,
) -> dict[str, Any]:
    if not plan.apply_requested:
        return plan.preview
    manifest = plan.manifest
    if manifest.get("readyToApply") is not True:
        raise NasDocsError(
            "Pending identities or required gate evidence remain; the canonical files were not opened for writing."
        )
    documents = manifest.get("documents")
    if not isinstance(documents, list) or len(documents) != len(ALLOWED_TARGETS):
        raise NasDocsError("Expected exactly five canonical documents.")

    canonical_root = Path(str(manifest["canonicalRoot"]).rstrip("\\/"))
    stage_prefix = _normalize_prefix(plan.stage_root)
    opener = file_opener or ExclusiveFileHandle
    stamp = backup_stamp or _utc_now_stamp()
    backup_dir = plan.manifest_file.parent / f"apply-backups-{stamp}"

    opened: list[tuple[dict[str, Any], Any, bytes, bytes]] = []
    receipt: list[dict[str, Any]] = []
    seen: set[str] = set()
    try:
        for doc in documents:
            rel = str(doc.get("relativePath", ""))
            rel_key = rel.lower()
            if rel not in ALLOWED_TARGETS or rel_key in seen:
                raise NasDocsError("Unapproved or duplicate canonical target.")
            seen.add(rel_key)
            expected = (canonical_root / rel).resolve(strict=False)
            canonical_path = Path(str(doc.get("canonicalPath", ""))).resolve(strict=False)
            if not _paths_equal(expected, canonical_path):
                raise NasDocsError("The canonical path does not match the fixed target list.")
            rendered = Path(os.path.abspath(str(doc.get("renderedPath", "")))).resolve(strict=False)
            if not _is_under_stage(rendered, stage_prefix):
                raise NasDocsError("The rendered path escaped staging.")
            replacement = rendered.read_bytes()
            if _sha256_upper(replacement) != str(doc.get("afterSha256", "")).upper():
                raise NasDocsError("The rendered candidate changed after staging; render it again.")
            handle = opener(expected)
            try:
                original = handle.read_all()
            except Exception:
                handle.close()
                raise
            opened.append((doc, handle, original, replacement))
            if _sha256_upper(original) != str(doc.get("beforeSha256", "")).upper():
                raise NasDocsError(
                    "A canonical document changed concurrently; nothing was written. Render again from the current files."
                )

        if backup_dir.exists():
            raise NasDocsError("Backup directory collision.")
        backup_dir.mkdir(parents=True)
        for doc, _handle, original, _replacement in opened:
            backup_name = str(doc["relativePath"]).replace("/", "__")
            (backup_dir / backup_name).write_bytes(original)
        for doc, handle, _original, replacement in opened:
            handle.replace_all(replacement)
            receipt.append(
                {
                    "relativePath": doc["relativePath"],
                    "beforeSha256": doc["beforeSha256"],
                    "afterSha256": doc["afterSha256"],
                    "writtenUtc": datetime.now(UTC).isoformat().replace("+00:00", "Z"),
                }
            )
    finally:
        for _doc, handle, _original, _replacement in opened:
            handle.close()
        if receipt:
            backup_dir.mkdir(parents=True, exist_ok=True)
            (backup_dir / "apply-receipt.json").write_text(
                json.dumps(receipt, indent=2) + "\n",
                encoding="utf-8",
                newline="\n",
            )

    return {
        "phase": manifest.get("phase"),
        "appliedDocuments": len(receipt),
        "preimageBackup": str(backup_dir),
    }


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Publish or preview staged canonical NAS documents.")
    parser.add_argument("--manifest-path", required=True, help="Full path of the staged manifest.json.")
    parser.add_argument("--stage-root", default=None, help="Staging folder containing the manifest.")
    parser.add_argument("--apply", action="store_true", help="Actually write the canonical files.")
    parser.add_argument("--dry-run", "--what-if", dest="dry_run", action="store_true", help="Preview only (no writes).")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    if args.apply and args.dry_run:
        print("--apply and --dry-run cannot be used together.", file=sys.stderr)
        return 2
    try:
        plan = plan_apply_nas_docs(args.manifest_path, stage_root=args.stage_root, apply_changes=bool(args.apply))
        if not args.apply or args.dry_run:
            print(json.dumps(plan.preview, indent=2))
            return 0
        result = apply_nas_docs(plan)
        print(json.dumps(result, indent=2))
        return 0
    except NasDocsError as exc:
        print(str(exc), file=sys.stderr)
        return 1
    except OSError as exc:
        print(str(exc), file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
