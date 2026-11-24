"""Launch the official Windows TUI with a session-only status-line receiver."""

import ctypes
import json
import os
import subprocess
import sys
import tempfile
from ctypes import wintypes
from dataclasses import dataclass
from functools import lru_cache
from pathlib import Path
from uuid import uuid4

from core import DomainError, locate_agy

# Agy runs this through cmd /c. Leave quotes out of the command argument itself;
# cmd adds the needed path quotes when it expands the process-local variables.
STATUS_COMMAND = ("if defined AGYTOOLS_PYTHON %AGYTOOLS_PYTHON% -B %AGYTOOLS_ENTRY% "
                  "--live --state-dir %AGYTOOLS_STATE% status-receive")


def cmd_path(path):
    return f'"{path}"'


def state_directory():
    local = Path(os.environ.get("LOCALAPPDATA", str(Path.home() / "AppData" / "Local")))
    return local / "AgyTools" / "live"


def selected_cli(directory):
    try:
        return (Path(directory) / "agy-path.txt").read_text(encoding="utf-8").strip() or None
    except FileNotFoundError:
        return None


def save_cli(directory, filename):
    destination = Path(directory) / "agy-path.txt"
    if filename is None:
        destination.unlink(missing_ok=True)
    else:
        path = locate_agy(filename)
        with tempfile.NamedTemporaryFile(dir=directory, delete=False) as output:
            temp = Path(output.name)
        try:
            temp.write_text(str(path) + "\n", encoding="utf-8", newline="\n")
            temp.replace(destination)
        finally:
            temp.unlink(missing_ok=True)


@lru_cache(maxsize=1)
def process_api():
    api = ctypes.WinDLL("kernel32", use_last_error=True)
    api.OpenProcess.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
    api.OpenProcess.restype = wintypes.HANDLE
    api.WaitForSingleObject.argtypes = (wintypes.HANDLE, wintypes.DWORD)
    api.WaitForSingleObject.restype = wintypes.DWORD
    api.GetProcessTimes.argtypes = (wintypes.HANDLE,) + (ctypes.POINTER(wintypes.FILETIME),) * 4
    api.CloseHandle.argtypes = (wintypes.HANDLE,)
    return api


def running_process_stamp(pid):
    """Read a running process creation time; an inaccessible or ended process is unknown."""
    if os.name != "nt":
        return None
    api = process_api()
    handle = api.OpenProcess(0x1000 | 0x100000, False, pid)  # Query limited information + synchronize.
    if not handle:
        return None
    try:
        if api.WaitForSingleObject(handle, 0) != 0x102:  # A running process is not signaled.
            return None
        stamps = [wintypes.FILETIME() for _ in range(4)]
        if not api.GetProcessTimes(handle, *(ctypes.byref(item) for item in stamps)):
            return None
        return (stamps[0].dwHighDateTime << 32) | stamps[0].dwLowDateTime
    finally:
        api.CloseHandle(handle)


@dataclass(frozen=True)
class ExistingObserver:
    pid: int
    created: int

    def poll(self):
        return None if running_process_stamp(self.pid) == self.created else 0


def resume_observer(state):
    saved = state.observer_runtime()
    if saved is not None:
        observer, pid, created = saved
        process = ExistingObserver(pid, created)
        if process.poll() is None:
            return observer, process
    return None


def observer_launch(state, workspace=None, agy=None, track=None):
    workspace = Path(workspace or Path.home()).expanduser().resolve()
    if not workspace.is_dir():
        raise DomainError("invalid_workspace", "Choose an existing workspace folder.")
    executable = locate_agy(agy or selected_cli(state.path.parent))
    settings = Path.home() / ".gemini" / "antigravity-cli" / "settings.json"
    try:
        current = json.loads(settings.read_text(encoding="utf-8-sig"))
    except FileNotFoundError:
        current = {}
    except (OSError, ValueError):
        current = None
    status = current.get("statusLine") if isinstance(current, dict) else None
    # If the official options are not readable or already define a custom command,
    # use the official panel without replacing the session's status line.
    capture = isinstance(current, dict) and not (isinstance(status, dict) and status.get("command"))
    args = [str(executable)]
    env = os.environ.copy()
    env["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true"
    observer = uuid4().hex
    if capture:
        python = Path(sys.executable)
        if python.name.lower() == "pythonw.exe":
            python = python.with_name("python.exe")
        env.update(AGYTOOLS_PYTHON=cmd_path(python),
                   AGYTOOLS_ENTRY=cmd_path(Path(__file__).with_name("app.py").resolve()),
                   AGYTOOLS_STATE=cmd_path(state.path.parent.resolve()),
                   AGYTOOLS_OBSERVER=observer)
        config = state.path.parent / "usage-session.json"
        # Launcher data contains only fixed hook syntax, not the user's account or environment.
        with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", newline="\n",
                                         dir=config.parent, prefix="usage-", suffix=".json", delete=False) as stream:
            scratch = Path(stream.name)
            try:
                json.dump({"statusLine": {"type": "command", "command": STATUS_COMMAND,
                                          "stack_with_default": True}}, stream)
            except BaseException:
                stream.close()
                scratch.unlink(missing_ok=True)
                raise
        try:
            scratch.replace(config)
        finally:
            scratch.unlink(missing_ok=True)
        args.extend(("--settings", str(config.resolve())))
    state.start_observer(observer, capture)
    try:
        proc = subprocess.Popen(args, cwd=workspace, env=env, creationflags=subprocess.CREATE_NEW_CONSOLE)
    except OSError:
        state.finish_observer(observer)
        raise DomainError("agy_launch_failed", "Could not open the official Agy terminal.") from None
    if capture:
        stamp = running_process_stamp(proc.pid)
        if stamp is not None:
            state.remember_observer_runtime(observer, proc.pid, stamp)
    if track is not None:
        track(observer, proc)
    return {"pid": proc.pid, "capture": capture}
