import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch
from zipfile import ZipFile

import release_version as r


class ReleaseRules(unittest.TestCase):
    def test_plan_handles_python_version_file_before_source_migration(self):
        sha = 'a' * 40
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            current = root / r.BRANCHES['main/python'][1]
            current.parent.mkdir(parents=True)
            current.write_text("CURRENT = '2.1.2'", encoding='utf-8')
            output = root / 'output'
            with patch.object(r, 'ROOT', root), patch.dict(r.os.environ, GITHUB_OUTPUT=str(output)), \
                 patch.object(r, 'run', side_effect=[None, '', "CURRENT = '2.1.2'"]) as command:
                r.plan('main/python', sha, False)
            self.assertEqual(command.call_args.args, ('git', 'show', f'{sha}:release_tools/build_windows.py'))
            self.assertIn('tag=\n', output.read_text(encoding='utf-8'))

    def test_changelog_selects_exact_version(self):
        text = '# 更新日志\n\n## V2.0.20｜另一版\n\n- 不混入\n\n## V2.0.2（日期）｜本版\n\n- 真实改动\n\n## V2.0.1｜旧版\n\n- 保留在附件\n'
        self.assertEqual(r.changelog_entry(text, '2.0.2'), '## V2.0.2（日期）｜本版\n\n- 真实改动')
        for bad in ('2.0.0', '2.0.21'):
            with self.assertRaises(ValueError):
                r.changelog_entry(text, bad)
        with self.assertRaises(ValueError):
            r.changelog_entry('## V2.0.2\n\n## V2.0.1\n- 旧版', '2.0.2')

    def test_finish_verifies_and_passes_cumulative_changelog(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            source = folder / 'source.md'
            text = '## V2.0.2｜本版\n\n- 实际改动\n\n## V2.0.1｜旧版\n\n- 累计历史\n'
            source.write_text(text, encoding='utf-8')
            (folder / r.analyzer_name('CS', '2.0.2')).write_bytes(b'zip')
            (folder / r.SSH_ASSET_NAME).write_bytes(b'exe')
            with patch.dict(r.CHANGELOG_SOURCES, CS=source), patch.object(r, 'run', return_value='a' * 40), \
                 patch.object(r, 'gh'), patch.object(r, 'extract_ssh'), patch.object(r, 'publish') as publish:
                r.finish('CS', '2.0.2', folder, 'owner/repo', 'a' * 40, False)
            files = publish.call_args.args[3]
            self.assertEqual([f.name for f in files], [r.analyzer_name('CS', '2.0.2'), r.SSH_ASSET_NAME, 'CHANGELOG.md'])
            self.assertEqual(files[-1].read_bytes(), source.read_bytes())

    def test_finish_cli_accepts_workflow_arguments(self):
        args = ['release_version.py', 'finish', '--prefix', 'CS', '--version', '2.0.2',
                '--out', 'bundle', '--repo', 'owner/repo', '--commit', 'a' * 40]
        for extra in ([], ['--verify-only']):
            with self.subTest(extra=extra), patch('sys.argv', args + extra), patch.object(r, 'finish') as finish:
                r.main()
                finish.assert_called_once_with('CS', '2.0.2', Path('bundle'), 'owner/repo', 'a' * 40, bool(extra))

    def test_version_gate_and_prefix(self):
        for branch, prefix, current, previous in [
            ('main/csharp-net8', 'CS', '1.0.11', '1.0.9'),
            ('main/python', 'Py', '2.1.2', '2.0.9'),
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
        self.assertEqual(r.parse_version('main/python', "CURRENT = '2.1.2'\n"), '2.1.2')
        self.assertEqual(r.parse_version('main/csharp-net8', '<Project><PropertyGroup><Version>1.0.11</Version></PropertyGroup></Project>'), '1.0.11')
        for bad in ['v1.0.0', '1.2', '01.2.3', '1.2.3-rc1', '1.2.3\n']:
            with self.subTest(version=bad), self.assertRaises(ValueError):
                r.release_tag('main/python', bad, '0.0.1')
        with self.assertRaises(ValueError):
            r.parse_version('main/python', "CURRENT = '2.1.2'\nCURRENT = '2.1.3'\n")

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
        with patch.object(r.subprocess, 'run') as command:
            r.python_checks()
        checks = {call.args[0][call.args[0].index('-p') + 1] for call in command.call_args_list}
        self.assertEqual(checks, {'test_export.py', 'test_recorded_variables.py', 'test_timing_and_total.py',
                                  'test_viewer.py', 'test_parity_release.py'})

    def test_published_release_never_overwritten(self):
        gh = Mock(return_value={'private': True})
        existing = {'tag_name': 'Py_V2.1.2', 'name': 'Py_V2.1.2', 'draft': False}
        with patch.object(r, 'gh_json', gh), patch.object(r, 'releases_for_tag', return_value=[existing]), patch.object(r, 'gh') as mutate:
            r.publish('owner/repo', 'Py_V2.1.2', 'a' * 40, [], 'Py')
        mutate.assert_not_called()

    def test_asset_names_follow_the_logviewer_rule(self):
        self.assertEqual(r.analyzer_name('CS', '1.0.11'), 'IMTS_LogViewer_CS_V1.0.11.zip')
        self.assertEqual(r.analyzer_name('Py', '2.1.2'), 'IMTS_LogViewer_Py_V2.1.2.zip')
        for bad in ('', 'cs', 'PY'): 
            with self.subTest(prefix=bad), self.assertRaises(ValueError):
                r.analyzer_name(bad, '1.0.0')
        with self.assertRaises(ValueError):
            r.analyzer_name('CS', '1.0')

    def test_release_title_matches_the_tag(self):
        for prefix, version in [('CS', '1.0.11'), ('Py', '2.1.2')]:
            with self.subTest(prefix=prefix):
                self.assertEqual(r.release_title(prefix, version), f'{prefix}_V{version}')

    def test_only_the_csharp_edition_is_latest(self):
        self.assertEqual(r.latest_flag('CS'), 'true')
        self.assertEqual(r.latest_flag('Py'), 'false')
        self.assertEqual(r.LATEST_EDITION, 'CS')

    def test_release_notes_are_chinese_and_name_both_assets(self):
        files = [Path('IMTS_LogViewer_CS_V1.0.11.zip'), Path(r.SSH_ASSET_NAME)]
        notes = r.release_notes(files, 'CS')
        self.assertIn('IMTS_LogViewer_CS_V1.0.11.zip', notes)
        self.assertIn(r.SSH_ASSET_NAME, notes)
        self.assertIn('C# .NET 8', notes)
        self.assertIn('分析器发布包', notes)
        self.assertNotIn('analyzer package', notes)
        self.assertIn('Python', r.release_notes(files, 'Py'))

    def test_publish_marks_csharp_latest_and_python_not_latest(self):
        for prefix, expected in [('CS', '--latest=true'), ('Py', '--latest=false')]:
            with self.subTest(prefix=prefix):
                tag = r.release_title(prefix, '1.0.11')
                draft = {'id': 7, 'tag_name': tag, 'name': tag, 'draft': True, 'target_commitish': 'a' * 40}
                with tempfile.TemporaryDirectory() as tmp:
                    files = [Path(tmp) / r.analyzer_name(prefix, '1.0.11'), Path(tmp) / r.SSH_ASSET_NAME, Path(tmp) / r.CHANGELOG_ASSET]
                    for f in files:
                        f.write_bytes(f.name.encode())
                    entry = '## V1.0.11\n\n- 本版更新'
                    files[-1].write_text(entry + '\n\n## V1.0.10\n- 旧版', encoding='utf-8')
                    draft['body'] = r.release_notes(files, prefix, entry)
                    self.assertIn(entry, draft['body'])
                    self.assertIn(r.CHANGELOG_ASSET, draft['body'])
                    self.assertNotIn('V1.0.10', draft['body'])
                    assets = [dict(name=f.name, state='uploaded', digest=r.file_digest(f), size=f.stat().st_size)
                              for f in files]
                    final = dict(draft, draft=False)
                    responses = [{'private': True}, [], assets, assets, {'private': True}, final, assets]
                    with patch.object(r, 'gh_json', side_effect=responses), \
                         patch.object(r, 'releases_for_tag', return_value=[draft]), \
                         patch.object(r, 'gh') as mutate:
                        r.publish('owner/repo', tag, 'a' * 40, files, prefix)
                    edits = [c for c in mutate.call_args_list if c.args[:2] == ('release', 'edit')]
                    self.assertEqual(len(edits), 1)
                    self.assertIn(expected, edits[0].args)

    def test_draft_only_published_after_all_checksums_match(self):
        with tempfile.TemporaryDirectory() as tmp:
            files = [Path(tmp) / s for s in ('IMTS_LogViewer_Py_V2.1.2.zip', r.SSH_ASSET_NAME, r.CHANGELOG_ASSET)]
            for f in files:
                f.write_bytes(f.name.encode())
            entry = '## V2.1.2\n\n- 本版更新'
            files[-1].write_text(entry, encoding='utf-8')
            sha = 'a' * 40
            draft = {'id': 42, 'tag_name': 'Py_V2.1.2', 'name': 'Py_V2.1.2', 'draft': True,
                     'target_commitish': sha, 'body': r.release_notes(files, 'Py', entry)}
            final = dict(draft, draft=False)
            assets = [dict(name=f.name, state='uploaded', digest=r.file_digest(f), size=f.stat().st_size) for f in files]
            for invalid_index in (0, 1, 2, None):
                with self.subTest(invalid_index=invalid_index):
                    remote_assets = [dict(a, digest='bad') if i == invalid_index else a for i, a in enumerate(assets)]
                    responses = [{'private': True}, [], remote_assets, remote_assets]
                    if invalid_index is None:
                        responses += [{'private': True}, final, assets]
                    with patch.object(r, 'gh_json', side_effect=responses), patch.object(r, 'releases_for_tag', return_value=[draft]), patch.object(r, 'gh') as mutate:
                        if invalid_index is None:
                            r.publish('owner/repo', draft['tag_name'], sha, files, 'Py')
                            self.assertTrue(any(c.args[:2] == ('release', 'edit') for c in mutate.call_args_list))
                        else:
                            with self.assertRaises(ValueError):
                                r.publish('owner/repo', draft['tag_name'], sha, files, 'Py')
                            self.assertFalse(any(c.args[:2] == ('release', 'edit') for c in mutate.call_args_list))


    def test_republish_renames_assets_without_touching_version(self):
        with tempfile.TemporaryDirectory() as tmp:
            files = [Path(tmp) / s for s in ('IMTS_LogViewer_CS_V1.0.11.zip', r.SSH_ASSET_NAME)]
            for f in files:
                f.write_bytes(f.name.encode())
            tag = 'CS_V1.0.11'
            published = {'id': 99, 'tag_name': tag, 'name': tag, 'draft': False,
                         'target_commitish': 'a' * 40, 'body': r.release_notes(files, 'CS')}
            stale = dict(name='IMTS-CS-V1.0.11.zip', id=11, state='uploaded', digest='sha256:' + 'b' * 64, size=1)
            kept = dict(name=r.SSH_ASSET_NAME, id=12, state='uploaded', digest=r.file_digest(files[1]),
                        size=files[1].stat().st_size)
            fresh = [dict(name=f.name, state='uploaded', digest=r.file_digest(f), size=f.stat().st_size) for f in files]
            responses = [
                {'private': True},        # private_repo
                [published],              # releases_for_tag
                [stale, kept],            # existing assets
                fresh,                    # assets after upload
                published,                # readback
                fresh,                    # verified assets
            ]
            with patch.object(r, 'gh_json', side_effect=responses), \
                 patch.object(r, 'releases_for_tag', return_value=[published]), \
                 patch.object(r, 'gh') as mutate:
                r.republish('owner/repo', tag, files, 'CS')
            calls = [c.args for c in mutate.call_args_list]
            self.assertTrue(any(c[:2] == ('api', '-X') and 'DELETE' in c for c in calls), calls)
            self.assertTrue(any(c[:2] == ('release', 'upload') for c in calls), calls)
            edit = [c for c in calls if c[:2] == ('release', 'edit')]
            self.assertEqual(len(edit), 1)
            self.assertIn('--latest=true', edit[0])
            self.assertNotIn('--draft=false', edit[0])
            self.assertNotIn('--property', edit[0])

    def test_republish_refuses_a_draft(self):
        with tempfile.TemporaryDirectory() as tmp:
            files = [Path(tmp) / s for s in ('IMTS_LogViewer_Py_V2.1.2.zip', r.SSH_ASSET_NAME)]
            for f in files:
                f.write_bytes(f.name.encode())
            draft = {'id': 5, 'tag_name': 'Py_V2.1.2', 'name': 'Py_V2.1.2', 'draft': True}
            with patch.object(r, 'gh_json', return_value={'private': True}), \
                 patch.object(r, 'releases_for_tag', return_value=[draft]), \
                 patch.object(r, 'gh') as mutate, self.assertRaises(ValueError):
                r.republish('owner/repo', 'Py_V2.1.2', files, 'Py')
            mutate.assert_not_called()


if __name__ == '__main__':
    unittest.main()
