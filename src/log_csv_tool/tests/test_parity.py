import math
import struct
import tempfile
import sys
import unittest
from pathlib import Path
from unittest.mock import patch
import tkinter as tk

from log_csv_tool import viewer_app as app, viewer_model as m
from test_export import sample
import test_viewer_gui as gui


def write_fixture(folder):
    rows = [sample(n) for n in (5, 6, 7)]
    for row, ident in zip(rows, (4, 7, 4)):
        struct.pack_into('<h', row, 1096, ident)  # entry slot 1 ID
        struct.pack_into('<h', row, 1110, 4)     # same ID, entry slot 2
        struct.pack_into('<h', row, 1112, 11)
        struct.pack_into('<h', row, 1120, 101)   # populated zero-ID exit
    file = folder / 'rec_0.txt'
    file.write_bytes(b''.join(rows))
    return file


class ParityModelTests(unittest.TestCase):
    def test_inspection_id_binding_defaults_and_coverage(self):
        from log_csv_tool import viewer_inspection as ins
        with tempfile.TemporaryDirectory() as tmp:
            file = write_fixture(Path(tmp))
            cat = m.catalog(file, period_ms=4)
            scope = m.Scope('rec')
            directory = cat.directory(scope)
            groups = ins.sections('入口', directory)
            self.assertEqual([g.name for g in groups], ['入口 ID 4', '入口 ID 7', '原始槽位'])
            self.assertEqual(ins.initial_keys('入口', groups), {c.key for c in groups[0].channels})
            cols = {c.key: list(m.build_view(cat, scope, [c]).blocks[0].values[0])
                    for c in groups[0].channels if c.key.endswith('nImportID')}
            self.assertEqual(len(cols), 2)
            self.assertTrue(math.isnan(cols['entry:4:1:nImportID'][1]))
            self.assertEqual(cols['entry:4:2:nImportID'], [4, 4, 4])
            exits = ins.sections('出口', directory)
            zero = next(c for c in exits[0].channels if c.key.endswith('nExportID'))
            v = m.build_view(cat, scope, [zero])
            self.assertEqual(ins.coverage(v), ('全零',))
            extra = m.mover_channels(12)
            devices = ins.sections('动子', directory, extra)
            self.assertEqual([g.name for g in devices][:2], ['动子 ID 12', '动子 ID 83'])
            self.assertIn('mover:83:nMoverId', ins.initial_keys('动子', devices))
            self.assertEqual(ins.coverage(m.build_view(cat, scope, [extra[0]])), ('无有效数据',))
            pdo = ins.sections('线体 2 PDO', directory)
            self.assertEqual(len(pdo[0].channels), 30)
            self.assertEqual(ins.initial_keys('线体 2 PDO', pdo), {c.key for c in m.PDO[30:34]})

    def test_compact_blocks_preserve_export_values_and_keep_zero_fast(self):
        from log_csv_tool import viewer_inspection as ins
        with tempfile.TemporaryDirectory() as tmp:
            file = write_fixture(Path(tmp))
            cat = m.catalog(file, period_ms=4)
            scope = m.Scope('rec')
            groups = ins.sections('线体 1 PDO', cat.directory(scope))
            view, states = ins.read_category(cat, scope, groups, lambda _: None)
            i = states.index('全零')
            trace = view.blocks[0].values[i]
            self.assertIsInstance(trace, m.ConstantTrace)
            self.assertEqual(trace.runs(trace, 0, 3, 100), [[(0, 0), (2, 0)]])
            out = Path(tmp) / 'selected.csv'
            self.assertEqual(m.write_csv(out, ins.visible_view(view, {view.channels[i].key}), *view.bounds), 3)
            self.assertEqual(out.read_text(encoding='utf-8-sig').splitlines()[-1].split(',')[-1], '0')

    def test_jump_search_includes_non_pdo_continuous_traces_when_requested(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            rows = [sample(i) for i in (5, 6, 7)]
            key = 'line0_mover0_nCuPos'
            off, writer = m.FIELDS[key]
            for i, row in enumerate(rows):
                writer.pack_into(row, off, i)
            file = folder / 'rec_0.txt'
            file.write_bytes(b''.join(rows))
            cat = m.catalog(file, period_ms=4)
            channel = next(c for c in m.raw_slot_channels('mover', 0, 0) if c.key == key)
            view = m.build_view(cat, m.Scope('rec'), [channel, m.PDO[0]])
            changes, count = m.events(view, *view.bounds, include_continuous=True)
            self.assertEqual(count, 2)
            self.assertEqual({e.channel.key for e in changes}, {key})


class ParityInterfaceTests(unittest.TestCase):
    def test_repository_launch_uses_reorganized_source_and_asset_paths(self):
        self.assertEqual(app.ROOT, Path(__file__).resolve().parents[3])
        self.assertEqual(app.ASSETS, app.ROOT / 'src')
        self.assertTrue((app.ASSETS / '1.ico').is_file())

    def test_inspection_keeps_hidden_ruler_value_and_manual_view(self):
        with tempfile.TemporaryDirectory() as tmp:
            write_fixture(Path(tmp))
            root = tk.Tk()
            ui = app.Analyzer(root)
            try:
                ui.open_path(Path(tmp))
                gui.InterfaceTests.wait_for(root, lambda: ui.view is not None and not ui.busy)
                original = ui.view
                ui.tabs.select(ui.inspection)
                ui.inspection.category.set('入口')
                gui.InterfaceTests.wait_for(root, lambda: ui.inspection.view is not None and not ui.busy)
                page = ui.inspection
                iid = 'entry:4:2:nImportID'
                page.toggle(iid)
                self.assertNotIn(iid, page.checked)
                page.trend.set_ruler(page.view.bounds[0])
                self.assertEqual(page.tree.set(iid, 'value'), '4')
                self.assertIs(ui.view, original)
            finally:
                ui.close()

    def test_dock_toggle_and_add_search_results(self):
        root = tk.Tk()
        ui = app.Analyzer(root)
        try:
            ui.tabs.select(ui.trends)
            root.update()
            self.assertIs(ui.value_table.master.master.master, ui.default_controls)
            self.assertIs(ui.event_query.master, ui.event_toggle.master)
            self.assertIs(ui.event_query.master, ui.event_move.master)
            self.assertIn(str(ui.event_bottom), ui.plot_split.panes())
            self.assertEqual(ui.event_body.pack_info()['in'], ui.event_bottom)
            ui.set_event_dock('right')
            self.assertIn(str(ui.event_right), ui.event_split.panes())
            self.assertNotIn(str(ui.event_bottom), ui.plot_split.panes())
            self.assertEqual(ui.event_body.pack_info()['in'], ui.event_right)
            ui.toggle_events()
            root.update()
            self.assertNotIn(str(ui.event_right), ui.event_split.panes())
            self.assertFalse(ui.event_results.winfo_ismapped())
            self.assertTrue(ui.event_toggle.winfo_ismapped())
            ui.toggle_events()
            self.assertIn(str(ui.event_right), ui.event_split.panes())
            ui.set_event_dock('bottom')
            self.assertIn(str(ui.event_bottom), ui.plot_split.panes())
            ui.editor.set_directory(None)
            ui.editor.query.set('nSysErrorCode')
            ui.editor.add_results()
            self.assertEqual(list(ui.editor.selected.channels), ['sys_nSysErrorCode'])
        finally:
            ui.close()

    @unittest.skipUnless(sys.platform == 'win32', 'Windows native drop')
    def test_native_unicode_drop_reaches_analyzer_and_multi_drop_is_rejected(self):
        import ctypes as c
        from ctypes import wintypes as w
        from log_csv_tool.viewer_windows import FileDrop, WM_DROPFILES

        def api(dll, name, result, *args):
            fn = getattr(dll, name)
            fn.argtypes, fn.restype = args, result
            return fn

        kernel = c.WinDLL('kernel32', use_last_error=True)
        user = c.WinDLL('user32', use_last_error=True)
        alloc = api(kernel, 'GlobalAlloc', w.HGLOBAL, w.UINT, c.c_size_t)
        lock = api(kernel, 'GlobalLock', c.c_void_p, w.HGLOBAL)
        unlock = api(kernel, 'GlobalUnlock', w.BOOL, w.HGLOBAL)
        send = api(user, 'SendMessageW', c.c_ssize_t, w.HWND, w.UINT, c.c_size_t, c.c_ssize_t)

        def drop(target, paths):
            data = struct.pack('<IiiII', 20, 0, 0, 0, 1) + ('\0'.join(map(str, paths)) + '\0\0').encode('utf-16le')
            handle = alloc(2, len(data))
            self.assertTrue(handle)
            address = lock(handle)
            self.assertTrue(address)
            c.memmove(address, data, len(data))
            unlock(handle)
            send(target, WM_DROPFILES, handle, 0)  # DragFinish owns the handle after dispatch.

        with tempfile.TemporaryDirectory() as tmp:
            directory = Path(tmp) / '样本 空格'
            directory.mkdir()
            file = write_fixture(directory)
            root = tk.Tk()
            ui = app.Analyzer(root)
            try:
                ui.file_drop = FileDrop(root, ui.dropped)
                drop(ui.file_drop.hwnd, [file, file])
                root.update()
                self.assertIn('每次', ui.status.get())
                self.assertIsNone(ui.catalog)
                drop(ui.file_drop.hwnd, [file])
                gui.InterfaceTests.wait_for(root, lambda: ui.view and not ui.busy)
                self.assertTrue(ui.catalog.path.samefile(file))
            finally:
                ui.close()

    def test_safe_mode_cannot_read_or_write_saved_config(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = tk.Tk()
            with patch.object(app.config.ConfigStore, 'read', side_effect=AssertionError('read')):
                ui = app.Analyzer(root, config_dir=Path(tmp), safe_mode=True)
            try:
                self.assertIsNone(ui.config)
                self.assertIn('安全启动', ui.status.get())
                ui.queue_config()
                root.update()
                self.assertEqual(list(Path(tmp).iterdir()), [])
            finally:
                ui.close()
