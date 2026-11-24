import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "prototype"))
from core import DomainError
from login_backup import AgySlot, backup, check_current, restore


class LoginBackupTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.dir = Path(self.temp.name)
        self.item = {"data": json.dumps({"token": {"refresh_token": "synthetic-fixture"}}),
                     "persist": 2, "user": "antigravity", "comment": None}
        self.slot = Mock()
        self.slot.get.return_value = self.item
        self.observe = lambda: {"email": "user@example.test", "quota_ready": True, "snapshot": {"quota": {"one": {}}}}

    def test_backup_restore_and_business_readback(self):
        _, path = backup(self.dir, self.slot, self.observe)
        self.slot.get.side_effect = [None, self.item]
        self.assertEqual(restore(path, self.slot, self.observe), ("user@example.test", 1))
        self.slot.put.assert_called_once_with(self.item)

    def test_no_backup_if_changed_or_unknown_format(self):
        self.slot.get.side_effect = [self.item, None]
        with self.assertRaisesRegex(DomainError, "changed"):
            backup(self.dir, self.slot, self.observe)
        self.assertFalse(list(self.dir.iterdir()))
        self.slot.get.side_effect = None
        self.slot.get.return_value = dict(self.item, data="{}")
        with self.assertRaises(DomainError):
            backup(self.dir, self.slot, self.observe)
        self.assertFalse(list(self.dir.iterdir()))

    def test_never_replace_live_login_or_claim_unconfirmed_identity(self):
        _, path = backup(self.dir, self.slot, self.observe)
        self.slot.get.return_value = dict(self.item, comment="changed")
        with self.assertRaisesRegex(DomainError, "occupied"):
            restore(path, self.slot, self.observe)
        self.slot.put.assert_not_called()
        self.slot.get.return_value = self.item
        with self.assertRaisesRegex(DomainError, "confirm"):
            restore(path, self.slot, lambda: self.observe() | {"email": "other@example.test"})
        self.assertTrue(path.exists())

    def test_expected_account_and_nondestructive_preflight(self):
        with self.assertRaises(DomainError):
            backup(self.dir, self.slot, self.observe, expected="other@example.test")
        self.assertFalse(list(self.dir.iterdir()))
        _, path = backup(self.dir, self.slot, self.observe, expected="user@example.test")
        self.assertEqual(check_current(path, self.slot, self.observe), "user@example.test")
        self.slot.get.return_value = None
        with self.assertRaises(DomainError):
            check_current(path, self.slot, self.observe)
        self.slot.put.assert_not_called()

    @unittest.skipUnless(sys.platform == "win32", "Windows credential ABI")
    def test_native_restore_writes_the_exact_utf8_bytes(self):
        import ctypes
        text = '{"fixture":"本机"}'
        def capture(pointer, flags):
            record = ctypes.cast(pointer, write.argtypes[0]).contents
            self.assertEqual(record.TargetName, "gemini:antigravity")
            self.assertEqual(record.Type, 1)
            self.assertEqual(record.Persist, self.item["persist"])
            self.assertEqual(record.UserName, self.item["user"])
            self.assertEqual(record.CredentialBlobSize, len(text.encode("utf8")))
            self.assertEqual(ctypes.string_at(record.CredentialBlob, record.CredentialBlobSize),
                             text.encode("utf8"))
            return True
        write = Mock(side_effect=capture)
        slot = object.__new__(AgySlot)
        slot.api = Mock(CRED_TYPE_GENERIC=1)
        with patch("ctypes.WinDLL", return_value=Mock(CredWriteW=write)):
            slot.put(dict(self.item, data=text))
        write.assert_called_once()
