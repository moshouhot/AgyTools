"""Batch 4 verification: Telegram DPAPI credentials, Stop hook contract, unknown-first dedupe, workspace hooks, UI."""

import io
import json
import subprocess
import sys
import tempfile
import tkinter as tk
import unittest
import urllib.error
from pathlib import Path
from unittest.mock import patch

PROTOTYPE = Path(__file__).resolve().parents[1] / "prototype"
sys.path.insert(0, str(PROTOTYPE))

from core import DEMO_CONVERSATION, DomainError, State
from gui import Window
from notifications import (
    HOOK_NAME,
    DeliveryError,
    NotificationService,
    TelegramCredentials,
    WorkspaceHookManager,
    compute_turn_key,
    discover_conversations,
    evaluate_stop_event,
    send_telegram_message,
)


class _FakeResponse:
    def __init__(self, status: int, body: dict):
        self.status = status
        self._raw = json.dumps(body).encode("utf-8")

    def read(self, limit=-1):
        return self._raw[:limit] if limit > 0 else self._raw

    def __enter__(self):
        return self

    def __exit__(self, *args):
        return False


class Batch4Tests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="AgyTools-b4-")
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.state = State(self.root / "state")

    @unittest.skipUnless(sys.platform == "win32", "Windows DPAPI")
    def test_telegram_credentials_dpapi_and_validation(self):
        creds = TelegramCredentials(self.state.path.parent)
        self.assertFalse(creds.is_configured())
        with self.assertRaises(DeliveryError):
            creds.save("bad-token-no-colon", "12345")
        creds.save("123456:ABC-def_789", "-100987654321")
        self.assertTrue(creds.is_configured())
        raw_disk = creds.path.read_text(encoding="utf-8")
        self.assertNotIn("ABC-def_789", raw_disk)
        self.assertIn("dpapi", raw_disk)
        self.assertEqual(creds.get(), ("123456:ABC-def_789", "-100987654321"))
        creds.clear()
        self.assertFalse(creds.is_configured())

    def test_discover_conversations_and_stable_turn_key_across_restart(self):
        brain = self.root / "brain"
        cid1 = "11111111-2222-3333-4444-555555555555"
        cid2 = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"
        (brain / "not-a-uuid").mkdir(parents=True)
        t1 = brain / cid1 / ".system_generated" / "logs" / "transcript.jsonl"
        t1.parent.mkdir(parents=True)
        t1.write_text('{"role":"assistant","text":"turn 1"}\n', encoding="utf-8")
        (brain / cid2).mkdir(parents=True)

        found = discover_conversations(brain)
        ids = {row["conversation_id"] for row in found}
        self.assertEqual(ids, {cid1, cid2})

        # Same transcript & executionNum -> identical key
        e1 = {"conversationId": cid1, "executionNum": 1, "transcriptPath": str(t1)}
        k1 = compute_turn_key(e1)
        self.assertEqual(compute_turn_key(e1), k1)

        # Even if executionNum resets to 1 after restart, appending a new turn yields a new key!
        with t1.open("a", encoding="utf-8") as out:
            out.write('{"role":"assistant","text":"turn 2 after restart"}\n')
        k2 = compute_turn_key(e1)
        self.assertNotEqual(k1, k2)

    def test_stop_event_evaluation_respects_official_contract_and_privacy(self):
        bindings = {DEMO_CONVERSATION: "重构任务"}
        base = {
            "conversationId": DEMO_CONVERSATION,
            "terminationReason": "NO_TOOL_CALL",
            "fullyIdle": True,
            "continuationActive": False,
            "error": "",
            "executionNum": 2,
            "lastUserInput": "SECRET_PROMPT_NEVER_SEND",
            "workspacePaths": [r"C:\Secret\Path"],
        }
        ok = evaluate_stop_event(base, bindings, enabled=True)
        self.assertEqual(ok["status"], "ready")
        self.assertIn("重构任务", ok["message"])
        self.assertNotIn("SECRET_PROMPT", ok["message"])
        self.assertNotIn("Secret", ok["message"])

        for bad in (
            {"terminationReason": "USER_CANCELED"},
            {"terminationReason": "ERROR"},
            {"fullyIdle": False},
            {"continuationActive": True},
            {"error": "boom"},
            {"conversationId": "a3c8eb54-9a05-4dc0-8fc7-123e85c787d4"},
        ):
            res = evaluate_stop_event(base | bad, bindings, enabled=True)
            self.assertEqual(res["status"], "ignored")

        self.assertEqual(evaluate_stop_event(base, bindings, enabled=False)["reason"], "disabled")

    def test_notification_service_unknown_first_and_never_retries_unknown(self):
        self.state.bind(DEMO_CONVERSATION, "构建")
        calls = []

        def flaky_sender(msg):
            calls.append(msg)
            raise DeliveryError("unknown", "timeout")

        svc = NotificationService(self.state, sender=flaky_sender)
        svc.set_enabled(True)
        evt = {
            "conversationId": DEMO_CONVERSATION,
            "terminationReason": "NO_TOOL_CALL",
            "fullyIdle": True,
            "executionNum": 1,
        }
        first = svc.handle_stop(evt, send=True)
        self.assertEqual(first["status"], "unknown")
        self.assertEqual(len(calls), 1)

        # Replay same turn -> must NOT retry unknown!
        second = svc.handle_stop(evt, send=True)
        self.assertEqual(second["status"], "ignored")
        self.assertEqual(second["reason"], "already_attempted")
        self.assertEqual(second["previous"], "unknown")
        self.assertEqual(len(calls), 1)

        # Next turn succeeds and records message_id
        svc_ok = NotificationService(self.state, sender=lambda m: 9988)
        third = svc_ok.handle_stop(evt | {"executionNum": 2}, send=True)
        self.assertEqual(third["status"], "sent")
        self.assertEqual(third["message_id"], 9988)

    def test_telegram_transport_classifies_http_outcomes(self):
        creds = TelegramCredentials(self.state.path.parent)
        creds.save("123456:ABC-def_789", "42")

        # 200 ok
        mid = send_telegram_message("hi", creds, opener=lambda req, timeout: _FakeResponse(200, {"ok": True, "result": {"message_id": 77}}))
        self.assertEqual(mid, 77)

        # 400 -> failed
        def err_400(req, timeout):
            raise urllib.error.HTTPError(req.full_url, 400, "Bad Request", {}, io.BytesIO(b"{}"))
        with self.assertRaises(DeliveryError) as e4:
            send_telegram_message("hi", creds, opener=err_400)
        self.assertEqual(e4.exception.status, "failed")

        # 502 -> unknown
        def err_502(req, timeout):
            raise urllib.error.HTTPError(req.full_url, 502, "Bad Gateway", {}, io.BytesIO(b""))
        with self.assertRaises(DeliveryError) as e5:
            send_telegram_message("hi", creds, opener=err_502)
        self.assertEqual(e5.exception.status, "unknown")

    def test_workspace_hook_install_preserves_other_hooks_creates_backup_and_uninstalls(self):
        ws = self.root / "my-project"
        agents = ws / ".agents"
        agents.mkdir(parents=True)
        hooks_file = agents / "hooks.json"
        hooks_file.write_text(json.dumps({"existing-linter": {"PostToolUse": []}}, indent=2), encoding="utf-8")

        plan = WorkspaceHookManager.plan_install(ws, self.state.path.parent)
        self.assertIn(HOOK_NAME, plan["diff"])
        self.assertIn("existing-linter", plan["proposed"])

        res = WorkspaceHookManager.apply_install(ws, self.state.path.parent)
        self.assertTrue(res["installed"])
        self.assertTrue(Path(res["backup"]).is_file())
        saved = json.loads(hooks_file.read_text(encoding="utf-8"))
        self.assertIn("existing-linter", saved)
        self.assertIn(HOOK_NAME, saved)
        self.assertEqual(saved[HOOK_NAME]["Stop"][0]["type"], "command")

        un = WorkspaceHookManager.apply_uninstall(ws)
        self.assertTrue(un["removed"])
        self.assertEqual(un["remaining_hooks"], ["existing-linter"])
        after = json.loads(hooks_file.read_text(encoding="utf-8"))
        self.assertNotIn(HOOK_NAME, after)
        self.assertIn("existing-linter", after)

    def test_cli_hook_stop_returns_official_decision_json(self):
        proc = subprocess.run(
            [sys.executable, "-B", str(PROTOTYPE / "app.py"), "--state-dir", str(self.state.path.parent), "hook-stop"],
            input=json.dumps({
                "conversationId": DEMO_CONVERSATION,
                "terminationReason": "NO_TOOL_CALL",
                "fullyIdle": True,
                "executionNum": 1,
            }),
            capture_output=True, text=True, encoding="utf-8", timeout=10,
        )
        self.assertEqual((proc.returncode, proc.stderr), (0, ""))
        self.assertEqual(json.loads(proc.stdout), {"decision": "stop"})

    def test_telegram_page_renders_and_previews_in_tk(self):
        self.state.bind(DEMO_CONVERSATION, "评审对话")
        root = tk.Tk()
        try:
            with patch("gui.QueryInterval"), patch("gui.query_default", side_effect=DomainError("agy_sign_in_required", "none")):
                ui = Window(root, self.state)
                ui.show(2)
                root.update()
                ui.preview()
                root.update()
                self.assertIn("评审对话", ui.preview_label.cget("text"))
        finally:
            for timer in root.tk.call("after", "info"):
                root.after_cancel(timer)
            root.destroy()


if __name__ == "__main__":
    unittest.main()
