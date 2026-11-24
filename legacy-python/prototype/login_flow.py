"""Official login-only process in a private file backend; no shared keyring writes."""
import os
import queue
import re
import subprocess
import tempfile
import threading
from pathlib import Path
from time import monotonic
from urllib.parse import urlsplit

from core import DomainError, email_key, probe
from usage import VERIFIED_VERSIONS, bounded_text, is_version_verified, query_context, query_new_login


def authorization_url(value):
    try:
        parsed = urlsplit(value)
        return (parsed.scheme == "https" and parsed.netloc == "accounts.google.com"
                and parsed.path in {"/o/oauth2/auth", "/o/oauth2/v2/auth"} and bool(parsed.query))
    except ValueError:
        return False


def cancelled(cancel):
    if cancel.is_set():
        raise DomainError("login_cancelled", "Login was cancelled; no account was saved.")


def authorize(agy, interval, cancel, inputs, progress, *, expected_email=None, state_dir=None):
    """Yield a verified profile to the caller, which alone decides whether to commit it."""
    version = probe(agy)
    if not is_version_verified(version, state_dir=state_dir):
        raise DomainError("usage_unverified_version", "This AGY login backend is not verified.")
    cancelled(cancel)
    with tempfile.TemporaryDirectory(prefix="AgyTools-login-") as directory:
        working = Path(directory)
        gemini, log = working / "gemini", working / "login.log"
        args = [version["path"], "acp", "--login", "--gemini-dir", str(gemini), "--log-file", str(log)]
        env = os.environ | {"SSH_CONNECTION": "127.0.0.1 1 127.0.0.1 1", "AGY_CLI_DISABLE_AUTO_UPDATE": "true"}
        lines = queue.SimpleQueue()
        with (working / "stderr").open("wb") as errors:
            try:
                process = subprocess.Popen(args, cwd=working, env=env, stdin=subprocess.PIPE,
                                           stdout=subprocess.PIPE, stderr=errors,
                                           creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            except OSError:
                raise DomainError("agy_launch_failed", "Could not start the official login process.") from None
            def read():
                try:
                    while True:
                        line = process.stdout.readline(16385)
                        if not line:
                            break
                        lines.put(line)
                finally:
                    lines.put(None)
            reader = threading.Thread(target=read)
            reader.start()
            deadline = monotonic() + 600
            total, got_url, submitted, ended = 0, False, False, False
            try:
                while not ended:
                    cancelled(cancel)
                    if monotonic() >= deadline:
                        raise DomainError("login_timeout", "The login timed out; start a new login task.")
                    try:
                        line = lines.get(timeout=.05)
                    except queue.Empty:
                        line = b""
                    if line is None:
                        ended = True
                    else:
                        total += len(line)
                        if len(line) > 16384 or total > 65536:
                            raise DomainError("login_output", "Unexpected login output; nothing was saved.")
                        for url in re.findall(r"https://[^\s\x1b]+", line.decode("utf8", errors="replace")):
                            if not got_url and authorization_url(url):
                                got_url = True
                                progress("url", url)
                    if got_url and not submitted and process.poll() is None:
                        try:
                            code = inputs.get_nowait()
                        except queue.Empty:
                            continue
                        if not isinstance(code, str) or not code.strip() or len(code) > 16384 or any(c in code for c in "\r\n\x00"):
                            raise DomainError("login_code", "Paste one authorization code or callback URL.")
                        cancelled(cancel)
                        try:
                            process.stdin.write((code.strip() + "\n").encode("utf8"))
                            process.stdin.flush()
                        except (OSError, ValueError):
                            raise DomainError("login_failed", "The official login process has ended.") from None
                        submitted = True
                        progress("verifying", None)
                try:
                    result = process.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    raise DomainError("login_failed", "The official login did not finish.") from None
                cancelled(cancel)
                if result != 0 or not submitted:
                    raise DomainError("login_failed", "The official login was not completed; start again.")
                if "Using file-based token storage because SSH session detected" not in bounded_text(log):
                    raise DomainError("usage_not_isolated", "The private login backend was not confirmed.")
                file = gemini / "antigravity-cli" / "antigravity-oauth-token"
                with file.open("rb") as stream:
                    raw = stream.read(65537)
                if len(raw) > 65536:
                    raise DomainError("backup_format", "The file login exceeded its size limit.")
                windows = {"data": raw.decode("utf8"), "persist": 2, "user": None, "comment": None}
                progress("checking", None)
                with interval.slot(cancel, lambda seconds: progress("waiting", seconds)):
                    with query_context(cancel=cancel, state_dir=state_dir):
                        observation, payload = query_new_login(windows, version["path"])
                cancelled(cancel)
                if expected_email is not None and email_key(observation["email"]) != email_key(expected_email):
                    raise DomainError("login_wrong_account", "The authorized account does not match the target account.")
                return observation, payload
            finally:
                # These handles refer only to the child created above, never a user terminal.
                if process.poll() is None:
                    process.terminate()
                    try:
                        process.wait(timeout=2)
                    except subprocess.TimeoutExpired:
                        process.kill()
                        process.wait(timeout=2)
                reader.join(timeout=2)
                process.stdin.close()
                process.stdout.close()
