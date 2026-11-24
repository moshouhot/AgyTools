"""Antigravity Stop-hook Telegram notifications: DPAPI credentials, unknown-first dedupe, workspace hooks.

Modeled on CodexTools.Notifications (NotificationCore, Credentials, TelegramTransport, StateStore)
and aligned strictly with Antigravity CLI's official `hooks.json` / `Stop` event contract.
"""

import base64
import difflib
import hashlib
import json
import os
import shutil
import subprocess
import sys
import tempfile
import urllib.error
import urllib.request
from contextlib import contextmanager
from datetime import datetime, timezone
from pathlib import Path
from uuid import UUID

import win_crypto
from core import DomainError, conversation_id, label

HOOK_NAME = "agytools-telegram"
DPAPI_ENTROPY = b"agytools.telegram.v1"
VALID_STOP_REASONS = {"NO_TOOL_CALL", "model_stop"}


class DeliveryError(DomainError):
    def __init__(self, status: str, message: str):
        super().__init__(f"telegram_{status}", message)
        self.status = status


def _atomic_write_json(path: Path, obj: object) -> None:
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


@contextmanager
def _file_lock(lock_path: Path):
    lock_path = Path(lock_path)
    lock_path.parent.mkdir(parents=True, exist_ok=True)
    with lock_path.open("a+b") as handle:
        handle.seek(0)
        try:
            if os.name == "nt":
                import msvcrt
                msvcrt.locking(handle.fileno(), msvcrt.LK_LOCK, 1)
            else:
                import fcntl
                fcntl.flock(handle, fcntl.LOCK_EX)
        except OSError:
            raise DomainError("telegram_busy", "Telegram state file is busy.") from None
        try:
            yield
        finally:
            try:
                handle.seek(0)
                if os.name == "nt":
                    import msvcrt
                    msvcrt.locking(handle.fileno(), msvcrt.LK_UNLCK, 1)
                else:
                    import fcntl
                    fcntl.flock(handle, fcntl.LOCK_UN)
            except OSError:
                pass


def validate_credentials(bot_token: str, chat_id: str) -> tuple[str, str]:
    token = (bot_token or "").strip()
    chat = (chat_id or "").strip()
    if (not token or ":" not in token
            or any(not (c.isascii() and (c.isalnum() or c in ":_-")) for c in token)):
        raise DeliveryError("failed", "Bot Token 格式无效。")
    if not chat or any(c.isspace() for c in chat):
        raise DeliveryError("failed", "Chat ID 无效或为空。")
    return token, chat


class TelegramCredentials:
    """DPAPI-protected Telegram Bot Token + Chat ID storage (CurrentUser scope on Windows)."""

    def __init__(self, state_dir: Path | str):
        self.directory = Path(state_dir) / "telegram"
        self.path = self.directory / "credentials.json"
        self.lock_path = self.directory / "credentials.lock"

    def save(self, bot_token: str, chat_id: str) -> None:
        token, chat = validate_credentials(bot_token, chat_id)
        raw = json.dumps({"bot_token": token, "chat_id": chat}, separators=(",", ":")).encode("utf-8")
        if os.name == "nt":
            try:
                cipher = win_crypto.dpapi_protect(raw, entropy=DPAPI_ENTROPY)
            except OSError:
                raise DeliveryError("failed", "Windows DPAPI 无法加密 Telegram 凭据。") from None
            doc = {"version": 1, "dpapi": base64.b64encode(cipher).decode("ascii")}
        else:
            doc = {"version": 1, "plain": base64.b64encode(raw).decode("ascii")}
        with _file_lock(self.lock_path):
            _atomic_write_json(self.path, doc)

    def clear(self) -> None:
        with _file_lock(self.lock_path):
            self.path.unlink(missing_ok=True)

    def load_stored(self) -> tuple[str, str]:
        if not self.path.is_file():
            return "", ""
        try:
            doc = json.loads(self.path.read_text(encoding="utf-8"))
            if doc.get("version") != 1:
                raise ValueError
            if "dpapi" in doc:
                cipher = base64.b64decode(doc["dpapi"].encode("ascii"), validate=True)
                raw = win_crypto.dpapi_unprotect(cipher, entropy=DPAPI_ENTROPY)
            elif "plain" in doc and os.name != "nt":
                raw = base64.b64decode(doc["plain"].encode("ascii"), validate=True)
            else:
                raise ValueError
            data = json.loads(raw.decode("utf-8"))
            return str(data.get("bot_token") or ""), str(data.get("chat_id") or "")
        except Exception:
            raise DeliveryError("failed", "本机 Telegram 凭据无法解密，请在原 Windows 用户下重新配置。") from None

    def is_configured(self) -> bool:
        try:
            token, chat = self.get()
            return bool(token and chat)
        except DeliveryError:
            return False

    def get(self) -> tuple[str, str]:
        token = os.environ.get("AGYTOOLS_TG_BOT_TOKEN", "").strip()
        chat = os.environ.get("AGYTOOLS_TG_CHAT_ID", "").strip()
        if not token and not chat:
            token, chat = self.load_stored()
        return validate_credentials(token, chat)


def discover_conversations(brain_dir: Path | str | None = None, *, limit: int = 30) -> list[dict]:
    """Read-only discovery of recent Antigravity CLI conversations from ~/.gemini/antigravity-cli/brain."""
    root = Path(brain_dir) if brain_dir is not None else (Path.home() / ".gemini" / "antigravity-cli" / "brain")
    if not root.is_dir():
        return []
    found = []
    try:
        entries = list(root.iterdir())
    except OSError:
        return []
    for item in entries:
        if not item.is_dir():
            continue
        try:
            cid = str(UUID(item.name))
        except ValueError:
            continue
        transcript = item / ".system_generated" / "logs" / "transcript.jsonl"
        try:
            stat = transcript.stat() if transcript.is_file() else item.stat()
            mtime = stat.st_mtime
        except OSError:
            continue
        found.append({
            "conversation_id": cid,
            "updated_at": datetime.fromtimestamp(mtime, tz=timezone.utc).isoformat(timespec="seconds"),
            "has_transcript": transcript.is_file(),
            "_mtime": mtime,
        })
    found.sort(key=lambda r: r["_mtime"], reverse=True)
    return [{k: v for k, v in row.items() if k != "_mtime"} for row in found[:limit]]


def _transcript_turn_fingerprint(transcript_path: str | None) -> str | None:
    if not transcript_path or not isinstance(transcript_path, str):
        return None
    path = Path(transcript_path)
    if not path.is_file():
        return None
    try:
        # Read bounded tail + line count to distinguish turns across restarts without persisting content.
        size = path.stat().st_size
        with path.open("rb") as stream:
            if size > 65536:
                stream.seek(size - 65536)
            tail = stream.read(65536)
        lines = [ln for ln in tail.splitlines() if ln.strip()]
        if not lines:
            return None
        digest = hashlib.sha256(lines[-1]).hexdigest()[:16]
        return f"tx:{size}:{digest}"
    except OSError:
        return None


def compute_turn_key(event: dict) -> str:
    """Derive a stable turn key combining transcript progress (if present) and executionNum."""
    fp = _transcript_turn_fingerprint(event.get("transcriptPath"))
    exec_num = event.get("executionNum")
    if fp and isinstance(exec_num, int):
        return f"exec:{exec_num}:{fp}"
    if fp:
        return fp
    if isinstance(exec_num, int):
        return f"exec:{exec_num}"
    # Deterministic fallback for synthetic events without executionNum or transcript
    canonical = json.dumps(
        {k: event.get(k) for k in ("conversationId", "terminationReason", "hookEventName")},
        sort_keys=True,
    ).encode("utf-8")
    return "evt:" + hashlib.sha256(canonical).hexdigest()[:16]


def evaluate_stop_event(event: dict, bindings_map: dict[str, str], *, enabled: bool = True) -> dict:
    """Validate an Antigravity Stop hook event against safety rules and explicit conversation bindings.

    Never copies prompts, model output, emails, or filesystem paths into the outbound message.
    """
    if not enabled:
        return {"status": "ignored", "reason": "disabled"}
    if not isinstance(event, dict):
        return {"status": "ignored", "reason": "invalid_event"}
    if (event.get("terminationReason") not in VALID_STOP_REASONS
            or event.get("fullyIdle") is not True
            or bool(event.get("error"))
            or event.get("continuationActive") is True):
        return {"status": "ignored", "reason": "not_normal_and_idle"}
    try:
        cid = conversation_id(event.get("conversationId"))
    except DomainError:
        return {"status": "ignored", "reason": "invalid_conversation_id"}
    alias = bindings_map.get(cid)
    if not alias:
        return {"status": "ignored", "reason": "not_bound"}
    turn_key = compute_turn_key(event)
    now_local = datetime.now().astimezone().strftime("%H:%M:%S")
    message = f"AGY 任务已完成 · {alias}\n时间：{now_local}"
    return {
        "status": "ready",
        "conversation_id": cid,
        "alias": alias,
        "turn_key": turn_key,
        "message": message,
    }


def send_telegram_message(text: str, creds: TelegramCredentials, *, opener=None, timeout: float = 8.0) -> int:
    """Send one Telegram Bot API message with a strict timeout; classifies 4xx=failed, 5xx/net=unknown."""
    token, chat_id = creds.get()
    url = f"https://api.telegram.org/bot{token}/sendMessage"
    body = json.dumps({"chat_id": chat_id, "text": text}, ensure_ascii=False).encode("utf-8")
    req = urllib.request.Request(url, data=body, headers={"Content-Type": "application/json"}, method="POST")
    open_fn = opener if opener is not None else urllib.request.urlopen
    try:
        with open_fn(req, timeout=timeout) as resp:
            status_code = getattr(resp, "status", 200)
            raw = resp.read(65536).decode("utf-8", errors="replace")
    except urllib.error.HTTPError as exc:
        if 400 <= exc.code < 500:
            raise DeliveryError("failed", f"Telegram HTTP {exc.code}") from None
        raise DeliveryError("unknown", f"Telegram HTTP {exc.code}（结果未知，不自动重发）") from None
    except Exception:
        raise DeliveryError("unknown", "网络或响应异常；可能已送达，不自动重发。") from None

    if not (200 <= status_code < 300):
        kind = "failed" if 400 <= status_code < 500 else "unknown"
        raise DeliveryError(kind, f"Telegram HTTP {status_code}")
    try:
        parsed = json.loads(raw)
    except ValueError:
        raise DeliveryError("unknown", "Telegram 响应无法确认送达。") from None
    if parsed.get("ok") is True and isinstance(parsed.get("result", {}).get("message_id"), int):
        return int(parsed["result"]["message_id"])
    if parsed.get("ok") is False:
        raise DeliveryError("failed", "Telegram 拒绝消息。")
    raise DeliveryError("unknown", "Telegram 响应无法确认送达。")


class NotificationService:
    """Unknown-first deduplicated delivery coordinator (modeled on CodexTools NotificationCore)."""

    def __init__(self, state, *, sender=None):
        self.state = state
        self.directory = state.path.parent / "telegram"
        self.deliveries_dir = self.directory / "deliveries"
        self.creds = TelegramCredentials(state.path.parent)
        self._sender = sender

    def enabled(self) -> bool:
        return self.state.get_setting("telegram_enabled", "off") == "on"

    def set_enabled(self, value: bool) -> None:
        self.state.set_setting("telegram_enabled", "on" if value else "off")

    def bindings_map(self) -> dict[str, str]:
        return {b["conversation"]: b["alias"] for b in self.state.bindings()}

    @staticmethod
    def delivery_key(cid: str, turn_key: str) -> str:
        return hashlib.sha256(f"{cid}\0{turn_key}".encode("utf-8")).hexdigest()

    def _deliver_text(self, message: str) -> int:
        if self._sender is not None:
            return self._sender(message)
        return send_telegram_message(message, self.creds)

    def handle_stop(self, event: dict, *, send: bool = False) -> dict:
        verdict = evaluate_stop_event(event, self.bindings_map(), enabled=self.enabled() if send else True)
        if verdict["status"] != "ready":
            return verdict
        if not send:
            return {
                "status": "prepared",
                "conversation_id": verdict["conversation_id"],
                "turn_key": verdict["turn_key"],
                "message": verdict["message"],
            }
        key = self.delivery_key(verdict["conversation_id"], verdict["turn_key"])
        record_path = self.deliveries_dir / f"{key}.json"
        lock_path = self.deliveries_dir / f"{key}.lock"
        with _file_lock(lock_path):
            if record_path.is_file():
                try:
                    prev = json.loads(record_path.read_text(encoding="utf-8")).get("status", "unknown")
                except (OSError, ValueError):
                    prev = "unknown"
                return {"status": "ignored", "reason": "already_attempted", "previous": prev}
            # Persist `unknown` BEFORE network call so crashes/timeouts never duplicate-send!
            record = {
                "status": "unknown",
                "conversation_id": verdict["conversation_id"],
                "turn_key": verdict["turn_key"],
                "attempted_at": datetime.now(timezone.utc).isoformat(timespec="seconds"),
            }
            _atomic_write_json(record_path, record)
            try:
                msg_id = self._deliver_text(verdict["message"])
                record["status"] = "sent"
                record["message_id"] = msg_id
            except DeliveryError as exc:
                record["status"] = exc.status
                record["error"] = str(exc)
            except Exception:
                record["status"] = "unknown"
                record["error"] = "发送结果未知，不自动重发。"
            _atomic_write_json(record_path, record)
            return record

    def send_test(self, *, send: bool = False, alias: str = "测试对话") -> dict:
        now_local = datetime.now().astimezone().strftime("%H:%M:%S")
        message = f"AGY 工具箱测试通知 · {label(alias)}\n时间：{now_local}"
        if not send:
            return {"status": "preview", "message": message}
        msg_id = self._deliver_text(message)
        return {"status": "sent", "message_id": msg_id, "message": message}


def _hook_command_for(state_dir: Path | str) -> str:
    python = Path(sys.executable)
    if python.name.lower() == "python.exe":
        pyw = python.with_name("pythonw.exe")
        if pyw.is_file():
            python = pyw
    entry = Path(__file__).with_name("app.py").resolve()
    return f'"{python}" -B "{entry}" --state-dir "{Path(state_dir).resolve()}" hook-stop'


class WorkspaceHookManager:
    """Safely preview, install (with backup), and undo `.agents/hooks.json` in a single workspace.

    Never modifies global `~/.gemini/config/hooks.json`. Preserves all other hooks intact.
    """

    @staticmethod
    def target_path(workspace: Path | str) -> Path:
        ws = Path(workspace).expanduser().resolve()
        if not ws.is_dir():
            raise DomainError("invalid_workspace", "Choose an existing workspace directory.")
        return ws / ".agents" / "hooks.json"

    @classmethod
    def _read_existing(cls, path: Path) -> tuple[str, dict]:
        if not path.is_file():
            return "", {}
        raw = path.read_text(encoding="utf-8-sig")
        try:
            obj = json.loads(raw) if raw.strip() else {}
        except ValueError:
            raise DomainError("invalid_hooks_json", "Existing .agents/hooks.json is not valid JSON.") from None
        if not isinstance(obj, dict):
            raise DomainError("invalid_hooks_json", "Existing .agents/hooks.json must be a JSON object.")
        return raw, obj

    @classmethod
    def plan_install(cls, workspace: Path | str, state_dir: Path | str) -> dict:
        target = cls.target_path(workspace)
        before_text, doc = cls._read_existing(target)
        updated = dict(doc)
        updated[HOOK_NAME] = {
            "enabled": True,
            "Stop": [
                {
                    "type": "command",
                    "command": _hook_command_for(state_dir),
                    "timeout": 10,
                }
            ],
        }
        after_text = json.dumps(updated, ensure_ascii=False, indent=2) + "\n"
        diff = "".join(difflib.unified_diff(
            before_text.splitlines(keepends=True),
            after_text.splitlines(keepends=True),
            fromfile=f"{target} (当前)",
            tofile=f"{target} (写入后)",
        ))
        return {
            "target": str(target),
            "existed": target.is_file(),
            "already_installed": HOOK_NAME in doc,
            "diff": diff or "(无变更)",
            "proposed": updated,
        }

    @classmethod
    def apply_install(cls, workspace: Path | str, state_dir: Path | str) -> dict:
        plan = cls.plan_install(workspace, state_dir)
        target = Path(plan["target"])
        backup_path = None
        if target.is_file():
            ts = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ")
            backup_path = target.with_name(f"hooks.json.agytools-backup-{ts}")
            shutil.copy2(target, backup_path)
        _atomic_write_json(target, plan["proposed"])
        return {
            "installed": True,
            "target": str(target),
            "backup": str(backup_path) if backup_path else None,
        }

    @classmethod
    def apply_uninstall(cls, workspace: Path | str) -> dict:
        target = cls.target_path(workspace)
        if not target.is_file():
            return {"removed": False, "target": str(target), "reason": "not_found"}
        _, doc = cls._read_existing(target)
        if HOOK_NAME not in doc:
            return {"removed": False, "target": str(target), "reason": "not_installed"}
        updated = {k: v for k, v in doc.items() if k != HOOK_NAME}
        if updated:
            _atomic_write_json(target, updated)
        else:
            target.unlink(missing_ok=True)
        return {"removed": True, "target": str(target), "remaining_hooks": sorted(updated)}


def spawn_detached_worker(state_dir: Path | str, event: dict) -> bool:
    """Hand off delivery to a detached background process so Stop hook never blocks AGY."""
    directory = Path(state_dir) / "telegram" / "queue"
    directory.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", newline="\n",
                                     dir=directory, prefix="evt-", suffix=".json", delete=False) as out:
        payload_path = Path(out.name)
        # Store only minimal sanitized fields needed for evaluation/delivery (never prompts!)
        minimal = {
            k: event.get(k)
            for k in ("conversationId", "terminationReason", "fullyIdle", "error",
                      "continuationActive", "executionNum", "transcriptPath", "hookEventName")
            if k in event
        }
        json.dump(minimal, out, ensure_ascii=False)
    python = Path(sys.executable)
    if python.name.lower() == "python.exe":
        pyw = python.with_name("pythonw.exe")
        if pyw.is_file():
            python = pyw
    entry = Path(__file__).with_name("app.py").resolve()
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0) | getattr(subprocess, "DETACHED_PROCESS", 0)
    try:
        subprocess.Popen(
            [str(python), "-B", str(entry), "--state-dir", str(Path(state_dir).resolve()),
             "hook-worker", str(payload_path)],
            stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
            creationflags=flags, close_fds=True,
        )
        return True
    except OSError:
        payload_path.unlink(missing_ok=True)
        return False
