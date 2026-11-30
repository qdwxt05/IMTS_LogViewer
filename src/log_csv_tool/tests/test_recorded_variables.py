import csv
import struct
import tempfile
import unittest
from pathlib import Path

from log_csv_tool import viewer_model as m
from test_export import sample


class RecordedVariableTests(unittest.TestCase):
    def test_snapshot_with_remapped_io_ids_keeps_rows_labels_and_csv(self):
        rows = [sample(seq) for seq in (5, 6, 7)]
        for row, ident in zip(rows, (1, 2, 67)):
            struct.pack_into('<h', row, 1096, ident)
            struct.pack_into('<h', row, 1110, 3)
            struct.pack_into('<h', row, 1112, 11)
        with tempfile.TemporaryDirectory() as tmp:
            f = Path(tmp)/'log_4.txt'
            f.write_bytes(b''.join(rows))
            c = m.catalog(f, period_ms=4)
            scope = m.Scope('snap', f.name)
            directory = c.directory(scope)
            self.assertNotIn('INVALID_ROWS', {i.code for i in c.issues})
            self.assertEqual(directory.io_label('enter', 1), '入口 1/2/67（槽 1）')
            self.assertEqual(directory.io_label('enter', 2), '入口 3（槽 2）')
            keys = ('entry1_nImportID', 'entry2_nImportID', 'entry2_nTargetStationID')
            self.assertTrue(set(keys) <= directory.keys)
            channels = {ch.key: ch for i in (1, 2) for ch in m.io_channels('enter', i)}
            view = m.build_view(c, scope, [directory.channel(channels[k]) for k in keys])
            block, = view.blocks
            self.assertEqual((block.start, block.count), (-8, 3))
            self.assertEqual([list(v) for v in block.values], [[1, 2, 67], [3, 3, 3], [11, 11, 11]])
            out = Path(tmp)/'total.csv'
            self.assertEqual(m.write_total_csv(out, c, c.plans[0].id), 3)
            with out.open(encoding='utf-8-sig', newline='') as stream:
                reader = csv.DictReader(stream)
                self.assertEqual(len(reader.fieldnames), 456)
                self.assertEqual([(r['entry1_nImportID'], r['entry2_nImportID'], r['entry2_nTargetStationID'])
                                  for r in reader], [('1', '3', '11'), ('2', '3', '11'), ('67', '3', '11')])

    def test_zero_id_is_selectable_if_slot_has_payload_but_not_if_empty(self):
        row = sample(5)
        struct.pack_into('<h', row, 1120, 101)  # exit[0].nCuMoverId; nExportID remains zero
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            (folder/'rec_0.txt').write_bytes(row)
            (folder/'rec_1.txt').write_bytes(sample(6))
            c = m.catalog(folder, period_ms=4)
            active = m.Scope('rec', 'rec_0.txt')
            keys = c.directory(active).keys
            self.assertTrue({'exit0_nCuMoverId', 'exit0_nExportID'} <= keys)
            self.assertNotIn('entry0_nImportID', keys)
            self.assertNotIn('exit0_nExportID', c.directory(m.Scope('rec', 'rec_1.txt')).keys)
            ch = next(ch for ch in m.io_channels('exit', 0) if ch.key == 'exit0_nExportID')
            self.assertEqual(list(m.build_view(c, active, [ch]).blocks[0].values[0]), [0])

    def test_directory_uses_activity_and_recorded_ids_without_merging_io_slots(self):
        row = sample(5)
        for pos in (1110, 1152):
            struct.pack_into('<h', row, pos, 0)
        struct.pack_into('<h', row, 1100 + 12, 41)  # entry[2], ID 0, target 41
        struct.pack_into('<h', row, 1072 + 12, 11)  # entry[0], also ID 0
        struct.pack_into('<i', row, 20 + 4*23, -7)
        struct.pack_into('<d', row, 144 + 32 + 24, float('nan'))
        struct.pack_into('<d', row, 144 + 64 + 24, -0.0)
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            (folder/'rec_0.txt').write_bytes(row)
            (folder/'rec_1.txt').write_bytes(sample(6))
            c = m.catalog(folder, period_ms=4)
            here = c.directory(m.Scope('rec', 'rec_0.txt'))
            old = c.directory(m.Scope('rec', 'rec_1.txt'))
            combined = c.directory(m.Scope('rec'))
            self.assertNotIn('INVALID_ROWS', {i.code for i in c.issues})
            self.assertTrue({'pdo:0:0', 'pdo:0:23', 'mover:83:nMoverId', 'station:22:nStep',
                             'entry2_nTargetStationID', 'entry1_nImportID', 'entry2_nImportID', 'exit2_nStep'} <= here.keys)
            self.assertTrue({'pdo:0:1', 'pdo:1:23', 'mover:83:nTarVelocity',
                             'line0_mover1_fPrePos', 'line0_mover2_fPrePos', 'sys_nSysErrorCode'}.isdisjoint(here.keys))
            self.assertEqual(here.io_label('enter', 0), '入口 0（槽 0）')
            self.assertEqual(here.io_label('enter', 2), '入口 0（槽 2）')
            self.assertEqual(old.io_label('enter', 2), '入口 2')
            self.assertEqual(combined.io_label('enter', 2), '入口 0/2（槽 2）')
            selected = [c for i in (0, 2) for c in m.io_channels('enter', i) if c.key.endswith('nTargetStationID')]
            view = m.build_view(c, m.Scope('rec', 'rec_0.txt'), selected)
            self.assertEqual([list(v) for v in view.blocks[0].values], [[11], [41]])

    def test_logical_index_uses_same_first_match_as_trend_and_ignores_empty_movers(self):
        row = sample(5)
        struct.pack_into('<hhhhIiiid', row, 144 + 32, 83, 1, 0, 0, 0, 7, 55, 0, 0.0)
        struct.pack_into('<i', row, 144 + 64 + 12, 333)  # nonzero payload, empty ID
        with tempfile.TemporaryDirectory() as tmp:
            f = Path(tmp)/'rec_0.txt'
            f.write_bytes(row)
            keys = m.catalog(f).directory(m.Scope('rec')).keys
            self.assertIn('line0_mover1_nTarVelocity', keys)
            self.assertIn('line0_mover2_nCuPos', keys)
            self.assertNotIn('mover:83:nTarVelocity', keys)
            self.assertNotIn('mover:0:nCuPos', keys)

    def test_snapshot_directory_matches_terminal_segment_and_rejects_bad_ids(self):
        early, later, bad = sample(5), sample(80), sample(81)
        struct.pack_into('<i', early, 20+4*19, 9)
        struct.pack_into('<i', later, 20+4*20, 10)
        struct.pack_into('<i', bad, 20+4*21, 11)
        struct.pack_into('<h', bad, 1110, -1)  # negative route ID is invalid
        with tempfile.TemporaryDirectory() as tmp:
            f = Path(tmp)/'log_1.txt'
            f.write_bytes(early+later+bad)
            catalog = m.catalog(f, period_ms=4)
            keys = catalog.directory(m.Scope('snap', f.name)).keys
            self.assertTrue({'pdo:0:19', 'pdo:0:21'}.isdisjoint(keys))
            self.assertIn('pdo:0:20', keys)
            self.assertIn('INVALID_ROWS', {i.code for i in catalog.issues})
