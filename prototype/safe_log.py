"""Daily redacted diagnostic file logger, modeled on CodexTools' SafeLogger."""

import hashlib
import os
import re
import threading
from datetime import datetime
from pathlib import Path

_JWT_RE = re.compile(r"(?<![A-Za-z0-9_-])[A-Za-z0-9_-]{20,}\.[A-Za-z0-9_-]{20,}\.[A-Za-z0-9_-]{10,}(?![A-Za-z0-9_-])")
_SENSITIVE_RE = re.compile(r"(?i)(access_token|refresh_token|id_token|bot_token|authorization|antigravity-oauth-token)")
_EMAIL_RE = re.compile(r"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+")
_URL_QUERY_RE = re.compile(r"(https://[^\s\"']+)\?[^\s\"']+")
_OPAQUE_RE = re.compile(r"(?<![A-Za-z0-9])[A-Za-z0-9+/=_-]{80,}(?![A-Za-z0-9])")


def email_fingerprint(email: str) -> str:
    digest = hashlib.sha256(email.strip().lower().encode("utf-8")).hexdigest()
    return f"email#{digest[:10]}"


def redact(value: str) -> str:
    if not value:
        return value
    result = _URL_QUERY_RE.sub(r"\1?[redacted]", value)
    result = _JWT_RE.sub("[redacted]", result)
    result = _SENSITIVE_RE.sub("[credential-field]", result)
    result = _EMAIL_RE.sub(lambda m: email_fingerprint(m.group(0)), result)
    result = _OPAQUE_RE.sub("[redacted]", result)
    return result


class SafeLogger:
    """Thread-safe daily log writer that never writes credentials, tokens, or raw emails."""

    def __init__(self, directory: Path | str):
        self.directory = Path(directory)
        self._lock = threading.Lock()

    @property
    def log_path(self) -> Path:
        return self.directory / f"app-{datetime.now().strftime('%Y%m%d')}.log"

    def write(self, level: str, message: str) -> None:
        line = f"{datetime.now().astimezone().isoformat(timespec='seconds')} [{level}] {redact(str(message))}\n"
        with self._lock:
            try:
                self.directory.mkdir(parents=True, exist_ok=True)
                with self.log_path.open("a", encoding="utf-8", newline="\n") as out:
                    out.write(line)
            except OSError:
                pass

    def info(self, message: str) -> None:
        self.write("INFO", message)

    def warn(self, message: str) -> None:
        self.write("WARN", message)

    def error(self, operation: str, detail: object = "") -> None:
        text = f"{operation}: {detail}" if detail else operation
        self.write("ERROR", text)


def default_log_dir(state_dir: Path | str | None = None) -> Path:
    if state_dir is not None:
        return Path(state_dir) / "logs"
    local = Path(os.environ.get("LOCALAPPDATA", str(Path.home() / "AppData" / "Local")))
    return local / "AgyTools" / "logs"
