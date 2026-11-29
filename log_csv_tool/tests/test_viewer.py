import csv
import math
from pathlib import Path
import struct
import tempfile
import unittest
from array import array

from log_csv_tool import decoder as d, viewer_model as m
from test_export import STAMP, sample


class ViewerTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.folder = Path(temp.name)

    def save(self, name, *rows):
        path = self.folder / name
        path.write_bytes(b''.join(rows))
        return path

    def test_rec_gaps_break_curves_and_snapshots_are_separate(self):
        self.save('rec_7.txt', sample(10), sample(11), sample(1010, STAMP + 2))
        self.save('log_1.txt', sample(-1, 0, 0, placeholder=True), sample(11), sample(12))
        c = m.catalog(self.folder, period_ms=2)
        v = m.build_view(c, m.Scope('rec'), m.PDO)
        self.assertEqual(v.count, 3)
        self.assertEqual([b.group for b in v.blocks], ['R0001', 'R0002'])
        self.assertEqual([list(b.values[0]) for b in v.blocks], [[123456, 123456], [123456]])
        self.assertIsNone(m.nearest(v, STAMP * 1000 + 1000, 8))
        s = m.build_view(c, m.Scope('snap', 'log_1.txt'), m.PDO[:1])
        self.assertEqual(s.bounds, (-2, 0))
        hit = m.nearest(s, 0, 0)
        self.assertEqual((hit.row, hit.seq, hit.ms_raw, hit.values), (3, 12, 4, (123456.0,)))

    def test_all_60_pdo_tracks_are_independent_including_channel_29(self):
        rows = [sample(10), sample(11)]
        for scan, row in enumerate(rows):
            for bank, offset in enumerate((20, 548)):
                for i in range(30):
                    struct.pack_into('<i', row, offset + i * 4, bank * -1000 + i * 17 + scan)
        self.save('rec_0.txt', *rows)
        self.assertEqual(len(m.PDO), 60)
        self.assertEqual(len({c.key for c in m.PDO}), 60)
        selected = (m.PDO[0], m.PDO[29], m.PDO[30], m.PDO[59])
        view = m.build_view(m.catalog(self.folder), m.Scope('rec'), selected)
        self.assertEqual([list(v) for v in view.blocks[0].values], [[0, 1], [493, 494], [-1000, -999], [-507, -506]])
        self.assertIn('线体 1', selected[1].label)
        self.assertIn('线体 2', selected[3].label)

    def test_id_filter_preserves_zero_and_breaks_unrecorded_slots(self):
        missing = sample(11)
        # Same slot contains a different mover on the next cycle.
        struct.pack_into('<h', missing, 144, 84)
        zero = sample(12)
        struct.pack_into('<i', zero, 156, 0)
        self.save('rec_0.txt', sample(10), missing, zero)
        v = m.build_view(m.catalog(self.folder), m.Scope('rec'), m.mover_channels(83)[:1])
        b = v.blocks[0]
        self.assertEqual((b.values[0][0], b.values[0][2]), (-1250, 0))
        self.assertTrue(math.isnan(b.values[0][1]))
        self.assertEqual(m.display_runs(b.values[0], 0, 3, 100), [[(0, -1250)], [(2, 0)]])

    def test_mover_zero_does_not_match_unoccupied_slots(self):
        stale = sample(11)
        struct.pack_into('<h', stale, 144, 0)  # Empty ID, previous position still present.
        self.save('rec_0.txt', sample(10), stale)
        v = m.build_view(m.catalog(self.folder), m.Scope('rec'), m.mover_channels(0)[:2])
        self.assertEqual(v.count, 2)
        self.assertTrue(all(math.isnan(value) for series in v.blocks[0].values for value in series))

    def test_decimation_keeps_peak_valley_and_gap(self):
        values = array('d', [0] * 3000)
        values[123], values[124], values[500] = 9, -8, math.nan
        runs = m.display_runs(values, 0, len(values), 100)
        self.assertEqual(len(runs), 2)
        self.assertIn((123, 9), runs[0])
        self.assertIn((124, -8), runs[0])
        self.assertLess(sum(map(len, runs)), 500)

    def test_unrecorded_io_ids_do_not_expose_channels(self):
        for kind, absent in [('enter', range(3, 10)), ('exit', range(3, 10))]:
            for i in absent:
                with self.subTest(kind=kind, id=i):
                    self.assertEqual(m.io_channels(kind, i), ())
        self.assertEqual(m.io_channels('enter', 0)[0].key, 'entry0_nStep')
        self.assertEqual(m.io_channels('exit', 2)[0].key, 'exit2_nStep')

    def test_raw_slots_preserve_ids_and_zero_across_controller_mappings(self):
        a, b = sample(10), sample(11)
        line3_station7_id = 544 + 384 + 18 * 7 + 12
        for row, mid in ((a, 17), (b, 0)):
            struct.pack_into('<h', row, 16 + 128 + 2 * 32, mid)
            struct.pack_into('<h', row, line3_station7_id, 63)
            struct.pack_into('<h', row, 16 + 384 + 18 + 12, 1)
        self.save('rec_0.txt', a, b)
        picks = (
            next(c for c in m.raw_slot_channels('station', 0, 1) if c.field.endswith('nStationID')),
            next(c for c in m.raw_slot_channels('mover', 0, 2) if c.field.endswith('nMoverId')),
            next(c for c in m.station_channels(63) if c.field == 'nStationID'),
            next(c for c in m.mover_channels(17) if c.field == 'nMoverId'),
            next(c for c in m.io_channels('enter', 1) if c.field == 'nImportID'),
            next(c for c in m.io_channels('exit', 0) if c.field == 'nExportID'),
        )
        v = m.build_view(m.catalog(self.folder), m.Scope('rec'), picks)
        series = [list(a) for a in v.blocks[0].values]
        self.assertEqual(series[:3], [[1, 1], [17, 0], [63, 63]])
        self.assertEqual(series[3][0], 17)
        self.assertTrue(math.isnan(series[3][1]))
        self.assertEqual(series[4:], [[1, 1], [0, 0]])

    def test_step_events_keep_repeated_scan_duration(self):
        rows = [sample(i) for i in range(10, 15)]
        for r, step in zip(rows, [10, 11, 11, 20, 21]):
            struct.pack_into('<h', r, 1132, step)
        self.save('log_1.txt', *rows)
        v = m.build_view(m.catalog(self.folder), m.Scope('snap', 'log_1.txt'), m.io_channels('exit', 1)[:1])
        e, total = m.events(v, *v.bounds)
        self.assertEqual(total, 3)
        self.assertEqual([(x.hit.row, x.previous, x.value, x.samples) for x in e],
                         [(2, 10, 11, 2), (4, 11, 20, 1), (5, 20, 21, 1)])

    def test_export_current_window_undecimated_and_never_overwrites(self):
        self.save('log_1.txt', sample(10), sample(11), sample(12))
        v = m.build_view(m.catalog(self.folder, period_ms=2), m.Scope('snap', 'log_1.txt'), m.PDO[:2])
        out = self.folder / '趋势.csv'
        self.assertEqual(m.write_csv(out, v, -2, 0), 2)
        with out.open(encoding='utf-8-sig', newline='') as f:
            rows = list(csv.reader(f))
        self.assertIn('arnPDOActPosition[0]', rows[0][-2])
        self.assertEqual([(x[0], x[1], x[6], x[-2], x[-1]) for x in rows[1:]],
                         [('log_1.txt', '2', '-2', '123456', '0'), ('log_1.txt', '3', '0', '123456', '0')])
        with self.assertRaises(FileExistsError):
            m.write_csv(out, v, -2, 0)

    def test_modified_source_rejected_and_adjacent_files_keep_same_group(self):
        first = self.save('rec_0.txt', sample(10), sample(11))
        self.save('rec_1.txt', sample(12, STAMP + 1), sample(13, STAMP + 1))
        c = m.catalog(self.folder, period_ms=2)
        v = m.build_view(c, m.Scope('rec'), m.PDO[:1])
        self.assertEqual(v.blocks[0].end + 2, v.blocks[1].start)
        self.assertEqual(v.blocks[0].group, v.blocks[1].group)
        first.write_bytes(sample(10))
        with self.assertRaises(d.SourceChangedError):
            m.build_view(c, m.Scope('rec'), m.PDO[:1])


if __name__ == '__main__':
    unittest.main()
