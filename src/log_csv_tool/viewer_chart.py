"""Interactive, discontinuity-aware Tk trend chart."""
from __future__ import annotations

import math
import tkinter as tk
from tkinter import ttk
from collections import OrderedDict

if __package__:
    from . import viewer_model as m
else:
    import viewer_model as m

PALETTE = ('#0565be', '#b54708', '#008267', '#9b30ae', '#c32a49', '#007a94',
           '#69550e', '#4149c1', '#ac376a', '#186639', '#263752', '#917114')
PDO_EXTRA_COLORS = (
    '#5c2380', '#426b00', '#ad472d', '#22547b', '#a5264f', '#657c20',
    '#00786c', '#5a5caa', '#7c4623', '#207891', '#5d3850', '#87369a',
    '#604c21', '#355f47', '#484ba2', '#795672', '#b03819', '#305565',
)
# Keep the first 12 colors and distinguish all 30 solid curves within each bank.
LINE_ONE_PDO_COLORS = PALETTE + PDO_EXTRA_COLORS[9:] + PDO_EXTRA_COLORS[:9]
LINE_TWO_PDO_COLORS = PALETTE[3:] + PALETTE[:3] + PDO_EXTRA_COLORS


def color(c, index):
    if c.key.startswith('pdo:'):
        _, bank, slot = c.key.split(':')
        colors = LINE_TWO_PDO_COLORS if bank == '1' else LINE_ONE_PDO_COLORS
        return colors[int(slot) % len(colors)]
    return PALETTE[index % len(PALETTE)]


def time_label(kind, x, detailed=False, period_ms=m.d.PERIOD_MS):
    x = round(x)
    if period_ms is None:
        return f'采样刻度 {x:,}'
    if kind == 'snap':
        return f'{x/1000:.3f} 秒'
    sec, ms = divmod(x, 1000)
    return m.d.format_dt(sec)[11:] + (f'.{ms:03}' if detailed else '')


class Trend(ttk.Frame):
    def __init__(self, parent, on_hit, on_range, on_interact=lambda: None):
        super().__init__(parent)
        self.on_hit, self.on_range, self.on_interact = on_hit, on_range, on_interact
        self.canvas = tk.Canvas(self, bg='white', highlightthickness=1, highlightbackground='#d5dee9',
                                highlightcolor='#155e9e', height=315, takefocus=True)
        self.panel_scrollbar = ttk.Scrollbar(self, orient='vertical', command=self.scroll_panels)
        self.canvas.pack(side='left', fill='both', expand=True)
        self.panels = None
        self.panels_per_page = 2
        self.panel_offset = 0
        self.panel_headers = {}
        self.panel_drag = None
        self.panel_drag_y = None
        self.panel_drag_timer = None
        self.on_panel_move = lambda _a, _b: None
        self.view = None
        self.lo, self.hi = 0, 2
        self.split = True
        self.marker = self.ruler_x = None
        self.drag = None
        self.plot_areas = []
        self.cache_geometry, self.sample_cache = None, OrderedDict()
        self.pending = None
        self.margin = 76
        self.canvas.bind('<Configure>', self.resize_canvas)
        self.canvas.bind('<MouseWheel>', self.scroll)
        self.canvas.bind('<Shift-MouseWheel>', self.scroll_vertical)
        self.canvas.bind('<ButtonPress-1>', self.press)
        self.canvas.bind('<B1-Motion>', self.motion)
        self.canvas.bind('<ButtonRelease-1>', self.release)
        self.canvas.bind('<Left>', lambda _: self.nudge(-1))
        self.canvas.bind('<Right>', lambda _: self.nudge(1))

    def resize_canvas(self, _event):
        if self.panels is not None:
            self.update_panel_scrollbar()
        self.redraw()

    def panel_capacity(self):
        return min(self.panels_per_page, max(1, (self.canvas.winfo_height() - 58) // 60))

    def set_panels(self, panels, per_page=2):
        if self.panel_drag is not None and self.panel_drag not in {p[0] for p in panels or ()}:
            self.stop_panel_drag()
        self.panels = panels
        self.panels_per_page = per_page
        self.update_panel_scrollbar()
        self.redraw()

    def update_panel_scrollbar(self):
        total = len(self.panels or ())
        page = self.panel_capacity()
        self.panel_offset = min(max(0, self.panel_offset), max(0, total - page))
        if total > page:
            if not self.panel_scrollbar.winfo_manager():
                self.panel_scrollbar.pack(side='right', fill='y', before=self.canvas)
            self.panel_scrollbar.set(self.panel_offset / total, (self.panel_offset + page) / total)
        else:
            self.panel_scrollbar.pack_forget()

    def visible_panel_ids(self):
        offset = self.panel_offset
        return tuple(item[0] for item in (self.panels or ())[offset:offset + self.panel_capacity()])

    def scroll_panels(self, action, value, units=None):
        total = len(self.panels or ())
        if action == 'moveto':
            self.panel_offset = round(float(value) * total)
        elif action == 'scroll':
            self.panel_offset += int(value) * (self.panel_capacity() if units == 'pages' else 1)
        self.update_panel_scrollbar()
        self.redraw()

    def set_view(self, view, preserve=False):
        self.view = view
        self.plot_areas = []  # Ignore dimensions from the previous channel selection.
        if not preserve:
            self.sample_cache.clear()
            self.ruler_x = None
            self.reset()
        else:
            self.set_ruler(self.ruler_x)
            self.redraw()
            self.on_range()

    def reset(self):
        if self.view and self.view.blocks:
            self.lo, self.hi = self.view.bounds
            if self.hi == self.lo:
                self.lo -= self.view.step
                self.hi += self.view.step
        else:
            self.lo, self.hi = 0, 2
        self.set_ruler(self.ruler_x)
        self.on_range()
        self.redraw()

    def xrange(self, lo, hi):
        if not self.view or not self.view.blocks:
            return
        first, last = self.view.bounds
        if first == last:
            return
        length = min(last - first, max(self.view.step, hi - lo))
        lo = max(first, min(last - length, lo))
        self.lo, self.hi = lo, lo + length
        # Enforce the new chart window without resampling when the ruler just moves.
        self.plot_areas = []
        self.set_ruler(self.ruler_x)
        self.on_range()
        self.redraw()

    def zoom(self, factor, fraction=.5):
        x = self.lo + (self.hi - self.lo) * fraction
        length = (self.hi - self.lo) * factor
        self.xrange(x - length * fraction, x + length * (1 - fraction))

    def set_ruler(self, x, hit=None):
        v = self.view
        if not v or not v.blocks or not v.channels:
            self.ruler_x = self.marker = None
        else:
            if x is None:
                x = self.hi if v.scope.kind == 'snap' else self.lo
            first, last = v.bounds
            self.ruler_x = max(first, self.lo, min(last, self.hi, x))
            self.marker = hit if hit and hit.x == self.ruler_x else m.nearest(v, self.ruler_x, v.step / 2)
        self.draw_ruler()
        self.on_hit(self.marker)

    def highlight(self, hit, focus=False):
        if hit is None:
            return
        if focus and not self.lo <= hit.x <= self.hi:
            r = (self.hi - self.lo) / 2
            self.xrange(hit.x - r, hit.x + r)
        self.set_ruler(hit.x, hit)

    def nudge(self, direction):
        v = self.view
        if v and v.blocks and self.ruler_x is not None:
            self.on_interact()
            first, last = v.bounds
            base = self.marker.x if self.marker is not None else self.ruler_x
            x = max(first, min(last, base + direction * v.step))
            length = self.hi - self.lo
            if x < self.lo:
                self.xrange(x, x + length)
            elif x > self.hi:
                self.xrange(x - length, x)
            self.set_ruler(x)
        return 'break'

    def pixel(self, x):
        return self.margin + (x - self.lo) * self.plot_width() / (self.hi - self.lo)

    def time_at(self, x):
        fraction = max(0, min(1, (x - self.margin) / self.plot_width()))
        return self.lo + (self.hi - self.lo) * fraction

    def plot_width(self):
        return max(1, self.canvas.winfo_width() - self.margin - 22)

    def scroll_vertical(self, event):
        if self.panels and event.delta:
            self.scroll_panels('scroll', -1 if event.delta > 0 else 1, 'units')
        return 'break'

    def scroll(self, e):
        factor = .68 if e.delta > 0 else 1 / .68
        self.zoom(factor, max(0, min(1, (e.x - self.margin) / self.plot_width())))
        return 'break'

    def press(self, e):
        self.canvas.focus_set()
        if self.panels is not None and e.x >= self.margin:
            for panel_id, (y0, y1) in self.panel_headers.items():
                if y0 <= e.y < y1:
                    self.panel_drag = panel_id
                    self.panel_drag_y = e.y
                    self.canvas.configure(cursor='fleur')
                    return
        if not self.view or not self.view.blocks:
            return
        on_handle = (self.ruler_x is not None and abs(e.x - self.pixel(self.ruler_x)) <= 12)
        if e.y <= 21 or on_handle:
            self.on_interact()
            self.drag = ('ruler', e.x, self.lo, self.hi)
            self.set_ruler(self.time_at(e.x))
        else:
            self.drag = ('pan', e.x, self.lo, self.hi)

    def motion(self, e):
        if self.panel_drag is not None:
            self.panel_drag_y = e.y
            self.draw_panel_target()
            if self.edge_direction(e.y) and self.panel_drag_timer is None:
                self.panel_drag_timer = self.after(250, self.drag_scroll)
            return
        if self.drag:
            mode, start, lo, hi = self.drag
            if mode == 'ruler':
                self.set_ruler(self.time_at(e.x))
            elif abs(e.x - start) > 3:
                move = (start - e.x) * (hi - lo) / self.plot_width()
                self.xrange(lo + move, hi + move)

    def panel_target(self, y):
        if not self.panel_headers:
            return None
        # Target the entire subplot, not the closest title (which could be the
        # next subplot even with the pointer still inside this one).
        return next((key for key, (top, _) in reversed(self.panel_headers.items()) if y >= top),
                    next(iter(self.panel_headers)))

    def edge_direction(self, y):
        return -1 if y < 22 else 1 if y >= self.canvas.winfo_height() - 34 else 0

    def drag_scroll(self):
        self.panel_drag_timer = None
        if self.panel_drag is None:
            return
        direction = self.edge_direction(self.panel_drag_y)
        if direction:
            self.scroll_panels('scroll', direction, 'units')
            self.draw()
            self.panel_drag_timer = self.after(220, self.drag_scroll)

    def draw_panel_target(self):
        self.canvas.delete('panel_target')
        if self.panel_drag is None:
            return
        target = self.panel_target(self.panel_drag_y)
        if target is not None and target != self.panel_drag:
            order = {p[0]: i for i, p in enumerate(self.panels)}
            y = self.panel_headers[target][0]
            if order[target] > order[self.panel_drag]:
                y += (self.canvas.winfo_height() - 58) / len(self.panel_headers)
            self.canvas.create_line(self.margin, y, self.margin + self.plot_width(), y,
                                    fill='#155e9e', width=2, tags=('panel_target',))

    def stop_panel_drag(self):
        if self.panel_drag_timer is not None:
            self.after_cancel(self.panel_drag_timer)
            self.panel_drag_timer = None
        self.panel_drag = self.panel_drag_y = None
        self.canvas.delete('panel_target')
        self.canvas.configure(cursor='')

    def release(self, e):
        if self.panel_drag is not None:
            panel_id = self.panel_drag
            target = self.panel_target(e.y)
            self.stop_panel_drag()
            if target is not None and panel_id != target:
                self.on_panel_move(panel_id, target)
            return
        drag, self.drag = self.drag, None
        if drag and (drag[0] == 'ruler' or (abs(e.x - drag[1]) <= 3 and
                     self.margin <= e.x <= self.margin + self.plot_width())):
            self.on_interact()
            self.set_ruler(self.time_at(e.x))

    def draw_ruler(self):
        c = self.canvas
        c.delete('ruler')
        if self.ruler_x is None or not self.view or not self.plot_areas:
            return
        x = self.pixel(self.ruler_x)
        bottom = max(area[1] for area in self.plot_areas)
        ink = '#233c54' if self.marker else '#9c5a17'
        c.create_line(x, 19, x, bottom, fill=ink, dash=(3, 2), tags=('ruler',))
        c.create_polygon(x - 8, 5, x + 8, 5, x, 19, fill=ink, outline='white',
                         tags=('ruler', 'ruler_handle'))
        caption = time_label(self.view.scope.kind, self.ruler_x, True, self.view.period_ms)
        if self.marker is None:
            caption += ' · 无采样'
        left = x > self.margin + self.plot_width() * .58
        c.create_text(x + (-11 if left else 11), 11, text=caption, anchor='e' if left else 'w',
                      fill=ink, font=('Microsoft YaHei UI', 8, 'bold'), tags=('ruler',))
        if self.marker:
            for top, end, small, large, indices, inks in self.plot_areas:
                if small is None:
                    continue
                for i in indices:
                    val = self.marker.values[i]
                    if math.isfinite(val) and small <= val <= large:
                        y = end - (val - small) * (end - top) / (large - small)
                        c.create_oval(x-3, y-3, x+3, y+3, fill=inks.get(i) or color(self.view.channels[i], i),
                                      outline='white', tags=('ruler',))

    def redraw(self):
        if self.pending is None:
            self.pending = self.after(27, self.flush_draw)

    def flush_draw(self):
        self.pending = None
        self.draw()

    def draw(self):
        if self.pending is not None:
            self.after_cancel(self.pending)
            self.pending = None
        c = self.canvas
        c.delete('all')
        self.plot_areas = []
        self.panel_headers = {}
        w, h = c.winfo_width(), c.winfo_height()
        if w <= 130 or h <= 75:
            return
        v = self.view
        if self.panels == ():
            c.create_text(w / 2, h / 2, text='在左侧勾选要显示的分图', fill='#526980', font=('Microsoft YaHei UI', 12))
            return
        if self.panels is None and (not v or not v.channels or not v.blocks):
            msg = ('打开日志，开始分析' if v is None else '请勾选要显示的通道' if not v.channels else '没有可绘制的有效采样')
            c.create_text(w / 2, h / 2, text=msg, fill='#526980', font=('Microsoft YaHei UI', 12))
            return
        margin, pw = self.margin, self.plot_width()
        lo, hi = self.lo, self.hi
        if hi <= lo:
            return
        geometry = (lo, hi, pw)
        if geometry != self.cache_geometry:
            self.sample_cache.clear()
            self.cache_geometry = geometry
        if self.panels is None:
            groups = {}
            for i, ch in enumerate(v.channels):
                groups.setdefault(ch.group if self.split else '所选通道（同一纵轴）', []).append(i)
            layouts = [(None, name, indices, {}) for name, indices in groups.items()]
        else:
            index = {ch.key: i for i, ch in enumerate(v.channels)} if v else {}
            offset = self.panel_offset
            layouts = []
            for panel_id, name, colors in self.panels[offset:offset + self.panel_capacity()]:
                inks = {index[key]: ink for key, ink in colors if key in index}
                layouts.append((panel_id, name, list(inks), inks))
        pl = (h - 58) / len(layouts)
        px = lambda x: margin + (x - lo) * pw / (hi - lo)
        font = ('Microsoft YaHei UI', 8)
        visible = [(b, *m.window(b, lo, hi)) for b in v.blocks if b.end >= lo and b.start <= hi] if v else []
        for k, (panel_id, name, indices, inks) in enumerate(layouts):
            top, bottom = k * pl + 42, (k + 1) * pl + 12
            if panel_id is not None:
                top -= 4
                self.panel_headers[panel_id] = (top - 15, top)
                c.create_rectangle(margin, top - 15, margin + pw, top, fill='#e5eff8', outline='')
                name = '↕  ' + name
            c.create_text(margin + 2, top - (8 if panel_id is not None else 11), anchor='w', text=name, fill='#30445c', font=font)
            c.create_rectangle(margin, top, margin + pw, bottom, fill='#f8fbfe', outline='#d8e1eb')
            if bottom <= top:
                continue
            prepared = []
            for i in indices:
                for b, a, z in visible:
                    if z <= a:
                        continue
                    arr = b.values[i]
                    key = b.plan.id, v.channels[i].key
                    cached = self.sample_cache.get(key)
                    if cached and cached[0] is arr:
                        runs = cached[1]
                        self.sample_cache.move_to_end(key)
                    else:
                        pixels = round((z - a) * b.step * pw / (hi - lo))
                        preview = b.previews[i] if b.previews else None
                        runs = (preview.runs(arr, a, z, max(1, pixels)) if preview is not None
                                else m.display_runs(arr, a, z, max(1, pixels)))
                        self.sample_cache[key] = arr, runs
                        if len(self.sample_cache) > max(128, min(60 * len(visible), 3200)):
                            self.sample_cache.popitem(last=False)
                    if runs:
                        prepared.append((i, b, runs))
            if not prepared:
                self.plot_areas.append((top, bottom, None, None, indices, inks))
                message = ('本图没有可见曲线，请在左侧勾选或添加。'
                           if not indices and panel_id is not None else '当前区间没有该通道采样')
                c.create_text(margin + pw / 2, (top + bottom) / 2, text=message, fill='#64788d', font=font)
                continue
            small = min(val for _, _, runs in prepared for r in runs for _, val in r)
            large = max(val for _, _, runs in prepared for r in runs for _, val in r)
            pad = max(1 if large == small else 0, (large - small) * .07)
            small, large = small - pad, large + pad
            self.plot_areas.append((top, bottom, small, large, indices, inks))
            py = lambda val: bottom - (val - small) * (bottom - top) / (large - small)
            levels = (0, .5, 1) if pl < 150 else (0, .25, .5, .75, 1)
            for frac in levels:
                y = bottom - (bottom - top) * frac
                c.create_line(margin, y, margin + pw, y, fill='#e3eaf1')
                c.create_text(margin - 7, y, text=f'{small + (large - small) * frac:.6g}', anchor='e', fill='#50667b', font=font)
            for j in range(1, 6):
                x = margin + pw * j / 6
                c.create_line(x, top, x, bottom, fill='#e3eaf1')
            def emit(xy, ink):
                if len(xy) == 2:
                    u, vv = xy
                    c.create_oval(u-2, vv-2, u+2, vv+2, fill=ink, outline=ink)
                elif xy:
                    c.create_line(xy, fill=ink, width=1.35)

            # Batch adjacent volumes into a single Tk polyline per run. Neither
            # decimation nor batching may bridge a sample gap or another group.
            tails = {}
            for i, b, runs in prepared:
                ch = v.channels[i]
                col = inks.get(i) or color(ch, i)
                key = i, b.group
                last, xy, _ = tails.get(key, (None, [], None))
                for run in runs:
                    x0 = b.start + run[0][0] * b.step
                    if last is not None and last + b.step != x0:
                        emit(xy, col)
                        xy = []
                    for n, val in run:
                        if len(xy) >= 16000:  # Bound large coordinate calls on wide windows.
                            emit(xy, col)
                            xy = xy[-2:]
                        u, vv = px(b.start + n * b.step), py(val)
                        if xy and ch.discrete:
                            xy.extend((u, xy[-1]))
                        xy.extend((u, vv))
                    last = b.start + run[-1][0] * b.step
                tails[key] = last, xy, col
            for _, xy, ink in tails.values():
                emit(xy, ink)
        self.draw_panel_target()
        if not v or not v.blocks:
            return
        ticks = max(3, min(6, int(pw // 105)))
        for n in range(ticks + 1):
            frac = n / ticks
            x = margin + pw * frac
            c.create_text(x, h - 33, text=time_label(v.scope.kind, lo + (hi - lo)*frac, hi-lo < 14000, v.period_ms),
                          fill='#465d72', font=font, anchor='e' if n == ticks else 'w' if n == 0 else 'center')
        if v.period_ms is None:
            caption = '采样刻度（未识别扫描周期，不代表时间）'
        elif v.scope.kind == 'snap':
            caption = f'相对快照末行时间（按 {v.period_ms} ms/行估算）'
        else:
            caption = f'PLC 本地时间轴（段内按 {v.period_ms} ms/行估算，不跨缺段）'
        c.create_text(margin + pw/2, h - 13, text=caption, fill='#526980', font=font)
        self.draw_ruler()
