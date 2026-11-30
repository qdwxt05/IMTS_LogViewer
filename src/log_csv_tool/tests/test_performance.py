from array import array
from pathlib import Path
import math
import tempfile
import tkinter as tk
import unittest
from unittest.mock import patch

from log_csv_tool import decoder as d, viewer_app as a, viewer_chart as g, viewer_model as m
from test_export import sample
from test_timing_and_total import rows
import test_viewer_gui as gui


class TrendPerformanceTests(unittest.TestCase):
    def test_large_preview_skips_interior_samples_and_keeps_gaps_and_extrema(self):
        from log_csv_tool.viewer_preview import Index

        raw = array('d', [0.0] * 7500)
        raw[0], raw[7499] = -1, 1
        raw[1147], raw[2295] = -900, 950
        raw[2998:3009] = array('d', [math.nan] * 11)
        raw[4100:6135] = array('d', [math.nan] * 2035)
        index = Index(raw)

        class Measured:
            reads = 0

            def __getitem__(self, i):
                self.reads += 1
                return raw[i]

        data = Measured()
        for start, stop in ((0, 7500), (1003, 7222)):
            data.reads = 0
            runs = index.runs(data, start, stop, 70)
            finite = [(i, v) for i, v in enumerate(raw[start:stop], start) if math.isfinite(v)]
            self.assertEqual([(r[0][0], r[-1][0]) for r in runs], [(start, 2997), (3009, 4099), (6135, stop - 1)])
            self.assertEqual((runs[0][0], runs[-1][-1]), (finite[0], finite[-1]))
            points = [p for run in runs for p in run]
            self.assertIn((1147, -900.0), points)
            self.assertIn((2295, 950.0), points)
            self.assertLess(data.reads, 700)

    def test_structural_validation_still_checks_every_strict_boolean_byte(self):
        good = sample(42)
        for off in ({1072 + i * 14 + p for i in range(6) for p in range(3)} - {1101, 1142, 1144}) | {
            base + slot * 18 + p for base in (400, 928) for slot in range(8) for p in range(5)
        }:
            with self.subTest(offset=off):
                changed = bytearray(good)
                changed[off] = 2
                self.assertFalse(d.valid_row(b'prefixed' + changed, 8))
        for off in (405, 933, 1101, 1142, 1144):
            good[off] = 255  # Alignment bytes and known raw I/O fields.
        self.assertTrue(d.valid_row(b'prefixed' + good, 8))

    def test_draw_groups_continuous_volumes_but_never_bridges_a_real_gap(self):
        root = tk.Tk()
        self.addCleanup(root.destroy)
        root.geometry('1000x540')
        trend = g.Trend(root, lambda _: None, lambda: None)
        trend.pack(fill='both', expand=True)
        root.update()
        with tempfile.TemporaryDirectory() as folder:
            p = Path(folder)
            for i, first in enumerate((0, 1000, 2200)):
                (p / f'rec_{i}.txt').write_bytes(b''.join(rows(first, 1000, 4)))
            v = m.build_view(m.catalog(p), m.Scope('rec'), m.PDO[:1])
            self.assertEqual(v.count, 3000)
            self.assertEqual([b.group for b in v.blocks], ['R0001', 'R0001', 'R0002'])
            trend.set_view(v)
            trend.draw()
            canvas = trend.canvas
            lines = [canvas.coords(i) for i in canvas.find_all() if canvas.type(i) == 'line'
                     and canvas.itemcget(i, 'fill') == g.color(m.PDO[0], 0)]
            self.assertEqual(len(lines), 2)
            self.assertLess(max(lines[0][::2]), min(lines[1][::2]))

    def test_hiding_custom_curve_reuses_loaded_samples(self):
        root = tk.Tk()
        self.addCleanup(root.destroy)
        app = a.Analyzer(root)
        self.addCleanup(app.close, destroy=False)
        app.custom_mode.set(True)
        app.toggle_custom()
        panel = app.editor.selected
        app.editor.add_keys({'pdo:0:0', 'pdo:1:29'})
        with tempfile.TemporaryDirectory() as folder:
            p = Path(folder)
            (p / 'rec_0.txt').write_bytes(b''.join(gui.interactive_rows(0, 1200, 4)))
            with patch.object(m, 'build_view', wraps=m.build_view) as load:
                app.open_path(p)
                gui.InterfaceTests.wait_for(root, lambda: app.view and len(app.view.channels) == 2 and not app.busy)
                full = app.view.blocks[0].values[0]
                panel.hidden_channels.add('pdo:1:29')
                app.editor.apply()
                gui.InterfaceTests.wait_for(root, lambda: len(app.view.channels) == 1 and not app.busy)
                self.assertIs(app.view.blocks[0].values[0], full)
                self.assertEqual(load.call_count, 1)
