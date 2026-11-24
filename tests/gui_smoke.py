"""Exercise the actual startup and Tk widgets using isolated test records."""

import argparse
import ctypes
import os
import tempfile
import tkinter as tk
from tkinter import ttk
from ctypes import wintypes
from pathlib import Path
from types import SimpleNamespace
from time import monotonic, sleep
from unittest.mock import patch
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "prototype"))

from app import main as app_main
from core import VERSION, DomainError, State, status_snapshot
from gui import Window
from live import running_process_stamp


def screenshot(root, output):
    """Render this window only; never capture the desktop behind it."""
    import struct
    from PIL import Image

    root.update_idletasks()

    api, gdi = ctypes.windll.user32, ctypes.windll.gdi32
    handle = ctypes.c_void_p
    api.GetAncestor.argtypes = (wintypes.HWND, wintypes.UINT)
    api.GetAncestor.restype = wintypes.HWND
    api.GetClientRect.argtypes = (wintypes.HWND, ctypes.POINTER(wintypes.RECT))
    api.GetDC.argtypes = (wintypes.HWND,)
    api.GetDC.restype = handle
    api.ReleaseDC.argtypes = (wintypes.HWND, handle)
    api.PrintWindow.argtypes = (wintypes.HWND, handle, wintypes.UINT)
    gdi.CreateCompatibleDC.argtypes = (handle,)
    gdi.CreateCompatibleDC.restype = handle
    gdi.CreateCompatibleBitmap.argtypes = (handle, ctypes.c_int, ctypes.c_int)
    gdi.CreateCompatibleBitmap.restype = handle
    gdi.SelectObject.argtypes = (handle, handle)
    gdi.SelectObject.restype = handle
    gdi.DeleteObject.argtypes = (handle,)
    gdi.DeleteDC.argtypes = (handle,)
    gdi.GetDIBits.argtypes = (handle, handle, ctypes.c_uint, ctypes.c_uint, handle, handle, ctypes.c_uint)

    hwnd = api.GetAncestor(root.winfo_id(), 2)
    rect = wintypes.RECT()
    if not hwnd or not api.GetClientRect(hwnd, ctypes.byref(rect)):
        raise RuntimeError("Could not resolve the test window.")
    width, height = rect.right, rect.bottom
    dc = api.GetDC(hwnd)
    memory = bitmap = None
    try:
        memory = gdi.CreateCompatibleDC(dc)
        bitmap = gdi.CreateCompatibleBitmap(dc, width, height)
        if not dc or not memory or not bitmap:
            raise RuntimeError("Could not allocate the window render target.")
        previous = gdi.SelectObject(memory, bitmap)
        try:
            if not api.PrintWindow(hwnd, memory, 1):
                raise RuntimeError("Could not render the test window.")
        finally:
            gdi.SelectObject(memory, previous)
        info = ctypes.create_string_buffer(struct.pack("<IiiHHIIiiII", 40, width, -height, 1, 32, 0, 0, 0, 0, 0, 0))
        pixels = ctypes.create_string_buffer(width * height * 4)
        if gdi.GetDIBits(dc, bitmap, 0, height, pixels, info, 0) != height:
            raise RuntimeError("Could not read the window render buffer.")
        output.parent.mkdir(parents=True, exist_ok=True)
        Image.frombytes("RGB", (width, height), pixels.raw, "raw", "BGRX").save(output)
    finally:
        if bitmap:
            gdi.DeleteObject(bitmap)
        if memory:
            gdi.DeleteDC(memory)
        if dc:
            api.ReleaseDC(hwnd, dc)


def wait_for(root, predicate):
    until = monotonic() + 3
    while not predicate() and monotonic() < until:
        root.update()
        sleep(.01)
    assert predicate(), "The GUI did not reach its expected state."
    root.update()


def account_buttons(parent):
    for widget in parent.winfo_children():
        if isinstance(widget, (tk.Button, ttk.Button, tk.Menubutton)) and widget.winfo_ismapped():
            yield widget.cget("text")
        yield from account_buttons(widget)


def live_smoke(screens):
    with tempfile.TemporaryDirectory(prefix="AgyTools-live-ui-") as directory:
        state = State(directory)
        state.ensure_mode("live")
        first, second, wrong = "person@example.test", "studio@example.test", "wrong@example.test"
        payload = {"product": "antigravity", "email": first, "plan_tier": "Google AI Pro"}
        quota = {
            "gemini-weekly": {"remaining_fraction": .99560076, "reset_time": "2026-11-29T17:09:29+00:00"},
            "3p-weekly": {"remaining_fraction": 0},
        }

        def result(email, remaining):
            groups = quota if email == first else {"gemini-5h": {"remaining_fraction": remaining}}
            snapshot = status_snapshot(payload | {"quota": groups})
            return {"email": email, "snapshot": snapshot, "quota_ready": True}

        root = tk.Tk()
        root.tk.call("tk", "scaling", 4/3)
        sessions = []

        def launch(current, track):
            running = SimpleNamespace(exit_code=None)
            running.poll = lambda: running.exit_code
            observer = f"session-{len(sessions)+1}"
            sessions.append((observer, running))
            current.start_observer(observer, True)
            track(observer, running)
            return {"pid": 1, "capture": True}

        try:
            with patch("gui.query_default", side_effect=[
                result(first, .99), DomainError("usage_timeout", "timeout"),
                result(second, .73), result(first, .99),
            ]) as query, patch("gui.observer_launch", side_effect=launch) as open_terminal:
                ui = Window(root, state)
                root.geometry("940x680+70+70")
                root.attributes("-topmost", True)
                wait_for(root, lambda: ui.default_observation is not None)
                assert query.call_count == 1
                open_terminal.assert_not_called()
                assert ui.current_hint.cget("text") == first and ui.card_status[first] == "当前默认"
                assert ui.card_amounts[first] == ["99.56%", "0%"]
                assert not ui.connect_button.winfo_ismapped() and not ui.quota_button.winfo_ismapped()
                first_snapshot = state.accounts()["accounts"][0]["snapshot"]
                ui.refresh_button.invoke()
                wait_for(root, lambda: ui.background_error == "usage_timeout")
                assert "最近核对" in ui.current_hint.cget("text")
                assert state.accounts()["accounts"][0]["snapshot"] == first_snapshot
                assert ui.connect_button.winfo_ismapped() and ui.fix_button.winfo_ismapped()

                with patch("gui.messagebox.askokcancel", return_value=True):
                    ui.prepare_login("new")  # Legacy shared-terminal fallback, not the new add-account entry.
                    ui.connect_button.invoke()
                token, proc = sessions[-1]
                state.observe_live(payload, token)
                ui.poll_live()
                assert ui.pending_account and "已保存的账号" in ui.usage_hint.cget("text")
                assert list(ui.card_status) == [first]
                proc.exit_code = 0
                ui.poll_live()
                assert ui.pending_account.observer is None and ui.connect_button.cget("text") == "继续登录"
                ui.connect_button.invoke()
                token, _ = sessions[-1]
                state.observe_live(payload | {"email": second}, token)
                ui.poll_live()
                wait_for(root, lambda: bool(ui.default_observation) and ui.default_observation["email"] == second)
                assert ui.card_status == {second: "当前默认", first: "历史额度"}
                assert ui.card_amounts[second] == ["73%"] and ui.card_amounts[first] == ["99.56%", "0%"]
                buttons = set(account_buttons(ui.body))
                assert {"＋ 登录新账号", "刷新当前额度", "导入清单", "导出清单"} <= buttons
                assert "仅添加邮箱" not in buttons
                if screens:
                    screenshot(root, screens / "account-cards-100.png")
                root.tk.call("tk", "scaling", 2)
                root.geometry("1100x700+70+70")
                ui.show(0)
                root.update()
                assert ui.card_actions[first].winfo_width() > 0
                assert ui.cards.winfo_reqheight() < ui.accounts_canvas.winfo_height(), "The second card is clipped."
                if screens:
                    screenshot(root, screens / "account-cards-150.png")

                ui.card_actions[first].invoke()
                assert first in ui.current_hint.cget("text")
                ui.connect_button.invoke()
                token, proc = sessions[-1]
                state.observe_live(payload | {"email": wrong}, token)
                ui.poll_live()
                assert wrong not in ui.card_status and ui.pending_account.target == first
                assert wrong in ui.current_label.cget("text") and first in ui.current_hint.cget("text")
                root.update()
                if screens:
                    screenshot(root, screens / "account-login-task.png")
                ui.cancel_button.invoke()
                assert ui.pending_account is None and proc.exit_code is None
                assert state.observe_live(payload, token)["status"] == "stale_observer"

                ui.card_actions[first].invoke()
                ui.connect_button.invoke()
                token, _ = sessions[-1]
                state.observe_live(payload, token)
                ui.poll_live()
                wait_for(root, lambda: bool(ui.default_observation) and ui.default_observation["email"] == first)
                assert "已切换" in ui.usage_hint.cget("text")
                assert ui.card_status == {first: "当前默认", second: "历史额度"}

            backup = Path(directory) / "现场验收.json"
            with patch("gui.filedialog.asksaveasfilename", return_value=str(backup)):
                ui.export_accounts()
            assert backup.is_file() and "仅含邮箱" in ui.foot.get()
            with patch("gui.filedialog.askopenfilename", return_value=str(backup)), \
                    patch("gui.messagebox.askokcancel", return_value=True):
                ui.import_accounts()
            assert "保留 2 条" in ui.foot.get() and len(state.catalog()) == 2

            ui.open_details({entry["email"]: entry for entry in state.accounts()["accounts"]}[first])
            root.update()
            details = next(child for child in root.winfo_children() if isinstance(child, tk.Toplevel))
            details.destroy()

            print("PASS: automatic first detection, native refresh failure, login resume, verified switch, and catalog transfer")
        finally:
            for pending in root.tk.call("after", "info"):
                root.after_cancel(pending)
            root.destroy()


def entry_smoke(screens, connected=False):
    with tempfile.TemporaryDirectory(prefix="AgyTools-entry-") as directory:
        stored = State(Path(directory) / "AgyTools" / "live")
        stored.ensure_mode("live")
        if connected:
            stored.add_account("recorded@example.test", "已经登记")
            stored.start_observer("open-session", True)
            stored.remember_observer_runtime("open-session", os.getpid(), running_process_stamp(os.getpid()))
            stored.observe_live({"product": "antigravity", "email": "recorded@example.test"}, "open-session")
        errors = []
        visited = []

        def build(root, state):
            root.tk.call("tk", "scaling", 4/3)
            ui = Window(root, state)
            root.geometry("940x680+70+70")
            root.attributes("-topmost", True)

            def verify():
                try:
                    assert state.path == stored.path and f"v{VERSION}" in root.title()
                    assert not any(w.cget("text") == "真实账号模式" for w in ui.sidebar.winfo_children())
                    assert not ui.refresh_pending and ui.background_error == "usage_unverified_version"
                    if connected:
                        assert ui.card_status == {"recorded@example.test": "接入会话"}
                        assert ui.current_hint.cget("text") == "该会话账号 · recorded@example.test"
                        assert not ui.connect_button.winfo_ismapped()
                    else:
                        assert not ui.card_status
                        assert ui.current_hint.cget("text") == "尚未核对" and ui.quota_button.winfo_ismapped()
                        assert "仅添加邮箱" not in set(account_buttons(ui.body))
                    if screens:
                        screenshot(root, screens / ("account-card-linked.png" if connected else "account-card-empty.png"))
                    visited.append(True)
                except Exception as exc:
                    import traceback
                    errors.append(traceback.format_exc())
                finally:
                    for pending in root.tk.call("after", "info"):
                        root.after_cancel(pending)
                    root.destroy()

            root.after(305, verify)
            return ui

        with patch.dict(os.environ, {"LOCALAPPDATA": directory}), patch.object(sys, "argv", ["app.py"]), \
                patch("gui.Window", side_effect=build), patch("gui.observer_launch") as terminal, \
                patch("gui.query_default", side_effect=DomainError("usage_unverified_version", "unverified")):
            assert app_main() == 0
            terminal.assert_not_called()
        assert not errors, errors
        assert visited == [True]
        print(f"PASS: app.py without starting a terminal: {'linked session is not the CLI default' if connected else 'unknown default remains explicit'}")


def account_interaction_smoke(screens):
    from threading import Event
    with tempfile.TemporaryDirectory(prefix="AgyTools-ux-") as folder:
        root = tk.Tk()
        root.tk.call("tk", "scaling", 4/3)
        state = State(folder)
        keys = [f"account{i}@example.test" for i in range(8)]
        for i, key in enumerate(keys):
            state.add_account(key, f"账号 {i}")
        gate, done = Event(), Event()
        stale = "old-result@example.test"

        def delayed(_):
            gate.wait(3)
            done.set()
            return {"email": stale, "snapshot": status_snapshot({"product": "antigravity"}), "quota_ready": False}

        try:
            with patch("gui.query_default", side_effect=delayed), patch("gui.observer_launch") as terminal:
                ui = Window(root, state)
                root.geometry("940x580+40+40")
                wait_for(root, lambda: ui.refresh_pending)
                ui.login_button.invoke()
                assert ui.login_dialog and not ui.refresh_pending
                # Cancel while the old query is still running: no terminal may open later.
                ui.login_dialog.close()
                gate.set()
                wait_for(root, done.is_set)
                wait_for(root, ui.default_finished.is_set)
                assert not ui.default_observation and not state.accounts().get("last_default_observation")
                ui.refresh_default()
                wait_for(root, lambda: ui.default_observation is not None)
                terminal.assert_not_called()
                assert ui.filter_entry.winfo_ismapped()
                ui.search.set("账号 3")
                root.update()
                assert set(ui.card_status) == {keys[3]}
                ui.search.set("")
                before = state.catalog()
                with patch("gui.messagebox.askyesno", return_value=True):
                    ui.remove(keys[3])
                ui.undo_button.invoke()
                assert state.catalog() == before

                source = Path(folder) / "catalog.json"
                source.write_text('{"format":"agytools.accounts","version":1,"accounts":[{"email":"new@example.test","alias":"new"}]}', encoding="utf8")
                with patch("gui.filedialog.askopenfilename", return_value=str(source)), patch("gui.messagebox.askokcancel", return_value=False):
                    ui.import_accounts()
                assert state.catalog() == before
                original = source.read_bytes()
                with patch("gui.filedialog.asksaveasfilename", return_value=str(source)), patch("gui.messagebox.askyesno", return_value=False):
                    ui.export_accounts()
                assert source.read_bytes() == original

                root.geometry("1500x700+20+20")
                root.update()
                assert ui.wide and ui.cards.grid_size()[0] == 2
                if screens:
                    screenshot(root, screens / "account-wide.png")
                print("PASS: login during refresh, late-result discard, search, two-column layout, undo and canceled transfers")
        finally:
            gate.set()
            for timer in root.tk.call("after", "info"):
                root.after_cancel(timer)
            root.destroy()


def profile_smoke(screens):
    from test_profiles import A, B, Slot, sample
    from profiles import write_new
    with tempfile.TemporaryDirectory(prefix="Agy-profile-ui-") as directory:
        base = Path(directory)
        state = State(base / "state")
        slot = Slot(A)
        root = tk.Tk()
        try:
            with (patch("gui.AgySlot", return_value=slot), patch("gui.query_default", side_effect=lambda cli: slot.observe()),
                  patch("gui.folder", return_value=base), patch("login_backup.folder", return_value=base / "backups"),
                  patch("gui.messagebox.askokcancel", return_value=True) as confirm, patch("gui.messagebox.showinfo"),
                  patch("gui.messagebox.showerror") as error):
                ui = Window(root, state)
                root.geometry("940x680+40+40")
                wait_for(root, lambda: ui.default_observation is not None)
                assert ui.card_actions[A].cget("text") == "保存登录"
                ui.auto_profile.set(True)
                ui.profile_auto()
                wait_for(root, lambda: not ui.refresh_pending and A in ui.profile_emails)
                write_new(base / "20261123T000000Z-0123456789.json", sample(B))
                ui.adopt_backups()
                assert ui.card_actions[B].cget("text") == "切换到此账号" and not slot.puts
                confirm.return_value = False
                ui.card_actions[B].invoke()
                assert not slot.puts
                confirm.return_value = True
                ui.card_actions[B].invoke()
                wait_for(root, lambda: ui.default_observation["email"] == B and not ui.refresh_pending)
                assert len(slot.puts) == 1 and ui.card_actions[A].cget("text") == "切换到此账号"
                slot.value = sample(A, 2)["windows"]  # An independent AGY session refreshed the shared slot.
                ui.refresh_button.invoke()
                wait_for(root, lambda: ui.default_observation["email"] == A and not ui.refresh_pending)
                assert len(slot.puts) == 1 and B in ui.usage_hint.cget("text")
                assert ui.library.load(A, previous=True) == sample(A)
                if screens:
                    screenshot(root, screens / "account-profile-drift.png")
                # Start a real GUI add workflow, but replace the external official terminal.
                with patch.object(ui, "launch_account") as launch:
                    ui.prepare_login("new")  # Keep regression coverage for the legacy protected terminal path.
                    ui.connect_button.invoke()
                    wait_for(root, lambda: launch.called)
                    assert ui.library.load(A) == sample(A, 2)
                error.assert_not_called()
                print("PASS: profile adoption, consent, saved switch, drift without rewrite and protected login start")
        finally:
            for timer in root.tk.call("after", "info"):
                root.after_cancel(timer)
            root.destroy()


def isolated_quota_smoke(screens):
    from threading import Event
    from test_profiles import A, B, C, Slot, sample
    from profiles import Library
    with tempfile.TemporaryDirectory(prefix="Agy-isolated-quota-ui-") as directory:
        state = State(directory)
        lib = Library(state)
        lib.save(sample(A))
        lib.save(sample(B))
        state.add_account(C, "尚未存登录")
        slot = Slot(A)
        gate, entered = Event(), Event()
        fail = False
        seen = []
        def query(payload, cli):
            email = payload["email"]
            seen.append(email)
            entered.set()
            gate.wait(3)
            if fail and email == A:
                raise DomainError("usage_timeout", "fixture")
            obs = {"email":email, "quota_ready":True, "snapshot":status_snapshot({"product":"antigravity",
                   "quota":{"gemini-weekly":{"remaining_fraction":.42 if email == B else .78}}})}
            return obs, sample(email, 2)
        root = tk.Tk()
        try:
            with patch("gui.query_default", side_effect=lambda _:slot.observe()), \
                    patch("profiles.query_profile", side_effect=query), patch("gui.switch") as switcher:
                ui = Window(root, state)
                root.geometry("940x720+40+40")
                wait_for(root, lambda:ui.default_observation is not None and not ui.refresh_pending)
                default = state.accounts()["last_default_observation"]
                ui.card_controls[B, "refresh"].invoke()
                wait_for(root, entered.is_set)
                assert ui.profile_pending and ui.login_button.cget("state") == "normal"
                assert ui.card_controls[B, "refresh"].cget("text") == "刷新中…"
                gate.set()
                wait_for(root, lambda:not ui.profile_pending)
                assert ui.card_amounts[B] == ["42%"]
                assert ui.card_status[B] == "独立额度"
                assert ui.default_observation["email"] == A and state.accounts()["last_default_observation"] == default
                assert lib.load(B, previous=True) == sample(B)
                fail = True
                ui.refresh_all_button.invoke()
                wait_for(root, lambda:not ui.profile_pending)
                assert "1 个成功，1 个失败，1 个未存登录" in ui.foot.get()
                assert ui.profile_errors[A] == "usage_timeout" and ui.profile_errors[C] == "profile_missing"
                assert ui.card_amounts[B] == ["42%"]
                assert state.accounts()["last_default_observation"] == default
                if screens:
                    screenshot(root, screens / "account-independent-refresh.png")
                # Stop during the first bounded query; the second must not start.
                gate.clear();entered.clear();seen.clear();fail = False
                ui.refresh_profiles([B, A])
                wait_for(root, entered.is_set)
                ui.stop_refresh_button.invoke()
                gate.set()
                wait_for(root, lambda:not ui.profile_pending)
                assert seen == [B] and "已停止后续查询" in ui.foot.get()
                switcher.assert_not_called()
                assert not slot.puts
                print("PASS: independent card refresh, unchanged default, batch partial success, skipped login and stop")
        finally:
            gate.set()
            for timer in root.tk.call("after", "info"):
                root.after_cancel(timer)
            root.destroy()


def timed_auto_smoke(screens):
    """Real Tk and real 15-second pacing; only authentication responses are fixtures."""
    from test_profiles import A, B, C, sample
    from profiles import Library
    from unittest.mock import MagicMock
    with tempfile.TemporaryDirectory(prefix="Agy-auto-timing-ui-") as directory:
        state = State(directory)
        library = Library(state)
        for email in (A, B):
            library.save(sample(email))
        state.add_account(C, "未存登录")
        started, completed = [], []
        def observation(email):
            return {"email": email, "quota_ready": True, "snapshot": status_snapshot({"product": "antigravity",
                    "quota": {"gemini-weekly": {"remaining_fraction": .78}}})}
        def default(cli):
            started.append((A, monotonic()))
            completed.append((A, monotonic()))
            return observation(A)
        def profile(payload, cli):
            started.append((payload["email"], monotonic()))
            completed.append((payload["email"], monotonic()))
            return observation(payload["email"]), payload
        root = tk.Tk()
        try:
            with patch("gui.query_default", side_effect=default), patch("profiles.query_profile", side_effect=profile), \
                    patch("gui.AgySlot") as slot, patch("gui.switch") as switcher:
                ui = Window(root, state)
                root.geometry("1040x880+30+30")
                wait_for(root, lambda: ui.profile_waiting)
                assert [r[0] for r in started] == [A]
                assert ui.profile_automatic and ui.login_button.cget("state") == "normal"
                if screens:
                    screenshot(root, screens / "account-auto-wait.png")
                until = monotonic() + 20
                while ui.profile_pending and monotonic() < until:
                    root.update()
                    sleep(.01)
                assert not ui.profile_pending
                assert [r[0] for r in started] == [A, B], started
                gap = started[1][1] - completed[0][1]
                assert gap >= 15, gap
                assert ui.default_observation["email"] == A
                assert "1 个成功，0 个失败，1 个未存登录" in ui.foot.get()
                assert 299 <= ui.next_check - ui.last_check <= 301
                # Make the next round due; timer must cover both accounts again, not only A.
                ui.query_interval = MagicMock()
                ui.next_check = 0
                wait_for(root, lambda: len(started) == 4 and not ui.profile_pending)
                assert [r[0] for r in started] == [A, B, A, B]
                # Leaving the page cancels a scheduled wait, without starting the next account.
                from usage import QueryInterval
                ui.query_interval = QueryInterval()
                ui.query_interval.ready = monotonic() + 15
                ui.refresh_profiles([B, A], automatic=True)
                wait_for(root, lambda: ui.profile_waiting)
                ui.show(2)
                wait_for(root, lambda: not ui.profile_pending)
                assert len(started) == 4
                ui.show(0)
                ui.refresh_profiles([B, A], automatic=True)
                wait_for(root, lambda: ui.profile_waiting)
                root.withdraw()
                wait_for(root, lambda: not ui.profile_pending)
                assert len(started) == 4
                root.deiconify()
                root.update()
                # A failed default lookup must not prevent saved accounts from refreshing.
                ui.query_interval = MagicMock()
                with patch("gui.query_default", side_effect=DomainError("usage_network", "offline fixture")):
                    for backoff in (60, 300, 900):
                        before = len(started)
                        ui.refresh_default(follow_profiles=True)
                        wait_for(root, lambda: not ui.refresh_pending and not ui.profile_pending)
                        assert [r[0] for r in started[before:]] == [A, B]
                        assert "2 个成功，0 个失败，1 个未存登录" in ui.foot.get()
                        assert abs(ui.next_check - ui.last_check - backoff) < .1
                slot.assert_not_called()
                switcher.assert_not_called()
                print(f"PASS: auto all accounts, real end-to-start gap {gap:.3f}s, next round, page/hidden cancellation")
        finally:
            for timer in root.tk.call("after", "info"):
                root.after_cancel(timer)
            root.destroy()


def login_start_smoke(screens):
    """The CodexTools-style dialog uses isolated auth, never the shared terminal."""
    from threading import Event
    from test_profiles import A, B, C, sample
    from profiles import Library
    from usage import QueryInterval
    for case in ("idle", "scaled", "default_busy", "profile_busy", "interval_wait", "cancel", "login_failure", "save_conflict", "cancel_after_input", "quota_retry", "verification"):
        with tempfile.TemporaryDirectory(prefix="Agy-new-login-ui-") as directory:
            state = State(directory)
            library = Library(state)
            for email in (A, B):
                library.save(sample(email))
            gate, entered, auth_done = Event(), Event(), Event()
            blocking_default = False
            def observation(email):
                return {"email": email, "quota_ready": True, "snapshot": status_snapshot({"product":"antigravity",
                        "quota":{"gemini-weekly":{"remaining_fraction":.78}}})}
            def default(cli):
                if blocking_default:
                    entered.set()
                    gate.wait(3)
                    return observation("late@example.test")
                return observation(A)
            def profile(payload, cli):
                entered.set()
                gate.wait(3)
                return observation(payload["email"]), payload
            def authorize(cli, interval, cancel, inputs, progress):
                try:
                    assert not ui.profile_pending and ui.default_finished.is_set()
                    if case == "login_failure":
                        raise DomainError("login_failed", "fixture")
                    progress("url", "https://accounts.google.com/o/oauth2/auth?client_id=fixture")
                    while not cancel.wait(.01):
                        try:
                            value = inputs.get_nowait()
                        except Exception:
                            continue
                        assert value == "fixture-code"
                        result = observation(C)
                        if case in {"quota_retry", "verification"}:
                            result = {"email": C, "snapshot": status_snapshot({"product":"antigravity"}),
                                      "quota_ready": False, "quota_error": "usage_network" if case == "quota_retry" else "usage_verification_required"}
                            if case == "verification":
                                result["verification_url"] = "https://accounts.google.com/v3/signin/continue?fixture=1"
                        return result, sample(C)
                    raise DomainError("login_cancelled", "fixture")
                finally:
                    auth_done.set()
            root = tk.Tk()
            try:
                root.tk.call("tk", "scaling", 2 if case == "scaled" else 4/3)
                with patch("gui.QueryInterval"), patch.object(Window, "auto_visible", return_value=False), \
                        patch("gui.query_default", side_effect=default), patch("profiles.query_profile", side_effect=profile) as query, \
                        patch("login_window.authorize", side_effect=authorize) as auth, \
                        patch("gui.messagebox.showwarning") as notice, \
                        patch("gui.AgySlot") as slot, patch("gui.observer_launch") as terminal:
                    ui = Window(root, state)
                    root.geometry("1040x750+30+30")
                    wait_for(root, lambda: ui.default_observation is not None and not ui.refresh_pending)
                    before = state.accounts()["last_default_observation"]
                    if case == "default_busy":
                        blocking_default = True
                        ui.refresh_default()
                        wait_for(root, entered.is_set)
                    elif case in {"profile_busy", "cancel"}:
                        ui.refresh_profiles([B,A])
                        wait_for(root, entered.is_set)
                    elif case == "interval_wait":
                        ui.query_interval = QueryInterval()
                        ui.query_interval.ready = monotonic()+15
                        ui.refresh_profiles([B,A])
                        wait_for(root, lambda: ui.profile_waiting)
                    ui.login_button.invoke()
                    dialog = ui.login_dialog
                    assert dialog and dialog.window.winfo_exists()
                    ui.login_new()
                    assert ui.login_dialog is dialog
                    if case in {"default_busy", "profile_busy", "cancel"}:
                        root.update()
                        auth.assert_not_called()
                        if screens and case == "profile_busy":
                            screenshot(dialog.window, screens / "account-login-queued.png")
                    if case == "cancel":
                        dialog.close()
                        gate.set()
                        wait_for(root, lambda: not ui.profile_pending)
                        auth.assert_not_called()
                        assert not ui.login_dialog and C not in {r["email"] for r in state.catalog()}
                    else:
                        gate.set()
                        wait_for(root, lambda: auth.called)
                        if case == "login_failure":
                            wait_for(root, lambda: dialog.status.cget("text") == "未能添加账号")
                            assert C not in {r["email"] for r in state.catalog()}
                        else:
                            wait_for(root, lambda: bool(dialog.url))
                            assert dialog.submit_button.cget("state") == "normal"
                            if screens and case == "idle":
                                screenshot(dialog.window, screens / "account-login-authorize.png")
                            if case == "scaled":
                                root.update()
                                for button in (dialog.submit_button, dialog.cancel_button):
                                    assert button.winfo_ismapped()
                                    bottom = button.winfo_rooty() + button.winfo_height() - dialog.window.winfo_rooty()
                                    assert bottom <= dialog.window.winfo_height(), "Login buttons are clipped at 150%."
                                if screens:
                                    screenshot(dialog.window, screens / "account-login-150.png")
                            dialog.code.insert(0, "fixture-code")
                            if case == "save_conflict":
                                library.save(sample(C,2))
                            dialog.submit_button.invoke()
                            if case == "cancel_after_input":
                                dialog.close()
                                wait_for(root, auth_done.is_set)
                                assert C not in {r["email"] for r in state.catalog()}
                            elif case == "save_conflict":
                                wait_for(root, lambda: dialog.status.cget("text") == "未能添加账号")
                                assert library.load(C) == sample(C,2)
                            else:
                                wait_for(root, lambda: dialog.saved)
                                assert Library(State(directory)).load(C) == sample(C)
                                if case in {"quota_retry", "verification"}:
                                    assert ui.profile_errors[C] == ("usage_network" if case == "quota_retry" else "usage_verification_required")
                                else:
                                    assert ui.card_status[C] == "独立额度"
                                if screens and case == "idle":
                                    screenshot(dialog.window, screens / "account-login-saved.png")
                        dialog.close()
                        if case == "quota_retry":
                            wait_for(root, lambda: not ui.profile_pending)
                            query.assert_called_once()
                            assert query.call_args.args[0]["email"] == C
                            assert ui.card_status[C] == "独立额度" and C not in ui.profile_errors
                            assert next(r for r in state.accounts()["accounts"] if r["email"] == C)["snapshot"]["quota"]
                        elif case == "verification":
                            notice.assert_called_once()
                            assert C in notice.call_args.args[1] and "请先通过 AGY 正常登录一次" in notice.call_args.args[1]
                            ui.warn_account_eligibility(C, "usage_verification_required")
                            notice.assert_called_once()
                            ui.refresh_profiles([C], automatic=True)
                            query.assert_not_called()
                            wait_for(root, lambda: "验证账号…" in set(account_buttons(ui.body)))
                            if screens:
                                screenshot(root, screens / "account-verification-needed.png")
                            with patch("gui.webbrowser.open", return_value=True) as browser:
                                ui.open_verification(C)
                                browser.assert_called_once_with("https://accounts.google.com/v3/signin/continue?fixture=1")
                            ui.refresh_card(C)
                            wait_for(root, lambda: not ui.profile_pending)
                            assert C not in ui.profile_errors and C not in ui.profile_verification
                            assert ui.card_status[C] == "独立额度"
                    assert state.accounts()["last_default_observation"] == before
                    assert "late@example.test" not in ui.card_status
                    if case == "interval_wait":
                        query.assert_not_called()
                    slot.assert_not_called()
                    terminal.assert_not_called()
                    print(f"PASS: isolated login dialog {case}, default unchanged")
            finally:
                gate.set()
                if getattr(ui,"login_dialog",None):
                    ui.login_dialog.close()
                for timer in root.tk.call("after","info"):
                    root.after_cancel(timer)
                root.destroy()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--screens", type=Path)
    args = parser.parse_args()
    ctypes.windll.user32.SetProcessDPIAware()
    # Existing interaction tests isolate their own manual actions from the new startup round.
    with patch("gui.QueryInterval"), patch.object(Window, "auto_visible", return_value=False):
        entry_smoke(args.screens)
        entry_smoke(args.screens, connected=True)
        live_smoke(args.screens)
        account_interaction_smoke(args.screens)
        profile_smoke(args.screens)
        isolated_quota_smoke(args.screens)
        login_start_smoke(args.screens)
    timed_auto_smoke(args.screens)


if __name__ == "__main__":
    main()
