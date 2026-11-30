import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch
from zipfile import ZipFile

import release_version as r


class ReleaseRules(unittest.TestCase):
    def test_version_gate_and_prefix(self):
        for branch, prefix, current, previous in [
            ('codex/csharp-net8', 'CS', '1.0.11', '1.0.9'),
            ('codex/python', 'Py', '2.1.2', '2.0.9'),
        ]:
            with self.subTest(branch=branch):
                self.assertEqual(r.release_tag(branch, current, previous), f'{prefix}_V{current}')
                self.assertIsNone(r.release_tag(branch, current, current))
                self.assertIsNone(r.release_tag(branch, previous, current))
                self.assertIsNone(r.release_tag(branch, current, None))
                self.assertEqual(r.release_tag(branch, current, None, verify_only=True), f'{prefix}_V{current}')
        with self.assertRaises(ValueError):
            r.release_tag('other', '1.0.0', '0.9.0')

    def test_version_is_read_from_the_branch_source(self):
        self.assertEqual(r.parse_version('codex/python', "CURRENT = '2.1.2'\n"), '2.1.2')
        self.assertEqual(r.parse_version('codex/csharp-net8', '<Project><PropertyGroup><Version>1.0.11</Version></PropertyGroup></Project>'), '1.0.11')
        for bad in ['v1.0.0', '1.2', '01.2.3', '1.2.3-rc1', '1.2.3\n']:
            with self.subTest(version=bad), self.assertRaises(ValueError):
                r.release_tag('codex/python', bad, '0.0.1')
        with self.assertRaises(ValueError):
            r.parse_version('codex/python', "CURRENT = '2.1.2'\nCURRENT = '2.1.3'\n")

    def test_ssh_attachment_has_a_fixed_name_and_rejects_a_bad_digest(self):
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            archive = base / 'ssh.zip'
            with ZipFile(archive, 'w') as z:
                z.writestr(r.SSH_SOURCE_NAME, b'MZexample portable executable')
            out = base / r.SSH_ASSET_NAME
            with self.assertRaises(ValueError):
                r.extract_ssh(archive, out, 'sha256:' + '0' * 64)
            self.assertFalse(out.exists())
            with ZipFile(archive) as z:
                digest = r.bytes_digest(z.read(r.SSH_SOURCE_NAME))
            r.extract_ssh(archive, out, digest)
            self.assertEqual(r.file_digest(out), digest)
            self.assertEqual(out.name, 'SSHLogDownloader-win-x64.exe')

    def test_hosted_python_checks_run_packaging_without_desktop_geometry(self):
        with patch.object(r, 'run') as command:
            r.python_checks()
        checks = {call.args[call.args.index('-p') + 1] for call in command.call_args_list}
        self.assertEqual(checks, {'test_export.py', 'test_recorded_variables.py', 'test_timing_and_total.py',
                                  'test_viewer.py', 'test_parity_release.py'})

    def test_published_release_never_overwritten(self):
        gh = Mock(return_value={'private': True})
        existing = {'tag_name': 'Py_V2.1.2', 'name': 'Py_V2.1.2', 'draft': False}
        with patch.object(r, 'gh_json', gh), patch.object(r, 'releases_for_tag', return_value=[existing]), patch.object(r, 'gh') as mutate:
            r.publish('owner/repo', 'Py_V2.1.2', 'a' * 40, [])
        mutate.assert_not_called()

    def test_draft_only_published_after_both_checksums_match(self):
        with tempfile.TemporaryDirectory() as tmp:
            files = [Path(tmp) / s for s in ('IMTS-Py-V2.1.2.zip', r.SSH_ASSET_NAME)]
            for f in files:
                f.write_bytes(f.name.encode())
            sha = 'a' * 40
            draft = {'id': 42, 'tag_name': 'Py_V2.1.2', 'name': 'Py_V2.1.2', 'draft': True,
                     'target_commitish': sha, 'body': r.release_notes(files)}
            final = dict(draft, draft=False)
            assets = [dict(name=f.name, state='uploaded', digest=r.file_digest(f), size=f.stat().st_size) for f in files]
            for ssh_valid in (False, True):
                with self.subTest(ssh_valid=ssh_valid):
                    remote_assets = [assets[0], dict(assets[1], digest=assets[1]['digest'] if ssh_valid else 'bad')]
                    responses = [{'private': True}, [], remote_assets, remote_assets]
                    if ssh_valid:
                        responses += [{'private': True}, final, assets]
                    with patch.object(r, 'gh_json', side_effect=responses), patch.object(r, 'releases_for_tag', return_value=[draft]), patch.object(r, 'gh') as mutate:
                        if ssh_valid:
                            r.publish('owner/repo', draft['tag_name'], sha, files)
                            self.assertTrue(any(c.args[:2] == ('release', 'edit') for c in mutate.call_args_list))
                        else:
                            with self.assertRaises(ValueError):
                                r.publish('owner/repo', draft['tag_name'], sha, files)
                            self.assertFalse(any(c.args[:2] == ('release', 'edit') for c in mutate.call_args_list))


if __name__ == '__main__':
    unittest.main()
