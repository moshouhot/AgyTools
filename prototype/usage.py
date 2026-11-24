"""Read AGY's native print-mode quota and bind it to that invocation's identity."""

import json
import os
import re
import subprocess
import tempfile
import threading
import time
from contextlib import contextmanager
from datetime import datetime, timezone
from pathlib import Path
from time import monotonic
from urllib.parse import urlsplit

from core import DomainError, email_key, probe, quota_snapshot, status_snapshot
from login_backup import FORMAT, checked, checked_windows

VERIFIED_VERSIONS = {"1.5.14", "1.5.15"}
VERIFIED_FILE = "verified-versions.json"
OUTPUT_LIMIT = 1024 * 1024
ANSI = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")
COLUMNS = re.compile(r"\t+| {2,}")
PERCENT = re.compile(r"\d{1,3}(?:\.\d+)?%")
AUTH_LINE = re.compile(r"^I\d{4} [^\n]+ server_oauth\.go:\d+\] OAuth: authenticated successfully as (\S+)\s*$",
                       re.MULTILINE)
SIGNED_OUT = re.compile(r"authentication required|not (?:logged|signed)[ -]in", re.I)
GROUPS = {"gemini models": "gemini", "claude and gpt models": "3p", "gemini 4 argon": "gemini-argon-wtu"}
WINDOWS = {"weekly limit": "weekly", "five hour limit": "5h", "5 hour limit": "5h"}
_CONTEXT = threading.local()


@contextmanager
def query_context(*, cancel=None, state_dir=None):
    """Thread-local cancellation & state_dir propagation without altering mockable call signatures."""
    prev_cancel = getattr(_CONTEXT, "cancel", None)
    prev_state_dir = getattr(_CONTEXT, "state_dir", None)
    _CONTEXT.cancel = cancel
    _CONTEXT.state_dir = state_dir
    try:
        yield
    finally:
        _CONTEXT.cancel = prev_cancel
        _CONTEXT.state_dir = prev_state_dir


def _exe_fingerprint(path):
    try:
        stat = Path(path).stat()
        return {"size": stat.st_size, "mtime_ns": stat.st_mtime_ns}
    except OSError:
        return None


def _verified_cache_path(state_dir):
    if state_dir is None:
        return None
    return Path(state_dir) / VERIFIED_FILE


def load_verified_versions(state_dir):
    cache = _verified_cache_path(state_dir)
    if cache is None or not cache.is_file():
        return {}
    try:
        data = json.loads(cache.read_text(encoding="utf-8"))
        return data if isinstance(data, dict) else {}
    except (OSError, ValueError):
        return {}


def is_version_verified(version_info, state_dir=None):
    ver = version_info.get("version")
    if ver in VERIFIED_VERSIONS:
        return True
    if state_dir is None:
        state_dir = getattr(_CONTEXT, "state_dir", None)
    cached = load_verified_versions(state_dir).get(ver)
    if not isinstance(cached, dict):
        return False
    exe_path = version_info.get("path")
    if exe_path and Path(exe_path).is_file():
        fp = _exe_fingerprint(exe_path)
        if fp is None:
            return False
        return cached.get("size") == fp["size"] and cached.get("mtime_ns") == fp["mtime_ns"]
    return True


def _save_verified_version(state_dir, version_info):
    cache = _verified_cache_path(state_dir)
    if cache is None:
        return
    data = load_verified_versions(state_dir)
    fp = _exe_fingerprint(version_info["path"]) or {}
    data[version_info["version"]] = {
        "path": version_info["path"],
        "size": fp.get("size"),
        "mtime_ns": fp.get("mtime_ns"),
        "verified_at": datetime.now(timezone.utc).isoformat(timespec="seconds"),
    }
    cache.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", newline="\n", dir=cache.parent, delete=False) as out:
        tmp = Path(out.name)
        try:
            json.dump(data, out, ensure_ascii=False, indent=2)
            out.write("\n")
            out.flush()
            os.fsync(out.fileno())
        except BaseException:
            out.close()
            tmp.unlink(missing_ok=True)
            raise
    try:
        tmp.replace(cache)
    finally:
        tmp.unlink(missing_ok=True)


def verify_version_compatibility(agy=None, state_dir=None, cancel=None):
    """Run a read-only isolated empty-directory dry-run to verify a new AGY CLI version.

    Confirms:
    1. `agy acp --help` exposes `--login` and `--gemini-dir`.
    2. `agy --gemini_dir <empty> ... -p /usage` with SSH_CONNECTION confirms file-based storage
       and does NOT leak the Windows keyring identity.
    """
    version_info = probe(agy)
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    try:
        acp_help = subprocess.run(
            [version_info["path"], "acp", "--help"],
            capture_output=True, text=True, encoding="utf-8", errors="replace",
            timeout=8, creationflags=flags,
        )
    except (subprocess.TimeoutExpired, OSError):
        raise DomainError("version_probe_failed", "Could not inspect agy acp --help.") from None
    help_text = (acp_help.stdout or "") + "\n" + (acp_help.stderr or "")
    acp_login_ok = "--login" in help_text and ("--gemini-dir" in help_text or "--gemini_dir" in help_text)
    if not acp_login_ok:
        raise DomainError("usage_unverified_version", "This AGY version does not expose isolated acp --login flags.")

    with tempfile.TemporaryDirectory(prefix="AgyTools-verify-") as directory:
        working = Path(directory)
        gemini = working / "gemini"
        gemini.mkdir()
        config = working / "settings.json"
        config.write_text('{"disableSlashCommands":false}\n', encoding="utf-8", newline="\n")
        log, output, errors = (working / name for name in ("agy.log", "stdout", "stderr"))
        args = [
            version_info["path"], "--gemini_dir", str(gemini),
            "--settings", str(config), "--disable-slash-commands=false",
            "--log-file", str(log), "--output-format", "text",
            "--print-timeout", "10s", "-p", "/usage",
        ]
        env = os.environ | {"SSH_CONNECTION": "127.0.0.1 1 127.0.0.1 1", "AGY_CLI_DISABLE_AUTO_UPDATE": "true"}
        _run_bounded(args, working, env, output, errors, timeout=15, cancel=cancel)
        logs = bounded_text(log)
        if "Using file-based token storage because SSH session detected" not in logs:
            raise DomainError("usage_not_isolated", "The CLI did not confirm SSH file-based token storage.")
        if authenticated_identity(logs) is not None:
            raise DomainError("usage_not_isolated", "Empty directory unexpectedly authenticated an account.")

    _save_verified_version(state_dir, version_info)
    return {"version": version_info["version"], "path": version_info["path"], "verified": True}


def _terminate_child(process):
    if process.poll() is None:
        process.terminate()
        try:
            process.wait(timeout=2)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait(timeout=2)


def _run_bounded(args, cwd, env, output, errors, *, timeout=23, cancel=None):
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    if cancel is None:
        try:
            with output.open("wb") as out, errors.open("wb") as err:
                return subprocess.run(
                    args, cwd=cwd, env=env, stdin=subprocess.DEVNULL,
                    stdout=out, stderr=err, creationflags=flags, timeout=timeout,
                )
        except subprocess.TimeoutExpired:
            raise DomainError("usage_timeout", "The Agy quota query timed out.") from None
        except OSError:
            raise DomainError("agy_launch_failed", "Could not start the Agy quota query.") from None

    if cancel.is_set():
        raise DomainError("usage_cancelled", "The quota query was cancelled.")
    with output.open("wb") as out, errors.open("wb") as err:
        try:
            proc = subprocess.Popen(
                args, cwd=cwd, env=env, stdin=subprocess.DEVNULL,
                stdout=out, stderr=err, creationflags=flags,
            )
        except OSError:
            raise DomainError("agy_launch_failed", "Could not start the Agy quota query.") from None
        deadline = monotonic() + timeout
        try:
            while True:
                rc = proc.poll()
                if rc is not None:
                    return subprocess.CompletedProcess(args, rc)
                if cancel.is_set():
                    _terminate_child(proc)
                    raise DomainError("usage_cancelled", "The quota query was cancelled.")
                if monotonic() >= deadline:
                    _terminate_child(proc)
                    raise DomainError("usage_timeout", "The Agy quota query timed out.")
                cancel.wait(0.05)
        except BaseException:
            _terminate_child(proc)
            raise


def verification_url(value):
    """Only offer the official verification page returned by this CLI invocation."""
    try:
        parsed = urlsplit(value)
        return parsed.scheme == "https" and parsed.netloc in {"accounts.google.com", "antigravity.google"}
    except ValueError:
        return False


def quota_failure(diagnostic, network, returncode):
    if re.search(r"Eligibility check failed:.*not eligible for Antigravity", diagnostic, re.I):
        if re.search(r"verify your account", diagnostic, re.I):
            urls = re.findall(r"https://[^\s\x1b]+", diagnostic)
            return {"quota_error": "usage_verification_required",
                    "verification_url": next((url for url in urls if verification_url(url)), None)}
        return {"quota_error": "usage_ineligible"}
    return {"quota_error": "usage_network" if network else "usage_format" if returncode == 0 else "usage_failed"}


class QueryInterval:
    """Serialize queries and leave 15 seconds after completion, including failures.

    When initialized with a State instance, also honors the shared cross-process
    last_query_finished timestamp so CLI and GUI respect the same 15-second gap.
    """
    def __init__(self, state=None):
        self.lock = threading.Lock()
        self.ready = 0
        self.state = state

    @contextmanager
    def slot(self, cancel=None, on_wait=None):
        cancel = cancel if cancel is not None else threading.Event()
        with self.lock:
            remaining = max(0, self.ready - monotonic())
            if self.state is not None:
                try:
                    last = self.state.last_query_finished()
                    if last > 0:
                        wall_remaining = max(0.0, (last + 15.0) - time.time())
                        # Guard against clock jumps backwards > 60s.
                        if wall_remaining <= 15.0:
                            remaining = max(remaining, wall_remaining)
                except Exception:
                    pass
            if cancel.is_set():
                raise DomainError("usage_cancelled", "The remaining quota queries were cancelled.")
            if remaining:
                if on_wait:
                    on_wait(remaining)
                if cancel.wait(remaining):
                    raise DomainError("usage_cancelled", "The remaining quota queries were cancelled.")
            try:
                yield
            finally:
                self.ready = monotonic() + 15
                if self.state is not None:
                    try:
                        self.state.mark_query_finished(time.time())
                    except Exception:
                        pass


def parse_quota_report(text):
    rows = {}
    for line in ANSI.sub("", text).splitlines():
        fields = COLUMNS.split(line.strip())
        if len(fields) not in (3, 4) or not PERCENT.fullmatch(fields[2]):
            continue
        group, window, percent, *reset = fields
        ratio = float(percent[:-1]) / 100
        if ratio > 1 or not (group.isprintable() and window.isprintable()):
            continue
        window = re.sub(r" Remaining$", "", window, flags=re.I)
        if window.startswith(group + " "):
            window = window[len(group) + 1:]
        if "limit" not in window.casefold():
            continue
        group_key, window_key = GROUPS.get(group.casefold()), WINDOWS.get(window.casefold())
        key = f"{group_key}-{window_key}" if group_key and window_key else f"{group} · {window}"
        rows[key] = {"remaining_fraction": ratio, "reset_time": reset[0] if reset else None}
    return quota_snapshot(rows)


def authenticated_identity(log):
    emails = set()
    for candidate in AUTH_LINE.findall(log):
        try:
            emails.add(email_key(candidate))
        except DomainError:
            return None
    return next(iter(emails)) if len(emails) == 1 else None


def bounded_text(path):
    try:
        with path.open("rb") as stream:
            data = stream.read(OUTPUT_LIMIT + 1)
    except FileNotFoundError:
        return ""
    if len(data) > OUTPUT_LIMIT:
        raise DomainError("usage_too_large", "Agy quota diagnostics exceeded the output limit.")
    return data.decode("utf-8", errors="replace")


def query_default(agy=None):
    return _query(agy)[0]


def query_profile(payload, agy=None):
    """Use a private file backend; never stage a login into the Windows keyring."""
    return _query(agy, checked(payload))


def query_new_login(windows, agy=None):
    """Bind a new file login to the identity reported by this official invocation."""
    return _query(agy, {"windows": checked_windows(windows)})


def _query(agy, payload=None, *, cancel=None, state_dir=None):
    version = probe(agy)
    if cancel is None:
        cancel = getattr(_CONTEXT, "cancel", None)
    if state_dir is None:
        state_dir = getattr(_CONTEXT, "state_dir", None)
    if not is_version_verified(version, state_dir=state_dir):
        error = DomainError("usage_unverified_version", "This Agy version has not been verified for background quota.")
        error.version = version["version"]
        raise error
    # A neutral working directory prevents a project from supplying settings or commands.
    # Keep the user's profile and environment so the CLI resolves its ordinary default login.
    with tempfile.TemporaryDirectory(prefix="AgyTools-quota-") as directory:
        working = Path(directory)
        config = working / "settings.json"
        config.write_text('{"disableSlashCommands":false}\n', encoding="utf-8", newline="\n")
        log, output, errors = (working / name for name in ("agy.log", "stdout", "stderr"))
        args = [version["path"], "--settings", str(config), "--disable-slash-commands=false",
                "--log-file", str(log), "--output-format", "text", "--print-timeout", "15s", "-p", "/usage"]
        env = os.environ | {"AGY_CLI_DISABLE_AUTO_UPDATE": "true"}
        if payload is not None:
            gemini = working / "gemini"
            credential = gemini / "antigravity-cli" / "antigravity-oauth-token"
            credential.parent.mkdir(parents=True)
            credential.write_text(payload["windows"]["data"], encoding="utf8", newline="\n")
            # Version-gated experimental use of AGY's existing SSH file backend.
            # Top-level agy accepts --gemini_dir; both env and dir belong only to this bounded child.
            env["SSH_CONNECTION"] = "127.0.0.1 1 127.0.0.1 1"
            args[1:1] = ["--gemini_dir", str(gemini)]
        run = _run_bounded(args, working, env, output, errors, timeout=23, cancel=cancel)
        logs = bounded_text(log)
        email = authenticated_identity(logs)
        if payload is not None:
            if "Using file-based token storage because SSH session detected" not in logs:
                raise DomainError("usage_not_isolated", "The CLI did not confirm the private file backend.")
            if email is not None and payload.get("email") is not None and email != payload["email"]:
                raise DomainError("usage_wrong_account", "The CLI returned a different account; nothing was saved.")
        diagnostic = bounded_text(errors)
        if SIGNED_OUT.search(diagnostic):
            raise DomainError("agy_sign_in_required", "The CLI needs an official sign-in.")
        network = bool(re.search(r"proxyconnect|dial tcp|network is unreachable|connection refused|"
                                 r"deadline exceeded|timed? ?out|failed to connect|no such host", diagnostic, re.I))
        if not email:
            code = "usage_network" if network else "usage_identity_unconfirmed"
            raise DomainError(code, "The quota result could not be bound to a verified account.")
        renewed = None
        if payload is not None:
            if "Failed to save refreshed token" in logs:
                raise DomainError("usage_profile_save", "The CLI could not save the renewed file login.")
            with credential.open("rb") as stream:
                raw = stream.read(65537)
            if len(raw) > 65536:
                raise DomainError("backup_format", "The file login exceeded its size limit.")
            try:
                renewed = checked(payload | {"format": FORMAT, "email": email,
                                             "windows": payload["windows"] | {"data": raw.decode("utf8")}})
            except UnicodeError:
                raise DomainError("backup_format", "The file login has invalid encoding.") from None
        quota = parse_quota_report(bounded_text(output)) if run.returncode == 0 else {}
        snapshot = status_snapshot({"product": "antigravity", "quota": quota})
        result = {"email": email, "snapshot": snapshot, "quota_ready": bool(quota), "cli_version": version["version"]}
        if not quota:
            result.update(quota_failure(diagnostic, network, run.returncode))
        return result, renewed
