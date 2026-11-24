"""Eligibility notices give actionable AGY guidance without repeated modal dialogs."""
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "prototype"))
from gui import Window


class EligibilityNoticeTests(unittest.TestCase):
    def test_account_reason_guidance_parent_and_duplicate_suppression(self):
        ui = SimpleNamespace(root=object(), eligibility_notices=set())
        parent = object()
        with patch("gui.messagebox.showwarning") as warning:
            for _ in range(2):
                Window.warn_account_eligibility(ui, "first@example.test", "usage_verification_required", parent)
            warning.assert_called_once()
            title, text = warning.call_args.args
            self.assertEqual(title, "账号需要在 AGY 中处理")
            self.assertIn("first@example.test", text)
            self.assertIn("原因：", text)
            self.assertIn("请先通过 AGY 正常登录一次", text)
            self.assertIn("完成官方提示", text)
            self.assertIs(warning.call_args.kwargs["parent"], parent)
            Window.warn_account_eligibility(ui, "second@example.test", "usage_ineligible")
            self.assertEqual(warning.call_count, 2)
            self.assertIn("使用资格检查未通过", warning.call_args.args[1])

    def test_transient_errors_do_not_popup_and_success_rearms_notice(self):
        ui = SimpleNamespace(root=object(), eligibility_notices=set())
        with patch("gui.messagebox.showwarning") as warning:
            Window.warn_account_eligibility(ui, "first@example.test", "usage_network")
            warning.assert_not_called()
            Window.warn_account_eligibility(ui, "first@example.test", "usage_verification_required")
            Window.warn_account_eligibility(ui, "first@example.test", None)
            Window.warn_account_eligibility(ui, "first@example.test", "usage_verification_required")
            self.assertEqual(warning.call_count, 2)
