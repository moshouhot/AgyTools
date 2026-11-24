"""A dedicated, cancellable login task, modelled on CodexTools' LoginWindow."""
import math
import queue
import sqlite3
import threading
import tkinter as tk
import webbrowser

from core import DomainError, email_key
from login_flow import authorization_url, authorize
from usage import query_context


class LoginDialog:
    def __init__(self, parent, library, agy, interval, ready, on_saved, on_closed, *, expected_email=None):
        self.library, self.agy, self.interval = library, agy, interval
        self.ready, self.on_saved, self.on_closed = ready, on_saved, on_closed
        self.expected_email = email_key(expected_email) if expected_email else None
        self.cancel = threading.Event()
        self.inputs, self.events = queue.SimpleQueue(), queue.SimpleQueue()
        self.started = self.saved = self.closed = False
        self.url = None
        with library.state.connect() as db:
            self.versions = dict(db.execute("SELECT email,active FROM login_profiles"))
        self.window = tk.Toplevel(parent)
        self.window.title("重新登录账号" if self.expected_email else "登录新账号")
        self.window.configure(bg="#f4f7fa")
        self.window.geometry("640x560")
        self.window.minsize(580, 520)
        self.window.transient(parent)
        self.window.grab_set()
        self.window.protocol("WM_DELETE_WINDOW", self.close)
        self.window.bind("<Escape>", lambda _: self.close())
        self.parent = parent
        self.parent_binding = parent.bind("<Destroy>", lambda event: self.cancel.set() if event.widget is parent else None, add="+")
        def destroyed(event):
            if event.widget is self.window:
                self.closed = True
                self.cancel.set()
        self.window.bind("<Destroy>", destroyed, add="+")
        self.window.columnconfigure(0, weight=1)
        def label(text, bold=False):
            item = tk.Label(self.window, text=text, bg="#f4f7fa", fg="#182c40", anchor="w", justify="left",
                            font=("Microsoft YaHei UI", 14 if bold else 10, "bold" if bold else "normal"), wraplength=580)
            item.pack(fill="x", padx=24, pady=(15 if bold else 8, 0))
            item.bind("<Configure>", lambda event: item.configure(wraplength=max(1, event.width)))
            return item
        label(f"重新登录：{self.expected_email}" if self.expected_email else "登录 Google 账号", True)
        label("在独立临时环境中完成授权并更新该账号档案，不退出或切换当前默认账号。"
              if self.expected_email else
              "在独立临时环境中登录。成功后保存到账号库，不退出或切换当前默认账号。")
        self.status = label("正在准备登录…", True)
        self.hint = label("正在停止后续额度刷新；当前查询结束后自动生成官方登录链接。")
        self.link = tk.StringVar()
        self.url_entry = tk.Entry(self.window, textvariable=self.link, state="readonly", font=("Microsoft YaHei UI", 9))
        self.url_entry.pack(fill="x", padx=24, pady=(12, 0))
        controls = tk.Frame(self.window, bg="#f4f7fa")
        controls.pack(fill="x", padx=24, pady=8)
        self.copy_button = tk.Button(controls, text="复制登录链接", command=self.copy_url, state="disabled")
        self.copy_button.pack(side="left")
        self.open_button = tk.Button(controls, text="打开登录页", command=self.open_url, state="disabled")
        self.open_button.pack(side="left", padx=8)
        code_head = tk.Frame(self.window, bg="#f4f7fa")
        code_head.pack(fill="x", padx=24, pady=(8, 0))
        tk.Label(code_head, text="授权码或授权完成后的完整地址", bg="#f4f7fa", fg="#182c40",
                 font=("Microsoft YaHei UI", 10)).pack(side="left")
        self.show_code = tk.BooleanVar(self.window, False)
        self.show_toggle = tk.Checkbutton(code_head, text="显示内容", variable=self.show_code,
                                          command=self.toggle_code_mask, bg="#f4f7fa", font=("Microsoft YaHei UI", 9))
        self.show_toggle.pack(side="right")
        self.code = tk.Entry(self.window, font=("Microsoft YaHei UI", 10), show="•", state="disabled")
        self.code.pack(fill="x", padx=24, pady=(5, 0))
        self.code.bind("<Return>", lambda _: self.submit())
        buttons = tk.Frame(self.window, bg="#f4f7fa")
        buttons.pack(fill="x", padx=24, pady=18)
        self.paste_button = tk.Button(buttons, text="粘贴并提交", command=self.paste_and_submit, state="disabled", padx=10)
        self.paste_button.pack(side="left")
        self.cancel_button = tk.Button(buttons, text="取消", command=self.close, padx=14)
        self.cancel_button.pack(side="right")
        self.submit_button = tk.Button(buttons, text="确认授权并更新" if self.expected_email else "确认授权并添加",
                                       command=self.submit, state="disabled", bg="#095c63", fg="white", padx=14)
        self.submit_button.pack(side="right", padx=8)
        self.window.after_idle(self.poll)

    def toggle_code_mask(self):
        if not self.closed and self.window.winfo_exists():
            self.code.configure(show="" if self.show_code.get() else "•")

    def paste_and_submit(self):
        if self.closed or self.submit_button.cget("state") == "disabled":
            return
        try:
            clip = self.window.clipboard_get().strip()
        except tk.TclError:
            self.hint.configure(text="剪贴板为空或暂不可用，请手动粘贴到输入框。")
            return
        if not clip:
            self.hint.configure(text="剪贴板内容为空，请先复制授权码或完整回调地址。")
            return
        self.code.delete(0, "end")
        self.code.insert(0, clip)
        self.submit()

    def poll(self):
        if self.closed or not self.window.winfo_exists():
            return
        if not self.started and self.ready():
            self.started = True
            self.hint.configure(text="正在准备官方 Google 登录链接。")
            agy, interval, cancel, inputs, events = self.agy, self.interval, self.cancel, self.inputs, self.events
            state_dir = self.library.state.path.parent
            def worker():
                try:
                    with query_context(cancel=cancel, state_dir=state_dir):
                        result = authorize(agy, interval, cancel, inputs, lambda kind, value: events.put((kind, value)))
                    events.put(("done", result))
                except DomainError as exc:
                    events.put(("error", exc.code))
                except (OSError, ValueError, sqlite3.Error):
                    events.put(("error", "login_failed"))
            threading.Thread(target=worker, daemon=True).start()
        while True:
            try:
                kind, value = self.events.get_nowait()
            except queue.Empty:
                break
            if kind == "url":
                self.url = value
                self.link.set(value)
                self.status.configure(text="请在浏览器中完成 Google 授权")
                self.hint.configure(
                    text=(f"点击「打开登录页」选择 {self.expected_email}；完成后粘贴授权码或完整地址。"
                          if self.expected_email else
                          "点击「打开登录页」选择账号；完成后将页面中的授权码或完整地址粘贴到下方。")
                )
                for button in (self.open_button, self.copy_button, self.submit_button, self.paste_button, self.code):
                    button.configure(state="normal")
            elif kind in {"verifying", "checking", "waiting"}:
                self.status.configure(text="正在核对并保存账号…")
                self.hint.configure(text=(f"查询间隔等待约 {math.ceil(value)} 秒，不改变默认登录。" if kind == "waiting" else
                                         "由官方 CLI 核对新登录的邮箱和额度，成功后自动保存。"))
            elif kind == "done":
                observation, payload = value
                try:
                    if self.cancel.is_set():
                        return
                    email = payload["email"]
                    if self.expected_email and email_key(email) != self.expected_email:
                        self.error(f"授权返回的账号是 {email}，与目标 {self.expected_email} 不一致，未覆盖档案。")
                        return
                    self.library.save(payload, expected=self.versions.get(email), expected_absent=email not in self.versions,
                                      observation=observation)
                except (DomainError, OSError, sqlite3.Error):
                    self.error("登录档案在登录期间发生变化或暂不可写，未覆盖原档案。请关闭后重试。")
                else:
                    self.saved = True
                    verification = observation.get("quota_error") in {"usage_verification_required", "usage_ineligible"}
                    self.status.configure(text="登录已保存，需在 AGY 中处理" if verification else
                                          ("重新登录成功，档案已更新。" if self.expected_email else "登录成功，账号已保存。"))
                    self.hint.configure(text=email + "\n当前默认账号没有改变。" +
                                        ("额度已更新。" if observation["quota_ready"] else
                                         "请先通过 AGY 正常登录一次这个账号，完成官方提示后回来刷新额度。" if verification else
                                         "首次额度未获取，点「完成」后自动按查询间隔重试。"))
                    self.cancel_button.configure(text="完成")
                    self.open_button.configure(state="disabled")
                    self.copy_button.configure(state="disabled")
                    self.paste_button.configure(state="disabled")
                    self.on_saved(observation)
                return
            elif kind == "error":
                messages = {"usage_unverified_version": "此 AGY 版本的独立登录尚未验证，请先在版本页或错误栏完成兼容性自检。",
                            "login_timeout": "登录已超时，请关闭此窗口后重新开始。",
                            "usage_not_isolated": "未确认独立文件存储，结果未入库。",
                            "login_wrong_account": "授权返回的账号与目标不一致，未覆盖档案。",
                            "profile_changed": "账号档案已变化，未覆盖原档案。"}
                self.error(messages.get(value, "登录或身份核对未完成。请关闭此窗口后重新开始；原默认账号不变。"))
                return
        self.window.after(70, self.poll)

    def error(self, message):
        self.status.configure(text="未能更新账号" if self.expected_email else "未能添加账号")
        self.hint.configure(text=message)
        self.submit_button.configure(state="disabled")
        self.paste_button.configure(state="disabled")
        self.open_button.configure(state="disabled")
        self.copy_button.configure(state="disabled")
        self.cancel_button.configure(text="关闭")

    def submit(self):
        if self.closed or self.submit_button.cget("state") == "disabled":
            return
        value = self.code.get().strip()
        if not value:
            self.hint.configure(text="请先粘贴授权码或授权完成后的完整地址。")
            self.code.focus_set()
            return
        self.inputs.put(value)
        self.code.delete(0, "end")
        self.code.configure(state="disabled")
        self.submit_button.configure(state="disabled")
        self.paste_button.configure(state="disabled")
        self.status.configure(text="正在验证授权…")

    def copy_url(self):
        if self.url and authorization_url(self.url):
            try:
                self.window.clipboard_clear()
                self.window.clipboard_append(self.url)
            except tk.TclError:
                self.hint.configure(text="剪贴板暂不可用，请选中上方地址复制。")

    def open_url(self):
        if self.url and authorization_url(self.url):
            try:
                if not webbrowser.open(self.url):
                    self.hint.configure(text="未能自动打开浏览器，请复制登录链接手动打开。")
            except (OSError, webbrowser.Error):
                self.hint.configure(text="未能自动打开浏览器，请复制登录链接手动打开。")

    def close(self):
        if self.closed:
            return
        self.closed = True
        self.cancel.set()
        self.code.configure(state="normal")
        self.code.delete(0, "end")
        self.window.destroy()
        self.parent.unbind("<Destroy>", self.parent_binding)
        self.on_closed(self.saved)
