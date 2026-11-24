"""Modular UI page builders for Update and Settings pages (keeps gui.py focused)."""

import os
import tkinter as tk
import webbrowser
from tkinter import messagebox, ttk

from live import selected_cli
from updater import RELEASE_NOTES_URL, last_update_record
from usage import VERIFIED_VERSIONS, is_version_verified

BG = "#f4f7fa"
WHITE = "#ffffff"
INK = "#182c40"
MUTED = "#4a5d73"
ACCENT = "#095c63"
RULE = "#dbe4ec"
FONT = "Microsoft YaHei UI"


def render_update_page(win):
    """Render the Version & Update page with auto-probe, compatibility check, and official update runner."""
    if win.version_data is None and not win.version_pending:
        win.root.after_idle(win.read_version)

    card = win.card()
    win.tag(card, "本机 agy.exe", fg=MUTED, size=9).pack(anchor="w", padx=15, pady=(12, 2))
    data = win.version_data
    if data and "version" in data:
        head = tk.Frame(card, bg=WHITE)
        head.pack(fill="x", padx=15)
        win.tag(head, data["version"], size=21, bold=True).pack(side="left")
        ver = data["version"]
        verified = is_version_verified(data, state_dir=win.state.path.parent)
        badge_text = ("内置已验证" if ver in VERIFIED_VERSIONS else
                      "本机自检已通过" if verified else "尚未验证兼容性")
        badge_bg = "#e3f2f2" if verified else "#fff7e6"
        badge_fg = ACCENT if verified else "#8a5a00"
        win.tag(head, badge_text, bg=badge_bg, fg=badge_fg, bold=True, size=9, px=8, py=3).pack(side="left", padx=12)
        win.tag(card, data["path"], fg=MUTED, wrap=600).pack(anchor="w", padx=15, pady=(4, 6))
    elif data:
        win.tag(card, win.error_text(data["error"], "版本读取失败。"), fg="#a33c32").pack(anchor="w", padx=15, pady=(4, 6))
    else:
        win.tag(card, "正在读取本机 AGY CLI 版本…", fg=MUTED).pack(anchor="w", padx=15, pady=(4, 6))

    row = tk.Frame(card, bg=WHITE)
    row.pack(fill="x", padx=15, pady=(6, 12))
    win.version_button = win.button(row, "读取中…" if win.version_pending else "重新读取版本", win.read_version, True)
    win.version_button.pack(side="left")
    if win.version_pending:
        win.version_button.configure(state="disabled")

    win.compat_button = win.button(
        row,
        "自检中…" if win.verify_compat_pending else "隔离自检兼容性",
        win.verify_cli_compat,
    )
    if win.verify_compat_pending or win.version_pending:
        win.compat_button.configure(state="disabled")
    win.compat_button.pack(side="left", padx=6)

    choose = win.button(row, "选择 agy.exe…", win.choose_cli)
    choose.configure(state="disabled" if win.version_pending or win.pending_account or win.verify_goal or win.update_pending else "normal")
    choose.pack(side="left", padx=(0, 6))
    if selected_cli(win.state.path.parent):
        reset = win.button(row, "恢复自动查找", lambda: win.use_cli(None))
        reset.configure(state=choose.cget("state"))
        reset.pack(side="left", padx=(0, 6))
    win.button(row, "官方发布说明 ↗", lambda: webbrowser.open(RELEASE_NOTES_URL)).pack(side="right")

    # Official Update Card
    upd = win.card()
    win.tag(upd, "官方更新（agy update）", bold=True).pack(anchor="w", padx=15, pady=(12, 4))
    win.tag(
        upd,
        "调用所选 agy.exe 的官方 update 子命令并在完成后回读同一路径版本。不会强行关闭正在运行的 AGY 终端，也不开启后台静默升级。",
        fg=MUTED, size=9, wrap=640,
    ).pack(anchor="w", padx=15, pady=(0, 8))

    upd_row = tk.Frame(upd, bg=WHITE)
    upd_row.pack(fill="x", padx=15, pady=(0, 10))
    win.run_update_button = win.button(
        upd_row,
        "正在执行官方更新…" if win.update_pending else "执行官方更新…",
        win.start_official_update,
        True,
    )
    if win.update_pending or win.version_pending or win.pending_account or win.profile_pending or win.refresh_pending:
        win.run_update_button.configure(state="disabled")
    win.run_update_button.pack(side="left")
    win.button(upd_row, "打开日志目录", win.open_logs_dir).pack(side="left", padx=8)

    rec = last_update_record(win.state)
    if rec:
        status_map = {
            "updated": f"已升级：{rec.get('before')} → {rec.get('after')}",
            "unchanged": f"已是最新或版本未变（{rec.get('after')}）",
            "busy": f"已中止：检测到运行中的 AGY 进程（PID: {', '.join(map(str, rec.get('running_pids', [])))}）",
            "failed": f"更新失败（退出码 {rec.get('exit_code')}）",
            "unknown": "更新结果待核实（超时或无法回读版本）",
            "cancelled": "已取消本次更新",
        }
        summary = status_map.get(rec.get("status"), str(rec.get("status")))
        win.tag(upd, f"上次更新记录（{win.fmt_local_time(rec.get('timestamp'))}）：{summary}",
                fg=INK, size=9, wrap=640).pack(anchor="w", padx=15, pady=(0, 6))
        if rec.get("output"):
            box = tk.Text(upd, height=5, bg="#f7f9fc", fg=MUTED, relief="flat", font=("Consolas", 9), wrap="word")
            box.insert("1.0", rec["output"])
            box.configure(state="disabled")
            box.pack(fill="x", padx=15, pady=(0, 12))


def render_settings_page(win):
    """Render the centralized Settings page (modeled on CodexTools' Settings page)."""
    # Window & Tray
    c1 = win.card()
    win.tag(c1, "窗口与托盘", bold=True).pack(anchor="w", padx=15, pady=(12, 6))
    tray_var = tk.BooleanVar(win.root, win.minimize_to_tray)
    def toggle_tray():
        win.set_minimize_to_tray(tray_var.get())
    tk.Checkbutton(
        c1,
        text="关闭主窗口时最小化到系统托盘（默认关闭窗口直接退出；绝不自动开启开机自启）",
        variable=tray_var,
        command=toggle_tray,
        bg=WHITE, fg=INK, font=(FONT, 9), anchor="w",
    ).pack(fill="x", padx=15, pady=(0, 4))
    alert_var = tk.BooleanVar(win.root, win.quota_alerts_enabled)
    def toggle_alerts():
        win.set_quota_alerts(alert_var.get())
    tk.Checkbutton(
        c1,
        text="账号额度归零或重置恢复时弹出托盘提示（每轮仅提示变化，不重复打扰）",
        variable=alert_var,
        command=toggle_alerts,
        bg=WHITE, fg=INK, font=(FONT, 9), anchor="w",
    ).pack(fill="x", padx=15, pady=(0, 12))

    # Refresh & Account Display
    c2 = win.card()
    win.tag(c2, "额度刷新与账号列表", bold=True).pack(anchor="w", padx=15, pady=(12, 6))
    auto_var = tk.BooleanVar(win.root, win.auto_refresh_enabled)
    def toggle_auto():
        win.set_auto_refresh(auto_var.get())
    tk.Checkbutton(
        c2,
        text="窗口可见时自动定时刷新全部已存账号（仍严格遵守 ≥15 秒查询间隔）",
        variable=auto_var,
        command=toggle_auto,
        bg=WHITE, fg=INK, font=(FONT, 9), anchor="w",
    ).pack(fill="x", padx=15, pady=(0, 6))

    interval_row = tk.Frame(c2, bg=WHITE)
    interval_row.pack(fill="x", padx=15, pady=(0, 8))
    win.tag(interval_row, "自动刷新周期（分钟）：", size=9).pack(side="left")
    mins_var = tk.StringVar(win.root, str(win.auto_refresh_minutes))
    spin = ttk.Spinbox(interval_row, from_=2, to=60, width=5, textvariable=mins_var)
    spin.pack(side="left", padx=6)
    def apply_mins():
        try:
            val = int(mins_var.get().strip())
            if not (2 <= val <= 60):
                raise ValueError
        except ValueError:
            messagebox.showwarning("无效周期", "请输入 2 到 60 之间的整数分钟数。", parent=win.root)
            mins_var.set(str(win.auto_refresh_minutes))
            return
        win.set_auto_refresh_minutes(val)
    win.button(interval_row, "应用", apply_mins).pack(side="left")

    order_row = tk.Frame(c2, bg=WHITE)
    order_row.pack(fill="x", padx=15, pady=(0, 12))
    win.tag(order_row, "账号卡片排序：", size=9).pack(side="left")
    order_var = tk.StringVar(win.root, win.order_mode)
    def apply_order():
        win.set_order_mode(order_var.get())
    tk.Radiobutton(order_row, text="固定顺序（切号不跳动，同 CodexTools）", variable=order_var, value="fixed",
                   command=apply_order, bg=WHITE, font=(FONT, 9)).pack(side="left", padx=8)
    tk.Radiobutton(order_row, text="当前默认账号置顶", variable=order_var, value="current_first",
                   command=apply_order, bg=WHITE, font=(FONT, 9)).pack(side="left", padx=8)

    # Security & Storage
    c3 = win.card()
    win.tag(c3, "安全与本机数据", bold=True).pack(anchor="w", padx=15, pady=(12, 6))
    tk.Checkbutton(
        c3,
        text="自动保存已核对的系统当前登录（托管档案使用 Windows DPAPI 当前用户加密保存）",
        variable=win.auto_profile,
        command=win.profile_auto,
        bg=WHITE, fg=INK, font=(FONT, 9), anchor="w",
    ).pack(fill="x", padx=15, pady=(0, 6))
    win.tag(c3, f"账号库目录：{win.state.path.parent}", fg=MUTED, size=9, wrap=620).pack(anchor="w", padx=15, pady=(0, 4))
    win.tag(c3, f"脱敏日志目录：{win.logger.directory}", fg=MUTED, size=9, wrap=620).pack(anchor="w", padx=15, pady=(0, 8))
    btn_row = tk.Frame(c3, bg=WHITE)
    btn_row.pack(fill="x", padx=15, pady=(0, 12))
    win.button(btn_row, "打开数据目录", lambda: win.open_folder(win.state.path.parent)).pack(side="left")
    win.button(btn_row, "打开日志目录", win.open_logs_dir).pack(side="left", padx=8)
    win.button(btn_row, "加密升级旧明文档案", win.run_dpapi_migration).pack(side="left")
