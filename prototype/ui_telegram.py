"""Modular Telegram Notification UI page (aligned with CodexTools & Antigravity Stop Hooks)."""

import queue
import threading
import tkinter as tk
from tkinter import filedialog, messagebox, simpledialog, ttk

from core import DomainError
from notifications import (
    DeliveryError,
    NotificationService,
    TelegramCredentials,
    WorkspaceHookManager,
    discover_conversations,
)

BG = "#f4f7fa"
WHITE = "#ffffff"
INK = "#182c40"
MUTED = "#4a5d73"
ACCENT = "#095c63"
FONT = "Microsoft YaHei UI"


def render_telegram_page(win):
    svc = NotificationService(win.state)
    creds = TelegramCredentials(win.state.path.parent)
    configured = creds.is_configured()

    # Card 1: Master switch & DPAPI Credentials
    c1 = win.card()
    head1 = tk.Frame(c1, bg=WHITE)
    head1.pack(fill="x", padx=15, pady=(12, 6))
    win.tag(head1, "Telegram 完成提醒", bold=True).pack(side="left")
    badge_text = "已配置凭据（DPAPI）" if configured else "尚未配置 Bot 凭据"
    win.tag(head1, badge_text, bg="#e3f2f2" if configured else "#fff7e6",
            fg=ACCENT if configured else "#8a5a00", bold=True, size=9, px=8, py=3).pack(side="right")

    en_var = tk.BooleanVar(win.root, svc.enabled())
    def toggle_enabled():
        svc.set_enabled(en_var.get())
        win.foot.set("已启用 Telegram 推送开关（仅对已绑定对话生效）。" if en_var.get() else "已停用 Telegram 推送开关。")
    tk.Checkbutton(
        c1,
        text="启用 Telegram 推送（消息只含通用完成提示、本地别名与时间，不发送提示词、代码、邮箱或路径）",
        variable=en_var, command=toggle_enabled, bg=WHITE, fg=INK, font=(FONT, 9), anchor="w",
    ).pack(fill="x", padx=15, pady=(0, 8))

    cred_row = tk.Frame(c1, bg=WHITE)
    cred_row.pack(fill="x", padx=15, pady=(0, 12))
    win.button(cred_row, "配置 Bot 凭据…", lambda: _open_cred_dialog(win, creds), True).pack(side="left")
    test_btn = win.button(cred_row, "发送测试消息…", lambda: _send_test_message(win, svc))
    if not configured:
        test_btn.configure(state="disabled")
    test_btn.pack(side="left", padx=8)
    if configured:
        def clear_creds():
            if messagebox.askyesno("清除凭据", "清除本机保存的 Telegram Bot 凭据？", parent=win.root):
                creds.clear()
                win.foot.set("已清除 Telegram 凭据。")
                win.show(2)
        win.button(cred_row, "清除凭据", clear_creds).pack(side="left")

    # Card 2: Conversation Bindings (with recent conversation discovery!)
    c2 = win.card()
    top = tk.Frame(c2, bg=WHITE)
    top.pack(fill="x", padx=14, pady=10)
    win.tag(top, "已绑定的对话（精确 UUID 白名单）", bold=True).pack(side="left")
    win.button(top, "手动添加 UUID", win.bind).pack(side="right")
    win.button(top, "从最近对话绑定…", lambda: _bind_recent_dialog(win), True).pack(side="right", padx=6)

    win.binding_tree = ttk.Treeview(c2, columns=("alias", "id"), show="headings", height=3)
    for col, caption, width in (("alias", "通知别名", 140), ("id", "对话 UUID", 380)):
        win.binding_tree.heading(col, text=caption, anchor="w")
        win.binding_tree.column(col, width=width, minwidth=94, anchor="w")
    win.binding_tree.pack(fill="x", padx=14, pady=(0, 6))
    for b in win.state.bindings():
        win.binding_tree.insert("", "end", iid=b["conversation"], values=(b["alias"], b["conversation"]))
    if win.binding_tree.get_children():
        win.binding_tree.selection_set(win.binding_tree.get_children()[0])

    b_row = tk.Frame(c2, bg=WHITE)
    b_row.pack(fill="x", padx=14, pady=(0, 10))
    win.button(b_row, "移除绑定", win.unbind).pack(side="left")
    win.button(b_row, "预览消息", win.preview).pack(side="left", padx=8)
    win.preview_label = win.tag(b_row, "选择对话可预览推送内容。", fg=MUTED, size=9, wrap=440)
    win.preview_label.pack(side="left", padx=6)

    # Card 3: Workspace-Scoped Stop Hook Management
    c3 = win.card()
    win.tag(c3, "工作区 Stop Hook 接入（仅管理单工作区 .agents/hooks.json）", bold=True).pack(anchor="w", padx=15, pady=(12, 4))
    win.tag(
        c3,
        "不触碰与 IDE 共享的全局 Hook。写入前展示精确目标路径与差异，自动备份原文件并保留其他 Hook；随时可一键撤销。",
        fg=MUTED, size=9, wrap=640,
    ).pack(anchor="w", padx=15, pady=(0, 8))

    ws_var = tk.StringVar(win.root, win.state.get_setting("telegram_last_workspace", ""))
    ws_row = tk.Frame(c3, bg=WHITE)
    ws_row.pack(fill="x", padx=15, pady=(0, 8))
    ttk.Entry(ws_row, textvariable=ws_var, width=54).pack(side="left", fill="x", expand=True)
    def pick_ws():
        chosen = filedialog.askdirectory(parent=win.root, title="选择要接入 Stop Hook 的工作区目录")
        if chosen:
            ws_var.set(chosen)
            win.state.set_setting("telegram_last_workspace", chosen)
    win.button(ws_row, "选择工作区…", pick_ws).pack(side="left", padx=(8, 0))

    h_row = tk.Frame(c3, bg=WHITE)
    h_row.pack(fill="x", padx=15, pady=(0, 12))
    win.button(h_row, "预览 Hook 差异并安装…", lambda: _preview_and_install_hook(win, ws_var.get().strip()), True).pack(side="left")
    win.button(h_row, "撤销工作区 Hook", lambda: _uninstall_hook(win, ws_var.get().strip())).pack(side="left", padx=8)


def _open_cred_dialog(win, creds: TelegramCredentials):
    dlg = tk.Toplevel(win.root)
    dlg.title("配置 Telegram Bot 凭据")
    dlg.configure(bg=BG)
    dlg.geometry("480x260")
    dlg.transient(win.root)
    dlg.grab_set()
    win.tag(dlg, "凭据仅通过 Windows DPAPI 绑定当前用户加密保存。", bg=BG, fg=MUTED, size=9, wrap=430).pack(
        anchor="w", padx=20, pady=(14, 10)
    )
    win.tag(dlg, "Bot Token（来自 @BotFather）：", bg=BG, size=9).pack(anchor="w", padx=20)
    token_entry = tk.Entry(dlg, show="•", font=(FONT, 10))
    token_entry.pack(fill="x", padx=20, pady=(4, 10))
    win.tag(dlg, "Chat ID（数字或频道 ID）：", bg=BG, size=9).pack(anchor="w", padx=20)
    chat_entry = tk.Entry(dlg, font=(FONT, 10))
    chat_entry.pack(fill="x", padx=20, pady=(4, 14))
    try:
        old_tok, old_chat = creds.load_stored()
        if old_chat:
            chat_entry.insert(0, old_chat)
        if old_tok:
            token_entry.insert(0, old_tok)
    except DeliveryError:
        pass

    btns = tk.Frame(dlg, bg=BG)
    btns.pack(fill="x", padx=20)
    def save():
        try:
            creds.save(token_entry.get(), chat_entry.get())
        except DeliveryError as exc:
            messagebox.showerror("凭据无效", str(exc), parent=dlg)
            return
        dlg.destroy()
        win.foot.set("Telegram Bot 凭据已通过 DPAPI 加密保存。")
        win.show(2)
    win.button(btns, "取消", dlg.destroy).pack(side="right")
    win.button(btns, "加密保存", save, True).pack(side="right", padx=8)


def _send_test_message(win, svc: NotificationService):
    if not messagebox.askokcancel(
        "发送 Telegram 测试消息",
        "将向已配置的 Chat ID 发送一条不含敏感信息的测试提醒。\n确定现在发送吗？",
        parent=win.root,
    ):
        return
    win.foot.set("正在发送 Telegram 测试消息…")
    q = queue.SimpleQueue()
    def worker():
        try:
            res = svc.send_test(send=True)
            q.put(("ok", res))
        except DeliveryError as exc:
            q.put(("err", str(exc)))
    def collect():
        if win.closed.is_set() or not win.root.winfo_exists():
            return
        try:
            kind, val = q.get_nowait()
        except queue.Empty:
            win.root.after(80, collect)
            return
        if kind == "ok":
            win.foot.set(f"测试消息已送达（message_id={val['message_id']}）。")
            messagebox.showinfo("测试成功", f"Telegram 测试消息已送达。\nmessage_id: {val['message_id']}", parent=win.root)
        else:
            win.foot.set(f"测试消息未送达：{val}")
            messagebox.showerror("测试未送达", str(val), parent=win.root)
    threading.Thread(target=worker, daemon=True).start()
    win.root.after(80, collect)


def _bind_recent_dialog(win):
    recent = discover_conversations(limit=25)
    if not recent:
        messagebox.showinfo("未找到最近对话", "未在 ~/.gemini/antigravity-cli/brain 中找到对话记录；可使用「手动添加 UUID」。", parent=win.root)
        return
    dlg = tk.Toplevel(win.root)
    dlg.title("从最近对话绑定")
    dlg.configure(bg=BG)
    dlg.geometry("560x360")
    dlg.transient(win.root)
    dlg.grab_set()
    win.tag(dlg, "选择要接收完成提醒的 AGY 对话（仅读取目录 UUID 与修改时间）：", bg=BG, fg=MUTED, size=9).pack(
        anchor="w", padx=18, pady=(12, 6)
    )
    tree = ttk.Treeview(dlg, columns=("updated", "id"), show="headings", height=8)
    tree.heading("updated", text="最近活动", anchor="w")
    tree.column("updated", width=130, anchor="w")
    tree.heading("id", text="对话 UUID", anchor="w")
    tree.column("id", width=360, anchor="w")
    for item in recent:
        tree.insert("", "end", iid=item["conversation_id"],
                    values=(win.fmt_local_time(item["updated_at"]), item["conversation_id"]))
    tree.selection_set(recent[0]["conversation_id"])
    tree.pack(fill="both", expand=True, padx=18, pady=(0, 8))

    alias_row = tk.Frame(dlg, bg=BG)
    alias_row.pack(fill="x", padx=18, pady=(0, 12))
    win.tag(alias_row, "通知别名：", bg=BG, size=9).pack(side="left")
    alias_entry = tk.Entry(alias_row, font=(FONT, 10))
    alias_entry.insert(0, "主任务")
    alias_entry.pack(side="left", fill="x", expand=True, padx=8)
    def confirm():
        sel = tree.selection()
        if not sel:
            return
        cid = sel[0]
        alias = alias_entry.get().strip()
        try:
            win.state.bind(cid, alias)
        except DomainError as exc:
            messagebox.showerror("绑定失败", str(exc), parent=dlg)
            return
        dlg.destroy()
        win.foot.set(f"已绑定对话 {cid[:8]}… ({alias})。")
        win.show(2)
    win.button(alias_row, "绑定", confirm, True).pack(side="right")
    win.button(alias_row, "取消", dlg.destroy).pack(side="right", padx=6)


def _preview_and_install_hook(win, workspace: str):
    if not workspace:
        messagebox.showinfo("请选择工作区", "请先选择一个本地工作区目录。", parent=win.root)
        return
    try:
        plan = WorkspaceHookManager.plan_install(workspace, win.state.path.parent)
    except DomainError as exc:
        messagebox.showerror("无法生成 Hook 计划", str(exc), parent=win.root)
        return
    dlg = tk.Toplevel(win.root)
    dlg.title("预览工作区 Hook 变更")
    dlg.configure(bg=BG)
    dlg.geometry("680x440")
    dlg.transient(win.root)
    dlg.grab_set()
    win.tag(dlg, f"写入目标：{plan['target']}", bg=BG, bold=True, size=9, wrap=640).pack(anchor="w", padx=16, pady=(12, 4))
    win.tag(dlg, "保留其他已有 Hook；若原文件存在，写入前自动创建备份。", bg=BG, fg=MUTED, size=9).pack(anchor="w", padx=16, pady=(0, 6))
    box = tk.Text(dlg, bg=WHITE, fg=INK, font=("Consolas", 9), wrap="none")
    box.insert("1.0", plan["diff"])
    box.configure(state="disabled")
    box.pack(fill="both", expand=True, padx=16, pady=(0, 10))
    btns = tk.Frame(dlg, bg=BG)
    btns.pack(fill="x", padx=16, pady=(0, 12))
    def do_install():
        try:
            res = WorkspaceHookManager.apply_install(workspace, win.state.path.parent)
        except (DomainError, OSError) as exc:
            messagebox.showerror("安装失败", str(exc), parent=dlg)
            return
        dlg.destroy()
        win.state.set_setting("telegram_last_workspace", workspace)
        msg = f"已写入工作区 Hook：{res['target']}" + (f"\n原文件已备份至：{res['backup']}" if res.get("backup") else "")
        win.foot.set("工作区 Stop Hook 已安装。")
        messagebox.showinfo("Hook 已安装", msg, parent=win.root)
    win.button(btns, "取消", dlg.destroy).pack(side="right")
    win.button(btns, "确认写入 .agents/hooks.json", do_install, True).pack(side="right", padx=8)


def _uninstall_hook(win, workspace: str):
    if not workspace:
        messagebox.showinfo("请选择工作区", "请先选择一个本地工作区目录。", parent=win.root)
        return
    if not messagebox.askyesno("撤销工作区 Hook", f"仅移除 {workspace}\\.agents\\hooks.json 中的 agytools-telegram 条目？\n其他 Hook 将完整保留。", parent=win.root):
        return
    def done(res):
        if res.get("removed"):
            win.foot.set("已撤销工作区 Stop Hook，其他 Hook 保持不变。")
            messagebox.showinfo("已撤销", f"已从 {res['target']} 移除 agytools-telegram。", parent=win.root)
        else:
            messagebox.showinfo("无需撤销", "该工作区未安装 agytools-telegram Hook。", parent=win.root)
    win.action(lambda: WorkspaceHookManager.apply_uninstall(workspace), done)
