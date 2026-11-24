"""Official AGY CLI update runner with running-process inspection and business-level mutex."""

import ctypes
import json
import os
import subprocess
import threading
from contextlib import contextmanager
from ctypes import wintypes
from datetime import datetime, timezone
from pathlib import Path
from tempfile import gettempdir
from time import monotonic

from core import DomainError, locate_agy, probe

RELEASE_NOTES_URL = "https://antigravity.google/docs/cli/commands/changelog/"
OUTPUT_LIMIT = 256 * 1024

TH32CS_SNAPPROCESS = 0x00000002
PROCESS_QUERY_LIMITED_INFORMATION = 0x1000


class _ProcessEntry32W(ctypes.Structure):
    _fields_ = [
        ("dwSize", wintypes.DWORD),
        ("cntUsage", wintypes.DWORD),
        ("th32ProcessID", wintypes.DWORD),
        ("th32DefaultHeapID", ctypes.c_void_p),
        ("th32ModuleID", wintypes.DWORD),
        ("cntThreads", wintypes.DWORD),
        ("th32ParentProcessID", wintypes.DWORD),
        ("pcPriClassBase", ctypes.c_long),
        ("dwFlags", wintypes.DWORD),
        ("szExeFile", wintypes.WCHAR * 260),
    ]


def list_running_agy_processes(target_exe: Path | str | None = None) -> list[dict]:
    """Enumerate running agy.exe processes (read-only, never terminates them)."""
    if os.name != "nt":
        return []
    k32 = ctypes.WinDLL("kernel32", use_last_error=True)
    k32.CreateToolhelp32Snapshot.argtypes = [wintypes.DWORD, wintypes.DWORD]
    k32.CreateToolhelp32Snapshot.restype = wintypes.HANDLE
    k32.Process32FirstW.argtypes = [wintypes.HANDLE, ctypes.POINTER(_ProcessEntry32W)]
    k32.Process32FirstW.restype = wintypes.BOOL
    k32.Process32NextW.argtypes = [wintypes.HANDLE, ctypes.POINTER(_ProcessEntry32W)]
    k32.Process32NextW.restype = wintypes.BOOL
    k32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    k32.OpenProcess.restype = wintypes.HANDLE
    k32.QueryFullProcessImageNameW.argtypes = [wintypes.HANDLE, wintypes.DWORD, wintypes.LPWSTR, ctypes.POINTER(wintypes.DWORD)]
    k32.QueryFullProcessImageNameW.restype = wintypes.BOOL
    k32.CloseHandle.argtypes = [wintypes.HANDLE]
    k32.CloseHandle.restype = wintypes.BOOL

    target_norm = str(Path(target_exe).resolve()).casefold() if target_exe else None
    snap = k32.CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0)
    if not snap or snap == wintypes.HANDLE(-1).value:
        return []
    found = []
    try:
        entry = _ProcessEntry32W()
        entry.dwSize = ctypes.sizeof(_ProcessEntry32W)
        ok = k32.Process32FirstW(snap, ctypes.byref(entry))
        while ok:
            name = entry.szExeFile
            if name.lower() == "agy.exe":
                pid = int(entry.th32ProcessID)
                full_path = None
                h = k32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, pid)
                if h:
                    try:
                        buf = ctypes.create_unicode_buffer(1024)
                        size = wintypes.DWORD(1024)
                        if k32.QueryFullProcessImageNameW(h, 0, buf, ctypes.byref(size)):
                            full_path = buf.value
                    finally:
                        k32.CloseHandle(h)
                if target_norm is None or full_path is None or full_path.casefold() == target_norm:
                    found.append({"pid": pid, "name": name, "path": full_path})
            ok = k32.Process32NextW(snap, ctypes.byref(entry))
    finally:
        k32.CloseHandle(snap)
    return found


@contextmanager
def update_lock(state_dir: Path | str):
    """Business-layer exclusive lock ensuring only one update runs at a time across GUI/CLI."""
    directory = Path(state_dir) if state_dir else Path(gettempdir())
    directory.mkdir(parents=True, exist_ok=True)
    with (directory / "agytools-update.lock").open("a+b") as handle:
        handle.seek(0)
        try:
            if os.name == "nt":
                import msvcrt
                msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError:
            raise DomainError("update_busy", "Another AGY update is already running.") from None
        yield


def last_update_record(state) -> dict | None:
    raw = state.get_setting("last_update_record")
    if not raw:
        return None
    try:
        obj = json.loads(raw)
        return obj if isinstance(obj, dict) else None
    except ValueError:
        return None


def _save_update_record(state, record: dict) -> None:
    if state is not None:
        state.set_setting("last_update_record", json.dumps(record, ensure_ascii=False))


def run_official_update(agy=None, state=None, *, logger=None, cancel: threading.Event | None = None,
                        timeout: float = 180.0, allow_running: bool = False) -> dict:
    """Invoke the selected official `agy.exe update` and verify version before & after on the same path."""
    state_dir = state.path.parent if state is not None else Path(gettempdir())
    with update_lock(state_dir):
        exe = locate_agy(agy)
        before_info = probe(str(exe))
        before_version = before_info["version"]
        running = list_running_agy_processes(exe)
        if running and not allow_running:
            record = {
                "status": "busy",
                "path": str(exe),
                "before": before_version,
                "after": before_version,
                "exit_code": None,
                "running_pids": [p["pid"] for p in running],
                "timestamp": datetime.now(timezone.utc).isoformat(timespec="seconds"),
                "output": "",
            }
            _save_update_record(state, record)
            return record

        if logger:
            logger.info(f"starting official update from {before_version}")
        flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
        try:
            proc = subprocess.Popen(
                [str(exe), "update"],
                stdin=subprocess.DEVNULL,
                stdout=subprocess.PIPE,
                stderr=subprocess.STDOUT,
                creationflags=flags,
            )
        except OSError as exc:
            if logger:
                logger.error("agy update launch failed", exc)
            record = {
                "status": "failed",
                "path": str(exe),
                "before": before_version,
                "after": before_version,
                "exit_code": None,
                "timestamp": datetime.now(timezone.utc).isoformat(timespec="seconds"),
                "output": "Could not start agy.exe update.",
            }
            _save_update_record(state, record)
            return record

        chunks = []
        total = 0

        def reader():
            nonlocal total
            try:
                while True:
                    chunk = proc.stdout.read(4096)
                    if not chunk:
                        break
                    if total < OUTPUT_LIMIT:
                        take = chunk[: OUTPUT_LIMIT - total]
                        chunks.append(take)
                        total += len(take)
            finally:
                try:
                    proc.stdout.close()
                except Exception:
                    pass

        t = threading.Thread(target=reader, daemon=True)
        t.start()
        deadline = monotonic() + timeout
        timed_out = False
        cancelled = False
        while proc.poll() is None:
            if cancel is not None and cancel.is_set():
                cancelled = True
                proc.terminate()
                try:
                    proc.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait(timeout=2)
                break
            if monotonic() >= deadline:
                timed_out = True
                proc.terminate()
                try:
                    proc.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait(timeout=2)
                break
            if cancel is not None:
                cancel.wait(0.1)
            else:
                threading.Event().wait(0.1)
        t.join(timeout=2)
        exit_code = proc.poll()
        output_text = b"".join(chunks).decode("utf-8", errors="replace").strip()

        after_version = None
        try:
            after_version = probe(str(exe))["version"]
        except DomainError:
            after_version = None

        if cancelled:
            status = "cancelled"
        elif timed_out or after_version is None:
            status = "unknown"
        elif exit_code != 0:
            status = "failed"
        elif after_version != before_version:
            status = "updated"
        else:
            status = "unchanged"

        record = {
            "status": status,
            "path": str(exe),
            "before": before_version,
            "after": after_version,
            "exit_code": exit_code,
            "timestamp": datetime.now(timezone.utc).isoformat(timespec="seconds"),
            "output": output_text[-2000:],
        }
        _save_update_record(state, record)
        if logger:
            logger.info(f"official update finished: status={status} before={before_version} after={after_version} rc={exit_code}")
        return record
