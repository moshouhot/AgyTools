"""Compact Tk/ttk acceptance UI. Every action is local to the prototype."""

import math
import os
from pathlib import Path
import queue
import sqlite3
import threading
import tkinter as tk
import webbrowser
from dataclasses import dataclass
from time import monotonic
from datetime import datetime, timezone
from tkinter import filedialog, messagebox, simpledialog, ttk

from account_transfer import export_bundle, export_catalog, import_bundle, inspect_bundle, read_catalog
from core import VERSION, DomainError, probe
from desktop_host import QuotaAlertTracker, SingleInstance, TrayHost, clamp_geometry
from live import observer_launch, resume_observer, selected_cli, save_cli
from safe_log import SafeLogger, default_log_dir
from ui_pages import render_settings_page, render_update_page
from ui_telegram import render_telegram_page
from updater import list_running_agy_processes, run_official_update
from usage import QueryInterval, query_context, query_default, verification_url, verify_version_compatibility
from login_backup import AgySlot, FORMAT as LOGIN_FORMAT, folder, read_file
from profiles import (
    Library,
    abandon_recovery,
    capture,
    inspect_recovery,
    local_candidates,
    refresh_many,
    restore_recovery,
    switch,
)

NAV = "#14273d"
NAV_ON = "#28435e"
BG = "#f4f7fa"
WHITE = "#ffffff"
INK = "#182c40"
MUTED = "#4a5d73"
ACCENT = "#095c63"
RULE = "#dbe4ec"
FONT = "Microsoft YaHei UI"

PAGE_NAMES = ("账户与额度", "版本与更新", "Telegram", "设置")
BUCKETS = {
    "gemini-five-hour": "Gemini · 5 小时", "gemini-5h": "Gemini · 5 小时", "gemini-weekly": "Gemini · 每周",
    "3p-5h": "Claude / GPT · 5 小时", "3p-weekly": "Claude / GPT · 每周",
    "gemini-argon-wtu-weekly": "Gemini 4 Argon · 每周",
}
QUOTA_HINT = "在工具箱打开的 Agy 终端输入 /usage，看到额度后按 Esc 返回。"
LOGIN_HINT = ("若 Agy 仍使用其他账号，请先保存现用会话，再由你在官方终端执行 /logout，"
              "终端关闭后点「继续登录」。工具箱不会自动退出。")


@dataclass(frozen=True)
class AccountAction:
    observer: str | None
    kind: str
    target: str | None
    deadline: float


ERRORS = {
    "usage_verification_required": "需验证账号：请先通过 AGY 正常登录一次，完成官方提示后重试额度。",
    "usage_ineligible": "账号使用资格检查未通过：请先通过 AGY 正常登录一次，按官方提示处理。",
    "profile_changed": "登录档案已被其他操作更新，本次结果未覆盖它；请重新刷新。",
    "profile_io": "登录档案暂时无法读写，已有登录和额度仍保留。",
    "state_unavailable": "本地账号库暂时无法写入，请稍后重试。",
    "usage_not_isolated": "未确认独立文件模式，已丢弃结果；没有切换账号补查。",
    "usage_wrong_account": "查询返回了其他账号，已丢弃结果，未改写额度或档案。",
    "usage_profile_save": "AGY 未能保存续期后的登录文件，请重试或重新登录。",
    "profile_exists": "该账号已有不同的登录档案，已保留原档案。",
    "backup_format": "不是可导入的登录 JSON；邮箱清单请用「导入清单」。",
    "profile_missing": "没有可用的登录档案；请保存当前登录或导入该账号的登录档案。",
    "switch_empty_restored": "目标账号核对失败，已撤回本次写入，原来未登录的状态已恢复。",
    "switch_source": "当前登录已变化，未覆盖；请核对后重试。",
    "backup_wrong_account": "新 CLI 返回了不同的账号，未切换。",
    "switch_reverted": "目标账号核对失败，已切回并确认原账号。",
    "switch_unverified": "未能核对目标，已停止写入。请核对当前账号，原档案保留。",
    "switch_recovery_pending": "上次切换存在未完成恢复事务，请先在顶部黄色提示条中处理。",
    "recovery_missing": "该恢复事务已结束。",
    "recovery_unavailable": "没有可还原的切换前备份。",
    "invalid_bundle": "不是有效的 AgyTools 账号库压缩包，未写入任何数据。",
    "export_empty": "当前没有可导出的账号。",
    "profile_busy": "另一项登录操作正在进行，请稍后重试。",
    "undo_changed": "记录已被重新添加，没有覆盖现有账号。",
    "usage_network": "Agy 未能连接额度服务，之前的额度仍保留。",
    "usage_format": "Agy 返回了无法识别的额度格式，之前的额度仍保留。",
    "usage_failed": "已确认登录，但 Agy 未返回额度。",
    "version_probe_failed": "未能读取 Agy 版本，请重新检测或选择 agy.exe。",
    "invalid_cli_path": "请选择已安装的 agy.exe。",
    "invalid_label": "请输入 1～64 个可见字符。",
    "account_missing": "账号已经移除，请刷新后重试。",
    "invalid_conversation_id": "请输入完整的对话 UUID。",
    "invalid_catalog": "导入失败：这不是有效的账号清单，没有写入账号。",
    "export_exists": "文件已存在，请选择新文件名。",
    "export_unavailable": "无法写入选定的文件。",
    "import_unavailable": "无法读取选定的文件。",
    "identity_changed": "检测到的账号已经变化，请重新核对。",
    "agy_launch_failed": "无法启动 Agy 终端。",
    "agy_not_found": "未找到 agy.exe。",
    "agy_sign_in_required": "当前 Agy 未登录。请从官方入口登录。",
    "usage_unverified_version": "此 Agy 版本的后台查询尚未验证，可使用官方额度面板。",
    "usage_identity_unconfirmed": "未能核对本次默认账号，原有记录已保留。",
    "usage_timeout": "后台查询超时，原有额度已保留。",
    "usage_too_large": "Agy 返回内容超出预期，原有额度已保留。",
}
def local_time(value):
    return datetime.fromisoformat(value).astimezone().strftime("%m-%d %H:%M") if value else "未知"


def relative_time(value, *, reset=False, now=None):
    if not value:
        return "重置时间未知" if reset else "更新时间未知"
    delta = (datetime.fromisoformat(value) - (now or datetime.now(timezone.utc))).total_seconds()
    if reset and delta <= 0:
        return "已到重置时间"
    seconds = delta if reset else -delta
    if seconds < 60:
        return "即将重置" if reset else "刚刚更新"
    unit, divisor = ("天", 86400) if seconds >= 86400 else ("小时", 3600) if seconds >= 3600 else ("分钟", 60)
    number = math.ceil(seconds/divisor) if reset else int(seconds/divisor)
    return f"约 {number} {unit}后重置" if reset else f"{number} {unit}前更新"


class Window:
    def __init__(self, root, state, *, enable_tray=False, restore_state=False):
        self.root, self.state = root, state
        self.logger = SafeLogger(default_log_dir(state.path.parent))
        self.library = Library(state)
        try:
            migrated = self.library.migrate_plaintext_profiles()
            if migrated.get("upgraded"):
                self.logger.info(f"migrated {migrated['upgraded']} plaintext login profiles to Windows DPAPI")
        except Exception as exc:
            self.logger.warn(f"plaintext profile migration skipped: {exc}")
        self.recovery_notice = inspect_recovery(self.library)
        self.auto_profile = tk.BooleanVar(root, self.library.options()[0])
        self.order_mode = state.get_setting("order_mode", "fixed")
        self.minimize_to_tray = state.get_setting("minimize_to_tray", "off") == "on"
        self.auto_refresh_enabled = state.get_setting("auto_refresh", "on") != "off"
        try:
            self.auto_refresh_minutes = max(2, min(60, int(state.get_setting("auto_refresh_minutes", "5"))))
        except ValueError:
            self.auto_refresh_minutes = 5
        self.quota_alerts_enabled = state.get_setting("quota_alerts", "on") != "off"
        self.quota_alerts = QuotaAlertTracker()
        for row in state.accounts()["accounts"]:
            self.quota_alerts.seed_snapshot(row["email"], row.get("snapshot"))
        self.tray = None
        self.version_data = None
        self.version_pending = False
        self.verify_compat_pending = False
        self.update_pending = False
        self.update_cancel = threading.Event()
        self.observer_process = resume_observer(state)
        self.pending_account = None
        self.account_note = ""
        self.page = None
        self.epoch = 0
        self.last_check = None
        self.failures = 0
        self.next_check = 0
        self.was_active = False
        self.display_minute = None
        self.login_source = None
        self.preparing = False
        self.verify_goal = None
        self.cli_version = None
        self.undo_record = None
        self.search = tk.StringVar(root)
        self.search.trace_add("write", lambda *_: self.refresh_accounts() if self.page == 0 else None)
        self.wide = False
        self.default_observation = None
        self.background_error = None
        self.refresh_pending = False
        self.default_cancel = threading.Event()
        self.default_finished = threading.Event()
        self.default_finished.set()
        self.login_starting = False
        self.login_dialog = None
        self.profile_pending = False
        self.profile_targets = []
        self.profile_done = 0
        self.profile_errors = {}
        self.profile_verification = {}
        self.eligibility_notices = set()
        self.profile_refreshed = set()
        self.profile_cancel = threading.Event()
        self.query_interval = QueryInterval(state)
        self.profile_automatic = False
        self.profile_waiting = False
        self.card_time_labels = []
        self.card_reset_labels = []
        self.closed = threading.Event()
        def closing(event):
            if event.widget is root:
                self.closed.set()
                self.default_cancel.set()
                self.profile_cancel.set()
                self.update_cancel.set()
                if self.tray:
                    self.tray.stop()
        root.bind("<Destroy>", closing, add="+")
        self.foot = tk.StringVar(value="账号清单和额度快照保存在本机。")
        root.title(f"AGY 工具箱 · v{VERSION} · Python")
        root.configure(bg=BG)
        initial_geom = "940x680"
        if restore_state:
            saved_geom = state.get_setting("window_geometry")
            clamped = clamp_geometry(saved_geom, root.winfo_screenwidth(), root.winfo_screenheight())
            if clamped:
                initial_geom = clamped
        root.geometry(initial_geom)
        root.minsize(830, 585)
        if restore_state:
            root.protocol("WM_DELETE_WINDOW", self.on_window_close_request)
        root.columnconfigure(1, weight=1)
        root.rowconfigure(0, weight=1)
        ui = ttk.Style(root)
        ui.theme_use("clam")
        for style_name, color in (
            ("Quota.Horizontal.TProgressbar", "#2d7d82"),
            ("QuotaHigh.Horizontal.TProgressbar", "#2d7d82"),
            ("QuotaWarn.Horizontal.TProgressbar", "#d97706"),
            ("QuotaLow.Horizontal.TProgressbar", "#c53030"),
        ):
            ui.configure(style_name, background=color, troughcolor="#eaf0f3",
                         lightcolor=color, darkcolor=color, bordercolor="#eaf0f3", thickness=7)
        ui.configure("Treeview", font=(FONT, 9), rowheight=30, background=WHITE,
                     fieldbackground=WHITE, foreground=INK, borderwidth=0)
        ui.configure("Treeview.Heading", font=(FONT, 9, "bold"), background="#eaf0f6",
                     foreground=INK, relief="flat", padding=(8, 5))
        ui.map("Treeview", background=[("selected", "#d4ebe8")], foreground=[("selected", INK)])
        self.sidebar = tk.Frame(root, bg=NAV, width=172)
        self.sidebar.grid(row=0, column=0, rowspan=2, sticky="nsew")
        self.sidebar.pack_propagate(False)
        self.tag(self.sidebar, "AGY", bg="#26777e", fg=WHITE, size=13, bold=True, px=10, py=3).pack(
            anchor="w", padx=17, pady=(25, 8))
        self.tag(self.sidebar, "本机工具箱", bg=NAV, fg="#d9e5ee", size=10).pack(anchor="w", padx=17, pady=(0, 20))
        self.nav = []
        for i, name in enumerate(PAGE_NAMES):
            btn = tk.Button(self.sidebar, text=name, command=lambda i=i: self.show(i), anchor="w", bd=0,
                            relief="flat", bg=NAV, fg=WHITE, activebackground=NAV_ON, activeforeground=WHITE,
                            padx=13, pady=9, font=(FONT, 10), cursor="hand2")
            btn.pack(fill="x", padx=10, pady=2)
            self.nav.append(btn)
        self.body = tk.Frame(root, bg=BG)
        self.body.grid(row=0, column=1, sticky="nsew", padx=22, pady=(20, 8))
        bar = tk.Frame(root, bg="#eaf0f6")
        bar.grid(row=1, column=1, sticky="ew")
        self.undo_button = self.button(bar, "撤销移除", self.undo_remove)
        tk.Label(bar, bg="#eaf0f6", fg=MUTED, textvariable=self.foot, font=(FONT, 9),
                 anchor="w", padx=15, pady=3).pack(side="left", fill="x", expand=True)
        self.restore_state = restore_state
        start_page = 0
        if restore_state:
            try:
                saved_page = int(state.get_setting("last_page", "0"))
                if 0 <= saved_page < len(PAGE_NAMES):
                    start_page = saved_page
            except ValueError:
                start_page = 0
        self.show(start_page)
        if enable_tray:
            self.tray = TrayHost(
                title=f"AGY 工具箱 · v{VERSION}",
                on_show=lambda: self.root.after(0, self.activate_from_external),
                on_page=lambda idx: self.root.after(0, lambda i=idx: self.activate_from_external(i)),
                on_refresh=lambda: self.root.after(0, lambda: self.refresh_default(follow_profiles=False)),
                on_exit=lambda: self.root.after(0, self.exit_application),
            )
            self.tray.start()
        root.bind("<MouseWheel>", self.scroll_accounts, add="+")
        self.root.after(450, self.poll_live)
        self.root.after_idle(lambda: self.refresh_default(follow_profiles=True))

    @staticmethod
    def tag(parent, text, bg=WHITE, fg=INK, size=10, bold=False, px=0, py=0, wrap=0):
        return tk.Label(parent, text=text, bg=bg, fg=fg, font=(FONT, size, "bold" if bold else "normal"),
                        padx=px, pady=py, anchor="w", justify="left", wraplength=wrap)

    @staticmethod
    def button(parent, text, callback, primary=False):
        return tk.Button(parent, text=text, command=callback, bd=0, relief="flat", padx=12, pady=6,
                         font=(FONT, 9), bg=ACCENT if primary else "#e9eff5", fg=WHITE if primary else INK,
                         activebackground="#137078" if primary else "#d7e3ee",
                         activeforeground=WHITE if primary else INK, cursor="hand2")

    def card(self, bottom=12):
        frame = tk.Frame(self.body, bg=WHITE, highlightbackground=RULE, highlightthickness=1)
        frame.pack(fill="x", pady=(0, bottom))
        return frame

    def show(self, index):
        self.page = index
        if getattr(self, "restore_state", False):
            try:
                self.state.set_setting("last_page", str(index))
            except Exception:
                pass
        self.foot.set((("已移除本地记录。" if self.undo_record else ""),
                       "查看本机 AGY CLI 版本、隔离兼容自检与官方更新。",
                       "管理工作区 Stop Hook 与指定对话 Telegram 完成提醒。",
                       "集中配置托盘驻留、刷新周期、排序方式与本机数据。")[index])
        for widget in self.body.winfo_children():
            widget.destroy()
        for i, btn in enumerate(self.nav):
            btn.configure(bg=NAV_ON if index == i else NAV)
        (self.account_page, self.update_page, self.telegram_page, self.settings_page)[index]()
        self.show_undo()

    def save_window_state(self):
        if not getattr(self, "restore_state", False) or not self.root.winfo_exists():
            return
        try:
            if self.root.state() == "normal":
                self.state.set_setting("window_geometry", self.root.geometry())
        except (tk.TclError, OSError, sqlite3.Error):
            pass

    def on_window_close_request(self):
        self.save_window_state()
        if self.minimize_to_tray and self.tray and self.tray.available:
            self.root.withdraw()
            self.foot.set("已最小化到系统托盘，双击托盘图标可恢复窗口。")
            return
        self.exit_application()

    def exit_application(self):
        self.save_window_state()
        self.closed.set()
        self.default_cancel.set()
        self.profile_cancel.set()
        self.update_cancel.set()
        if self.tray:
            self.tray.stop()
        if self.root.winfo_exists():
            self.root.destroy()

    def activate_from_external(self, page=None):
        if self.closed.is_set() or not self.root.winfo_exists():
            return
        if self.root.state() in {"withdrawn", "iconic"}:
            self.root.deiconify()
        self.root.lift()
        self.root.focus_force()
        if self.login_dialog and self.login_dialog.window.winfo_exists():
            self.login_dialog.window.lift()
            self.login_dialog.window.focus_force()
            return
        if page is not None and 0 <= page < len(PAGE_NAMES):
            self.show(page)

    def notify_quota_transitions(self, email, snapshot):
        if not snapshot or not getattr(self, "quota_alerts_enabled", True):
            return
        transitions = self.quota_alerts.evaluate_snapshot(email, snapshot)
        if not transitions or not self.tray or not self.tray.available:
            return
        for item in transitions[:2]:
            bucket_name = BUCKETS.get(item.bucket, item.bucket)
            if item.is_depleted:
                self.tray.show_toast("AGY 额度已耗尽", f"{email} · {bucket_name} 已降至 0%", warning=True)
            elif item.is_increased:
                self.tray.show_toast("AGY 额度已恢复", f"{email} · {bucket_name} 恢复至 {item.current}%", warning=False)

    def error_text(self, code, default="操作失败。"):
        return ERRORS.get(code, default)

    @staticmethod
    def fmt_local_time(value):
        return local_time(value)

    def open_folder(self, path):
        Path(path).mkdir(parents=True, exist_ok=True)
        try:
            os.startfile(str(path))
        except OSError:
            messagebox.showinfo("目录位置", str(path), parent=self.root)

    def set_minimize_to_tray(self, enabled):
        self.minimize_to_tray = bool(enabled)
        self.state.set_setting("minimize_to_tray", "on" if enabled else "off")
        self.foot.set("关闭窗口时将最小化到系统托盘。" if enabled else "关闭窗口时将直接退出工具箱。")

    def set_quota_alerts(self, enabled):
        self.quota_alerts_enabled = bool(enabled)
        self.state.set_setting("quota_alerts", "on" if enabled else "off")
        self.foot.set("已开启额度耗尽/恢复托盘提醒。" if enabled else "已关闭额度变化托盘提醒。")

    def set_auto_refresh(self, enabled):
        self.auto_refresh_enabled = bool(enabled)
        self.state.set_setting("auto_refresh", "on" if enabled else "off")
        if self.page == 0:
            self.refresh_accounts()
        self.foot.set("已开启自动定时刷新。" if enabled else "已暂停自动定时刷新（仍可手动刷新）。")

    def set_auto_refresh_minutes(self, minutes):
        self.auto_refresh_minutes = int(minutes)
        self.state.set_setting("auto_refresh_minutes", str(self.auto_refresh_minutes))
        if self.last_check is not None and not self.failures:
            self.next_check = self.last_check + self.auto_refresh_minutes * 60
        self.foot.set(f"自动刷新周期已更新为每 {self.auto_refresh_minutes} 分钟一轮。")

    def set_order_mode(self, mode):
        if mode not in {"fixed", "current_first"}:
            return
        self.order_mode = mode
        self.state.set_setting("order_mode", mode)
        if self.page == 0:
            self.refresh_accounts()
        self.foot.set("账号列表已切换为固定顺序。" if mode == "fixed" else "账号列表已切换为当前账号置顶。")

    def run_dpapi_migration(self):
        def done(res):
            count = res.get("upgraded", 0)
            self.foot.set(f"已将 {count} 份旧明文档案升级为 Windows DPAPI 加密保护。" if count else "所有托管登录档案均已受 Windows DPAPI 保护。")
            messagebox.showinfo("档案保护检查", self.foot.get(), parent=self.root)
        self.action(self.library.migrate_plaintext_profiles, done)


    def action(self, callback, on_success=None):
        try:
            result = callback()
        except (DomainError, OSError, sqlite3.Error) as exc:
            detail = (ERRORS.get(exc.code, "无法完成此操作。") + f"\n\n{exc.code}: {exc}"
                      if isinstance(exc, DomainError) else "本机数据暂不可用，请关闭窗口后重试。")
            messagebox.showerror("操作未完成", detail, parent=self.root)
            return
        if on_success:
            on_success(result)

    def account_page(self):
        toolbar = tk.Frame(self.body, bg=BG)
        toolbar.pack(fill="x", pady=(0, 10))
        self.refresh_button = self.button(toolbar, "刷新当前额度", self.refresh_default, True)
        self.refresh_button.pack(side="left")
        self.login_button = self.button(toolbar, "＋ 登录新账号", self.login_new)
        self.login_button.pack(side="left", padx=7)
        archives = tk.Menubutton(toolbar, text="登录档案 ▾", relief="flat", bg="#e9eff5",
                                 fg=INK, font=(FONT, 9), padx=10, pady=6)
        menu = tk.Menu(archives, tearoff=False)
        menu.add_command(label="接入本机已有备份…", command=self.adopt_backups)
        menu.add_command(label="导入登录档案…", command=self.profile_import)
        menu.add_checkbutton(label="自动保存已核对的登录", variable=self.auto_profile, command=self.profile_auto)
        menu.add_separator()
        menu.add_command(label="打包导出账号库 (.zip)…", command=self.export_bundle_ui)
        menu.add_command(label="导入账号库包 (.zip)…", command=self.import_bundle_ui)
        menu.add_separator()
        menu.add_command(label="备份当前登录…", command=lambda: self.login_archive(False))
        menu.add_command(label="从备份恢复登录…", command=lambda: self.login_archive(True))
        archives.configure(menu=menu)
        archives.pack(side="left")
        self.button(toolbar, "导出清单", self.export_accounts).pack(side="right")
        self.button(toolbar, "导入清单", self.import_accounts).pack(side="right", padx=6)

        current = self.card()
        area = tk.Frame(current, bg="#eaf5f5")
        area.pack(fill="x")
        area.columnconfigure(0, weight=1)
        self.current_label = self.tag(area, "新终端默认账号", bg="#eaf5f5", fg=MUTED, size=9)
        self.current_label.configure(wraplength=415)
        self.current_label.grid(
            row=0, column=0, sticky="w", padx=13, pady=(9, 0))
        self.current_hint = self.tag(area, "", bg="#eaf5f5", bold=True, size=11, wrap=462)
        self.current_hint.grid(row=1, column=0, sticky="w", padx=13, pady=(2, 9))
        self.connect_button = self.button(area, "连接 Agy", lambda: self.start_account("connect"))
        self.connect_button.grid(row=0, column=1, rowspan=2, padx=(0, 13))
        self.cancel_button = self.button(area, "取消等待", self.cancel_account)
        self.cancel_button.grid(row=0, column=2, rowspan=2, padx=(0, 13))
        note = tk.Frame(current, bg=WHITE)
        note.pack(fill="x", padx=13, pady=8)
        note.columnconfigure(0, weight=1)
        self.usage_hint = self.tag(note, "", fg=MUTED, size=9)
        self.usage_hint.grid(row=0, column=0, sticky="ew")
        self.usage_hint.bind("<Configure>", lambda e: self.usage_hint.configure(wraplength=max(1, e.width - 1)))
        self.quota_button = self.button(note, "官方额度面板…", self.open_usage)
        self.quota_button.grid(row=0, column=1, padx=(8, 0))

        self.fix_button = self.button(note, "", self.recover)
        self.diag_button = self.button(note, "诊断", self.diagnostics)
        self.login_save_toggle = tk.Checkbutton(note, text="自动保存已核对的登录", variable=self.auto_profile,
                                               command=self.profile_auto, bg=WHITE, font=(FONT, 9))

        self.recovery_frame = tk.Frame(self.body, bg="#fff7e6", highlightbackground="#f3d28b", highlightthickness=1)
        self.recovery_frame.columnconfigure(0, weight=1)
        self.recovery_label = self.tag(self.recovery_frame, "", bg="#fff7e6", fg="#8a5a00", size=9, wrap=540)
        self.recovery_label.grid(row=0, column=0, sticky="w", padx=12, pady=8)
        rec_btns = tk.Frame(self.recovery_frame, bg="#fff7e6")
        rec_btns.grid(row=0, column=1, padx=10, pady=6)
        self.rec_recheck_btn = self.button(rec_btns, "重新检查", self.recheck_recovery)
        self.rec_recheck_btn.pack(side="left", padx=(0, 5))
        self.rec_restore_btn = self.button(rec_btns, "恢复切换前账号", self.restore_recovery_ui, True)
        self.rec_abandon_btn = self.button(rec_btns, "保留当前并解除锁定", self.abandon_recovery_ui)
        self.rec_abandon_btn.pack(side="left", padx=(5, 0))

        self.list_header = tk.Frame(self.body, bg=BG)
        self.list_header.pack(fill="x", pady=(0, 7))
        self.tag(self.list_header, "账号列表", bg=BG, bold=True).pack(side="left")
        self.schedule_hint = self.tag(
            self.list_header,
            f"自动：{self.auto_refresh_minutes} 分钟/轮 · 间隔 ≥15 秒" if self.auto_refresh_enabled else "自动刷新已暂停 · 手动间隔 ≥15 秒",
            bg=BG, fg=MUTED, size=9,
        )
        self.schedule_hint.pack(side="left", padx=12)
        self.refresh_all_button = self.button(self.list_header, "刷新全部", self.refresh_profiles)
        self.refresh_all_button.pack(side="right")
        self.stop_refresh_button = self.button(self.list_header, "停止后续", self.stop_profile_refresh)
        self.filter_entry = ttk.Entry(self.list_header, textvariable=self.search, width=23)
        self.filter_label = self.tag(self.list_header, "筛选邮箱 / 别名", bg=BG, fg=MUTED, size=9)


        listing = tk.Frame(self.body, bg=BG)
        listing.pack(fill="both", expand=True)
        self.accounts_canvas = tk.Canvas(listing, bg=BG, bd=0, highlightthickness=0, yscrollincrement=24)
        scroll = ttk.Scrollbar(listing, orient="vertical", command=self.accounts_canvas.yview)
        self.accounts_canvas.configure(yscrollcommand=scroll.set)
        scroll.pack(side="right", fill="y", padx=(6, 0))
        self.accounts_canvas.pack(side="left", fill="both", expand=True)
        self.cards = tk.Frame(self.accounts_canvas, bg=BG)
        item = self.accounts_canvas.create_window(0, 0, window=self.cards, anchor="nw")
        def resize(event):
            self.accounts_canvas.itemconfigure(item, width=event.width)
            wide = event.width >= self.root.winfo_fpixels("1i") * 12
            if wide != self.wide:
                self.wide = wide
                self.refresh_accounts()
            else:
                self.sync_filter()
        self.accounts_canvas.bind("<Configure>", resize)
        def cards_resized(event):
            self.accounts_canvas.configure(scrollregion=self.accounts_canvas.bbox("all"))
            self.sync_filter()
        self.cards.bind("<Configure>", cards_resized)
        self.refresh_accounts()

    def login_archive(self, restoring):
        from login_backup import AgySlot, backup, folder, restore
        if self.pending_account or self.verify_goal or getattr(self, "archive_busy", False):
            messagebox.showinfo("登录备份", "请先完成正在进行的登录操作。", parent=self.root)
            return
        if restoring:
            path = filedialog.askopenfilename(parent=self.root, title="选择登录备份（不是邮箱清单）",
                                              initialdir=folder(), filetypes=[("AGY 登录备份", "*.json")])
            if not path:
                return
        elif not messagebox.askokcancel("备份当前登录", "将当前 AGY 登录保存为本机明文 JSON。"
                                       "文件可用于恢复登录，请勿分享。", parent=self.root):
            return
        def run(observe):
            if restoring:
                email, groups = restore(path, AgySlot(), observe)
                self.library.setting("intended", email)
                return f"已恢复 {email}，新 CLI 已核对 {groups} 个额度组。"
            email, file = backup(folder(), AgySlot(), observe)
            self.library.save(read_file(file))
            return f"{email} 的登录已存入档案。备份文件：\n{file}"
        self.archive_task("正在恢复登录…" if restoring else "正在保存登录…", run)

    def profile_auto(self):
        enabled = self.auto_profile.get()
        if enabled and not messagebox.askokcancel("自动保存已核对的登录",
                "只保存新 AGY 进程核对过的账号，以本机明文 JSON 保留当前和上一版登录。不会刷新其他账号。",
                parent=self.root):
            self.auto_profile.set(False)
            return
        self.library.setting("auto", "on" if enabled else "off")
        if not self.pending_account and not self.verify_goal:
            self.epoch += 1
            self.refresh_pending = False
            self.refresh_default()

    def adopt_backups(self):
        candidates, skipped = local_candidates(folder())
        already = self.library.options()[2]
        new = [doc for email, doc in candidates.items() if email not in already]
        note = f"（{skipped} 个文件无法读取）" if skipped else ""
        if not new:
            messagebox.showinfo("接入本机已有备份", "没有尚未接入的本机备份。" + note, parent=self.root)
            return
        emails = "\n".join(item["email"] for item in new)
        if messagebox.askokcancel("接入本机已有备份", "每个账号取最新可读的备份，已有档案不变，不切换登录。\n\n" +
                                  emails + "\n" + note, parent=self.root):
            for item in new:
                self.action(lambda doc=item: self.library.save(doc, imported=True))
            self.refresh_accounts()

    def profile_import(self):
        path = filedialog.askopenfilename(parent=self.root, title="导入登录档案（不会切换账号）",
                                          initialdir=folder(), filetypes=[("AGY 登录 JSON", "*.json")])
        if not path:
            return
        def preview(payload):
            email = payload["email"]
            if messagebox.askokcancel("导入登录档案", f"将 {email} 保存到本机，可从卡片发起切换。不会改变当前登录。",
                                      parent=self.root):
                def done(added):
                    self.refresh_accounts()
                    self.foot.set(f"{email} 的登录档案" + ("已导入。" if added else "已存在，无需重复导入。"))
                self.action(lambda: self.library.save(payload, imported=True), done)
        self.action(lambda: read_file(path), preview)

    def profile_export(self, email, previous=False):
        path = filedialog.asksaveasfilename(parent=self.root, title="导出登录档案（明文，请勿分享）",
                                           defaultextension=".json", confirmoverwrite=False,
                                           filetypes=[("AGY 登录 JSON", "*.json")])
        if path:
            self.action(lambda: self.library.export(email, path, previous),
                        lambda _: self.foot.set(f"{email} 的登录档案已导出。"))

    def save_card_login(self, email):
        if not messagebox.askokcancel("保存登录", f"将核对 {email}，把它的登录保存为本机明文 JSON。", parent=self.root):
            return
        def run(observe):
            slot = AgySlot()
            _, payload = capture(slot, observe, email)
            self.library.save(payload, source_slot=slot)
            return f"已保存 {email}，以后可从账号卡片切回。"
        self.archive_task("正在核对并保存登录…", run)

    def forget_profile(self, email):
        if messagebox.askyesno("忘记登录档案", f"移除 {email} 的托管登录档案（含上一版）？独立备份、卡片和 AGY 登录不变。",
                               parent=self.root):
            self.action(lambda: self.library.forget(email), lambda _: self.refresh_accounts())

    def export_bundle_ui(self):
        include_profiles = messagebox.askyesno(
            "打包导出账号库",
            "是否在压缩包中包含登录档案？\n\n"
            "· 选「是」：导出账号清单 + 额度缓存 + 明文登录档案（可跨机恢复登录，请妥善保管，切勿分享）。\n"
            "· 选「否」：仅导出账号清单与额度缓存，不含登录凭据。",
            parent=self.root,
        )
        path = filedialog.asksaveasfilename(
            parent=self.root,
            title="导出账号库压缩包（含凭据请勿分享）" if include_profiles else "导出账号库压缩包（不含凭据）",
            defaultextension=".zip",
            initialfile=f"agy-accounts-{datetime.now().strftime('%Y%m%d-%H%M')}.zip",
            confirmoverwrite=False,
            filetypes=[("AGY 账号库包", "*.zip")],
        )
        if not path:
            return
        replace = Path(path).exists()
        if replace and not messagebox.askyesno("替换已有压缩包？", f"替换 {Path(path).name}？取消将保留原文件。", parent=self.root):
            return
        self.action(
            lambda: export_bundle(self.state, self.library, path, include_profiles=include_profiles, replace=replace),
            lambda res: self.foot.set(
                f"已导出账号库包：{res['accounts']} 个账号，{res['snapshots']} 份额度缓存，{res['profiles']} 份登录档案。"
            ),
        )

    def import_bundle_ui(self):
        path = filedialog.askopenfilename(
            parent=self.root,
            title="导入账号库压缩包（不会改变当前默认登录）",
            filetypes=[("AGY 账号库包", "*.zip")],
        )
        if not path:
            return
        def preview(info):
            want_profiles = False
            if info["profiles"] > 0:
                want_profiles = messagebox.askyesno(
                    "导入登录档案？",
                    f"此压缩包包含 {info['accounts']} 个账号、{info['snapshots']} 份额度缓存和 {info['profiles']} 份登录档案。\n\n"
                    "是否一并导入登录档案？（已存在且不同的档案默认保留，不会切换当前默认登录）",
                    parent=self.root,
                )
            elif not messagebox.askokcancel(
                "导入账号库压缩包",
                f"将合并 {info['accounts']} 个账号与 {info['snapshots']} 份额度缓存（不含登录档案）。\n不会改变当前默认登录。",
                parent=self.root,
            ):
                return
            def done(res):
                self.refresh_accounts()
                self.foot.set(
                    f"导入完成：新增账号 {res['accounts_added']}、快照 {res['snapshots_imported']}、"
                    f"新增档案 {res['profiles_added']}（跳过 {res['profiles_skipped']}）。"
                )
            self.action(lambda: import_bundle(self.state, self.library, path, import_profiles=want_profiles), done)
        self.action(lambda: inspect_bundle(path), preview)

    def recheck_recovery(self):
        try:
            slot = AgySlot()
        except DomainError:
            slot = None
        self.recovery_notice = inspect_recovery(self.library, slot)
        self.refresh_accounts()
        if not self.recovery_notice:
            self.foot.set("恢复状态已清除，账号切换已解锁。")

    def restore_recovery_ui(self):
        notice = self.recovery_notice
        if not notice or not notice.get("can_restore"):
            return
        if not messagebox.askokcancel(
            "恢复切换前账号",
            f"尝试将 Windows 默认登录恢复为切换前账号（{notice.get('previous_email')}），并由新 CLI 核对。\n"
            "若检测到其他程序已写入第三方账号，将停止且不覆盖。",
            parent=self.root,
        ):
            return
        tx_id = notice["id"]
        def run(observe):
            obs = restore_recovery(self.library, tx_id, AgySlot(), observe)
            self.state.record_default(obs)
            self.recovery_notice = inspect_recovery(self.library)
            return f"已恢复并确认 {obs['email']}，切换锁定已解除。"
        self.archive_task("正在恢复切换前账号并核对…", run)

    def abandon_recovery_ui(self):
        notice = self.recovery_notice
        if not notice:
            return
        if not messagebox.askokcancel(
            "保留当前登录并解除锁定",
            "将当前未完成恢复记录归档到 recovery/abandoned 目录并解除切换锁定。\n不会改动当前 Windows 默认登录。",
            parent=self.root,
        ):
            return
        tx_id = notice["id"]
        def done(_):
            self.recovery_notice = inspect_recovery(self.library)
            self.refresh_accounts()
            self.foot.set("已归档恢复记录并解除锁定。")
        self.action(lambda: abandon_recovery(self.library, tx_id), done)

    def switch_profile(self, target):
        source = (self.default_observation or {}).get("email")
        origin = source or "未确认（只允许在没有登录时写入）"
        if not messagebox.askokcancel("切换新终端默认账号",
                f"当前：{origin}\n目标：{target}\n\n先保全当前登录，再切换并核对目标。其他账号的旧终端刷新时可能改变默认账号。",
                parent=self.root):
            return
        def run(observe):
            obs = switch(self.library, target, source, AgySlot(), observe)
            self.state.record_default(obs)
            return f"新 CLI 已确认 {target}。" + ("额度已更新。" if obs["quota_ready"] else "额度暂不可用。")
        self.archive_task("正在保存原登录、切换并核对…", run)

    def archive_task(self, caption, job, then=None):
        if ((self.pending_account and then is None) or self.refresh_pending or self.verify_goal
                or self.profile_pending or self.login_dialog or getattr(self, "archive_busy", False)):
            return
        # A modal progress window keeps user actions serialized without blocking Tk.
        dlg = tk.Toplevel(self.root)
        dlg.title("登录备份")
        dlg.transient(self.root)
        dlg.grab_set()
        dlg.protocol("WM_DELETE_WINDOW", lambda: None)
        self.tag(dlg, caption).pack(padx=24, pady=16)
        self.epoch += 1
        self.refresh_pending = False
        self.archive_busy = True
        cli = selected_cli(self.state.path.parent)
        directory = self.state.path.parent
        q = queue.SimpleQueue()
        def worker():
            try:
                def observe():
                    with self.query_interval.slot(self.closed):
                        with query_context(cancel=self.closed, state_dir=directory):
                            return query_default(cli)
                q.put((job(observe), True))
            except DomainError as exc:
                self.logger.warn(f"archive_task failed: {exc.code}: {exc}")
                messages = {"backup_empty": "当前没有 AGY 登录。", "backup_format": "不是可还原的 AGY 登录备份。",
                            "backup_occupied": "当前已有其他或更新的登录，没有覆盖。",
                            "backup_dependency": "备份功能需要 Windows 凭据管理器支持。",
                            "backup_changed": "登录状态发生变化，请重新核对。",
                            "restore_unverified": "凭据已存在，但新 CLI 未核对成功。备份仍保留。",
                            "backup_vault": "无法访问 Windows 中的 AGY 登录条目。"}
                q.put((messages.get(exc.code, ERRORS.get(exc.code, "操作未完成。")) + " (" + exc.code + ")", False))
            except OSError as exc:
                self.logger.error("archive_task io", exc)
                q.put(("本地备份文件无法读写。", False))
            except Exception as exc:
                self.logger.error("archive_task unexpected", exc)
                q.put(("备份未能完成，请检查 Windows 凭据管理器集成。", False))
        def collect():
            if self.closed.is_set() or not self.root.winfo_exists():
                self.archive_busy = False
                return
            try:
                msg, ok = q.get_nowait()
            except queue.Empty:
                self.root.after(100, collect)
                return
            self.archive_busy = False
            if dlg.winfo_exists():
                dlg.destroy()
            if ok and then:
                then()
                return
            (messagebox.showinfo if ok else messagebox.showerror)("登录档案", msg, parent=self.root)
            self.refresh_default()
        threading.Thread(target=worker, daemon=True).start()
        self.root.after(100, collect)

    def scroll_accounts(self, event):
        if self.page == 0 and self.accounts_canvas.winfo_ismapped():
            if str(event.widget).startswith(str(self.accounts_canvas)):
                self.accounts_canvas.yview_scroll(-1 if event.delta > 0 else 1, "units")

    def fresh_email(self, data):
        event = data.get("last_live_observation")
        if (event and self.observer_process and self.observer_process[1].poll() is None
                and self.observer_process[0] == data.get("observer_id")):
            return event["email"]
        return None

    def refresh_accounts(self, data=None):
        if self.page != 0:
            return
        self.status = self.state.accounts() if data is None else data
        entries = self.status["accounts"]
        _, intended, self.profile_emails = self.library.options()
        fresh = self.fresh_email(self.status)
        pending = self.pending_account
        default = self.default_observation
        checked = self.status.get("last_default_observation")
        if default:
            message = default["email"]
            hint = (f"{local_time(default['snapshot']['captured_at'])} 核对 · 额度已刷新。"
                    if default["quota_ready"] else "账号已核对，本次额度不可用，保留上次快照。")
        elif pending:
            message, hint = "等待官方登录" if pending.kind != "connect" else "正在连接 Agy", ""
        elif self.refresh_pending:
            message, hint = "正在核对…", "正在后台读取账号和额度，不会打开终端。"
        elif self.background_error == "agy_sign_in_required":
            message, hint = "Agy 尚未登录", "点击「登录新账号」，在 Google 官方页面完成登录。"
        elif fresh:
            message, hint = "该会话账号 · " + fresh, "这个会话已确认；新终端的默认账号尚未核对。"
        elif checked:
            message = "最近核对 · " + checked["email"]
            hint = f"{local_time(checked['captured_at'])} 确认；本次默认账号尚未核对。"
        else:
            message, hint = "尚未核对", "登录后会自动显示账号；后台核对不可用时可连接 Agy。"
        if self.background_error and not pending and not self.refresh_pending:
            hint = ERRORS.get(self.background_error, "后台核对不可用，原有账号和额度已保留。")
        title = "新终端默认账号"
        if pending and pending.kind in {"new", "switch"}:
            title = "添加账号" if pending.kind == "new" and entries else "首次登录" if pending.kind == "new" else "重新登录"
            message = f"目标：{pending.target or '在 Google 页面选择新账号'}"
            actual = fresh if pending.observer and not self.preparing else None
            title += "   /   " + (f"终端返回 {actual}" if actual else f"开始前：{self.login_source or '未核对'}")
        elif self.verify_goal:
            goal, kind = self.verify_goal
            title = "核对新终端默认账号"
            message = f"目标：{goal or '新登录的账号'}"
            if default:
                hint = f"新终端实际返回 {default['email']}。"
        if self.refresh_pending and not pending:
            hint = "后台核对中，已有额度仍保留。"
        if self.background_error == "usage_unverified_version" and self.cli_version:
            hint = f"Agy {self.cli_version} 尚未验证后台额度，可用官方额度面板。"
        self.current_label.configure(text=title)
        self.current_hint.configure(text=message)
        notice = self.account_note or hint
        if default and intended and default["email"] != intended and not (pending or self.verify_goal or self.refresh_pending):
            notice = f"上次切换到 {intended}，新终端现在使用 {default['email']}。旧会话刷新或外部换号都可能导致变化。"
        if self.background_error and self.account_note and default and not default["quota_ready"]:
            notice += " " + hint
        self.usage_hint.configure(text=notice)
        busy = pending is not None or self.refresh_pending or self.profile_pending or self.verify_goal is not None or self.login_dialog is not None
        self.refresh_button.configure(text="刷新中…" if self.refresh_pending else "刷新当前额度",
                                      state="disabled" if busy else "normal")
        self.login_button.configure(state="disabled" if pending or self.login_dialog or getattr(self, "archive_busy", False) else "normal")
        self.refresh_all_button.configure(text=f"刷新 {self.profile_done}/{len(self.profile_targets)}" if self.profile_pending else "刷新全部",
                                          state="disabled" if busy or not self.profile_emails else "normal")
        if self.profile_pending:
            self.stop_refresh_button.configure(state="disabled" if self.profile_cancel.is_set() else "normal")
            self.stop_refresh_button.pack(side="right", padx=6)
        else:
            self.stop_refresh_button.pack_forget()
        self.connect_button.grid_remove()
        self.connect_button.configure(state="normal")
        self.cancel_button.grid_remove()
        self.quota_button.grid_remove()
        self.fix_button.grid_remove()
        self.diag_button.grid_remove()
        self.login_save_toggle.grid_remove()
        if pending and pending.kind == "new" and self.preparing:
            self.login_save_toggle.grid(row=0, column=4, padx=4)
        if pending:
            self.cancel_button.grid()
            if pending.observer is None:
                self.connect_button.configure(text="正在准备登录…" if self.login_starting else
                                              "打开登录终端" if self.preparing else "继续登录",
                                              state="disabled" if self.login_starting else "normal",
                                              command=self.continue_login)
                self.connect_button.grid()
            elif "/logout" in self.account_note:
                self.fix_button.configure(text="复制 /logout", command=self.copy_logout)
                self.fix_button.grid(row=0, column=1)
        elif self.verify_goal:
            self.cancel_button.grid()
            if not self.refresh_pending:
                self.connect_button.configure(text="重新核对", command=self.refresh_default)
                self.connect_button.grid()
        elif not self.refresh_pending:
            if not default and not fresh and self.background_error not in (
                    self.PATH_ERRORS | {"agy_sign_in_required", "usage_unverified_version"}):
                self.connect_button.configure(text="连接 Agy", command=lambda: self.start_account("connect"))
                self.connect_button.grid()
            if self.background_error == "usage_unverified_version" or (not default and fresh):
                self.quota_button.grid()
            if self.background_error:
                action = ("选择 agy.exe…" if self.background_error in self.PATH_ERRORS else
                          "去登录" if self.background_error == "agy_sign_in_required" else
                          "自检兼容…" if self.background_error == "usage_unverified_version" else "重试")
                self.fix_button.configure(
                    text="自检中…" if self.verify_compat_pending and self.background_error == "usage_unverified_version" else action,
                    state="disabled" if self.verify_compat_pending else "normal",
                    command=self.recover,
                )
                self.fix_button.grid(row=0, column=2, padx=4)
                self.diag_button.grid(row=0, column=3)
        self.recovery_notice = inspect_recovery(self.library)
        if self.recovery_notice:
            self.recovery_label.configure(text=self.recovery_notice["message"])
            if self.recovery_notice.get("can_restore"):
                self.rec_restore_btn.pack(side="left", padx=(0, 5))
            else:
                self.rec_restore_btn.pack_forget()
            self.recovery_frame.pack(before=self.list_header, fill="x", pady=(0, 10))
        else:
            self.recovery_frame.pack_forget()
        self.render_cards(entries, default, fresh, busy)

    def sync_filter(self):
        if self.page != 0 or not hasattr(self, "status"):
            return
        needed = len(self.status["accounts"]) > 2 and (self.search.get() or
                  self.cards.winfo_reqheight() > self.accounts_canvas.winfo_height() + 2)
        if needed:
            self.schedule_hint.pack_forget()
            self.filter_entry.pack(side="right", padx=(5, 18))
            self.filter_label.pack(side="right")
        else:
            self.schedule_hint.pack(side="left", padx=12)
            self.filter_entry.pack_forget()
            self.filter_label.pack_forget()

    def render_cards(self, entries, default, fresh, busy):
        default_email = default["email"] if default else None
        offset = self.accounts_canvas.yview()[0]
        focus = self.root.focus_get()
        previous_focus = next((key for key, widget in getattr(self, "card_controls", {}).items()
                               if widget is focus), None)
        self.card_controls = {}
        self.card_actions = {}
        self.card_status = {}
        self.card_amounts = {}
        self.card_time_labels = []
        self.card_reset_labels = []
        for child in self.cards.winfo_children():
            child.destroy()
        term = self.search.get().strip().casefold() if len(entries) > 2 else ""
        entries = [item for item in entries if term in item["email"].casefold() or term in item["alias"].casefold()]
        columns = 2 if self.wide and len(entries) > 1 else 1
        self.cards.columnconfigure(0, weight=1, uniform="cards")
        self.cards.columnconfigure(1, weight=columns-1, uniform="cards" if columns == 2 else "")
        if not entries:
            empty = tk.Frame(self.cards, bg=WHITE, highlightbackground=RULE, highlightthickness=1)
            empty.grid(row=0, column=0, sticky="ew")
            self.tag(empty, "没有匹配的账号" if term else "还没有保存的账号", bold=True).pack(anchor="w", padx=16, pady=(13, 2))
            self.tag(empty, "换个邮箱或别名试试。" if term else "已有登录会在核对后自动加入；也可以登录新账号或导入清单。",
                     fg=MUTED).pack(anchor="w", padx=16, pady=(1, 13))
            return
        ordered = (sorted(entries, key=lambda item: item["email"] != default_email)
                   if self.order_mode == "current_first" else entries)
        for i, entry in enumerate(ordered):
            email, alias, snapshot = entry["email"], entry["alias"], entry["snapshot"]
            current = email == default_email
            card = tk.Frame(self.cards, bg=WHITE, highlightbackground="#81b9bb" if current else RULE,
                            highlightthickness=1)
            card.grid(row=i // columns, column=i % columns, sticky="new", pady=(0, 9),
                      padx=(0, 7 if columns == 2 and i % columns == 0 else 0))
            top = tk.Frame(card, bg=WHITE)
            top.pack(fill="x", padx=13, pady=(10, 2))
            top.columnconfigure(0, weight=1)
            status = ("当前默认" if current else "接入会话" if fresh == email else "独立额度" if email in self.profile_refreshed
                      else "历史额度" if snapshot else "已保存")
            self.card_status[email] = status
            self.tag(top, alias, bold=True, size=11, wrap=305).grid(row=0, column=0, sticky="w")
            self.tag(top, email, fg=MUTED, size=9, wrap=365).grid(row=1, column=0, sticky="w", pady=(3, 0))
            badge = status + " · 已存登录" if email in self.profile_emails else status
            self.tag(top, badge, bg="#e3f2f2" if current else "#eff3f7", fg=ACCENT if current else MUTED,
                     bold=True, size=9, px=8, py=3).grid(row=0, column=1, sticky="ne", padx=(8, 0))
            if snapshot and snapshot.get("quota"):
                items = list(snapshot["quota"].items())
                meter = tk.Frame(card, bg=WHITE)
                meter.pack(fill="x", padx=13)
                meter.columnconfigure(2, weight=1)
                self.card_amounts[email] = [self.quota_row(meter, row, key, bucket)
                                             for row, (key, bucket) in enumerate(items[:6])]
                if len(items) > 6:
                    self.tag(card, f"另有 {len(items) - 6} 组，见额度详情", fg=MUTED, size=9).pack(
                        anchor="w", padx=13, pady=(3, 0))
            else:
                self.card_amounts[email] = []
                self.tag(card, "暂无额度快照", fg=MUTED, size=9).pack(anchor="w", padx=13, pady=(5, 0))
            actions = tk.Frame(card, bg=WHITE)
            actions.pack(fill="x", padx=13, pady=(8, 10))
            if snapshot:
                time_lbl = self.tag(actions, (snapshot["plan_tier"] + " · " if snapshot.get("plan_tier") else "")
                                    + relative_time(snapshot["captured_at"]), fg=MUTED, size=9)
                time_lbl.pack(side="left")
                self.card_time_labels.append((time_lbl, snapshot))
            code = self.profile_errors.get(email)
            if code:
                problem = tk.Frame(card, bg=WHITE)
                problem.pack(before=actions, fill="x", padx=13, pady=(5, 0))
                problem.columnconfigure(0, weight=1)
                self.tag(problem, ERRORS.get(code, "查询暂不可用，历史额度仍保留。"), fg="#a33c32", size=9, wrap=420).grid(
                    row=0, column=0, sticky="w")
                if self.profile_verification.get(email):
                    self.button(problem, "验证账号…", lambda key=email: self.open_verification(key)).grid(
                        row=0, column=1, padx=(8, 0))
            managed = email in self.profile_emails
            login = self.button(actions, "切换到此账号" if managed else "登录此账号…",
                                (lambda key=email: self.switch_profile(key)) if managed else
                                (lambda key=email: self.login_selected(key)), managed)
            if current and not managed:
                login.configure(text="保存登录", command=lambda key=email: self.save_card_login(key),
                                state="disabled" if busy else "normal")
                login.pack(side="right")
            if not current:
                login.configure(state="disabled" if busy else "normal")
                login.pack(side="right")
            menu = tk.Menubutton(actions, text="更多 ▾", bg="#e9eff5", fg=INK, relief="flat", bd=0,
                                 font=(FONT, 9), padx=9, pady=6, direction="below")
            choices = tk.Menu(menu, tearoff=False)
            if managed:
                choices.add_command(label="导出登录档案…", command=lambda key=email: self.profile_export(key))
                if self.profile_emails[email]:
                    choices.add_command(label="导出上一版登录…", command=lambda key=email: self.profile_export(key, True))
                choices.add_command(label="忘记登录档案…", command=lambda key=email: self.forget_profile(key))
                choices.add_command(label="独立重新登录…", command=lambda key=email: self.login_reauth(key))
                if not current:
                    choices.add_command(label="通过共享终端重新登录…", command=lambda key=email: self.login_selected(key))
                choices.add_separator()
            else:
                choices.add_command(label="独立登录并保存档案…", command=lambda key=email: self.login_reauth(key))
                choices.add_separator()
            choices.add_command(label="复制邮箱", command=lambda key=email: self.copy_email(key))
            choices.add_command(label="修改别名…", command=lambda key=email: self.rename(key))
            choices.add_command(label="移除本地记录…", command=lambda key=email: self.remove(key))
            menu.configure(menu=choices, state="disabled" if busy else "normal")
            menu.pack(side="right", padx=5)
            detail = self.button(actions, "额度详情", lambda data=entry: self.open_details(data))
            detail.configure(state="normal" if snapshot and snapshot.get("quota") else "disabled")
            detail.pack(side="right")
            refreshing = self.profile_pending and self.profile_done < len(self.profile_targets) and email == self.profile_targets[self.profile_done]
            refresh = self.button(actions, ("等待中…" if self.profile_waiting else "刷新中…") if refreshing else
                                  "验证后重试" if code == "usage_verification_required" else "刷新额度",
                                  lambda key=email: self.refresh_card(key))
            refresh.configure(state="disabled" if busy or not (managed or current) else "normal")
            refresh.pack(side="right", padx=(0, 5))
            self.card_actions[email] = login
            self.card_controls.update({(email, "login"): login, (email, "more"): menu, (email, "detail"): detail})
            self.card_controls[email, "refresh"] = refresh
        if previous_focus in self.card_controls:
            widget = self.card_controls[previous_focus]
            if widget.winfo_manager() and str(widget.cget("state")) != "disabled":
                widget.focus_set()
        # Restore the scroll position after the cards' requested height is recalculated.
        canvas = self.accounts_canvas
        def layout_done():
            if canvas.winfo_exists():
                canvas.yview_moveto(offset)
                self.sync_filter()
        self.root.after_idle(layout_done)

    @staticmethod
    def bucket_amount(bucket):
        fraction = bucket["remaining_fraction"]
        if bucket["disabled"]:
            return "不可用", None
        if fraction is not None:
            return f"{fraction * 100:.2f}".rstrip("0").rstrip(".") + "%", fraction
        amount = bucket["remaining_amount"]
        return (f"{amount:g}" if amount is not None else "未知"), None

    def quota_row(self, meter, row, key, bucket):
        amount, fraction = self.bucket_amount(bucket)
        self.tag(meter, BUCKETS.get(key, key), size=9, wrap=218).grid(row=row, column=0, sticky="w", pady=2)
        amt_fg = "#c53030" if fraction is not None and fraction <= 0.10 else "#b45309" if fraction is not None and fraction <= 0.30 else INK
        self.tag(meter, amount, fg=amt_fg, bold=True, size=9).grid(row=row, column=1, sticky="e", padx=9)
        if fraction is not None:
            bar_style = ("QuotaLow.Horizontal.TProgressbar" if fraction <= 0.10 else
                         "QuotaWarn.Horizontal.TProgressbar" if fraction <= 0.30 else
                         "QuotaHigh.Horizontal.TProgressbar")
            ttk.Progressbar(meter, style=bar_style, maximum=1, value=fraction,
                            length=90).grid(row=row, column=2, sticky="ew", padx=(0, 12))
        reset_lbl = self.tag(meter, relative_time(bucket["reset_time"], reset=True), fg=MUTED, size=9)
        reset_lbl.grid(row=row, column=3, sticky="e")
        self.card_reset_labels.append((reset_lbl, bucket["reset_time"]))
        return amount

    def update_relative_times_inplace(self):
        for lbl, snapshot in self.card_time_labels:
            if lbl.winfo_exists():
                lbl.configure(text=(snapshot["plan_tier"] + " · " if snapshot.get("plan_tier") else "")
                              + relative_time(snapshot["captured_at"]))
        for lbl, reset_iso in self.card_reset_labels:
            if lbl.winfo_exists():
                lbl.configure(text=relative_time(reset_iso, reset=True))

    def open_details(self, entry):
        detail = tk.Toplevel(self.root)
        detail.title("AGY 额度详情")
        detail.configure(bg=WHITE)
        detail.transient(self.root)
        snap = entry["snapshot"]
        self.tag(detail, entry["email"], bold=True, wrap=420).pack(anchor="w", padx=16, pady=(14, 4))
        self.tag(detail, f"{snap.get('plan_tier') or '套餐未知'} · {local_time(snap['captured_at'])} 采集",
                 fg=MUTED, size=9).pack(anchor="w", padx=16, pady=(0, 8))
        table_area = tk.Frame(detail, bg=WHITE)
        table_area.pack(fill="both", expand=True, padx=16)
        table = ttk.Treeview(table_area, columns=("group", "amount", "reset"), show="headings",
                             height=min(10, len(snap["quota"])))
        scroll = ttk.Scrollbar(table_area, orient="vertical", command=table.yview)
        table.configure(yscrollcommand=scroll.set)
        scroll.pack(side="right", fill="y")
        table.pack(side="left", fill="both", expand=True)
        for key, caption, width in (("group", "额度组", 210), ("amount", "剩余", 82), ("reset", "重置时间", 127)):
            table.heading(key, text=caption, anchor="w")
            table.column(key, width=width, anchor="w")
        for key, bucket in snap["quota"].items():
            table.insert("", "end", values=(BUCKETS.get(key, key), self.bucket_amount(bucket)[0],
                                            local_time(bucket["reset_time"])))
        self.button(detail, "关闭", detail.destroy).pack(anchor="e", padx=16, pady=12)
        detail.bind("<Escape>", lambda _: detail.destroy())

    def prepare_login(self, kind, target=None):
        if self.pending_account or self.login_dialog or getattr(self, "archive_busy", False):
            return False
        self.profile_cancel.set()
        self.default_cancel.set()
        self.epoch += 1  # Any outstanding read may finish, but can no longer change this page or the catalog.
        self.refresh_pending = False
        self.verify_goal = None
        self.login_source = (self.default_observation or {}).get("email")
        self.login_known = {a["email"] for a in self.state.catalog()}
        self.preparing = True
        self.pending_account = AccountAction(None, kind, target, monotonic() + 300)
        self.account_note = "打开官方终端后，在 Google 页面选择账号。不会自动退出当前登录。"
        self.refresh_accounts()
        return True

    def login_new(self, *, expected_email=None):
        if self.login_dialog:
            self.login_dialog.window.lift()
            self.login_dialog.window.focus_set()
            return
        if self.pending_account or getattr(self, "archive_busy", False):
            return
        from login_window import LoginDialog
        self.profile_cancel.set()
        self.default_cancel.set()
        self.epoch += 1
        self.refresh_pending = False
        self.verify_goal = None
        retry = []
        def saved(observation):
            email = observation["email"]
            if observation["quota_ready"]:
                self.profile_refreshed.add(email)
                self.profile_errors.pop(email, None)
                self.profile_verification.pop(email, None)
            else:
                self.profile_refreshed.discard(email)
                self.profile_errors[email] = observation.get("quota_error", "usage_failed")
                self.profile_verification[email] = observation.get("verification_url")
                if self.profile_errors[email] not in {"usage_verification_required", "usage_ineligible"}:
                    retry.append(email)
            self.logger.info(f"isolated login saved for {email}; quota_ready={observation['quota_ready']}")
            self.foot.set((f"已更新 {email} 登录档案，" if expected_email else f"已添加 {email}，") + "当前默认账号未改变。" +
                          ("" if observation["quota_ready"] else ERRORS.get(self.profile_errors[email], "首次额度未获取，完成后自动重试。")))
            self.refresh_accounts()
            self.warn_account_eligibility(email, observation.get("quota_error"),
                                          self.login_dialog.window if self.login_dialog else None)
        def closed(success):
            self.login_dialog = None
            self.last_check = monotonic()
            self.next_check = self.last_check + 300
            if not success:
                self.foot.set("已关闭登录任务，未添加账号，当前默认登录未改变。")
            self.refresh_accounts()
            if success and retry:
                self.refresh_profiles(retry, automatic=True)
        self.login_dialog = LoginDialog(
            self.root, self.library, selected_cli(self.state.path.parent), self.query_interval,
            lambda: not self.profile_pending and self.default_finished.is_set(), saved, closed,
            expected_email=expected_email,
        )
        self.refresh_accounts()

    def login_reauth(self, email):
        self.login_new(expected_email=email)

    def copy_email(self, email):
        try:
            self.root.clipboard_clear()
            self.root.clipboard_append(email)
            self.foot.set(f"已复制邮箱：{email}")
        except tk.TclError:
            self.foot.set("剪贴板暂不可用。")

    def login_selected(self, target):
        if not self.default_observation or target != self.default_observation["email"]:
            self.prepare_login("switch", target)

    def copy_logout(self):
        self.root.clipboard_clear()
        self.root.clipboard_append("/logout")
        self.foot.set("已复制 /logout。请在准备好退出时自行执行。")

    PATH_ERRORS = {"agy_not_found", "invalid_cli_path", "version_probe_failed", "version_unrecognized"}

    def recover(self):
        if self.background_error in self.PATH_ERRORS:
            self.choose_cli()
        elif self.background_error == "agy_sign_in_required":
            self.login_new()
        elif self.background_error == "usage_unverified_version":
            self.verify_cli_compat()
        else:
            self.refresh_default()

    def verify_cli_compat(self):
        if self.verify_compat_pending:
            return
        self.verify_compat_pending = True
        self.foot.set("正在空目录中做只读兼容性自检，不访问系统登录…")
        if self.page == 0:
            self.refresh_accounts()
        elif self.page == 1:
            self.show(1)
        response = queue.SimpleQueue()
        directory = self.state.path.parent
        cli = selected_cli(directory)
        cancel = self.closed
        def worker():
            try:
                res = verify_version_compatibility(cli, state_dir=directory, cancel=cancel)
                response.put(("ok", res))
            except DomainError as exc:
                self.logger.warn(f"verify_version_compatibility failed: {exc.code}: {exc}")
                response.put(("err", exc.code))
            except OSError as exc:
                self.logger.error("verify_version_compatibility io", exc)
                response.put(("err", "version_probe_failed"))
        def collect():
            if self.closed.is_set() or not self.root.winfo_exists():
                self.verify_compat_pending = False
                return
            try:
                kind, value = response.get_nowait()
            except queue.Empty:
                self.root.after(80, collect)
                return
            self.verify_compat_pending = False
            if kind == "ok":
                self.logger.info(f"verified cli version {value['version']}")
                self.background_error = None
                self.foot.set(f"AGY {value['version']} 已通过隔离兼容性自检，可正常后台刷新与独立登录。")
                if self.page == 0:
                    self.refresh_default(follow_profiles=True)
                elif self.page == 1:
                    self.show(1)
            else:
                messagebox.showwarning(
                    "兼容性自检未通过",
                    f"此 AGY 版本未通过只读文件后端自检（{value}）。\n\n"
                    "工具箱不会对其启用后台独立刷新；仍可使用「官方额度面板…」查看额度。",
                    parent=self.root,
                )
                if self.page == 0:
                    self.refresh_accounts()
                elif self.page == 1:
                    self.show(1)
        threading.Thread(target=worker, daemon=True).start()
        self.root.after(80, collect)

    def open_logs_dir(self):
        self.logger.directory.mkdir(parents=True, exist_ok=True)
        try:
            os.startfile(str(self.logger.directory))
        except OSError:
            messagebox.showinfo("日志目录", str(self.logger.directory), parent=self.root)

    def choose_cli(self):
        path = filedialog.askopenfilename(title="选择本机已安装的 agy.exe", filetypes=[("Agy CLI", "agy.exe")],
                                          parent=self.root)
        if path:
            self.use_cli(path)

    def use_cli(self, path):
        if self.profile_pending:
            return
        def applied(_):
            self.epoch += 1
            self.refresh_pending = False
            self.last_check = None
            self.default_observation = None
            self.background_error = None
            self.version_data = None
            if self.page == 1:
                self.read_version()
            if not self.pending_account and not self.verify_goal:
                self.refresh_default()
        self.action(lambda: save_cli(self.state.path.parent, path), applied)

    def diagnostics(self):
        code = self.background_error or "ok"
        if messagebox.askyesno(
            "后台查询诊断",
            f"状态：{ERRORS.get(code, '查询暂不可用')}\n"
            f"诊断码：{code}\nCLI 版本：{self.cli_version or '本次未取得'}\n"
            f"日志文件：{self.logger.log_path}\n\n是否打开脱敏日志目录？",
            parent=self.root,
        ):
            self.open_logs_dir()

    def rename(self, key):
        old = next((a["alias"] for a in self.status["accounts"] if a["email"] == key), None)
        if old is None:
            return
        new = simpledialog.askstring("修改别名", "在列表中显示的别名：", initialvalue=old, parent=self.root)
        if new is not None:
            self.action(lambda: self.state.rename_account(key, new), self.account_changed)

    def remove(self, key):
        if messagebox.askyesno("移除本地记录", "移除该账号卡片及额度快照？登录档案单独保留，不会退出 AGY。",
                               parent=self.root):
            def removed(entry):
                self.undo_record = entry
                self.refresh_accounts()
                self.show_undo()
                self.foot.set(f"已移除 {key} 的本地记录。")
            self.action(lambda: self.state.remove_account(key, for_undo=True), removed)

    def show_undo(self):
        if self.page == 0 and self.undo_record:
            self.undo_button.pack(side="right", padx=6)
        else:
            self.undo_button.pack_forget()

    def undo_remove(self):
        if self.undo_record:
            def restored(_):
                self.undo_record = None
                self.show_undo()
                self.refresh_accounts()
                self.foot.set("已恢复账号、别名和本地快照，登录未改变。")
            self.action(lambda: self.state.restore_removed(self.undo_record), restored)

    def account_changed(self, _):
        self.refresh_accounts()
        self.foot.set("本地账号清单已更新，Agy 登录未改变。")

    def import_accounts(self):
        path = filedialog.askopenfilename(title="导入邮箱和别名", filetypes=[("账号清单 JSON", "*.json")], parent=self.root)
        if path:
            def done(result):
                self.refresh_accounts()
                self.foot.set(f"新增 {result['added']} 个账号，保留 {result['skipped_existing']} 条已有记录；登录未改变。")
            def preview(entries):
                known = {row["email"] for row in self.state.catalog()}
                new = sum(email not in known for email, _ in entries)
                if messagebox.askokcancel("导入账号清单", f"将新增 {new} 个账号，保留 {len(entries)-new} 个已有账号。"
                                          "\n只合并邮箱和别名，不恢复登录。", parent=self.root):
                    self.action(lambda: self.state.merge_catalog(entries), done)
            self.action(lambda: read_catalog(path), preview)

    def export_accounts(self):
        path = filedialog.asksaveasfilename(title="导出邮箱和别名（不含登录凭据）", defaultextension=".json",
                                            initialfile="agy-accounts.json", confirmoverwrite=False,
                                            filetypes=[("账号清单 JSON", "*.json")], parent=self.root)
        if path:
            replace = Path(path).exists()
            if replace and not messagebox.askyesno("替换已有清单？", f"替换 {Path(path).name}？取消将保留原文件。",
                                                   parent=self.root):
                return
            self.action(lambda: export_catalog(self.state, path, replace=replace),
                        lambda result: self.foot.set(f"已导出 {result['exported']} 个账号，仅含邮箱和别名。"))

    def refresh_default(self, expected=None, login_kind=None, *, follow_profiles=False):
        if self.refresh_pending or self.profile_pending or self.pending_account or self.login_dialog or getattr(self, "archive_busy", False):
            return
        if expected or login_kind:
            self.verify_goal = (expected, login_kind)
        if self.verify_goal:
            expected, login_kind = self.verify_goal
        self.epoch += 1
        epoch = self.epoch
        self.refresh_pending = True
        cancel, finished = threading.Event(), threading.Event()
        self.default_cancel, self.default_finished = cancel, finished
        self.account_note = ""
        self.refresh_accounts()
        response = queue.SimpleQueue()
        autosave = self.library.options()[0]
        previous_failures = self.failures
        interval, directory = self.query_interval, self.state.path.parent

        def worker():
            try:
                before = None
                if autosave:
                    try:
                        before = AgySlot().get()
                    except (DomainError, OSError):
                        pass
                with interval.slot(cancel):
                    with query_context(cancel=cancel, state_dir=directory):
                        observation = query_default(selected_cli(directory))
                response.put((observation, None, None, before))
            except DomainError as exc:
                self.logger.warn(f"refresh_default error: {exc.code}")
                response.put((None, exc.code, getattr(exc, "version", None), None))
            except OSError as exc:
                self.logger.error("refresh_default os", exc)
                response.put((None, "usage_unavailable", None, None))
            finally:
                finished.set()

        def collect():
            if self.closed.is_set() or not self.root.winfo_exists():
                self.refresh_pending = False
                return
            try:
                if epoch != self.epoch:
                    return
                observation, error, version, before = response.get_nowait()
            except queue.Empty:
                self.root.after(70, collect)
                return
            self.refresh_pending = False
            self.background_error = error or (observation or {}).get("quota_error")
            self.cli_version = version or (observation or {}).get("cli_version")
            self.last_check = monotonic()
            self.failures = self.failures + 1 if self.background_error else 0
            self.next_check = self.last_check + ((60, 300, 900)[min(self.failures-1, 2)] if self.failures else self.auto_refresh_minutes * 60)
            previous = (self.default_observation or self.state.accounts().get("last_default_observation") or {}).get("email")
            self.default_observation = observation
            if observation:
                email = observation["email"]
                if observation["quota_ready"]:
                    self.profile_errors.pop(email, None)
                    self.profile_verification.pop(email, None)
                elif observation.get("quota_error"):
                    self.profile_errors[email] = observation["quota_error"]
                    self.profile_verification[email] = observation.get("verification_url")
                if previous and email != previous and not login_kind:
                    self.account_note = (f"默认账号已从 {previous} 变为 {email}。"
                                         "旧会话刷新或外部换号都可能导致变化。")
                known_new = login_kind == "new" and not expected and email in self.login_known
                if not known_new and (not expected or email == expected):
                    self.verify_goal = None
                    try:
                        self.state.record_default(observation)
                    except (OSError, sqlite3.Error):
                        self.account_note = "已核对当前账号，但本机记录暂不可写。"
                    else:
                        if login_kind in {"switch", "new"}:
                            self.library.setting("intended", email)
                        if login_kind == "switch":
                            self.account_note = "已切换：新启动的 Agy 确认了目标账号。"
                        elif login_kind == "new":
                            self.account_note = "已添加账号，并确认新的 Agy 默认登录。"
                        if autosave:
                            try:
                                if before is not None and AgySlot().get() == before:
                                    self.library.save({"format": LOGIN_FORMAT, "email": email,
                                                       "windows": before}, auto=True, source_slot=AgySlot())
                                else:
                                    self.foot.set("身份已核对；凭据暂不可用或已变化，本次未更新登录档案。")
                            except (OSError, DomainError, sqlite3.Error):
                                self.foot.set("身份已核对，但本次未能保存登录档案。")
                else:
                    self.account_note = f"新终端仍返回 {email}。请完成目标账号的登录，再重新核对。"
            self.refresh_accounts()
            if observation:
                if observation["quota_ready"]:
                    self.notify_quota_transitions(observation["email"], observation.get("snapshot"))
                self.warn_account_eligibility(observation["email"], observation.get("quota_error"))
            if follow_profiles and self.auto_visible() and not self.verify_goal:
                # Skip the default account already checked in this round (whether quota succeeded
                # or hit eligibility/verification block) so we never query the same account twice.
                skip_default = (observation["email"] if observation and (
                    observation["quota_ready"] or observation.get("quota_error") in {"usage_verification_required", "usage_ineligible"}
                ) else None)
                self.refresh_profiles([r["email"] for r in self.state.catalog() if r["email"] != skip_default],
                                      automatic=True, prior_failures=previous_failures,
                                      default_failed=bool(self.background_error))

        # Daemon thread ensures closing the window never leaves a headless Python process behind.
        threading.Thread(target=worker, daemon=True).start()
        self.root.after(70, collect)

    def refresh_card(self, email):
        if email in self.library.options()[2]:
            self.refresh_profiles([email])
        elif (self.default_observation or {}).get("email") == email:
            self.refresh_default()

    def open_verification(self, email):
        url = self.profile_verification.get(email)
        if url and verification_url(url):
            try:
                if webbrowser.open(url):
                    self.foot.set(f"请在 Google 页面确认 {email} 并完成验证，然后点「验证后重试」。")
                else:
                    self.foot.set("未能打开浏览器。请在官方 AGY 中查询 /usage，按其验证提示继续。")
            except (OSError, webbrowser.Error):
                self.foot.set("未能打开浏览器。请在官方 AGY 中查询 /usage，按其验证提示继续。")

    def warn_account_eligibility(self, email, code, parent=None):
        if code is None:
            self.eligibility_notices = {item for item in self.eligibility_notices if item[0] != email}
            return
        if code not in {"usage_verification_required", "usage_ineligible"}:
            return
        key = (email, code)
        if key in self.eligibility_notices:
            return
        self.eligibility_notices.add(key)
        reason = ("AGY 官方要求验证此账号，暂时无法查询额度。" if code == "usage_verification_required" else
                  "AGY 官方的账号使用资格检查未通过，暂时无法查询额度。")
        messagebox.showwarning("账号需要在 AGY 中处理", f"账号：{email}\n\n原因：{reason}\n\n"
                               "请先通过 AGY 正常登录一次这个账号，完成官方提示的验证或其他处理。\n"
                               "完成后回到工具箱，点击该账号的「刷新额度／验证后重试」。\n\n"
                               "已有登录档案会保留，不需要重新添加账号。", parent=parent or self.root)

    def stop_profile_refresh(self):
        self.profile_cancel.set()
        self.foot.set("当前查询结束后停止，不再开始后续账号。")
        self.refresh_accounts()

    def refresh_profiles(self, emails=None, *, automatic=False, prior_failures=None, default_failed=False):
        if self.profile_pending or self.refresh_pending or self.pending_account or self.verify_goal or self.login_dialog or getattr(self, "archive_busy", False):
            return
        emails = list(emails if emails is not None else [r["email"] for r in self.state.catalog()])
        if automatic:
            emails = [email for email in emails if self.profile_errors.get(email) not in
                      {"usage_verification_required", "usage_ineligible"}]
        if not emails:
            return
        self.profile_targets, self.profile_done = emails, 0
        for email in emails:
            self.profile_errors.pop(email, None)
        self.profile_pending = True
        self.profile_automatic = automatic
        self.profile_waiting = False
        self.profile_cancel = threading.Event()
        self.foot.set(f"正在独立刷新 {emails[0]}，不改变默认登录。")
        self.refresh_accounts()
        response = queue.SimpleQueue()
        cli = selected_cli(self.state.path.parent)
        library, interval, cancel = self.library, self.query_interval, self.profile_cancel
        def worker():
            try:
                report = refresh_many(library, emails, cli, cancel=cancel,
                                      interval=interval,
                                      on_result=lambda item: response.put(("result", item)),
                                      on_wait=lambda email, seconds: response.put(("waiting", (email, seconds))),
                                      on_start=lambda email: response.put(("started", email)))
                response.put(("done", report))
            except Exception:
                response.put(("failed", None))
        def collect():
            if self.closed.is_set() or not self.root.winfo_exists():
                self.profile_pending = False
                return
            while True:
                try:
                    kind, item = response.get_nowait()
                except queue.Empty:
                    self.root.after(70, collect)
                    return
                if kind == "started":
                    self.profile_waiting = False
                    self.foot.set(f"正在独立刷新 {item}（{self.profile_done}/{len(emails)}）。")
                    self.refresh_accounts()
                elif kind == "waiting":
                    self.profile_waiting = True
                    self.foot.set(f"间隔等待约 {math.ceil(item[1])} 秒后查询 {item[0]}；可停止后续。")
                    self.refresh_accounts()
                elif kind == "result":
                    self.profile_waiting = False
                    self.profile_done += 1
                    if item.get("error"):
                        self.logger.warn(f"profile refresh error for {item['email']}: {item['error']}")
                        self.profile_errors[item["email"]] = item["error"]
                        self.profile_verification[item["email"]] = item.get("verification_url")
                        self.profile_refreshed.discard(item["email"])
                    else:
                        self.profile_verification.pop(item["email"], None)
                        self.profile_refreshed.add(item["email"])
                        row = next((r for r in self.state.accounts()["accounts"] if r["email"] == item["email"]), None)
                        if row and row.get("snapshot"):
                            self.notify_quota_transitions(item["email"], row["snapshot"])
                    if self.profile_done < len(emails) and not self.profile_cancel.is_set():
                        self.foot.set(f"等待间隔后独立刷新 {emails[self.profile_done]}（{self.profile_done}/{len(emails)}）。")
                    self.refresh_accounts()
                    self.warn_account_eligibility(item["email"], item.get("error"))
                else:
                    self.profile_pending = False
                    self.profile_automatic = False
                    self.profile_waiting = False
                    self.last_check = monotonic()
                    failed = kind == "failed" or item["failed"] or default_failed
                    self.failures = ((self.failures if prior_failures is None else prior_failures) + 1) if failed else 0
                    self.next_check = self.last_check + ((60, 300, 900)[min(self.failures-1, 2)] if self.failures else self.auto_refresh_minutes * 60)
                    if kind == "done":
                        prefix = "已停止后续查询" if item["cancelled"] else "刷新完成"
                        self.foot.set(f"{prefix}：{item['updated']} 个成功，{item['failed']} 个失败，"
                                      f"{item['skipped']} 个未存登录已跳过。")
                    else:
                        self.foot.set("独立刷新未能完成，已保存的成功结果保留；请重试。")
                    self.refresh_accounts()
                    return
        threading.Thread(target=worker, daemon=True).start()
        self.root.after(70, collect)

    def remember_observer(self, observer, process):
        self.observer_process = observer, process

    def start_account(self, kind, target=None):
        if self.pending_account or self.refresh_pending:
            return
        if kind == "connect":
            data = self.state.accounts()
            if self.fresh_email(data):
                def saved(result):
                    self.account_note = ("已加入清单。" if result["status"] == "confirmed" else
                                         "会话状态已变化，请重新连接 Agy。")
                    self.refresh_accounts()
                self.action(lambda: self.state.complete_account_action(data["observer_id"], "connect"), saved)
                return
        self.launch_account(kind, target, monotonic() + 300)

    def launch_account(self, kind, target, deadline):
        def started(result):
            self.preparing = False
            if kind != "connect":
                self.default_observation = None
                self.background_error = None
            if result["capture"]:
                observer, _ = self.observer_process
                self.pending_account = AccountAction(observer, kind, target, deadline)
                self.account_note = (f"等待 Google 登录：{target}" if target else
                                     "等待 Google 登录新账号。" if kind == "new" else "正在核对 Agy 会话。")
                if kind == "new":
                    self.account_note = "已打开官方终端；若仍是原账号，请先保存工作，再执行 /logout 并选择 Google 登录。"
                    self.foot.set("登录终端已打开，请在终端和 Google 页面继续；不会自动退出原账号。")
            else:
                self.pending_account = None
                self.verify_goal = (target, kind) if kind != "connect" else None
                self.account_note = "已保留自定义状态栏。完成官方登录后，请重新核对。"
            self.refresh_accounts()
        self.action(lambda: observer_launch(self.state, track=self.remember_observer), started)

    def continue_login(self):
        if self.login_starting or self.profile_pending or not self.default_finished.is_set() or getattr(self, "archive_busy", False):
            return
        request = self.pending_account
        if request and request.observer is None and monotonic() < request.deadline:
            def launch():
                if self.pending_account == request and monotonic() < request.deadline:
                    self.launch_account(request.kind, request.target, request.deadline)
            if request.kind == "new" and self.preparing and self.auto_profile.get():
                source = self.login_source
                def protect(observe):
                    slot = AgySlot()
                    if source or slot.get() is not None:
                        _, payload = capture(slot, observe, source)
                        self.library.save(payload, source_slot=slot)
                    return ""
                self.archive_task("正在保全原账号登录…", protect, launch)
            else:
                launch()

    def end_account_wait(self, note):
        before_launch = self.preparing
        self.preparing = False
        self.login_starting = False
        if self.pending_account and self.pending_account.observer:
            self.state.finish_observer(self.pending_account.observer)
        self.pending_account = None
        if not before_launch:
            self.observer_process = None
        self.account_note = note

    def cancel_account(self):
        if self.verify_goal:
            self.epoch += 1
            self.refresh_pending = False
            self.verify_goal = None
            self.default_observation = None
            self.account_note = "已取消核对，未确认切换。"
            self.refresh_accounts()
        elif self.pending_account:
            self.action(lambda: self.end_account_wait("已取消等待；不会关闭 Agy。清单和历史额度仍保留。"),
                        lambda _: self.refresh_accounts())
        if self.last_check is None and not self.refresh_pending and not self.pending_account:
            self.root.after_idle(self.refresh_default)

    def collect_account(self, data):
        request = self.pending_account
        if not request:
            return
        if monotonic() >= request.deadline:
            preparing = self.preparing
            self.end_account_wait("等待超时，已保留清单。已在官方页面完成登录的，可直接重新核对。")
            if request.kind != "connect" and not preparing:
                self.verify_goal = (request.target, request.kind)
            return
        if request.observer is None:
            return
        if data.get("observer_id") != request.observer:
            self.end_account_wait("本次等待已结束；未采用其他终端的账号。")
            return
        if "last_live_observation" not in data:
            if data.get("observer_status") == "sign_in":
                self.account_note = "等待官方登录。请在 Google 官方页面选择账号。"
            return
        result = self.state.complete_account_action(request.observer, request.kind, request.target)
        status = result["status"]
        if status == "confirmed":
            self.pending_account = None
            if request.kind == "connect":
                self.account_note = "已连接此会话；可使用官方额度面板查询。"
            else:
                self.refresh_default(result["email"], request.kind)
        elif status in {"wrong_account", "known_account"}:
            self.account_note = ("Agy 仍在使用其他账号。保存工作并确认能重新登录后，在官方终端执行 /logout，然后选择 Google 登录；若终端已关闭，点「继续登录」。"
                                 if status == "wrong_account" else
                                 "Agy 仍在使用已保存的账号。保存工作并确认能重新登录后，在官方终端执行 /logout，然后选择 Google 登录；若终端已关闭，点「继续登录」。")
        elif status in {"stale", "account_removed"}:
            self.end_account_wait("本次核对已结束；目标记录未被更改。")

    def auto_due(self, now, visible, focused):
        return (getattr(self, "auto_refresh_enabled", True) and visible and self.last_check is not None
                and not self.pending_account and not self.verify_goal
                and not self.refresh_pending and not getattr(self, "archive_busy", False)
                and not getattr(self, "update_pending", False)
                and not getattr(self, "login_dialog", None)
                and not getattr(self, "profile_pending", False) and (now >= self.next_check or
                (focused and not self.was_active and not self.failures and now-self.last_check >= 60)))

    def auto_visible(self):
        return (self.page == 0 and self.root.winfo_viewable()
                and self.root.state() not in {"iconic", "withdrawn"})

    def poll_live(self):
        try:
            if self.profile_pending and self.profile_automatic and not self.auto_visible():
                self.profile_cancel.set()
            old_note, old_request = self.account_note, self.pending_account
            if self.observer_process:
                observer, proc = self.observer_process
                if proc.poll() is not None:
                    self.state.finish_observer(observer)
                    self.observer_process = None
                    if old_request and old_request.kind != "connect":
                        self.pending_account = AccountAction(None, old_request.kind, old_request.target, old_request.deadline)
                        self.account_note = "Agy 已关闭。如果已退出旧账号，点「继续登录」打开官方登录。"
                    elif old_request:
                        self.end_account_wait("连接未完成；Agy 终端已经关闭。")
                    elif not self.default_observation and not self.verify_goal:
                        self.account_note = "Agy 会话已结束，清单和历史额度仍保留。"
            if self.page == 0 or self.pending_account:
                data = self.state.accounts()
                self.collect_account(data)
                if old_request != self.pending_account:
                    data = self.state.accounts()
                event = data.get("last_live_observation")
                if (self.page == 0 and self.account_note == QUOTA_HINT and self.fresh_email(data)
                        and event["quota_ready"] and event != self.status.get("last_live_observation")):
                    self.account_note = "已收到官方额度。"
                if self.page == 0 and (data != self.status or old_note != self.account_note
                                       or old_request != self.pending_account):
                    self.refresh_accounts(data)
            if self.page == 0:
                now = monotonic()
                visible = self.root.winfo_viewable() and self.root.state() not in {"iconic", "withdrawn"}
                focused = visible and self.root.focus_displayof() is not None
                if self.auto_due(now, visible, focused):
                    self.refresh_default(follow_profiles=True)
                self.was_active = focused
                minute = int(now // 60)
                if visible and minute != self.display_minute:
                    self.display_minute = minute
                    self.update_relative_times_inplace()
            else:
                self.was_active = False
        except (OSError, sqlite3.Error):
            self.foot.set("暂时无法刷新账号数据。")
        if not self.closed.is_set() and self.root.winfo_exists():
            self.root.after(450, self.poll_live)

    def open_usage(self):
        if self.pending_account or self.refresh_pending:
            return

        def show(result):
            self.account_note = (QUOTA_HINT if result["capture"] else
                "已保留自定义状态栏。可在官方终端输入 /usage 查看，本页不自动采集。")
            self.refresh_accounts()

        data = self.state.accounts()
        if (self.observer_process and self.observer_process[1].poll() is None
                and data.get("observer_id") == self.observer_process[0]):
            show({"capture": data.get("observer_status") != "manual"})
            return
        self.action(lambda: observer_launch(self.state, track=self.remember_observer), show)

    def update_page(self):
        render_update_page(self)

    def settings_page(self):
        render_settings_page(self)

    def start_official_update(self):
        if self.update_pending or self.pending_account or self.profile_pending or self.refresh_pending or getattr(self, "archive_busy", False):
            return
        cli = selected_cli(self.state.path.parent)
        try:
            info = probe(cli)
        except DomainError as exc:
            messagebox.showerror("无法更新", ERRORS.get(exc.code, str(exc)), parent=self.root)
            return
        running = list_running_agy_processes(info["path"])
        if running:
            pids = ", ".join(str(p["pid"]) for p in running)
            messagebox.showwarning(
                "检测到正在运行的 AGY 终端",
                f"发现 {len(running)} 个正在运行的 agy.exe 进程（PID: {pids}）。\n\n"
                "工具箱不会强行关闭你的 AGY 会话。请先保存工作并手动退出这些终端，再重新点击「执行官方更新…」。",
                parent=self.root,
            )
            return
        if not messagebox.askokcancel(
            "确认执行官方更新",
            f"将使用当前所选 CLI 执行官方 `agy update`：\n{info['path']}\n当前版本：{info['version']}\n\n"
            "完成后会自动回读同一路径的版本。确定继续吗？",
            parent=self.root,
        ):
            return
        self.update_pending = True
        self.update_cancel = threading.Event()
        self.foot.set("正在执行官方 `agy update`…")
        if self.page == 1:
            self.show(1)
        response = queue.SimpleQueue()
        state, logger, cancel = self.state, self.logger, self.update_cancel

        def worker():
            try:
                rec = run_official_update(info["path"], state, logger=logger, cancel=cancel)
                response.put(("ok", rec))
            except DomainError as exc:
                response.put(("err", exc.code))
            except OSError:
                response.put(("err", "update_failed"))

        def collect():
            if self.closed.is_set() or not self.root.winfo_exists():
                self.update_pending = False
                return
            try:
                kind, value = response.get_nowait()
            except queue.Empty:
                self.root.after(120, collect)
                return
            self.update_pending = False
            if kind == "ok":
                self.version_data = None
                st = value.get("status")
                if st == "updated":
                    self.foot.set(f"官方更新完成：{value.get('before')} → {value.get('after')}。")
                elif st == "unchanged":
                    self.foot.set(f"已是最新或版本未变（{value.get('after')}）。")
                else:
                    self.foot.set(f"更新结束（状态：{st}），详情见本页记录或日志。")
            else:
                messagebox.showerror("更新未完成", ERRORS.get(value, f"更新失败：{value}"), parent=self.root)
            if self.page == 1:
                self.show(1)

        threading.Thread(target=worker, daemon=True).start()
        self.root.after(120, collect)

    def read_version(self):
        self.version_pending = True
        self.show(1)
        response = queue.SimpleQueue()
        def worker():
            try:
                response.put(probe(selected_cli(self.state.path.parent)))
            except DomainError as exc:
                response.put({"error": exc.code})
        def collect():
            if self.closed.is_set() or not self.root.winfo_exists():
                self.version_pending = False
                return
            try:
                self.version_data = response.get_nowait()
            except queue.Empty:
                self.root.after(80, collect)
                return
            self.version_pending = False
            if self.page == 1:
                self.show(1)
        threading.Thread(target=worker, daemon=True).start()
        self.root.after(80, collect)

    def telegram_page(self):
        render_telegram_page(self)

    def bind(self):
        cid = simpledialog.askstring("添加绑定", "完整对话 UUID：", parent=self.root)
        if cid is None:
            return
        alias = simpledialog.askstring("添加绑定", "在通知中显示的本地别名：", parent=self.root)
        if alias is not None:
            self.action(lambda: self.state.bind(cid, alias), lambda _: self.show(2))

    def unbind(self):
        if self.binding_tree.selection():
            self.action(lambda: self.state.unbind(self.binding_tree.selection()[0]), lambda _: self.show(2))

    def preview(self):
        if self.binding_tree.selection():
            event = {"conversationId": self.binding_tree.selection()[0], "fullyIdle": True,
                     "terminationReason": "NO_TOOL_CALL"}
            self.action(lambda: self.state.preview_hook(event),
                        lambda result: self.preview_label.config(text=result.get("message", "未满足预览条件。")))

def run(state, *, start_hidden=False):
    state.ensure_mode("live")
    instance = SingleInstance(state.path.parent)
    if not instance.is_primary:
        instance.signal_existing()
        instance.close()
        return 0
    try:
        root = tk.Tk()
        if Window is _REAL_WINDOW:
            win = Window(root, state, enable_tray=True, restore_state=True)
            instance.start_listening(lambda: root.after(0, win.activate_from_external))
            if start_hidden and win.tray and win.tray.available:
                root.withdraw()
        else:
            # Preserves test patches like `patch("gui.Window", side_effect=build)` expecting 2 positional args.
            Window(root, state)
        root.mainloop()
        return 0
    finally:
        instance.close()


_REAL_WINDOW = Window
