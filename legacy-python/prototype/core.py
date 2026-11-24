"""Shared services for the offline prototype."""

import json
import os
import re
import sqlite3
import subprocess
from contextlib import closing, contextmanager
from datetime import datetime, timedelta, timezone
from pathlib import Path
from uuid import UUID

VERSION = "1.0.0"
DEMO_CONVERSATION = "71fa162c-6eee-4ed8-a820-9590ed3c11cf"
SWITCH_STEPS = [
    "Let running tasks finish and open the official agy terminal.",
    "Enter /logout yourself only if ready to clear the current saved sign-in.",
    "Open agy again and sign in through Google with the intended account.",
    "Verify the identity in agy; use /usage for its live quota.",
]


class DomainError(ValueError):
    def __init__(self, code, message):
        super().__init__(message)
        self.code = code


def email_key(value):
    if not isinstance(value, str) or not re.fullmatch(r"[^@\s]+@[^@\s]+\.[^@\s]+", value.strip()):
        raise DomainError("invalid_email", "Enter an email address.")
    return value.strip().casefold()


def label(value):
    if not isinstance(value, str) or not value.strip() or len(value.strip()) > 64 or not value.strip().isprintable():
        raise DomainError("invalid_label", "Enter a printable label of 1 to 64 characters.")
    return value.strip()


def conversation_id(value):
    try:
        return str(UUID(value))
    except (AttributeError, ValueError, TypeError):
        raise DomainError("invalid_conversation_id", "Use the exact conversation UUID.") from None


def quota_snapshot(raw):
    if not isinstance(raw, dict):
        return {}
    result = {}
    for key, bucket in raw.items():
        if not isinstance(key, str) or not key.isprintable() or not isinstance(bucket, dict):
            continue
        fraction, amount, reset = (bucket.get(k) for k in ("remaining_fraction", "remaining_amount", "reset_time"))
        try:
            dt = datetime.fromisoformat(reset) if isinstance(reset, str) else None
            reset = dt.isoformat() if dt is not None and dt.tzinfo is not None else None
        except ValueError:
            reset = None
        result[key] = {
            "remaining_fraction": fraction if type(fraction) in (int, float) and 0 <= fraction <= 1 else None,
            "remaining_amount": amount if type(amount) in (int, float) and 0 <= amount < float("inf") else None,
            "reset_time": reset,
            "disabled": bucket.get("disabled") is True,
        }
    return result


def status_snapshot(payload):
    if payload.get("product") != "antigravity":
        raise DomainError("invalid_status_source", "Expected an Antigravity status line payload.")
    tier = payload.get("plan_tier")
    try:
        source = conversation_id(payload.get("conversation_id") or payload.get("session_id"))
    except DomainError:
        source = None
    return {
        "captured_at": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        "plan_tier": tier if isinstance(tier, str) and tier.isprintable() else None,
        "conversation_id": source,
        "quota": quota_snapshot(payload.get("quota")),
    }


class State:
    def __init__(self, directory):
        path = Path(directory)
        path.mkdir(parents=True, exist_ok=True)
        self.path = path / "prototype.sqlite3"
        with self.connect() as db:
            try:
                db.execute("PRAGMA journal_mode=WAL")
            except sqlite3.Error:
                pass
            db.executescript("""
                CREATE TABLE IF NOT EXISTS accounts(
                    email TEXT PRIMARY KEY, alias TEXT NOT NULL, snapshot TEXT
                );
                CREATE TABLE IF NOT EXISTS metadata(key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS login_profiles(email TEXT PRIMARY KEY, active TEXT NOT NULL, previous TEXT);
                CREATE TABLE IF NOT EXISTS bindings(conversation TEXT PRIMARY KEY, alias TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS demo_deliveries(
                    conversation TEXT NOT NULL, turn TEXT NOT NULL, status TEXT NOT NULL,
                    PRIMARY KEY(conversation, turn)
                );
            """)
            cols = {row["name"] for row in db.execute("PRAGMA table_info(accounts)")}
            if "first_seen" not in cols:
                db.execute("ALTER TABLE accounts ADD COLUMN first_seen TEXT")
                # Backfill existing rows with stable deterministic order
                rows = db.execute("SELECT rowid, email FROM accounts ORDER BY rowid").fetchall()
                base = datetime.now(timezone.utc)
                for idx, row in enumerate(rows):
                    stamp = (base + timedelta(microseconds=idx)).isoformat(timespec="microseconds")
                    db.execute("UPDATE accounts SET first_seen=? WHERE email=?", (stamp, row["email"]))

    @contextmanager
    def connect(self):
        with closing(sqlite3.connect(self.path, timeout=5.0)) as db, db:
            db.row_factory = sqlite3.Row
            try:
                db.execute("PRAGMA busy_timeout=5000")
            except sqlite3.Error:
                pass
            yield db

    @staticmethod
    def _now_stamp():
        return datetime.now(timezone.utc).isoformat(timespec="microseconds")

    def get_setting(self, key, default=None):
        with self.connect() as db:
            return self._get(db, "setting:" + key, default)

    def set_setting(self, key, value):
        with self.connect() as db:
            if value is None:
                db.execute("DELETE FROM metadata WHERE key=?", ("setting:" + key,))
            else:
                self._set(db, "setting:" + key, str(value))

    def last_query_finished(self):
        raw = self.get_setting("last_query_finished")
        if not raw:
            return 0.0
        try:
            return float(raw)
        except ValueError:
            return 0.0

    def mark_query_finished(self, epoch_seconds):
        with self.connect() as db:
            db.execute("BEGIN IMMEDIATE")
            current = self._get(db, "setting:last_query_finished")
            try:
                prev = float(current) if current else 0.0
            except ValueError:
                prev = 0.0
            if epoch_seconds > prev:
                self._set(db, "setting:last_query_finished", f"{epoch_seconds:.3f}")

    @staticmethod
    def _get(db, key, default=None):
        row = db.execute("SELECT value FROM metadata WHERE key=?", (key,)).fetchone()
        return row["value"] if row else default

    @staticmethod
    def _set(db, key, value):
        db.execute("INSERT OR REPLACE INTO metadata VALUES(?,?)", (key, value))

    def ensure_mode(self, mode):
        with self.connect() as db:
            db.execute("BEGIN IMMEDIATE")
            current = self._get(db, "profile")
            if (current is not None and current != mode) or (mode == "live" and self._get(db, "demo_seeded") == "yes"):
                raise DomainError("profile_mismatch", "Use separate state folders for live and demo data.")
            if current is None:
                self._set(db, "profile", mode)

    def accounts(self):
        with self.connect() as db:
            db.execute("BEGIN")
            observed = self._get(db, "last_identity", "")
            observer_status = self._get(db, "observer_status")
            observer_id = self._get(db, "active_observer")
            last_live = self._get(db, "last_live_observation")
            default = self._get(db, "last_default_observation")
            rows = db.execute(
                "SELECT email, alias, snapshot, first_seen FROM accounts "
                "ORDER BY COALESCE(first_seen, ''), alias COLLATE NOCASE, email"
            ).fetchall()
        result = {"last_observed_email": observed or None, "accounts": [
            {"email": r["email"], "alias": r["alias"], "snapshot": json.loads(r["snapshot"]) if r["snapshot"] else None}
            for r in rows
        ]}
        if default:
            result["last_default_observation"] = json.loads(default)
        if observer_status:
            result["observer_status"] = observer_status
        if observer_id:
            result["observer_id"] = observer_id
        if last_live:
            event = json.loads(last_live)
            result["last_live_observation"] = {
                "email": event["email"], "captured_at": event["snapshot"]["captured_at"],
                "plan_tier": event["snapshot"]["plan_tier"], "quota_ready": bool(event["snapshot"]["quota"]),
            }
        return result

    def catalog(self):
        with self.connect() as db:
            return [dict(row) for row in db.execute("SELECT email, alias FROM accounts ORDER BY email")]

    def merge_catalog(self, entries):
        stamp = self._now_stamp()
        with self.connect() as db:
            added = db.executemany(
                "INSERT OR IGNORE INTO accounts(email, alias, first_seen) VALUES(?,?,?)",
                [(email, alias, stamp) for email, alias in entries],
            ).rowcount
            db.executemany("DELETE FROM metadata WHERE key=?", [(f"removed:{key}",) for key, _ in entries])
        return {"added": added, "skipped_existing": len(entries) - added}

    def add_account(self, email, alias):
        key = email_key(email)
        with self.connect() as db:
            row = db.execute(
                "INSERT OR IGNORE INTO accounts(email, alias, first_seen) VALUES(?,?,?)",
                (key, label(alias), self._now_stamp()),
            )
            if not row.rowcount:
                raise DomainError("account_exists", "This account is already recorded.")
            db.execute("DELETE FROM metadata WHERE key=?", (f"removed:{key}",))
        return {"email": key}

    def rename_account(self, email, alias):
        key = email_key(email)
        with self.connect() as db:
            row = db.execute("UPDATE accounts SET alias=? WHERE email=?", (label(alias), key))
            if not row.rowcount:
                raise DomainError("account_missing", "This account is not recorded.")
        return {"email": key}

    def remove_account(self, email, *, for_undo=False):
        key = email_key(email)
        with self.connect() as db:
            db.execute("BEGIN IMMEDIATE")
            if for_undo:
                before = db.execute("SELECT * FROM accounts WHERE email=?", (key,)).fetchone()
            row = db.execute("DELETE FROM accounts WHERE email=?", (key,))
            if not row.rowcount:
                raise DomainError("account_missing", "This account is not recorded.")
            self._set(db, f"removed:{key}", "yes")
            if self._get(db, "last_identity") == key:
                self._set(db, "last_identity", "")
            event = self._get(db, "last_live_observation")
            if event and json.loads(event)["email"] == key:
                db.execute("DELETE FROM metadata WHERE key='last_live_observation'")
        return dict(before) if for_undo else {"removed": True}

    def restore_removed(self, entry):
        key = entry["email"]
        with self.connect() as db:
            db.execute("BEGIN IMMEDIATE")
            if not self._get(db, f"removed:{key}") or not db.execute(
                    "INSERT OR IGNORE INTO accounts(email,alias,snapshot,first_seen) VALUES(?,?,?,?)",
                    (key, entry["alias"], entry["snapshot"], entry.get("first_seen") or self._now_stamp())).rowcount:
                raise DomainError("undo_changed", "The local record has changed since removal.")
            db.execute("DELETE FROM metadata WHERE key=?", (f"removed:{key}",))
        return {"email": key}


    def capture_status(self, payload):
        snapshot = status_snapshot(payload)
        try:
            key = email_key(payload.get("email"))
        except DomainError:
            key = ""
        with self.connect() as db:
            # Replace the whole account observation; never mix buckets from multiple sessions.
            result = db.execute("UPDATE accounts SET snapshot=? WHERE email=?", (json.dumps(snapshot), key))
            self._set(db, "last_identity", key if result.rowcount else "")
        return {"status": "recorded" if result.rowcount else "unrecognized_account"}

    def record_default(self, observation):
        """Record a native quota query only under the identity from the same invocation."""
        email = email_key(observation["email"])
        snapshot = observation["snapshot"].copy()
        with self.connect() as db:
            db.execute("BEGIN IMMEDIATE")
            if self._get(db, f"removed:{email}") != "yes":
                db.execute("INSERT OR IGNORE INTO accounts(email,alias,first_seen) VALUES(?,?,?)",
                           (email, email.split("@", 1)[0][:48], self._now_stamp()))
            self._record_quota(db, email, snapshot)
            prior = self._get(db, "last_default_observation")
            previous_default = json.loads(prior) if prior else None
            if not previous_default or snapshot["captured_at"] >= previous_default["captured_at"]:
                self._set(db, "last_default_observation", json.dumps(
                    {"email": email, "captured_at": snapshot["captured_at"]}))
        return observation

    @staticmethod
    def _record_quota(db, email, snapshot):
        """Update an existing card, without changing the default identity or reviving it."""
        snapshot = snapshot.copy()
        row = db.execute("SELECT snapshot FROM accounts WHERE email=?", (email,)).fetchone()
        previous = json.loads(row["snapshot"]) if row and row["snapshot"] else None
        if row and snapshot["quota"] and (not previous or snapshot["captured_at"] >= previous["captured_at"]):
            if previous and snapshot["plan_tier"] is None:
                snapshot["plan_tier"] = previous["plan_tier"]
            db.execute("UPDATE accounts SET snapshot=? WHERE email=?", (json.dumps(snapshot), email))

    def _forget_live_identity(self, db):
        db.execute("DELETE FROM metadata WHERE key='last_live_observation'")
        self._set(db, "last_identity", "")

    def start_observer(self, observer, capture):
        with self.connect() as db:
            db.execute("BEGIN IMMEDIATE")
            self._set(db, "active_observer", observer)
            self._set(db, "observer_status", "waiting" if capture else "manual")
            db.execute("DELETE FROM metadata WHERE key='observer_runtime'")
            self._forget_live_identity(db)

    def remember_observer_runtime(self, observer, pid, created):
        with self.connect() as db:
            db.execute("BEGIN IMMEDIATE")
            if self._get(db, "active_observer") == observer:
                self._set(db, "observer_runtime", json.dumps([pid, created]))

    def observer_runtime(self):
        with self.connect() as db:
            db.execute("BEGIN")
            observer = self._get(db, "active_observer")
            runtime = self._get(db, "observer_runtime")
        if observer and runtime:
            pid, created = json.loads(runtime)
            return observer, pid, created
        return None

    def finish_observer(self, observer):
        with self.connect() as db:
            db.execute("BEGIN IMMEDIATE")
            if self._get(db, "active_observer") == observer:
                self._set(db, "active_observer", "")
                self._set(db, "observer_status", "closed")
                db.execute("DELETE FROM metadata WHERE key='observer_runtime'")
                self._forget_live_identity(db)

    def observe_live(self, payload, observer=None):
        snapshot = status_snapshot(payload)
        try:
            key = email_key(payload.get("email"))
        except DomainError:
            key = None
        with self.connect() as db:
            db.execute("BEGIN IMMEDIATE")
            active = self._get(db, "active_observer")
            if active == "" or active != observer:
                return {"status": "stale_observer"}
            if not key:
                if payload.get("agent_state") == "authenticating":
                    self._set(db, "observer_status", "sign_in")
                    self._forget_live_identity(db)
                    return {"status": "sign_in_required"}
                return {"status": "waiting_for_identity"}
            # An early status-line callback can report an email before /usage has loaded quota.
            self._set(db, "observer_status", "observed")
            self._set(db, "last_live_observation", json.dumps({"email": key, "snapshot": snapshot}))
            registered = db.execute("SELECT 1 FROM accounts WHERE email=?", (key,)).fetchone() is not None
            self._set(db, "last_identity", key if registered else "")
            if registered and snapshot["quota"]:
                db.execute("UPDATE accounts SET snapshot=? WHERE email=?", (json.dumps(snapshot), key))
        return {"status": "quota_recorded" if registered and snapshot["quota"] else
                "waiting_for_quota" if registered else "unregistered_account"}

    def complete_account_action(self, observer, action, target=None):
        """Complete an explicit GUI action from the matching official session only."""
        if action not in {"connect", "new", "switch"}:
            raise ValueError("Unknown account action.")
        with self.connect() as db:
            db.execute("BEGIN IMMEDIATE")
            if not observer or self._get(db, "active_observer") != observer:
                return {"status": "stale"}
            raw = self._get(db, "last_live_observation")
            if not raw:
                return {"status": "waiting"}
            event = json.loads(raw)
            email = event["email"]
            existing = db.execute("SELECT 1 FROM accounts WHERE email=?", (email,)).fetchone() is not None
            if (action == "switch" or (action == "new" and target)) and email != target:
                return {"status": "wrong_account"}
            if action == "switch":
                if not existing:
                    return {"status": "account_removed"}
            elif action == "new" and existing:
                return {"status": "known_account"}
            if not existing:
                alias = email.split("@", 1)[0][:48]
                alias = alias if alias.isprintable() else "Agy"
                snapshot = event["snapshot"]
                db.execute("INSERT INTO accounts(email,alias,snapshot,first_seen) VALUES(?,?,?,?)",
                           (email, alias, json.dumps(snapshot) if snapshot["quota"] else None, self._now_stamp()))
            db.execute("DELETE FROM metadata WHERE key=?", (f"removed:{email}",))
            self._set(db, "last_identity", email)
        return {"status": "confirmed", "email": email, "added": not existing}

    def register_observed(self, email, alias):
        key, nickname = email_key(email), label(alias)
        with self.connect() as db:
            db.execute("BEGIN IMMEDIATE")
            raw = self._get(db, "last_live_observation")
            event = json.loads(raw) if raw else None
            if not event or key != event["email"]:
                raise DomainError("identity_changed", "The observed identity changed. Check it again before adding.")
            snapshot = event["snapshot"]
            added = db.execute("INSERT OR IGNORE INTO accounts(email,alias,snapshot,first_seen) VALUES(?,?,?,?)",
                               (key, nickname, json.dumps(snapshot) if snapshot["quota"] else None, self._now_stamp()))
            if not added.rowcount:
                raise DomainError("account_exists", "This account is already recorded.")
            db.execute("DELETE FROM metadata WHERE key=?", (f"removed:{key}",))
            self._set(db, "last_identity", key)
        return {"email": key}

    def bindings(self):
        with self.connect() as db:
            return [dict(row) for row in db.execute("SELECT * FROM bindings ORDER BY alias")]

    def bind(self, conversation, alias):
        cid = conversation_id(conversation)
        with self.connect() as db:
            db.execute("INSERT OR REPLACE INTO bindings VALUES(?,?)", (cid, label(alias)))
        return {"conversation": cid}

    def unbind(self, conversation):
        cid = conversation_id(conversation)
        with self.connect() as db:
            db.execute("DELETE FROM bindings WHERE conversation=?", (cid,))
        return {"conversation": cid}

    def preview_hook(self, event):
        if (event.get("terminationReason") not in {"NO_TOOL_CALL", "model_stop"}
                or event.get("fullyIdle") is not True or event.get("error")
                or event.get("continuationActive") is True):
            return {"status": "ignored", "reason": "not_normal_and_idle"}
        cid = conversation_id(event.get("conversationId"))
        with self.connect() as db:
            row = db.execute("SELECT alias FROM bindings WHERE conversation=?", (cid,)).fetchone()
        if not row:
            return {"status": "ignored", "reason": "not_bound"}
        return {"status": "preview_only", "reason": "main_turn_identity_not_verified",
                "message": f"AGY 任务已完成 · {row['alias']}"}

    def simulate_notification(self, turn, outcome="delivered"):
        if not isinstance(turn, str) or not turn.strip() or outcome not in {"delivered", "unknown"}:
            raise DomainError("invalid_demo_notification", "Enter a demo turn and valid outcome.")
        with self.connect() as db:
            db.execute("BEGIN IMMEDIATE")
            if not db.execute("SELECT 1 FROM bindings WHERE conversation=?", (DEMO_CONVERSATION,)).fetchone():
                return {"status": "ignored", "reason": "not_bound", "simulated": True}
            row = db.execute("INSERT OR IGNORE INTO demo_deliveries VALUES(?,?,?)", (DEMO_CONVERSATION, turn, "unknown"))
            if not row.rowcount:
                previous = db.execute(
                    "SELECT status FROM demo_deliveries WHERE conversation=? AND turn=?", (DEMO_CONVERSATION, turn)
                ).fetchone()
                return {"status": "duplicate", "previous": previous["status"], "simulated": True}
        if outcome == "delivered":
            with self.connect() as db:
                db.execute("UPDATE demo_deliveries SET status=? WHERE conversation=? AND turn=?",
                           (outcome, DEMO_CONVERSATION, turn))
        return {"status": outcome, "simulated": True}

    def demo_update_status(self):
        with self.connect() as db:
            return {"path": r"C:\AGY 演示目录\bin\agy.exe", "installed": self._get(db, "demo_version", "1.5.14"),
                    "last_result": self._get(db, "demo_update_result"), "simulated": True}

    def simulate_update(self, scenario="ready"):
        if scenario not in {"ready", "busy", "failed", "unknown"}:
            raise DomainError("invalid_demo_update", "Expected ready, busy, failed, or unknown.")
        with self.connect() as db:
            db.execute("BEGIN IMMEDIATE")
            before = self._get(db, "demo_version", "1.5.14")
            after = "1.5.15" if scenario == "ready" else before
            result = {"ready": "updated" if after != before else "unchanged",
                      "busy": "busy", "failed": "failed", "unknown": "unknown"}[scenario]
            self._set(db, "demo_version", after)
            self._set(db, "demo_update_result", result)
        return {"before": before, "after": None if result == "unknown" else after,
                "status": result, "simulated": True}

    def seed_demo(self):
        with self.connect() as db:
            db.execute("BEGIN IMMEDIATE")
            if self._get(db, "demo_seeded") == "yes":
                return
            db.executemany("INSERT OR IGNORE INTO accounts(email,alias,snapshot) VALUES(?,?,?)", [
                (email, alias, json.dumps(demo_snapshot(email))) for email, alias in [
                    ("personal@example.test", "个人 · 演示"), ("studio@example.test", "工作室 · 演示")
                ]
            ])
            db.execute("INSERT OR IGNORE INTO bindings VALUES(?,?)", (DEMO_CONVERSATION, "方案评审"))
            self._set(db, "last_identity", "personal@example.test")
            self._set(db, "demo_seeded", "yes")

    def demo_identity(self, email):
        key = email_key(email)
        source = demo_snapshot(key)
        source.update(product="antigravity", email=key)
        return self.capture_status(source)


def demo_snapshot(email):
    personal = email == "personal@example.test"
    now = datetime.now(timezone.utc)
    return {
        "captured_at": now.isoformat(timespec="seconds"),
        "plan_tier": "Pro" if personal else "Free",
        "conversation_id": DEMO_CONVERSATION if personal else "7b64f3be-efce-44f9-83de-064cd6f71d20",
        "quota": quota_snapshot({
            "gemini-five-hour": {"remaining_fraction": .78 if personal else .31,
                                 "reset_time": (now + timedelta(hours=2, minutes=40)).isoformat(timespec="seconds")},
            "gemini-weekly": {"remaining_fraction": .62 if personal else .49,
                              "reset_time": (now + timedelta(days=3)).isoformat(timespec="seconds")},
        }),
    }


def locate_agy(selected=None):
    if selected is not None:
        selected = Path(selected)
        if not selected.is_absolute() or selected.name.lower() != "agy.exe":
            raise DomainError("invalid_cli_path", "Select an absolute path to agy.exe.")
    else:
        local = Path(os.environ.get("LOCALAPPDATA", str(Path.home() / "AppData" / "Local")))
        candidates = [Path(entry) / "agy.exe" for entry in os.get_exec_path() if Path(entry).is_absolute()]
        selected = next((path for path in candidates if path.is_file()), local / "agy" / "bin" / "agy.exe")
    if not selected.is_file():
        raise DomainError("agy_not_found", "agy.exe was not found.")
    return selected


def probe(selected=None):
    """Read one CLI version; never invoke update, sign-in, or the TUI."""
    selected = locate_agy(selected)
    try:
        run = subprocess.run([str(selected), "--version"], capture_output=True, text=True,
                             encoding="utf-8", errors="replace", timeout=8,
                             creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    except (subprocess.TimeoutExpired, OSError):
        raise DomainError("version_probe_failed", "Could not run agy.exe --version.") from None
    version = run.stdout.strip()
    if run.returncode != 0 or not re.fullmatch(r"\d+\.\d+\.\d+(?:[-+][a-zA-Z0-9.-]+)?", version):
        raise DomainError("version_unrecognized", "agy.exe did not return a recognized version.")
    return {"path": str(selected), "version": version, "mode": "read_only"}
