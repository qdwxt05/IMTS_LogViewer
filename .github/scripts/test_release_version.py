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

    def test_changelog_selects_all_versions_after_same_edition_release(self):
        text = ('# 更新日志\n\n## V2.0.20｜未来版\n- 不混入\n\n'
                '## V2.0.0\n- 中间一版\n\n## V2.0.2（日期）｜本版\n\n- 真实改动\n\n'
                '## V1.0.14｜上一版\n- 不重复\n\n## V0.0.x｜历史\n- 汇总')
        releases = [{'tag_name': tag, 'draft': draft, 'prerelease': prerelease}
                    for tag, draft, prerelease in [
                        ('CS_V1.0.9', False, False), ('CS_V2.0.2', False, False),
                        ('Py_V2.0.0', False, False), ('CS_V2.0.0', True, False),
                        ('CS_V2.0.1', False, True), ('CS_V1.0.14', False, False),
                        ('CS_V2.0.20', False, False), ('csharp-release-archive', False, False)]]
        previous = r.previous_published_version(releases, 'CS', '2.0.2')
        self.assertEqual(previous, '1.0.14')
        self.assertEqual(r.changelog_range(text, '2.0.2', previous),
                         '## V2.0.2（日期）｜本版\n\n- 真实改动\n\n## V2.0.0\n- 中间一版')
        self.assertIsNone(r.previous_published_version(releases, 'Py', '1.0.0'))
        self.assertIn('V1.0.14', r.changelog_range(text, '2.0.2', None))

    def test_changelog_rejects_missing_current_and_invalid_in_range_sections(self):
        for text in ('## V2.0.20\n- 不是本版', '## V2.0.2\n\n## V2.0.1\n- 旧版',
                     '## V2.0.2\n- 本版\n## V2.0.1\n## V2.0.0\n- 上次发布',
                     '## V2.0.2\n- 本版\n## V2.0.1\n- 甲\n## V2.0.1\n- 乙'):
            with self.subTest(text=text), self.assertRaises(ValueError):
                r.changelog_range(text, '2.0.2', '2.0.0')

    def test_finish_passes_changelog_for_body_only(self):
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
            self.assertEqual([f.name for f in publish.call_args.args[3]],
                             [r.analyzer_name('CS', '2.0.2'), r.SSH_ASSET_NAME])
            self.assertEqual(publish.call_args.args[-1], text)
            self.assertFalse((folder / 'CHANGELOG.md').exists())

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
        with patch.object(r, 'gh_json', gh), patch.object(r, 'github_releases', return_value=[existing]), patch.object(r, 'gh') as mutate:
            r.publish('owner/repo', 'Py_V2.1.2', 'a' * 40, [], 'Py', '')
        mutate.assert_not_called()

    def test_asset_names_follow_the_logviewer_rule(self):
        self.assertEqual(r.analyzer_name('CS', '1.0.11'), 'IMTS_LogViewer.zip')
        self.assertEqual(r.analyzer_name('Py', '2.1.2'), 'IMTS_LogViewer_Py_V2.1.2.zip')
        self.assertEqual(r.manifest_name('CS'), 'latest-cs.json')
        self.assertIsNone(r.manifest_name('Py'))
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
        files = [Path('IMTS_LogViewer.zip'), Path(r.SSH_ASSET_NAME)]
        notes = r.release_notes(files, 'CS')
        self.assertIn('IMTS_LogViewer.zip', notes)
        self.assertIn(r.SSH_ASSET_NAME, notes)
        self.assertIn(r.CS_MANIFEST_NAME, notes)
        self.assertIn('C# .NET 8', notes)
        self.assertIn('分析器发布包', notes)
        self.assertNotIn('analyzer package', notes)
        py_notes = r.release_notes([Path('IMTS_LogViewer_Py_V2.1.2.zip'), Path(r.SSH_ASSET_NAME)], 'Py')
        self.assertIn('Python', py_notes)
        self.assertNotIn(r.CS_MANIFEST_NAME, py_notes)
        cs_v210_notes = r.release_notes([Path('IMTS_LogViewer.zip')], 'CS')
        self.assertIn('IMTS_LogViewer.zip', cs_v210_notes)
        self.assertIn('已内置 SSH', cs_v210_notes)
        self.assertIn(r.CS_MANIFEST_NAME, cs_v210_notes)
        self.assertNotIn(r.SSH_ASSET_NAME, cs_v210_notes)

    def test_cs_v210_omits_standalone_ssh_downloader_while_py_keeps_it(self):
        self.assertTrue(r.includes_ssh_downloader('CS', '2.0.12'))
        self.assertFalse(r.includes_ssh_downloader('CS', '2.1.0'))
        self.assertTrue(r.includes_ssh_downloader('Py', '2.1.2'))
        self.assertTrue(r.includes_ssh_downloader('Py', '3.0.0'))
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            source = folder / 'source.md'
            text = '## V2.1.0｜内置 SSH 下载\n\n- 已内置 SSH 下载器\n'
            source.write_text(text, encoding='utf-8')
            (folder / r.analyzer_name('CS', '2.1.0')).write_bytes(b'zip')
            with patch.dict(r.CHANGELOG_SOURCES, CS=source), patch.object(r, 'run', return_value='a' * 40), \
                 patch.object(r, 'gh') as gh_call, patch.object(r, 'extract_ssh') as extract, patch.object(r, 'publish') as publish:
                r.finish('CS', '2.1.0', folder, 'owner/repo', 'a' * 40, False)
            gh_call.assert_not_called()
            extract.assert_not_called()
            self.assertEqual([f.name for f in publish.call_args.args[3]], [r.analyzer_name('CS', '2.1.0')])

    def test_publish_marks_csharp_latest_and_python_not_latest(self):
        for prefix, expected in [('CS', '--latest=true'), ('Py', '--latest=false')]:
            with self.subTest(prefix=prefix):
                tag = r.release_title(prefix, '1.0.11')
                draft = {'id': 7, 'tag_name': tag, 'name': tag, 'draft': True, 'target_commitish': 'a' * 40}
                with tempfile.TemporaryDirectory() as tmp:
                    files = [Path(tmp) / r.analyzer_name(prefix, '1.0.11'), Path(tmp) / r.SSH_ASSET_NAME]
                    for f in files:
                        f.write_bytes(f.name.encode())
                    entry = '## V1.0.11\n\n- 本版更新'
                    previous = {'tag_name': f'{prefix}_V1.0.9', 'draft': False, 'prerelease': False}
                    entry += '\n\n## V1.0.10\n- 上次发布之后'
                    changelog = entry + '\n\n## V1.0.9\n- 已发布'
                    draft['body'] = r.release_notes(files, prefix, entry)
                    self.assertIn(entry, draft['body'])
                    self.assertNotIn('CHANGELOG.md', draft['body'])
                    self.assertNotIn('已发布', draft['body'])
                    upload_files = list(files)
                    if r.manifest_name(prefix):
                        mf = r.write_manifest(Path(tmp) / r.manifest_name(prefix), tag, '1.0.11', files[0], entry)
                        upload_files.append(mf)
                    assets = [dict(name=f.name, state='uploaded', digest=r.file_digest(f), size=f.stat().st_size)
                              for f in upload_files]
                    final = dict(draft, draft=False)
                    repo_info = {'private': False, 'full_name': 'owner/repo'}
                    responses = [repo_info, [], assets, assets, repo_info, final, assets]
                    with patch.object(r, 'gh_json', side_effect=responses), \
                         patch.object(r, 'github_releases', return_value=[draft, previous]), \
                         patch.object(r, 'gh') as mutate:
                        r.publish('owner/repo', tag, 'a' * 40, files, prefix, changelog)
                    edits = [c for c in mutate.call_args_list if c.args[:2] == ('release', 'edit')]
                    self.assertEqual(len(edits), 1)
                    self.assertIn(expected, edits[0].args)

    def test_draft_only_published_after_all_checksums_match(self):
        with tempfile.TemporaryDirectory() as tmp:
            files = [Path(tmp) / s for s in ('IMTS_LogViewer_Py_V2.1.2.zip', r.SSH_ASSET_NAME)]
            for f in files:
                f.write_bytes(f.name.encode())
            entry = '## V2.1.2\n\n- 本版更新'
            sha = 'a' * 40
            draft = {'id': 42, 'tag_name': 'Py_V2.1.2', 'name': 'Py_V2.1.2', 'draft': True,
                     'target_commitish': sha, 'body': r.release_notes(files, 'Py', entry)}
            final = dict(draft, draft=False)
            assets = [dict(name=f.name, state='uploaded', digest=r.file_digest(f), size=f.stat().st_size) for f in files]
            for invalid_index in (0, 1, None):
                with self.subTest(invalid_index=invalid_index):
                    remote_assets = [dict(a, digest='bad') if i == invalid_index else a for i, a in enumerate(assets)]
                    responses = [{'private': True}, [], remote_assets, remote_assets]
                    if invalid_index is None:
                        responses += [{'private': True}, final, assets]
                    with patch.object(r, 'gh_json', side_effect=responses), patch.object(r, 'github_releases', return_value=[draft]), patch.object(r, 'gh') as mutate:
                        if invalid_index is None:
                            r.publish('owner/repo', draft['tag_name'], sha, files, 'Py', entry)
                            self.assertTrue(any(c.args[:2] == ('release', 'edit') for c in mutate.call_args_list))
                        else:
                            with self.assertRaises(ValueError):
                                r.publish('owner/repo', draft['tag_name'], sha, files, 'Py', entry)
                            self.assertFalse(any(c.args[:2] == ('release', 'edit') for c in mutate.call_args_list))


    def test_republish_renames_assets_without_touching_version(self):
        with tempfile.TemporaryDirectory() as tmp:
            files = [Path(tmp) / s for s in ('IMTS_LogViewer.zip', r.SSH_ASSET_NAME)]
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

    def test_publish_retries_draft_and_published_readback(self):
        tag = 'CS_V2.0.6'
        sha = 'b' * 40
        with tempfile.TemporaryDirectory() as tmp:
            files = [Path(tmp) / r.analyzer_name('CS', '2.0.6'), Path(tmp) / r.SSH_ASSET_NAME]
            for f in files:
                f.write_bytes(f.name.encode())
            entry = '## V2.0.6\n\n- 草稿读回重试'
            previous = {'tag_name': 'CS_V2.0.5', 'draft': False, 'prerelease': False}
            draft = {'id': 18, 'tag_name': tag, 'name': tag, 'draft': True,
                     'target_commitish': sha, 'body': r.release_notes(files, 'CS', entry)}
            final = dict(draft, draft=False)
            mf = r.write_manifest(Path(tmp) / r.CS_MANIFEST_NAME, tag, '2.0.6', files[0], entry)
            assets = [dict(name=f.name, state='uploaded', digest=r.file_digest(f), size=f.stat().st_size)
                      for f in [*files, mf]]
            repo_info = {'private': False, 'full_name': 'owner/repo'}
            responses = [repo_info, [], [], assets, repo_info, draft, final, assets]
            with patch.object(r, 'gh_json', side_effect=responses), \
                 patch.object(r, 'github_releases', return_value=[previous]), \
                 patch.object(r, 'releases_for_tag', side_effect=[[], [], [draft]]), \
                 patch.object(r, 'gh') as mutate, \
                 patch.object(r.time, 'sleep') as sleep:
                r.publish('owner/repo', tag, sha, files, 'CS', entry + '\n\n## V2.0.5\n- 上版')
            self.assertEqual([c.args for c in sleep.call_args_list], [(1,), (2,), (1,)])
            verbs = [c.args[:2] for c in mutate.call_args_list]
            self.assertEqual(verbs, [('release', 'create'), ('release', 'upload'), ('release', 'upload'), ('release', 'upload'), ('release', 'edit')])
            manifest_data = r.json.loads(mf.read_text(encoding='utf-8'))
            self.assertEqual(manifest_data['version'], '2.0.6')
            self.assertEqual(manifest_data['asset'], 'IMTS_LogViewer.zip')
            self.assertEqual(manifest_data['sha256'], r.file_digest(files[0]).removeprefix('sha256:'))

    def test_wait_for_release_fails_on_timeout_or_duplicate(self):
        with patch.object(r, 'releases_for_tag', return_value=[]), patch.object(r.time, 'sleep') as sleep:
            with self.assertRaises(ValueError):
                r.wait_for_release('owner/repo', 'CS_V2.0.6', delays=(1, 2))
        self.assertEqual([c.args for c in sleep.call_args_list], [(1,), (2,)])
        with patch.object(r, 'releases_for_tag', return_value=[{'id': 1}, {'id': 2}]), patch.object(r.time, 'sleep') as sleep:
            with self.assertRaises(ValueError):
                r.wait_for_release('owner/repo', 'CS_V2.0.6', delays=(1, 2))
        sleep.assert_not_called()

    def test_verify_analyzer_zip_requires_changelog_alongside_exe(self):
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            cs_ok = base / 'cs_ok.zip'
            with ZipFile(cs_ok, 'w') as z:
                z.writestr('IMTS_LogViewer/IMTS.LogWorkbench.exe', b'MZ')
                z.writestr('IMTS_LogViewer/更新日志.md', '# 更新日志\n'.encode('utf-8'))
                z.writestr('IMTS_LogViewer/使用说明.md', '# 使用说明\n'.encode('utf-8'))
            r.verify_analyzer_zip(cs_ok, 'CS')

            py_ok = base / 'py_ok.zip'
            with ZipFile(py_ok, 'w') as z:
                z.writestr('IMTS_日志分析软件_V2.1.2.exe', b'MZ')
                z.writestr('更新日志.md', '# 更新日志\n'.encode('utf-8'))
            r.verify_analyzer_zip(py_ok, 'Py')

            bad_cases = [
                ('CS', {'IMTS_LogViewer/IMTS.LogWorkbench.exe': b'MZ'}),
                ('CS', {'IMTS_LogViewer/IMTS.LogWorkbench.exe': b'MZ', 'IMTS_LogViewer/更新日志.md': b'# only changelog'}),
                ('CS', {'IMTS_LogViewer/IMTS.LogWorkbench.exe': b'MZ', 'IMTS_LogViewer/使用说明.md': b'# only guide'}),
                ('CS', {'IMTS_LogViewer/IMTS.LogWorkbench.exe': b'MZ', '更新日志.md': b'# wrong dir', 'IMTS_LogViewer/使用说明.md': b'# guide'}),
                ('CS', {'IMTS_LogViewer/IMTS.LogWorkbench.exe': b'MZ', 'IMTS_LogViewer/更新日志.md': b'# log', '使用说明.md': b'# wrong dir'}),
                ('CS', {'IMTS_LogViewer/IMTS.LogWorkbench.exe': b'MZ', 'IMTS_LogViewer/更新日志.md': b'', 'IMTS_LogViewer/使用说明.md': b'# guide'}),
                ('CS', {'IMTS_LogViewer/IMTS.LogWorkbench.exe': b'MZ', 'IMTS_LogViewer/更新日志.md': b'# log', 'IMTS_LogViewer/使用说明.md': b''}),
                ('Py', {'IMTS_日志分析软件_V2.1.2.exe': b'MZ'}),
                ('Py', {'IMTS_日志分析软件_V2.1.2.exe': b'MZ', 'docs/更新日志.md': b'# wrong dir'}),
                ('Py', {'IMTS_日志分析软件_V2.1.2.exe': b'MZ', '更新日志.md': b''}),
            ]
            for idx, (prefix, entries) in enumerate(bad_cases):
                zip_file = base / f'bad_{idx}.zip'
                with ZipFile(zip_file, 'w') as z:
                    for name, payload in entries.items():
                        z.writestr(name, payload)
                with self.subTest(prefix=prefix, entries=list(entries)), self.assertRaises(ValueError):
                    r.verify_analyzer_zip(zip_file, prefix)

    def test_build_bundles_changelog_alongside_exe_for_cs_and_py(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            desk = root / 'imts_csharp' / 'Desktop'
            desk.mkdir(parents=True)
            (desk / 'Start-Safe.cmd').write_text('@echo off\n', encoding='utf-8')
            (desk / 'IMTS_HostDiag.cmd').write_text('@echo off\n', encoding='utf-8')
            py_log = root / 'src' / 'release_tools' / '更新日志.md'
            py_log.parent.mkdir(parents=True)
            py_log.write_text('# Python 更新日志\n\n## V2.1.2\n- 说明\n', encoding='utf-8')

            def fake_run(*args, **kwargs):
                if args[:2] == ('dotnet', 'publish'):
                    out_dir = Path(args[args.index('-o') + 1])
                    out_dir.mkdir(parents=True, exist_ok=True)
                    (out_dir / 'IMTS.LogWorkbench.exe').write_bytes(b'MZ')
                    (out_dir / 'coreclr.dll').write_bytes(b'MZ')
                    (out_dir / '更新日志.md').write_text('# C# 更新日志\n', encoding='utf-8')
                    (out_dir / '使用说明.md').write_text('# C# 使用说明\n', encoding='utf-8')
                elif any('build_windows.py' in str(a) for a in args):
                    stage_dir = Path(args[args.index('--out') + 1]) / f"V{args[args.index('--version') + 1]}"
                    stage_dir.mkdir(parents=True, exist_ok=True)
                    (stage_dir / 'IMTS_日志分析软件_V2.1.2.exe').write_bytes(b'MZ')

            cs_out = root / 'out_cs'
            py_out = root / 'out_py'
            with patch.object(r, 'ROOT', root), patch.object(r, 'run', side_effect=fake_run), \
                 patch.object(r, 'python_checks'):
                r.build('CS', '2.1.0', cs_out)
                r.build('Py', '2.1.2', py_out)

            with ZipFile(cs_out / 'IMTS_LogViewer.zip') as z:
                names = set(z.namelist())
                self.assertIn('IMTS_LogViewer/IMTS.LogWorkbench.exe', names)
                self.assertIn('IMTS_LogViewer/更新日志.md', names)
                self.assertIn('IMTS_LogViewer/使用说明.md', names)
            with ZipFile(py_out / 'IMTS_LogViewer_Py_V2.1.2.zip') as z:
                names = set(z.namelist())
                self.assertEqual(names, {'IMTS_日志分析软件_V2.1.2.exe', '更新日志.md'})

    def test_archive_tags_names_and_legacy_dedup(self):
        self.assertEqual(r.archive_tag('CS'), 'csharp-release-archive')
        self.assertEqual(r.archive_tag('Py'), 'python-release-archive')
        self.assertEqual(r.archive_asset_name('CS', '2.1.1'), 'IMTS_LogViewer_CS_V2.1.1.zip')
        self.assertEqual(r.archive_asset_name('Py', '2.1.3'), 'IMTS_LogViewer_Py_V2.1.3.zip')
        cs_assets = [
            {'name': 'IMTS-CS-V1.0.8.zip', 'state': 'uploaded'},
            {'name': 'IMTS_LogViewer_CS_V2.0.7.zip', 'state': 'uploaded'},
            {'name': 'IMTS_LogViewer_CS_V2.1.1.zip', 'state': 'starter'},
            {'name': 'IMTS-Probe.zip', 'state': 'uploaded'},
        ]
        self.assertEqual(r.archived_versions(cs_assets, 'CS'), {'1.0.8', '2.0.7'})
        py_assets = [
            {'name': 'IMTS-Py-V2.1.1.zip', 'state': 'uploaded'},
            {'name': 'IMTS_LogViewer_Py_V2.1.3.zip', 'state': 'uploaded'},
        ]
        self.assertEqual(r.archived_versions(py_assets, 'Py'), {'2.1.1', '2.1.3'})

    def test_skipped_versions_plan_uses_latest_commit_and_detects_missing_commits(self):
        releases = [
            {'tag_name': 'CS_V2.1.0', 'draft': False, 'prerelease': False},
            {'tag_name': 'CS_V2.1.2', 'draft': False, 'prerelease': False},
            {'tag_name': 'csharp-release-archive', 'draft': False, 'prerelease': False, 'id': 77},
        ]
        archive_assets = [
            {'name': 'IMTS_LogViewer_CS_V2.0.7.zip', 'state': 'uploaded'},
        ]
        changelog = (
            '## V2.1.3\n- 本版\n\n'
            '## V2.1.2\n- 上版\n\n'
            '## V2.1.1\n- 有提交的跳过版\n\n'
            '## V2.1.0\n- 旧版\n'
        )
        # 场景1：发布 2.1.3 时，上一版是 2.1.2，区间为空，不会误抓更早版本
        with patch.object(r, 'git_versions_between', return_value={}):
            prev, buildable, missing = r.skipped_versions_plan(
                releases, archive_assets, 'main/csharp-net8', 'c' * 40, '2.1.3', changelog)
        self.assertEqual(prev, '2.1.2')
        self.assertEqual(buildable, [])
        self.assertEqual(missing, [])

        # 场景2：发布 2.1.2 时，上一版是 2.1.0，中间跳过 2.1.1（有 Git 提交）与 2.1.11（仅在日志无提交）
        changelog2 = (
            '## V2.1.2\n- 本版\n\n'
            '## V2.1.1\n- Git 存在\n\n'
            '## V2.1.0\n- 旧版\n'
        )
        with patch.object(r, 'git_versions_between', return_value={'2.1.1': '5826818' + '0' * 33}):
            prev, buildable, missing = r.skipped_versions_plan(
                releases, archive_assets, 'main/csharp-net8', '1fa0921' + '0' * 33, '2.1.2', changelog2)
        self.assertEqual(prev, '2.1.0')
        self.assertEqual(buildable, [('2.1.1', '5826818' + '0' * 33)])
        self.assertEqual(missing, [])

        # 已在归档里出现则不再重复归档
        archive_with_211 = [*archive_assets, {'name': 'IMTS_LogViewer_CS_V2.1.1.zip', 'state': 'uploaded'}]
        with patch.object(r, 'git_versions_between', return_value={'2.1.1': '5826818' + '0' * 33}):
            prev, buildable, missing = r.skipped_versions_plan(
                releases, archive_with_211, 'main/csharp-net8', '1fa0921' + '0' * 33, '2.1.2', changelog2)
        self.assertEqual(buildable, [])
        self.assertEqual(missing, [])

        # 仅在日志里出现、无 Git 提交时归入 missing_commits
        changelog3 = '## V2.1.4\n- 本版\n\n## V2.1.3\n- 纯本机版\n\n## V2.1.2\n- 上版\n'
        with patch.object(r, 'git_versions_between', return_value={}):
            prev, buildable, missing = r.skipped_versions_plan(
                releases, archive_assets, 'main/csharp-net8', 'd' * 40, '2.1.4', changelog3)
        self.assertEqual(prev, '2.1.2')
        self.assertEqual(buildable, [])
        self.assertEqual(missing, ['2.1.3'])

    def test_git_versions_between_picks_latest_commit_for_skipped_version(self):
        # 模拟 2.1.0 -> 2.1.1 (c1) -> 2.1.1 fix (c1_fix, 未改版本文件) -> 2.1.2 (c2) -> HEAD (c3, 未改版本文件)
        c0, c1, c1_fix, c2, c3 = ('0' * 40, '1' * 40, '9' * 40, '2' * 40, '3' * 40)
        versions = {c0: '2.1.0', c1: '2.1.1', c1_fix: '2.1.1', c2: '2.1.2', c3: '2.1.2'}

        def fake_run(*args, capture=False, cwd=None):
            if args[:3] == ('git', 'log', '--first-parent'):
                return f'{c2}\n{c1}\n{c0}\n'
            if args[:2] == ('git', 'rev-parse') and args[2] == f'{c2}^1':
                return c1_fix + '\n'
            raise AssertionError(f'Unexpected command: {args}')

        with patch.object(r, 'run', side_effect=fake_run), \
             patch.object(r, 'read_version_at_commit', side_effect=lambda b, sha: versions.get(sha)):
            found = r.git_versions_between('main/csharp-net8', c3, '2.1.2', '2.1.0')
        self.assertEqual(found, {'2.1.1': c1_fix})

    def test_upload_to_archive_never_overwrites_and_verifies_digest(self):
        with tempfile.TemporaryDirectory() as tmp:
            zip_file = Path(tmp) / 'IMTS_LogViewer_CS_V2.1.1.zip'
            zip_file.write_bytes(b'archive-payload')
            archive_rec = {'id': 88, 'tag_name': 'csharp-release-archive', 'draft': False}
            uploaded = {'name': zip_file.name, 'state': 'uploaded',
                        'size': zip_file.stat().st_size, 'digest': r.file_digest(zip_file)}

            # 1) 尚未存在时上传，不带 --clobber，不 edit release，上传后回读校验
            with patch.object(r, 'verify_repo'), \
                 patch.object(r, 'releases_for_tag', return_value=[archive_rec]), \
                 patch.object(r, 'release_assets', side_effect=[[], [uploaded]]), \
                 patch.object(r, 'gh') as mutate:
                changed = r.upload_to_archive('owner/repo', 'CS', '2.1.1', zip_file)
            self.assertTrue(changed)
            self.assertEqual(len(mutate.call_args_list), 1)
            self.assertEqual(mutate.call_args.args[:3], ('release', 'upload', 'csharp-release-archive'))
            self.assertNotIn('--clobber', mutate.call_args.args)

            # 2) 已存在（即使旧命名）时直接跳过不上传
            legacy = {'name': 'IMTS-CS-V2.1.1.zip', 'state': 'uploaded', 'size': 1, 'digest': 'sha256:00'}
            with patch.object(r, 'verify_repo'), \
                 patch.object(r, 'releases_for_tag', return_value=[archive_rec]), \
                 patch.object(r, 'release_assets', return_value=[legacy]), \
                 patch.object(r, 'gh') as mutate:
                changed = r.upload_to_archive('owner/repo', 'CS', '2.1.1', zip_file)
            self.assertFalse(changed)
            mutate.assert_not_called()

    def test_build_archive_mode_uses_versioned_zip_and_root_folder(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            desk = root / 'imts_csharp' / 'Desktop'
            desk.mkdir(parents=True)
            (desk / 'Start-Safe.cmd').write_text('@echo off\n', encoding='utf-8')
            (desk / 'IMTS_HostDiag.cmd').write_text('@echo off\n', encoding='utf-8')
            (root / 'imts_csharp' / '更新日志.md').write_text('# C# 日志\n', encoding='utf-8')
            (root / 'imts_csharp' / '使用说明.md').write_text('# C# 说明\n', encoding='utf-8')
            checks_prog = root / 'imts_csharp' / 'Checks' / 'Program.cs'
            checks_prog.parent.mkdir(parents=True)
            checks_prog.write_text('args.Contains("--time-range") && args.Contains("--raw-names")', encoding='utf-8')

            calls = []

            def fake_run(*args, **kwargs):
                calls.append((args, kwargs))
                if args[:2] == ('dotnet', 'publish'):
                    out_dir = Path(args[args.index('-o') + 1])
                    out_dir.mkdir(parents=True, exist_ok=True)
                    (out_dir / 'IMTS.LogWorkbench.exe').write_bytes(b'MZ')
                    (out_dir / 'coreclr.dll').write_bytes(b'MZ')

            out = root / 'archive_out'
            with patch.object(r, 'run', side_effect=fake_run):
                zip_path = r.build('CS', '2.1.1', out, repo_root=root, archive_mode=True)
            self.assertEqual(zip_path.name, 'IMTS_LogViewer_CS_V2.1.1.zip')
            check_flags = [args[-1] for args, _ in calls if args[:2] == ('dotnet', 'run')]
            self.assertEqual(check_flags, ['--time-range', '--raw-names'])
            with ZipFile(zip_path) as z:
                names = set(z.namelist())
                self.assertIn('IMTS_LogViewer_CS_V2.1.1/IMTS.LogWorkbench.exe', names)
                self.assertIn('IMTS_LogViewer_CS_V2.1.1/更新日志.md', names)
                self.assertIn('IMTS_LogViewer_CS_V2.1.1/使用说明.md', names)

    def test_archive_local_packages_version_dir_and_verifies_without_upload(self):
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            src_dir = base / 'V2.1.1'
            src_dir.mkdir()
            (src_dir / 'IMTS.LogWorkbench.exe').write_bytes(b'MZ')
            (src_dir / '更新日志.md').write_text('# log\n', encoding='utf-8')
            (src_dir / '使用说明.md').write_text('# guide\n', encoding='utf-8')
            out = base / 'out'
            with patch.object(r, 'upload_to_archive') as upload:
                zip_path = r.archive_local('CS', '2.1.1', src_dir, out, 'owner/repo', verify_only=True)
            upload.assert_not_called()
            self.assertEqual(zip_path.name, 'IMTS_LogViewer_CS_V2.1.1.zip')
            with ZipFile(zip_path) as z:
                self.assertEqual(set(z.namelist()), {
                    'IMTS_LogViewer_CS_V2.1.1/IMTS.LogWorkbench.exe',
                    'IMTS_LogViewer_CS_V2.1.1/更新日志.md',
                    'IMTS_LogViewer_CS_V2.1.1/使用说明.md',
                })

    def test_plan_detects_unarchived_skipped_version_on_non_bump_push(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            csproj = root / 'imts_csharp' / 'Desktop' / 'Desktop.csproj'
            csproj.parent.mkdir(parents=True)
            csproj.write_text('<Project><PropertyGroup><Version>2.1.2</Version></PropertyGroup></Project>', encoding='utf-8')
            changelog = root / 'imts_csharp' / '更新日志.md'
            changelog.write_text('## V2.1.2\n- b\n\n## V2.1.1\n- a\n\n## V2.1.0\n- o\n', encoding='utf-8')
            output = root / 'github_output.txt'
            releases = [
                {'tag_name': 'CS_V2.1.0', 'draft': False, 'prerelease': False},
                {'tag_name': 'CS_V2.1.2', 'draft': False, 'prerelease': False},
                {'tag_name': 'csharp-release-archive', 'draft': False, 'prerelease': False, 'id': 10},
            ]
            with patch.object(r, 'ROOT', root), \
                 patch.dict(r.os.environ, {'GITHUB_OUTPUT': str(output)}), \
                 patch.object(r, 'run', return_value='f' * 40), \
                 patch.object(r, 'read_version_at_commit', return_value='2.1.2'), \
                 patch.object(r, 'github_releases', return_value=releases), \
                 patch.object(r, 'release_assets', return_value=[]), \
                 patch.object(r, 'git_versions_between', return_value={'2.1.1': '5' * 40}):
                r.plan('main/csharp-net8', 'e' * 40, False, repo='owner/repo')
            lines = dict(line.split('=', 1) for line in output.read_text(encoding='utf-8').splitlines())
            self.assertEqual(lines['tag'], '')
            self.assertEqual(lines['archive_versions'], '2.1.1')


if __name__ == '__main__':
    unittest.main()
