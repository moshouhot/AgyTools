"""AGY Tools entry point: Chinese GUI or a non-interactive English CLI."""

import argparse
import json
import os
import sqlite3
import sys
from pathlib import Path

from account_transfer import export_bundle, export_catalog, import_bundle, import_catalog, inspect_bundle
from core import SWITCH_STEPS, VERSION, DomainError, State, probe
from live import observer_launch, state_directory, selected_cli
from usage import QueryInterval, query_context, query_default, verify_version_compatibility


def stdin_object():
    try:
        raw = sys.stdin.buffer.read().decode("utf-8-sig")
        obj = json.loads(raw)
        if isinstance(obj, dict):
            return obj
    except (ValueError, UnicodeError):
        pass
    raise DomainError("invalid_input", "Expected a UTF-8 JSON object on stdin.")


def parser():
    p = argparse.ArgumentParser(description="AGY Tools for the installed Antigravity CLI on Windows.")
    p.add_argument("--version", action="version", version=f"AgyTools {VERSION}")
    # Keep the previous explicit invocation and existing Agy status callbacks working.
    p.add_argument("--live", action="store_true", help=argparse.SUPPRESS)
    p.add_argument("--tray", action="store_true", help="Start minimized in the system tray (GUI mode).")
    p.add_argument("--state-dir", type=Path, help="Select an explicit profile state directory.")
    sub = p.add_subparsers(dest="command")
    read = sub.add_parser("probe", help="Read the installed agy.exe version without opening a session.")
    read.add_argument("--agy", help="Absolute path to a selected agy.exe.")
    verify = sub.add_parser("verify-version", help="Run a read-only isolated compatibility check for a new agy.exe version.")
    verify.add_argument("--agy", help="Absolute path to a selected agy.exe.")
    sub.add_parser("update-status", help="Show local agy.exe version, running processes, and last update record.")
    upd = sub.add_parser("update-run", help="Run official agy.exe update and verify before/after version.")
    upd.add_argument("--agy", help="Absolute path to a selected agy.exe.")
    upd.add_argument("--allow-running", action="store_true", help="Proceed even if agy.exe processes are running.")
    sub.add_parser("accounts", help="List accounts and last observed quota snapshots.")
    refresh = sub.add_parser("refresh-usage", help="Read current Agy identity and quota in the background.")
    refresh.add_argument("--agy", help="Absolute path to a selected agy.exe.")
    target = refresh.add_mutually_exclusive_group()
    target.add_argument("--email", help="Refresh this saved login without changing the default account.")
    target.add_argument("--all", action="store_true", help="Refresh catalog accounts sequentially; skip missing logins.")
    for name in ("account-add", "account-rename", "account-remove"):
        cmd = sub.add_parser(name)
        cmd.add_argument("email")
        if name != "account-remove":
            cmd.add_argument("alias")
    for name in ("account-import", "account-export"):
        sub.add_parser(name, help="Transfer a credential-free account catalog.").add_argument("file", type=Path)
    bexp = sub.add_parser("bundle-export", help="Export accounts, snapshots, and optional login profiles to a zip bundle.")
    bexp.add_argument("file", type=Path)
    bexp.add_argument("--include-profiles", action="store_true", help="Include plaintext login JSONs inside the zip bundle.")
    bimp = sub.add_parser("bundle-import", help="Import an AgyTools zip bundle without changing the active default login.")
    bimp.add_argument("file", type=Path)
    bimp.add_argument("--import-profiles", action="store_true", help="Import login profiles contained in the bundle.")
    bimp.add_argument("--overwrite-profiles", action="store_true", help="Overwrite existing differing login profiles.")
    sub.add_parser("profile-protect", help="Upgrade any legacy plaintext managed profiles to Windows DPAPI.")
    sub.add_parser("recovery-status", help="Inspect any unresolved credential switch recovery transaction.")
    rrest = sub.add_parser("recovery-restore", help="Restore the pre-switch backup for a pending recovery transaction.")
    rrest.add_argument("transaction_id")
    raban = sub.add_parser("recovery-abandon", help="Archive an unresolved recovery transaction and unlock switches.")
    raban.add_argument("transaction_id")
    save = sub.add_parser("login-backup", help="Back up only the current AGY login to a local plaintext JSON file.")
    save.add_argument("--expect-email", help="Stop without writing if the CLI returns a different account.")
    check = sub.add_parser("login-check", help="Verify a backup against the current AGY login without writing.")
    check.add_argument("file", type=Path)
    restore = sub.add_parser("login-restore", help="Restore an AGY login backup into an empty login slot and verify it.")
    restore.add_argument("file", type=Path)
    sub.add_parser("profile-list", help="List locally managed login profiles (no credentials).")
    save = sub.add_parser("profile-save", help="Save the verified current login to its account.")
    save.add_argument("--expect-email", required=True)
    sub.add_parser("profile-import", help="Import a login JSON without changing AGY.").add_argument("file", type=Path)
    export = sub.add_parser("profile-export", help="Export a single login JSON to a new file.")
    export.add_argument("email")
    export.add_argument("file", type=Path)
    export.add_argument("--previous", action="store_true")
    switcher = sub.add_parser("profile-switch", help="Save the source login, switch and verify a new CLI.")
    switcher.add_argument("email")
    source = switcher.add_mutually_exclusive_group(required=True)
    source.add_argument("--from-account")
    source.add_argument("--from-empty", action="store_true")
    register = sub.add_parser("account-register", help="Register the currently observed live identity.")
    register.add_argument("email")
    register.add_argument("alias")
    usage = sub.add_parser("open-usage", help="Open the official Agy terminal for /usage.")
    usage.add_argument("--workspace", type=Path)
    usage.add_argument("--agy", help="Absolute path to a selected agy.exe.")
    sub.add_parser("status-receive", help="Session-only status line callback for a live profile.")
    sub.add_parser("switch-guide", help="Show official manual switch steps; do not sign out.")
    sub.add_parser("hook-preview", help="Read a Stop event from stdin, with no send or config writes.")
    hstop = sub.add_parser("hook-stop", help="Official Antigravity Stop hook entry (fast handoff, prints decision JSON).")
    hstop.add_argument("--sync", action="store_true", help="Process synchronously instead of spawning a background worker.")
    hwork = sub.add_parser("hook-worker", help="Background Telegram delivery worker invoked by hook-stop.")
    hwork.add_argument("payload_file", type=Path)
    sub.add_parser("telegram-configure", help="Read {bot_token, chat_id} JSON from stdin and store with DPAPI.")
    ttest = sub.add_parser("telegram-test", help="Preview or send a Telegram test notification.")
    ttest.add_argument("--send", action="store_true", help="Actually transmit the test notification.")
    hprev = sub.add_parser("hook-install-preview", help="Preview .agents/hooks.json diff for a workspace.")
    hprev.add_argument("workspace", type=Path)
    hinst = sub.add_parser("hook-install", help="Install workspace-scoped Stop hook with backup.")
    hinst.add_argument("workspace", type=Path)
    hunin = sub.add_parser("hook-uninstall", help="Remove agytools-telegram from a workspace's .agents/hooks.json.")
    hunin.add_argument("workspace", type=Path)
    bind = sub.add_parser("bind", help="Bind an exact conversation ID in the local profile.")
    bind.add_argument("conversation")
    bind.add_argument("alias")
    return p


def execute(a):
    if a.command == "probe":
        return probe(a.agy or selected_cli(a.state_dir or state_directory()))
    if a.command == "verify-version":
        target_dir = a.state_dir or state_directory()
        return verify_version_compatibility(a.agy or selected_cli(target_dir), state_dir=target_dir)
    if a.command == "switch-guide":
        return {"command": "/logout", "manual": True, "steps": SWITCH_STEPS}
    if a.command in ("login-backup", "login-check", "login-restore"):
        from login_backup import AgySlot, backup, check_current, folder, restore
        observe = lambda: query_default(selected_cli(a.state_dir or state_directory()))
        if a.command == "login-backup":
            email, path = backup(folder(), AgySlot(), observe, a.expect_email)
            return {"email": email, "file": str(path), "readback_verified": True}
        if a.command == "login-check":
            return {"email": check_current(a.file, AgySlot(), observe), "current_matches_backup": True}
        email, groups = restore(a.file, AgySlot(), observe)
        return {"email": email, "quota_groups": groups, "login_verified": True}
    state = State(a.state_dir or state_directory())
    state.ensure_mode("live")
    if a.command and (a.command.startswith("profile-") or a.command.startswith("recovery-")):
        from login_backup import AgySlot, read_file
        from profiles import Library, abandon_recovery, capture, inspect_recovery, restore_recovery, switch
        library = Library(state)
        observe = lambda: query_default(selected_cli(state.path.parent))
        if a.command == "profile-list":
            return {"profiles": sorted(library.options()[2])}
        if a.command == "profile-protect":
            return library.migrate_plaintext_profiles()
        if a.command == "profile-import":
            payload = read_file(a.file)
            return {"email": payload["email"], "added": library.save(payload, imported=True)}
        if a.command == "profile-export":
            library.export(a.email, a.file, a.previous)
            return {"file": str(a.file)}
        if a.command == "profile-save":
            slot = AgySlot()
            obs, payload = capture(slot, observe, a.expect_email)
            state.record_default(obs)
            return {"email": obs["email"], "updated": library.save(payload, source_slot=slot)}
        if a.command == "recovery-status":
            return {"recovery": inspect_recovery(library)}
        if a.command == "recovery-abandon":
            return abandon_recovery(library, a.transaction_id)
        if a.command == "recovery-restore":
            obs = restore_recovery(library, a.transaction_id, AgySlot(), observe)
            state.record_default(obs)
            return {"email": obs["email"], "restored": True, "quota_ready": obs["quota_ready"]}
        obs = switch(library, a.email, a.from_account, AgySlot(), observe)
        state.record_default(obs)
        return {"email": obs["email"], "identity_verified": True, "quota_ready": obs["quota_ready"]}
    if a.command == "bundle-export":
        from profiles import Library
        return export_bundle(state, Library(state), a.file, include_profiles=a.include_profiles)
    if a.command == "bundle-import":
        from profiles import Library
        return import_bundle(state, Library(state), a.file,
                             import_profiles=a.import_profiles, overwrite_profiles=a.overwrite_profiles)
    if a.command == "account-import":
        return import_catalog(state, a.file)
    if a.command == "account-export":
        return export_catalog(state, a.file)
    if a.command == "account-register":
        return state.register_observed(a.email, a.alias)
    if a.command == "open-usage":
        return observer_launch(state, a.workspace, a.agy)
    if a.command == "status-receive":
        state.observe_live(stdin_object(), os.environ.get("AGYTOOLS_OBSERVER"))
        return None
    if a.command == "refresh-usage":
        if a.email is not None or a.all:
            from profiles import Library, refresh_one, refresh_many
            cli = a.agy or selected_cli(state.path.parent)
            if a.email is not None:
                return {key: value for key, value in refresh_one(Library(state), a.email, cli).items()
                        if key != "verification_url"}
            return refresh_many(Library(state), [r["email"] for r in state.catalog()], cli,
                                interval=QueryInterval(state))
        with query_context(state_dir=state.path.parent):
            return {key: value for key, value in state.record_default(query_default(a.agy or selected_cli(state.path.parent))).items()
                    if key != "verification_url"}
    if a.command == "update-status":
        from updater import last_update_record, list_running_agy_processes
        cli = selected_cli(state.path.parent)
        try:
            info = probe(cli)
            running = list_running_agy_processes(info["path"])
        except DomainError as exc:
            info = {"error": exc.code}
            running = []
        return {"cli": info, "running_processes": running, "last_update": last_update_record(state)}
    if a.command == "update-run":
        from safe_log import SafeLogger, default_log_dir
        from updater import run_official_update
        cli = a.agy or selected_cli(state.path.parent)
        return run_official_update(cli, state, logger=SafeLogger(default_log_dir(state.path.parent)),
                                   allow_running=a.allow_running)
    if a.command == "accounts":
        return state.accounts()
    if a.command == "account-add":
        return state.add_account(a.email, a.alias)
    if a.command == "account-rename":
        return state.rename_account(a.email, a.alias)
    if a.command == "account-remove":
        return state.remove_account(a.email)
    if a.command == "hook-preview":
        return state.preview_hook(stdin_object())
    if a.command == "hook-stop":
        from notifications import NotificationService, evaluate_stop_event, spawn_detached_worker
        event = stdin_object()
        svc = NotificationService(state)
        verdict = evaluate_stop_event(event, svc.bindings_map(), enabled=svc.enabled())
        if verdict["status"] == "ready":
            if a.sync:
                svc.handle_stop(event, send=True)
            else:
                spawn_detached_worker(state.path.parent, event)
        # Always return official Antigravity Stop hook output contract immediately.
        return {"decision": "stop"}
    if a.command == "hook-worker":
        from notifications import NotificationService
        try:
            event = json.loads(a.payload_file.read_text(encoding="utf-8"))
        finally:
            a.payload_file.unlink(missing_ok=True)
        return NotificationService(state).handle_stop(event, send=True)
    if a.command == "telegram-configure":
        from notifications import TelegramCredentials
        obj = stdin_object()
        TelegramCredentials(state.path.parent).save(obj.get("bot_token", ""), obj.get("chat_id", ""))
        return {"configured": True}
    if a.command == "telegram-test":
        from notifications import NotificationService
        return NotificationService(state).send_test(send=bool(a.send))
    if a.command == "hook-install-preview":
        from notifications import WorkspaceHookManager
        plan = WorkspaceHookManager.plan_install(a.workspace, state.path.parent)
        return {k: v for k, v in plan.items() if k != "proposed"}
    if a.command == "hook-install":
        from notifications import WorkspaceHookManager
        return WorkspaceHookManager.apply_install(a.workspace, state.path.parent)
    if a.command == "hook-uninstall":
        from notifications import WorkspaceHookManager
        return WorkspaceHookManager.apply_uninstall(a.workspace)
    if a.command == "bind":
        return state.bind(a.conversation, a.alias)
    raise DomainError("unsupported_command", "Unknown command.")


def main():
    p = parser()
    a = p.parse_args()
    if sys.stdout:
        sys.stdout.reconfigure(encoding="utf-8")
    if sys.stderr:
        sys.stderr.reconfigure(encoding="utf-8")
    try:
        if a.command is None:
            from gui import run
            return run(State(a.state_dir or state_directory()), start_hidden=bool(a.tray))
        output = execute(a)
        if output is not None:
            print(json.dumps(output, ensure_ascii=False, allow_nan=False))
        return 1 if a.command == "refresh-usage" and a.all and output["failed"] else 0
    except DomainError as exc:
        print(f"{exc.code}: {exc}", file=sys.stderr)
        return 2 if exc.code.startswith("invalid_") else 1
    except (OSError, sqlite3.Error):
        print("state_unavailable: Could not open or update the prototype state.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
