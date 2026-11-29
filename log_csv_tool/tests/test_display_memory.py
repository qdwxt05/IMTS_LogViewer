from datetime import datetime
import json
import re
from pathlib import Path
from tempfile import TemporaryDirectory
import tkinter as tk
import unittest
from unittest.mock import patch

from log_csv_tool import viewer_app as app
import test_viewer_gui as gui


class DisplayMemoryTests(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.folder = Path(temp.name)
        self.current = self.folder / 'IMTS_显示配置.json'

    def launch(self):
        root = tk.Tk()
        root.geometry('1260x780')
        ui = app.Analyzer(root, config_dir=self.folder)
        self.addCleanup(lambda: ui.close() if not ui.closed else None)
        root.update()
        return ui

    def test_remember_normal_and_custom_display_between_runs(self):
        log = self.folder / 'rec_0.txt'
        log.write_bytes(b''.join(gui.interactive_rows(0, 1200, 4)))
        ui = self.launch()
        ui.open_path(log)
        gui.InterfaceTests.wait_for(ui.root, lambda: ui.view is not None and not ui.busy)
        ui.tabs.select(ui.trends)
        ui.controls.select(ui.extra_panel)
        ui.kind.set('工位')
        ui.object_ids['工位'].set('22')
        ui.root.update()
        ui.extra_vars[0][1].set(False)
        ui.extra_vars[-1][1].set(True)
        ui.object_ids['工位'].set('5')
        ui.root.update()
        ui.extra_vars[1][1].set(False)
        ui.pdo_vars[59].set(True)
        ui.var_split.set(False)
        ui.set_split()
        ui.custom_mode.set(True)
        ui.toggle_custom()
        e = ui.editor
        first = e.selected
        e.add_keys({'pdo:0:1', 'pdo:1:29'})
        first.name = '预热 · 线体 1'
        first.colors['pdo:0:1'] = '#123456'
        first.hidden_channels.add('pdo:1:29')
        second = e.new_panel()
        e.add_keys({'sys_nSysErrorCode'})
        second.shown = False
        e.move(second.id, first.id)
        e.page_size.set('7')
        e.toggle_picker()
        ui.details.select(1)
        ui.root.update()
        positions = (310,210)
        for pane, pos in zip((ui.trend_content, ui.plot_split), positions):
            pane.sashpos(0, pos)
            pane.event_generate('<ButtonRelease-1>', x=pos, y=pos)
        ui.root.update()
        self.assertTrue(self.current.is_file(), 'changes are written before close')
        ui.close()

        ui = self.launch()
        self.assertEqual(ui.tabs.select(), str(ui.trends))
        self.assertEqual(ui.details.index('current'), 1)
        self.assertEqual(tuple(p.sashpos(0) for p in (ui.trend_content, ui.plot_split)), positions)
        self.assertTrue(ui.custom_mode.get())
        self.assertFalse(ui.trend.split)
        self.assertTrue(ui.pdo_vars[59].get())
        e = ui.editor
        second, first = e.panels
        self.assertTrue(e.picker_body.winfo_manager())
        self.assertEqual(e.active_id, second.id)
        self.assertFalse(second.shown)
        self.assertEqual(tuple(second.channels), ('sys_nSysErrorCode',))
        self.assertEqual(first.name, '预热 · 线体 1')
        self.assertEqual(first.colors['pdo:0:1'], '#123456')
        self.assertEqual(first.hidden_channels, {'pdo:1:29'})
        self.assertEqual(ui.trend.panels_per_page, 7)
        self.assertEqual(ui.trend.panels, ((first.id, first.name, ()),))
        ui.open_path(log)
        gui.InterfaceTests.wait_for(ui.root, lambda: ui.view is not None and not ui.busy)
        self.assertEqual([c.key for c in ui.view.channels], ['pdo:0:1'])
        self.assertEqual(ui.trend.panels, ((first.id, first.name, (('pdo:0:1', '#123456'),)),))
        self.assertNotIn(str(log), self.current.read_text(encoding='utf-8'))
        ui.custom_mode.set(False)
        ui.toggle_custom()
        self.assertEqual(ui.controls.select(), str(ui.extra_panel))
        self.assertEqual(ui.kind.get(), '工位')
        self.assertEqual(ui.object_ids['工位'].get(), '5')
        self.assertFalse(ui.extra_vars[1][1].get())
        ui.object_ids['工位'].set('22')
        ui.root.update()
        self.assertFalse(ui.extra_vars[0][1].get())
        self.assertTrue(ui.extra_vars[-1][1].get())

    def test_backup_restore_and_invalid_input_preserves_current_state(self):
        ui = self.launch()
        ui.tabs.select(ui.trends)
        ui.root.update()
        buttons = [w.cget('text') for w in (ui.backup_btn, ui.restore_btn, ui.save_btn)]
        self.assertEqual(buttons[:2], ['备份配置', '恢复配置'])
        self.assertLess(ui.backup_btn.winfo_rootx(), ui.restore_btn.winfo_rootx())
        self.assertLess(ui.restore_btn.winfo_rootx(), ui.save_btn.winfo_rootx())
        ui.pdo_vars[29].set(True)
        with patch('log_csv_tool.viewer_config.datetime') as clock:
            clock.now.return_value = datetime(2026, 11, 26, 1, 2, 3)
            ui.backup_btn.invoke()
            ui.backup_btn.invoke()
        backups = sorted(self.folder.glob('IMTS_配置备份_*.json'))
        self.assertEqual([p.name for p in backups],
                         ['IMTS_配置备份_20261126_010203.json', 'IMTS_配置备份_20261126_010203_01.json'])
        self.assertTrue(re.fullmatch(r'IMTS_配置备份_\d{8}_\d{6}(?:_\d+)?\.json', backups[0].name))
        self.assertEqual(backups[0].read_bytes(), backups[1].read_bytes())
        ui.pdo_vars[29].set(False)
        ui.root.update()
        with patch.object(app.filedialog, 'askopenfilename', return_value=str(backups[0])) as choose:
            ui.restore_btn.invoke()
            self.assertEqual(Path(choose.call_args.kwargs['initialdir']), self.folder)
        self.assertTrue(ui.pdo_vars[29].get())
        self.assertEqual(self.current.read_bytes(), backups[0].read_bytes())
        old = self.current.read_bytes()
        malformed = self.folder / 'bad.json'
        bad = json.loads(old)
        bad['display']['panels'][0]['shown'] = 'false'
        malformed.write_text(json.dumps(bad), encoding='utf-8')
        with patch.object(app.filedialog, 'askopenfilename', return_value=str(malformed)), \
             patch.object(app.messagebox, 'showerror') as warning:
            ui.restore_btn.invoke()
            warning.assert_called_once()
        self.assertTrue(ui.pdo_vars[29].get())
        self.assertEqual(self.current.read_bytes(), old)

    def test_toolbar_keeps_all_actions_visible_at_minimum_window_size(self):
        ui = self.launch()
        ui.tabs.select(ui.trends)
        ui.root.minsize(800, 550)
        for width in (990, 800, 1260):
            with self.subTest(width=width):
                ui.root.geometry(f'{width}x620')
                ui.root.update()
                self.assertTrue(all(w.winfo_ismapped() and w.winfo_width() >= w.winfo_reqwidth()
                                    for w in (*ui.plot_tools.pack_slaves(), ui.backup_btn, ui.restore_btn, ui.save_btn)))
                if width == 1260:
                    self.assertLess(abs(ui.plot_tools.winfo_rooty() - ui.save_btn.winfo_rooty()), 5)

    def test_close_flushes_last_change_without_waiting_for_idle(self):
        ui = self.launch()
        ui.pdo_vars[29].set(True)
        ui.close()
        ui = self.launch()
        self.assertTrue(ui.pdo_vars[29].get())

    def test_failed_restore_does_not_change_current_file_or_live_ui(self):
        ui = self.launch()
        ui.backup_btn.invoke()
        backup, = self.folder.glob('IMTS_配置备份_*.json')
        ui.pdo_vars[29].set(True)
        ui.root.update()
        old = self.current.read_bytes()
        with patch.object(app.filedialog, 'askopenfilename', return_value=str(backup)), \
             patch('log_csv_tool.viewer_config.os.replace', side_effect=PermissionError('read only')), \
             patch.object(app.messagebox, 'showerror') as warning:
            ui.restore_btn.invoke()
            warning.assert_called_once()
        self.assertTrue(ui.pdo_vars[29].get())
        self.assertEqual(self.current.read_bytes(), old)

    def test_corrupt_startup_keeps_bad_file_and_uses_defaults(self):
        self.current.write_bytes(b'{broken json')
        ui = self.launch()
        self.assertIn('配置', ui.status.get())
        self.assertFalse(ui.pdo_vars[29].get())
        ui.close()
        self.assertEqual(self.current.read_bytes(), b'{broken json')

    def test_failed_write_does_not_replace_current_config(self):
        ui = self.launch()
        ui.pdo_vars[29].set(True)
        ui.root.update()
        old = self.current.read_bytes()
        with patch('log_csv_tool.viewer_config.os.replace', side_effect=PermissionError('read only')):
            ui.pdo_vars[29].set(False)
            ui.root.update()
            self.assertTrue('无法' in ui.status.get() or '失败' in ui.status.get())
            self.assertEqual(self.current.read_bytes(), old)
            self.assertEqual(tuple(self.folder.iterdir()), (self.current,))
