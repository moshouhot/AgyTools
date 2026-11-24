"""Batch 3 verification: SingleInstance, QuotaAlertTracker, geometry clamping, official updater, Update & Settings pages."""

import io
import sys
import tempfile
import threading
import tkinter as tk
import unittest
from pathlib import Path
from unittest.mock import patch

PROTOTYPE = Path(__file__).resolve().parents[1] / "prototype"
sys.path.insert(0, str(PROTOTYPE))

from core import DomainError, State
from desktop_host import QuotaAlertTracker, SingleInstance, clamp_geometry
from gui import Window
from updater import last_update_record, run_official_update, update_lock


class _FakeUpdateProc:
    def __init__(self, rc=0, text=b"update ok\n"):
        self.rc = rc
        self.stdout = io.BytesIO(text)

    def poll(self):
        return self.rc

    def terminate(self):
        self.rc = -15

    def wait(self, timeout=None):
        return self.rc

    kill = terminate


class Batch3Tests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="AgyTools-b3-")
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)

    @unittest.skipUnless(sys.platform == "win32", "Windows Named Mutex/Event")
    def test_single_instance_mutex_and_activation_signal(self):
        primary = SingleInstance(self.root)
        self.addCleanup(primary.close)
        self.assertTrue(primary.is_primary)

        activated = threading.Event()
        primary.start_listening(activated.set)

        secondary = SingleInstance(self.root)
        self.addCleanup(secondary.close)
        self.assertFalse(secondary.is_primary)
        self.assertTrue(secondary.signal_existing())
        self.assertTrue(activated.wait(2.0))

    def test_quota_alert_tracker_depletion_recovery_and_no_spam(self):
        tracker = QuotaAlertTracker()
        snap = lambda frac: {"quota": {"gemini-5h": {"remaining_fraction": frac}}}
        tracker.seed_snapshot("a@example.test", snap(0.5))
        # Same value -> no alert
        self.assertEqual(tracker.evaluate_snapshot("a@example.test", snap(0.5)), [])
        # Decrease but > 0 -> no alert
        self.assertEqual(tracker.evaluate_snapshot("a@example.test", snap(0.2)), [])
        # Hit 0% -> depleted alert
        t1 = tracker.evaluate_snapshot("a@example.test", snap(0.0))
        self.assertEqual(len(t1), 1)
        self.assertTrue(t1[0].is_depleted and not t1[0].is_increased)
        # Still 0% -> no repeat alert
        self.assertEqual(tracker.evaluate_snapshot("a@example.test", snap(0.0)), [])
        # Reset/recovered -> increased alert
        t2 = tracker.evaluate_snapshot("a@example.test", snap(1.0))
        self.assertEqual(len(t2), 1)
        self.assertTrue(t2[0].is_increased and not t2[0].is_depleted)

    def test_clamp_geometry_recovers_offscreen_windows(self):
        self.assertEqual(clamp_geometry("940x680+100+50", 1920, 1080), "940x680+100+50")
        recovered = clamp_geometry("940x680+4000+-500", 1920, 1080)
        self.assertIsNotNone(recovered)
        self.assertTrue(recovered.startswith("940x680+"))
        x, y = (int(v) for v in recovered.split("+")[1:])
        self.assertTrue(0 <= x < 1920 and 0 <= y < 1080)
        self.assertIsNone(clamp_geometry("invalid", 1920, 1080))

    def test_official_updater_statuses_and_mutex(self):
        state = State(self.root / "state")
        exe = self.root / "agy.exe"
        exe.touch()

        # Running processes -> busy without launching update
        with patch("updater.probe", return_value={"path": str(exe), "version": "1.5.14"}), \
                patch("updater.list_running_agy_processes", return_value=[{"pid": 4321}]), \
                patch("updater.subprocess.Popen") as popen:
            rec = run_official_update(str(exe), state)
            self.assertEqual(rec["status"], "busy")
            self.assertEqual(rec["running_pids"], [4321])
            popen.assert_not_called()

        # Updated: 1.5.14 -> 1.5.15
        with patch("updater.probe", side_effect=[
            {"path": str(exe), "version": "1.5.14"},
            {"path": str(exe), "version": "1.5.15"},
        ]), patch("updater.list_running_agy_processes", return_value=[]), \
                patch("updater.subprocess.Popen", return_value=_FakeUpdateProc(0, b"upgraded to 1.5.15")):
            rec = run_official_update(str(exe), state)
            self.assertEqual(rec["status"], "updated")
            self.assertEqual((rec["before"], rec["after"]), ("1.5.14", "1.5.15"))
            self.assertEqual(last_update_record(state)["status"], "updated")

        # Unchanged
        with patch("updater.probe", return_value={"path": str(exe), "version": "1.5.15"}), \
                patch("updater.list_running_agy_processes", return_value=[]), \
                patch("updater.subprocess.Popen", return_value=_FakeUpdateProc(0, b"already up to date")):
            self.assertEqual(run_official_update(str(exe), state)["status"], "unchanged")

        # Failed
        with patch("updater.probe", return_value={"path": str(exe), "version": "1.5.15"}), \
                patch("updater.list_running_agy_processes", return_value=[]), \
                patch("updater.subprocess.Popen", return_value=_FakeUpdateProc(1, b"network error")):
            self.assertEqual(run_official_update(str(exe), state)["status"], "failed")

        # Lock exclusion
        with update_lock(state.path.parent):
            with self.assertRaises(DomainError) as err:
                run_official_update(str(exe), state)
            self.assertEqual(err.exception.code, "update_busy")

    def test_update_and_settings_pages_render_and_persist_preferences(self):
        state = State(self.root / "ui")
        root = tk.Tk()
        try:
            with patch("gui.QueryInterval"), patch("gui.query_default", side_effect=DomainError("agy_sign_in_required", "none")):
                ui = Window(root, state)
                ui.show(1)
                root.update()
                self.assertEqual(ui.page, 1)
                ui.show(3)
                root.update()
                self.assertEqual(ui.page, 3)
                ui.set_minimize_to_tray(True)
                ui.set_auto_refresh(False)
                ui.set_auto_refresh_minutes(10)
                ui.set_order_mode("current_first")
                self.assertEqual(state.get_setting("minimize_to_tray"), "on")
                self.assertEqual(state.get_setting("auto_refresh"), "off")
                self.assertEqual(state.get_setting("auto_refresh_minutes"), "10")
                self.assertEqual(state.get_setting("order_mode"), "current_first")
        finally:
            for timer in root.tk.call("after", "info"):
                root.after_cancel(timer)
            root.destroy()


if __name__ == "__main__":
    unittest.main()
