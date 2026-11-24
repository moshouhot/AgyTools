"""Offline acceptance tests for the prototype's shared behavior."""

import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

PROTOTYPE = Path(__file__).resolve().parents[1] / "prototype"
sys.path.insert(0, str(PROTOTYPE))

from account_transfer import export_catalog, import_catalog
from core import DEMO_CONVERSATION, DomainError, State, probe
from live import STATUS_COMMAND, observer_launch, resume_observer, running_process_stamp


class Acceptance(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="AgyTools-test-")
        self.addCleanup(self.tmp.cleanup)
        self.directory = Path(self.tmp.name)
        self.store = State(self.directory)

    def cli(self, *args, payload=None):
        return subprocess.run(
            [sys.executable, "-B", str(PROTOTYPE / "app.py"), "--state-dir", self.tmp.name, *args],
            input=json.dumps(payload) if payload is not None else None,
            capture_output=True, text=True, encoding="utf-8", timeout=10
        )

    def test_cli_uses_existing_live_profile_without_a_mode_flag(self):
        profile = State(self.directory / "AgyTools" / "live")
        profile.ensure_mode("live")
        profile.add_account("recorded@example.test", "之前登记的账号")
        env = os.environ | {"LOCALAPPDATA": str(self.directory)}
        app = [sys.executable, "-B", str(PROTOTYPE / "app.py")]
        for flags in ([], ["--live"]):
            result = subprocess.run(app + flags + ["accounts"], env=env, capture_output=True,
                                    text=True, encoding="utf-8", timeout=10)
            self.assertEqual((result.returncode, result.stderr), (0, ""))
            self.assertEqual(json.loads(result.stdout)["accounts"], [
                {"alias": "之前登记的账号", "email": "recorded@example.test", "snapshot": None}
            ])

    def test_old_demo_store_is_not_used_as_a_live_catalog(self):
        self.store.seed_demo()
        before = self.store.catalog()
        result = self.cli("accounts")
        self.assertEqual(result.returncode, 1)
        self.assertIn("profile_mismatch", result.stderr)
        self.assertEqual(self.store.catalog(), before)
        self.assertNotIn("demo-init", self.cli("--help").stdout)

    def test_account_crud_and_cli_share_one_state(self):
        r = self.cli("account-add", " Person@example.test ", "个人")
        self.assertEqual((r.returncode, r.stderr), (0, ""))
        self.assertEqual(json.loads(r.stdout)["email"], "person@example.test")
        duplicate = self.cli("account-add", "PERSON@example.test", "重复")
        self.assertEqual(duplicate.returncode, 1)
        self.assertIn("account_exists", duplicate.stderr)
        self.assertEqual(duplicate.stdout, "")
        self.store.rename_account("person@example.test", "主账号")
        self.assertEqual(json.loads(self.cli("accounts").stdout)["accounts"][0]["alias"], "主账号")
        self.cli("account-remove", "person@example.test")
        self.assertEqual(self.store.accounts()["accounts"], [])

    def test_export_import_credential_free_catalog_and_keep_existing_metadata(self):
        self.store.add_account("personal@example.test", "个人")
        self.store.add_account("studio@example.test", "工作室")
        target = self.directory / "中文 账号清单.json"
        export = self.cli("account-export", str(target))
        self.assertEqual((export.returncode, json.loads(export.stdout)), (0, {"exported": 2}))
        obj = json.loads(target.read_text(encoding="utf-8"))
        self.assertEqual(obj["format"], "agytools.accounts")
        self.assertTrue(all(set(a) == {"email", "alias"} for a in obj["accounts"]))
        original = target.read_bytes()
        self.assertEqual(self.cli("account-export", str(target)).returncode, 1)
        self.assertEqual(target.read_bytes(), original)
        destination = State(self.directory / "恢复目录")
        destination.add_account("personal@example.test", "本机别名")
        destination.capture_status({"product": "antigravity", "email": "personal@example.test",
                                    "quota": {"local-quota": {"remaining_fraction": .2}}})
        old = destination.accounts()["accounts"][0]
        self.assertEqual(import_catalog(destination, target), {"added": 1, "skipped_existing": 1})
        final = {r["email"]: r for r in destination.accounts()["accounts"]}
        self.assertEqual(final["personal@example.test"], old)
        self.assertIsNone(final["studio@example.test"]["snapshot"])

    def test_invalid_catalog_never_partially_writes(self):
        p = self.directory / "无效清单.json"
        valid = {"email": "first@example.test", "alias": "有效"}
        for bad in ({"email": "not-an-email", "alias": "无效"},
                    {"email": "FIRST@example.test", "alias": "重复"},
                    {"email": "second@example.test", "alias": "其他格式", "snapshot": {}}):
            with self.subTest(bad=bad):
                doc = {"format": "agytools.accounts", "version": 1, "accounts": [valid, bad]}
                p.write_text(json.dumps(doc, ensure_ascii=False), encoding="utf-8-sig")
                check = self.cli("account-import", str(p))
                self.assertEqual(check.returncode, 2)
                self.assertIn("Record 2", check.stderr)
                self.assertEqual(self.store.catalog(), [])

    def test_live_callback_through_windows_cmd_with_chinese_path(self):
        live_state = State(self.directory / "中文 实测")
        live_state.ensure_mode("live")
        exe = self.directory / "agy.exe"
        exe.touch()
        with patch("live.Path.home", return_value=self.directory), \
                patch("live.subprocess.Popen", return_value=SimpleNamespace(pid=123)) as launch:
            self.assertEqual(observer_launch(live_state, agy=exe), {"pid": 123, "capture": True})
        args = launch.call_args.args[0]
        self.assertEqual(args[-2], "--settings")
        self.assertEqual(json.loads(Path(args[-1]).read_text(encoding="utf-8"))["statusLine"]["command"],
                         STATUS_COMMAND)
        callback = subprocess.run(
            [os.environ["COMSPEC"], "/d", "/c", STATUS_COMMAND], env=launch.call_args.kwargs["env"],
            input=b'{"product":"antigravity","email":"test@example.test"}', capture_output=True, timeout=8,
        )
        self.assertEqual((callback.returncode, callback.stdout, callback.stderr), (0, b"", b""))
        self.assertEqual(live_state.accounts()["last_live_observation"]["email"], "test@example.test")
        settings = self.directory / ".gemini" / "antigravity-cli" / "settings.json"
        settings.parent.mkdir(parents=True)
        settings.write_text('{"statusLine":{"command":"existing"}}', encoding="utf-8")
        with patch("live.Path.home", return_value=self.directory), \
                patch("live.subprocess.Popen", return_value=SimpleNamespace(pid=123)) as launch:
            self.assertFalse(observer_launch(live_state, agy=exe)["capture"])
            self.assertEqual(launch.call_args.args[0], [str(exe)])

    def test_resume_matches_process_creation_time_and_observer(self):
        self.store.ensure_mode("live")
        pid = os.getpid()
        stamp = running_process_stamp(pid)
        self.assertIsNotNone(stamp)
        self.store.start_observer("first", True)
        self.store.remember_observer_runtime("other", pid, stamp)
        self.assertIsNone(resume_observer(self.store))
        self.store.remember_observer_runtime("first", pid, stamp + 1)
        self.assertIsNone(resume_observer(self.store))
        self.store.remember_observer_runtime("first", pid, stamp)
        observer, process = resume_observer(State(self.directory))
        self.assertEqual(observer, "first")
        self.assertIsNone(process.poll())
        self.store.start_observer("second", True)
        self.assertIsNone(self.store.observer_runtime())
        self.store.remember_observer_runtime("second", pid, stamp)
        self.store.finish_observer("second")
        self.assertIsNone(resume_observer(self.store))

    def test_live_status_waits_for_quota_and_registration(self):
        self.store.ensure_mode("live")
        base = {"product": "antigravity", "email": "one@example.test", "agent_state": "idle"}
        self.assertEqual(self.store.observe_live(base)["status"], "unregistered_account")
        self.assertEqual(self.store.catalog(), [])
        self.assertFalse(self.store.accounts()["last_live_observation"]["quota_ready"])
        self.assertEqual(self.store.register_observed("one@example.test", "真实演示")["email"], base["email"])
        self.assertIsNone(self.store.accounts()["accounts"][0]["snapshot"])
        sample = base | {"plan_tier": "Pro", "quota": {"gemini-weekly": {"remaining_fraction": .99560076}}}
        self.assertEqual(self.store.observe_live(sample)["status"], "quota_recorded")
        observed = self.store.accounts()["accounts"][0]["snapshot"]
        self.store.observe_live(base)
        self.assertEqual(self.store.accounts()["accounts"][0]["snapshot"], observed)
        self.store.observe_live(base | {"email": "two@example.test"})
        with self.assertRaisesRegex(DomainError, "changed"):
            self.store.register_observed("one@example.test", "不应登记")

    def test_connect_joins_verified_identity_without_waiting_for_quota_or_overwriting_alias(self):
        self.store.ensure_mode("live")
        first = {"product": "antigravity", "email": "myaccount@example.test"}
        self.store.start_observer("active", True)
        self.assertEqual(self.store.complete_account_action("previous", "connect"), {"status": "stale"})
        self.assertEqual(self.store.complete_account_action("active", "connect"), {"status": "waiting"})
        self.store.observe_live(first, "previous")
        self.assertEqual(self.store.catalog(), [])
        self.store.observe_live(first, "active")
        self.assertEqual(self.store.complete_account_action("active", "connect"), {
            "status": "confirmed", "email": first["email"], "added": True
        })
        self.assertIsNone(self.store.accounts()["accounts"][0]["snapshot"])
        self.store.rename_account(first["email"], "已有别名")
        self.store.observe_live(first | {"quota": {"gemini-weekly": {"remaining_fraction": 0}}}, "active")
        self.assertFalse(self.store.complete_account_action("active", "connect")["added"])
        row = self.store.accounts()["accounts"][0]
        self.assertEqual(row["alias"], "已有别名")
        self.assertEqual(row["snapshot"]["quota"]["gemini-weekly"]["remaining_fraction"], 0)

    def test_login_action_requires_target_and_does_not_revive_removed_accounts(self):
        self.store.ensure_mode("live")
        a, b = "first@example.test", "second@example.test"
        self.store.add_account(a, "账号一")
        self.store.start_observer("new", True)
        self.store.observe_live({"product": "antigravity", "email": a}, "new")
        self.assertEqual(self.store.complete_account_action("new", "new", b), {"status": "wrong_account"})
        self.assertEqual(len(self.store.catalog()), 1)
        self.store.observe_live({"product": "antigravity", "email": b}, "new")
        self.assertTrue(self.store.complete_account_action("new", "new", b)["added"])
        self.store.start_observer("switch", True)
        self.store.observe_live({"product": "antigravity", "email": b}, "switch")
        self.assertEqual(self.store.complete_account_action("switch", "switch", a), {"status": "wrong_account"})
        self.store.remove_account(a)
        self.store.observe_live({"product": "antigravity", "email": a}, "switch")
        self.assertEqual(self.store.complete_account_action("switch", "switch", a), {"status": "account_removed"})

    def test_logout_import_then_detect_second_account_keeps_identities_separate(self):
        self.store.ensure_mode("live")
        first = {"product": "antigravity", "email": "one@example.test",
                 "quota": {"gemini-weekly": {"remaining_fraction": .91}}}
        second = first | {"email": "two@example.test",
                          "quota": {"gemini-weekly": {"remaining_fraction": .44}}}
        self.store.start_observer("first", True)
        self.store.observe_live(first, "first")
        self.store.register_observed(first["email"], "账号一")
        backup = self.directory / "账号清单.json"
        export_catalog(self.store, backup)
        sign_in = {"product": "antigravity", "agent_state": "authenticating"}
        self.assertEqual(self.store.observe_live(sign_in, "first")["status"], "sign_in_required")
        before = self.store.accounts()
        self.assertNotIn("last_live_observation", before)
        self.assertEqual(before["observer_status"], "sign_in")
        self.assertIsNone(before["last_observed_email"])
        self.assertEqual(import_catalog(self.store, backup), {"added": 0, "skipped_existing": 1})
        self.assertEqual(self.store.accounts(), before)

        restored = State(self.directory / "新的状态库")
        restored.ensure_mode("live")
        self.assertEqual(import_catalog(restored, backup), {"added": 1, "skipped_existing": 0})
        self.assertIsNone(restored.accounts()["last_observed_email"])
        self.assertIsNone(restored.accounts()["accounts"][0]["snapshot"])

        self.store.start_observer("second", True)
        self.assertEqual(self.store.observe_live(first, "first")["status"], "stale_observer")
        self.store.finish_observer("first")
        self.assertEqual(self.store.accounts()["observer_status"], "waiting")
        self.store.observe_live(second, "second")
        with self.assertRaisesRegex(DomainError, "changed"):
            self.store.register_observed(first["email"], "不可混用")
        self.store.register_observed(second["email"], "账号二")
        data = self.store.accounts()
        self.assertEqual(data["last_observed_email"], second["email"])
        in_catalog = {entry["email"]: entry["snapshot"]["quota"]["gemini-weekly"]["remaining_fraction"]
                      for entry in data["accounts"]}
        self.assertEqual(in_catalog, {first["email"]: .91, second["email"]: .44})
        self.store.finish_observer("second")
        data = self.store.accounts()
        self.assertEqual(data["observer_status"], "closed")
        self.assertNotIn("last_live_observation", data)
        self.assertEqual(len(data["accounts"]), 2)
        self.assertEqual(self.store.observe_live(second, "second")["status"], "stale_observer")

    def test_real_switch_is_only_a_guide(self):
        result = self.cli("switch-guide")
        self.assertEqual(result.returncode, 0)
        payload = json.loads(result.stdout)
        self.assertTrue(payload["manual"])
        self.assertEqual(payload["command"], "/logout")
        self.assertEqual(self.store.accounts()["accounts"], [])

    def test_per_account_quota_does_not_combine(self):
        self.store.seed_demo()
        first = self.store.accounts()
        first_personal = next(row for row in first["accounts"] if row["email"] == "personal@example.test")
        self.assertEqual(first["last_observed_email"], first_personal["email"])
        self.store.capture_status({
            "product": "antigravity", "email": "STUDIO@example.test", "quota": {
                "gemini-weekly": {"remaining_fraction": 0.0, "reset_time": "2026-11-25T03:00:00Z"},
                "credits": {"remaining_amount": 42, "reset_time": "unknown"},
            }, "prompt": "must not persist", "cwd": "never-store-this"
        })
        status = self.store.accounts()
        self.assertEqual(status["last_observed_email"], "studio@example.test")
        personal = next(row for row in status["accounts"] if row["email"] == first_personal["email"])
        studio = next(row for row in status["accounts"] if row["email"] == "studio@example.test")
        self.assertEqual(first_personal["snapshot"], personal["snapshot"])
        quota = studio["snapshot"]["quota"]
        self.assertEqual(quota["gemini-weekly"]["remaining_fraction"], 0)
        self.assertEqual(quota["credits"]["remaining_amount"], 42)
        self.assertIsNone(quota["credits"]["reset_time"])
        self.assertNotIn("gemini-five-hour", quota)
        self.assertNotIn("never-store-this", self.store.path.read_bytes().decode("utf-8", "ignore"))

    def test_missing_identity_does_not_get_assigned_to_selected_account(self):
        self.store.seed_demo()
        previous = self.store.accounts()["accounts"]
        for data in ({"product": "antigravity"}, {"product": "antigravity", "email": "unlisted@example.test"}):
            self.assertEqual(self.store.capture_status(data)["status"], "unrecognized_account")
            actual = self.store.accounts()
            self.assertIsNone(actual["last_observed_email"])
            self.assertEqual(actual["accounts"], previous)

    def test_version_probe_uses_selected_exe_and_only_version_flag(self):
        path = self.directory / "有空格 的目录" / "agy.exe"
        path.parent.mkdir()
        path.touch()
        with patch("core.subprocess.run", return_value=SimpleNamespace(stdout="1.5.14\n", returncode=0)) as run:
            self.assertEqual(probe(str(path)), {"version": "1.5.14", "path": str(path), "mode": "read_only"})
            self.assertEqual(run.call_args.args[0], [str(path), "--version"])
            with self.assertRaisesRegex(DomainError, "not found"):
                probe(str(path.parent / "不存在" / "agy.exe"))
            self.assertEqual(run.call_count, 1)

    def test_update_dialog_results_are_not_conflated(self):
        for scenario in ("busy", "failed", "unknown"):
            data = self.store.simulate_update(scenario)
            self.assertEqual(data["status"], scenario)
            self.assertEqual(data["after"], None if scenario == "unknown" else "1.5.14")
        self.assertEqual(self.store.simulate_update()["status"], "updated")
        self.assertEqual(self.store.simulate_update()["status"], "unchanged")
        self.assertEqual(self.store.demo_update_status()["installed"], "1.5.15")

    def test_hook_preview_is_exact_opt_in_and_never_a_delivery(self):
        self.store.bind(DEMO_CONVERSATION, "方案评审")
        base = {"conversationId": DEMO_CONVERSATION, "fullyIdle": True, "terminationReason": "model_stop",
                "executionNum": 1, "lastUserInput": "not for Telegram"}
        for changes, reason in [
            ({"terminationReason": "cancelled"}, "not_normal_and_idle"),
            ({"fullyIdle": False}, "not_normal_and_idle"),
            ({"error": "failed"}, "not_normal_and_idle"),
            ({"conversationId": "a3c8eb54-9a05-4dc0-8fc7-123e85c787d4"}, "not_bound"),
        ]:
            self.assertEqual(self.store.preview_hook(base | changes), {"status": "ignored", "reason": reason})
        result = self.cli("hook-preview", payload=base)
        self.assertEqual(result.returncode, 0)
        preview = json.loads(result.stdout)
        self.assertEqual(preview["status"], "preview_only")
        self.assertEqual(preview["reason"], "main_turn_identity_not_verified")
        self.assertNotIn("not for Telegram", result.stdout)
        self.store.unbind(DEMO_CONVERSATION)
        self.assertEqual(self.store.preview_hook(base)["reason"], "not_bound")

    def test_unknown_never_retries_even_after_state_reopened(self):
        self.store.seed_demo()
        self.assertEqual(self.store.simulate_notification("turn-1", "unknown")["status"], "unknown")
        reopened = State(self.directory)
        self.assertEqual(reopened.simulate_notification("turn-1"), {
            "status": "duplicate", "previous": "unknown", "simulated": True
        })
        self.assertEqual(reopened.simulate_notification("turn-2")["status"], "delivered")
        self.assertEqual(reopened.simulate_notification("turn-2")["previous"], "delivered")


if __name__ == "__main__":
    unittest.main()
