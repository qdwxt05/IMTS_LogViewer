"""Chinese offline desktop GUI for the Line 4 magnetic-drive log format."""
from __future__ import annotations

import argparse
import os
import queue
import re
import sys
import threading
import traceback
import tkinter as tk
from collections import OrderedDict
from dataclasses import replace
from datetime import datetime
from functools import lru_cache
from pathlib import Path
from tkinter import filedialog, messagebox, simpledialog, ttk

if __package__:
    from . import viewer_config as config, viewer_model as m
    from .viewer_chart import Trend, color, time_label
    from .viewer_panels import PanelEditor
    from .viewer_inspection import Inspection
else:
    import viewer_config as config
    import viewer_model as m
    from viewer_chart import Trend, color, time_label
    from viewer_panels import PanelEditor
    from viewer_inspection import Inspection

ROOT = Path(__file__).resolve().parents[2]
ASSETS = ROOT / 'src'
SLOT_IDS = tuple(f'线体 {bank} · 槽 {slot}' for bank in (1, 2) for slot in range(8))
OBJECT_IDS = {'动子': (range(129), 83), '工位': (range(64), 2),
              '入口': (range(10), 0), '出口': (range(10), 1),
              '动子槽': (SLOT_IDS, SLOT_IDS[0]), '工位槽': (SLOT_IDS, SLOT_IDS[0])}
OBJECT_VALUES = {kind: tuple(map(str, values)) for kind, (values, _) in OBJECT_IDS.items()}
EXTRA_KINDS = ('动子', '工位', '入口', '出口', '系统', '动子槽', '工位槽', '线体与通讯')
ISSUES = {
    'FILE_DISCONTINUITY': '文件内断点（需拆段）', 'STREAM_GAP': '连续卷之间缺段',
    'STREAM_REJECTED_ROWS_BREAK': '无效行打断连续段', 'STREAM_AMBIGUOUS_PREDECESSOR': '有多个可能的前段',
    'STREAM_RESET_OR_OVERLAP': '序号重置或重叠', 'STREAM_CLOCK_BREAK': '时间跳变',
    'PLACEHOLDER_ROWS': '占位行（无真实样本）', 'INVALID_ROWS': '无效行（未绘制）',
    'NON_BINARY_IO_VALUE': '出入口值非 0/1（已保留）',
    'EXCESS_ROWS': '超过支持长度（未解码）', 'SHORT_FILE': '短卷', 'TRAILING_BYTES': '尾部有不完整行',
}


@lru_cache(maxsize=320)
def extra_signals(kind, val):
    if kind == '系统':
        return m.SYSTEM
    if kind == '线体与通讯':
        return m.AUXILIARY
    if kind in ('动子槽', '工位槽'):
        bank, slot = divmod(SLOT_IDS.index(val), 8)
        return m.raw_slot_channels('mover' if kind == '动子槽' else 'station', bank, slot)
    i = int(val)
    if kind == '动子':
        return m.mover_channels(i)
    if kind == '工位':
        return m.station_channels(i)
    return m.io_channels('enter' if kind == '入口' else 'exit', i)


def table(parent, columns, height=8):
    box = ttk.Frame(parent)
    t = ttk.Treeview(box, columns=tuple(range(len(columns))), show='headings', height=height)
    for i, (title, width) in enumerate(columns):
        t.heading(str(i), text=title)
        t.column(str(i), width=width, minwidth=min(width, 45), stretch=i == len(columns)-1)
    y = ttk.Scrollbar(box, orient='vertical', command=t.yview)
    x = ttk.Scrollbar(box, orient='horizontal', command=t.xview)
    t.configure(yscrollcommand=y.set, xscrollcommand=x.set)
    t.grid(row=0, column=0, sticky='nsew')
    y.grid(row=0, column=1, sticky='ns')
    x.grid(row=1, column=0, sticky='ew')
    box.rowconfigure(0, weight=1)
    box.columnconfigure(0, weight=1)
    return box, t


def reason(issue):
    if issue.code == 'NON_BINARY_IO_VALUE':
        mat = re.fullmatch(r'(\w+): (\d+) non-binary samples; raw values: ([\d, ]+); rows retained', issue.detail)
        if mat:
            field, count, values = mat.groups()
            return f'{field}：{int(count):,} 行非 0/1；原值 {values}。行号为首末异常位置；数据保留，不作握手判定。'
    if issue.code == 'FILE_DISCONTINUITY':
        mat = re.search(r'seq (-?\d+) -> (-?\d+); clock delta (-?\d+)s', issue.detail)
        if mat:
            a, b, t = mat.groups()
            return f'序号 {a} → {b}；PLC 秒差 {t} 秒'
    if issue.code.startswith('STREAM_'):
        mat = re.search(r'Previous (.*) seq (-?\d+); current seq (-?\d+); clock delta (-?\d+)s', issue.detail)
        if mat:
            f, a, b, t = mat.groups()
            gap = f'；缺 {int(b) - int(a) - 1:,} 行' if issue.code == 'STREAM_GAP' else ''
            return f'前段 {f}；序号 {a} → {b}；PLC 秒差 {t} 秒{gap}'
    digits = re.match(r'\D*(\d+)', issue.detail)
    if issue.code == 'SHORT_FILE' and digits:
        return f'已读 {digits[1]} 个完整行（标准卷 7,500 行）'
    if issue.code == 'TRAILING_BYTES' and digits:
        return f'忽略 {digits[1]} 个不完整字节'
    return {'INVALID_ROWS': '时间头无效、通道 ID 为负数，或严格布尔字段不符合已知布局', 'PLACEHOLDER_ROWS': '零时间、零有效载荷',
            'EXCESS_ROWS': '本视图最多支持 7,500 行的标准卷'}.get(issue.code, issue.detail)


class Analyzer:
    def __init__(self, root, *, config_dir=None, safe_mode=False):
        self.root = root
        self.config = config.ConfigStore(config_dir) if config_dir is not None and not safe_mode else None
        self.event_dock = 'bottom'
        self.events_collapsed = False
        self.event_width = 350
        self.event_resize_handle = None
        self.file_drop = None
        self.config_ready = False
        self.config_handle = self.layout_handle = None
        self.sash_positions = [None, None]
        self.pending_sashes = set()
        root.title('IMTS_日志分析软件')
        icon = ASSETS / '1.ico'
        if root.tk.call('tk', 'windowingsystem') == 'win32' and icon.is_file():
            root.iconbitmap(str(icon))
        width = min(1320, max(800, root.winfo_screenwidth() - 45))
        height = min(860, max(550, root.winfo_screenheight() - 90))
        root.geometry(f'{width}x{height}')
        root.minsize(min(990, width), min(620, height))
        root.configure(bg='#edf3f8')
        self.busy = False
        self.closed = False
        self.callback = None
        self.exporting = False
        self.messages = queue.Queue()
        self.catalog = self.view = None
        self.directory_scope = None
        self.directory = m.VariableDirectory()
        self.object_choices = {}
        self.updating_selector = False
        self.cache = OrderedDict()
        self.refresh_handle = None
        self.refresh_pending = False
        self.batch_select = False
        self.extra_checks = {}
        self.value_channels, self.value_rows = None, []
        self.scopes, self.plan_index, self.event_index = {}, {}, {}
        self.status = tk.StringVar(value='请选择日志文件夹或单个日志文件。')
        self.path_text = tk.StringVar(value='尚未打开日志')
        self.period_mode = tk.StringVar(value='自动')
        self.period_text = tk.StringVar(value='周期未载入')
        self.summary = tk.StringVar(value='未载入')
        self.source = tk.StringVar()
        self.plot_note = tk.StringVar(value='先打开日志，再勾选曲线。')
        self.hit_text = tk.StringVar(value='点击图中采样点查看原始行号、序号和各通道原值。')
        self.event_note = tk.StringVar(value='仅查当前图窗内已显示的非 PDO 曲线。')
        self.pdo_vars = [tk.BooleanVar(value=i % 30 < 4) for i in range(60)]
        self.var_split = tk.BooleanVar(value=True)
        self.custom_mode = tk.BooleanVar(value=False)
        self.legend_signature = None
        self.object_ids = {kind: tk.StringVar(value=str(default)) for kind, (_, default) in OBJECT_IDS.items()}
        self.extra_note = ''
        self.bank_status = [tk.StringVar(value='已勾选 4/30') for _ in range(2)]
        self.extra_vars = []
        self.update_theme()
        self.widgets()
        for v in self.pdo_vars:
            v.trace_add('write', self.dirty)
        self.source.trace_add('write', self.request_refresh)
        self.object_display.trace_add('write', self.choose_object)
        self.kind.trace_add('write', self.pick_kind)
        for v in self.object_ids.values():
            v.trace_add('write', self.object_changed)
        self.initialize_config()
        if safe_mode:
            self.status.set('安全启动：跳过且不会写入显示配置。')
        self.root.protocol('WM_DELETE_WINDOW', self.close)
        self.poll_handle = self.root.after(60, self.poll)

    def update_theme(self):
        st = ttk.Style(self.root)
        if 'clam' in st.theme_names():
            st.theme_use('clam')
        font = ('Microsoft YaHei UI', 9)
        self.root.option_add('*Font', font)
        st.configure('.', font=font)
        st.configure('TFrame', background='#f3f7fb')
        st.configure('TLabel', background='#f3f7fb', foreground='#263b53')
        st.configure('TCheckbutton', background='#f3f7fb')
        st.configure('TLabelframe', background='#f3f7fb')
        st.configure('TLabelframe.Label', background='#f3f7fb', foreground='#193b61')
        st.configure('Main.TButton', background='#155e9e', foreground='white', padding=(11, 5))
        st.map('Main.TButton', background=[('active', '#2478bb'), ('disabled', '#bac8d6')])
        st.configure('Treeview', rowheight=25, fieldbackground='white', font=font)
        st.configure('Treeview.Heading', background='#e6eef7', font=('Microsoft YaHei UI', 9, 'bold'))
        st.map('Treeview', background=[('selected', '#215f9c')], foreground=[('selected', 'white')])
        st.configure('TNotebook.Tab', padding=(12, 6))

    def widgets(self):
        bar = ttk.Frame(self.root, padding=(11, 7))
        bar.pack(fill='x')
        self.folder_btn = ttk.Button(bar, text='打开文件夹…', command=self.choose_folder, style='Main.TButton')
        self.file_btn = ttk.Button(bar, text='打开单个日志…', command=self.choose_file)
        for b in (self.folder_btn, self.file_btn):
            b.pack(side='left', padx=(0, 6))
        self.total_btn = ttk.Menubutton(bar, text='导出总 CSV ▾')
        self.total_menu = tk.Menu(self.total_btn, tearoff=False)
        self.total_menu.add_command(label='所选单段…', command=self.save_total_selected)
        self.total_menu.add_command(label='全部连续卷…', command=self.save_total_continuous)
        self.total_btn.configure(menu=self.total_menu)
        self.total_btn.pack(side='right')
        self.period_combo = ttk.Combobox(bar, width=8, textvariable=self.period_mode, state='readonly',
                                         values=('自动', '1 ms', '2 ms', '4 ms', '5 ms', '8 ms', '10 ms', '20 ms', '自定义…'))
        self.period_combo.pack(side='right', padx=(4, 8))
        self.period_combo.bind('<<ComboboxSelected>>', self.choose_period)
        ttk.Label(bar, textvariable=self.period_text).pack(side='right')
        ttk.Label(bar, textvariable=self.path_text).pack(side='left', padx=6)
        self.tabs = ttk.Notebook(self.root)
        self.tabs.pack(fill='both', expand=True, padx=10, pady=(0, 5))
        self.overview = ttk.Frame(self.tabs, padding=10)
        self.trends = ttk.Frame(self.tabs, padding=8)
        self.tabs.add(self.overview, text='日志总览')
        self.tabs.add(self.trends, text='趋势与快照')
        self.overview_widgets()
        self.trend_widgets()
        self.inspection = Inspection(self.tabs, self)
        self.tabs.add(self.inspection, text='按类分组')
        self.tabs.bind('<<NotebookTabChanged>>', self.request_refresh, add='+')
        foot = ttk.Frame(self.root, padding=(11, 3))
        foot.pack(fill='x')
        self.progress = ttk.Progressbar(foot, mode='indeterminate', length=84)
        self.progress.pack(side='right')
        ttk.Label(foot, textvariable=self.status, anchor='w').pack(side='left', fill='x', expand=True)
        self.enable(True)

    def overview_widgets(self):
        ttk.Label(self.overview, text='按 PLC 本地秒时间排列；双击文件片段打开该文件的趋势。').pack(anchor='w')
        ttk.Label(self.overview, textvariable=self.summary, foreground='#465e76',
                  font=('Microsoft YaHei UI', 9)).pack(anchor='w', pady=(1, 4))
        box, self.seg_table = table(self.overview, [('文件', 123), ('类型', 82), ('文件行号', 100), ('样本数', 72),
                                                   ('开始时间', 149), ('结束时间', 149), ('nSeq 范围', 150), ('连续区段', 90)], 11)
        box.pack(fill='both', expand=True)
        self.seg_table.bind('<Double-1>', self.open_segment)
        ttk.Label(self.overview, text='文件与时间轴诊断（缺样本不等于 PLC 停机）',
                  font=('Microsoft YaHei UI', 10, 'bold')).pack(anchor='w', pady=(8, 3))
        box, self.issue_table = table(self.overview, [('类型', 175), ('文件', 115), ('文件行号', 90), ('详情', 630)], 7)
        box.pack(fill='both', expand=True)

    def trend_widgets(self):
        head = ttk.Frame(self.trends)
        head.pack(fill='x', pady=(0, 5))
        selection = ttk.Frame(head)
        actions = ttk.Frame(head)
        selection.grid(row=0, column=0, sticky='w')
        actions.grid(row=0, column=3, sticky='e')
        head.columnconfigure(2, weight=1)
        ttk.Label(selection, text='数据源').pack(side='left', padx=(0, 5))
        self.source_combo = ttk.Combobox(selection, textvariable=self.source, state='readonly', width=24)
        self.source_combo.pack(side='left', padx=(0, 6))
        self.split_check = ttk.Checkbutton(selection, text='按组分图', variable=self.var_split, command=self.set_split)
        self.split_check.pack(side='left', padx=3)
        ttk.Checkbutton(selection, text='自定义分图', variable=self.custom_mode, command=self.toggle_custom).pack(side='left', padx=5)
        self.save_btn = ttk.Button(actions, text='导出当前图窗 CSV…', command=self.save)
        self.save_btn.pack(side='right')
        self.restore_btn = ttk.Button(actions, text='恢复配置', command=self.restore_config)
        self.backup_btn = ttk.Button(actions, text='备份配置', command=self.backup_config)
        for button in (self.restore_btn, self.backup_btn):
            button.pack(side='right', padx=(0, 3))
            if self.config is None:
                button.state(['disabled'])
        content = ttk.Panedwindow(self.trends, orient='horizontal')
        content.pack(fill='both', expand=True)
        control = ttk.Frame(content, width=375)
        plot = ttk.Frame(content, padding=(8, 0, 0, 0))
        content.add(control, weight=0)
        content.add(plot, weight=1)
        self.trend_content, self.default_controls = content, control
        self.editor = PanelEditor(control, self.apply_custom, self.queue_config, sample_text=self.hit_text)
        self.editor.set_directory(self.directory)
        self.controls = ttk.Notebook(control)
        self.controls.pack(fill='both', expand=True)
        self.controls.bind('<<NotebookTabChanged>>', self.request_refresh)
        p = ttk.Frame(self.controls, padding=7)
        e = ttk.Frame(self.controls, padding=7)
        self.controls.add(p, text='PDO 位置')
        self.controls.add(e, text='动子 / 工位 / 进出口')
        self.pdo_panel, self.extra_panel = p, e
        self.bank_boxes, self.pdo_buttons = [], []
        for j in range(2):
            bank = ttk.Labelframe(p, text=f'线体 {j+1}　·　PDO 位置', padding=(5, 4))
            self.bank_boxes.append(bank)
            bank.pack(fill='x', pady=(0, 8))
            select = ttk.Frame(bank)
            select.pack(fill='x', pady=(0, 3))
            for label, stop in [('前 4 路', 4), ('全选', 30), ('清空', 0)]:
                ttk.Button(select, text=label, width=6, command=lambda g=j, n=stop: self.set_bank(g, n)).pack(side='left', padx=1)
            ttk.Label(select, textvariable=self.bank_status[j]).pack(side='right', padx=3)
            slots = ttk.Frame(bank)
            slots.pack(fill='x')
            for i in range(30):
                self.pdo_buttons.append(ttk.Checkbutton(slots, text=f'[{i:02d}]', variable=self.pdo_vars[j * 30 + i]))
        ttk.Label(p, text='按日志原索引显示。两线体独立；不列出未采到或始终为 0 的通道。',
                  wraplength=320).pack(side='bottom', anchor='w')
        self.pdo_empty = ttk.Label(p, text='当前数据源没有可列出的 PDO 位置。')
        self.show_pdo_directory()
        row = ttk.Frame(e)
        row.pack(fill='x')
        self.kind = tk.StringVar(value='动子')
        combo = ttk.Combobox(row, state='readonly', textvariable=self.kind,
                             values=EXTRA_KINDS, width=10)
        combo.pack(side='left')
        self.object_selector = ttk.Frame(row)
        self.object_label = ttk.Label(self.object_selector)
        self.object_label.pack(side='left', padx=(4, 3))
        self.object_display = tk.StringVar()
        self.object_combo = ttk.Combobox(self.object_selector, state='readonly', width=5, height=12,
                                         textvariable=self.object_display)
        self.object_combo.pack(side='left')
        self.update_object_selector()
        ttk.Label(e, text='按设备 ID 追踪，或选择原始槽位查看记录值。', wraplength=305).pack(anchor='w', pady=7)
        self.extra_box = ttk.Frame(e)
        self.extra_box.pack(fill='x')
        self.extra_channels()
        tool = self.plot_tools = ttk.Frame(head)
        tool.grid(row=0, column=1, sticky='w', padx=(4, 0))

        def wrap_tools(event):
            needed = selection.winfo_reqwidth() + actions.winfo_reqwidth() + tool.winfo_reqwidth() + 4
            wrap = event.width < needed
            if wrap != (int(tool.grid_info()['row']) == 1):
                if wrap:
                    tool.grid(row=1, column=0, columnspan=4, padx=0, pady=(3, 0))
                else:
                    tool.grid(row=0, column=1, columnspan=1, padx=(4, 0), pady=0)

        head.bind('<Configure>', wrap_tools)
        self.legend_box = ttk.Labelframe(control, text='图例与采样详情', padding=4)
        self.legend_box.pack(side='bottom', before=self.controls, fill='x', pady=(5, 0))
        box, self.value_table = table(self.legend_box, [('颜色', 40), ('曲线 / 采样项', 112),
                                                       ('PLC 字段 / 来源', 115), ('原始值 / 详情', 125)], 6)
        box.pack(fill='both', expand=True)
        self.event_actions_host = ttk.Frame(plot)
        self.event_split = dock = ttk.Panedwindow(plot, orient='horizontal')
        dock.pack(fill='both', expand=True)
        split = self.plot_split = ttk.Panedwindow(dock, orient='vertical')
        self.event_right = ttk.Frame(dock, width=self.event_width)
        dock.add(split, weight=1)
        self.trend = Trend(split, self.show_hit, self.on_range)
        self.trend.on_panel_move = self.editor.move
        for text, cb in [('＋ 放大', lambda: self.trend.zoom(.5)), ('－ 缩小', lambda: self.trend.zoom(2)),
                         ('全范围', self.trend.reset), ('末段 1 秒', self.last_second)]:
            button = ttk.Button(tool, text=text, command=cb, width=8)
            button.pack(side='left', padx=(0, 3))
            if text == '末段 1 秒':
                self.last_btn = button
        split.add(self.trend, weight=1)
        self.event_bottom = ttk.Frame(split)
        event = self.event_body = ttk.Frame(plot, padding=5)
        row = ttk.Frame(event)
        row.pack(fill='x')
        self.event_query = ttk.Button(row, text='查询图窗内跳变', command=self.query_events)
        self.event_query.pack(side='left', padx=(0, 4))
        self.event_toggle = ttk.Button(row, command=self.toggle_events)
        self.event_toggle.pack(side='left', padx=(0, 4))
        self.event_move = ttk.Button(row, command=self.swap_event_dock)
        self.event_move.pack(side='left')
        self.event_results = ttk.Frame(event)
        self.event_label = ttk.Label(self.event_results, textvariable=self.event_note)
        self.event_label.pack(fill='x', pady=(3, 4))
        box, self.event_table = table(self.event_results, [('图上时间', 99), ('信号', 144), ('旧值 → 新值', 95),
                                              ('保持', 85), ('文件 : 行号', 123), ('nSeq', 83)], 4)
        box.pack(fill='both', expand=True)
        self.event_table.bind('<<TreeviewSelect>>', self.event_selected)
        dock.bind('<ButtonRelease-1>', self.remember_event_width, add='+')
        self.event_right.bind('<Configure>', lambda e: self.event_label.configure(wraplength=max(100, e.width - 12)))
        self.event_split.bind('<Map>', self.schedule_event_resize, add='+')
        self.position_events()
        self.show_hit(None)

    def schedule_event_resize(self, _event=None):
        if self.event_resize_handle is None and str(self.event_right) in self.event_split.panes():
            self.event_resize_handle = self.root.after_idle(self.resize_event_pane)

    def resize_event_pane(self):
        self.event_resize_handle = None
        width = self.event_split.winfo_width()
        if width > 1 and str(self.event_right) in self.event_split.panes():
            self.event_split.sashpos(0, max(min(180, width // 2), width - self.event_width))

    def remember_event_width(self, _event=None):
        if str(self.event_right) in self.event_split.panes() and self.event_right.winfo_width() > 50:
            self.event_width = self.event_right.winfo_width()
            self.queue_config()

    def set_event_dock(self, where):
        self.remember_event_width()
        self.event_dock = where
        self.position_events()
        self.queue_config()

    def swap_event_dock(self):
        self.set_event_dock('bottom' if self.event_dock == 'right' else 'right')

    def toggle_events(self):
        self.remember_event_width()
        self.events_collapsed = not self.events_collapsed
        self.position_events()
        self.queue_config()

    def position_events(self):
        is_right = self.event_dock == 'right'
        show_right = is_right and not self.events_collapsed
        show_bottom = not is_right and not self.events_collapsed
        self.event_body.pack_forget()
        if str(self.event_right) in self.event_split.panes():
            self.event_split.forget(self.event_right)
        if str(self.event_bottom) in self.plot_split.panes():
            if self.plot_split.winfo_height() > 1:
                self.sash_positions[1] = self.plot_split.sashpos(0)
            self.plot_split.forget(self.event_bottom)
        self.event_actions_host.pack_forget()
        if show_bottom:
            self.plot_split.add(self.event_bottom, weight=0)
            self.event_body.pack(in_=self.event_bottom, fill='both', expand=True)
            self.event_label.configure(wraplength=0)
            if self.sash_positions[1] is not None:
                self.pending_sashes.add(1)
                self.queue_layout()
        elif show_right:
            self.event_right.configure(width=self.event_width)
            self.event_split.add(self.event_right, weight=0)
            self.event_body.pack(in_=self.event_right, fill='both', expand=True)
            self.event_label.configure(wraplength=self.event_width - 12)
            self.schedule_event_resize()
        else:
            self.event_actions_host.pack(side='bottom', fill='x', before=self.event_split)
            self.event_body.pack(in_=self.event_actions_host, fill='x')
        if self.events_collapsed:
            self.event_results.pack_forget()
        else:
            self.event_results.pack(fill='both', expand=True)
        self.event_toggle.configure(text='展开跳变' if self.events_collapsed else '收起跳变')
        self.event_move.configure(text='停靠下方' if is_right else '停靠右侧')

    def query_events(self):
        if self.events_collapsed:
            self.toggle_events()
        self.find_events()

    def show_pdo_directory(self):
        for box in self.bank_boxes:
            box.pack_forget()
        any_pdo = False
        for bank, box in enumerate(self.bank_boxes):
            visible = [i for i in range(bank*30, (bank+1)*30) if m.PDO[i].key in self.directory.keys]
            for button in self.pdo_buttons[bank*30:(bank+1)*30]:
                button.grid_forget()
            if visible:
                any_pdo = True
                box.pack(fill='x', pady=(0, 8))
                for j, index in enumerate(visible):
                    self.pdo_buttons[index].grid(row=j//6, column=j%6, sticky='w', padx=(2, 2))
            checked = sum(self.pdo_vars[i].get() for i in visible)
            self.bank_status[bank].set(f'已勾选 {checked}/{len(visible)}')
        if any_pdo:
            self.pdo_empty.pack_forget()
        else:
            self.pdo_empty.pack(anchor='w')

    def update_object_selector(self):
        kind = self.kind.get()
        self.object_choices = {}
        if kind not in OBJECT_IDS:
            self.object_selector.pack_forget()
            return
        raw = kind in ('动子槽', '工位槽')
        is_io = kind in ('入口', '出口')
        for value in OBJECT_VALUES[kind]:
            if any(c.key in self.directory.keys for c in extra_signals(kind, value)):
                label = self.directory.io_label('enter' if kind == '入口' else 'exit', int(value)) if is_io else value
                self.object_choices[label] = value
        preferred = self.object_ids[kind].get()
        label = next((text for text, v in self.object_choices.items() if v == preferred),
                     next(iter(self.object_choices), ''))
        self.object_label.configure(text='' if raw else f'选择{kind}')
        self.object_combo.configure(values=tuple(self.object_choices), width=15 if raw or is_io else 5,
                                    state='readonly' if self.object_choices else 'disabled')
        self.updating_selector = True
        try:
            self.object_display.set(label)
        finally:
            self.updating_selector = False
        self.object_selector.pack(side='left')

    def choose_object(self, *_):
        if not self.updating_selector and (value := self.object_choices.get(self.object_display.get())) is not None:
            self.object_ids[self.kind.get()].set(value)

    def pick_kind(self, *_):
        self.object_changed()

    def object_changed(self, *_):
        if not self.batch_select:
            self.update_object_selector()
            self.extra_channels()
            self.preferences_changed()

    def preferences_changed(self, *_):
        self.queue_config()
        self.request_refresh()

    def request_refresh(self, *_):
        if self.closed:
            return
        if self.refresh_handle is not None:
            self.root.after_cancel(self.refresh_handle)
        self.refresh_handle = self.root.after(30, self.refresh)

    def dirty(self, *_):
        if self.batch_select:
            return
        for bank in range(2):
            available = [i for i in range(bank*30, (bank+1)*30) if m.PDO[i].key in self.directory.keys]
            self.bank_status[bank].set(f'已勾选 {sum(self.pdo_vars[i].get() for i in available)}/{len(available)}')
        self.preferences_changed()

    def set_bank(self, group, stop):
        self.batch_select = True
        try:
            for i in range(30):
                index = group * 30 + i
                if m.PDO[index].key in self.directory.keys:
                    self.pdo_vars[index].set(i < stop)
        finally:
            self.batch_select = False
        self.dirty()

    def extra_channels(self):
        kind = self.kind.get()
        val = self.object_choices.get(self.object_display.get()) if kind in OBJECT_IDS else None
        key = kind, val
        channels = tuple(self.directory.channel(c) for c in extra_signals(kind, val)
                         if c.key in self.directory.keys) if val is not None or kind not in OBJECT_IDS else ()
        if getattr(self, 'extra_object', None) == key and tuple(c for c, _ in self.extra_vars) == channels:
            return
        self.extra_object = key
        for w in self.extra_box.winfo_children():
            w.destroy()
        self.extra_vars = []
        self.extra_note = ''
        if not channels:
            self.extra_note = f'当前数据源没有可列出的{kind}信号。'
            ttk.Label(self.extra_box, text=self.extra_note, wraplength=305).pack(anchor='w')
        elif kind in ('动子槽', '工位槽'):
            ttk.Label(self.extra_box, text='显示原始记录；空动子槽可能保留旧值。', wraplength=280).pack(anchor='w')
        defaults = 2 if kind in ('动子', '系统') else (4 if kind in ('入口', '出口') else 3)
        saved = self.extra_checks.get(key, {c.key for c in channels[:defaults]})
        self.extra_vars = [(c, tk.BooleanVar(value=c.key in saved)) for c in channels]
        for c, v in self.extra_vars:
            v.trace_add('write', self.extra_changed)
            ttk.Checkbutton(self.extra_box, text=c.label, variable=v).pack(anchor='w')

    def extra_changed(self, *_):
        invisible = set(self.extra_checks.get(self.extra_object, ())) - {c.key for c, _ in self.extra_vars}
        self.extra_checks[self.extra_object] = frozenset(invisible | {c.key for c, v in self.extra_vars if v.get()})
        self.preferences_changed()

    def display_state(self):
        extras = dict(self.extra_checks)
        return {
            'pdo': [v.get() for v in self.pdo_vars],
            'custom': self.custom_mode.get(), 'split': self.var_split.get(),
            'kind': self.kind.get(), 'objects': {k: v.get() for k, v in self.object_ids.items()},
            'extras': [{'kind': kind, 'object': ident, 'checked': sorted(keys)}
                       for (kind, ident), keys in sorted(extras.items())],
            'tabs': [min(self.tabs.index('current'), 1), self.controls.index('current'), 1],
            'inspection_open': self.tabs.select() == str(self.inspection),
            'sashes': self.sash_positions.copy(),
            'event_layout': {'dock': self.event_dock, 'collapsed': self.events_collapsed, 'width': self.event_width},
            **self.editor.display_state(),
        }

    def read_config(self, path=None):
        return config.validate(self.config.read(path), kinds=EXTRA_KINDS, objects=OBJECT_VALUES,
                               pdo_count=len(m.PDO), panel_keys=self.editor.leaves, channels_for=extra_signals)

    def apply_display(self, state):
        was_ready = self.config_ready
        self.config_ready = False
        self.batch_select = True
        try:
            for variable, checked in zip(self.pdo_vars, state['pdo']):
                variable.set(checked)
            self.kind.set(state['kind'])
            for kind, ident in state['objects'].items():
                self.object_ids[kind].set(ident)
            self.extra_checks = {(entry['kind'], entry['object']): frozenset(entry['checked'])
                                 for entry in state['extras']}
            self.extra_object, self.extra_vars = None, []
            self.update_object_selector()
            self.extra_channels()
            # The third legacy tab index is retained in JSON for older versions.
            for book, index in zip((self.tabs, self.controls), state['tabs']):
                book.select(index)
            if state.get('inspection_open'):
                self.tabs.select(self.inspection)
            layout = state.get('event_layout', {})
            self.event_dock, self.events_collapsed, self.event_width = (layout.get('dock', 'bottom'),
                layout.get('collapsed', False), layout.get('width', 350))
            self.position_events()
            self.editor.restore_display(state)
            self.var_split.set(state['split'])
            self.custom_mode.set(state['custom'])
            self.set_split()
            self.toggle_custom()
            self.sash_positions = state['sashes'].copy()
            self.pending_sashes = {i for i, pos in enumerate(self.sash_positions) if pos is not None}
            self.queue_layout()
        finally:
            self.batch_select = False
            self.dirty()
            self.config_ready = was_ready
        self.last_config = self.display_state()

    def initialize_config(self):
        if self.config is None:
            return
        for book in (self.tabs, self.controls):
            book.bind('<<NotebookTabChanged>>', self.queue_config, add='+')
        for i, pane in enumerate((self.trend_content, self.plot_split)):
            pane.bind('<ButtonRelease-1>', lambda _e, i=i, pane=pane: self.save_sash(i, pane), add='+')
            for event in ('<Map>', '<Configure>'):
                pane.bind(event, self.queue_layout, add='+')
        try:
            state = self.read_config()
        except FileNotFoundError:
            pass
        except (OSError, config.ConfigError) as exc:
            self.status.set(f'无法载入显示配置，正在使用默认设置：{exc}')
        else:
            self.apply_display(state)
        self.last_config = self.display_state()
        self.config_ready = True

    def save_sash(self, i, pane):
        if len(pane.panes()) < 2:
            return
        self.pending_sashes.discard(i)
        self.sash_positions[i] = pane.sashpos(0)
        self.queue_config()

    def queue_layout(self, *_):
        if self.pending_sashes and self.layout_handle is None and not self.closed:
            self.layout_handle = self.root.after_idle(self.restore_sashes)

    def restore_sashes(self):
        self.layout_handle = None
        for i, pane in enumerate((self.trend_content, self.plot_split)):
            if (i in self.pending_sashes and len(pane.panes()) > 1 and pane.winfo_ismapped()
                    and min(pane.winfo_width(), pane.winfo_height()) > 1):
                self.pending_sashes.remove(i)
                pane.sashpos(0, self.sash_positions[i])

    def queue_config(self, *_):
        if self.config_ready and self.config_handle is None and not self.closed:
            # Save once per event burst (e.g. a 30-checkbox bulk update).
            self.config_handle = self.root.after_idle(self.write_config)

    def write_config(self):
        self.config_handle = None
        state = self.display_state()
        if state != self.last_config:
            try:
                self.config.save(state)
            except (OSError, ValueError) as exc:
                self.status.set(f'无法保存显示配置：{exc}')
            else:
                self.last_config = state

    def backup_config(self):
        if self.config is None:
            return
        try:
            path = self.config.backup(self.display_state())
        except (OSError, ValueError) as exc:
            messagebox.showerror('备份配置失败', f'无法备份配置：{exc}', parent=self.root)
        else:
            self.status.set(f'配置已备份：{path.name}')

    def restore_config(self):
        if self.config is None:
            return
        path = filedialog.askopenfilename(title='恢复显示配置', initialdir=str(self.config.directory),
                                         filetypes=(('IMTS 配置备份', config.BACKUP_PREFIX + '*.json'),
                                                    ('JSON 配置', '*.json')), parent=self.root)
        if not path:
            return
        try:
            state = self.read_config(Path(path))
            # Keep the UI and existing configuration intact if this write fails.
            self.config.save(state)
        except (OSError, ValueError) as exc:
            messagebox.showerror('恢复配置失败', f'无法恢复配置：{exc}', parent=self.root)
        else:
            self.apply_display(state)
            self.status.set(f'已恢复配置：{Path(path).name}')

    def dropped(self, paths):
        if self.closed:
            return
        if self.busy:
            self.status.set('正在读取或导出，请完成后再拖入日志。')
        elif len(paths) != 1:
            self.status.set('每次请拖入一个日志目录或一个日志文件。')
        else:
            path = Path(paths[0])
            if path.is_dir() or (path.is_file() and re.fullmatch(r'(?:rec|log)_[0-9]+\.txt', path.name, re.I)):
                self.open_path(path)
            else:
                self.status.set('请拖入日志目录、rec_编号.txt 或 log_编号.txt。')

    def choose_folder(self):
        start = self.catalog.path if self.catalog else ROOT
        path = filedialog.askdirectory(initialdir=start if start.is_dir() else start.parent, parent=self.root)
        if path:
            self.open_path(Path(path))

    def choose_file(self):
        start = self.catalog.path if self.catalog else ROOT
        path = filedialog.askopenfilename(initialdir=start if start.is_dir() else start.parent,
                                           filetypes=[('磁驱日志', '*.txt'), ('所有文件', '*.*')], parent=self.root)
        if path:
            self.open_path(Path(path))

    def enable(self, active):
        for w in (self.folder_btn, self.file_btn):
            w.configure(state='normal' if active else 'disabled')
        self.source_combo.configure(state='readonly' if self.catalog and self.scopes else 'disabled')
        self.period_combo.configure(state='readonly' if active and self.catalog else 'disabled')
        data = [p for p in self.catalog.plans if p.segment.status == 'data'] if active and self.catalog else []
        self.total_btn.configure(state='normal' if data else 'disabled')
        self.total_menu.entryconfigure(1, state='normal' if any(p.scan.kind == 'rec' for p in data) else 'disabled')
        self.last_btn.configure(state='normal' if self.view and self.view.blocks and self.view.period_ms is not None else 'disabled')
        ok = active and self.view and self.view.blocks and self.view.channels
        self.save_btn.configure(state='normal' if ok else 'disabled')

    def task(self, text, work, done):
        if self.busy:
            return
        self.busy, self.callback = True, done
        self.status.set(text)
        self.enable(False)
        self.progress.start(12)

        def progress(msg):
            self.messages.put(('status', msg))

        def worker():
            try:
                self.messages.put(('ok', work(progress)))
            except Exception as exc:
                self.messages.put(('error', exc))
        threading.Thread(target=worker, daemon=True).start()

    def poll(self):
        if self.closed:
            return
        try:
            while True:
                code, payload = self.messages.get_nowait()
                if code == 'status':
                    self.status.set(payload)
                    continue
                self.progress.stop()
                callback = self.callback
                self.callback, self.busy, self.exporting = None, False, False
                self.enable(True)
                if code == 'ok':
                    callback(payload)
                else:
                    err = ('文件在扫描后变化；请先复制完整文件，再重新打开。' if isinstance(payload, m.d.SourceChangedError)
                           else '目标 CSV 已存在，不会覆盖。请另取文件名。' if isinstance(payload, FileExistsError)
                           else f'无法完成操作：{payload}')
                    self.status.set(err)
                    messagebox.showerror('操作未完成', err, parent=self.root)
                if self.refresh_pending and not self.busy:
                    self.refresh_pending = False
                    self.request_refresh()
        except queue.Empty:
            pass
        self.poll_handle = self.root.after(60, self.poll)

    def show_period(self):
        cat = self.catalog
        self.period_mode.set(f'{cat.period_ms} ms' if cat and cat.manual_period else '自动')
        if cat:
            label = (f'扫描 {cat.period_ms} ms（{"手动" if cat.manual_period else "自动"}）'
                     if cat.period_ms is not None else '周期未识别（可手选）')
            self.period_text.set(label)

    def choose_period(self, _):
        if not self.catalog or self.busy:
            return
        choice = self.period_mode.get()
        self.show_period()
        if choice == '自定义…':
            period = simpledialog.askinteger('扫描周期', '输入 1–1000 之间的整数毫秒：', parent=self.root,
                                             minvalue=1, maxvalue=1000, initialvalue=self.catalog.period_ms or 4)
            if period is None:
                return
        else:
            period = None if choice == '自动' else int(choice.split()[0])
        self.open_path(self.catalog.path, period_ms=period, keep_source=True)

    def open_path(self, path, *, period_ms=None, keep_source=False):
        source = self.source.get() if keep_source else None
        self.task('正在扫描日志…', lambda progress: m.catalog(path, progress, period_ms=period_ms),
                  lambda cat: self.loaded(cat, source))

    def loaded(self, cat, source=None):
        self.catalog, self.view = cat, None
        self.cache.clear()
        self.trend.set_view(None)
        self.path_text.set(str(cat.path))
        self.show_period()
        good = [p for p in cat.plans if p.segment.status == 'data']
        rec = [p for p in good if p.scan.kind == 'rec']
        rec_rows = sum(p.segment.last - p.segment.first + 1 for p in rec)
        rec_groups = len({p.continuous_id for p in rec})
        snapshot_rows = sum(p.segment.last - p.segment.first + 1 for p in good if p.scan.kind == 'log')
        self.summary.set(f'{len(cat.scans)} 个文件  ·  连续卷 {rec_rows:,} 行 / {rec_groups} 个连续区段'
                         f'  ·  快照 {snapshot_rows:,} 行 / {len(cat.snapshots)} 个有效文件  ·  {len(cat.issues)} 条诊断')
        self.scopes = {}
        if rec:
            self.scopes['连续卷 · 全部'] = m.Scope('rec')
        for f in cat.snapshots:
            self.scopes[f'快照 · {f}'] = m.Scope('snap', f)
        for f in sorted({p.scan.path.name for p in rec}, key=lambda x: int(x[4:-4])):
            self.scopes[f'连续卷 · {f}'] = m.Scope('rec', f)
        self.source_combo.configure(values=tuple(self.scopes))
        self.inspection.update_sources()
        self.source.set(source if source in self.scopes else next(iter(self.scopes), '无有效采样'))
        self.plan_index.clear()
        for t in (self.seg_table, self.issue_table):
            t.delete(*t.get_children())
        for p in cat.plans:
            s = p.segment
            label = '占位' if s.status != 'data' else ('快照' if p.scan.kind == 'log' else '连续卷')
            i = self.seg_table.insert('', 'end', values=(p.scan.path.name, label, f'{s.first}–{s.last}', s.last-s.first+1,
                                      m.d.format_dt(s.dt_first), m.d.format_dt(s.dt_last),
                                      '' if s.status != 'data' else f'{s.seq_first}–{s.seq_last}', p.continuous_id))
            self.plan_index[i] = p
        for issue in cat.issues:
            rows = str(issue.first_row) if issue.last_row == issue.first_row else f'{issue.first_row}–{issue.last_row}'
            self.issue_table.insert('', 'end', values=(ISSUES.get(issue.code, issue.code), issue.source_file, rows, reason(issue)))
        self.status.set('扫描完成。可双击索引打开对应文件，或切换到趋势。' if good else '未找到有效采样，请检查诊断。')
        self.enable(True)
        self.refresh_directory(self.scopes.get(self.source.get()))
        if good:
            if cat.path.is_file():
                self.tabs.select(self.trends)
            self.request_refresh()

    def open_segment(self, _):
        ids = self.seg_table.selection()
        if ids and not self.busy:
            p = self.plan_index[ids[0]]
            key = ('快照' if p.scan.kind == 'log' else '连续卷') + ' · ' + p.scan.path.name
            if key in self.scopes:
                self.source.set(key)
                self.tabs.select(self.trends)
                self.request_refresh()

    def refresh_directory(self, scope):
        key = id(self.catalog), scope
        if key == self.directory_scope:
            return
        self.directory_scope = key
        self.directory = self.catalog.directory(scope) if scope is not None else m.VariableDirectory()
        self.show_pdo_directory()
        self.update_object_selector()
        self.extra_channels()
        self.editor.set_directory(self.directory)
        if self.custom_mode.get():
            self.trend.set_panels(self.editor.rendered(), int(self.editor.page_size.get()))

    def refresh(self):
        self.refresh_handle = None
        custom = self.custom_mode.get()
        extra = not custom and self.controls.select() == str(self.extra_panel)
        if not self.catalog or self.source.get() not in self.scopes:
            return
        if self.busy:
            self.refresh_pending = True
            return
        scope = self.scopes[self.source.get()]
        self.refresh_pending = False
        if self.tabs.select() == str(self.inspection):
            self.inspection.refresh(self.catalog, scope)
            return
        self.refresh_directory(scope)
        if custom:
            all_channels = selected = self.editor.channels()
        elif extra:
            all_channels = tuple(c for c, _ in self.extra_vars)
            selected = tuple(c for c, v in self.extra_vars if v.get())
        else:
            all_channels = tuple(c for c in m.PDO if c.key in self.directory.keys)
            selected = tuple(c for c, v in zip(m.PDO, self.pdo_vars) if v.get() and c.key in self.directory.keys)
        if not selected:
            self.ready(m.View(scope, (), (), self.catalog.period_ms))
            return
        if self.view is not None and self.view.scope == scope and self.view.channels == selected:
            return
        key = scope, all_channels
        hit_key = key
        if key not in self.cache:
            required = set(all_channels)
            hit_key = next((k for k in reversed(self.cache) if k[0] == scope and required.issubset(k[1])), key)
        cached = self.cache.get(hit_key)
        if cached:
            self.cache.move_to_end(hit_key)
            cache = cached[0]
            mapping = {c: i for i, c in enumerate(cache.channels)}
            index = [mapping[c] for c in selected]
            blocks = tuple(replace(b, values=tuple(b.values[i] for i in index),
                                   previews=tuple(b.previews[i] for i in index) if b.previews else ())
                           for b in cache.blocks)
            self.ready(replace(cache, channels=selected, blocks=blocks))
            return
        cat = self.catalog
        self.plot_note.set('正在读取所选数据… 读取完成后自动刷新。')

        def done(v):
            size = sum(len(arr) * arr.itemsize for b in v.blocks for arr in (*b.values, b.seconds, b.millis))
            size += sum(p.nbytes for b in v.blocks for p in b.previews if p is not None)
            self.cache[key] = v, size
            # Account for packed arrays, preserving at least the active data set.
            while len(self.cache) > 1 and (len(self.cache) > 8 or sum(v[1] for v in self.cache.values()) > 160 * 1024**2):
                self.cache.popitem(last=False)
            self.request_refresh()
        self.task('正在读取趋势数据…', lambda progress: m.build_view(cat, scope, all_channels, progress), done)

    def ready(self, view):
        keep = bool(self.view and self.view.scope == view.scope and self.view.blocks and view.blocks)
        self.view = view
        self.trend.set_view(view, preserve=keep)
        self.clear_events()
        if not view.channels:
            extra = self.controls.select() == str(self.extra_panel)
            note = self.extra_note if extra and self.extra_note else '请勾选要显示的信号。'
        elif view.scope.kind == 'snap':
            count = sum(p.scan.path.name == view.scope.file and p.segment.status == 'data' for p in self.catalog.plans)
            note = f'快照末行为 0；{view.count:,} 行，{len(view.channels)} 路。末行是分析参考，不证明报警原因。'
            if count > 1:
                note += ' 文件有断点；仅展示与末行连续的一段，其他段见总览。'
        else:
            note = f'{view.count:,} 行 · {len(view.channels)} 路 · {len({b.group for b in view.blocks})} 个连续区段。'
        self.plot_note.set(note)
        self.status.set(note)
        self.enable(True)

    def toggle_custom(self):
        if self.custom_mode.get():
            # Keep the original left pane (and sash position). The editor's
            # requested width must not resize it when the variable tree opens.
            self.default_controls.configure(width=self.controls.winfo_reqwidth())
            self.default_controls.pack_propagate(False)
            self.controls.pack_forget()
            self.legend_box.pack_forget()
            self.editor.pack(fill='both', expand=True)
            self.split_check.state(['disabled'])
        else:
            self.editor.pack_forget()
            self.controls.pack(fill='both', expand=True)
            self.legend_box.pack(side='bottom', before=self.controls, fill='x', pady=(5, 0))
            self.default_controls.pack_propagate(True)
            self.split_check.state(['!disabled'])
        self.apply_custom()

    def apply_custom(self):
        self.trend.set_panels(self.editor.rendered() if self.custom_mode.get() else None, int(self.editor.page_size.get()))
        self.show_hit(self.trend.marker)
        self.preferences_changed()

    def set_split(self):
        self.trend.split = self.var_split.get()
        self.trend.redraw()
        self.queue_config()

    def on_range(self):
        if self.event_index:
            self.event_note.set('图窗已移动。如需当前区间结果，请重新查找。')

    def last_second(self):
        if self.view and self.view.blocks and self.view.period_ms is not None:
            end = self.view.bounds[1]
            self.trend.xrange(end - 1000, end)

    def show_hit(self, hit):
        channels = self.view.channels if self.view else ()
        self.value_channels = channels
        location = ('', '采样位置', '—', '拖动 ▼ 查值')
        clock = ('', 'PLC 时间', '—', '← / → 微调')
        if hit:
            location = ('', '采样位置', hit.file, f'第 {hit.row:,} 行 · nSeq={hit.seq}')
            clock = ('', 'PLC 时间', m.d.format_dt(hit.seconds), f'nMs={hit.ms_raw} · {hit.group}')
            self.hit_text.set(f'{hit.file} · 第 {hit.row:,} 行 · nSeq={hit.seq} · PLC 秒时间 {m.d.format_dt(hit.seconds)}'
                              f' · nMs 原值 {hit.ms_raw} · {hit.group}')
        elif self.trend.ruler_x is not None and self.view:
            x = time_label(self.view.scope.kind, self.trend.ruler_x, True, self.view.period_ms)
            location = ('', '采样位置', x, '无原始采样（不插值）')
            self.hit_text.set(f'{x} · 标尺处没有原始采样（可能位于断档），不插值。')
        else:
            self.hit_text.set('拖动 ▼ 查值；在图中按 ← / → 微调。')
        values = {}
        for i, ch in enumerate(channels):
            raw = (m.number(hit.values[i]) or '该样本未采到') if hit else '—'
            if hit and ch.field in ('nSysErrorCode', 'nDriveErrorCode') and raw.isdecimal():
                raw = f'{raw} (0x{int(raw):08X})'
            values[ch.key] = raw
        if self.custom_mode.get():
            self.editor.set_ruler_values(values)
            return
        if self.legend_signature != channels:
            self.legend_signature = channels
            self.value_rows = []
            self.value_table.delete(*self.value_table.get_children())
            for i, ch in enumerate(channels):
                tag = f'color{i}'
                self.value_table.tag_configure(tag, foreground=color(ch, i))
                self.value_rows.append(self.value_table.insert('', 'end', tags=(tag,),
                                       values=('━━', ch.label, ch.field, '—')))
            self.value_table.insert('', 'end', iid='sample-location')
            self.value_table.insert('', 'end', iid='sample-time')
        self.value_table.item('sample-location', values=location)
        self.value_table.item('sample-time', values=clock)
        for ch, iid in zip(channels, self.value_rows):
            self.value_table.set(iid, '3', values[ch.key])

    def clear_events(self):
        self.event_index.clear()
        self.event_table.delete(*self.event_table.get_children())
        self.event_note.set('仅查当前图窗内已显示的非 PDO 曲线。')

    def find_events(self):
        view = self.view
        if self.busy or not view:
            return
        lo, hi = self.trend.lo, self.trend.hi

        def done(data):
            self.clear_events()
            result, total = data
            for ev in result:
                hit = ev.hit
                row = self.event_table.insert('', 'end', values=(time_label(view.scope.kind, hit.x, True, view.period_ms), ev.channel.label,
                                  f'{m.number(ev.previous)} → {m.number(ev.value)}', f'{ev.samples} 行',
                                  f'{hit.file} : {hit.row}', hit.seq))
                self.event_index[row] = ev
            self.event_note.set(f'{total:,} 次变化' + (f'，显示 {len(result):,} 条' if len(result) < total else '')
                                + '；保持行数仅计已采的连续窗口。')
            self.status.set('信号查询完成。单击一条变化可定位曲线。')
        self.task('正在查找图窗内信号变化…', lambda _: m.events(view, lo, hi, include_continuous=True), done)

    def event_selected(self, _):
        rows = self.event_table.selection()
        if rows and rows[0] in self.event_index:
            hit = self.event_index[rows[0]].hit
            self.trend.highlight(hit, focus=True)
            self.status.set(self.hit_text.get())

    def save_total_selected(self):
        if not self.catalog or self.busy:
            return
        overview = self.tabs.select() == str(self.overview)
        if overview:
            selection = self.seg_table.selection()
            plan = self.plan_index.get(selection[0]) if selection else None
            if plan and plan.segment.status == 'data':
                self.save_total(plan.id, f'{plan.scan.path.stem}_片段{plan.id}_总数据.csv')
                return
        else:
            scope = self.scopes.get(self.source.get())
            if scope and scope.file:
                candidates = [p for p in self.catalog.plans if p.scan.path.name == scope.file and p.segment.status == 'data']
                if len(candidates) == 1:
                    plan = candidates[0]
                    self.save_total(plan.id, f'{plan.scan.path.stem}_片段{plan.id}_总数据.csv')
                    return
        self.tabs.select(self.overview)
        self.status.set('请在日志总览选择一条有效文件片段，再点「所选单段」。')

    def save_total_continuous(self):
        if self.catalog and not self.busy:
            self.save_total(None, '连续卷_总数据.csv')

    def save_total(self, segment_id, filename):
        cat = self.catalog
        path = filedialog.asksaveasfilename(parent=self.root, defaultextension='.csv', initialfile=filename,
                                             filetypes=[('CSV 表格', '*.csv')])
        if not path:
            return
        self.exporting = True
        self.task('正在写入总 CSV…', lambda progress: m.write_total_csv(Path(path), cat, segment_id, progress),
                  lambda n: self.status.set(f'总 CSV 已导出 {n:,} 行：{path}'))

    def save(self):
        self.save_view(self.view, self.trend)

    def save_view(self, view, trend):
        if not view or not view.channels or not view.blocks or self.busy:
            return
        path = filedialog.asksaveasfilename(parent=self.root, defaultextension='.csv',
                 initialfile='趋势_筛选结果.csv', filetypes=[('CSV 表格', '*.csv')])
        if not path:
            return
        if Path(path).exists():
            messagebox.showerror('不会覆盖已有文件', '请使用新的 CSV 文件名。', parent=self.root)
            return
        lo, hi = trend.lo, trend.hi
        self.exporting = True
        self.task('正在写入图窗内原始样本…', lambda _: m.write_csv(Path(path), view, lo, hi),
                  lambda n: self.status.set(f'已导出 {n:,} 行：{path}'))

    def close(self, destroy=True):
        if self.exporting:
            self.status.set('导出正在进行，请等写入完成后再关闭。')
            return
        if self.config_handle is not None:
            self.root.after_cancel(self.config_handle)
            self.write_config()
        if self.layout_handle is not None:
            self.root.after_cancel(self.layout_handle)
            self.layout_handle = None
        self.closed = True
        if self.file_drop is not None:
            self.file_drop.close()
        if self.event_resize_handle is not None:
            self.root.after_cancel(self.event_resize_handle)
            self.event_resize_handle = None
        self.progress.stop()
        self.trend.stop_panel_drag()
        self.inspection.trend.stop_panel_drag()
        self.root.after_cancel(self.poll_handle)
        if self.refresh_handle is not None:
            self.root.after_cancel(self.refresh_handle)
        for chart in (self.trend, self.inspection.trend):
            if chart.pending is not None:
                chart.after_cancel(chart.pending)
        if destroy:
            self.root.destroy()


def launch_options(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--safe', action='store_true', help='不读取或写入显示配置')
    parser.add_argument('--diagnostic', action='store_true', help='记录启动阶段')
    parser.add_argument('path', nargs='?', type=lambda value: Path(value) if value else None)
    return parser.parse_args(argv)


def startup_logger(enabled):
    raw_path = os.environ.get('IMTS_STARTUP_LOG') if enabled else None
    if raw_path:
        path = Path(raw_path)
    elif enabled:
        directory = Path(os.environ.get('LOCALAPPDATA') or Path.home()) / 'IMTS' / 'Diagnostics'
        path = directory / f'Startup-{datetime.now():%Y%m%d-%H%M%S}-{os.getpid()}.log'
    else:
        return lambda _message: None

    def record(message):
        try:
            path.parent.mkdir(parents=True, exist_ok=True)
            with path.open('a', encoding='utf-8') as f:
                f.write(f'{datetime.now().isoformat(timespec="milliseconds")} python: {message}\n')
        except OSError:
            pass  # Diagnostics must never prevent the application from launching.
    return record


def main(argv=None, *, config_dir=None, version=None):
    global ROOT
    opts = launch_options(argv)
    config_dir = Path(config_dir) if config_dir is not None else ROOT
    record = startup_logger(opts.diagnostic)
    root = None
    try:
        record(f'entry; Python {sys.version.split()[0]}; safe={opts.safe}')
        root = tk.Tk()
        record(f'Tk created; Tcl/Tk {root.tk.call("info", "patchlevel")}')
        if opts.diagnostic:
            default_report = root.report_callback_exception

            def report_exception(kind, error, trace):
                record(''.join(traceback.format_exception(kind, error, trace)))
                default_report(kind, error, trace)

            root.report_callback_exception = report_exception
        app = Analyzer(root, config_dir=config_dir, safe_mode=opts.safe)
        if version:
            # The icon was loaded from the private runtime; browse from the EXE now.
            ROOT = config_dir
            root.title(root.title() + f' V{version}')
        if root.tk.call('tk', 'windowingsystem') == 'win32':
            try:
                if __package__:
                    from .viewer_windows import FileDrop
                else:
                    from viewer_windows import FileDrop
                app.file_drop = FileDrop(root, app.dropped)
                record('Explorer drop registered')
            except OSError as exc:
                record(f'Explorer drop unavailable: {exc}')
        path = opts.path
        if version and not opts.safe and path is None and (config_dir / 'lognew0154').is_dir():
            path = config_dir / 'lognew0154'
        if path is not None:
            root.after(50, lambda: app.open_path(path))
        root.update_idletasks()
        if root.winfo_ismapped():
            record('main window ready')
        root.mainloop()
        record('main loop ended')
    except Exception:
        record(traceback.format_exc())
        if root is not None:
            root.destroy()
        raise


if __name__ == '__main__':
    main()
