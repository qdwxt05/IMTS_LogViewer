"""Windows desktop UI for the read-only SSH/SFTP log downloader."""
from collections import deque
from dataclasses import replace
from datetime import datetime
from itertools import count
from pathlib import Path
from queue import Empty, Queue
import hashlib
import ipaddress
import os
import re
import socket
import sys
import threading
import time
import tkinter as tk
from tkinter import filedialog, messagebox, ttk

import paramiko

from downloader import Cancelled, Config, Progress, locked_local_directory, run_download, safe_component


TITLE = 'SSH 日志下载器'
BG, PANEL, TEXT, MUTED = '#f0f4f9', '#ffffff', '#14243b', '#53657e'
BLUE, GREEN, RED = '#125ed1', '#116845', '#a02733'
FONT = ('Microsoft YaHei UI', 10)


def program_root():
    launcher = os.environ.get('SINSEGYE_LOG_DOWNLOADER_EXE')
    if launcher:
        return Path(launcher).resolve().parent
    return Path(sys.executable if getattr(sys, 'frozen', False) else __file__).resolve().parent


def default_config():
    appdata = Path(os.environ.get('LOCALAPPDATA', Path.home() / 'AppData' / 'Local'))
    local_root = Path(os.environ.get('SINSEGYE_LOG_DOWNLOADER_LOGS') or program_root() / 'Logs')
    return Config('192.168.250.150', 2224, 'sinsegye', '/opt/SinsegyeRTE/PlcLogic/Log/',
                  local_root,
                  appdata / 'SinsegyeLogDownloader' / '192.168.250.150_2224.fingerprint')


_ENDPOINT_FORMAT = '请输入用户名@主机:端口，例如 sinsegye@192.168.250.150:2224'
_DNS_LABEL = re.compile(r'[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?')


def host_and_port(config):
    host = f'[{config.host}]' if ':' in config.host else config.host
    return f'{host}:{config.port}'


def endpoint_config(text, defaults):
    user, at, endpoint = text.strip().rpartition('@')
    if not at or not user or any(c.isspace() or not c.isprintable() for c in user):
        raise ValueError(_ENDPOINT_FORMAT)
    if endpoint.startswith('['):
        match = re.fullmatch(r'\[([^\[\]]+)\]:([0-9]{1,5})', endpoint)
        if match is None:
            raise ValueError(_ENDPOINT_FORMAT)
        host, port_text = match.groups()
        if any(c.isspace() or not c.isprintable() for c in host):
            raise ValueError('IPv6 地址不合法')
        try:
            host = str(ipaddress.IPv6Address(host))
        except ValueError:
            raise ValueError('IPv6 地址不合法') from None
    else:
        host, colon, port_text = endpoint.rpartition(':')
        if not colon or not host or ':' in host:
            raise ValueError(_ENDPOINT_FORMAT)
        try:
            host = host.encode('idna').decode('ascii').lower()
        except UnicodeError:
            raise ValueError('SSH 主机名不合法') from None
        name = host.removesuffix('.')
        if len(name) > 253 or any(_DNS_LABEL.fullmatch(label) is None for label in name.split('.')):
            raise ValueError('SSH 主机名不合法')
        if re.fullmatch(r'[0-9.]+', host) and '.' in host:
            try:
                host = str(ipaddress.IPv4Address(host))
            except ValueError:
                raise ValueError('IPv4 地址不合法') from None
    if not re.fullmatch(r'[0-9]{1,5}', port_text) or not 1 <= int(port_text) <= 65535:
        raise ValueError('SSH 端口必须是 1–65535 的数字')
    port = int(port_text)
    if (host, port) == (defaults.host, defaults.port):
        fingerprint = defaults.pin_path  # Keep the previous pin for the default endpoint.
    else:
        digest = hashlib.sha256(f'{host}\0{port}'.encode('utf-8')).hexdigest()
        fingerprint = defaults.pin_path.with_name(f'ssh-{digest}.fingerprint')
    return replace(defaults, host=host, port=port, user=user, pin_path=fingerprint)


def local_directory(text, anchor):
    value = text.strip()
    if len(value) >= 2 and value.startswith('"') and value.endswith('"'):
        value = value[1:-1]
    if not value:
        raise ValueError('请输入或选择下载目录')
    value = os.path.expandvars(value)
    if value.replace('/', chr(92)).startswith(('\\\\?\\', '\\\\.\\')):
        raise ValueError('Windows 设备路径不能用作下载目录')
    try:
        path = Path(value).expanduser()
    except (OSError, RuntimeError) as exc:
        raise ValueError(f'下载目录不合法：{exc}') from None
    if not path.is_absolute() and (path.drive or path.root):
        raise ValueError('请输入完整路径，或相对于程序目录的路径')
    for part in path.parts[1 if path.anchor else 0:]:
        if part != '..':
            safe_component(part)
    return Path(os.path.abspath(path if path.is_absolute() else anchor / path))


def reserve_download_directory(logs_root, started_at, suffix=''):
    stamp = started_at.strftime('%Y-%m-%d_%H-%M-%S')
    suffix = suffix.strip()
    if suffix:
        safe_component(suffix)
        stamp += '_' + suffix
    safe_component(stamp + '_02')
    with locked_local_directory(logs_root, ()) as root:
        for number in count(1):
            name = stamp if number == 1 else f'{stamp}_{number:02d}'
            destination = root / safe_component(name)
            try:
                destination.mkdir(exist_ok=False)
            except FileExistsError:
                continue
            return destination


def remote_directory(text):
    remote = text.strip()
    if not remote.startswith('/') or any(c in ('\r', '\n', '\x00') for c in remote):
        raise ValueError('远程目录必须是以 / 开头的绝对路径')
    if any(part in ('.', '..') for part in remote.split('/')):
        raise ValueError('请填写完整的远程目录，路径中不要用 . 或 ..')
    return remote


def human_bytes(value):
    size = max(0, float(value))
    for unit in ('B', 'KiB', 'MiB', 'GiB', 'TiB'):
        if size < 1024 or unit == 'TiB':
            return f'{size:.0f} {unit}' if unit == 'B' else f'{size:.1f} {unit}'
        size /= 1024


def explain_exception(exc, user):
    if isinstance(exc, paramiko.BadAuthenticationType):
        return '服务器不接受密码登录。请检查 SSH 登录设置。'
    if isinstance(exc, paramiko.AuthenticationException):
        return f'SSH 密码验证失败。请核对密码和 {user} 账户权限。'
    if isinstance(exc, (TimeoutError, socket.timeout)):
        return '连接或读取超时。请检查网络和服务器的 SSH/SFTP 服务。'
    if isinstance(exc, ConnectionRefusedError):
        return '服务器拒绝连接。请检查填写的端口是否启用了 SSH。'
    return str(exc) or type(exc).__name__


class App:
    def __init__(self, root):
        self.root = root
        self.config = default_config()
        self.address = tk.StringVar(root, f'{self.config.user}@{host_and_port(self.config)}')
        self.remote_path = tk.StringVar(root, self.config.remote_root)
        self.download_directory = None
        self.local_path = tk.StringVar(root, str(self.config.local_root))
        self.suffix = tk.StringVar(root)
        self.batch_path = tk.StringVar(root, '开始下载时自动生成')
        self.password = tk.StringVar(root)
        self.threads = tk.StringVar(root, '4')
        self.phase = tk.StringVar(root, '等待开始')
        self.rate = tk.StringVar(root, '—')
        self.percent = tk.StringVar(root, '0.0%')
        self.count = tk.StringVar(root, '0 / 0 个文件')
        self.amount = tk.StringVar(root, '0 B / 0 B')
        self.events = Queue()
        self.progress = Progress()
        self.samples = deque()
        self.stop = threading.Event()
        self.running = self.closing = self.indeterminate = False
        self.special_id = 0
        self.cancelled_pending = False
        root.title(TITLE)
        root.geometry('920x718')
        root.minsize(740, 615)
        root.configure(background=BG)
        root.option_add('*Font', FONT)
        root.protocol('WM_DELETE_WINDOW', self.close)
        self._style()
        self._layout()
        self._set_running(False)
        self.password_entry.focus_set()
        self.password_entry.bind('<Return>', lambda _: self.start())
        self.tick_id = self.root.after(100, self._tick)

    def _style(self):
        style = ttk.Style(self.root)
        style.theme_use('clam')
        style.configure('.', font=FONT, background=BG, foreground=TEXT)
        style.configure('Title.TLabel', font=('Microsoft YaHei UI', 22, 'bold'))
        style.configure('Hint.TLabel', foreground=MUTED)
        style.configure('Card.TFrame', background=PANEL)
        style.configure('Card.TLabel', background=PANEL)
        style.configure('Caption.Card.TLabel', foreground=MUTED)
        style.configure('Metric.Card.TLabel', font=('Microsoft YaHei UI', 19, 'bold'))
        style.configure('TButton', padding=(13, 6), background='#e4ebf5')
        style.configure('Primary.TButton', background=BLUE, foreground='white')
        style.map('Primary.TButton', background=[('disabled', '#cdd9ea'), ('active', '#0d4cae')],
                  foreground=[('disabled', '#455b78')])
        style.configure('Horizontal.TProgressbar', thickness=13, troughcolor='#e3ebf7',
                        background=BLUE, bordercolor='#e3ebf7', lightcolor=BLUE, darkcolor=BLUE)
        style.configure('Treeview', background=PANEL, fieldbackground=PANEL, rowheight=29,
                        borderwidth=0)
        style.configure('Treeview.Heading', font=('Microsoft YaHei UI', 10, 'bold'),
                        background='#e2eaf6', foreground=TEXT, padding=(7, 6))

    def _layout(self):
        canvas = ttk.Frame(self.root, padding=(24, 17))
        canvas.pack(fill='both', expand=True)
        ttk.Label(canvas, text=TITLE, style='Title.TLabel').pack(anchor='w')
        ttk.Label(canvas, text='只读 SFTP  ·  递归复制日志到本机',
                  style='Hint.TLabel').pack(anchor='w', pady=(1, 13))

        form = ttk.Frame(canvas, padding=(14, 10), style='Card.TFrame')
        form.pack(fill='x')
        form.columnconfigure(1, weight=1)
        for row, (label, variable, attribute) in enumerate((
            ('SSH 地址', self.address, 'address_entry'),
            ('远程目录', self.remote_path, 'remote_entry'),
            ('下载目录', self.local_path, 'local_entry'),
            ('目录后缀', self.suffix, 'suffix_entry'),
            ('本批保存到', self.batch_path, 'batch_entry'),
        )):
            ttk.Label(form, text=label, style='Caption.Card.TLabel').grid(
                row=row, column=0, padx=(0, 12), pady=2, sticky='w')
            field = ttk.Entry(form, font=('Segoe UI', 10), textvariable=variable)
            field.grid(row=row, column=1, columnspan=(4 if row == 2 else 3 if row == 3 else 5),
                       sticky='ew', pady=2, padx=(0, 6) if row in (2, 3) else 0)
            if row == 4:
                field.state(['readonly'])
            setattr(self, attribute, field)
        self.browse_button = ttk.Button(form, text='浏览…', command=self.choose_folder)
        self.browse_button.grid(row=2, column=5, sticky='ew')
        ttk.Label(form, text='可留空，例如：一号设备', style='Caption.Card.TLabel').grid(
            row=3, column=4, columnspan=2, sticky='w')

        ttk.Label(form, text='SSH 密码', style='Caption.Card.TLabel').grid(
            row=5, column=0, padx=(0, 12), pady=(8, 0), sticky='w')
        self.password_entry = ttk.Entry(form, show='●', textvariable=self.password)
        self.password_entry.grid(row=5, column=1, pady=(8, 0), sticky='ew')
        ttk.Label(form, text='线程', style='Caption.Card.TLabel').grid(
            row=5, column=2, padx=(12, 5), pady=(8, 0))
        self.thread_picker = ttk.Spinbox(form, from_=1, to=8, width=4,
                                         values=tuple(range(1, 9)), textvariable=self.threads,
                                         state='readonly')
        self.thread_picker.grid(row=5, column=3, pady=(8, 0))
        self.start_button = ttk.Button(form, text='开始下载', style='Primary.TButton', command=self.start)
        self.start_button.grid(row=5, column=4, padx=(12, 6), pady=(8, 0))
        self.cancel_button = ttk.Button(form, text='取消', command=self.cancel)
        self.cancel_button.grid(row=5, column=5, pady=(8, 0))

        metrics = ttk.Frame(canvas, padding=(14, 10), style='Card.TFrame')
        metrics.pack(fill='x', pady=(10, 10))
        for col in range(3):
            metrics.columnconfigure(col, weight=1, uniform='metric')
        for col, label, variable in ((0, '已列出文件进度', self.percent), (1, '实时速度', self.rate),
                                     (2, '已完成', self.count)):
            ttk.Label(metrics, text=label, style='Caption.Card.TLabel').grid(
                row=0, column=col, sticky='w')
            ttk.Label(metrics, textvariable=variable, style='Metric.Card.TLabel').grid(
                row=1, column=col, sticky='w', pady=(0, 4))
        self.bar = ttk.Progressbar(metrics, maximum=100)
        self.bar.grid(row=2, column=0, columnspan=3, sticky='ew')
        self.phase_label = ttk.Label(metrics, textvariable=self.phase, style='Caption.Card.TLabel')
        self.phase_label.grid(row=3, column=0, columnspan=2, sticky='w', pady=(6, 0))
        ttk.Label(metrics, textvariable=self.amount, style='Caption.Card.TLabel').grid(
            row=3, column=2, sticky='e', pady=(6, 0))

        header = ttk.Frame(canvas)
        header.pack(fill='x', pady=(0, 4))
        ttk.Label(header, text='文件列表', font=('Microsoft YaHei UI', 11, 'bold')).pack(side='left')
        self.folder_button = ttk.Button(header, text='打开下载目录', command=self.open_folder)
        self.folder_button.pack(side='right')

        table = ttk.Frame(canvas)
        table.pack(fill='both', expand=True)
        self.tree = ttk.Treeview(table, columns=('name', 'size', 'status', 'detail'), show='headings', height=5)
        for c, label, width, minimum, anchor in (
            ('name', '文件（相对路径）', 338, 155, 'w'), ('size', '大小', 84, 72, 'e'),
            ('status', '状态', 82, 74, 'center'), ('detail', '详情', 310, 130, 'w'),
        ):
            self.tree.heading(c, text=label, anchor=anchor)
            self.tree.column(c, width=width, minwidth=minimum, anchor=anchor,
                             stretch=c in ('name', 'detail'))
        self.tree.tag_configure('完成', foreground=GREEN)
        self.tree.tag_configure('失败', foreground=RED)
        self.tree.tag_configure('已取消', foreground=MUTED)
        self.tree.tag_configure('已跳过', foreground=MUTED)
        self.tree.tag_configure('下载中', foreground=BLUE)
        scroll = ttk.Scrollbar(table, orient='vertical', command=self.tree.yview)
        self.tree.configure(yscrollcommand=scroll.set)
        scroll.pack(side='right', fill='y')
        self.tree.pack(side='top', fill='both', expand=True)
        self.tree.bind('<Double-1>', self.show_row)
        self.tree.bind('<Return>', self.show_row)

    def _set_running(self, enabled):
        self.running = enabled
        for control in (self.start_button, self.password_entry, self.thread_picker,
                        self.address_entry, self.remote_entry, self.local_entry,
                        self.suffix_entry, self.browse_button):
            control.state(['disabled'] if enabled else ['!disabled'])
        self.cancel_button.state(['!disabled'] if enabled else ['disabled'])

    def start(self):
        if self.running:
            return
        password = self.password.get()
        if password == '':
            self.phase.set('请输入 SSH 密码')
            self.password_entry.focus_set()
            return
        field = self.address_entry
        try:
            config = endpoint_config(self.address.get(), self.config)
            field = self.remote_entry
            remote = remote_directory(self.remote_path.get())
            field = self.local_entry
            base = local_directory(self.local_path.get(), self.config.local_root.parent)
        except ValueError as exc:
            self.phase.set(str(exc))
            self.phase_label.configure(foreground=RED)
            field.focus_set()
            return
        worker_count = int(self.threads.get())
        try:
            local = reserve_download_directory(base, datetime.now(), self.suffix.get())
        except ValueError as exc:
            self.phase.set(f'目录名称无效：{exc}')
            self.phase_label.configure(foreground=RED)
            self.suffix_entry.focus_set()
            return
        except OSError as exc:
            self.phase.set('无法创建下载目录')
            self.phase_label.configure(foreground=RED)
            messagebox.showerror(TITLE, f'无法创建下载目录：{exc}', parent=self.root)
            return
        self.download_directory = local
        self.batch_path.set(str(local))
        self.batch_entry.xview_moveto(1)
        config = replace(config, remote_root=remote, local_root=local)
        self.password.set('')
        children = self.tree.get_children()
        if children:
            self.tree.delete(*children)
        self.special_id = 0
        self.progress, self.stop = Progress(), threading.Event()
        self.samples.clear()
        self.phase_label.configure(foreground=MUTED)
        self.phase.set('正在连接 SSH…')
        self.rate.set('0 B/s')
        self.percent.set('0.0%')
        self.count.set('0 / 0 个文件')
        self.amount.set('0 B / 0 B')
        self.bar.configure(mode='indeterminate', value=0)
        self.bar.start(15)
        self.indeterminate = True
        self.cancelled_pending = False
        self._set_running(True)
        threading.Thread(target=self._work, args=(config, password, worker_count),
                         name='download-coordinator', daemon=True).start()

    def _work(self, config, password, worker_count):
        def notify(kind, payload):
            self.events.put((kind, payload))

        def trust(fingerprint):
            answer = [False, threading.Event()]
            notify('trust', (fingerprint, answer, host_and_port(config)))
            while not answer[1].wait(0.1):
                if self.stop.is_set():
                    return False
            return answer[0] and not self.stop.is_set()

        try:
            issues = run_download(config, password, worker_count, self.stop,
                                  self.progress, notify, trust)
        except Cancelled:
            notify('done', ('cancelled', None))
        except Exception as exc:
            notify('done', ('cancelled', None) if self.stop.is_set()
                   else ('error', explain_exception(exc, config.user)))
        else:
            notify('done', ('completed', issues))

    def cancel(self):
        if self.running and not self.stop.is_set():
            self.stop.set()
            self.phase.set('正在取消…')
            self.cancel_button.state(['disabled'])

    def close(self):
        if self.running:
            self.closing = True
            self.cancel()
        else:
            self._destroy()

    def _destroy(self):
        if self.tick_id is not None:
            self.root.after_cancel(self.tick_id)
            self.tick_id = None
        self.root.destroy()

    def choose_folder(self):
        anchor = self.config.local_root.parent
        try:
            initial = local_directory(self.local_path.get(), anchor)
            while not initial.is_dir() and initial != initial.parent:
                initial = initial.parent
            if not initial.is_dir():
                initial = anchor
        except (OSError, ValueError):
            initial = anchor
        selected = filedialog.askdirectory(title='选择下载目录', parent=self.root,
                                           mustexist=True, initialdir=str(initial))
        if selected:
            self.local_path.set(str(Path(selected)))

    def open_folder(self):
        try:
            directory = self.download_directory or local_directory(
                self.local_path.get(), self.config.local_root.parent)
            if not directory.is_dir():
                raise FileNotFoundError('目录还不存在，首次开始下载时会创建')
            os.startfile(directory)
        except (OSError, ValueError) as exc:
            messagebox.showerror(TITLE, f'无法打开本地目录：{exc}', parent=self.root)

    def show_row(self, _event):
        selection = self.tree.selection()
        if selection:
            name, size, status, details = self.tree.item(selection[0], 'values')
            messagebox.showinfo('文件详情', f'{name}\n\n大小：{size or "—"}\n状态：{status}'
                                + (f'\n\n{details}' if details else ''), parent=self.root)

    def _stop_bar(self):
        if self.indeterminate:
            self.bar.stop()
            self.bar.configure(mode='determinate', value=0)
            self.indeterminate = False

    def _display_progress(self, live):
        s = self.progress.snapshot()
        if live:
            now = time.monotonic()
            self.samples.append((now, s.traffic))
            while len(self.samples) > 1 and now - self.samples[0][0] > 1.6:
                self.samples.popleft()
            t0, b0 = self.samples[0]
            speed = (s.traffic - b0) / (now - t0) if now - t0 > 0.05 else 0
            self.rate.set(human_bytes(speed) + '/s')
        if s.planned:
            self._stop_bar()
            self.bar.configure(value=s.percent)
            self.percent.set(f'{s.percent:.1f}%')
            self.amount.set(f'{human_bytes(s.downloaded)} / {human_bytes(s.total)}')
            self.count.set(f'{s.ok} / {s.files} 个文件')
        return s

    def _event(self, kind, value):
        if kind == 'phase':
            if not self.stop.is_set():
                self.phase.set(value)
        elif kind == 'queued':
            i, name, size = value
            self.tree.insert('', 'end', iid=str(i), values=(name, human_bytes(size), '等待', ''))
        elif kind == 'file':
            i, state, detail = value
            name, size, _, _ = self.tree.item(str(i), 'values')
            self.tree.item(str(i), values=(name, size, state, detail), tags=(state,))
        elif kind in ('issue', 'skip'):
            name, detail = value
            status = '失败' if kind == 'issue' else '已跳过'
            self.special_id += 1
            self.tree.insert('', 'end', iid=f'issue{self.special_id}',
                             values=(name, '', status, detail), tags=(status,))
        elif kind == 'trust':
            fingerprint, answer, host = value
            try:
                if not self.stop.is_set():
                    answer[0] = messagebox.askyesno('核对 SSH 服务器指纹',
                        f'首次连接 {host}。请向设备管理员核对以下指纹。\n\n'
                        f'{fingerprint}\n\n只有确认一致后才选「是」，之后才会发送密码。',
                        icon='warning', default='no', parent=self.root)
            finally:
                answer[1].set()
        elif kind == 'done':
            state, info = value
            self._stop_bar()
            s = self._display_progress(False)
            self.rate.set('—')
            self._set_running(False)
            if state == 'cancelled':
                self.phase.set(f'已取消 · 保留 {s.ok} 个已完成文件')
                self.cancelled_pending = True
            elif state == 'error':
                self.phase.set('下载未完成 · 请查看错误详情')
                self.phase_label.configure(foreground=RED)
                if not self.closing:
                    messagebox.showerror(TITLE, info, parent=self.root)
            elif info or s.failed:
                self.phase.set(f'未全部完成 · {s.ok} 个完成 · {s.failed + info} 项失败')
                self.phase_label.configure(foreground=RED)
            else:
                self.phase.set('下载完成' if s.files else '远程目录没有可下载的普通文件')
                self.phase_label.configure(foreground=GREEN)

    def _tick(self):
        self.tick_id = None
        for _ in range(300):
            try:
                kind, payload = self.events.get_nowait()
            except Empty:
                break
            self._event(kind, payload)
        if self.closing and not self.running:
            self._destroy()
            return
        if self.running:
            self._display_progress(True)
        elif self.cancelled_pending:
            self.cancelled_pending = False
            for item in self.tree.get_children():
                if self.tree.set(item, 'status') == '等待':
                    self.tree.set(item, 'status', '未开始')
        self.tick_id = self.root.after(120, self._tick)


def main():
    root = tk.Tk()
    App(root)
    root.mainloop()


if __name__ == '__main__':
    main()
