"""Offline checks for the native quota command and account binding."""

import subprocess
import json
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "prototype"))
from core import DomainError, State, status_snapshot
from usage import authenticated_identity, parse_quota_report, query_default, query_profile, query_new_login
from login_backup import FORMAT


FIRST = "first@example.test"
SECOND = "second@example.test"
LOG = "I1123 01:09:24.592206       1 server_oauth.go:226] OAuth: authenticated successfully as "
REPORT = ("Gemini Models\tWeekly Limit Remaining\t99.56%\t2026-11-29T17:09:29Z\r\n"
          "\x1b[32mClaude and GPT models\x1b[0m\tFive Hour Limit Remaining\t0%\r\n"
          "Gemini 4 Argon\tGemini 4 Argon Weekly Limit\t100%\t2026-11-30T18:10:00Z\r\n"
          "Tests\tWeekly Limit\t101%\r\nnot a quota row\n"
          "Other Models  Weekly Limit Remaining  41.2%  invalid-date\n")


class QuotaAcceptance(unittest.TestCase):
    def test_verified_login_can_require_account_verification_before_quota(self):
        raw = {"data": '{"token":{"refresh_token":"fixture"}}', "user": None, "comment": None, "persist": 2}
        url = "https://accounts.google.com/v3/signin/continue?fixture=account-verification"
        def invoke(args, **opts):
            Path(args[args.index("--log-file") + 1]).write_text(
                "Using file-based token storage because SSH session detected\n" + LOG + SECOND, encoding="utf8")
            opts["stderr"].write(("error: Eligibility check failed: Your current account is not eligible for Antigravity. "
                                  "Verify your account to continue.\nPlease verify your account in your browser to continue:\n" + url).encode())
            return SimpleNamespace(returncode=1)
        with patch("usage.probe", return_value={"path":"agy.exe", "version":"1.5.15"}), patch("usage.subprocess.run", side_effect=invoke):
            observation, payload = query_new_login(raw)
        self.assertEqual(payload["email"], SECOND)
        self.assertFalse(observation["quota_ready"])
        self.assertEqual(observation["quota_error"], "usage_verification_required")
        self.assertEqual(observation["verification_url"], url)
        self.assertEqual(observation["snapshot"]["quota"], {})

    def test_quota_failure_distinguishes_verification_eligibility_and_transient_errors(self):
        from usage import quota_failure, verification_url
        text = "Eligibility check failed: Your current account is not eligible for Antigravity."
        self.assertEqual(quota_failure(text, False, 1), {"quota_error":"usage_ineligible"})
        self.assertEqual(quota_failure(text + " Verify your account.", False, 1),
                         {"quota_error":"usage_verification_required", "verification_url":None})
        self.assertEqual(quota_failure("deadline exceeded", True, 1), {"quota_error":"usage_network"})
        self.assertTrue(verification_url("https://accounts.google.com/v3/signin/continue?fixture=1"))
        self.assertFalse(verification_url("https://example.test/verify"))

    def test_new_login_identity_comes_from_official_query_not_a_user_email(self):
        raw = {"data": '{"token":{"refresh_token":"fixture"}}', "user": None, "comment": None, "persist": 2}
        def invoke(args, **opts):
            Path(args[args.index("--log-file") + 1]).write_text(
                "Using file-based token storage because SSH session detected\n" + LOG + SECOND, encoding="utf8")
            opts["stdout"].write(REPORT.encode())
            return SimpleNamespace(returncode=0)
        with patch("usage.probe", return_value={"path":"agy.exe", "version":"1.5.14"}), patch("usage.subprocess.run", side_effect=invoke):
            observation, payload = query_new_login(raw)
        self.assertEqual(observation["email"], SECOND)
        self.assertEqual(payload["email"], SECOND)
        self.assertEqual(payload["windows"], raw)

    def test_file_query_renews_only_its_private_json_and_cleans_up(self):
        payload = {"format": FORMAT, "email": SECOND, "windows": {"persist": 2, "user": "fixture",
                   "comment": None, "data": json.dumps({"token": {"refresh_token": "synthetic-old"}})}}
        working = []
        def invoke(args, **opts):
            directory = Path(args[args.index("--gemini_dir") + 1])
            working.append(directory.parent)
            file = directory / "antigravity-cli" / "antigravity-oauth-token"
            self.assertEqual(file.read_text("utf8"), payload["windows"]["data"])
            self.assertEqual(opts["env"]["SSH_CONNECTION"], "127.0.0.1 1 127.0.0.1 1")
            self.assertEqual(args[-2:], ["-p", "/usage"])
            file.write_text('{"token":{"refresh_token":"synthetic-renewed"},"extra":"kept"}', encoding="utf8")
            Path(args[args.index("--log-file") + 1]).write_text(
                "Using file-based token storage because SSH session detected\n" + LOG + SECOND, encoding="utf8")
            opts["stdout"].write(REPORT.encode())
            return SimpleNamespace(returncode=0)
        with patch("usage.probe", return_value={"path": "agy.exe", "version": "1.5.14"}), \
                patch("usage.subprocess.run", side_effect=invoke), patch("login_backup.AgySlot") as slot:
            obs, renewed = query_profile(payload)
        self.assertEqual(obs["email"], SECOND)
        self.assertTrue(obs["quota_ready"])
        self.assertEqual(json.loads(renewed["windows"]["data"])["extra"], "kept")
        self.assertNotIn("synthetic-renewed", payload["windows"]["data"])
        self.assertTrue(all(not p.exists() for p in working))
        slot.assert_not_called()

    def test_file_query_rejects_wrong_account_or_unconfirmed_backend_or_save_failure(self):
        payload = {"format": FORMAT, "email": SECOND, "windows": {"persist": 2, "user": None,
                   "comment": None, "data": '{"token":{"refresh_token":"synthetic"}}'}}
        mode = "Using file-based token storage because SSH session detected\n"
        for logs, expected in ((LOG + SECOND, "usage_not_isolated"),
                               (mode + LOG + FIRST, "usage_wrong_account"),
                               (mode + LOG + SECOND + "\nFailed to save refreshed token", "usage_profile_save"),
                               (mode, "usage_identity_unconfirmed")):
            def invoke(args, **opts):
                Path(args[args.index("--log-file") + 1]).write_text(logs, encoding="utf8")
                opts["stdout"].write(REPORT.encode())
                return SimpleNamespace(returncode=0)
            with self.subTest(expected=expected), patch("usage.probe", return_value={"path": "agy.exe", "version": "1.5.14"}), \
                    patch("usage.subprocess.run", side_effect=invoke), self.assertRaises(DomainError) as e:
                query_profile(payload)
            self.assertEqual(e.exception.code, expected)

    def test_file_query_timeout_and_invalid_renewal_never_fallback(self):
        payload = {"format": FORMAT, "email": SECOND, "windows": {"persist": 2, "user": None,
                   "comment": None, "data": '{"token":{"refresh_token":"synthetic"}}'}}
        paths = []
        def invoke(args, **opts):
            paths.append(opts["cwd"])
            raise subprocess.TimeoutExpired(args, 23)
        with patch("usage.probe", return_value={"path": "agy.exe", "version": "1.5.14"}), \
                patch("usage.subprocess.run", side_effect=invoke) as run, self.assertRaises(DomainError) as e:
            query_profile(payload)
        self.assertEqual(e.exception.code, "usage_timeout")
        self.assertEqual(run.call_count, 1)
        self.assertFalse(paths[0].exists())
        with patch("usage.probe", return_value={"version": "9.0"}), patch("usage.subprocess.run") as run, \
                self.assertRaises(DomainError):
            query_profile(payload)
        run.assert_not_called()
        def broken(args, **opts):
            Path(args[args.index("--log-file")+1]).write_text(
                "Using file-based token storage because SSH session detected\n" + LOG + SECOND, encoding="utf8")
            Path(args[args.index("--gemini_dir")+1], "antigravity-cli", "antigravity-oauth-token").write_text("broken", encoding="utf8")
            return SimpleNamespace(returncode=0)
        with patch("usage.probe", return_value={"path":"agy.exe", "version":"1.5.14"}), \
                patch("usage.subprocess.run", side_effect=broken), self.assertRaises(DomainError) as e:
            query_profile(payload)
        self.assertEqual(e.exception.code, "backup_format")

    def test_parse_preserves_fractions_and_normalizes_known_groups(self):
        values = parse_quota_report(REPORT)
        self.assertEqual(set(values), {"gemini-weekly", "3p-5h", "gemini-argon-wtu-weekly", "Other Models · Weekly Limit"})
        self.assertEqual(values["gemini-weekly"]["remaining_fraction"], .9956)
        self.assertEqual(values["gemini-weekly"]["reset_time"], "2026-11-29T17:09:29+00:00")
        self.assertEqual(values["3p-5h"]["remaining_fraction"], 0)
        self.assertIsNone(values["3p-5h"]["reset_time"])
        self.assertIsNone(values["Other Models · Weekly Limit"]["reset_time"])

    def test_identity_requires_unambiguous_official_auth_diagnostic(self):
        self.assertEqual(authenticated_identity(LOG + FIRST + "\n" + LOG + FIRST), FIRST)
        self.assertIsNone(authenticated_identity(LOG + FIRST + "\n" + LOG + SECOND))
        self.assertIsNone(authenticated_identity("email=" + FIRST))

    def test_native_query_binds_output_and_identity_from_one_invocation(self):
        data = {"path": r"C:\CLI\agy.exe", "version": "1.5.14"}

        def invoke(args, **opts):
            self.assertEqual(args[-2:], ["-p", "/usage"])
            self.assertIn("--disable-slash-commands=false", args)
            self.assertEqual(opts["stdin"], subprocess.DEVNULL)
            self.assertEqual(opts["env"]["AGY_CLI_DISABLE_AUTO_UPDATE"], "true")
            Path(args[args.index("--log-file") + 1]).write_text(LOG + FIRST, encoding="utf8")
            opts["stdout"].write(REPORT.encode())
            return SimpleNamespace(returncode=0)

        with patch("usage.probe", return_value=data), patch("usage.subprocess.run", side_effect=invoke):
            result = query_default()
        self.assertEqual(result["email"], FIRST)
        self.assertTrue(result["quota_ready"])
        self.assertEqual(result["snapshot"]["quota"]["3p-5h"]["remaining_fraction"], 0)

    def test_signed_out_and_unbound_quota_are_not_reported_as_current(self):
        data = {"path": "agy.exe", "version": "1.5.14"}
        for stderr, expected in ((b"authentication required", "agy_sign_in_required"),
                                 (b"", "usage_identity_unconfirmed")):
            def invoke(args, **opts):
                opts["stderr"].write(stderr)
                opts["stdout"].write(REPORT.encode())
                return SimpleNamespace(returncode=1 if stderr else 0)

            with self.subTest(expected=expected), patch("usage.probe", return_value=data), \
                    patch("usage.subprocess.run", side_effect=invoke):
                with self.assertRaises(DomainError) as caught:
                    query_default()
                self.assertEqual(caught.exception.code, expected)

    def test_unknown_cli_version_is_not_executed_in_print_mode(self):
        with patch("usage.probe", return_value={"version": "9.0.0"}), patch("usage.subprocess.run") as run:
            with self.assertRaises(DomainError) as caught:
                query_default()
            self.assertEqual(caught.exception.code, "usage_unverified_version")
            run.assert_not_called()

    def test_background_associates_quotas_by_identity_preserves_alias_and_does_not_revive_removed(self):
        with tempfile.TemporaryDirectory() as path:
            state = State(path)
            state.add_account(FIRST, "已有别名")
            for email, amount in ((FIRST, .7), (SECOND, 0), (FIRST, None)):
                quota = {} if amount is None else {"g": {"remaining_fraction": amount}}
                state.record_default({"email": email, "snapshot": status_snapshot(
                    {"product": "antigravity", "quota": quota})})
            view = state.accounts()
            account = {a["email"]: a for a in view["accounts"]}
            self.assertEqual(view["last_default_observation"]["email"], FIRST)
            self.assertEqual(account[FIRST]["alias"], "已有别名")
            self.assertEqual(account[FIRST]["snapshot"]["quota"]["g"]["remaining_fraction"], .7)
            self.assertEqual(account[SECOND]["snapshot"]["quota"]["g"]["remaining_fraction"], 0)
            state.remove_account(FIRST)
            state.record_default({"email": FIRST, "snapshot": status_snapshot(
                {"product": "antigravity", "quota": {"g": {"remaining_fraction": .8}}})})
            self.assertEqual([a["email"] for a in state.catalog()], [SECOND])
            state.merge_catalog([(FIRST, "已重新导入")])
            self.assertEqual(len(state.catalog()), 2)
