"""Windows desktop lifecycle: single-instance mutex/activation, system tray, quota alerts, and window prefs."""

import ctypes
import hashlib
import os
import re
import threading
from ctypes import wintypes
from dataclasses import dataclass
from pathlib import Path

ERROR_ALREADY_EXISTS = 183
WAIT_OBJECT_0 = 0


class SingleInstance:
    """Named Windows Mutex + EventWaitHandle activation (modeled on CodexTools HostSingleInstance).

    Only used by GUI entry point; never blocks CLI commands or hook workers.
    """

    def __init__(self, state_dir: Path | str):
        self._kernel32 = None
        self._mutex = None
        self._show_event = None
        self._stop_event = None
        self._listener = None
        self.is_primary = True
        if os.name != "nt":
            return
        digest = hashlib.sha256(str(Path(state_dir).resolve()).casefold().encode("utf-8")).hexdigest()[:16]
        mutex_name = f"Local\\AgyTools-GUI-{digest}"
        event_name = f"Local\\AgyTools-Show-{digest}"
        k32 = ctypes.WinDLL("kernel32", use_last_error=True)
        k32.CreateMutexW.argtypes = [ctypes.c_void_p, wintypes.BOOL, wintypes.LPCWSTR]
        k32.CreateMutexW.restype = wintypes.HANDLE
        k32.CreateEventW.argtypes = [ctypes.c_void_p, wintypes.BOOL, wintypes.BOOL, wintypes.LPCWSTR]
        k32.CreateEventW.restype = wintypes.HANDLE
        k32.SetEvent.argtypes = [wintypes.HANDLE]
        k32.SetEvent.restype = wintypes.BOOL
        k32.WaitForMultipleObjects.argtypes = [wintypes.DWORD, ctypes.POINTER(wintypes.HANDLE), wintypes.BOOL, wintypes.DWORD]
        k32.WaitForMultipleObjects.restype = wintypes.DWORD
        k32.ReleaseMutex.argtypes = [wintypes.HANDLE]
        k32.ReleaseMutex.restype = wintypes.BOOL
        k32.CloseHandle.argtypes = [wintypes.HANDLE]
        k32.CloseHandle.restype = wintypes.BOOL
        self._kernel32 = k32

        self._mutex = k32.CreateMutexW(None, True, mutex_name)
        err = ctypes.get_last_error()
        self.is_primary = bool(self._mutex) and err != ERROR_ALREADY_EXISTS
        self._show_event = k32.CreateEventW(None, False, False, event_name)
        self._stop_event = k32.CreateEventW(None, True, False, None)

    def signal_existing(self) -> bool:
        if self._kernel32 and self._show_event:
            return bool(self._kernel32.SetEvent(self._show_event))
        return False

    def start_listening(self, on_activate) -> None:
        if not self.is_primary or not self._kernel32 or not self._show_event or not self._stop_event:
            return
        k32 = self._kernel32
        handles = (wintypes.HANDLE * 2)(self._show_event, self._stop_event)

        def loop():
            while True:
                res = k32.WaitForMultipleObjects(2, handles, False, 0xFFFFFFFF)
                if res == WAIT_OBJECT_0:
                    try:
                        on_activate()
                    except Exception:
                        pass
                else:
                    break

        self._listener = threading.Thread(target=loop, daemon=True)
        self._listener.start()

    def close(self) -> None:
        if not self._kernel32:
            return
        k32 = self._kernel32
        if self._stop_event:
            k32.SetEvent(self._stop_event)
        if self._listener and self._listener.is_alive():
            self._listener.join(timeout=1.0)
        for handle, is_mutex in ((self._show_event, False), (self._stop_event, False), (self._mutex, True)):
            if handle:
                if is_mutex and self.is_primary:
                    try:
                        k32.ReleaseMutex(handle)
                    except Exception:
                        pass
                k32.CloseHandle(handle)
        self._mutex = self._show_event = self._stop_event = None


@dataclass(frozen=True)
class QuotaTransition:
    email: str
    bucket: str
    previous: int
    current: int
    is_depleted: bool
    is_increased: bool


class QuotaAlertTracker:
    """Tracks quota depletion (>0% -> 0%) and recovery/reset increases without spam.

    Modeled directly on CodexTools' RateLimitQuotaAlertTracker.
    """

    def __init__(self):
        self._known: dict[tuple[str, str], int] = {}

    @staticmethod
    def _percent(bucket_data: dict) -> int | None:
        frac = bucket_data.get("remaining_fraction")
        if type(frac) not in (int, float) or frac < 0 or frac > 1:
            return None
        return int(round(frac * 100))

    def seed_snapshot(self, email: str, snapshot: dict | None) -> None:
        if not email or not isinstance(snapshot, dict):
            return
        quota = snapshot.get("quota")
        if not isinstance(quota, dict):
            return
        norm = email.strip().casefold()
        for key, bucket in quota.items():
            if not isinstance(bucket, dict):
                continue
            pct = self._percent(bucket)
            if pct is not None:
                self._known[(norm, key.strip().casefold())] = pct

    def evaluate_snapshot(self, email: str, snapshot: dict | None) -> list[QuotaTransition]:
        if not email or not isinstance(snapshot, dict):
            return []
        quota = snapshot.get("quota")
        if not isinstance(quota, dict):
            return []
        norm = email.strip().casefold()
        transitions: list[QuotaTransition] = []
        for key, bucket in quota.items():
            if not isinstance(bucket, dict):
                continue
            pct = self._percent(bucket)
            if pct is None:
                continue
            pair = (norm, key.strip().casefold())
            if pair in self._known:
                prev = self._known[pair]
                is_depleted = prev > 0 and pct == 0
                is_increased = pct > prev
                if is_depleted or is_increased:
                    transitions.append(QuotaTransition(email, key, prev, pct, is_depleted, is_increased))
            self._known[pair] = pct
        return transitions

    def remove(self, email: str) -> None:
        norm = email.strip().casefold()
        for pair in [k for k in self._known if k[0] == norm]:
            del self._known[pair]


def _build_tray_icon_image():
    from PIL import Image, ImageDraw
    img = Image.new("RGBA", (64, 64), (0, 0, 0, 0))
    draw = ImageDraw.Draw(img)
    draw.rounded_rectangle((4, 4, 60, 60), radius=14, fill=(9, 92, 99, 255))
    draw.rounded_rectangle((10, 10, 54, 54), radius=10, outline=(217, 229, 238, 220), width=2)
    # Minimal crisp geometric "A" glyph so no external font file is required
    draw.polygon([(32, 16), (18, 48), (25, 48), (32, 30), (39, 48), (46, 48)], fill=(255, 255, 255, 255))
    draw.rectangle((25, 36, 39, 41), fill=(255, 255, 255, 255))
    return img


class TrayHost:
    """System tray icon + balloon/toast notifications using pystray + Pillow, with graceful fallback."""

    def __init__(self, *, title="AGY 工具箱", on_show=None, on_page=None, on_refresh=None, on_exit=None):
        self._title = title
        self._on_show = on_show
        self._on_page = on_page
        self._on_refresh = on_refresh
        self._on_exit = on_exit
        self._icon = None
        self._thread = None
        self.available = False

    def start(self) -> bool:
        try:
            import pystray
            from pystray import Menu, MenuItem
            image = _build_tray_icon_image()
        except Exception:
            return False

        def call(fn, *args):
            if fn:
                try:
                    fn(*args)
                except Exception:
                    pass

        menu = Menu(
            MenuItem("打开工具箱", lambda icon, item: call(self._on_show), default=True),
            MenuItem("账户与额度", lambda icon, item: call(self._on_page, 0)),
            MenuItem("版本与更新", lambda icon, item: call(self._on_page, 1)),
            MenuItem("Telegram", lambda icon, item: call(self._on_page, 2)),
            MenuItem("设置", lambda icon, item: call(self._on_page, 3)),
            Menu.SEPARATOR,
            MenuItem("刷新当前额度", lambda icon, item: call(self._on_refresh)),
            MenuItem("退出工具箱", lambda icon, item: call(self._on_exit)),
        )
        self._icon = pystray.Icon("AgyTools", image, self._title, menu)
        self._thread = threading.Thread(target=self._icon.run, daemon=True)
        self._thread.start()
        self.available = True
        return True

    def show_toast(self, title: str, message: str, warning: bool = False) -> bool:
        if not self._icon or not self.available:
            return False
        try:
            self._icon.notify(message, title)
            return True
        except Exception:
            return False

    def stop(self) -> None:
        if self._icon:
            try:
                self._icon.stop()
            except Exception:
                pass
            self._icon = None
            self.available = False


def clamp_geometry(geometry: str, screen_w: int, screen_h: int, *, min_w: int = 830, min_h: int = 585) -> str | None:
    """Validate and clamp a saved Tk geometry string so off-screen windows recover cleanly."""
    if not isinstance(geometry, str):
        return None
    m = re.fullmatch(r"(\d+)x(\d+)\+(-?\d+)\+(-?\d+)", geometry.strip())
    if not m:
        return None
    w, h, x, y = (int(v) for v in m.groups())
    w = max(min_w, min(w, max(min_w, screen_w)))
    h = max(min_h, min(h, max(min_h, screen_h)))
    # Ensure title bar and substantial area stay visible on primary screen if monitor disconnected
    if x + 120 > screen_w or x + w < 120:
        x = max(20, (screen_w - w) // 2)
    if y < 0 or y + 80 > screen_h:
        y = max(20, (screen_h - h) // 2)
    return f"{w}x{h}+{x}+{y}"
