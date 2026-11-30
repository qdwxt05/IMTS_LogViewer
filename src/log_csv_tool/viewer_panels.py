"""Variable picker and editable custom chart groups for the desktop viewer."""
from __future__ import annotations

import tkinter as tk
from dataclasses import dataclass, field
from tkinter import colorchooser, ttk

if __package__:
    from . import viewer_model as m
    from .viewer_chart import color
else:
    import viewer_model as m
    from viewer_chart import color


@dataclass
class Panel:
    id: int
    name: str
    shown: bool = True
    channels: dict[str, m.Channel] = field(default_factory=dict)
    colors: dict[str, str] = field(default_factory=dict)
    hidden_channels: set[str] = field(default_factory=set)

    def visible_keys(self):
        return (key for key in self.channels if key not in self.hidden_channels)


class PanelEditor(ttk.Frame):
    def __init__(self, parent, on_change, on_preferences=lambda *_: None, *, sample_text=None):
        super().__init__(parent)
        self.on_change = on_change
        self.on_preferences = on_preferences
        self.panels = [Panel(1, '分图 1')]
        self.next_id = 2
        self.active_id = 1
        self.leaves: dict[str, m.Channel] = {}
        self.group_leaves: dict[str, tuple[str, ...]] = {}
        self.checked: set[str] = set()
        self.directory = None
        self.check_states: dict[str, bool | None] = {}
        self.check_images = {state: self.checkbox_image(state) for state in (False, True, None)}
        self.page_size = tk.StringVar(self, '2')
        self.page_size.trace_add('write', on_preferences)
        self.rename_entry = None
        self.member_drag = None
        self.color_squares = {}
        self.swatches_pending = None
        self.ruler_values = {}
        self.note = tk.StringVar(self, '勾选信号或整组，再添加到选中图。')

        picker = ttk.Frame(self)
        picker.pack(fill='x', pady=(0, 3))
        self.picker_button = ttk.Button(picker, text='▸ 选择变量', command=self.toggle_picker)
        self.picker_button.pack(side='left', padx=(0, 5))
        ttk.Button(picker, text='添加到选中图', command=self.add_selected).pack(side='left')
        note = ttk.Label(self, textvariable=self.note)
        note.pack(fill='x', pady=(0, 4))
        note.bind('<Configure>', lambda event: note.configure(wraplength=max(1, event.width - 4)))
        self.picker_body = ttk.Frame(self)
        self.query = tk.StringVar(self)
        self.category_filter = tk.StringVar(self, '全部类别')
        filters = ttk.Frame(self.picker_body)
        filters.pack(fill='x')
        ttk.Entry(filters, textvariable=self.query, width=14).pack(side='left', fill='x', expand=True)
        categories = self.categories = ttk.Combobox(filters, textvariable=self.category_filter, state='readonly', width=10)
        categories.pack(side='right', padx=(3, 0))
        bulk = ttk.Frame(self.picker_body)
        bulk.pack(fill='x', pady=(3, 1))
        ttk.Button(bulk, text='添加筛选结果', command=self.add_results).pack(side='left', padx=(0, 3))
        ttk.Button(bulk, text='整类添加', command=self.add_category).pack(side='left')
        self.tree = ttk.Treeview(self.picker_body, columns=('field',), height=7, selectmode='none')
        self.tree.heading('#0', text='变量类别 / 编号 / 信号')
        self.tree.heading('field', text='PLC 字段')
        self.tree.column('#0', width=171, minwidth=140)
        self.tree.column('field', width=116, minwidth=95)
        scroll = ttk.Scrollbar(self.picker_body, orient='vertical', command=self.tree.yview)
        scroll.pack(side='right', fill='y')
        horizontal = ttk.Scrollbar(self.picker_body, orient='horizontal', command=self.tree.xview)
        horizontal.pack(side='bottom', fill='x')
        self.tree.configure(yscrollcommand=scroll.set, xscrollcommand=horizontal.set)
        self.tree.pack(fill='both', expand=True)
        self.tree.bind('<Button-1>', self.pick_click)
        self.tree.bind('<space>', self.pick_space)
        self.tree.bind('<Double-Button-1>', self.pick_double)
        self.tree.bind('<Return>', self.pick_return)
        self.build_tree()
        self.category_ids = {self.picker_labels[key]: key for key in self.tree.get_children()}
        self.categories.configure(values=('全部类别', *self.category_ids))
        self.query.trace_add('write', self.filter_tree)
        self.category_filter.trace_add('write', self.filter_tree)

        self.editor_box = ttk.Labelframe(self, text='自定义分图', padding=(5, 2))
        self.editor_box.pack(fill='both', expand=True, pady=(0, 4))
        row = ttk.Frame(self.editor_box)
        row.pack(fill='x')
        ttk.Button(row, text='新增图', width=7, command=self.new_panel).pack(side='left', padx=(0, 8))
        ttk.Label(row, text='同屏图数').pack(side='left', padx=(0, 2))
        pages = ttk.Combobox(row, state='readonly', values=tuple(range(1, 13)), textvariable=self.page_size, width=3)
        pages.pack(side='left')
        pages.bind('<<ComboboxSelected>>', lambda _: self.on_change())
        ttk.Label(self.editor_box, text='Delete 删除 · 拖标题排序 · 再点标题改名').pack(anchor='w', pady=(3, 0))

        self.sample_label = ttk.Label(self.editor_box, textvariable=sample_text, anchor='w', justify='left', wraplength=300)
        self.sample_label.pack(side='bottom', fill='x', pady=(4, 0))
        self.sample_label.bind('<Configure>', lambda event: self.sample_label.configure(wraplength=max(100, event.width)))
        series = ttk.Frame(self.editor_box)
        series.pack(fill='both', expand=True, pady=(3, 0))
        self.members = ttk.Treeview(series, columns=('value', 'color'), height=2, selectmode='extended')
        self.members.heading('#0', text='曲线')
        self.members.column('#0', width=194, minwidth=135)
        self.members.heading('value', text='值')
        self.members.column('value', width=110, minwidth=65, stretch=False)
        self.members.heading('color', text='颜色')
        self.members.column('color', width=42, minwidth=42, stretch=False)
        ms = ttk.Scrollbar(series, orient='vertical', command=self.members.yview)
        ms.pack(side='right', fill='y')
        mh = ttk.Scrollbar(series, orient='horizontal', command=self.members.xview)
        mh.pack(side='bottom', fill='x')
        self.members.configure(yscrollcommand=lambda *args: self.member_scroll(ms, *args),
                               xscrollcommand=lambda *args: self.member_scroll(mh, *args))
        self.members.pack(fill='both', expand=True)
        self.members.bind('<Button-1>', self.member_click)
        self.members.bind('<Double-Button-1>', self.member_click)
        self.members.bind('<B1-Motion>', self.member_motion)
        self.members.bind('<ButtonRelease-1>', self.member_release)
        self.members.bind('<Delete>', self.delete_key)
        self.members.bind('<F2>', self.rename_key)
        for event in ('<Configure>', '<Map>', '<<TreeviewOpen>>', '<<TreeviewClose>>'):
            self.members.bind(event, self.queue_swatches)
        for event in ('<<TreeviewOpen>>', '<<TreeviewClose>>'):
            self.members.bind(event, on_preferences, add='+')
        self.members.bind('<space>', self.member_space)
        self.members.bind('<<TreeviewSelect>>', self.member_select)
        self.refresh_editor()
        self.select(self.active_id)

    def checkbox_image(self, state):
        image = tk.PhotoImage(master=self, width=17, height=15)
        image.put('#526b82' if state is False else '#215f9c', to=(1, 1, 14, 14))
        if state is False:
            image.put('white', to=(2, 2, 13, 13))
        elif state is None:
            image.put('white', to=(4, 7, 11, 9))
        else:
            for x, y in ((4, 7), (5, 8), (6, 9), (7, 8), (8, 7), (9, 6), (10, 5)):
                image.put('white', to=(x, y, x + 1, y + 2))
        return image

    def build_tree(self):
        def branch(parent, id, text, channels=()):
            self.tree.insert(parent, 'end', iid=id, text=text, image=self.check_images[False])
            for ch in channels:
                self.leaves[ch.key] = ch
                self.tree.insert(id, 'end', iid=ch.key, text=ch.label, values=(ch.field,), image=self.check_images[False])
            return id
        pdo = branch('', 'group:pdo', 'PDO 位置')
        for i in range(2):
            branch(pdo, f'group:pdo:{i}', f'线体 {i+1} · PDO 位置', m.PDO[i*30:(i+1)*30])
        for key, label, numbers, read in (
            ('enter', '入口', range(3), lambda i: m.io_channels('enter', i)),
            ('exit', '出口', range(3), lambda i: m.io_channels('exit', i)),
            ('mover', '动子', range(1, 129), m.mover_channels),
            ('station', '工位', range(64), m.station_channels),
        ):
            group = branch('', f'group:{key}', label)
            for i in numbers:
                branch(group, f'group:{key}:{i}', f'{label} {i}', read(i))
        branch('', 'group:system', '系统', m.SYSTEM)
        branch('', 'group:aux', '线体与通讯', m.AUXILIARY)
        raw = branch('', 'group:raw', '原始槽位（按记录位置）')
        for bank in range(2):
            line = branch(raw, f'group:raw:{bank}', f'线体 {bank + 1}')
            for kind, label in (('mover', '动子槽'), ('station', '工位槽')):
                group = branch(line, f'{line}:{kind}', label)
                for slot in range(8):
                    branch(group, f'{group}:{slot}', f'{label} {slot}', m.raw_slot_channels(kind, bank, slot))

        def collect(key):
            self.check_states[key] = False
            if key in self.leaves:
                return (key,)
            keys = tuple(leaf for child in self.tree.get_children(key) for leaf in collect(child))
            self.group_leaves[key] = keys
            return keys

        for key in self.tree.get_children():
            collect(key)
        self.all_groups = self.group_leaves.copy()
        self.picker_nodes = tuple((key, self.tree.parent(key)) for key in self.check_states)
        self.picker_labels = {key: self.tree.item(key, 'text') for key, _ in self.picker_nodes}

    def set_directory(self, directory):
        if directory == self.directory:
            return
        self.directory = directory
        if directory is not None:
            self.checked.intersection_update(directory.keys)
        self.filter_tree()
        self.refresh_editor()
        self.note.set('勾选信号或整组，再添加到选中图。' if self.check_states else '当前数据源没有可列出的变量。')

    def filtered_keys(self, *, ignore_query=False, group=None):
        group = group or self.category_ids.get(self.category_filter.get())
        pool = self.all_groups[group] if group else self.leaves
        query = '' if ignore_query else self.query.get().strip().casefold()
        return {k for k in pool if self.is_available(k) and (not query or self.matches(k, query))}

    def matches(self, key, query):
        ch = self.display_channel(self.leaves[key])
        return any(query in item.casefold() for item in (ch.label, ch.field, key, ch.group))

    def filter_tree(self, *_args):
        keys = self.filtered_keys()
        self.group_leaves = {group: tuple(k for k in children if k in keys)
                             for group, children in self.all_groups.items()}
        previous = self.check_states
        self.check_states = {}
        query = bool(self.query.get().strip())
        for key, parent in self.picker_nodes:
            if not (key in keys or self.group_leaves.get(key)):
                if key in previous:
                    self.tree.detach(key)
                continue
            self.tree.move(key, parent, 'end')
            text = self.picker_labels[key]
            if self.directory is not None:
                if key in self.leaves:
                    text = self.display_channel(self.leaves[key]).label
                elif key.startswith(('group:enter:', 'group:exit:')):
                    _, kind, slot = key.split(':')
                    text = self.directory.io_label(kind, int(slot))
            self.tree.item(key, text=text, image=self.check_images[False])
            if query and key in self.group_leaves:
                self.tree.item(key, open=True)
            self.check_states[key] = False
        self.refresh_checks()

    def add_results(self):
        self.add_keys(self.filtered_keys())

    def add_category(self):
        group = self.category_ids.get(self.category_filter.get())
        if not group:
            group = self.tree.focus()
            while group and self.tree.parent(group):
                group = self.tree.parent(group)
        if group in self.all_groups:
            self.add_keys(self.filtered_keys(ignore_query=True, group=group))
        else:
            self.note.set('请先在下拉框或变量树选择类别。')

    def is_available(self, key):
        return self.directory is None or key in self.directory.keys

    def display_channel(self, ch):
        return ch if self.directory is None else self.directory.channel(ch)

    def toggle_picker(self):
        self.set_picker_open(not self.picker_body.winfo_manager())
        self.on_preferences()

    def set_picker_open(self, opened):
        if opened:
            self.picker_body.pack(fill='x', before=self.editor_box, pady=(0, 4))
            self.picker_button.configure(text='▾ 收起变量')
        else:
            self.picker_body.pack_forget()
            self.picker_button.configure(text='▸ 选择变量')

    def display_state(self):
        return {
            'panels': [
                {'id': p.id, 'name': p.name, 'shown': p.shown,
                 'expanded': bool(self.members.item(f'panel:{p.id}', 'open')),
                 'channels': [{'key': key, 'color': p.colors[key], 'shown': key not in p.hidden_channels}
                              for key in p.channels]}
                for p in self.panels
            ],
            'active_panel': self.active_id,
            'page_size': int(self.page_size.get()),
            'picker_open': bool(self.picker_body.winfo_manager()),
        }

    def restore_display(self, state):
        self.panels = []
        for panel in state['panels']:
            p = Panel(panel['id'], panel['name'], panel['shown'])
            for item in panel['channels']:
                key = item['key']
                p.channels[key] = self.leaves[key]
                p.colors[key] = item['color']
                if not item['shown']:
                    p.hidden_channels.add(key)
            self.panels.append(p)
        self.next_id = max(p.id for p in self.panels) + 1
        self.members.delete(*self.members.get_children())
        self.refresh_editor()
        for panel in state['panels']:
            self.members.item(f"panel:{panel['id']}", open=panel['expanded'])
        self.select(state['active_panel'])
        self.page_size.set(str(state['page_size']))
        self.set_picker_open(state['picker_open'])
        self.checked.clear()
        self.refresh_checks()

    @property
    def selected(self):
        return next(p for p in self.panels if p.id == self.active_id)

    def refresh_editor(self):
        tree = self.members
        groups = {f'panel:{p.id}' for p in self.panels}
        for row in tree.get_children():
            if row not in groups:
                tree.delete(row)
        for index, p in enumerate(self.panels):
            group = f'panel:{p.id}'
            opts = dict(text=p.name, image=self.check_images[p.shown])
            if tree.exists(group):
                tree.item(group, **opts)
                if tree.index(group) != index:
                    tree.move(group, '', index)
            else:
                tree.insert('', index, iid=group, **opts)
            for row in tree.get_children(group):
                if self.member_key(row) not in p.channels:
                    tree.delete(row)
            for key, ch in p.channels.items():
                row = f'{group}:{key}'
                name = self.display_channel(ch).label
                if not self.is_available(key):
                    name += '（本源无非零值）'
                ink = p.colors[key]
                tag = f'curve-color:{ink}'
                tree.tag_configure(tag, foreground=ink)
                opts = dict(text=name, image=self.check_images[key not in p.hidden_channels],
                            tags=(tag,), values=(self.ruler_values.get(key, '—'), ''))
                if tree.exists(row):
                    tree.item(row, **opts)
                else:
                    tree.insert(group, 'end', iid=row, **opts)
        self.queue_swatches()

    def set_ruler_values(self, values):
        previous = self.ruler_values
        if values == previous:
            return
        self.ruler_values = values
        for p in self.panels:
            for key in p.channels:
                value = values.get(key, '—')
                if value != previous.get(key, '—'):
                    self.members.set(f'panel:{p.id}:{key}', 'value', value)

    def member_scroll(self, bar, *args):
        bar.set(*args)
        self.queue_swatches()

    def queue_swatches(self, _event=None):
        if self.swatches_pending is None:
            self.swatches_pending = self.after_idle(self.draw_swatches)

    def destroy(self):
        if self.swatches_pending is not None:
            self.after_cancel(self.swatches_pending)
            self.swatches_pending = None
        super().destroy()

    def draw_swatches(self):
        self.swatches_pending = None
        tree = self.members
        rows = {tree.identify_row(y) for y in range(0, tree.winfo_height(), 8)} if tree.winfo_ismapped() else set()
        inks = {f'panel:{p.id}': p.colors for p in self.panels}
        visible = {}
        for row in rows:
            key = self.member_key(row)
            if key is None or not tree.exists(row):
                continue
            cell = tree.bbox(row, 'color')
            if cell:
                x, y, w, h = cell
                if 0 <= x + (w - 13)//2 <= tree.winfo_width() - 13:
                    visible[row] = (x + (w - 13)//2, y + (h - 13)//2, inks[tree.parent(row)][key])
        for row in set(self.color_squares) - visible.keys():
            self.color_squares.pop(row).destroy()
        for row, (x, y, ink) in visible.items():
            if row not in self.color_squares:
                square = tk.Label(tree, cursor='hand2', highlightthickness=1, highlightbackground='#708197')
                square.bind('<Button-1>', lambda _, row=row: self.choose_color(row))
                self.color_squares[row] = square
            square = self.color_squares[row]
            square.configure(background=ink)
            square.place(x=x, y=y, width=13, height=13)

    @staticmethod
    def member_key(row):
        return row.split(':', 2)[-1] if row.count(':') >= 2 else None

    def mark_target(self, panel_id):
        self.active_id = panel_id
        self.note.set(f'添加目标：{self.selected.name}。勾选信号或整组。')
        self.on_preferences()

    def select(self, panel_id):
        self.mark_target(panel_id)
        row = f'panel:{panel_id}'
        self.members.selection_set(row)
        self.members.focus(row)
        self.members.see(row)

    def member_select(self, _event):
        selection = self.members.selection()
        if selection:
            focus = self.members.focus()
            row = focus if focus in selection else selection[-1]
            panel_id = int(row.split(':', 2)[1])
            if panel_id != self.active_id:
                self.mark_target(panel_id)

    def member_click(self, event):
        tree = self.members
        self.member_drag = None
        row = tree.identify_row(event.y)
        element = tree.identify_element(event.x, event.y)
        if not row:
            return
        if element.endswith('image'):
            tree.focus(row)
            tree.focus_set()
            self.toggle_member_visibility(row)
            return 'break'
        if tree.identify_column(event.x) == '#2' and self.member_key(row) is not None:
            self.choose_color(row)
            return 'break'
        if self.member_key(row) is None and element.endswith('text') and not event.state & 0x5:
            repeat = tree.selection() == (row,)
            panel = int(row.split(':')[1])
            self.select(panel)
            tree.focus_set()
            self.member_drag = (panel, event.x, event.y, repeat, False)
            return 'break'

    def member_motion(self, event):
        if not self.member_drag:
            return
        panel, sx, sy, repeat, moving = self.member_drag
        if moving or abs(event.x - sx) + abs(event.y - sy) >= 6:
            self.member_drag = (panel, sx, sy, repeat, True)
            self.members.configure(cursor='fleur')
            if event.y < 24:
                self.members.yview_scroll(-1, 'units')
            elif event.y >= self.members.winfo_height() - 12:
                self.members.yview_scroll(1, 'units')
        return 'break'

    def member_release(self, event):
        if not self.member_drag:
            return
        panel, _, _, repeat, moving = self.member_drag
        self.member_drag = None
        self.members.configure(cursor='')
        row = self.members.identify_row(event.y)
        if row:
            target = int(row.split(':', 2)[1])
            if moving:
                self.move(panel, target)
            elif repeat and row == f'panel:{panel}':
                self.rename_panel()
        return 'break'

    def rename_key(self, _event):
        if self.members.focus() == f'panel:{self.active_id}':
            self.rename_panel()
        return 'break'

    def delete_key(self, _event):
        selected = self.members.selection()
        groups = {int(row.split(':')[1]) for row in selected if self.member_key(row) is None}
        if len(groups) == len(self.panels):
            groups.discard(self.active_id)
        old = self.active_id
        for p in self.panels:
            if p.id not in groups:
                for row in selected:
                    if self.members.parent(row) == f'panel:{p.id}':
                        key = self.member_key(row)
                        p.channels.pop(key)
                        p.colors.pop(key)
                        p.hidden_channels.discard(key)
        if groups:
            self.panels[:] = [p for p in self.panels if p.id not in groups]
        self.apply()
        self.select(self.panels[0].id if old in groups else old)
        if len(self.panels) == 1 and selected and not groups and all(self.member_key(row) is None for row in selected):
            self.note.set('至少保留一张分图。可以清空或隐藏该图。')
        return 'break'

    def member_space(self, _event):
        self.toggle_member_visibility(self.members.focus())
        return 'break'

    def toggle_member_visibility(self, row):
        if not row or not self.members.exists(row):
            return
        panel_id = int(row.split(':', 2)[1])
        p = next(p for p in self.panels if p.id == panel_id)
        key = self.member_key(row)
        if key is None:
            p.shown = not p.shown
            visible = p.shown
        elif key in p.hidden_channels:
            p.hidden_channels.remove(key)
            visible = True
        else:
            p.hidden_channels.add(key)
            visible = False
        self.members.item(row, image=self.check_images[visible])
        self.queue_swatches()
        self.on_change()

    def selected_member_keys(self):
        group = f'panel:{self.active_id}'
        return tuple(self.member_key(row) for row in self.members.selection()
                     if self.members.parent(row) == group)

    def apply(self):
        self.refresh_editor()
        self.on_change()

    def new_panel(self):
        p = Panel(self.next_id, f'分图 {self.next_id}')
        self.next_id += 1
        self.panels.append(p)
        self.active_id = p.id
        self.apply()
        self.select(p.id)
        return p

    def rename_panel(self):
        if self.rename_entry is not None:
            return
        p = self.selected
        tree = self.members
        rect = tree.bbox(f'panel:{p.id}', '#0')
        if not rect:
            return
        x, y, w, h = rect
        entry = self.rename_entry = ttk.Entry(tree)
        entry.place(x=max(2, x + 34), y=y, width=max(30, min(w - 34, tree.winfo_width() - x - 35)), height=h)
        entry.insert(0, p.name)
        entry.selection_range(0, 'end')

        def finish(save, focus=False):
            if self.rename_entry is entry:
                name = entry.get().strip()[:60]
                self.rename_entry = None
                entry.destroy()
                if save and name and name != p.name:
                    p.name = name
                    self.mark_target(p.id)
                    self.apply()
                if focus:
                    tree.focus_set()
            return 'break'

        entry.bind('<Return>', lambda _: finish(True, True))
        entry.bind('<Escape>', lambda _: finish(False, True))
        entry.bind('<FocusOut>', lambda _: finish(True))
        entry.focus_set()

    def pick_click(self, event):
        key = self.tree.identify_row(event.y)
        if key:
            self.tree.focus(key)
            if self.tree.identify_element(event.x, event.y).endswith('image'):
                self.tree.focus_set()
                self.toggle_check(key)
                return 'break'

    def pick_double(self, event):
        key = self.tree.identify_row(event.y)
        if key in self.leaves and not self.tree.identify_element(event.x, event.y).endswith('image'):
            self.add_keys({key})
            return 'break'
        if self.tree.identify_element(event.x, event.y).endswith('image'):
            return 'break'

    def pick_return(self, _event):
        key = self.tree.focus()
        self.add_keys(self.checked or ({key} if key in self.leaves else set()))
        return 'break'

    def pick_space(self, _event):
        self.toggle_check(self.tree.focus())
        return 'break'

    def toggle_check(self, key):
        targets = self.group_leaves.get(key, (key,) if key in self.leaves else ())
        if not targets:
            return
        if all(leaf in self.checked for leaf in targets):
            self.checked.difference_update(targets)
        else:
            self.checked.update(targets)
        self.refresh_checks()

    def refresh_checks(self):
        for item in self.check_states:
            if item in self.leaves:
                state = item in self.checked
            else:
                leaves = self.group_leaves[item]
                count = sum(leaf in self.checked for leaf in leaves)
                state = False if not count else True if count == len(leaves) else None
            if self.check_states[item] is not state:
                self.check_states[item] = state
                self.tree.item(item, image=self.check_images[state])

    def add_selected(self):
        self.add_keys(self.checked)

    def add_keys(self, keys):
        p = self.selected
        # Existing variables also consume their checkmarks, but never duplicate a curve.
        consumed = set(keys)
        added = 0
        for key in self.leaves:
            if key not in consumed or key in p.channels:
                continue
            ch = self.leaves[key]
            p.colors[key] = color(ch, len(p.channels))
            p.channels[key] = ch
            added += 1
        if consumed:
            self.checked.difference_update(consumed)
            self.refresh_checks()
        self.note.set(f'已添加 {added} 路至「{p.name}」。' if added else '没有新变量：请勾选尚未添加的信号或组。')
        if added:
            self.members.item(f'panel:{p.id}', open=True)
            self.apply()

    def remove_channels(self):
        p = self.selected
        keys = self.selected_member_keys()
        if not keys:
            self.note.set('先展开分图并选择要移除的曲线。')
            return
        for key in keys:
            p.channels.pop(key)
            p.colors.pop(key)
            p.hidden_channels.discard(key)
        self.apply()
        self.select(p.id)

    def choose_color(self, row=None):
        if not row:
            row = next((r for r in self.members.selection() if self.member_key(r)), '')
        if not row or not self.members.exists(row):
            return 'break'
        p = next(p for p in self.panels if p.id == int(row.split(':', 2)[1]))
        key = self.member_key(row)
        if key is None:
            return 'break'
        _, ink = colorchooser.askcolor(p.colors[key], title='选择曲线颜色', parent=self.winfo_toplevel())
        if ink:
            p.colors[key] = ink
            self.apply()
        return 'break'

    def move(self, panel_id, target_id):
        if panel_id != target_id:
            old = next(i for i,p in enumerate(self.panels) if p.id == panel_id)
            target = next(i for i,p in enumerate(self.panels) if p.id == target_id)
            self.panels.insert(target, self.panels.pop(old))
            self.active_id = panel_id
            self.apply()
            self.select(panel_id)

    def rendered(self):
        return tuple((p.id, p.name, tuple((key, p.colors[key]) for key in p.visible_keys() if self.is_available(key)))
                     for p in self.panels if p.shown)

    def channels(self):
        selected = {key: self.display_channel(p.channels[key]) for p in self.panels if p.shown
                    for key in p.visible_keys() if self.is_available(key)}
        return tuple(selected[key] for key in sorted(selected))
