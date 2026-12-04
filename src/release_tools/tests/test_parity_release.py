import tempfile
import unittest
from pathlib import Path

from release_tools import build_windows as build


class ParityReleaseTests(unittest.TestCase):
    def test_current_packaging_includes_new_modules_and_historical_build_stays_old(self):
        self.assertEqual(build.CURRENT, '2.1.2')
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            new = build.stage_source(root / 'new', build.CURRENT)
            old = build.stage_source(root / 'old', '2.0.0')
            previous = build.stage_source(root / 'previous', '2.1.0')
            self.assertIn('viewer_app.main', previous.read_text(encoding='utf-8'))
            previous_layout = build.stage_source(root / 'previous-layout', '2.1.1')
            old_panels = (previous_layout.parent / 'log_csv_tool/viewer_panels.py').read_text(encoding='utf-8')
            active_panels = (new.parent / 'log_csv_tool/viewer_panels.py').read_text(encoding='utf-8')
            self.assertNotIn('def set_ruler_values', old_panels)
            self.assertIn('def set_ruler_values', active_panels)
            previous_app = (previous.parent / 'log_csv_tool/viewer_app.py').read_text(encoding='utf-8')
            self.assertIn('self.details = ttk.Notebook', previous_app)
            self.assertTrue((new.parent / 'log_csv_tool/viewer_inspection.py').is_file())
            self.assertTrue((new.parent / 'log_csv_tool/viewer_windows.py').is_file())
            self.assertIn('viewer_app.main', new.read_text(encoding='utf-8'))
            self.assertNotIn('viewer_app.main', old.read_text(encoding='utf-8'))
            self.assertNotIn('viewer_inspection', (old.parent / 'log_csv_tool/viewer_app.py').read_text(encoding='utf-8'))

    def test_safe_options_do_not_consume_unicode_path(self):
        from log_csv_tool.viewer_app import launch_options
        flags = launch_options(['--safe', '--diagnostic', '样本 1/rec_0.txt'])
        self.assertTrue(flags.safe)
        self.assertTrue(flags.diagnostic)
        self.assertEqual(flags.path, Path('样本 1/rec_0.txt'))
        self.assertIsNone(launch_options(['']).path)

    def test_bundle_changelog_places_nonempty_file_alongside_exe(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            dest = root / 'V2.1.2'
            dest.mkdir()
            copied = build.bundle_changelog(dest)
            self.assertEqual(copied, dest / '更新日志.md')
            self.assertTrue(copied.is_file())
            self.assertGreater(copied.stat().st_size, 0)

            empty_src = root / 'empty.md'
            empty_src.write_bytes(b'')
            with self.assertRaises(ValueError):
                build.bundle_changelog(dest, empty_src)
            with self.assertRaises(ValueError):
                build.bundle_changelog(dest, root / 'missing.md')
