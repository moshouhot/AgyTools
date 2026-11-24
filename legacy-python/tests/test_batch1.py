"""Batch 1 verification: ctypes crypto/cred, SafeLogger, cancellable query, dynamic version verify, UX fixes."""

import ctypes
import json
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock, patch

PROTOTYPE = Path(__file__).resolve().parents[1] / "prototype"
sys.path.insert(0, str(PROTOTYPE))

import win_crypto
from core import DomainError, State, status_snapshot
from safe_log import SafeLogger, email_fingerprint, redact
from usage import (
    QueryInterval,
    is_version_verified,
    query_context,
    query_default,
    verify_version_compatibility,
)


class Batch1Tests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="AgyTools-b1-")
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)

    @unittest.skipUnless(sys.platform == "win32", "Windows DPAPI")
    def test_dpapi_roundtrip_and_entropy_isolation(self):
        secret = '{"token":{"refresh_token":"demo-secret-本机"}}'.encode("utf-8")
        cipher = win_crypto.dpapi_protect(secret)
        self.assertNotIn(b"demo-secret", cipher)
        self.assertEqual(win_crypto.dpapi_unprotect(cipher), secret)
        cipher_e = win_crypto.dpapi_protect(secret, entropy=b"agy-scope")
        self.assertEqual(win_crypto.dpapi_unprotect(cipher_e, entropy=b"agy-scope"), secret)
        with self.assertRaises(OSError):
            win_crypto.dpapi_unprotect(cipher_e, entropy=b"wrong-scope")

    @unittest.skipUnless(sys.platform == "win32", "Windows Credential ABI")
    def test_agyslot_has_no_pywin32_dependency(self):
        from login_backup import AgySlot
        with patch.dict(sys.modules, {"win32cred": None, "pywintypes": None}):
            slot = AgySlot()
            with patch("win_crypto.read_generic_credential", return_value=None) as reader:
                self.assertIsNone(slot.get())
                reader.assert_called_once_with("gemini:antigravity")

    def test_safe_logger_redacts_secrets_emails_and_urls(self):
        logger = SafeLogger(self.root / "logs")
        jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwMTIzNDU2Nzg5MCJ9.abcdefghijklm"
        msg = (
            f"user alice@example.test refresh_token={jwt} "
            "url=https://accounts.google.com/v3/signin/continue?code=secret123&state=xyz"
        )
        cleaned = redact(msg)
        self.assertNotIn("alice@example.test", cleaned)
        self.assertIn(email_fingerprint("alice@example.test"), cleaned)
        self.assertNotIn(jwt, cleaned)
        self.assertNotIn("secret123", cleaned)
        self.assertIn("https://accounts.google.com/v3/signin/continue?[redacted]", cleaned)
        logger.info(msg)
        content = logger.log_path.read_text(encoding="utf-8")
        self.assertIn("[INFO]", content)
        self.assertNotIn("alice@example.test", content)
        self.assertNotIn("secret123", content)

    def test_cancellable_query_terminates_child_process(self):
        cancel = threading.Event()
        terminated = []

        class FakeProc:
            def __init__(self):
                self.rc = None

            def poll(self):
                return self.rc

            def terminate(self):
                terminated.append("term")
                self.rc = -15

            def wait(self, timeout=None):
                return self.rc

            def kill(self):
                terminated.append("kill")
                self.rc = -9

        proc = FakeProc()

        def popen(*args, **kwargs):
            threading.Timer(0.05, cancel.set).start()
            return proc

        with patch("usage.probe", return_value={"path": "agy.exe", "version": "1.5.15"}), \
                patch("usage.subprocess.Popen", side_effect=popen):
            with self.assertRaises(DomainError) as caught:
                with query_context(cancel=cancel):
                    query_default()
        self.assertEqual(caught.exception.code, "usage_cancelled")
        self.assertEqual(terminated, ["term"])

    def test_dynamic_version_verification_caches_and_rejects_unisolated(self):
        exe = self.root / "agy.exe"
        exe.write_bytes(b"fake-exe-v1")
        vinfo = {"path": str(exe), "version": "1.5.99"}
        self.assertFalse(is_version_verified(vinfo, state_dir=self.root))

        def fake_run(args, **kwargs):
            if args[1:3] == ["acp", "--help"]:
                return SimpleNamespace(returncode=0, stdout="--login --gemini-dir", stderr="")
            log = Path(args[args.index("--log-file") + 1])
            log.write_text("Using file-based token storage because SSH session detected\n", encoding="utf-8")
            kwargs["stderr"].write(b"authentication required\n")
            return SimpleNamespace(returncode=1)

        with patch("usage.probe", return_value=vinfo), patch("usage.subprocess.run", side_effect=fake_run):
            res = verify_version_compatibility(str(exe), state_dir=self.root)
        self.assertTrue(res["verified"])
        self.assertTrue(is_version_verified(vinfo, state_dir=self.root))

        # Changing the executable bytes invalidates the cached fingerprint.
        exe.write_bytes(b"fake-exe-v1-modified")
        self.assertFalse(is_version_verified(vinfo, state_dir=self.root))

        # Reject if empty dir leaks keyring auth.
        def leaked_run(args, **kwargs):
            if args[1:3] == ["acp", "--help"]:
                return SimpleNamespace(returncode=0, stdout="--login --gemini-dir", stderr="")
            log = Path(args[args.index("--log-file") + 1])
            log.write_text(
                "Using file-based token storage because SSH session detected\n"
                "I1123 01:09:24.592206       1 server_oauth.go:226] OAuth: authenticated successfully as leak@example.test\n",
                encoding="utf-8",
            )
            return SimpleNamespace(returncode=0)

        with patch("usage.probe", return_value=vinfo), patch("usage.subprocess.run", side_effect=leaked_run):
            with self.assertRaises(DomainError) as err:
                verify_version_compatibility(str(exe), state_dir=self.root)
            self.assertEqual(err.exception.code, "usage_not_isolated")

    def test_cross_process_query_interval_honors_persisted_timestamp(self):
        state = State(self.root)
        now = time.time()
        state.mark_query_finished(now - 10.0)
        interval = QueryInterval(state)
        waited = []
        cancel = threading.Event()
        with patch.object(cancel, "wait", side_effect=lambda s: (waited.append(s), False)[1]):
            with interval.slot(cancel, lambda s: None):
                pass
        self.assertEqual(len(waited), 1)
        self.assertGreater(waited[0], 3.0)
        self.assertLessEqual(waited[0], 6.0)
        self.assertGreaterEqual(state.last_query_finished(), now)

    def test_state_wal_and_fixed_first_seen_order(self):
        state = State(self.root)
        state.add_account("zeta@example.test", "Zeta")
        state.add_account("alpha@example.test", "Alpha")
        emails = [a["email"] for a in state.accounts()["accounts"]]
        self.assertEqual(emails, ["zeta@example.test", "alpha@example.test"])
        with state.connect() as db:
            mode = db.execute("PRAGMA journal_mode").fetchone()[0]
        self.assertEqual(mode.lower(), "wal")


if __name__ == "__main__":
    unittest.main()
