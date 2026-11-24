"""Official login protocol fixtures; never invoke live OAuth or Windows credentials."""
import io
import json
import queue
import sys
import tempfile
import threading
import unittest
from pathlib import Path
from unittest.mock import MagicMock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "prototype"))
from core import DomainError
from login_flow import authorization_url, authorize
from test_profiles import A, sample

URL = "https://accounts.google.com/o/oauth2/auth?client_id=fixture&state=fixture"


class Process:
    def __init__(self, args, *, mode="ok", **options):
        self.directory = Path(options["cwd"])
        self.file = Path(args[args.index("--gemini-dir") + 1]) / "antigravity-cli/antigravity-oauth-token"
        self.log = Path(args[args.index("--log-file") + 1])
        self.log.write_text("Using file-based token storage because SSH session detected" if mode != "wrong_backend" else "", encoding="utf8")
        self.done = threading.Event()
        self.terminated = False
        self.mode = mode
        self.received = b""
        self.first = True
        owner = self
        class Output:
            def readline(self, limit):
                if owner.first:
                    owner.first = False
                    return (URL + "\n").encode()
                owner.done.wait(3)
                return b""
            def close(self):
                owner.done.set()
        class Input(io.BytesIO):
            def flush(self):
                owner.received = self.getvalue()
                owner.file.parent.mkdir(parents=True, exist_ok=True)
                owner.file.write_text(sample(A)["windows"]["data"], encoding="utf8")
                owner.done.set()
        self.stdout, self.stdin = Output(), Input()
        self.options = options

    def poll(self):
        return (1 if self.mode == "failed" or self.terminated else 0) if self.done.is_set() else None

    def wait(self, timeout):
        self.done.wait(timeout)
        return self.poll()

    def terminate(self):
        self.terminated = True
        self.done.set()

    kill = terminate


class LoginFlowTests(unittest.TestCase):
    def invoke(self, *, mode="ok", code="fixture-code", stop=False):
        inputs, cancel, events, processes = queue.SimpleQueue(), threading.Event(), [], []
        def progress(kind, value):
            events.append((kind, value))
            if kind == "url":
                if stop:
                    cancel.set()
                else:
                    inputs.put(code)
        def popen(args, **options):
            self.assertEqual(args[:3], ["agy.exe", "acp", "--login"])
            self.assertEqual(options["env"]["SSH_CONNECTION"], "127.0.0.1 1 127.0.0.1 1")
            process = Process(args, mode=mode, **options)
            processes.append(process)
            return process
        observation = {"email": A, "quota_ready": True}
        with patch("login_flow.probe", return_value={"path": "agy.exe", "version": "1.5.14"}), \
                patch("login_flow.subprocess.Popen", side_effect=popen), \
                patch("login_flow.query_new_login", return_value=(observation, sample(A))) as query, \
                patch("login_backup.AgySlot") as slot:
            try:
                result = authorize(None, MagicMock(), cancel, inputs, progress)
            except DomainError as exc:
                result = exc
            slot.assert_not_called()
        self.assertFalse(processes[0].directory.exists())
        return result, processes[0], events, query

    def test_login_only_child_returns_verified_profile_and_cleans_up(self):
        result, process, events, query = self.invoke()
        self.assertEqual(result[1], sample(A))
        self.assertEqual(process.received, b"fixture-code\n")
        self.assertEqual([kind for kind, _ in events], ["url", "verifying", "checking"])
        self.assertEqual(query.call_args.args[0]["data"], sample(A)["windows"]["data"])

    def test_cancel_terminates_only_owned_child_without_verification(self):
        result, process, _, query = self.invoke(stop=True)
        self.assertEqual(result.code, "login_cancelled")
        self.assertTrue(process.terminated)
        query.assert_not_called()

    def test_failure_and_unconfirmed_backend_are_not_saved(self):
        for mode, error in (("failed", "login_failed"), ("wrong_backend", "usage_not_isolated")):
            result, _, _, query = self.invoke(mode=mode)
            self.assertEqual(result.code, error)
            query.assert_not_called()

    def test_newline_in_authorization_input_is_rejected(self):
        result, process, _, query = self.invoke(code="one\ntwo")
        self.assertEqual(result.code, "login_code")
        self.assertFalse(process.received)
        query.assert_not_called()

    def test_unknown_version_never_starts_login(self):
        with patch("login_flow.probe", return_value={"version": "9.0"}), patch("login_flow.subprocess.Popen") as start:
            with self.assertRaises(DomainError):
                authorize(None, MagicMock(), threading.Event(), queue.SimpleQueue(), lambda *_: None)
            start.assert_not_called()

    def test_only_official_google_authorization_links_can_be_opened(self):
        self.assertTrue(authorization_url(URL))
        for value in ("http://accounts.google.com/o/oauth2/auth?a=b", "https://accounts.google.com.evil.test/o/oauth2/auth?a=b",
                      "file:///C:/test", "https://accounts.google.com/other?a=b"):
            self.assertFalse(authorization_url(value))
