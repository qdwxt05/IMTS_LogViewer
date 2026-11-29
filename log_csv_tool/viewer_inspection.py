"""Independent category inventory and trend (manual plot config is read-only here)."""
from __future__ import annotations

from dataclasses import dataclass, replace
import math
import tkinter as tk
from tkinter import ttk

if __package__:
    from . import viewer_model as m
    from .viewer_chart import Trend, color
else:
    import viewer_model as m
    from viewer_chart import Trend, color

CATEGORIES = ('线体 1 PDO', '线体 2 PDO', '动子', '工位', '入口', '出口', '线体与通讯', '系统')


@dataclass(frozen=True)
class Section:
    name: str
    channels: tuple[m.Channel, ...]
    observed: bool = False


def sections(category, directory, configured=()):
    if category in CATEGORIES[:2]:
        bank = CATEGORIES.index(category)
        return (Section(category, m.PDO[bank*30:(bank+1)*30]),)
    if category in CATEGORIES[6:]:
        return (Section(category, m.AUXILIARY if category == '线体与通讯' else m.SYSTEM),)
    groups = []
    if category in ('动子', '工位'):
        kind = 'mover' if category == '动子' else 'station'
        ids = {i for k, i in directory.observed_devices if k == kind}
        configured_ids = {c.selector[1] for c in configured if c.selector and c.selector[0] == kind}
        for ident in sorted(ids | configured_ids):
            channels = m.device_channels(kind, ident)
            if (kind, ident) == ('station', 0):
                channels = tuple(replace(c, require_payload=True) for c in channels)
            groups.append(Section(f'{category} ID {ident}', channels, ident in ids))
        raw = tuple(ch for bank in range(2) for slot in range(8) for ch in m.raw_slot_channels(kind, bank, slot))
    else:
        entry = category == '入口'
        kind = 'enter' if entry else 'exit'
        observations = directory.observed_io[:3] if entry else directory.observed_io[3:]
        for ident in sorted(set().union(*observations)):
            name = f'{category} ID {ident}'
            slots = [i for i, ids in enumerate(observations) if ident in ids]
            channels = []
            for i in slots:
                prefix = ('entry' if entry else 'exit') + str(i)
                label = f'{name} · 槽 {i}' if len(slots) > 1 else name
                for raw_channel in m.io_channels(kind, i):
                    channels.append(replace(raw_channel, key=f'{prefix[:-1]}:{ident}:{i}:{raw_channel.field}',
                                            label=f'{label} · {raw_channel.label.partition(" · ")[2]}',
                                            selector=(prefix, ident), require_payload=ident == 0))
            groups.append(Section(name, tuple(channels), True))
        raw = tuple(replace(c, label=c.label.replace(category + ' ', category + '槽 ', 1))
                    for i in range(3) for c in m.io_channels(kind, i))
    return (*groups, Section('原始槽位', raw))


def initial_keys(category, groups):
    if category in CATEGORIES[:2]:
        return {c.key for c in groups[0].channels[:4]}
    active = next((g for g in groups if g.observed), groups[-1])
    return {c.key for c in active.channels}


def coverage(view):
    states = [0] * len(view.channels)
    for block in view.blocks:
        for i, values in enumerate(block.values):
            if states[i] == 2:
                continue
            if isinstance(values, m.ConstantTrace):
                values = (values.value,)
            for value in values:
                if math.isfinite(value):
                    states[i] = 1
                    if value != 0:
                        states[i] = 2
                        break
    names = ('无有效数据', '全零', '有数据')
    return tuple(names[state] for state in states)


def read_category(catalog, scope, groups, progress):
    view = m.build_view(catalog, scope, [c for group in groups for c in group.channels], progress, compact=True)
    return view, coverage(view)


def visible_view(view, checked):
    indices = [i for i, c in enumerate(view.channels) if c.key in checked]
    return replace(view, channels=tuple(view.channels[i] for i in indices),
                   blocks=tuple(replace(b, values=tuple(b.values[i] for i in indices), previews=())
                                for b in view.blocks))


class Inspection(ttk.Frame):
    def __init__(self, master, analyzer):
        super().__init__(master, padding=8)
        self.app = analyzer
        self.category = tk.StringVar(self, CATEGORIES[0])
        self.note = tk.StringVar(self, '请先打开日志。')
        self.view = self.request = None
        self.checks = {}
        self.expanded = {}
        self.checked = set()
        self.groups = {}
        bar = ttk.Frame(self)
        bar.pack(fill='x', pady=(0, 6))
        ttk.Label(bar, text='数据源').pack(side='left')
        self.source = ttk.Combobox(bar, textvariable=analyzer.source, state='disabled', width=24)
        self.source.pack(side='left', padx=(5, 12))
        ttk.Label(bar, text='类别').pack(side='left')
        ttk.Combobox(bar, textvariable=self.category, state='readonly', width=14,
                     values=CATEGORIES).pack(side='left', padx=(5, 12))
        for label, callback in (('＋ 放大', lambda: self.trend.zoom(.5)), ('－ 缩小', lambda: self.trend.zoom(2)),
                                ('全范围', lambda: self.trend.reset())):
            ttk.Button(bar, text=label, width=8, command=callback).pack(side='left', padx=(0, 3))
        ttk.Button(bar, text='末段 1 秒', width=9, command=self.tail).pack(side='left', padx=(0, 3))
        self.export = ttk.Button(bar, text='导出当前图窗 CSV', command=self.save, state='disabled')
        self.export.pack(side='right')
        split = ttk.Panedwindow(self, orient='horizontal')
        split.pack(fill='both', expand=True)
        left, right = ttk.Frame(split, width=435), ttk.Frame(split)
        split.add(left, weight=0)
        split.add(right, weight=1)
        self.tree = ttk.Treeview(left, columns=('state', 'value'), selectmode='browse')
        self.tree.heading('#0', text='设备组 / 变量（点复选框勾选）')
        self.tree.heading('state', text='数据状态')
        self.tree.heading('value', text='标尺值')
        self.tree.column('#0', width=255, minwidth=130)
        self.tree.column('state', width=77, minwidth=65, stretch=False)
        self.tree.column('value', width=105, minwidth=65, stretch=False)
        vbar = ttk.Scrollbar(left, command=self.tree.yview)
        hbar = ttk.Scrollbar(left, orient='horizontal', command=self.tree.xview)
        self.tree.configure(yscrollcommand=vbar.set, xscrollcommand=hbar.set)
        vbar.pack(side='right', fill='y')
        hbar.pack(side='bottom', fill='x')
        self.tree.pack(fill='both', expand=True)
        self.tree.bind('<Button-1>', self.click)
        self.tree.bind('<space>', self.space)
        self.trend = Trend(right, self.show_hit, lambda: None)
        self.trend.pack(fill='both', expand=True)
        ttk.Label(right, textvariable=self.note).pack(fill='x', pady=(5, 0))
        self.category.trace_add('write', analyzer.request_refresh)

    def update_sources(self):
        self.source.configure(values=tuple(self.app.scopes), state='readonly' if self.app.scopes else 'disabled')
        self.checks.clear()
        self.expanded.clear()
        self.request = None
        self.clear()

    def clear(self):
        self.view = None
        self.groups = {}
        self.checked = set()
        self.tree.delete(*self.tree.get_children())
        self.trend.set_panels(None)
        self.trend.set_view(None)
        self.export.configure(state='disabled')

    def refresh(self, catalog, scope):
        request = catalog, scope, self.category.get()
        if self.request == request:
            return
        if self.request:
            old_key = self.request[1:]
            self.expanded[old_key] = tuple(g for g in self.groups if self.tree.item(g, 'open'))
        self.request = request
        self.clear()
        if scope is None:
            self.note.set('当前没有有效日志数据源。')
            return
        category = request[2]
        configured = (c for panel in self.app.editor.panels for c in panel.channels.values())
        groups = sections(category, catalog.directory(scope), configured)
        # Make an immutable selection snapshot before dispatching the decoder.
        defaults = initial_keys(category, groups)
        state = self.checks.setdefault(request[1:], {})
        self.checked = {c.key for group in groups for c in group.channels if state.get(c.key, c.key in defaults)}
        opened = self.expanded.get(request[1:])
        for i, group in enumerate(groups):
            key = f'inspection-group:{i}'
            self.groups[key] = tuple(c.key for c in group.channels)
            self.tree.insert('', 'end', iid=key, text=group.name,
                             open=key in opened if opened is not None else any(k in self.checked for k in self.groups[key]))
            for ch in group.channels:
                text = ch.label.removeprefix(group.name + ' · ')
                self.tree.insert(key, 'end', iid=ch.key, text=text, values=('读取中', '—'))
        self.update_checks()
        self.note.set('正在读取分类变量…')

        def done(result):
            if request != (self.app.catalog, self.app.scopes.get(self.app.source.get()), self.category.get()):
                self.request = None
                self.app.request_refresh()
                return
            if isinstance(result, Exception):
                self.request = None
                self.note.set(f'读取分类失败：{result}')
                self.app.status.set(self.note.get())
                for group in groups:
                    for ch in group.channels:
                        self.tree.set(ch.key, 'state', '读取失败')
                return
            self.view, states = result
            for ch, data_state in zip(self.view.channels, states):
                self.tree.set(ch.key, 'state', data_state)
            self.render()
            self.trend.set_view(self.view)
            self.app.status.set(f'分类读取完成：{category} · {len(states)} 路。')

        def work(progress):
            try:
                return read_category(catalog, scope, groups, progress)
            except (ValueError, OSError) as exc:
                return exc

        self.app.task('正在读取分类数据…', work, done)

    def update_checks(self):
        images = self.app.editor.check_images
        for group, keys in self.groups.items():
            count = sum(key in self.checked for key in keys)
            self.tree.item(group, image=images[None if 0 < count < len(keys) else bool(count)])
            for key in keys:
                self.tree.item(key, image=images[key in self.checked])

    def toggle(self, key):
        if not key or self.request is None or not self.tree.exists(key):
            return
        keys = self.groups.get(key, (key,))
        value = not all(k in self.checked for k in keys)
        for k in keys:
            self.checks[self.request[1:]][k] = value
        if value:
            self.checked.update(keys)
        else:
            self.checked.difference_update(keys)
        self.update_checks()
        self.render()

    def click(self, event):
        key = self.tree.identify_row(event.y)
        if key and self.tree.identify_element(event.x, event.y).endswith('image'):
            self.tree.focus(key)
            self.tree.focus_set()
            self.toggle(key)
            return 'break'

    def space(self, _event):
        self.toggle(self.tree.focus())
        return 'break'

    def render(self):
        if self.view is None:
            return
        colors = tuple((ch.key, color(ch, i)) for i, ch in enumerate(self.view.channels) if ch.key in self.checked)
        self.trend.set_panels(((None, self.category.get(), colors),), 1)
        self.export.configure(state='normal' if colors and self.view.count else 'disabled')

    def show_hit(self, hit):
        if self.view is None:
            return
        self.note.set(f'{hit.file} · 第 {hit.row:,} 行 · nSeq={hit.seq}' if hit else '标尺处没有原始采样。')
        for i, channel in enumerate(self.view.channels):
            self.tree.set(channel.key, 'value', (m.number(hit.values[i]) or '—') if hit else '—')

    def tail(self):
        if self.view and self.view.period_ms and self.view.blocks:
            end = self.view.bounds[1]
            self.trend.xrange(end - 1000, end)

    def save(self):
        if self.view and self.checked:
            self.app.save_view(visible_view(self.view, self.checked), self.trend)
