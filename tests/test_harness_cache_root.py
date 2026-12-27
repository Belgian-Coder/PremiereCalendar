"""Side-by-side migration of tests/HarnessCacheRoot.Tests.ps1.

Tests eng/harness_common.py cache-root routing, owner-marker validation,
origin/config/symlink refusals, GIT_* environment isolation, and early
bad-hint rejection in eng/release/invoke_candidate.py using disposable
local Git repositories only (no WSL, Docker, network, SDK, or credentials).
"""

from __future__ import annotations

import hashlib
import json
import os
import shutil
import signal
import stat
import subprocess
import sys
import tempfile
import unittest
import uuid
from collections.abc import Callable
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parent.parent
ENG_DIR = REPO_ROOT / "eng"
if str(ENG_DIR) not in sys.path:
    sys.path.insert(0, str(ENG_DIR))

import harness_common as hc  # noqa: E402

ORIGIN_URL = "https://github.com/Belgian-Coder/PremiereCalendar.git"
CREATE_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
CREATE_NEW_PROCESS_GROUP = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0) if os.name == "nt" else 0


def _remove_readonly(func: Callable[[str], object], path: str, _exc: BaseException) -> None:
    os.chmod(path, stat.S_IWRITE)
    func(path)


def _sha256_file(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def _kill_process_tree(proc: subprocess.Popen[bytes]) -> None:
    if os.name == "nt":
        subprocess.run(
            ["taskkill", "/PID", str(proc.pid), "/T", "/F"],
            stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            timeout=10,
            check=False,
            shell=False,
            creationflags=CREATE_NO_WINDOW,
        )
    else:
        try:
            os.killpg(proc.pid, signal.SIGKILL)
        except OSError:
            pass
    try:
        proc.wait(timeout=5)
    except subprocess.TimeoutExpired:
        pass


def _run_hidden(
    argv: list[str],
    *,
    env: dict[str, str] | None = None,
    cwd: Path | None = None,
    timeout: float = 60.0,
) -> tuple[int, str, str]:
    kwargs: dict[str, object] = {
        "stdin": subprocess.DEVNULL,
        "stdout": subprocess.PIPE,
        "stderr": subprocess.PIPE,
        "env": env,
        "cwd": str(cwd) if cwd is not None else None,
        "shell": False,
    }
    if os.name == "nt":
        kwargs["creationflags"] = CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP
    else:
        kwargs["start_new_session"] = True
    proc = subprocess.Popen(argv, **kwargs)
    try:
        out_b, err_b = proc.communicate(timeout=timeout)
        return int(proc.returncode), out_b.decode("utf-8", errors="replace"), err_b.decode("utf-8", errors="replace")
    except subprocess.TimeoutExpired:
        _kill_process_tree(proc)
        raise


def _has_reparse_or_symlink(path: Path) -> bool:
    if path.is_symlink():
        return True
    try:
        attrs = getattr(os.lstat(path), "st_file_attributes", 0)
    except OSError:
        return False
    return bool(attrs & hc.FILE_ATTRIBUTE_REPARSE_POINT)


class _CacheRootFixtureCase(unittest.TestCase):
    """Base fixture creating real disposable primary, linked worktree, and transport clone repos."""

    def setUp(self) -> None:
        self.temp_base = Path(tempfile.gettempdir()).resolve()
        self.saved_had_hint = "BUILD_RELEASE_PROJECT_ROOT" in os.environ
        self.saved_hint = os.environ.get("BUILD_RELEASE_PROJECT_ROOT")
        self.saved_git_env = {k: v for k, v in os.environ.items() if k.upper().startswith("GIT_")}
        self.addCleanup(self._restore_environment)

        for key in list(self.saved_git_env):
            os.environ.pop(key, None)
        os.environ.pop("BUILD_RELEASE_PROJECT_ROOT", None)

        self.sandbox = Path(tempfile.mkdtemp(prefix="pc-cache-root-")).resolve()
        self.addCleanup(self._cleanup_sandbox)

        self.templates = self.sandbox / "empty-templates"
        self.hooks = self.sandbox / "empty-hooks"
        self.templates.mkdir(parents=True)
        self.hooks.mkdir(parents=True)

        self.primary = self.sandbox / "primary"
        self.primary.mkdir()
        self._git(self.primary, ["init", "--quiet", f"--template={self.templates}"])
        (self.primary / "eng").mkdir()
        shutil.copy2(REPO_ROOT / "eng" / "release-targets.json", self.primary / "eng" / "release-targets.json")
        (self.primary / "README.txt").write_text("committed fixture\n", encoding="utf-8", newline="\n")
        self._git(self.primary, ["add", "README.txt", "eng/release-targets.json"])
        self._git(
            self.primary,
            [
                "-c",
                "user.name=Harness Fixture",
                "-c",
                "user.email=harness@example.invalid",
                "commit",
                "--quiet",
                "-m",
                "fixture",
            ],
        )
        self._git(self.primary, ["remote", "add", "origin", ORIGIN_URL])

        self.manifest = json.loads((self.primary / "eng" / "release-targets.json").read_text(encoding="utf-8"))
        self.target = sorted(self.manifest["targets"].keys())[0]
        self.clone = self.primary / self.manifest["worktreeDirectory"] / f"release-{self.target}"
        self.clone.parent.mkdir(parents=True, exist_ok=True)
        self._git(
            self.primary,
            ["clone", "--quiet", "--no-hardlinks", f"--template={self.templates}", str(self.primary), str(self.clone)],
        )
        self._git(self.clone, ["remote", "set-url", "origin", ORIGIN_URL])

        self.linked = self.sandbox / "linked"
        self._git(self.primary, ["worktree", "add", "--quiet", "--detach", str(self.linked), "HEAD"])

        (self.primary / "README.txt").write_text("preserve dirty primary WIP\n", encoding="utf-8", newline="\n")
        self.index_hash = _sha256_file(self.primary / ".git" / "index")
        self.wip_hash = _sha256_file(self.primary / "README.txt")

        self.normal = hc.get_harness_context(self.primary)
        self.primary_storage = hc.get_harness_storage(self.normal)
        self.marker_path = self.clone / ".request-release-owner.json"
        self.marker: dict[str, object] = {
            "owner": "request-release",
            "version": 1,
            "project": self.manifest["project"],
            "target": self.target,
            "root": str(self.primary),
        }
        self._write_marker()
        self.bare: Path | None = None
        self.wrong_clone: Path | None = None

    def _restore_environment(self) -> None:
        for key in list(os.environ):
            if key.upper().startswith("GIT_"):
                os.environ.pop(key, None)
        for key, value in self.saved_git_env.items():
            os.environ[key] = value
        if self.saved_had_hint and self.saved_hint is not None:
            os.environ["BUILD_RELEASE_PROJECT_ROOT"] = self.saved_hint
        else:
            os.environ.pop("BUILD_RELEASE_PROJECT_ROOT", None)

    def _cleanup_sandbox(self) -> None:
        if not self.sandbox.exists():
            return
        full = self.sandbox.resolve()
        if not full.is_relative_to(self.temp_base):
            raise AssertionError(f"Refusing to delete path outside temp dir: {full}")
        if _has_reparse_or_symlink(full):
            raise AssertionError(f"Preserving unexpected linked sandbox root: {full}")
        for root_dir, dirnames, filenames in os.walk(full, followlinks=False):
            for entry in [*dirnames, *filenames]:
                candidate = Path(root_dir) / entry
                if _has_reparse_or_symlink(candidate):
                    raise AssertionError(f"Preserving fixture containing unexpected link: {candidate}")
        shutil.rmtree(full, onexc=_remove_readonly)

    def _git(self, repo: Path, arguments: list[str]) -> str:
        argv = [
            "git",
            "--no-optional-locks",
            "-c",
            f"core.hooksPath={self.hooks}",
            "-c",
            "filter.lfs.required=false",
            "-c",
            "filter.lfs.process=",
            "-c",
            "filter.lfs.smudge=",
            "-c",
            "filter.lfs.clean=",
            "-c",
            "protocol.file.allow=always",
            "-C",
            str(repo),
            *arguments,
        ]
        code, out, err = _run_hidden(argv)
        if code != 0:
            raise AssertionError(f"Disposable Git fixture operation failed ({code}): {err or out}")
        return out

    def _write_marker(self, path: Path | None = None, payload: dict[str, object] | None = None) -> None:
        target = self.marker_path if path is None else path
        data = self.marker if payload is None else payload
        target.write_text(json.dumps(data, separators=(",", ":")), encoding="utf-8", newline="\n")

    def _new_foreign_fixtures(self) -> None:
        self.bare = self.sandbox / "bare.git"
        self.bare.mkdir()
        self._git(self.bare, ["init", "--quiet", "--bare", f"--template={self.templates}"])
        self.wrong_clone = self.primary / ".wt" / "wrong-path"
        self._git(
            self.primary,
            [
                "clone",
                "--quiet",
                "--no-hardlinks",
                f"--template={self.templates}",
                str(self.primary),
                str(self.wrong_clone),
            ],
        )
        self._git(self.wrong_clone, ["remote", "set-url", "origin", ORIGIN_URL])

    def _assert_rejected(self, action: Callable[[], object], message: str) -> None:
        with self.assertRaises(hc.HarnessError, msg=message):
            action()

    def _assert_primary_untouched_and_remove_linked(self) -> None:
        self.assertEqual(_sha256_file(self.primary / ".git" / "index"), self.index_hash, "Primary index modified.")
        self.assertEqual(_sha256_file(self.primary / "README.txt"), self.wip_hash, "Primary WIP modified.")
        self.assertFalse((self.primary / ".git" / "hooks").exists(), "Primary fixture installed hooks.")
        self.assertFalse((self.clone / ".git" / "hooks").exists(), "Clone fixture installed hooks.")
        self._git(self.primary, ["worktree", "remove", str(self.linked)])


class HarnessCacheRootTests(_CacheRootFixtureCase):
    """Maps 1:1 to Marker, Origin, and Environment sections of HarnessCacheRoot.Tests.ps1."""

    def test_marker_section(self) -> None:
        # HarnessCacheRoot.Tests.ps1: Section 'Marker'
        linked_ctx = hc.get_harness_context(self.linked)
        independent = hc.get_harness_context(self.clone)
        self.assertEqual(self.normal.primary_root, self.primary)
        self.assertEqual(linked_ctx.primary_root, self.primary)
        self.assertEqual(independent.primary_root, self.clone)
        self.assertEqual(self.normal.project_namespace, linked_ctx.project_namespace)
        self.assertNotEqual(self.normal.worktree_namespace, linked_ctx.worktree_namespace)

        os.environ["BUILD_RELEASE_PROJECT_ROOT"] = str(self.primary)
        hinted = hc.get_harness_context(self.clone)
        hinted_storage = hc.get_harness_storage(hinted)
        self.assertEqual(hinted.primary_root, self.primary)
        self.assertEqual(hinted.project_namespace, self.normal.project_namespace)
        self.assertEqual(hinted_storage.nuget_volume, self.primary_storage.nuget_volume)
        self.assertEqual(hinted.worktree_namespace, independent.worktree_namespace)
        self.assertNotEqual(hinted_storage.build_volume, self.primary_storage.build_volume)
        self.assertEqual(hc.get_harness_context(self.linked).primary_root, self.primary)

        for key, bad_value in (
            ("owner", "foreign"),
            ("version", "1"),
            ("project", "foreign"),
            ("target", "not-a-target"),
            ("root", str(self.sandbox)),
        ):
            old_value = self.marker[key]
            self.marker[key] = bad_value
            self._write_marker()
            self._assert_rejected(
                lambda: hc.get_harness_context(self.clone),
                f"Invalid marker field {key}={bad_value!r} was accepted.",
            )
            self.marker[key] = old_value
            self._write_marker()

        self.marker["extra"] = "unexpected"
        self._write_marker()
        self._assert_rejected(lambda: hc.get_harness_context(self.clone), "Unknown marker field was accepted.")
        self.marker.pop("extra")
        self._write_marker()

        for key in ("owner", "project", "root", "target", "version"):
            old_value = self.marker[key]
            self.marker[key] = [old_value]
            self._write_marker()
            self._assert_rejected(
                lambda: hc.get_harness_context(self.clone),
                f"Array-valued protocol identity for {key} was accepted.",
            )
            self.marker[key] = []
            self._write_marker()
            self._assert_rejected(
                lambda: hc.get_harness_context(self.clone),
                f"Empty-array protocol identity for {key} was accepted.",
            )
            self.marker[key] = old_value
            self._write_marker()

        self.marker_path.unlink()
        self._assert_rejected(lambda: hc.get_harness_context(self.clone), "Missing protocol owner marker was accepted.")
        self._write_marker()

        os.environ["BUILD_RELEASE_PROJECT_ROOT"] = str(self.sandbox)
        self._assert_rejected(lambda: hc.get_harness_context(self.clone), "Containing non-checkout root was accepted.")

        os.environ["BUILD_RELEASE_PROJECT_ROOT"] = f"{self.primary}{os.sep}..{os.sep}primary"
        self._assert_rejected(lambda: hc.get_harness_context(self.clone), "Noncanonical root traversal was accepted.")

        os.environ["BUILD_RELEASE_PROJECT_ROOT"] = "relative-primary"
        self._assert_rejected(lambda: hc.get_harness_context(self.clone), "Relative root hint was accepted.")

        os.environ["BUILD_RELEASE_PROJECT_ROOT"] = str(self.linked)
        self._assert_rejected(lambda: hc.get_harness_context(self.clone), "Linked checkout accepted as primary.")

        os.environ["BUILD_RELEASE_PROJECT_ROOT"] = ""
        self._assert_rejected(lambda: hc.get_harness_context(self.clone), "Empty root hint was silently ignored.")

        os.environ["BUILD_RELEASE_PROJECT_ROOT"] = str(self.primary)
        self.assertEqual(hc.get_harness_context(self.clone).project_namespace, self.normal.project_namespace)
        self._assert_primary_untouched_and_remove_linked()

    def test_origin_section(self) -> None:
        # HarnessCacheRoot.Tests.ps1: Section 'Origin'
        os.environ["BUILD_RELEASE_PROJECT_ROOT"] = str(self.primary)

        self._git(self.clone, ["remote", "set-url", "origin", "https://github.com/example/foreign.git"])
        self._assert_rejected(lambda: hc.get_harness_context(self.clone), "Foreign origin was accepted.")

        self._git(
            self.clone,
            ["remote", "set-url", "origin", "https://fixture-user@github.com/Belgian-Coder/PremiereCalendar.git"],
        )
        self._assert_rejected(lambda: hc.get_harness_context(self.clone), "Credential-bearing origin was accepted.")

        self._git(self.clone, ["remote", "set-url", "origin", ORIGIN_URL])
        self._git(self.clone, ["config", "--local", "--add", "remote.origin.url", ORIGIN_URL])
        self._assert_rejected(
            lambda: hc.get_harness_context(self.clone),
            "Multiple identical local origin values were accepted.",
        )

        self._git(self.clone, ["config", "--local", "--unset-all", "remote.origin.url"])
        self._git(self.clone, ["config", "--local", "--add", "remote.origin.url", ORIGIN_URL])
        self._git(self.clone, ["config", "--local", "remote.origin.url", f"{ORIGIN_URL}\n{ORIGIN_URL}"])
        self._assert_rejected(lambda: hc.get_harness_context(self.clone), "Multiline local origin value was accepted.")
        self._git(self.clone, ["config", "--local", "remote.origin.url", ORIGIN_URL])

        self._git(
            self.primary,
            ["config", "--local", "--add", "remote.origin.url", "https://github.com/example/foreign.git"],
        )
        self._assert_rejected(lambda: hc.get_harness_context(self.clone), "Ambiguous primary origin values accepted.")
        self._git(self.primary, ["config", "--local", "--unset-all", "remote.origin.url"])
        self._git(self.primary, ["config", "--local", "--add", "remote.origin.url", ORIGIN_URL])

        self._git(self.clone, ["config", "--local", "core.worktree", str(self.linked)])
        self._assert_rejected(lambda: hc.get_harness_context(self.clone), "Redirected execution checkout accepted.")
        self._git(self.clone, ["config", "--local", "--unset-all", "core.worktree"])

        self._git(self.primary, ["config", "--local", "core.worktree", str(self.linked)])
        self._assert_rejected(lambda: hc.get_harness_context(self.clone), "Redirected canonical primary accepted.")
        self._git(self.primary, ["config", "--local", "--unset-all", "core.worktree"])

        self._new_foreign_fixtures()
        assert self.bare is not None and self.wrong_clone is not None
        os.environ["BUILD_RELEASE_PROJECT_ROOT"] = str(self.bare)
        self._assert_rejected(lambda: hc.get_harness_context(self.clone), "Bare repo accepted as canonical primary.")

        os.environ["BUILD_RELEASE_PROJECT_ROOT"] = str(self.primary)
        self._write_marker(path=self.wrong_clone / ".request-release-owner.json")
        self._assert_rejected(
            lambda: hc.get_harness_context(self.wrong_clone),
            "Clone outside exact release-target path was accepted.",
        )

        # Linked primary root: use real symlink when allowed; otherwise mock symlink/reparse detection.
        link = self.sandbox / "linked-primary"
        real_primary_link = False
        try:
            os.symlink(self.primary, link, target_is_directory=True)
            real_primary_link = True
        except OSError:
            real_primary_link = False

        if real_primary_link:
            try:
                os.environ["BUILD_RELEASE_PROJECT_ROOT"] = str(link)
                self._assert_rejected(lambda: hc.get_harness_context(self.clone), "Linked primary root was accepted.")
            finally:
                link.unlink()
        else:
            os.environ["BUILD_RELEASE_PROJECT_ROOT"] = str(self.primary)
            real_is_symlink = Path.is_symlink

            def fake_primary_symlink(path_obj: Path) -> bool:
                return path_obj == self.primary or real_is_symlink(path_obj)

            with mock.patch.object(Path, "is_symlink", fake_primary_symlink):
                self._assert_rejected(
                    lambda: hc.get_harness_context(self.clone),
                    "Mocked symlinked primary root was accepted.",
                )

            real_lstat = os.lstat

            def fake_primary_reparse(path_arg: os.PathLike[str] | str) -> object:
                if Path(path_arg) == self.primary:
                    return SimpleNamespace(st_file_attributes=hc.FILE_ATTRIBUTE_REPARSE_POINT)
                return real_lstat(path_arg)

            with mock.patch("harness_common.os.lstat", side_effect=fake_primary_reparse):
                self._assert_rejected(
                    lambda: hc.get_harness_context(self.clone),
                    "Mocked reparse-point primary root was accepted.",
                )

        # Linked owner marker: use real symlink when allowed; otherwise mock symlink/reparse detection.
        marker_copy = self.sandbox / "marker.json"
        shutil.copy2(self.marker_path, marker_copy)
        real_marker_link = False
        self.marker_path.unlink()
        try:
            os.symlink(marker_copy, self.marker_path)
            real_marker_link = True
        except OSError:
            real_marker_link = False
            self._write_marker()

        if real_marker_link:
            try:
                os.environ["BUILD_RELEASE_PROJECT_ROOT"] = str(self.primary)
                self._assert_rejected(lambda: hc.get_harness_context(self.clone), "Linked owner marker was accepted.")
            finally:
                self.marker_path.unlink()
                self._write_marker()
        else:
            os.environ["BUILD_RELEASE_PROJECT_ROOT"] = str(self.primary)
            real_is_symlink = Path.is_symlink

            def fake_marker_symlink(path_obj: Path) -> bool:
                return path_obj == self.marker_path or real_is_symlink(path_obj)

            with mock.patch.object(Path, "is_symlink", fake_marker_symlink):
                self._assert_rejected(
                    lambda: hc.get_harness_context(self.clone),
                    "Mocked symlinked owner marker was accepted.",
                )

            real_lstat = os.lstat

            def fake_marker_reparse(path_arg: os.PathLike[str] | str) -> object:
                if Path(path_arg) == self.marker_path:
                    return SimpleNamespace(st_file_attributes=hc.FILE_ATTRIBUTE_REPARSE_POINT)
                return real_lstat(path_arg)

            with mock.patch("harness_common.os.lstat", side_effect=fake_marker_reparse):
                self._assert_rejected(
                    lambda: hc.get_harness_context(self.clone),
                    "Mocked reparse-point owner marker was accepted.",
                )

        os.environ["BUILD_RELEASE_PROJECT_ROOT"] = str(self.primary)
        self.assertEqual(hc.get_harness_context(self.clone).project_namespace, self.normal.project_namespace)
        self._assert_primary_untouched_and_remove_linked()

    def test_environment_section_and_candidate_adapter(self) -> None:
        # HarnessCacheRoot.Tests.ps1: Section 'Environment'
        self._new_foreign_fixtures()
        assert self.bare is not None and self.wrong_clone is not None

        poison = {
            "GIT_DIR": str(self.wrong_clone / ".git"),
            "GIT_WORK_TREE": str(self.wrong_clone),
            "GIT_CONFIG_COUNT": "2",
            "GIT_CONFIG_KEY_0": "remote.origin.url",
            "GIT_CONFIG_VALUE_0": "https://example.invalid/injected.git",
            "GIT_CONFIG_KEY_1": "core.worktree",
            "GIT_CONFIG_VALUE_1": str(self.wrong_clone),
            "GIT_CONFIG_PARAMETERS": "'remote.origin.url=https://example.invalid/parameters.git'",
            "GIT_OBJECT_DIRECTORY": str(self.wrong_clone / ".git" / "objects"),
            "GIT_ALTERNATE_OBJECT_DIRECTORIES": str(self.bare / "objects"),
            "GIT_OPTIONAL_LOCKS": "1",
            "GIT_TERMINAL_PROMPT": "1",
        }
        try:
            for key, value in poison.items():
                os.environ[key] = value
            os.environ.pop("BUILD_RELEASE_PROJECT_ROOT", None)

            self.assertEqual(hc.get_harness_context(self.primary).primary_root, self.primary)
            self.assertEqual(hc.get_harness_context(self.linked).primary_root, self.primary)
            os.environ["BUILD_RELEASE_PROJECT_ROOT"] = str(self.primary)
            self.assertEqual(
                hc.get_harness_storage(hc.get_harness_context(self.clone)).nuget_volume,
                self.primary_storage.nuget_volume,
            )
            self.assertEqual(
                hc.get_git_scalar(self.primary, ["config", "--local", "--get", "remote.origin.url"]),
                ORIGIN_URL,
            )
            for key, value in poison.items():
                self.assertEqual(os.environ.get(key), value, f"Caller Git env mutated for {key}.")
            self.assertFalse((self.primary / "artifacts").exists())
            self.assertFalse((self.wrong_clone / "artifacts").exists())
        finally:
            for key in poison:
                os.environ.pop(key, None)

        # Actual candidate adapter entry point rejects bad hint before creating output/lock state.
        adapter = REPO_ROOT / "eng" / "release" / "invoke_candidate.py"
        code, rev_out, rev_err = _run_hidden(["git", "--no-optional-locks", "-C", str(REPO_ROOT), "rev-parse", "HEAD"])
        self.assertEqual(code, 0, rev_err)
        revision = rev_out.strip()

        bad_output = self.sandbox / "adapter-must-not-exist"
        bad_env = dict(os.environ)
        bad_env["BUILD_RELEASE_PROJECT_ROOT"] = "relative-primary"
        exit_code, _out, err = _run_hidden(
            [
                sys.executable,
                "-B",
                str(adapter),
                "--target",
                "linux-amd64",
                "--mode",
                "validate",
                "--revision",
                revision,
                "--output",
                str(bad_output),
                "--version",
                "0.0.2",
                "--expected-old-version",
                "0.0.1",
                "--expected-old-digest",
                "sha256:" + ("b" * 64),
                "--expected-stack-revision",
                "1",
            ],
            env=bad_env,
        )
        self.assertNotEqual(exit_code, 0)
        self.assertIn("absolute native local path", err)
        self.assertFalse(bad_output.exists(), "Candidate adapter created output before rejecting bad hint.")

        plan_output = REPO_ROOT / "artifacts" / "harness-tests" / f"plan-only-{uuid.uuid4().hex}"
        clean_env = {k: v for k, v in os.environ.items() if k != "BUILD_RELEASE_PROJECT_ROOT"}
        plan_code, plan_out, plan_err = _run_hidden(
            [
                sys.executable,
                "-B",
                str(adapter),
                "--target",
                "linux-amd64",
                "--mode",
                "plan",
                "--revision",
                revision,
                "--output",
                str(plan_output),
            ],
            env=clean_env,
        )
        self.assertEqual(plan_code, 0, plan_err)
        plan_payload = json.loads(plan_out)
        self.assertEqual(plan_payload["Target"], "linux-amd64")
        self.assertFalse(plan_output.exists(), "Candidate adapter plan created output state.")

        self._assert_primary_untouched_and_remove_linked()


if __name__ == "__main__":
    unittest.main()
