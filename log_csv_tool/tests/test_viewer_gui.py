import struct
import tempfile
import time
import tkinter as tk
import unittest
from unittest.mock import patch
from pathlib import Path
from types import SimpleNamespace

from log_csv_tool import viewer_app as app, viewer_chart as chart
from test_export import STAMP, sample


# Populate the actual signals needed by the interaction tests. Unset channels
# in sample() remain useful for testing the sparse directory itself.
def interactive_sample(seq, sec=STAMP, ms=4):
    row = sample(seq, sec, ms)
    for line in (16, 544):
        for slot in range(30):
            struct.pack_into('<i', row, line + 4 + 4*slot, seq + slot + 1)
    for slot, ident in enumerate((22 if seq % 2 else 0, 2, 3, 5, 63)):
        struct.pack_into('<5Bx6h', row, 400 + 18*slot, 1, 1, 1, 1, 1, 7, 83, 83, ident, 29, 29)
    for pos in (1072, 1086, 1100, 1128):
        struct.pack_into('<h', row, pos + 4, 21)
    struct.pack_into('<I', row, 1172, 1)
    return row


def interactive_rows(start, count, period):
    return (interactive_sample(seq, STAMP + seq * period // 1000, 999) for seq in range(start, start + count))


class CurveStyleTests(unittest.TestCase):
    def test_pdo23_is_drawn_solid_without_bridging_missing_rows(self):
        root = tk.Tk()
        self.addCleanup(root.destroy)
        trend = chart.Trend(root, lambda _: None, lambda: None)
        trend.pack(fill='both', expand=True)
        root.geometry('700x400')
        with tempfile.TemporaryDirectory() as folder:
            folder = Path(folder)
            for f, seqs in [('rec_0.txt', (5, 6)), ('rec_1.txt', (9, 10))]:
                (folder/f).write_bytes(b''.join(sample(seq) for seq in seqs))
            channel = app.m.PDO[23]
            view = app.m.build_view(app.m.catalog(folder), app.m.Scope('rec'), (channel,))
            self.assertEqual(len({block.group for block in view.blocks}), 2)
            trend.set_view(view)
            root.update()
            canvas = trend.canvas
            ink = chart.color(channel, 0)
            for mode in (None, ((1, '分图 1', ((channel.key, ink),)),)):
                with self.subTest(custom=mode is not None):
                    trend.set_panels(mode)
                    trend.draw()
                    strokes = [item for item in canvas.find_all()
                               if canvas.type(item) == 'line' and canvas.itemcget(item, 'fill') == ink]
                    self.assertEqual(len(strokes), 2)
                    self.assertEqual([canvas.itemcget(item, 'dash') for item in strokes], ['', ''])

    def test_each_pdo_bank_has_30_distinct_colors(self):
        for bank in (app.m.PDO[:30], app.m.PDO[30:]):
            self.assertEqual(len({chart.color(c, i) for i, c in enumerate(bank)}), 30)


class InterfaceTests(unittest.TestCase):
    def test_imts_branding_uses_supplied_icon_and_no_banner(self):
        try:
            root = tk.Tk()
        except tk.TclError as e:
            self.skipTest(str(e))
        self.addCleanup(root.destroy)
        root.withdraw()
        with patch.object(root, 'iconbitmap', wraps=root.iconbitmap) as set_icon:
            ui = app.Analyzer(root)
        self.addCleanup(ui.close, destroy=False)
        root.update_idletasks()
        self.assertEqual(root.title(), 'IMTS_日志分析软件')
        self.assertEqual(root.pack_slaves()[0], ui.folder_btn.master)
        if root.tk.call('tk', 'windowingsystem') == 'win32':
            set_icon.assert_called_once_with(str(app.ROOT / '1.ico'))

    def test_two_banks_can_independently_draw_and_hide_pdo_29(self):
        try:
            root = tk.Tk()
        except tk.TclError as e:
            self.skipTest(str(e))
        self.addCleanup(root.destroy)
        root.withdraw()
        with tempfile.TemporaryDirectory() as t:
            path = Path(t) / 'log_1.txt'
            rows = [sample(i) for i in range(5, 7)]
            for index, row in enumerate(rows):
                struct.pack_into('<i', row, 136, index + 101)  # bank 1 [29]
                struct.pack_into('<i', row, 664, index + 202)  # bank 2 [29]
            path.write_bytes(b''.join(rows))
            ui = app.Analyzer(root)

            def wait_for(predicate):
                deadline = time.monotonic() + 8
                while not predicate() and time.monotonic() < deadline:
                    root.update()
                    time.sleep(.02)
                self.assertTrue(predicate(), ui.status.get())

            ui.open_path(path)
            wait_for(lambda: ui.view is not None)
            ui.set_bank(0, 0)
            ui.set_bank(1, 0)
            ui.pdo_vars[29].set(True)
            ui.pdo_vars[59].set(True)
            wait_for(lambda: ui.view is not None and len(ui.view.channels) == 2)
            self.assertEqual([c.key for c in ui.view.channels], ['pdo:0:29', 'pdo:1:29'])
            self.assertEqual([list(x) for x in ui.view.blocks[0].values], [[101, 102], [202, 203]])
            ui.pdo_vars[29].set(False)
            wait_for(lambda: ui.view is not None and len(ui.view.channels) == 1)
            self.assertEqual(ui.view.channels[0].key, 'pdo:1:29')
            self.assertTrue(ui.pdo_vars[59].get())
            ui.close(destroy=False)

    def test_category_changes_refresh_without_an_apply_action(self):
        root = tk.Tk()
        self.addCleanup(root.destroy)
        root.withdraw()
        ui = app.Analyzer(root)
        self.addCleanup(ui.close, destroy=False)
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / 'log_1.txt'
            path.write_bytes(interactive_sample(5) + interactive_sample(6))
            ui.open_path(path)
            self.wait_for(root, lambda: ui.view and ui.view.channels[0].key == 'pdo:0:0')
            ui.controls.select(ui.extra_panel)
            self.wait_for(root, lambda: ui.view.channels and ui.view.channels[0].key.startswith('mover:83:'))
            for mode, key in [('入口', 'entry0_nStep'), ('出口', 'exit1_nStep'), ('工位', 'station:2:nStep')]:
                ui.kind.set(mode)
                self.wait_for(root, lambda: ui.view.channels and ui.view.channels[0].key == key)
            ui.object_combo.current(ui.object_combo['values'].index('3'))
            self.wait_for(root, lambda: ui.view.channels and ui.view.channels[0].key == 'station:3:nStep')
            ui.controls.select(ui.pdo_panel)
            self.wait_for(root, lambda: ui.view.channels and ui.view.channels[0].key == 'pdo:0:0')
            self.assertFalse(hasattr(ui, 'apply_btn'))

    @staticmethod
    def wait_for(root, predicate):
        deadline = time.monotonic() + 8
        while not predicate() and time.monotonic() < deadline:
            root.update()
            time.sleep(.01)
        if not predicate():
            raise AssertionError('界面未刷新到预期状态')

    def test_mover_picker_is_readonly_and_refreshes_with_recorded_ids_at_range_endpoint(self):
        root = tk.Tk()
        self.addCleanup(root.destroy)
        ui = app.Analyzer(root)
        self.addCleanup(ui.close, destroy=False)
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / 'log_1.txt'
            row = interactive_sample(6)
            struct.pack_into('<h', row, 144, 128)
            path.write_bytes(interactive_sample(5) + row)
            ui.open_path(path)
            self.wait_for(root, lambda: ui.view and ui.view.channels)
            ui.controls.select(ui.extra_panel)
            self.wait_for(root, lambda: ui.view.channels[0].key.startswith('mover:83:'))
            picker = ui.object_combo
            self.assertTrue(picker.winfo_ismapped())
            self.assertTrue(picker.instate(['readonly']))
            self.assertEqual(picker['values'], ('83', '128'))
            picker.current(1)
            self.wait_for(root, lambda: ui.view.channels[0].key.startswith('mover:128:'))
            self.assertEqual(ui.view.blocks[0].values[0][-1], -1250)
            ui.kind.set('工位')
            self.wait_for(root, lambda: ui.view.channels[0].key == 'station:2:nStep')
            self.assertTrue(picker.winfo_ismapped())
            self.assertEqual(picker['values'], ('0', '2', '3', '5', '9', '22', '63'))
            ui.kind.set('动子')
            self.wait_for(root, lambda: ui.view.channels[0].key.startswith('mover:128:'))
            self.assertEqual(picker.get(), '128')

    def test_overview_small_statistics_below_time_hint(self):
        root = tk.Tk()
        self.addCleanup(root.destroy)
        root.withdraw()
        ui = app.Analyzer(root)
        self.addCleanup(ui.close, destroy=False)
        root.update()
        hint, summary, index, *_ = ui.overview.pack_slaves()
        self.assertTrue(str(hint.cget('text')).startswith('按 PLC 本地秒时间排列'))
        self.assertIs(index, ui.seg_table.master)
        self.assertEqual(summary.winfo_class(), 'TLabel')
        self.assertEqual(str(summary.cget('text')), '未载入')

        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder)
            (path / 'rec_1.txt').write_bytes(sample(5) + sample(6) + sample(7, 0, 0, placeholder=True))
            snapshot = path / 'log_1.txt'
            snapshot.write_bytes(sample(5) + sample(6))
            ui.open_path(path)
            self.wait_for(root, lambda: ui.view is not None and not ui.busy)
            self.assertEqual(str(summary.cget('text')),
                             '2 个文件  ·  连续卷 2 行 / 1 个连续区段  ·  快照 2 行 / 1 个有效文件  ·  3 条诊断')
            ui.open_path(snapshot)
            self.wait_for(root, lambda: ui.catalog.path == snapshot.resolve() and ui.view is not None and not ui.busy)
            self.assertEqual(str(summary.cget('text')),
                             '1 个文件  ·  连续卷 0 行 / 0 个连续区段  ·  快照 2 行 / 1 个有效文件  ·  1 条诊断')

        captions = [str(w.cget('text')) for w in ui.overview.pack_slaves() if w.winfo_class() == 'TLabel']
        self.assertFalse(any('可读格式' in text for text in captions), captions)
        self.assertTrue(any('文件与时间轴诊断' in text for text in captions), captions)

    def test_remapped_entry_and_populated_exit_zero_appear_in_trend_picker(self):
        root = tk.Tk()
        self.addCleanup(root.destroy)
        ui = app.Analyzer(root)
        self.addCleanup(ui.close, destroy=False)
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / 'log_4.txt'
            data = bytearray()
            for seq in (5, 6):
                row = interactive_sample(seq)
                struct.pack_into('<h', row, 1096, 2)
                struct.pack_into('<h', row, 1110, 3)
                struct.pack_into('<h', row, 1120, 101)
                data.extend(row)
            path.write_bytes(data)
            ui.open_path(path)
            self.wait_for(root, lambda: ui.view and ui.view.channels)
            ui.controls.select(ui.extra_panel)
            ui.kind.set('入口')
            picker = ui.object_combo
            self.assertEqual(picker['values'], ('入口 0', '入口 2（槽 1）', '入口 3（槽 2）'))
            picker.current(2)
            self.wait_for(root, lambda: ui.view.channels and ui.view.channels[0].key == 'entry2_nStep')
            self.assertEqual(ui.view.blocks[0].count, 2)
            self.assertIn('入口 3（槽 2）', ui.view.channels[0].label)
            ui.kind.set('出口')
            picker.current(0)
            self.wait_for(root, lambda: ui.view.channels and ui.view.channels[0].key == 'exit0_nCuMoverId')
            self.assertEqual(list(ui.view.blocks[0].values[0]), [101, 101])
            self.assertIn('exit0_nExportID', ui.directory.keys)

    def test_station_and_io_show_recorded_ids_and_system_hides_number(self):
        root = tk.Tk()
        self.addCleanup(root.destroy)
        ui = app.Analyzer(root)
        self.addCleanup(ui.close, destroy=False)
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / 'log_1.txt'
            path.write_bytes(interactive_sample(5) + interactive_sample(6))
            ui.open_path(path)
            self.wait_for(root, lambda: ui.view and ui.view.channels)
            ui.controls.select(ui.extra_panel)
            ui.kind.set('工位')
            self.wait_for(root, lambda: ui.view.channels and ui.view.channels[0].key == 'station:2:nStep')
            picker = ui.object_combo
            self.assertTrue(picker.instate(['readonly']))
            self.assertEqual(picker['values'], ('0', '2', '3', '5', '9', '22', '63'))
            for i in (0, 63):
                picker.current(picker['values'].index(str(i)))
                self.wait_for(root, lambda: ui.view.channels and ui.view.channels[0].key == f'station:{i}:nStep')
            for kind, prefix, initial in [('入口', 'entry', 0), ('出口', 'exit', 1)]:
                ui.kind.set(kind)
                self.wait_for(root, lambda: ui.view.channels and ui.view.channels[0].key == f'{prefix}{initial}_nStep')
                self.assertEqual(picker['values'], (('入口 0', '入口 1', '入口 2') if kind == '入口' else ('出口 1', '出口 2')))
                self.assertTrue(picker.instate(['readonly']))
                picker.current(len(picker['values']) - 1)
                self.wait_for(root, lambda: ui.view.channels and ui.view.channels[0].key == f'{prefix}2_nStep')
            ui.kind.set('系统')
            self.wait_for(root, lambda: ui.view.channels and ui.view.channels[0].key == 'sys_nSysErrorCode')
            self.assertFalse(picker.winfo_ismapped())
            self.assertFalse(ui.object_selector.winfo_ismapped())
            ui.kind.set('工位')
            self.wait_for(root, lambda: ui.view.channels and ui.view.channels[0].key == 'station:63:nStep')
            self.assertTrue(picker.winfo_ismapped())
            self.assertEqual(picker.get(), '63')

    def test_switching_directory_excludes_zero_signals_but_remembers_custom_members(self):
        root = tk.Tk()
        root.withdraw()
        self.addCleanup(root.destroy)
        ui = app.Analyzer(root)
        self.addCleanup(ui.close, destroy=False)
        picker = ui.editor.tree
        self.assertFalse(picker.get_children())
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder)
            first, second = sample(5), sample(6)
            struct.pack_into('<i', first, 20 + 23*4, 9)
            struct.pack_into('<i', second, 548 + 23*4, 8)
            (path/'rec_0.txt').write_bytes(first)
            (path/'rec_1.txt').write_bytes(second)
            ui.open_path(path)
            self.wait_for(root, lambda: ui.view and not ui.busy)
            self.assertEqual(picker.get_children('group:pdo:0'), ('pdo:0:0', 'pdo:0:23'))
            self.assertEqual(picker.get_children('group:pdo:1'), ('pdo:1:23',))
            self.assertTrue(ui.pdo_buttons[53].winfo_manager())
            ui.custom_mode.set(True)
            ui.toggle_custom()
            ui.editor.toggle_check('group:pdo')
            ui.editor.add_selected()
            self.wait_for(root, lambda: ui.view and len(ui.view.channels) == 3 and not ui.busy)
            ui.source.set('连续卷 · rec_0.txt')
            self.wait_for(root, lambda: ui.view and len(ui.view.channels) == 2 and not ui.busy)
            self.assertFalse(ui.pdo_buttons[53].winfo_manager())
            self.assertNotIn('group:pdo:1', picker.get_children('group:pdo'))
            self.assertIn('pdo:1:23', ui.editor.selected.channels)
            ui.source.set('连续卷 · rec_1.txt')
            self.wait_for(root, lambda: ui.view and {c.key for c in ui.view.channels} == {'pdo:0:0', 'pdo:1:23'})

    def test_ruler_drag_and_arrows_update_exact_samples(self):
        root = tk.Tk()
        self.addCleanup(root.destroy)
        ui = app.Analyzer(root)
        self.addCleanup(ui.close, destroy=False)
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / 'log_1.txt'
            rows = [sample(i) for i in range(10, 16)]
            for i, row in enumerate(rows):
                struct.pack_into('<i', row, 20, 250+i)
            path.write_bytes(b''.join(rows))
            ui.open_path(path, period_ms=2)
            self.wait_for(root, lambda: ui.view and ui.view.count == 6)
            root.update()
            trend = ui.trend
            trend.draw()
            self.assertTrue(trend.canvas.find_withtag('ruler_handle'))
            px = lambda n: round(trend.margin + n * trend.plot_width() / 5)
            origin = (trend.lo, trend.hi)
            ui.details.select(1)  # Switch to the signal-change tab first.
            trend.press(SimpleNamespace(x=px(5), y=9))
            trend.motion(SimpleNamespace(x=px(1), y=9))
            self.assertEqual(ui.details.index(ui.details.select()), 0)
            self.assertIn('nSeq=11', ui.hit_text.get())
            self.assertEqual(ui.value_table.item(ui.value_table.get_children()[0], 'values')[-1], '251')
            self.assertEqual((trend.lo, trend.hi), origin)
            trend.release(SimpleNamespace(x=px(1), y=9))
            trend.canvas.focus_force()
            root.update()
            trend.canvas.event_generate('<Right>')
            root.update()
            self.assertIn('nSeq=12', ui.hit_text.get())
            trend.canvas.event_generate('<Left>')
            root.update()
            self.assertIn('nSeq=11', ui.hit_text.get())
            trend.xrange(-8, -4)
            trend.set_ruler(-8)
            trend.nudge(-1)
            self.assertIn('nSeq=10', ui.hit_text.get())
            self.assertEqual((trend.lo, trend.hi), (-10, -6))
