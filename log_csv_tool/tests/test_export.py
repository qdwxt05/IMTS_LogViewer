import csv
from pathlib import Path
import struct
import tempfile
import unittest
from contextlib import redirect_stdout, redirect_stderr
from io import StringIO

from log_csv_tool import decoder, export_logs

STAMP = 1795564800  # Synthetic PLC local seconds: no host timezone conversion.


def sample(seq, sec=STAMP, ms=4, *, placeholder=False):
    row = bytearray(1176)
    struct.pack_into('<IIi', row, 0, sec, ms, seq)
    if placeholder:
        return row
    for i in range(3):
        struct.pack_into('<h', row, 1072 + i * 14 + 10, i)
        struct.pack_into('<h', row, 1114 + i * 14 + 10, i)
    struct.pack_into('<H', row, 16, 1)
    struct.pack_into('<i', row, 20, 123456)
    struct.pack_into('<hhhhIiiid', row, 144, 83, 7, 6, 8, 17, -1250, 0, 0, 2.25)
    struct.pack_into('<5Bx6h', row, 400, 1, 1, 0, 0, 0, 1, 83, 83, 22, 29, 29)
    struct.pack_into('<h', row, 544 + 384 + 18 + 12, 9)
    struct.pack_into('<3Bx5h', row, 1142, 0, 1, 0, 21, 0, 20, 2, 0)
    row[1156:1164] = bytes([6, 255, 17, 0, 2, 5, 16, 0])
    struct.pack_into('<hhII', row, 1164, -1, 22, 0x12345678, 0)
    return row


class ExportTests(unittest.TestCase):
    def setUp(self):
        td = tempfile.TemporaryDirectory()
        self.addCleanup(td.cleanup)
        self.root = Path(td.name)
        self.inputs = self.root / '日志 样本'
        self.inputs.mkdir()
        self.out = self.root / '导出 结果'

    def put(self, name, *parts):
        p = self.inputs / name
        p.write_bytes(b''.join(parts))
        return p

    def run_export(self, *args, status=0, source=None):
        with redirect_stdout(StringIO()), redirect_stderr(StringIO()):
            self.assertEqual(export_logs.main([str(source or self.inputs), '--out', str(self.out), *args]), status)

    def rows(self, name):
        with (self.out / name).open(encoding='utf-8-sig', newline='') as f:
            return list(csv.DictReader(f))

    def test_fixed_schema_layout(self):
        fields = dict(zip(decoder.FIELD_NAMES, decoder.decode_row(sample(9))))
        self.assertEqual(len(fields), len(decoder.FIELD_NAMES))
        self.assertEqual(fields['line0_count'], 1)
        self.assertEqual(fields['line0_pdo00'], 123456)
        self.assertEqual(fields['line0_mover0_nMoverId'], 83)
        self.assertEqual(fields['line0_mover0_nCuPos'], -1250)
        self.assertEqual(fields['line0_mover0_fPrePos'], 2.25)
        self.assertEqual(fields['line0_station0_nStationID'], 22)
        self.assertEqual(fields['line3_station1_nStationID'], 9)
        self.assertEqual(fields['exit2_nStep'], 21)
        self.assertEqual(fields['exit2_bRequestExit_raw_unreliable'], 0)
        self.assertEqual(fields['comm_to_plc1'], 255)
        self.assertEqual(fields['sys_nDriveErrorCode'], 0x12345678)
        self.assertEqual(fields['sys_nAxisErrorID'], -1)
        self.assertTrue(decoder.valid_row(sample(9), 0))

    def test_timeline_does_not_hide_splice_gap_or_reset(self):
        self.put('rec_4.txt', sample(10, ms=999), sample(11, ms=999),
                 sample(1010, STAMP + 2), sample(1011, STAMP + 2))
        self.put('rec_1.txt', sample(12), sample(13), b'\x00')
        self.put('rec_2.txt', sample(3, STAMP + 4))
        self.put('other.txt', b'ignored')
        self.run_export()
        self.assertEqual((self.out / 'samples.csv').read_bytes()[:3], b'\xef\xbb\xbf')
        a = self.rows('samples.csv')
        self.assertEqual([int(r['seq']) for r in a], [10, 11, 12, 13, 1010, 1011, 3])
        self.assertEqual([int(r['elapsed_est_ms']) for r in a], [0, 2, 4, 6, 0, 2, 0])
        self.assertEqual([r['ms_raw'] for r in a[:2]], ['999', '999'])
        self.assertEqual(a[4]['source_row'], '3')
        self.assertEqual(len(self.rows('segments.csv')), 4)
        codes = {r['code'] for r in self.rows('issues.csv')}
        self.assertTrue({'SHORT_FILE', 'TRAILING_BYTES', 'FILE_DISCONTINUITY', 'STREAM_GAP', 'STREAM_RESET_OR_OVERLAP'} <= codes)
        self.assertFalse((self.out / '.incomplete').exists())

    def test_snapshot_placeholders_do_not_affect_recording_timeline(self):
        self.put('rec_0.txt', sample(10), sample(11))
        self.put('log_0.txt', sample(-1, 0, 0, placeholder=True), sample(11), sample(12))
        self.put('rec_1.txt', sample(12))
        self.run_export()
        a = self.rows('samples.csv')
        stream = [r for r in a if r['kind'] == 'rec']
        self.assertEqual([r['seq'] for r in stream], ['10', '11', '12'])
        self.assertEqual([r['elapsed_est_ms'] for r in stream], ['0', '2', '4'])
        [p] = [r for r in a if r['row_status'] == 'placeholder']
        self.assertEqual((p['seq'], p['plc_local_time'], p['line0_count']), ('-1', '', ''))
        self.assertEqual(p['elapsed_est_ms'], '')
        self.assertIn('PLACEHOLDER_ROWS', {r['code'] for r in self.rows('issues.csv')})

    def test_invalid_rows_not_exported(self):
        bad_ids, bad_ms, bad_dt = sample(11), sample(12, ms=1000), sample(13, sec=1)
        struct.pack_into('<h', bad_ids, 1082, -1)
        self.put('rec_0.txt', sample(10), bad_ids, bad_ms, bad_dt, sample(14))
        self.run_export()
        a = self.rows('samples.csv')
        self.assertEqual([r['seq'] for r in a], ['10', '14'])
        self.assertEqual([r['elapsed_est_ms'] for r in a], ['0', '0'])
        [issue] = [r for r in self.rows('issues.csv') if r['code'] == 'INVALID_ROWS']
        self.assertEqual((issue['first_row'], issue['last_row']), ('2', '4'))

    def test_filters_and_existing_output_protection(self):
        p = self.put('rec_0.txt', sample(10), sample(11, STAMP+1), sample(12, STAMP+2))
        date1 = decoder.format_dt(STAMP+1).replace(' ', 'T')
        date2 = decoder.format_dt(STAMP+2).replace(' ', 'T')
        before = p.read_bytes()
        self.run_export('--start', date1, '--end', date2, '--mover', '83', '--station', '22', source=p)
        self.assertEqual([r['seq'] for r in self.rows('samples.csv')], ['11'])
        self.assertEqual(self.rows('segments.csv')[0]['exported_rows'], '1')
        csv_bytes = (self.out / 'samples.csv').read_bytes()
        self.run_export(status=2)
        self.assertEqual(p.read_bytes(), before)
        self.assertEqual((self.out / 'samples.csv').read_bytes(), csv_bytes)

    def test_overlapping_segment_does_not_mask_valid_predecessor(self):
        self.put('rec_0.txt', *(sample(i) for i in range(1, 101)))
        self.put('rec_1.txt', *(sample(i) for i in range(20, 31)))
        self.put('rec_2.txt', sample(101))
        self.run_export()
        a = {s['source_file']: s for s in self.rows('segments.csv')}
        self.assertEqual(a['rec_0.txt']['continuous_id'], a['rec_2.txt']['continuous_id'])
        self.assertEqual(a['rec_2.txt']['first_elapsed_est_ms'], '200')
        self.assertNotIn('STREAM_GAP', {i['code'] for i in self.rows('issues.csv')})

    def test_adjacent_sequences_do_not_bridge_invalid_physical_row(self):
        self.put('rec_0.txt', sample(10), sample(200, ms=1000), sample(11))
        self.run_export()
        self.assertEqual([r['elapsed_est_ms'] for r in self.rows('samples.csv')], ['0', '0'])

    def test_fast_jumping_clock_starts_new_blocks(self):
        self.put('rec_0.txt', *(sample(i, STAMP+i) for i in range(1, 7)))
        self.run_export()
        self.assertGreater(len({r['continuous_id'] for r in self.rows('samples.csv')}), 1)
        self.assertIn('FILE_DISCONTINUITY', {r['code'] for r in self.rows('issues.csv')})

    def test_station_flag_and_oversized_volume_are_invalid(self):
        bad_station = sample(100)
        bad_station[400] = 255
        self.assertFalse(decoder.valid_row(bad_station))
        p = self.put('rec_0.txt', sample(10) * 7501)
        scan = decoder.scan_file(p)
        self.assertFalse(scan.segments)
        self.assertIn('EXCESS_ROWS', {i.code for i in scan.issues})

    def test_relaxed_io_checks_do_not_hide_invalid_rows_or_warn_on_binary_values(self):
        good = sample(1)
        good[1101] = good[1142] = good[1144] = 1
        bad_header = sample(2, ms=1000)
        bad_id = sample(3)
        struct.pack_into('<h', bad_id, 1152, -1)
        bad_station = sample(4)
        bad_station[400] = 2
        bad_other_io = sample(5)
        bad_other_io[1100] = 2
        for row in (bad_header, bad_id, bad_station, bad_other_io):
            row[1144] = 120
            self.assertFalse(decoder.valid_row(row))
        p = self.put('rec_0.txt', good, bad_header, bad_id, bad_station, bad_other_io, sample(6))
        scan = decoder.scan_file(p)
        self.assertEqual([(s.first, s.last) for s in scan.segments], [(1, 1), (6, 6)])
        self.assertEqual({i.code for i in scan.issues}, {'SHORT_FILE', 'INVALID_ROWS'})

    def test_invalid_file_and_replaced_input(self):
        p = self.put('rec_0.txt', sample(1, ms=1234))
        self.run_export(status=2)
        self.assertEqual(self.rows('samples.csv'), [])
        self.assertIn('INVALID_ROWS', {r['code'] for r in self.rows('issues.csv')})
        info = decoder.scan_file(p)
        p.write_bytes(sample(1))
        with self.assertRaises(decoder.SourceChangedError):
            decoder.read_verified(info)


if __name__ == '__main__':
    unittest.main()
