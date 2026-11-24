"""Indexed local login profiles (DPAPI-protected on Windows) with durable switch recovery.

Only an explicit switch may replace an occupied AGY slot. Managed profiles on disk
are DPAPI-encrypted for the current Windows user while remaining backwards-compatible
with legacy plaintext managed JSONs and portable plaintext exports.
"""
import base64
import hashlib
import json
import os
import re
import shutil
import sqlite3
import tempfile
from datetime import datetime, timezone
from pathlib import Path
from uuid import uuid4

import win_crypto
from core import DomainError, email_key
from login_backup import FORMAT, checked, read_file, writer_lock
from usage import QueryInterval, query_context, query_profile

DPAPI_FORMAT = "agytools.dpapi-profile.v1"
DPAPI_ENTROPY = b"agytools.managed-profile.v1"


def failure(code, message):
    return DomainError(code, message)


def _fingerprint_windows(item):
    if item is None:
        return None
    canonical = json.dumps(item, ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode("utf-8")
    return hashlib.sha256(canonical).hexdigest()


def _is_dpapi_envelope(obj):
    return (isinstance(obj, dict) and obj.get("format") == DPAPI_FORMAT
            and isinstance(obj.get("email"), str) and isinstance(obj.get("dpapi"), str))


def _encode_managed(payload):
    payload = checked(payload)
    if os.name != "nt":
        return payload
    raw = json.dumps(payload, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    try:
        cipher = win_crypto.dpapi_protect(raw, entropy=DPAPI_ENTROPY)
    except OSError:
        raise failure("profile_io", "Windows DPAPI could not protect the login profile.") from None
    return {
        "format": DPAPI_FORMAT,
        "email": payload["email"],
        "dpapi": base64.b64encode(cipher).decode("ascii"),
    }


def _decode_managed(obj):
    if _is_dpapi_envelope(obj):
        try:
            cipher = base64.b64decode(obj["dpapi"].encode("ascii"), validate=True)
            raw = win_crypto.dpapi_unprotect(cipher, entropy=DPAPI_ENTROPY)
            payload = checked(json.loads(raw.decode("utf-8")))
        except (ValueError, UnicodeError, OSError, DomainError):
            raise failure("backup_format", "Could not decrypt managed DPAPI login profile under this Windows user.") from None
        if payload["email"] != email_key(obj["email"]):
            raise failure("backup_format", "Managed profile identity mismatch.")
        return payload
    return checked(obj)


def read_managed_file(path):
    try:
        with Path(path).open("rb") as src:
            data = src.read(131073)
        if len(data) > 131072:
            raise ValueError
        obj = json.loads(data)
    except (UnicodeError, ValueError):
        raise failure("backup_format", "Not a restorable AGY login profile.") from None
    return _decode_managed(obj)


def write_new(path, payload):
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
        if _is_dpapi_envelope(payload):
            expected_inner = _decode_managed(payload)
            if read_managed_file(path) != expected_inner:
                raise failure("profile_io", "The protected profile did not pass readback.")
        else:
            if read_file(path) != payload:
                raise failure("profile_io", "The saved profile did not pass readback.")
    except BaseException:
        path.unlink(missing_ok=True)
        raise


def _write_atomic_json(path, obj):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", newline="\n", dir=path.parent, delete=False) as out:
        tmp = Path(out.name)
        try:
            json.dump(obj, out, ensure_ascii=False, indent=2)
            out.write("\n")
            out.flush()
            os.fsync(out.fileno())
        except BaseException:
            out.close()
            tmp.unlink(missing_ok=True)
            raise
    try:
        tmp.replace(path)
    finally:
        tmp.unlink(missing_ok=True)


def local_candidates(directory):
    """Preview only legacy files made by our timestamped backup writer; newest per identity."""
    candidates = {}
    unreadable = 0
    for path in sorted(directory.glob("*.json"), reverse=True):
        if not re.fullmatch(r"\d{8}T\d{6}Z-[0-9a-f]{10}\.json", path.name):
            continue
        try:
            payload = read_file(path)
        except (DomainError, OSError):
            unreadable += 1
            continue
        candidates.setdefault(payload["email"], payload)
    return candidates, unreadable


class Library:
    def __init__(self, state):
        self.state = state
        self.directory = state.path.parent / "logins"
        self.recovery_dir = state.path.parent / "recovery"

    def options(self):
        with self.state.connect() as db:
            return (self.state._get(db, "profiles:auto") == "on",
                    self.state._get(db, "profiles:intended"),
                    {r[0]: bool(r[1]) for r in db.execute("SELECT email,previous FROM login_profiles")})

    def setting(self, key, value):
        with self.state.connect() as db:
            self.state._set(db, "profiles:" + key, value)

    def _path(self, ident):
        if not isinstance(ident, str) or len(ident) != 32 or any(c not in "0123456789abcdef" for c in ident):
            raise failure("profile_io", "Invalid managed profile reference.")
        return self.directory / (ident + ".json")

    def _load(self, email, ident):
        payload = read_managed_file(self._path(ident))
        if payload["email"] != email:
            raise failure("backup_format", "The profile does not belong to the selected account.")
        return payload

    def load(self, email, previous=False):
        return self.checkout(email, previous)[1]

    def checkout(self, email, previous=False):
        email = email_key(email)
        with self.state.connect() as db:
            db.execute("BEGIN")
            row = db.execute("SELECT active, previous FROM login_profiles WHERE email=?", (email,)).fetchone()
            ident = row[int(previous)] if row else None
            if not ident:
                raise failure("profile_missing", "No matching saved login version.")
            return ident, self._load(email, ident)

    def is_protected_on_disk(self, email, previous=False):
        email = email_key(email)
        with self.state.connect() as db:
            row = db.execute("SELECT active, previous FROM login_profiles WHERE email=?", (email,)).fetchone()
            ident = row[int(previous)] if row else None
        if not ident:
            return False
        try:
            obj = json.loads(self._path(ident).read_text(encoding="utf-8"))
            return _is_dpapi_envelope(obj)
        except (OSError, ValueError):
            return False

    def migrate_plaintext_profiles(self):
        """Transparently upgrade any legacy plaintext files in logins/ to Windows DPAPI."""
        if os.name != "nt":
            return {"upgraded": 0}
        upgraded = 0
        with self.state.connect() as db:
            rows = db.execute("SELECT email, active, previous FROM login_profiles").fetchall()
        for row in rows:
            email = row["email"]
            for col in ("active", "previous"):
                ident = row[col]
                if not ident:
                    continue
                path = self._path(ident)
                try:
                    raw_obj = json.loads(path.read_text(encoding="utf-8"))
                except (OSError, ValueError):
                    continue
                if _is_dpapi_envelope(raw_obj):
                    continue
                try:
                    payload = checked(raw_obj)
                    if payload["email"] != email:
                        continue
                    envelope = _encode_managed(payload)
                    new_ident = uuid4().hex
                    new_file = self._path(new_ident)
                    write_new(new_file, envelope)
                    with self.state.connect() as db:
                        db.execute("BEGIN IMMEDIATE")
                        cur = db.execute(f"SELECT {col} FROM login_profiles WHERE email=?", (email,)).fetchone()
                        if cur and cur[0] == ident:
                            db.execute(f"UPDATE login_profiles SET {col}=? WHERE email=?", (new_ident, email))
                            db.commit()
                            path.unlink(missing_ok=True)
                            upgraded += 1
                        else:
                            new_file.unlink(missing_ok=True)
                except (DomainError, OSError, sqlite3.Error):
                    continue
        return {"upgraded": upgraded}

    def save(self, payload, *, imported=False, auto=False, source_slot=None, expected=None, expected_absent=False, observation=None, overwrite_imported=False):
        payload = checked(payload)
        email = payload["email"]
        if observation is not None and observation["email"] != email:
            raise failure("usage_wrong_account", "The quota does not belong to this profile.")
        def check_source():
            if source_slot is not None and source_slot.get() != payload["windows"]:
                raise failure("backup_changed", "The live credential changed before the profile was saved.")
        discard = None
        with self.state.connect() as db:
            db.execute("BEGIN IMMEDIATE")
            if auto and (self.state._get(db, "profiles:auto") != "on" or
                         self.state._get(db, "profiles:skip:" + email) == "yes" or
                         not db.execute("SELECT 1 FROM accounts WHERE email=?", (email,)).fetchone()):
                return False
            check_source()
            row = db.execute("SELECT active, previous FROM login_profiles WHERE email=?", (email,)).fetchone()
            if expected_absent and row:
                raise failure("profile_changed", "A login was saved while this login task was running; nothing was overwritten.")
            if expected is not None:
                if not row or row[0] != expected:
                    raise failure("profile_changed", "The login profile changed during the query; retry.")
                if not db.execute("SELECT 1 FROM accounts WHERE email=?", (email,)).fetchone():
                    raise failure("account_missing", "The account was removed during the query.")
            if row:
                if self._load(email, row[0]) == payload:
                    if imported:
                        self._register(db, email)
                    if observation is not None:
                        self.state._record_quota(db, email, observation["snapshot"])
                    return False
                if imported and not overwrite_imported:
                    raise failure("profile_exists", "A different profile already exists. The existing login was kept.")
            ident = uuid4().hex
            self.directory.mkdir(parents=True, exist_ok=True)
            file = self._path(ident)
            write_new(file, _encode_managed(payload))
            try:
                check_source()
                db.execute("INSERT OR REPLACE INTO login_profiles VALUES (?,?,?)",
                           (email, ident, row[0] if row else None))
                if not auto and expected is None:
                    self._register(db, email)
                if observation is not None:
                    self.state._record_quota(db, email, observation["snapshot"])
                db.commit()
            except BaseException:
                file.unlink(missing_ok=True)
                raise
            discard = row[1] if row else None
        if discard:
            self._path(discard).unlink(missing_ok=True)
        return True

    def _register(self, db, email):
        db.execute("DELETE FROM metadata WHERE key=?", ("profiles:skip:" + email,))
        db.execute("INSERT OR IGNORE INTO accounts(email,alias,first_seen) VALUES (?,?,?)",
                   (email, email.split("@")[0][:48], self.state._now_stamp()))
        db.execute("DELETE FROM metadata WHERE key=?", ("removed:" + email,))

    def export(self, email, path, previous=False):
        try:
            write_new(Path(path), self.load(email, previous))
        except FileExistsError:
            raise failure("export_exists", "Choose a new file. No file was overwritten.") from None

    def forget(self, email):
        email = email_key(email)
        with self.state.connect() as db:
            db.execute("BEGIN IMMEDIATE")
            row = db.execute("SELECT active,previous FROM login_profiles WHERE email=?", (email,)).fetchone()
            db.execute("DELETE FROM login_profiles WHERE email=?", (email,))
            self.state._set(db, "profiles:skip:" + email, "yes")
        if row:
            for ident in filter(None, row):
                self._path(ident).unlink(missing_ok=True)


def inspect_recovery(library, slot=None):
    """Inspect durable switch transaction markers left by an interrupted or failed switch."""
    directory = library.recovery_dir
    if not directory.is_dir():
        return None
    markers = sorted(directory.glob("switch-*.json"))
    if not markers:
        return None
    marker = markers[0]
    tx_id = marker.stem
    try:
        tx = json.loads(marker.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {
            "id": tx_id,
            "marker": str(marker),
            "previous_email": None,
            "target_email": "未知目标",
            "created_at": None,
            "can_restore": False,
            "state": "severe",
            "message": "发现损坏的切换恢复事务记录，请确认当前登录状态后解除锁定。",
        }
    backup_name = tx.get("backup_file")
    backup_path = (directory / backup_name) if backup_name else None
    can_restore = False
    if tx.get("previous_present") and backup_path and backup_path.is_file():
        try:
            prev_payload = read_managed_file(backup_path)
            if _fingerprint_windows(prev_payload["windows"]) == tx.get("previous_fingerprint"):
                can_restore = True
        except (DomainError, OSError):
            can_restore = False
    state_kind = "pending"
    msg = f"上次切换（{tx.get('previous_email') or '空槽'} → {tx.get('target_email')}）未确认完成，后续切换已锁定。"
    if slot is not None:
        try:
            current = slot.get()
            fp = _fingerprint_windows(current)
            if fp == tx.get("target_fingerprint"):
                msg = f"当前系统凭据与上次切换目标（{tx.get('target_email')}）一致，可确认并解除锁定。"
            elif tx.get("previous_present") and fp == tx.get("previous_fingerprint"):
                msg = f"当前系统凭据仍是切换前账号（{tx.get('previous_email')}），可确认并解除锁定。"
            elif not tx.get("previous_present") and current is None:
                msg = "当前系统凭据仍为空，可确认并解除锁定。"
            else:
                state_kind = "severe"
                msg = "当前系统凭据与切换前后快照均不一致，未自动覆盖；请核对后恢复或解除锁定。"
        except (DomainError, OSError):
            state_kind = "severe"
    return {
        "id": tx.get("id", tx_id),
        "marker": str(marker),
        "backup": str(backup_path) if backup_path and backup_path.is_file() else None,
        "previous_email": tx.get("previous_email"),
        "target_email": tx.get("target_email"),
        "previous_present": bool(tx.get("previous_present")),
        "previous_fingerprint": tx.get("previous_fingerprint"),
        "target_fingerprint": tx.get("target_fingerprint"),
        "created_at": tx.get("created_at"),
        "can_restore": can_restore,
        "state": state_kind,
        "message": msg,
    }


def _archive_recovery_files(library, tx_id, marker_path, backup_path):
    dest = library.recovery_dir / "abandoned" / tx_id
    dest.mkdir(parents=True, exist_ok=True)
    for src in (backup_path, marker_path):
        if src and Path(src).is_file():
            shutil.move(str(src), str(dest / Path(src).name))


def abandon_recovery(library, tx_id):
    """Archive an unresolved recovery marker without deleting forensic data, unlocking switches."""
    with writer_lock():
        notice = inspect_recovery(library)
        if not notice or notice["id"] != tx_id:
            raise failure("recovery_missing", "The recovery transaction is no longer active.")
        _archive_recovery_files(library, tx_id, notice["marker"], notice["backup"])
        return {"abandoned": tx_id}


def restore_recovery(library, tx_id, slot, observe):
    """Restore the backed-up pre-switch credential from a pending recovery transaction."""
    with writer_lock():
        notice = inspect_recovery(library, slot)
        if not notice or notice["id"] != tx_id:
            raise failure("recovery_missing", "The recovery transaction is no longer active.")
        if not notice["can_restore"] or not notice["backup"]:
            raise failure("recovery_unavailable", "No verified pre-switch backup is available to restore.")
        prev_payload = read_managed_file(notice["backup"])
        if _fingerprint_windows(prev_payload["windows"]) != notice["previous_fingerprint"]:
            raise failure("backup_format", "Pre-switch backup fingerprint mismatch.")
        current = slot.get()
        fp = _fingerprint_windows(current)
        if fp not in {notice["target_fingerprint"], notice["previous_fingerprint"]} and current is not None:
            raise failure("backup_changed", "The system login was changed by another process; refusing to overwrite.")
        slot.put(prev_payload["windows"])
        if slot.get() != prev_payload["windows"]:
            raise failure("backup_changed", "System credential readback mismatch during recovery.")
        obs = observe()
        if obs["email"] != prev_payload["email"]:
            raise failure("switch_unverified", "Restored credential did not verify as the previous account.")
        _archive_recovery_files(library, tx_id, notice["marker"], notice["backup"])
        library.setting("intended", prev_payload["email"])
        return obs


def capture(slot, observe, expected=None):
    before = slot.get()
    if not before:
        raise failure("backup_empty", "No saved AGY login.")
    obs = observe()
    email = email_key(obs["email"])
    if expected and email != email_key(expected):
        raise failure("backup_wrong_account", "The current account differs from the requested account.")
    if slot.get() != before:
        raise failure("backup_changed", "The AGY credential changed during identity verification.")
    return obs, checked({"format": FORMAT, "email": email, "windows": before})


def refresh_one(library, email, agy=None, *, interval=None, cancel=None, on_wait=None, on_start=None):
    """Refresh a saved login in isolation; publish credentials and quota under one CAS."""
    email = email_key(email)
    ident, payload = library.checkout(email)
    with query_context(cancel=cancel, state_dir=library.state.path.parent):
        if interval is None:
            observation, renewed = query_profile(payload, agy)
        else:
            with interval.slot(cancel, on_wait):
                if on_start:
                    on_start()
                observation, renewed = query_profile(payload, agy)
    if observation["email"] != email or renewed["email"] != email:
        raise failure("usage_wrong_account", "The CLI returned a different account; nothing was saved.")
    updated = library.save(renewed, expected=ident, observation=observation)
    return observation | {"profile_updated": updated}


def refresh_many(library, emails, agy=None, *, on_result=None, cancel=None, interval=None, on_wait=None, on_start=None):
    """Sequential batch; one bad or missing login never prevents the next account."""
    results = []
    cancelled = False
    interval = interval if interval is not None else QueryInterval()
    for email in dict.fromkeys(emails):
        if cancel is not None and cancel.is_set():
            cancelled = True
            break
        try:
            obs = refresh_one(library, email, agy, interval=interval, cancel=cancel,
                              on_wait=(lambda seconds: on_wait(email, seconds)) if on_wait else None,
                              on_start=(lambda: on_start(email)) if on_start else None)
            result = {"email": email, "status": "updated" if obs["quota_ready"] else "error",
                      "quota_ready": obs["quota_ready"], "profile_updated": obs["profile_updated"]}
            if not obs["quota_ready"]:
                result["error"] = obs.get("quota_error", "usage_failed")
                if obs.get("verification_url"):
                    result["verification_url"] = obs["verification_url"]
        except DomainError as exc:
            if exc.code == "usage_cancelled":
                cancelled = True
                break
            result = {"email": email, "status": "skipped" if exc.code == "profile_missing" else "error",
                      "error": exc.code}
        except (OSError, sqlite3.Error) as exc:
            result = {"email": email, "status": "error",
                      "error": "profile_io" if isinstance(exc, OSError) else "state_unavailable"}
        # Account-bound verification links are transient UI actions, not CLI output/history.
        results.append({key: value for key, value in result.items() if key != "verification_url"})
        if on_result:
            on_result(result)
    return {"results": results, "updated": sum(r["status"] == "updated" for r in results),
            "failed": sum(r["status"] == "error" for r in results),
            "skipped": sum(r["status"] == "skipped" for r in results), "cancelled": cancelled}


def switch(library, target, expected, slot, observe):
    """expected=None authorizes only an empty slot; no unconditional overwrite.

    Writes a durable recovery transaction marker and pre-switch backup before mutating
    the Windows credential slot, matching CodexTools' crash-safe switch protocol.
    """
    target = email_key(target)
    expected = email_key(expected) if expected is not None else None
    with writer_lock():
        if inspect_recovery(library) is not None:
            raise failure("switch_recovery_pending", "An unresolved credential switch recovery is pending.")
        desired = library.load(target)["windows"]
        source = slot.get()
        if (source is None) != (expected is None):
            raise failure("switch_source", "The source login is not in the confirmed state.")
        if source is not None:
            obs, original = capture(slot, observe, expected)
            if source != original["windows"]:
                raise failure("backup_changed", "The original login changed.")
            library.save(original, source_slot=slot)
            if expected == target:
                library.setting("intended", target)
                return obs
        if slot.get() != source:
            raise failure("backup_changed", "The source changed before the switch. Nothing was written.")

        tx_id = f"switch-{datetime.now(timezone.utc).strftime('%Y%m%d%H%M%S')}-{uuid4().hex[:8]}"
        marker_path = library.recovery_dir / f"{tx_id}.json"
        backup_name = f"{tx_id}.backup" if source is not None else None
        backup_path = (library.recovery_dir / backup_name) if backup_name else None
        if source is not None and backup_path is not None:
            library.recovery_dir.mkdir(parents=True, exist_ok=True)
            _write_atomic_json(backup_path, _encode_managed({"format": FORMAT, "email": expected, "windows": source}))
        _write_atomic_json(marker_path, {
            "version": 1,
            "id": tx_id,
            "previous_email": expected,
            "target_email": target,
            "previous_present": source is not None,
            "previous_fingerprint": _fingerprint_windows(source),
            "target_fingerprint": _fingerprint_windows(desired),
            "backup_file": backup_name,
            "created_at": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        })

        def finalize_recovery():
            marker_path.unlink(missing_ok=True)
            if backup_path is not None:
                backup_path.unlink(missing_ok=True)

        slot.put(desired)
        try:
            if slot.get() != desired:
                raise failure("backup_changed", "The system login was changed concurrently.")
            obs = observe()
            if obs["email"] != target:
                raise failure("switch_identity", "The new CLI returned a different identity.")
        except (DomainError, OSError) as exc:
            if source is None and slot.clear_if_unchanged(desired):
                finalize_recovery()
                raise failure("switch_empty_restored", "Target verification failed; the slot is empty again.") from exc
            if source is not None and slot.get() == desired:
                slot.put(source)
                # A setter or a byte comparison alone does not prove the old login is usable.
                try:
                    restored = observe()["email"] == expected
                except (DomainError, OSError):
                    restored = False
                if restored:
                    finalize_recovery()
                    raise failure("switch_reverted", "Target verification failed; original identity reverified.") from exc
            # Keep recovery marker and backup intact when verification/rollback is unresolved!
            raise failure("switch_unverified", "Target not verified. No further login was overwritten.") from exc
        # The CLI may have renewed the old access token. Only associate the newer
        # bytes with the target after a stable, independent observation.
        if slot.get() != desired:
            try:
                obs, renewed = capture(slot, observe, target)
            except (DomainError, OSError) as exc:
                raise failure("switch_unverified", "The login changed during renewal; refresh before retrying.") from exc
            library.save(renewed, source_slot=slot)
        finalize_recovery()
        library.setting("intended", target)
        return obs
