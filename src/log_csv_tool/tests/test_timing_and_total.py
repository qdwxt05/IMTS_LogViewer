import csv
from collections import Counter
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from log_csv_tool import decoder as d, viewer_model as m
from test_export import STAMP, sample


def rows(start, count, period):
    return (sample(seq, STAMP + seq * period // 1000, 999) for seq in range(start, start + count))


class TimingAndTotalTests(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.folder = Path(temp.name)

    def write(self, name, data):
        path = self.folder / name
        path.write_bytes(b''.join(data))
        return path

    def test_auto_period_stitches_adjacent_volumes_without_bridging_real_gap(self):
        for period in (2, 4, 10):
            with self.subTest(period=period):
                stride = 5 * (1000 // period)
                stride += 37  # file boundary inside a PLC second
                self.write('rec_0.txt', rows(10, stride, period))
                self.write('rec_1.txt', rows(10 + stride, stride, period))
                self.write('rec_3.txt', rows(30 + 2 * stride, 3, period))
                c = m.catalog(self.folder)
                self.assertEqual(c.period_ms, period)
                self.assertEqual(Counter(i.code for i in c.issues if i.code != 'SHORT_FILE'), {'STREAM_GAP': 1})
                v = m.build_view(c, m.Scope('rec'), m.PDO[:1])
                self.assertEqual([b.group for b in v.blocks], ['R0001', 'R0001', 'R0002'])
                a, b, _ = v.blocks
                self.assertEqual(b.start - a.end, period)
                self.assertEqual(m.nearest(v, b.start + period, 0).seq, 11 + stride)
                self.assertEqual(m.window(b, b.start, b.start + period), (0, 2))

    def test_short_and_mixed_periods_are_unknown_and_can_be_overridden(self):
        a = self.write('rec_0.txt', rows(1, 3, 4))
        short = m.catalog(a)
        self.assertIsNone(short.period_ms)
        self.assertEqual(m.build_view(short, m.Scope('rec'), m.PDO[:1]).bounds, (0, 2))
        self.assertEqual(m.catalog(a, period_ms=4).period_ms, 4)
        self.write('rec_0.txt', rows(1000, 1500, 4))
        self.write('rec_1.txt', rows(2500, 600, 10))
        self.assertIsNone(m.catalog(self.folder).period_ms)

    def test_conflicting_snapshot_period_is_not_silently_applied(self):
        self.write('rec_0.txt', rows(0, 1500, 4))
        self.write('log_1.txt', rows(0, 620, 10))
        self.assertIsNone(m.catalog(self.folder).period_ms)

    def test_snapshot_alone_can_provide_period(self):
        snap = self.write('log_1.txt', rows(0, 620, 10))
        c = m.catalog(snap)
        self.assertEqual(c.period_ms, 10)
        self.assertEqual(m.build_view(c, m.Scope('snap', snap.name), m.PDO[:1]).bounds, (-6190, 0))

    def test_non_binary_io_values_keep_timeline_and_raw_total_csv(self):
        fields = ('entry2_bAllowEnter', 'exit2_bRequestExit_raw_unreliable', 'exit2_bAllowExit')
        for observed in (120, 128):
            with self.subTest(observed=observed):
                data = list(rows(0, 1500, 4))
                data[2][1101], data[4][1101] = 31, 21
                for row in data:
                    row[1142] = row[1144] = observed
                source = self.write('rec_0.txt', data)
                self.assertTrue(d.valid_row(data[2]))
                c = m.catalog(source)
                self.assertEqual(c.period_ms, 4)
                self.assertEqual(Counter(i.code for i in c.issues), {'SHORT_FILE': 1, 'NON_BINARY_IO_VALUE': 3})
                warnings = [i for i in c.issues if i.code == 'NON_BINARY_IO_VALUE']
                self.assertEqual([(i.first_row, i.last_row) for i in warnings], [(3, 5), (1, 1500), (1, 1500)])
                for issue, field, count, values in zip(warnings, fields, (2, 1500, 1500), ('21, 31', str(observed), str(observed))):
                    self.assertEqual(issue.detail, f'{field}: {count} non-binary samples; raw values: {values}; rows retained')
                channels = {ch.key: ch for ch in (*m.io_channels('enter', 2), *m.io_channels('exit', 2))}
                v = m.build_view(c, m.Scope('rec'), tuple(channels[f] for f in fields))
                origin = STAMP * 1000
                self.assertEqual((len(v.blocks), v.count, v.bounds), (1, 1500, (origin, origin + 5996)))
                self.assertEqual(m.nearest(v, origin + 8, 0).values, (31, observed, observed))
                out = self.folder / f'raw-{observed}.csv'
                self.assertEqual(m.write_total_csv(out, c), 1500)
                with out.open(encoding='utf-8-sig', newline='') as f:
                    result = csv.DictReader(f)
                    self.assertEqual(len(result.fieldnames), 456)
                    exported = list(result)
                self.assertEqual([exported[2][field] for field in fields], ['31', str(observed), str(observed)])

    def test_total_csv_is_one_sample_per_row_fixed_field_set(self):
        self.write('rec_0.txt', [sample(1), sample(2), sample(4)])
        self.write('rec_1.txt', [sample(5)])
        self.write('log_1.txt', [sample(-1, 0, 0, placeholder=True), sample(7), sample(8)])
        c = m.catalog(self.folder, period_ms=4)
        out = self.folder / 'all.csv'
        self.assertEqual(m.write_total_csv(out, c), 4)
        self.assertTrue(out.read_bytes().startswith(b'\xef\xbb\xbf'))
        with out.open(encoding='utf-8-sig', newline='') as f:
            result = csv.DictReader(f)
            body = list(result)
        self.assertEqual(tuple(result.fieldnames[-len(d.FIELD_NAMES):]), d.FIELD_NAMES)
        self.assertEqual([r['seq'] for r in body], ['1', '2', '4', '5'])
        self.assertEqual([r['elapsed_est_ms'] for r in body], ['0', '4', '0', '4'])
        self.assertEqual([r['source_file'] for r in body], ['rec_0.txt'] * 3 + ['rec_1.txt'])
        fields = body[0]
        self.assertEqual([fields[k] for k in ('line0_pdo00', 'line3_pdo29', 'entry0_nImportID',
                                             'exit1_nStep', 'line0_mover0_nMoverId', 'sys_nSysErrorCode')],
                         ['123456', '0', '0', '0', '83', '0'])
        with self.assertRaises(FileExistsError):
            m.write_total_csv(out, c)
        plan = next(p for p in c.plans if p.scan.kind == 'log' and p.segment.status == 'data')
        self.assertEqual(m.write_total_csv(self.folder / 'snap.csv', c, plan.id), 2)

    def test_export_unknown_period_and_removes_failed_output(self):
        src = self.write('rec_0.txt', [sample(1), sample(2)])
        c = m.catalog(src)
        out = self.folder / 'short.csv'
        self.assertEqual(m.write_total_csv(out, c), 2)
        with out.open(encoding='utf-8-sig', newline='') as f:
            self.assertEqual(next(csv.DictReader(f))['elapsed_est_ms'], '')
        src.write_bytes(bytes(d.ROW_SIZE))
        bad = self.folder / 'changed.csv'
        with self.assertRaises(d.SourceChangedError):
            m.write_total_csv(bad, c)
        self.assertFalse(bad.exists())
