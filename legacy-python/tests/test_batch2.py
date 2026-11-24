"""Batch 2 verification: DPAPI-protected managed profiles, durable switch recovery, and zip bundles."""

import json
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest.mock import patch

PROTOTYPE = Path(__file__).resolve().parents[1] / "prototype"
sys.path.insert(0, str(PROTOTYPE))

from account_transfer import export_bundle, import_bundle, inspect_bundle
from core import DomainError, State, status_snapshot
from login_backup import read_file
from profiles import (
    DPAPI_FORMAT,
    Library,
    abandon_recovery,
    inspect_recovery,
    restore_recovery,
    switch,
    write_new,
)
from test_profiles import A, B, C, Slot, sample


class Batch2Tests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="AgyTools-b2-")
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.state = State(self.root / "state")
        self.lib = Library(self.state)
        self.lock_patch = patch("login_backup.folder", return_value=self.root / "backups")
        self.lock_patch.start()
        self.addCleanup(self.lock_patch.stop)

    @unittest.skipUnless(sys.platform == "win32", "Windows DPAPI")
    def test_managed_profiles_are_dpapi_encrypted_and_export_stays_portable(self):
        self.lib.save(sample(A), imported=True)
        self.assertTrue(self.lib.is_protected_on_disk(A))
        files = list(self.lib.directory.glob("*.json"))
        self.assertEqual(len(files), 1)
        raw_text = files[0].read_text(encoding="utf-8")
        self.assertNotIn("synthetic-first@example.test", raw_text)
        self.assertEqual(json.loads(raw_text)["format"], DPAPI_FORMAT)
        # Transparent load works
        self.assertEqual(self.lib.load(A), sample(A))
        # Explicit export remains portable plaintext JSON
        exported = self.root / "exported.json"
        self.lib.export(A, exported)
        self.assertEqual(read_file(exported), sample(A))

    @unittest.skipUnless(sys.platform == "win32", "Windows DPAPI")
    def test_legacy_plaintext_managed_profile_loads_and_migrates_to_dpapi(self):
        self.lib.directory.mkdir(parents=True, exist_ok=True)
        ident = "0123456789abcdef0123456789abcdef"
        legacy_file = self.lib.directory / f"{ident}.json"
        write_new(legacy_file, sample(A))
        self.state.add_account(A, "Legacy")
        with self.state.connect() as db:
            db.execute("INSERT INTO login_profiles VALUES (?,?,?)", (A, ident, None))
        self.assertFalse(self.lib.is_protected_on_disk(A))
        self.assertEqual(self.lib.load(A), sample(A))
        res = self.lib.migrate_plaintext_profiles()
        self.assertEqual(res["upgraded"], 1)
        self.assertTrue(self.lib.is_protected_on_disk(A))
        self.assertFalse(legacy_file.exists())
        self.assertEqual(self.lib.load(A), sample(A))

    def test_durable_switch_recovery_blocks_until_restored_or_abandoned(self):
        self.lib.save(sample(B), imported=True)
        slot = Slot(A)

        # Simulate verification failure AND failed rollback -> leaves recovery transaction on disk
        calls = {"n": 0}
        def broken_observe():
            calls["n"] += 1
            if calls["n"] == 1:
                return slot.observe()  # capture A succeeds
            # During verify of B, simulate unverified error and rollback verification failure
            raise DomainError("usage_timeout", "simulated crash/timeout")

        with self.assertRaises(DomainError) as err:
            switch(self.lib, B, A, slot, broken_observe)
        self.assertEqual(err.exception.code, "switch_unverified")

        notice = inspect_recovery(self.lib, slot)
        self.assertIsNotNone(notice)
        self.assertEqual(notice["previous_email"], A)
        self.assertEqual(notice["target_email"], B)
        self.assertTrue(notice["can_restore"])

        # Further switches are blocked while recovery is pending
        with self.assertRaises(DomainError) as blocked:
            switch(self.lib, B, A, slot, slot.observe)
        self.assertEqual(blocked.exception.code, "switch_recovery_pending")

        # Restore pre-switch account cleanly and unlock
        obs = restore_recovery(self.lib, notice["id"], slot, slot.observe)
        self.assertEqual(obs["email"], A)
        self.assertIsNone(inspect_recovery(self.lib, slot))
        self.assertTrue((self.lib.recovery_dir / "abandoned" / notice["id"]).is_dir())

        # Also test abandon flow when recovery marker is manually present
        self.lib.recovery_dir.mkdir(parents=True, exist_ok=True)
        marker = self.lib.recovery_dir / "switch-manual-test.json"
        marker.write_text(json.dumps({
            "version": 1, "id": "switch-manual-test",
            "previous_email": A, "target_email": B,
            "previous_present": False, "previous_fingerprint": None,
            "target_fingerprint": "deadbeef", "backup_file": None,
        }), encoding="utf-8")
        self.assertIsNotNone(inspect_recovery(self.lib))
        abandon_recovery(self.lib, "switch-manual-test")
        self.assertIsNone(inspect_recovery(self.lib))

    def test_zip_bundle_export_inspect_import_and_zip_slip_guard(self):
        self.lib.save(sample(A), imported=True)
        self.lib.save(sample(B), imported=True)
        self.state.rename_account(A, "主账号")
        self.state.record_default({
            "email": A,
            "quota_ready": True,
            "snapshot": status_snapshot({"product": "antigravity", "quota": {"gemini-weekly": {"remaining_fraction": 0.85}}}),
        })
        bundle = self.root / "backup.zip"
        exp = export_bundle(self.state, self.lib, bundle, include_profiles=True, include_snapshots=True)
        self.assertEqual((exp["accounts"], exp["profiles"], exp["snapshots"]), (2, 2, 1))

        preview = inspect_bundle(bundle)
        self.assertEqual(preview["accounts"], 2)
        self.assertEqual(preview["profiles"], 2)
        self.assertEqual(preview["snapshots"], 1)

        # Import into clean library without profiles first
        dest_state = State(self.root / "dest1")
        dest_lib = Library(dest_state)
        r1 = import_bundle(dest_state, dest_lib, bundle, import_profiles=False)
        self.assertEqual(r1["accounts_added"], 2)
        self.assertEqual(r1["snapshots_imported"], 1)
        self.assertEqual(r1["profiles_added"], 0)
        self.assertEqual(dest_lib.options()[2], {})

        # Import with profiles into second clean library
        dest2_state = State(self.root / "dest2")
        dest2_lib = Library(dest2_state)
        r2 = import_bundle(dest2_state, dest2_lib, bundle, import_profiles=True)
        self.assertEqual(r2["profiles_added"], 2)
        self.assertEqual(dest2_lib.load(A), sample(A))
        self.assertEqual(dest2_lib.load(B), sample(B))

        # Zip-slip malicious archive must be rejected before any write
        evil = self.root / "evil.zip"
        with zipfile.ZipFile(evil, "w") as zf:
            zf.writestr("../escape.txt", "bad")
        with self.assertRaises(DomainError) as err:
            inspect_bundle(evil)
        self.assertEqual(err.exception.code, "invalid_bundle")


if __name__ == "__main__":
    unittest.main()
