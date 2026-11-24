import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "prototype"))
from core import DomainError, State, status_snapshot
from login_backup import FORMAT, read_file, writer_lock
from profiles import Library, capture, local_candidates, switch, write_new, refresh_one, refresh_many

A, B, C = "first@example.test", "studio@example.test", "third@example.test"


def sample(email, generation=1):
    return {"format": FORMAT, "email": email, "windows": {"persist": 2, "comment": None, "user": "fixture",
            "data": json.dumps({"token": {"refresh_token": f"synthetic-{email}-{generation}"},
                                "fixture_email": email, "generation": generation})}}


class Slot:
    def __init__(self, email=None):
        self.value = sample(email)["windows"] if email else None
        self.puts = []

    def get(self):
        return self.value

    def put(self, item):
        self.puts.append(item)
        self.value = item

    def clear_if_unchanged(self, item):
        if self.value != item:
            return False
        self.value = None
        return True

    def observe(self):
        if self.value is None:
            raise DomainError("agy_sign_in_required", "Fixture signed out")
        email = json.loads(self.value["data"])["fixture_email"]
        return {"email": email, "quota_ready": True,
                "snapshot": status_snapshot({"product": "antigravity", "quota": {
                    "gemini-weekly": {"remaining_fraction": .78}}})}


class ProfileTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.state = State(self.root)
        self.lib, self.slot = Library(self.state), Slot(A)
        # No actual OS login or user writer lock in offline tests.
        lockdir = patch("login_backup.folder", return_value=self.root / "backups")
        lockdir.start()
        self.addCleanup(lockdir.stop)
        interval = patch("profiles.QueryInterval")
        interval.start()
        self.addCleanup(interval.stop)
        self.lib.save(sample(B), imported=True)

    def observed(self, email, quota=True):
        return {"email": email, "quota_ready": quota, "snapshot": status_snapshot({"product": "antigravity",
                "quota": {"g": {"remaining_fraction": .42}} if quota else {}})}

    def test_isolated_refresh_atomically_saves_new_version_without_changing_default(self):
        self.state.record_default(self.observed(A))
        self.state.rename_account(B, "工作账号")
        before = self.state.accounts()["last_default_observation"]
        with patch("profiles.query_profile", return_value=(self.observed(B), sample(B, 2))):
            result = refresh_one(self.lib, B)
        self.assertTrue(result["profile_updated"])
        self.assertEqual(self.lib.load(B), sample(B, 2))
        self.assertEqual(self.lib.load(B, previous=True), sample(B))
        self.assertEqual(self.state.accounts()["last_default_observation"], before)
        row = next(r for r in self.state.accounts()["accounts"] if r["email"] == B)
        self.assertEqual(row["alias"], "工作账号")
        self.assertEqual(row["snapshot"]["quota"]["g"]["remaining_fraction"], .42)
        with patch("profiles.query_profile", return_value=(self.observed(B), sample(B, 2))):
            self.assertFalse(refresh_one(self.lib, B)["profile_updated"])
        self.assertEqual(self.lib.load(B, previous=True), sample(B))

    def test_isolated_late_results_never_overwrite_updated_forgotten_or_removed_account(self):
        for change, code in ((lambda: self.lib.save(sample(B, 3)), "profile_changed"),
                             (lambda: self.lib.forget(B), "profile_changed"),
                             (lambda: self.state.remove_account(B), "account_missing")):
            with self.subTest(code=code):
                if B not in {a["email"] for a in self.state.catalog()}:
                    self.state.add_account(B, "工作")
                self.lib.save(sample(B))
                def query(*_):
                    change()
                    return self.observed(B), sample(B, 2)
                with patch("profiles.query_profile", side_effect=query), self.assertRaises(DomainError) as e:
                    refresh_one(self.lib, B)
                self.assertEqual(e.exception.code, code)
                if B in self.lib.options()[2]:
                    self.assertNotEqual(self.lib.load(B), sample(B, 2))

    def test_wrong_identity_and_transaction_failure_do_not_publish_credentials_or_quota(self):
        with patch("profiles.query_profile", return_value=(self.observed(A), sample(B, 2))), self.assertRaises(DomainError):
            refresh_one(self.lib, B)
        with patch("profiles.query_profile", return_value=(self.observed(B), sample(B, 2))), \
                patch.object(self.state, "_record_quota", side_effect=OSError), self.assertRaises(OSError):
            refresh_one(self.lib, B)
        self.assertEqual(self.lib.load(B), sample(B))
        self.assertEqual(len(list(self.lib.directory.glob("*.json"))), 1)
        self.assertIsNone(self.state.accounts()["accounts"][0]["snapshot"])

    def test_quota_failure_retains_history_but_saves_verified_renewed_login(self):
        self.state.record_default(self.observed(B))
        before = self.state.accounts()
        with patch("profiles.query_profile", return_value=(self.observed(B, False) | {"quota_error":"usage_network"}, sample(B, 2))):
            report = refresh_many(self.lib, [B])
        self.assertEqual(report["failed"], 1)
        self.assertEqual(report["results"][0]["error"], "usage_network")
        self.assertEqual(self.lib.load(B), sample(B, 2))
        self.assertEqual(self.state.accounts(), before)

    def test_account_verification_link_is_ui_only_not_cli_report_or_history(self):
        from app import execute, parser
        url = "https://accounts.google.com/v3/signin/continue?fixture=account-verification"
        result = self.observed(B, False) | {"quota_error":"usage_verification_required", "verification_url":url}
        callbacks = []
        with patch("profiles.query_profile", return_value=(result, sample(B))):
            report = refresh_many(self.lib, [B], on_result=callbacks.append)
            output = execute(parser().parse_args(["--state-dir", str(self.root), "refresh-usage", "--email", B]))
        self.assertEqual(callbacks[0]["verification_url"], url)
        self.assertEqual(report["results"][0]["error"], "usage_verification_required")
        self.assertNotIn("verification_url", output)
        self.assertNotIn(url, json.dumps(report))
        self.assertNotIn(url, self.state.path.read_bytes().decode("latin1"))

    def test_batch_partial_success_missing_profile_and_stop_between_accounts(self):
        from threading import Event
        self.lib.save(sample(A))
        self.state.add_account(C, "无档案")
        def query(payload, agy):
            if payload["email"] == A:
                raise DomainError("usage_timeout", "fixture")
            return self.observed(B), sample(B)
        with patch("profiles.query_profile", side_effect=query):
            report = refresh_many(self.lib, [A, B, C])
        self.assertEqual((report["updated"], report["failed"], report["skipped"]), (1, 1, 1))
        self.assertNotIn("synthetic", json.dumps(report))
        cancel = Event()
        with patch("profiles.query_profile", side_effect=query) as q:
            report = refresh_many(self.lib, [B, A], cancel=cancel, on_result=lambda _:cancel.set())
        self.assertTrue(report["cancelled"])
        self.assertEqual(q.call_count, 1)

    def test_public_cli_independent_refresh_does_not_touch_windows_adapter(self):
        from app import execute, parser
        with patch("profiles.query_profile", return_value=(self.observed(B), sample(B))), \
                patch("login_backup.AgySlot") as slot:
            args = ["--state-dir", str(self.root), "refresh-usage"]
            self.assertEqual(execute(parser().parse_args(args+["--email", B]))["email"], B)
            self.assertEqual(execute(parser().parse_args(args+["--all"]))["updated"], 1)
        slot.assert_not_called()

    def test_empty_cli_email_never_falls_back_to_default(self):
        from app import execute, parser
        with patch("app.query_default") as default, self.assertRaises(DomainError):
            execute(parser().parse_args(["--state-dir", str(self.root), "refresh-usage", "--email", ""]))
        default.assert_not_called()

    def test_new_login_cannot_overwrite_a_profile_created_while_authorizing(self):
        with self.assertRaises(DomainError) as error:
            self.lib.save(sample(B, 2), expected_absent=True)
        self.assertEqual(error.exception.code, "profile_changed")
        self.assertEqual(self.lib.load(B), sample(B))

    def test_roundtrip_across_restarts(self):
        self.assertEqual(switch(self.lib, B, A, self.slot, self.slot.observe)["email"], B)
        self.assertEqual(switch(Library(State(self.root)), A, B, self.slot, self.slot.observe)["email"], A)
        self.assertEqual(len(self.slot.puts), 2)
        self.assertEqual(self.lib.options()[1], A)
        self.assertEqual(self.lib.load(A), sample(A))

    def test_concurrent_refresh_during_json_save_does_not_publish_stale_profile(self):
        self.lib.save(sample(A))
        self.slot.value = sample(A, 2)["windows"]
        def competing_write(path, doc):
            write_new(path, doc)
            self.slot.value = sample(C)["windows"]
        with patch("profiles.write_new", side_effect=competing_write), self.assertRaises(DomainError):
            self.lib.save(sample(A, 2), source_slot=self.slot)
        self.assertEqual(self.lib.load(A), sample(A))
        self.assertEqual(len(list(self.lib.directory.glob("*.json"))), 2)

    def test_conflict_during_capture_no_write(self):
        def changed():
            o = self.slot.observe()
            self.slot.value = sample(C)["windows"]
            return o
        with self.assertRaisesRegex(DomainError, "changed"):
            switch(self.lib, B, A, self.slot, changed)
        self.assertFalse(self.slot.puts)
        self.assertNotIn(A, self.lib.options()[2])

    def test_rollback_if_ours_but_never_clobber_external_change(self):
        def mismatch():
            obs = self.slot.observe()
            return obs if obs["email"] == A else obs | {"email": C}
        with self.assertRaises(DomainError) as e:
            switch(self.lib, B, A, self.slot, mismatch)
        self.assertEqual(e.exception.code, "switch_reverted")
        self.assertEqual(self.slot.observe()["email"], A)
        def interloper():
            if self.slot.value == sample(B)["windows"]:
                self.slot.value = sample(C)["windows"]
            return self.slot.observe()
        with self.assertRaises(DomainError) as e:
            switch(self.lib, B, A, self.slot, interloper)
        self.assertEqual(e.exception.code, "switch_unverified")
        self.assertEqual(self.slot.observe()["email"], C)

    def test_empty_only_guard_and_official_renewal(self):
        with self.assertRaisesRegex(DomainError, "confirmed state"):
            switch(self.lib, B, None, self.slot, self.slot.observe)
        self.slot.value = None
        def renewal():
            self.slot.value = sample(B, 2)["windows"]
            return self.slot.observe()
        self.assertEqual(switch(self.lib, B, None, self.slot, renewal)["email"], B)
        self.assertEqual(self.lib.load(B), sample(B, 2))
        self.assertEqual(self.lib.load(B, previous=True), sample(B))

    def test_bad_import_to_empty_slot_is_undone(self):
        self.slot.value = None
        with self.assertRaises(DomainError) as e:
            switch(self.lib, B, None, self.slot, lambda: self.slot.observe() | {"email": C})
        self.assertEqual(e.exception.code, "switch_empty_restored")
        self.assertIsNone(self.slot.get())

    def test_partial_quota_is_not_failed_login(self):
        result = switch(self.lib, B, A, self.slot, lambda: self.slot.observe() | {"quota_ready": False})
        self.assertFalse(result["quota_ready"])
        self.assertEqual(self.slot.observe()["email"], B)

    def test_auto_saves_only_registered_stable_identity_and_two_versions(self):
        p = sample(A)
        self.assertFalse(self.lib.save(p, auto=True))
        self.lib.setting("auto", "on")
        self.assertFalse(self.lib.save(p, auto=True))
        obs, live = capture(self.slot, self.slot.observe, A)
        self.state.record_default(obs)
        self.assertTrue(self.lib.save(live, auto=True))
        self.assertFalse(self.lib.save(live, auto=True))
        self.lib.save(sample(A, 2), auto=True)
        self.lib.save(sample(A, 3), auto=True)
        self.assertEqual(self.lib.load(A, previous=True), sample(A, 2))
        self.assertEqual(len(list(self.lib.directory.glob("*.json"))), 3)  # A x2 and B
        self.lib.forget(A)
        self.assertFalse(self.lib.save(live, auto=True))
        self.assertNotIn(A, self.lib.options()[2])
        self.assertIn(A, [r["email"] for r in self.state.catalog()])

    def test_import_preview_and_export_never_overwrite(self):
        d = self.root
        write_new(d / "20261123T020000Z-0123456789.json", sample(A, 2))
        write_new(d / "20261123T010000Z-0123456789.json", sample(A))
        (d / "20261123T030000Z-0123456789.json").write_text("broken", encoding="utf8")
        docs, skipped = local_candidates(d)
        self.assertEqual((docs, skipped), ({A:sample(A, 2)}, 1))
        self.assertFalse(self.lib.save(sample(B), imported=True))
        with self.assertRaisesRegex(DomainError, "already exists"):
            self.lib.save(sample(B, 2), imported=True)
        out = d / "copy.json"
        self.lib.export(B, out)
        self.assertEqual(read_file(out), sample(B))
        with self.assertRaisesRegex(DomainError, "overwritten"):
            self.lib.export(B, out)

    def test_public_cli_profile_commands(self):
        from app import execute, parser
        def command(*args):
            return execute(parser().parse_args(["--state-dir", str(self.root), *args]))
        with patch("login_backup.AgySlot", return_value=self.slot), patch("app.query_default",
                side_effect=lambda _: self.slot.observe()):
            self.assertEqual(command("profile-save", "--expect-email", A)["email"], A)
            out = self.root / "a.json"
            self.assertEqual(command("profile-export", A, str(out)), {"file": str(out)})
            self.assertEqual(command("profile-import", str(out)), {"email": A, "added": False})
            self.assertEqual(command("profile-list"), {"profiles": [A, B]})
            self.assertEqual(command("profile-switch", B, "--from-account", A),
                             {"email": B, "identity_verified": True, "quota_ready": True})
            with self.assertRaises(DomainError):
                command("profile-switch", A, "--from-empty")
            self.assertEqual(command("profile-switch", A, "--from-account", B)["email"], A)
        legacy = self.root / "catalog.json"
        command("account-export", str(legacy))
        self.assertTrue(all(set(entry) == {"email", "alias"} for entry in json.loads(
            legacy.read_text("utf8"))["accounts"]))

    def test_global_writer_gate_prevents_concurrent_switch(self):
        with writer_lock(), self.assertRaisesRegex(DomainError, "in progress"):
            switch(self.lib, B, A, self.slot, self.slot.observe)
        self.assertFalse(self.slot.puts)
