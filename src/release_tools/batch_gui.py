"""Windowed packaging adapter for the V0.0.1 batch CSV engine."""
from __future__ import annotations

import datetime as dt
import io
import os
import queue
import sys
import threading
import tkinter as tk
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from tkinter import filedialog, messagebox, ttk

from log_csv_tool import export_logs


def export_csv(source: Path, output_parent: Path, *, start='', end='', mover='', station='') -> Path:
    """Run the original batch exporter with explicit paths and no console stream."""
    out = output_parent / dt.datetime.now().strftime('run_%Y%m%d_%H%M%S_%f')
    args = [str(source), '--out', str(out)]
    for name, value in [('start', start), ('end', end), ('mover', mover), ('station', station)]:
        if value.strip():
            args.extend([f'--{name}', value.strip()])
    report = io.StringIO()
    with redirect_stdout(report), redirect_stderr(report):
        try:
            code = export_logs.main(args)
        except SystemExit as exc:
            code = exc.code
    if code:
        raise ValueError(report.getvalue().strip() or f'导出失败（退出码 {code}）')
    return out


def main():
    app_dir = Path(os.environ.get('IMTS_RELEASE_DIR', Path.cwd()))
    icon = Path(__file__).resolve().with_name('1.ico')
    if not icon.is_file():
        icon = Path(__file__).resolve().parents[2] / 'src' / '1.ico'
    root = tk.Tk()
    root.title('IMTS_日志分析软件 V0.0.1 · 批量导出')
    if icon.is_file() and root.tk.call('tk', 'windowingsystem') == 'win32':
        root.iconbitmap(str(icon))
    root.minsize(670, 245)
    panel = ttk.Frame(root, padding=15)
    panel.pack(fill='both', expand=True)
    panel.columnconfigure(1, weight=1)
    initial_source = sys.argv[1] if len(sys.argv) > 1 else ''
    source, output = tk.StringVar(value=initial_source), tk.StringVar(value=str(Path.home() / 'Documents'))
    status = tk.StringVar(value='请选择日志和导出目录。原始日志不会被修改。')
    fields = {key: tk.StringVar() for key in ('start', 'end', 'mover', 'station')}
    messages = queue.Queue()
    busy = False

    def browse(var, is_file=False):
        if is_file:
            picked = filedialog.askopenfilename(parent=root, initialdir=app_dir, filetypes=[('磁驱日志', '*.txt')])
        else:
            picked = filedialog.askdirectory(parent=root, initialdir=app_dir)
        if picked:
            var.set(picked)

    ttk.Label(panel, text='输入日志').grid(row=0, column=0, sticky='w', padx=(0, 8), pady=4)
    ttk.Entry(panel, textvariable=source, width=43).grid(row=0, column=1, sticky='ew', pady=4)
    ttk.Button(panel, text='选目录…', command=lambda: browse(source)).grid(row=0, column=2, padx=(6, 0))
    ttk.Button(panel, text='选文件…', command=lambda: browse(source, True)).grid(row=0, column=3, padx=(6, 0))
    ttk.Label(panel, text='导出目录').grid(row=1, column=0, sticky='w', pady=4)
    ttk.Entry(panel, textvariable=output).grid(row=1, column=1, sticky='ew', pady=4)
    ttk.Button(panel, text='浏览…', command=lambda: browse(output)).grid(row=1, column=2, padx=(6, 0))
    for row, (name, key) in enumerate([('起始时间（含）', 'start'), ('结束时间（不含）', 'end'),
                                       ('动子 ID', 'mover'), ('工位 ID', 'station')], 2):
        ttk.Label(panel, text=name).grid(row=row, column=0, sticky='w', pady=2)
        ttk.Entry(panel, textvariable=fields[key], width=25).grid(row=row, column=1, sticky='w', pady=2)
    ttk.Label(panel, text='筛选可留空。时间格式：YYYY-MM-DDTHH:MM:SS（PLC 本地时间）').grid(
        row=6, column=0, columnspan=4, sticky='w', pady=(6, 4))

    def poll():
        nonlocal busy
        try:
            good, message = messages.get_nowait()
        except queue.Empty:
            root.after(80, poll)
            return
        busy = False
        button.state(['!disabled'])
        if good:
            status.set(f'导出完成：{message}')
            messagebox.showinfo('CSV 导出完成', f'已生成 samples.csv、segments.csv、issues.csv。\n\n{message}', parent=root)
        else:
            status.set('导出未成功，请检查提示。')
            messagebox.showerror('无法完成导出', str(message), parent=root)

    def start():
        nonlocal busy
        source_text, output_text = source.get().strip(), output.get().strip()
        if not source_text or not output_text:
            messagebox.showwarning('请选择路径', '需要输入日志和导出目录。', parent=root)
            return
        opts = {key: value.get() for key, value in fields.items()}

        def work():
            try:
                messages.put((True, export_csv(Path(source_text), Path(output_text), **opts)))
            except Exception as exc:
                messages.put((False, exc))

        busy = True
        button.state(['disabled'])
        status.set('正在批量解码并写入 CSV…')
        threading.Thread(target=work, daemon=True).start()
        root.after(80, poll)

    def close():
        if busy:
            status.set('CSV 正在写入，请等导出结束后再关闭。')
        else:
            root.destroy()

    button = ttk.Button(panel, text='开始导出', command=start)
    button.grid(row=7, column=0, sticky='w', pady=(5, 3))
    ttk.Label(panel, textvariable=status, wraplength=500).grid(row=7, column=1, columnspan=3, sticky='w', padx=(8, 0))
    root.protocol('WM_DELETE_WINDOW', close)
    root.mainloop()


if __name__ == '__main__':
    main()
