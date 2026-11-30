import csv
import tempfile
import unittest
from pathlib import Path

from release_tools.batch_gui import export_csv
from test_export import sample


class BatchReleaseTests(unittest.TestCase):
    def test_exports_a_folder_with_filters_to_a_new_directory(self):
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            source = base / '日志 原件'
            source.mkdir()
            original = sample(42)
            (source / 'rec_0.txt').write_bytes(original)
            out = base / '导出 目录'
            out.mkdir()
            made = export_csv(source, out, mover='83')
            self.assertEqual(made.parent, out)
            self.assertEqual(sorted(p.name for p in made.iterdir()), ['issues.csv', 'samples.csv', 'segments.csv'])
            with (made / 'samples.csv').open(encoding='utf-8-sig', newline='') as f:
                self.assertEqual(len(list(csv.reader(f))), 2)
            self.assertEqual((source / 'rec_0.txt').read_bytes(), original)

    def test_invalid_filter_does_not_start_an_export(self):
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            with self.assertRaisesRegex(ValueError, 'Mover ID must be'):
                export_csv(base, base, mover='0')
            self.assertEqual(list(base.iterdir()), [])
