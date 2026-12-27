"""Unit tests for release Docker command arguments and subnet retry logic.

Python migration of tests/ReleaseDockerArguments.Tests.ps1 covering:
- Exact --tmpfs mount specs across all 4 Docker run commands in initialize_restore_check.py,
  invoke_smoke.py (probe + postgres), and test_backup_compatibility.py
- Native argv boundary round-trip via child Python (-I -B) asserting explicit Docker socket
  and zero flattened array tokens
- Compatibility hardening flags (--read-only, --user 1654:999, --cap-drop ALL,
  --security-opt no-new-privileges:true)
- Subnet candidate generation, uniqueness, and role non-collision
- Subnet overlap detection
- Static guarantee that initialize_restore_check.py and invoke_smoke.py call new_release_network
  and release_common.py preserves explicit --subnet / --label
- new_release_network overlap retry -> success, non-overlap immediate failure, exhaustion after 6 attempts
"""

from __future__ import annotations

import json
import os
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from typing import Any
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parents[1]
RELEASE_DIR = REPO_ROOT / "eng" / "release"
ENG_DIR = REPO_ROOT / "eng"
for _path in (str(RELEASE_DIR), str(ENG_DIR)):
    if _path not in sys.path:
        sys.path.insert(0, _path)

import initialize_restore_check as irc  # noqa: E402
import invoke_smoke as smoke_mod  # noqa: E402
import release_common as rc  # noqa: E402
import test_backup_compatibility as tbc  # noqa: E402
import wsl_transport  # noqa: E402

CREATE_NO_WINDOW: int = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
CREATE_NEW_PROCESS_GROUP: int = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0) if os.name == "nt" else 0
IMAGE_ID = "sha256:" + ("a" * 64)
REV = "1" * 40


def _remove_readonly(func: Any, path: str, _exc: BaseException) -> None:
    os.chmod(path, stat.S_IWRITE)
    func(path)


def _write_json(path: Path, value: Any) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value, indent=2) + "\n", encoding="utf-8", newline="\n")


def _extract_tmpfs(argv: list[str]) -> list[str]:
    return [argv[i + 1] for i, token in enumerate(argv) if token == "--tmpfs"]


def _native_argv_roundtrip(words: tuple[str, ...]) -> list[str]:
    """Validate explicit socket and pass Docker argv through a real child Python boundary."""
    idx = words.index("docker")
    if words[idx + 1] != "--host" or words[idx + 2] != "unix:///var/run/docker.sock":
        raise AssertionError(f"Local Docker argv lost its explicit socket: {words}")
    forwarded = list(words[idx + 3 :])
    kwargs: dict[str, Any] = {
        "capture_output": True,
        "text": True,
        "encoding": "utf-8",
        "timeout": 30,
        "shell": False,
    }
    if CREATE_NO_WINDOW:
        kwargs["creationflags"] = CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP
    proc = subprocess.run(
        [sys.executable, "-I", "-B", "-c", "import json,sys; print(json.dumps(sys.argv[1:]))", *forwarded],
        **kwargs,
    )
    if proc.returncode != 0:
        raise AssertionError(f"Native argv probe failed (exit {proc.returncode}): {proc.stderr}")
    argv = json.loads(proc.stdout)
    if "System.Object[]" in argv:
        raise AssertionError(f"Flattened array leaked through argv boundary: {argv}")
    return argv


class ReleaseDockerArgumentsTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp_base = Path(tempfile.gettempdir()).resolve()
        self.sandbox = Path(tempfile.mkdtemp(prefix="pc-docker-args-")).resolve()
        self.assertTrue(self.sandbox.is_relative_to(self._temp_base))

    def tearDown(self) -> None:
        resolved = self.sandbox.resolve()
        self.assertTrue(resolved.is_relative_to(self._temp_base))
        if resolved.exists():
            shutil.rmtree(resolved, onexc=_remove_readonly)

    def _make_bundle(self, name: str = "fixture-bundle") -> Path:
        bundle = self.sandbox / name
        private = Path(f"{bundle}.private")
        bundle.mkdir(parents=True)
        private.mkdir(parents=True)
        _write_json(
            bundle / "release-config.json",
            {
                "schema": 1,
                "version": "1.0.0",
                "bundleName": name,
                "resourcePrefix": "fixtureprefix",
                "imageTag": "fixture:local",
                "subnetPrefix": "10.139",
                "subnetOctet": 20,
                "oldSchemaVersion": 4,
                "databaseSchemaVersion": 5,
                "sdkImage": "fixture-sdk",
                "postgresImage": "fixture-postgres",
                "endpointId": 2,
                "portainerApiScript": "UNUSED",
            },
        )
        _write_json(
            bundle / "build-metadata.json",
            {
                "version": "1.0.0",
                "sourceRevision": REV,
                "localImageIdentity": IMAGE_ID,
                "os": "linux",
                "architecture": "amd64",
            },
        )
        _write_json(
            bundle / "backup-restore.json",
            {
                "restoreExitCode": 0,
                "inputPipeFailed": False,
                "timedOut": False,
                "destinationContainer": "fixtureprefix_restore_db",
                "destinationNetwork": "fixtureprefix_restore_net",
                "destinationInternalNetwork": True,
                "destinationPersistentMounts": 0,
                "destinationPublishedPorts": 0,
            },
        )
        return bundle

    def _capture_session(self, handler: Any) -> tuple[rc.ReleaseSession, list[list[str]]]:
        recorded: list[list[str]] = []

        def running_checker(_distro: str, **_kwargs: Any) -> None:
            return None

        def wsl_client(
            start_info: wsl_transport.WslStartInfo,
            input_text: str = "",
            timeout_seconds: float = 60.0,  # noqa: ARG001
            capture_output: bool = False,  # noqa: ARG001
            stdout_writer: Any = None,
            stderr_writer: Any = None,
        ) -> wsl_transport.WslClientResult:
            argv = _native_argv_roundtrip(start_info.arguments)
            recorded.append(argv)
            code, out_text, err_text = handler(argv, input_text)
            if stdout_writer is not None and out_text:
                stdout_writer.write(out_text)
            if stderr_writer is not None and err_text:
                stderr_writer.write(err_text)
            return wsl_transport.WslClientResult(
                exit_code=code,
                output=out_text,
                stderr=err_text,
                timed_out=False,
                input_failed=False,
                output_drained=True,
                client_pid=2001,
                client_exited=True,
            )

        session = rc.ReleaseSession(
            repo_root=REPO_ROOT,
            wsl_client_runner=wsl_client,
            wsl_running_checker=running_checker,
            python_runner=lambda _args: rc.SubprocessResult(returncode=0, stdout="", stderr=""),
            sleep_fn=lambda _s: None,
        )
        return session, recorded

    def test_tmpfs_specs_and_compatibility_hardening_across_all_four_commands(self) -> None:
        """Exact --tmpfs and hardening checks from ReleaseDockerArguments.Tests.ps1."""
        bundle = self._make_bundle()
        expected: dict[str, list[list[str]]] = {
            "initialize_restore_check.py": [
                ["/var/lib/postgresql:rw,size=4096m", "/tmp:rw,size=64m", "/run/postgresql:rw,size=16m"]
            ],
            "invoke_smoke.py": [
                ["/tmp:rw,size=512m"],
                ["/var/lib/postgresql:rw,size=512m", "/tmp:rw,size=64m", "/run/postgresql:rw,size=16m"],
            ],
            "test_backup_compatibility.py": [
                ["/tmp:rw,noexec,nosuid,size=64m", "/app/App_Data:rw,uid=1654,gid=999,mode=0770,size=128m"]
            ],
        }

        # 1. initialize_restore_check.py
        def init_handler(argv: list[str], _inp: str) -> tuple[int, str, str]:
            if argv[0] in ("container", "network") and argv[1] == "inspect":
                return 1, "", ""
            return 0, "", ""

        init_sess, init_calls = self._capture_session(init_handler)
        irc.apply_initialize_restore_check(irc.plan_initialize_restore_check(bundle, repo_root=REPO_ROOT), session=init_sess)
        init_tmpfs = [_extract_tmpfs(c) for c in init_calls if c and c[0] == "run" and "--tmpfs" in c]
        self.assertEqual(init_tmpfs, expected["initialize_restore_check.py"])

        # 2. invoke_smoke.py (probe build + postgres db)
        smoke_bundle = self._make_bundle("smoke-bundle")

        def smoke_handler(argv: list[str], _inp: str) -> tuple[int, str, str]:
            if argv[:2] == ["container", "inspect"] or argv[:2] == ["network", "inspect"]:
                return 1, "", ""
            if argv[:2] == ["image", "inspect"]:
                doc = [
                    {
                        "Id": IMAGE_ID,
                        "Os": "linux",
                        "Architecture": "amd64",
                        "Config": {"Labels": {"org.opencontainers.image.revision": REV, "org.opencontainers.image.version": "1.0.0"}},
                    }
                ]
                return 0, json.dumps(doc) + "\n", ""
            if argv[0] == "run" and "fixtureprefix_smoke_probe" in argv:
                # Simulate the probe build creating TimezoneProbe.dll so invoke_smoke continues to postgres.
                out_dir = smoke_bundle / "smoke-timezone-probe" / "out"
                out_dir.mkdir(parents=True, exist_ok=True)
                (out_dir / "TimezoneProbe.dll").write_bytes(b"dll")
                return 0, "", ""
            if argv[0] == "run" and "fixtureprefix_smoke_db" in argv:
                # Stop cleanly right after capturing the postgres run command.
                return 0, "", ""
            if argv[0] == "run" and "fixtureprefix_smoke_app" in argv:
                raise RuntimeError("stop-after-db")
            return 0, "", ""

        smoke_sess, smoke_calls = self._capture_session(smoke_handler)
        with mock.patch.object(rc, "convert_to_wsl_path", side_effect=lambda p: str(p).replace("\\", "/")):
            with self.assertRaisesRegex(RuntimeError, "stop-after-db"):
                smoke_mod.apply_smoke(smoke_mod.plan_smoke(smoke_bundle, repo_root=REPO_ROOT), session=smoke_sess)
        smoke_runs = [c for c in smoke_calls if c and c[0] == "run" and "--tmpfs" in c]
        smoke_tmpfs = [_extract_tmpfs(c) for c in smoke_runs[:2]]
        self.assertEqual(smoke_tmpfs, expected["invoke_smoke.py"])
        self.assertEqual(
            _extract_tmpfs(smoke_runs[2]),
            expected["test_backup_compatibility.py"][0],
        )

        # 3. test_backup_compatibility.py (candidate app hardening + tmpfs)
        def compat_handler(argv: list[str], _inp: str) -> tuple[int, str, str]:
            if argv == ["info"]:
                return 0, "{}\n", ""
            if argv[:2] == ["container", "inspect"]:
                return (1 if "compat_app" in argv[2] else 0), "", ""
            if argv[:2] == ["network", "inspect"] and "{{.Internal}}" in argv:
                return 0, "true\n", ""
            if argv[0] == "inspect" and "restore_db" in argv[1]:
                return 0, json.dumps([{"Config": {"Labels": {"premierecalendar.validation": "restore-fixture-bundle"}}}]) + "\n", ""
            if argv[:2] == ["image", "inspect"]:
                doc = [
                    {
                        "Id": IMAGE_ID,
                        "Os": "linux",
                        "Architecture": "amd64",
                        "Config": {"Labels": {"org.opencontainers.image.revision": REV, "org.opencontainers.image.version": "1.0.0"}},
                    }
                ]
                return 0, json.dumps(doc) + "\n", ""
            if argv[0] == "exec" and "psql" in argv:
                return 0, "SCHEMA_VERSION|4\n", ""
            if argv[0] == "run":
                return 0, "c" * 64 + "\n", ""
            if argv[0] == "exec" and "/health/ready" in " ".join(argv):
                return 0, "ready\n", ""
            if argv[0] == "exec" and "/health/version" in " ".join(argv):
                return (
                    0,
                    json.dumps(
                        {
                            "version": "1.0.0",
                            "sourceRevision": REV,
                            "databaseSchemaVersion": 5,
                            "database": {"currentSchemaVersion": 5, "targetSchemaVersion": 5, "healthy": True},
                            "performanceDiagnostics": {"healthy": True},
                            "operationalLogging": {"failureCount": 0},
                        }
                    )
                    + "\n",
                    "",
                )
            if argv[0] == "inspect" and "compat_app" in argv[1]:
                return 0, f"{IMAGE_ID} 1654:999 true [no-new-privileges:true] [ALL]\n", ""
            return 0, "", ""

        compat_sess, compat_calls = self._capture_session(compat_handler)
        tbc.apply_backup_compatibility(
            tbc.plan_backup_compatibility(bundle, repo_root=REPO_ROOT),
            session=compat_sess,
        )
        compat_runs = [c for c in compat_calls if c and c[0] == "run" and "--tmpfs" in c]
        self.assertEqual([_extract_tmpfs(c) for c in compat_runs], expected["test_backup_compatibility.py"])
        for flag in ("--read-only", "--user", "1654:999", "--cap-drop", "ALL", "--security-opt", "no-new-privileges:true"):
            self.assertIn(flag, compat_runs[0], f"Compatibility hardening flag lost: {flag}")
        self.assertEqual(len(init_tmpfs) + len(smoke_tmpfs) + len(compat_runs), 4)

    def test_subnet_candidates_overlap_detection_and_source_wiring(self) -> None:
        """Subnet candidate generation, overlap detection, and new_release_network wiring."""
        ctx = rc.ReleaseContext(
            config={"subnetPrefix": "10.139", "subnetOctet": 20},
            version="1.0.0",
            bundle_name="fixture",
            image_tag="fixture:local",
            prefix="fixture",
            bundle=self.sandbox,
            bundle_wsl="/mnt/tmp/fixture",
            private=Path(f"{self.sandbox}.private"),
            installed=self.sandbox / "installed",
            repo=REPO_ROOT,
            source_archive=self.sandbox / "source.tar",
            image_archive=self.sandbox / "image.tar",
        )
        candidates = rc.get_release_subnet_candidates(ctx, 1)
        self.assertEqual(candidates[0], "10.139.21.0/24")
        self.assertEqual(len(candidates), 6)
        self.assertEqual(len(set(candidates)), 6)
        for candidate in candidates[1:]:
            match = re.fullmatch(r"10\.139\.(\d+)\.0/24", candidate)
            self.assertIsNotNone(match, f"Unexpected subnet candidate: {candidate}")
            assert match is not None
            octet = int(match.group(1))
            self.assertGreaterEqual(octet, 1)
            self.assertLessEqual(octet, 250)
            self.assertFalse(20 <= octet <= 29, f"Subnet candidate collides with bundle roles: {candidate}")

        self.assertTrue(
            rc.is_release_subnet_overlap("Error response from daemon: Pool overlaps with other one on this address space")
        )
        self.assertFalse(rc.is_release_subnet_overlap("network name already in use"))

        for script in ("invoke_smoke.py", "initialize_restore_check.py"):
            text = (RELEASE_DIR / script).read_text(encoding="utf-8")
            self.assertIn("new_release_network", text)
            self.assertNotIn('invoke_local_docker(sess, "network", "create"', text)
            self.assertNotIn("'network', 'create'", text)

        common_text = (RELEASE_DIR / "release_common.py").read_text(encoding="utf-8")
        self.assertIn('"--subnet", subnet, "--label", label', common_text)

    def test_new_release_network_retry_immediate_fail_and_exhaustion(self) -> None:
        """new_release_network retries overlap up to 6 attempts and fails immediately on non-overlap."""
        ctx = rc.ReleaseContext(
            config={"subnetPrefix": "10.139", "subnetOctet": 20},
            version="1.0.0",
            bundle_name="fixture",
            image_tag="fixture:local",
            prefix="fixture",
            bundle=self.sandbox,
            bundle_wsl="/mnt/tmp/fixture",
            private=Path(f"{self.sandbox}.private"),
            installed=self.sandbox / "installed",
            repo=REPO_ROOT,
            source_archive=self.sandbox / "source.tar",
            image_archive=self.sandbox / "image.tar",
        )
        candidates = rc.get_release_subnet_candidates(ctx, 1)
        overlap = (1, "", "Error response from daemon: Pool overlaps with other one on this address space")
        plan: list[tuple[int, str, str]] = []
        calls: list[str] = []

        def handler(argv: list[str], _inp: str) -> tuple[int, str, str]:
            calls.append(" ".join(argv))
            step = plan[min(len(calls), len(plan)) - 1]
            return step

        session, _ = self._capture_session(handler)

        # Overlap -> overlap -> success.
        plan[:] = [overlap, overlap, (0, "", "")]
        used = rc.new_release_network(session, ctx, offset=1, label="l=x", name="net", internal=True)
        self.assertEqual(len(calls), 3)
        self.assertEqual(used, candidates[2])
        for cmd in calls:
            self.assertRegex(cmd, r"--internal --subnet 10\.139\.\d+\.0/24 --label l=x net$")

        # Non-overlap error fails immediately without retry.
        calls.clear()
        plan[:] = [(1, "", "network with name net already exists")]
        with self.assertRaises(rc.ReleaseError):
            rc.new_release_network(session, ctx, offset=1, label="l=x", name="net")
        self.assertEqual(len(calls), 1)

        # Exhaustion throws after exactly 6 attempts.
        calls.clear()
        plan[:] = [overlap]
        with self.assertRaisesRegex(rc.ReleaseError, "No free explicit"):
            rc.new_release_network(session, ctx, offset=1, label="l=x", name="net")
        self.assertEqual(len(calls), 6)


if __name__ == "__main__":
    unittest.main()
