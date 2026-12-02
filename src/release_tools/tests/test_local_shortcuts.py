import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

from release_tools import build_windows as build


@unittest.skipUnless(sys.platform == 'win32' and sys.maxsize >= 2**32, 'Windows x64 publish tool')
class LocalShortcutTests(unittest.TestCase):
    def test_default_publish_refreshes_after_copy_but_custom_output_does_not(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            csc = root / 'csc.exe'
            csc.touch()
            options = ['--version', build.CURRENT, '--csc', str(csc)]
            exe_name = f'{build.PRODUCT}_V{build.CURRENT}.exe'
            calls = []

            def fake_build(version, scratch, _csc, _runtime):
                exe = scratch / exe_name
                exe.write_bytes(b'fixture')
                return exe

            def verify_publish(command, **kwargs):
                self.assertTrue((root / 'local_data/releases/Python' / f'V{build.CURRENT}' / exe_name).is_file())
                self.assertEqual(Path(command[-1]), root / 'tools/Update-LocalShortcuts.ps1')
                self.assertTrue(kwargs['check'])
                calls.append(command)

            with patch.object(build, 'ROOT', root), patch.object(build, 'write_runtime'), \
                 patch.object(build, 'build', side_effect=fake_build), \
                 patch.object(subprocess, 'run', side_effect=verify_publish):
                self.assertEqual(build.main(options), 0)
                self.assertEqual(build.main([*options, '--out', str(root / 'staging')]), 0)
            self.assertEqual(len(calls), 1)

    def test_failed_build_does_not_refresh(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            csc = root / 'csc.exe'
            csc.touch()
            runner = Mock()
            with patch.object(build, 'ROOT', root), patch.object(build, 'write_runtime'), \
                 patch.object(build, 'build', side_effect=ValueError('failed build')), \
                 patch.object(subprocess, 'run', runner):
                with self.assertRaisesRegex(ValueError, 'failed build'):
                    build.main(['--version', build.CURRENT, '--csc', str(csc)])
            runner.assert_not_called()
