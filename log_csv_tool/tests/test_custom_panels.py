import csv
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
from unittest import TestCase
from unittest.mock import patch
import tkinter as tk

from log_csv_tool import viewer_app as app
import test_viewer_gui as gui


class CustomPanelTests(TestCase):
    def open(self, folder):
        root = tk.Tk()
        self.addCleanup(root.destroy)
        ui = app.Analyzer(root)
        self.addCleanup(ui.close, destroy=False)
        folder.joinpath('rec_0.txt').write_bytes(b''.join(gui.interactive_rows(5, 1200, 4)))
        ui.open_path(folder)
        gui.InterfaceTests.wait_for(root, lambda: ui.view and not ui.busy)
        ui.tabs.select(ui.trends)
        root.update()
        return root, ui

    @staticmethod
    def click_element(root, tree, key, element):
        x, y, w, h = tree.bbox(key, '#0')
        y += h // 2
        x = next(x for x in range(x, x+w) if tree.identify_element(x, y).endswith(element))
        tree.event_generate('<Button-1>', x=x, y=y)
        tree.event_generate('<ButtonRelease-1>', x=x, y=y)
        root.update()

    def test_custom_ruler_uses_member_table_and_series_color(self):
        with TemporaryDirectory() as folder:
            root, ui = self.open(Path(folder))
            ui.custom_mode.set(True)
            ui.toggle_custom()
            editor = ui.editor
            panel = editor.selected
            key = 'pdo:0:0'
            editor.add_keys({key})
            gui.InterfaceTests.wait_for(root, lambda: ui.view and not ui.busy
                                       and tuple(c.key for c in ui.view.channels) == (key,))
            tree = editor.members
            row = f'panel:{panel.id}:{key}'
            self.assertFalse(ui.legend_box.winfo_ismapped())
            self.assertEqual(tree.cget('columns'), ('value', 'color'))
            self.assertEqual([tree.heading(col, 'text') for col in ('#0', 'value', 'color')], ['曲线', '值', '颜色'])
            ui.trend.set_ruler(ui.view.bounds[0])
            self.assertEqual(tree.set(row, 'value'), app.m.number(ui.trend.marker.values[0]))
            self.assertIn('nSeq=', editor.sample_label.cget('text'))
            with patch('log_csv_tool.viewer_panels.colorchooser.askcolor', return_value=((34, 85, 170), '#2255aa')):
                editor.choose_color(row)
            tags = tree.item(row, 'tags')
            self.assertEqual(str(tree.tag_configure(tags[0], 'foreground')), '#2255aa')
            ui.custom_mode.set(False)
            ui.toggle_custom()
            root.update()
            self.assertTrue(ui.legend_box.winfo_ismapped())

    def test_new_chart_controls_use_real_mouse_and_keyboard(self):
        with TemporaryDirectory() as folder:
            root, ui = self.open(Path(folder))
            ui.custom_mode.set(True)
            ui.toggle_custom()
            e = ui.editor
            e.toggle_picker()
            first = e.selected
            e.toggle_check('pdo:0:0')
            e.toggle_check('pdo:0:1')
            e.add_selected()
            self.assertFalse(e.checked)
            picker = e.tree
            leaf = 'pdo:0:2'
            picker.see(leaf)
            root.update()
            x,y,w,h = picker.bbox(leaf, '#0')
            y += h//2
            x = next(k for k in range(x,x+w) if picker.identify_element(k,y).endswith('text'))
            for _ in range(2):
                picker.event_generate('<ButtonPress-1>', x=x, y=y)
                picker.event_generate('<ButtonRelease-1>', x=x, y=y)
            root.update()
            self.assertIn(leaf, first.channels)
            self.assertFalse(e.checked)
            e.toggle_picker()
            second = e.new_panel()
            tree = e.members
            a,b = (f'panel:{p.id}' for p in (first,second))
            root.update()
            self.click_element(root, tree, a, 'text')
            self.click_element(root, tree, a, 'text')
            self.assertIsNotNone(e.rename_entry)
            e.rename_entry.delete(0,'end')
            e.rename_entry.insert(0,'新标题')
            e.rename_entry.focus_force()
            e.rename_entry.event_generate('<Return>')
            root.update()
            self.assertEqual(first.name,'新标题')
            if not tree.item(a, 'open'):
                self.click_element(root, tree, a, 'indicator')
            root.update()
            row = f'{a}:{leaf}'
            with patch('log_csv_tool.viewer_panels.colorchooser.askcolor', return_value=((34, 85, 170), '#2255aa')):
                e.color_squares[row].event_generate('<Button-1>')
            self.assertEqual(first.colors[leaf], '#2255aa')
            self.click_element(root, tree, row, 'text')
            tree.focus_force()
            tree.event_generate('<Delete>')
            self.assertNotIn(leaf, first.channels)
            root.update()
            def pos(iid):
                x,y,w,h = tree.bbox(iid,'#0')
                return next((k,y+h//2) for k in range(x,x+w) if tree.identify_element(k,y+h//2).endswith('text'))
            x,y = pos(b)
            dx,dy = pos(a)
            tree.event_generate('<ButtonPress-1>', x=x, y=y)
            tree.event_generate('<B1-Motion>', x=dx, y=dy)
            tree.event_generate('<ButtonRelease-1>', x=dx, y=dy)
            root.update()
            self.assertEqual(tree.get_children(), (b,a))
            tree.focus_force()
            tree.event_generate('<Delete>')
            self.assertEqual(tree.get_children(), (a,))
            vertical = ui.plot_split
            height = ui.event_bottom.winfo_height()
            self.assertLess(ui.plot_tools.winfo_rooty() + ui.plot_tools.winfo_height(),
                            ui.trend.canvas.winfo_rooty())
            vertical.sashpos(0, vertical.sashpos(0)-65)
            root.update()
            self.assertGreater(ui.event_bottom.winfo_height(),height+45)

    def test_canvas_title_drag_scrolls_without_pointer_motion(self):
        with TemporaryDirectory() as folder:
            root, ui = self.open(Path(folder))
            ui.custom_mode.set(True)
            ui.toggle_custom()
            e, plot = ui.editor, ui.trend
            e.new_panel()
            e.new_panel()
            e.page_size.set('1')
            e.apply()
            root.update()
            plot.draw()
            canvas = plot.canvas
            first = e.panels[0].id
            x = plot.margin + 20
            y = round(sum(plot.panel_headers[first]) / 2)
            bounds = plot.lo, plot.hi, plot.ruler_x
            canvas.event_generate('<ButtonPress-1>', x=x, y=y)
            edge = canvas.winfo_height() - 10
            canvas.event_generate('<B1-Motion>', x=x, y=edge)
            gui.InterfaceTests.wait_for(root, lambda: plot.visible_panel_ids() == (e.panels[2].id,))
            self.assertTrue(canvas.find_withtag('panel_target'))
            canvas.event_generate('<ButtonRelease-1>', x=x, y=edge)
            self.assertIsNone(plot.panel_drag_timer)
            self.assertEqual(e.panels[-1].id, first)
            self.assertEqual((plot.lo, plot.hi, plot.ruler_x), bounds)
            e.page_size.set('12')
            e.apply()
            self.assertEqual(plot.panels_per_page, 12)
            self.assertEqual(len(plot.visible_panel_ids()), 3)

    def test_grouped_visibility_menu_keeps_independent_curves_and_add_target(self):
        with TemporaryDirectory() as t:
            root, ui = self.open(Path(t))
            ui.custom_mode.set(True)
            ui.toggle_custom()
            editor = ui.editor
            tree = editor.members
            pdo, system = 'pdo:1:0', 'sys_nSysErrorCode'
            first = editor.selected
            editor.toggle_check(pdo)
            editor.toggle_check(system)
            editor.add_selected()
            second = editor.new_panel()
            editor.toggle_check(pdo)
            editor.add_selected()
            a, b = f'panel:{first.id}', f'panel:{second.id}'
            ap, ae, bp = f'{a}:{pdo}', f'{a}:{system}', f'{b}:{pdo}'

            def wait_channels(*keys):
                gui.InterfaceTests.wait_for(root, lambda: ui.view and not ui.busy
                    and {ch.key for ch in ui.view.channels} == set(keys))
                self.assertEqual({ch.key for ch in ui.value_channels}, set(keys))

            wait_channels(pdo, system)
            self.assertEqual(tree.get_children(), (a, b))
            self.assertCountEqual(tree.get_children(a), (ap, ae))
            self.assertEqual(tree.get_children(b), (bp,))
            self.assertEqual(set(ui.trend.visible_panel_ids()), {first.id, second.id})
            if tree.item(a, 'open'):
                self.click_element(root, tree, a, 'indicator')
            self.click_element(root, tree, a, 'indicator')
            self.assertTrue(first.shown)
            self.assertTrue(tree.item(a, 'open'))
            self.click_element(root, tree, ap, 'image')
            self.assertEqual(dict(ui.trend.panels[0][2]).keys(), {system})
            self.assertEqual(dict(ui.trend.panels[1][2]).keys(), {pdo})
            self.assertEqual(tree.item(ap, 'image'), (str(editor.check_images[False]),))
            wait_channels(pdo, system)

            self.click_element(root, tree, a, 'image')
            self.assertEqual(ui.trend.visible_panel_ids(), (second.id,))
            wait_channels(pdo)
            self.click_element(root, tree, a, 'image')
            wait_channels(pdo, system)
            self.assertEqual(first.hidden_channels, {pdo})
            self.assertEqual(dict(ui.trend.panels[0][2]).keys(), {system})

            tree.focus(ae)
            tree.focus_force()
            tree.event_generate('<KeyPress-space>')
            root.update()
            wait_channels(pdo)
            self.assertTrue(first.shown)
            self.assertEqual(ui.trend.panels[0][2], ())

            self.click_element(root, tree, a, 'text')
            self.assertIs(editor.selected, first)
            editor.toggle_check('entry0_nStep')
            editor.add_selected()
            wait_channels(pdo, 'entry0_nStep')
            self.assertEqual(set(first.channels), {pdo, system, 'entry0_nStep'})
            self.assertEqual(set(second.channels), {pdo})
            self.assertEqual(first.hidden_channels, {pdo, system})
            self.assertTrue(tree.item(a, 'open'))
            tree.selection_set(ap)
            tree.focus(ap)
            root.update()
            editor.remove_channels()
            self.assertFalse(tree.exists(ap))
            self.assertEqual(first.hidden_channels, {system})
            editor.toggle_check(pdo)
            editor.add_selected()
            self.assertEqual(dict(ui.trend.panels[0][2]).keys(), {pdo, 'entry0_nStep'})

    def test_folded_variable_picker_adds_channels_and_custom_panels_scroll_and_reorder(self):
        with TemporaryDirectory() as t:
            root, ui = self.open(Path(t))
            self.assertIn('4 ms', ui.period_text.get())
            ui.custom_mode.set(True)
            ui.toggle_custom()
            root.update()
            editor = ui.editor
            self.assertFalse(editor.picker_body.winfo_ismapped())
            editor.toggle_picker()
            root.update()
            self.assertTrue(editor.picker_body.winfo_ismapped())
            editor.toggle_check('pdo:1:0')
            editor.toggle_check('sys_nSysErrorCode')
            editor.add_selected()
            editor.toggle_picker()
            first = editor.selected
            gui.InterfaceTests.wait_for(root, lambda: ui.view and len(ui.view.channels) == 2 and not ui.busy)
            self.assertEqual(set(first.channels), {'pdo:1:0', 'sys_nSysErrorCode'})
            editor.members.selection_set(f'panel:{first.id}:pdo:1:0')
            with patch('log_csv_tool.viewer_panels.colorchooser.askcolor', return_value=((34, 85, 170), '#2255aa')):
                editor.choose_color()
            self.assertEqual(first.colors['pdo:1:0'], '#2255aa')
            second = editor.new_panel()
            third = editor.new_panel()
            editor.toggle_check('entry0_nStep')
            editor.add_selected()
            gui.InterfaceTests.wait_for(root, lambda: ui.view and len(ui.view.channels) == 3 and not ui.busy)
            editor.page_size.set('2')
            editor.apply()
            t = ui.trend
            root.update()
            t.draw()
            self.assertEqual(t.visible_panel_ids(), (first.id, second.id))
            before = (t.lo, t.hi, t.ruler_x)
            t.scroll_panels('scroll', 1, 'units')
            t.draw()
            self.assertEqual(t.visible_panel_ids(), (second.id, third.id))
            x = t.margin + 4
            point = lambda id: SimpleNamespace(x=x, y=sum(t.panel_headers[id]) / 2)
            t.press(point(third.id))
            t.motion(point(second.id))
            t.release(point(second.id))
            t.draw()
            self.assertEqual([p.id for p in editor.panels], [first.id, third.id, second.id])
            self.assertEqual(editor.members.get_children(), tuple(f'panel:{p.id}' for p in editor.panels))
            self.assertEqual((t.lo, t.hi, t.ruler_x), before)
            editor.toggle_member_visibility(f'panel:{third.id}')
            gui.InterfaceTests.wait_for(root, lambda: ui.view and len(ui.view.channels) == 2 and not ui.busy)
            self.assertEqual(t.visible_panel_ids(), (first.id, second.id))

    def test_picker_checks_collapsed_groups_and_disclosure_does_not_check(self):
        with TemporaryDirectory() as t:
            root, ui = self.open(Path(t))
            ui.custom_mode.set(True)
            ui.toggle_custom()
            editor = ui.editor
            editor.toggle_picker()
            tree = editor.tree
            root.update()

            pdo, line = 'group:pdo', 'group:pdo:1'
            keys = {f'pdo:1:{i}' for i in range(30)}
            self.click_element(root, tree, pdo, 'indicator')
            self.assertTrue(tree.item(pdo, 'open'))
            self.assertEqual(editor.checked, set())
            self.assertFalse(tree.item(line, 'open'))
            self.click_element(root, tree, line, 'image')
            self.assertEqual(editor.checked, keys)
            self.assertEqual(tree.item(pdo, 'image'), (str(editor.check_images[None]),))
            self.assertEqual(tree.item(line, 'image'), (str(editor.check_images[True]),))

            tree.item(line, open=True)
            tree.focus('pdo:1:0')
            tree.focus_force()
            tree.event_generate('<KeyPress-space>')
            root.update()
            self.assertEqual(editor.checked, keys - {'pdo:1:0'})
            self.assertEqual(tree.item(line, 'image'), (str(editor.check_images[None]),))
            tree.item(line, open=False)
            editor.toggle_check(line)
            self.assertEqual(editor.checked, keys)
            editor.toggle_check(pdo)
            self.assertEqual(len(editor.checked), 60)
            editor.toggle_check(pdo)
            self.assertFalse(editor.checked)
            editor.toggle_check(line)
            editor.toggle_check('group:system')
            editor.add_selected()
            wanted = keys | {ch.key for ch in app.m.SYSTEM}
            gui.InterfaceTests.wait_for(root, lambda: ui.view and len(ui.view.channels) == len(wanted) and not ui.busy)
            self.assertEqual(set(editor.selected.channels), wanted)
            editor.add_selected()
            self.assertEqual(set(editor.selected.channels), wanted)

    def test_custom_layout_keeps_default_sash_and_right_pane(self):
        with TemporaryDirectory() as t:
            root, ui = self.open(Path(t))
            split = ui.trend_content
            before = split.panes()
            width = split.sashpos(0)
            self.assertLess(width, split.winfo_width() // 3)
            ui.custom_mode.set(True)
            ui.toggle_custom()
            root.update()
            self.assertEqual(split.panes(), before)
            self.assertEqual(split.sashpos(0), width)
            self.assertEqual(str(ui.editor.master), before[0])
            self.assertEqual(str(ui.event_split.master), before[1])
            self.assertIs(ui.plot_split.master, ui.event_split)
            self.assertIs(ui.trend.master, ui.plot_split)
            self.assertIs(ui.event_bottom.master, ui.plot_split)
            self.assertTrue(ui.editor.winfo_ismapped())
            self.assertFalse(ui.controls.winfo_ismapped())
            ui.editor.toggle_picker()
            root.update()
            left_before = ui.editor.tree.winfo_width()
            split.sashpos(0, width + 130)
            root.update()
            self.assertGreater(ui.editor.tree.winfo_width(), left_before + 100)
            self.assertEqual(split.sashpos(0), width + 130)
            ui.custom_mode.set(False)
            ui.toggle_custom()
            root.update()
            self.assertFalse(ui.editor.winfo_ismapped())
            self.assertTrue(ui.controls.winfo_ismapped())
            self.assertEqual(split.sashpos(0), width + 130)

    def test_total_export_menu_uses_selected_segment_not_plot(self):
        with TemporaryDirectory() as t:
            folder = Path(t)
            root, ui = self.open(folder)
            ui.tabs.select(ui.overview)
            ui.seg_table.selection_set(ui.seg_table.get_children()[0])
            path = folder/'output.csv'
            with patch.object(app.filedialog, 'asksaveasfilename', return_value=str(path)):
                self.assertEqual(ui.total_menu.entrycget(1, 'state'), 'normal')
                ui.total_menu.invoke(0)
                gui.InterfaceTests.wait_for(root, lambda: not ui.busy)
            with path.open(encoding='utf-8-sig', newline='') as f:
                csv_rows = list(csv.DictReader(f))
            self.assertEqual(len(csv_rows), 1200)
            self.assertEqual(csv_rows[1]['scan_period_ms'], '4')
            self.assertEqual(csv_rows[1]['elapsed_est_ms'], '4')
            self.assertIn('line3_pdo29', csv_rows[0])
