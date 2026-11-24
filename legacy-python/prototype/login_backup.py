"""Local, user-initiated backup of the single AGY Windows login."""
import json
import os
from pathlib import Path
from contextlib import contextmanager
from tempfile import gettempdir
from datetime import datetime, timezone
from uuid import uuid4

from core import DomainError, email_key
import win_crypto

TARGET = "gemini:antigravity"
FORMAT = "agytools.windows-login.v1"


def folder():
    return Path(os.environ["LOCALAPPDATA"]) / "AgyTools" / "backups"


class AgySlot:
    """Pure-ctypes Windows Credential Manager adapter (no pywin32 required)."""

    def __init__(self):
        if os.name != "nt":
            raise DomainError("backup_dependency", "Windows credential integration requires Windows.")

    def get(self):
        try:
            return win_crypto.read_generic_credential(TARGET)
        except ValueError as exc:
            raise DomainError("backup_format", str(exc)) from None
        except UnicodeError:
            raise DomainError("backup_format", "Unsupported AGY login encoding.") from None
        except OSError:
            raise DomainError("backup_vault", "Windows could not read the AGY login.") from None

    def clear_if_unchanged(self, item):
        """Only remove the exact unverified login just staged into an initially empty slot."""
        if self.get() != item:
            return False
        try:
            if not win_crypto.delete_generic_credential(TARGET):
                return False
        except OSError:
            return False
        return self.get() is None

    def put(self, item):
        cred_type = getattr(getattr(self, "api", None), "CRED_TYPE_GENERIC", win_crypto.CRED_TYPE_GENERIC)
        try:
            win_crypto.write_generic_credential(TARGET, item, cred_type=cred_type)
        except OSError as exc:
            raise DomainError("backup_vault", f"Windows could not restore the AGY login ({exc}).") from None


def checked_windows(item):
    try:
        if (set(item) != {"data", "user", "persist", "comment"}
                or type(item["persist"]) is not int or item["persist"] not in (1, 2, 3)
                or any(v is not None and not isinstance(v, str) for v in (item["user"], item["comment"]))):
            raise ValueError
        token = json.loads(item["data"])["token"]
        if not isinstance(token["refresh_token"], str) or not token["refresh_token"].strip():
            raise ValueError
        return item
    except (KeyError, TypeError, ValueError, AttributeError):
        raise DomainError("backup_format", "Not a restorable AGY login backup.") from None


def checked(obj):
    try:
        if obj["format"] != FORMAT or email_key(obj["email"]) != obj["email"]:
            raise ValueError
        checked_windows(obj["windows"])
        return obj
    except (KeyError, TypeError, ValueError, AttributeError):
        raise DomainError("backup_format", "Not a restorable AGY login backup.") from None


def read_file(path):
    try:
        with Path(path).open("rb") as src:
            data = src.read(65537)
        if len(data) > 65536:
            raise ValueError
        return checked(json.loads(data))
    except (UnicodeError, ValueError):
        raise DomainError("backup_format", "Not a restorable AGY login backup.") from None


def backup(directory, slot, observe, expected=None):
    before = slot.get()
    if before is None:
        raise DomainError("backup_empty", "No saved AGY login.")
    email = email_key(observe()["email"])
    if expected is not None and email != email_key(expected):
        raise DomainError("backup_wrong_account", "The current account differs from the requested account.")
    if slot.get() != before:
        raise DomainError("backup_changed", "Login changed during backup. Retry.")
    payload = checked({"format": FORMAT, "email": email, "windows": before})
    directory.mkdir(parents=True, exist_ok=True)
    path = directory / (datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ-") + uuid4().hex[:10] + ".json")
    with path.open("x", encoding="utf8", newline="\n") as out:
        try:
            json.dump(payload, out, ensure_ascii=False, indent=2)
            out.write("\n")
            out.flush()
            os.fsync(out.fileno())
        except BaseException:
            out.close()
            path.unlink(missing_ok=True)
            raise
    try:
        if read_file(path) != payload or slot.get() != before:
            raise DomainError("backup_changed", "AGY backup could not be verified. Retry.")
    except BaseException:
        path.unlink(missing_ok=True)
        raise
    return email, path


def check_current(path, slot, observe):
    payload = read_file(path)
    item = payload["windows"]
    if slot.get() != item:
        raise DomainError("backup_changed", "Backup no longer matches the current saved login.")
    fresh = observe()
    if fresh.get("email") != payload["email"] or slot.get() != item:
        raise DomainError("backup_changed", "The current AGY account does not match this backup.")
    return payload["email"]


@contextmanager
def writer_lock():
    # All GUI/CLI catalogs in this Windows user share the same system login slot.
    directory = folder().parent if os.name == "nt" else Path(gettempdir())
    directory.mkdir(parents=True, exist_ok=True)
    with (directory / "agytools-login-writer.lock").open("a+b") as handle:
        handle.seek(0)
        try:
            if os.name == "nt":
                import msvcrt
                msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError:
            raise DomainError("profile_busy", "Another AgyTools login change is in progress.") from None
        yield  # Closing the handle releases the OS lock even after a failure.


def restore(path, slot, observe):
    with writer_lock():
        return _restore(path, slot, observe)


def _restore(path, slot, observe):
    payload = read_file(path)
    item = payload["windows"]
    present = slot.get()
    if present is not None and present != item:
        raise DomainError("backup_occupied", "The AGY login is occupied. Nothing was overwritten.")
    if present is None:
        slot.put(item)
        if slot.get() != item:
            raise DomainError("backup_changed", "AGY credential changed after restoration.")
    try:
        fresh = observe()
    except DomainError as exc:
        raise DomainError("restore_unverified", "Login is present but CLI verification failed: " + exc.code) from None
    if fresh.get("email") != payload["email"] or not fresh.get("quota_ready"):
        raise DomainError("restore_unverified", "Could not confirm the original account and live quota.")
    return fresh["email"], len(fresh["snapshot"]["quota"])
