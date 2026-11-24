"""Account usability: check the local catalog, timing and CLI preference contracts."""

import json
import sys
import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "prototype"))
from account_transfer import export_catalog, read_catalog
from app import execute
from core import DomainError, State
from gui import Window, relative_time
from live import save_cli, selected_cli


class Usability(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.path = Path(folder.name)
        self.state = State(self.path)
        self.email = "test@example.test"
        self.state.add_account(self.email, "原有别名")

    def test_import_preview_is_readonly_and_uses_reviewed_data(self):
        source = self.path / "catalog.json"
        export_catalog(self.state, source)
        view = read_catalog(source)
        source.write_text("{}", encoding="utf8")
        other = State(self.path / "other")
        self.assertEqual(other.catalog(), [])
        self.assertEqual(other.merge_catalog(view)["added"], 1)
        self.assertEqual(self.state.merge_catalog(view)["skipped_existing"], 1)

    def test_replacement_failure_preserves_original(self):
        target = self.path / "existing.json"
        target.write_bytes(b"existing")
        with patch("account_transfer.os.replace", side_effect=PermissionError):
            with self.assertRaises(DomainError):
                export_catalog(self.state, target, replace=True)
        self.assertEqual(target.read_bytes(), b"existing")
        with self.assertRaises(DomainError):
            export_catalog(self.state, target)
        export_catalog(self.state, target, replace=True)
        self.assertEqual(json.loads(target.read_text(encoding="utf8"))["accounts"], self.state.catalog())

    def test_undo_restores_snapshot_without_overwriting_readded_account(self):
        self.state.capture_status({"product": "antigravity", "email": self.email,
                                   "quota": {"g": {"remaining_fraction": 0}}})
        before = self.state.accounts()["accounts"]
        item = self.state.remove_account(self.email, for_undo=True)
        self.state.restore_removed(item)
        self.assertEqual(before, self.state.accounts()["accounts"])
        self.assertIsNone(self.state.accounts()["last_observed_email"])
        item = self.state.remove_account(self.email, for_undo=True)
        self.state.add_account(self.email, "新别名")
        with self.assertRaises(DomainError):
            self.state.restore_removed(item)
        self.assertEqual(self.state.catalog()[0]["alias"], "新别名")

    def test_selected_executable_and_explicit_cli_override(self):
        exe = self.path / "agy.exe"
        exe.touch()
        save_cli(self.path, exe)
        self.assertEqual(selected_cli(self.path), str(exe))
        with patch("app.probe") as probe:
            args = SimpleNamespace(command="probe", agy=None, state_dir=self.path)
            execute(args)
            probe.assert_called_with(str(exe))
            args.agy = str(self.path / "other" / "agy.exe")
            execute(args)
            probe.assert_called_with(args.agy)
        save_cli(self.path, None)
        self.assertIsNone(selected_cli(self.path))

    def test_refresh_visibility_focus_and_failure_deadline(self):
        ui = SimpleNamespace(last_check=10, next_check=310, pending_account=None, refresh_pending=False,
                             verify_goal=None, was_active=False, failures=0)
        due = lambda now, visible, focus: Window.auto_due(ui, now, visible, focus)
        self.assertFalse(due(69, True, True))
        self.assertTrue(due(70, True, True))
        self.assertFalse(due(310, False, True))
        ui.failures, ui.next_check = 1, 170
        self.assertFalse(due(169, True, True))
        self.assertTrue(due(170, True, False))
        ui.verify_goal = ("target@example.test", "switch")
        self.assertFalse(due(9999, True, True))

    def test_relative_time_preserves_missing_and_elapsed_reset(self):
        now = datetime(2026, 11, 23, tzinfo=timezone.utc)
        self.assertEqual(relative_time(None, reset=True), "重置时间未知")
        self.assertEqual(relative_time(now.isoformat(), reset=True, now=now), "已到重置时间")
        self.assertEqual(relative_time((now + timedelta(hours=2)).isoformat(), reset=True, now=now), "约 2 小时后重置")
        self.assertEqual(relative_time((now - timedelta(minutes=5)).isoformat(), now=now), "5 分钟前更新")
