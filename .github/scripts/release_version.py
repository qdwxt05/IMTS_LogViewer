"""Plan, build and publish Windows releases for the two IMTS branches."""
import argparse
import ast
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import time
from pathlib import Path
from xml.etree import ElementTree
from zipfile import ZIP_DEFLATED, ZipFile

ROOT = Path(__file__).resolve().parents[2]
BRANCHES = {
    'main/csharp-net8': ('CS', 'imts_csharp/Desktop/Desktop.csproj'),
    'main/python': ('Py', 'src/release_tools/build_windows.py'),
}
LEGACY_VERSION_PATHS = {'Py': ('release_tools/build_windows.py',)}
ARCHIVE_TAGS = {'CS': 'csharp-release-archive', 'Py': 'python-release-archive'}
CHANGELOG_SOURCES = {'CS': Path('imts_csharp/更新日志.md'), 'Py': Path('src/release_tools/更新日志.md')}
BUNDLED_CHANGELOG_NAME = '更新日志.md'
BUNDLED_GUIDE_NAME = '使用说明.md'
VERSION = re.compile(r'(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)')
SHA = re.compile(r'[0-9a-f]{40}')
SSH_TAG = 'ssh-log-downloader'
SSH_ARCHIVE = 'SSHLogDownloader-win-x64.zip'
SSH_SOURCE_NAME = 'SSH日志下载器.exe'
SSH_ASSET_NAME = 'SSHLogDownloader-win-x64.exe'
SSH_DIGEST = 'sha256:dd578292a68d325d826d8c417609af2363733c0f0d255cec16a896e9b72210f6'
CS_ASSET_NAME = 'IMTS_LogViewer.zip'
CS_MANIFEST_NAME = 'latest-cs.json'
CS_EMBEDDED_SSH_MIN_VERSION = (2, 1, 0)
EDITION_LABEL = {'CS': 'C# .NET 8', 'Py': 'Python'}
# Only the C# edition carries GitHub's "Latest" badge; Python releases are always marked
# non-latest so a later Python publication can never steal the badge from C#.
LATEST_EDITION = 'CS'
READBACK_DELAYS = (1, 2, 3, 5, 8)


def version_parts(version):
    match = VERSION.fullmatch(version) if isinstance(version, str) else None
    if not match:
        raise ValueError(f'Expected a version like 1.2.3, got {version!r}')
    return tuple(map(int, match.groups()))


def parse_version(branch, source):
    prefix, _ = BRANCHES[branch]
    if prefix == 'CS':
        values = [node.text for node in ElementTree.fromstring(source).findall('./PropertyGroup/Version')]
    else:
        values = [ast.literal_eval(node.value) for node in ast.parse(source).body
                  if isinstance(node, ast.Assign) and any(isinstance(t, ast.Name) and t.id == 'CURRENT' for t in node.targets)]
    if len(values) != 1:
        raise ValueError(f'{branch} must declare its version once')
    version_parts(values[0])
    return values[0]


def release_tag(branch, current, previous, *, verify_only=False):
    if branch not in BRANCHES:
        raise ValueError(f'Not an IMTS release branch: {branch}')
    version = version_parts(current)
    if verify_only or (previous is not None and version > version_parts(previous)):
        return f'{BRANCHES[branch][0]}_V{current}'
    return None


def run(*args, capture=False, cwd=None):
    return subprocess.run(args, cwd=cwd or ROOT, check=True, text=True, encoding='utf-8',
                          stdout=subprocess.PIPE if capture else None).stdout


def read_version_at_commit(branch, commit):
    prefix, path = BRANCHES[branch]
    target = path
    if prefix == 'Py' and not run('git', 'ls-tree', commit, '--', path, capture=True).strip():
        target = LEGACY_VERSION_PATHS['Py'][0]
    try:
        source = run('git', 'show', f'{commit}:{target}', capture=True).lstrip('\ufeff')
    except subprocess.CalledProcessError:
        return None
    return parse_version(branch, source)


def git_versions_between(branch, head_commit, version, previous):
    """Find the latest first-parent commit for each version strictly in (previous, version)."""
    if branch not in BRANCHES:
        raise ValueError(f'Not an IMTS release branch: {branch}')
    prefix, path = BRANCHES[branch]
    current_key = version_parts(version)
    lower_key = version_parts(previous) if previous else None
    paths = (path, *LEGACY_VERSION_PATHS.get(prefix, ()))
    raw = run('git', 'log', '--first-parent', '--format=%H', head_commit, '--', *paths, capture=True)
    changes = [line.strip() for line in raw.splitlines() if line.strip()]
    found = {}
    for index, commit in enumerate(changes):
        ver = read_version_at_commit(branch, commit)
        if ver is None:
            continue
        key = version_parts(ver)
        if lower_key is not None and key <= lower_key:
            break
        if key >= current_key or ver in found:
            continue
        candidate = head_commit if index == 0 else run('git', 'rev-parse', f'{changes[index - 1]}^1', capture=True).strip()
        if read_version_at_commit(branch, candidate) != ver:
            candidate = commit
        found[ver] = candidate
    return dict(sorted(found.items(), key=lambda item: version_parts(item[0])))


def plan(branch, previous_commit, verify_only, repo='', archive_only_dispatch=False):
    if branch not in BRANCHES:
        raise ValueError(f'Not an IMTS release branch: {branch}')
    prefix, path = BRANCHES[branch]
    current = parse_version(branch, (ROOT / path).read_text(encoding='utf-8-sig'))
    previous = None
    if not verify_only and not archive_only_dispatch and previous_commit and previous_commit != '0' * 40:
        if not SHA.fullmatch(previous_commit):
            raise ValueError('Invalid before-commit SHA')
        run('git', 'merge-base', '--is-ancestor', previous_commit, 'HEAD')
        previous = read_version_at_commit(branch, previous_commit)
    tag = None if archive_only_dispatch else release_tag(branch, current, previous, verify_only=verify_only)
    archive_versions = []
    if repo and (archive_only_dispatch or (not verify_only and tag is None)):
        releases = github_releases(repo)
        if archive_only_dispatch or current in published_versions(releases, prefix):
            archive_rec = find_archive_release(releases, prefix)
            assets = release_assets(repo, archive_rec['id']) if archive_rec else []
            head = run('git', 'rev-parse', 'HEAD', capture=True).strip()
            changelog = (ROOT / CHANGELOG_SOURCES[prefix]).read_text(encoding='utf-8-sig')
            _, buildable, _ = skipped_versions_plan(releases, assets, branch, head, current, changelog)
            archive_versions = [ver for ver, _ in buildable]
    archive_note = f'; archive skipped: {",".join(archive_versions)}' if archive_versions else ''
    print(f'{branch}: {previous or "no prior push version"} -> {current}; {tag or "skip (version not increased)"}{archive_note}')
    with Path(os.environ['GITHUB_OUTPUT']).open('a', encoding='utf-8') as output:
        output.write(f'version={current}\nprefix={prefix}\ntag={tag or ""}\narchive_versions={",".join(archive_versions)}\n')

def analyzer_name(prefix, version):
    version_parts(version)
    if prefix not in EDITION_LABEL:
        raise ValueError('Invalid edition prefix')
    return CS_ASSET_NAME if prefix == 'CS' else f'IMTS_LogViewer_{prefix}_V{version}.zip'


def archive_tag(prefix):
    if prefix not in ARCHIVE_TAGS:
        raise ValueError('Invalid edition prefix')
    return ARCHIVE_TAGS[prefix]


def archive_asset_name(prefix, version):
    version_parts(version)
    if prefix not in EDITION_LABEL:
        raise ValueError('Invalid edition prefix')
    return f'IMTS_LogViewer_{prefix}_V{version}.zip'


def manifest_name(prefix):
    if prefix not in EDITION_LABEL:
        raise ValueError('Invalid edition prefix')
    return CS_MANIFEST_NAME if prefix == 'CS' else None


def includes_ssh_downloader(prefix, version):
    if prefix not in EDITION_LABEL:
        raise ValueError('Invalid edition prefix')
    return prefix != 'CS' or version_parts(version) < CS_EMBEDDED_SSH_MIN_VERSION


def write_manifest(path, tag, version, analyzer_file, notes):
    payload = {
        'version': version,
        'tag': tag,
        'asset': analyzer_file.name,
        'size': analyzer_file.stat().st_size,
        'sha256': file_digest(analyzer_file).removeprefix('sha256:'),
        'notes': notes,
    }
    path.write_text(json.dumps(payload, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    return path


def release_title(prefix, version):
    version_parts(version)
    if prefix not in EDITION_LABEL:
        raise ValueError('Invalid edition prefix')
    return f'{prefix}_V{version}'


def latest_flag(prefix):
    return 'true' if prefix == LATEST_EDITION else 'false'


def python_checks(repo_root=None):
    # The hosted Windows desktop does not provide the layout used by local Tk GUI tests.
    base_root = repo_root or ROOT
    env = dict(os.environ, PYTHONPATH=os.pathsep.join(filter(None, ('src', os.environ.get('PYTHONPATH')))))
    for pattern in ('test_export.py', 'test_recorded_variables.py', 'test_timing_and_total.py', 'test_viewer.py'):
        subprocess.run((sys.executable, '-B', '-m', 'unittest', 'discover', '-s', 'src/log_csv_tool/tests',
                        '-p', pattern, '-q'), cwd=base_root, check=True, env=env)
    subprocess.run((sys.executable, '-B', '-m', 'unittest', 'discover', '-s', 'src/release_tools/tests',
                    '-p', 'test_parity_release.py', '-q'), cwd=base_root, check=True, env=env)


def verify_analyzer_zip(zip_path, prefix, *, require_guide=None):
    if prefix not in EDITION_LABEL:
        raise ValueError('Invalid edition prefix')
    if require_guide is None:
        require_guide = prefix == 'CS'
    with ZipFile(zip_path) as archive:
        if archive.testzip() is not None:
            raise ValueError('Analyzer ZIP failed its integrity check')
        infos = {info.filename: info for info in archive.infolist() if not info.is_dir()}
        if prefix == 'CS':
            exe_entries = [name for name in infos
                           if name == 'IMTS.LogWorkbench.exe' or name.endswith('/IMTS.LogWorkbench.exe')]
        else:
            exe_entries = [name for name in infos if name.lower().endswith('.exe') and '/' not in name]
        if len(exe_entries) != 1:
            raise ValueError(f'Analyzer ZIP must contain one main EXE, found {exe_entries}')
        exe_dir = exe_entries[0].rpartition('/')[0]
        required_docs = (BUNDLED_CHANGELOG_NAME, BUNDLED_GUIDE_NAME) if (prefix == 'CS' and require_guide) else (BUNDLED_CHANGELOG_NAME,)
        for doc_name in required_docs:
            doc_entry = f'{exe_dir}/{doc_name}' if exe_dir else doc_name
            info = infos.get(doc_entry)
            if info is None or info.file_size <= 0:
                raise ValueError(f'Analyzer ZIP must bundle non-empty {doc_entry} alongside {exe_entries[0]}')


def _csharp_check_flags(base_root, archive_mode):
    defaults = ('--time-range', '--raw-names', '--ssh-downloader', '--layout-schema')
    if not archive_mode:
        return defaults
    program = base_root / 'imts_csharp' / 'Checks' / 'Program.cs'
    if not program.is_file():
        return ()
    text = program.read_text(encoding='utf-8-sig')
    return tuple(flag for flag in defaults if flag in text)


def build(prefix, version, out, *, repo_root=None, archive_mode=False):
    base_root = repo_root or ROOT
    run_kwargs = {'cwd': base_root} if repo_root is not None else {}
    name = archive_asset_name(prefix, version) if archive_mode else analyzer_name(prefix, version)
    out.mkdir(parents=True, exist_ok=False)
    stage = out / 'build'
    require_guide = prefix == 'CS'
    if prefix == 'CS':
        dest = stage / Path(name).stem
        desk = base_root / 'imts_csharp' / 'Desktop'
        flags = _csharp_check_flags(base_root, archive_mode)
        for index, flag in enumerate(flags):
            args = ['dotnet', 'run', '-c', 'Release']
            if index > 0:
                args.append('--no-build')
            args.extend(['--project', 'imts_csharp/Checks', '--', flag])
            run(*args, **run_kwargs)
        run('dotnet', 'publish', str(desk / 'Desktop.csproj'), '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
            '-p:PublishSingleFile=false', '-p:DebugType=none', '-p:DebugSymbols=false', '-o', str(dest), **run_kwargs)
        for filename in ('Start-Safe.cmd', 'IMTS_HostDiag.cmd'):
            src_script = desk / filename
            if src_script.is_file() or not archive_mode:
                shutil.copy2(src_script, dest / filename)
        changelog_src = base_root / CHANGELOG_SOURCES['CS']
        if archive_mode and changelog_src.is_file() and not (dest / BUNDLED_CHANGELOG_NAME).is_file():
            shutil.copy2(changelog_src, dest / BUNDLED_CHANGELOG_NAME)
        guide_src = base_root / 'imts_csharp' / BUNDLED_GUIDE_NAME
        if archive_mode:
            require_guide = guide_src.is_file()
            if require_guide and not (dest / BUNDLED_GUIDE_NAME).is_file():
                shutil.copy2(guide_src, dest / BUNDLED_GUIDE_NAME)
        required = ['IMTS.LogWorkbench.exe', BUNDLED_CHANGELOG_NAME, 'coreclr.dll']
        if require_guide:
            required.append(BUNDLED_GUIDE_NAME)
        for filename in required:
            if not (dest / filename).is_file():
                raise ValueError(f'Incomplete C# package: missing {filename}')
        files = sorted(f for f in dest.rglob('*') if f.is_file())
    else:
        python_checks(repo_root=repo_root)
        run(sys.executable, '-B', 'src/release_tools/build_windows.py', '--version', version, '--out', str(stage), **run_kwargs)
        version_dir = stage / f'V{version}'
        exe_files = list(version_dir.glob('*.exe'))
        if len(exe_files) != 1:
            raise ValueError('Expected exactly one Python analyzer EXE')
        changelog_src = base_root / CHANGELOG_SOURCES['Py']
        if not changelog_src.is_file() or changelog_src.stat().st_size <= 0:
            raise ValueError(f'Incomplete Python package: missing {changelog_src}')
        changelog_dst = version_dir / BUNDLED_CHANGELOG_NAME
        if not changelog_dst.is_file():
            shutil.copy2(changelog_src, changelog_dst)
        files = [exe_files[0], changelog_dst]
    with ZipFile(out / name, 'w', ZIP_DEFLATED, compresslevel=6) as archive:
        for file in files:
            archive.write(file, file.relative_to(stage).as_posix() if prefix == 'CS' else file.name)
    verify_analyzer_zip(out / name, prefix, require_guide=require_guide)
    print(f'Built {name}')
    return out / name


def bytes_digest(data):
    return 'sha256:' + hashlib.sha256(data).hexdigest()


def file_digest(path):
    with path.open('rb') as stream:
        return 'sha256:' + hashlib.file_digest(stream, 'sha256').hexdigest()


def extract_ssh(archive, destination, expected_digest):
    with ZipFile(archive) as data:
        payload = data.read(SSH_SOURCE_NAME)
    if not payload.startswith(b'MZ') or bytes_digest(payload) != expected_digest:
        raise ValueError('Pinned SSH downloader checksum does not match')
    destination.write_bytes(payload)


def gh(*args, capture=False):
    return run('gh', *args, capture=capture)


def gh_json(*args):
    return json.loads(gh('api', *args, capture=True))


def github_releases(repo):
    pages = gh_json('--paginate', '--slurp', f'repos/{repo}/releases?per_page=100')
    return [release for page in pages for release in page]


def release_assets(repo, release_id):
    pages = gh_json('--paginate', '--slurp', f'repos/{repo}/releases/{release_id}/assets?per_page=100')
    return [asset for page in pages for asset in page]


def releases_for_tag(repo, tag):
    return [release for release in github_releases(repo) if release['tag_name'] == tag]


def find_archive_release(releases, prefix):
    tag = archive_tag(prefix)
    matches = [release for release in releases if release['tag_name'] == tag]
    if len(matches) > 1:
        raise ValueError(f'Multiple archive release records for {tag}')
    if not matches or matches[0]['draft']:
        return None
    return matches[0]


def published_versions(releases, prefix):
    if prefix not in EDITION_LABEL:
        raise ValueError('Invalid edition prefix')
    tag_pattern = re.compile(rf'{re.escape(prefix)}_V({VERSION.pattern})')
    found = set()
    for record in releases:
        if record['draft'] or record.get('prerelease'):
            continue
        match = tag_pattern.fullmatch(record['tag_name'])
        if match:
            found.add(match[1])
    return found


def archived_versions(assets, prefix):
    if prefix not in EDITION_LABEL:
        raise ValueError('Invalid edition prefix')
    pattern = re.compile(rf'(?:IMTS_LogViewer_{re.escape(prefix)}_V|IMTS-{re.escape(prefix)}-V)({VERSION.pattern})\.zip')
    found = set()
    for asset in assets:
        if asset.get('state', 'uploaded') != 'uploaded':
            continue
        match = pattern.fullmatch(asset.get('name', ''))
        if match:
            found.add(match[1])
    return found


def changelog_versions_between(text, version, previous):
    current = version_parts(version)
    lower = version_parts(previous) if previous else None
    heading = re.compile(rf'^##[ \t]+V({VERSION.pattern})(?=[ \t（(｜|：:—-]|$)')
    found = {}
    for section in re.split(r'(?m)(?=^##[ \t]+)', text):
        title = section.strip().partition('\n')[0]
        match = heading.match(title)
        if not match:
            continue
        key = version_parts(match[1])
        if key >= current or (lower is not None and key <= lower):
            continue
        found[key] = match[1]
    return [found[key] for key in sorted(found)]


def skipped_versions_plan(releases, archive_assets_list, branch, head_commit, version, changelog_text):
    prefix, _ = BRANCHES[branch]
    previous = previous_published_version(releases, prefix, version)
    published = published_versions(releases, prefix)
    archived = archived_versions(archive_assets_list, prefix)
    from_changelog = set(changelog_versions_between(changelog_text, version, previous))
    from_git = git_versions_between(branch, head_commit, version, previous)
    candidates = sorted((from_changelog | from_git.keys()) - published - archived, key=version_parts)
    buildable = [(ver, from_git[ver]) for ver in candidates if ver in from_git]
    missing_commits = [ver for ver in candidates if ver not in from_git]
    return previous, buildable, missing_commits


def wait_for_release(repo, tag, delays=READBACK_DELAYS):
    for delay in (*delays, None):
        matches = releases_for_tag(repo, tag)
        if len(matches) == 1:
            return matches[0]
        if len(matches) > 1:
            raise ValueError(f'Multiple release records for {tag}')
        if delay is not None:
            time.sleep(delay)
    raise ValueError(f'Created draft release {tag} did not appear in GitHub API readback')


def previous_published_version(releases, prefix, version):
    current = version_parts(version)
    tag_pattern = re.compile(rf'{re.escape(prefix)}_V({VERSION.pattern})')
    eligible = []
    for record in releases:
        if record['draft'] or record.get('prerelease'):
            continue
        match = tag_pattern.fullmatch(record['tag_name'])
        if match and version_parts(match[1]) < current:
            eligible.append(match[1])
    return max(eligible, key=version_parts, default=None)


def changelog_range(text, version, previous):
    current = version_parts(version)
    lower = version_parts(previous) if previous else None
    heading = re.compile(rf'^##[ \t]+V({VERSION.pattern})(?=[ \t（(｜|：:—-]|$)')
    entries = {}
    for section in re.split(r'(?m)(?=^##[ \t]+)', text):
        title, _, body = section.strip().partition('\n')
        match = heading.match(title)
        if not match:
            continue
        key = version_parts(match[1])
        if key > current or (lower is not None and key <= lower):
            continue
        if key in entries or not body.strip():
            raise ValueError(f'Changelog must contain one nonempty ## V{match[1]} entry')
        entries[key] = section.strip()
    if current not in entries:
        raise ValueError(f'Changelog must contain one nonempty ## V{version} entry')
    return '\n\n'.join(entries[key] for key in sorted(entries, reverse=True))


def release_notes(files, prefix, entry=None):
    changes = f'\n{entry}\n' if entry else ''
    has_ssh = any(f.name == SSH_ASSET_NAME for f in files)
    pkg_desc = '分析器发布包。' if has_ssh or prefix != 'CS' else '分析器发布包（已内置 SSH 只读日志下载）。'
    ssh_line = f'- `{SSH_ASSET_NAME}`：独立 SSH 日志下载器，无需解压。\n' if has_ssh else ''
    extra = f'- `{CS_MANIFEST_NAME}`：客户端自动检查更新元数据（含版本号与 SHA-256）。\n' if manifest_name(prefix) else ''
    return (f'IMTS 磁驱日志分析器 · {EDITION_LABEL[prefix]} Windows x64。\n\n'
            f'- `{files[0].name}`：{pkg_desc}\n'
            f'{ssh_line}'
            f'{extra}'
            f'{changes}\n<!-- managed-by-imts-release-workflow -->')


def verify_repo(repo):
    info = gh_json(f'repos/{repo}')
    if not isinstance(info, dict) or (info.get('full_name') and info['full_name'].lower() != repo.lower()):
        raise ValueError(f'Unable to verify target repository: {repo}')


def expected_assets(files):
    return {f.name: (f.stat().st_size, file_digest(f)) for f in files}


def asset_matches(asset, expected):
    return (asset['state'] == 'uploaded' and asset['name'] in expected and
            (asset['size'], asset.get('digest')) == expected[asset['name']])


def publish(repo, tag, commit, files, prefix, changelog):
    verify_repo(repo)
    releases = github_releases(repo)
    existing = [release for release in releases if release['tag_name'] == tag]
    if len(existing) > 1:
        raise ValueError(f'Multiple release records for {tag}')
    record = existing[0] if existing else None
    if record and not record['draft']:
        print(f'{tag} already published; unchanged')
        return
    refs = gh_json(f'repos/{repo}/git/matching-refs/tags/{tag}')
    if any(ref['ref'] == f'refs/tags/{tag}' and ref['object']['sha'] != commit for ref in refs):
        raise ValueError(f'Existing {tag} points to a different commit')
    version = tag.removeprefix(f'{prefix}_V')
    required = [analyzer_name(prefix, version)]
    if includes_ssh_downloader(prefix, version):
        required.append(SSH_ASSET_NAME)
    if [f.name for f in files] != required:
        raise ValueError(f'{tag} requires exact attachments {required}, got {[f.name for f in files]}')
    previous = previous_published_version(releases, prefix, version)
    entry = changelog_range(changelog, version, previous)
    notes = release_notes(files, prefix, entry)
    upload_files = list(files)
    manifest = manifest_name(prefix)
    if manifest:
        upload_files.append(write_manifest(files[0].parent / manifest, tag, version, files[0], entry))
    latest = latest_flag(prefix)
    if record is None:
        gh('release', 'create', tag, '--repo', repo, '--target', commit,
           '--title', tag, '--notes', notes, '--draft', f'--latest={latest}')
        record = wait_for_release(repo, tag)
    if not record['draft'] or record['target_commitish'] != commit or record['name'] != tag or record['body'] != notes:
        raise ValueError(f'Refusing to change an unrelated draft: {tag}')
    endpoint = f'repos/{repo}/releases/{record["id"]}'
    expected = expected_assets(upload_files)

    def matches(asset):
        return asset_matches(asset, expected)

    assets = {a['name']: a for a in gh_json(endpoint + '/assets?per_page=100')}
    if assets.keys() - expected.keys():
        raise ValueError(f'Unexpected attachments in draft: {tag}')
    for file in upload_files:
        asset = assets.get(file.name)
        if not asset or not matches(asset):
            args = ['--clobber'] if asset else []
            gh('release', 'upload', tag, str(file), '--repo', repo, *args)
    verified = gh_json(endpoint + '/assets?per_page=100')
    if len(verified) != len(expected) or {a['name'] for a in verified} != expected.keys() or not all(map(matches, verified)):
        raise ValueError(f'Attachment checksum mismatch; {tag} left as a draft')
    verify_repo(repo)
    gh('release', 'edit', tag, '--repo', repo, '--draft=false', f'--latest={latest}')
    for delay in (*READBACK_DELAYS[:3], None):
        published = gh_json(endpoint)
        if not published['draft']:
            break
        if delay is not None:
            time.sleep(delay)
    after = gh_json(endpoint + '/assets?per_page=100')
    if (published['draft'] or published['name'] != tag or published['body'] != notes or len(after) != len(expected) or
            {a['name'] for a in after} != expected.keys() or not all(map(matches, after))):
        raise ValueError(f'Published release {tag} failed readback')
    print(f'Published {tag} with {len(upload_files)} verified assets')


def republish(repo, tag, files, prefix):
    """Rename the attachments and title of an already published release in place.

    The version, tag and target commit stay untouched: only the asset names, the
    Latest badge are brought in line with the current rules; preserve existing notes.
    """
    verify_repo(repo)
    existing = releases_for_tag(repo, tag)
    if len(existing) != 1:
        raise ValueError(f'Expected exactly one release for {tag}, found {len(existing)}')
    record = existing[0]
    if record['draft']:
        raise ValueError(f'{tag} is still a draft; publish it instead of republishing')
    endpoint = f'repos/{repo}/releases/{record["id"]}'
    expected = expected_assets(files)
    if len(expected) != 2:
        raise ValueError(f'Republishing {tag} must ship exactly two assets')
    before = gh_json(endpoint + '/assets?per_page=100')
    if any(a['name'] == 'CHANGELOG.md' for a in before):
        raise ValueError(f'Legacy renaming is not available for {tag} with a changelog attachment')
    for stale in before:
        if stale['name'] not in expected:
            print(f'Deleting stale attachment {stale["name"]}')
            gh('api', '-X', 'DELETE', endpoint + f'/assets/{stale["id"]}', '--silent')
    for name, (size, digest) in expected.items():
        asset = next((a for a in gh_json(endpoint + '/assets?per_page=100') if a['name'] == name), None)
        if not asset or not asset_matches(asset, expected):
            args = ['--clobber'] if asset else []
            gh('release', 'upload', tag, str(next(f for f in files if f.name == name)), '--repo', repo, *args)
    notes = record.get('body') or release_notes(files, prefix)
    latest = latest_flag(prefix)
    gh('release', 'edit', tag, '--repo', repo, '--title', tag, '--notes', notes, f'--latest={latest}')
    published = gh_json(endpoint)
    after = gh_json(endpoint + '/assets?per_page=100')
    if (published['draft'] or published['name'] != tag or published['body'] != notes or
            len(after) != 2 or {a['name'] for a in after} != expected.keys() or
            not all(asset_matches(a, expected) for a in after)):
        raise ValueError(f'Republished release {tag} failed readback')
    print(f'Republished {tag} with {sorted(expected)}')


def finish(prefix, version, out, repo, commit, verify_only):
    if not SHA.fullmatch(commit) or run('git', 'rev-parse', 'HEAD', capture=True).strip() != commit:
        raise ValueError('Release commit must match the checkout')
    filename = analyzer_name(prefix, version)
    tag = release_title(prefix, version)
    source = ROOT / CHANGELOG_SOURCES[prefix]
    changelog = source.read_text(encoding='utf-8-sig')
    files = [out / filename]
    if includes_ssh_downloader(prefix, version):
        archive, downloader = out / SSH_ARCHIVE, out / SSH_ASSET_NAME
        gh('release', 'download', SSH_TAG, '--repo', repo, '--pattern', SSH_ARCHIVE, '--output', str(archive), '--clobber')
        extract_ssh(archive, downloader, SSH_DIGEST)
        files.append(downloader)
    for f in files:
        print(f'{f.name} {file_digest(f)}')
    if verify_only:
        previous = previous_published_version(github_releases(repo), prefix, version)
        notes = changelog_range(changelog, version, previous)
        manifest = manifest_name(prefix)
        if manifest:
            mf = write_manifest(out / manifest, tag, version, files[0], notes)
            print(f'{mf.name} {file_digest(mf)}')
        print(f'Changelog headings for {tag}:')
        for line in notes.splitlines():
            if line.startswith('## '):
                print(line)
        print(f'Verified {tag} (no publication)')
    else:
        publish(repo, tag, commit, files, prefix, changelog)


def rename_published(prefix, version, out, repo, verify_only):
    """Re-upload an already published release under the current file-name rule.

    The bytes are taken from the existing release, so no rebuild is involved and
    the published analyzer keeps its checksum; only the file name, the release
    title and the Latest badge change.
    """
    tag = release_title(prefix, version)
    record, = releases_for_tag(repo, tag) or [None]
    if record is None:
        raise ValueError(f'No published release for {tag}')
    if record['draft']:
        raise ValueError(f'{tag} is still a draft; publish it instead of republishing')
    out.mkdir(parents=True, exist_ok=True)
    name = analyzer_name(prefix, version)
    target = out / name
    if not target.is_file():
        current = [a['name'] for a in gh_json(f'repos/{repo}/releases/{record["id"]}/assets?per_page=100')
                   if a['name'].endswith('.zip') and a['name'] != SSH_ARCHIVE]
        if len(current) != 1:
            raise ValueError(f'{tag} must carry exactly one analyzer ZIP, found {current}')
        print(f'Renaming {current[0]} -> {name}')
        gh('release', 'download', tag, '--repo', repo, '--pattern', current[0], '--output', str(target), '--clobber')
    downloader = out / SSH_ASSET_NAME
    if not downloader.is_file():
        archive = out / SSH_ARCHIVE
        gh('release', 'download', SSH_TAG, '--repo', repo, '--pattern', SSH_ARCHIVE, '--output', str(archive), '--clobber')
        extract_ssh(archive, downloader, SSH_DIGEST)
    files = [target, downloader]
    for f in files:
        if not f.is_file():
            raise ValueError(f'Missing {f}')
        print(f'{f.name} {file_digest(f)}')
    if verify_only:
        print(f'Verified {tag} (no republication)')
        return
    republish(repo, tag, files, prefix)


def upload_to_archive(repo, prefix, version, zip_path):
    """Upload a skipped-version ZIP to the edition's archive release without overwriting."""
    verify_repo(repo)
    tag = archive_tag(prefix)
    expected_name = archive_asset_name(prefix, version)
    if zip_path.name != expected_name:
        raise ValueError(f'Archive asset for {prefix} V{version} must be named {expected_name}, got {zip_path.name}')
    matches = releases_for_tag(repo, tag)
    if len(matches) != 1 or matches[0]['draft']:
        raise ValueError(f'Expected one published archive release for {tag}, found {len(matches)}')
    record = matches[0]
    existing = release_assets(repo, record['id'])
    if version in archived_versions(existing, prefix) or any(a['name'] == zip_path.name for a in existing):
        print(f'{zip_path.name} already archived in {tag}; unchanged')
        return False
    expected = expected_assets([zip_path])
    gh('release', 'upload', tag, str(zip_path), '--repo', repo)
    for delay in (*READBACK_DELAYS[:3], None):
        after = release_assets(repo, record['id'])
        uploaded = next((a for a in after if a['name'] == zip_path.name), None)
        if uploaded and asset_matches(uploaded, expected):
            print(f'Archived {zip_path.name} into {tag}')
            return True
        if delay is not None:
            time.sleep(delay)
    raise ValueError(f'Archived asset {zip_path.name} in {tag} failed readback verification')


def archive_skipped(branch, version, out, repo, commit, verify_only=False):
    """Build and archive any versions skipped between the previous published release and version."""
    if branch not in BRANCHES:
        raise ValueError(f'Not an IMTS release branch: {branch}')
    if not SHA.fullmatch(commit) or run('git', 'rev-parse', 'HEAD', capture=True).strip() != commit:
        raise ValueError('Archive check commit must match the checkout')
    prefix, _ = BRANCHES[branch]
    tag = archive_tag(prefix)
    changelog = (ROOT / CHANGELOG_SOURCES[prefix]).read_text(encoding='utf-8-sig')
    releases = github_releases(repo)
    archive_rec = find_archive_release(releases, prefix)
    if archive_rec is None:
        raise ValueError(f'Published archive release {tag} not found in {repo}')
    assets = release_assets(repo, archive_rec['id'])
    previous, buildable, missing_commits = skipped_versions_plan(releases, assets, branch, commit, version, changelog)
    if missing_commits:
        joined = ', '.join(f'V{v}' for v in missing_commits)
        print(f'::warning::Skipped {prefix} version(s) {joined} (between {previous or "start"} and V{version}) '
              f'have no dedicated Git commit and are not in {tag}; upload them via archive-local.')
    if not buildable:
        print(f'No skipped {prefix} versions to archive (previous={previous or "none"}, current=V{version})')
        return []
    out.mkdir(parents=True, exist_ok=True)
    archived = []
    for skipped_ver, target_commit in buildable:
        wt_dir = out / 'worktrees' / f'V{skipped_ver}'
        build_out = out / 'builds' / f'V{skipped_ver}'
        if wt_dir.exists():
            shutil.rmtree(wt_dir)
        if build_out.exists():
            shutil.rmtree(build_out)
        run('git', 'worktree', 'add', '--detach', str(wt_dir), target_commit)
        try:
            zip_path = build(prefix, skipped_ver, build_out, repo_root=wt_dir, archive_mode=True)
        finally:
            try:
                run('git', 'worktree', 'remove', '--force', str(wt_dir))
            except subprocess.CalledProcessError:
                shutil.rmtree(wt_dir, ignore_errors=True)
                run('git', 'worktree', 'prune')
        print(f'{zip_path.name} {file_digest(zip_path)} (from {target_commit[:7]})')
        if verify_only:
            print(f'Verified archive candidate {zip_path.name} (no upload)')
        else:
            upload_to_archive(repo, prefix, skipped_ver, zip_path)
        archived.append(skipped_ver)
    return archived


def archive_local(prefix, version, source, out, repo, verify_only=False):
    """Package or validate a local directory/ZIP and upload it to the edition archive release."""
    name = archive_asset_name(prefix, version)
    out.mkdir(parents=True, exist_ok=True)
    zip_path = out / name
    require_guide = prefix == 'CS'
    if source.is_dir():
        if prefix == 'CS':
            require_guide = (source / BUNDLED_GUIDE_NAME).is_file()
            root_dir = Path(name).stem
            files = sorted(f for f in source.rglob('*') if f.is_file())
            with ZipFile(zip_path, 'w', ZIP_DEFLATED, compresslevel=6) as archive:
                for file in files:
                    archive.write(file, f'{root_dir}/{file.relative_to(source).as_posix()}')
        else:
            exe_files = [f for f in source.iterdir() if f.is_file() and f.suffix.lower() == '.exe']
            if len(exe_files) != 1:
                raise ValueError(f'Expected one Python EXE in {source}, found {[f.name for f in exe_files]}')
            doc = source / BUNDLED_CHANGELOG_NAME
            if not doc.is_file() or doc.stat().st_size <= 0:
                raise ValueError(f'Missing non-empty {BUNDLED_CHANGELOG_NAME} in {source}')
            with ZipFile(zip_path, 'w', ZIP_DEFLATED, compresslevel=6) as archive:
                archive.write(exe_files[0], exe_files[0].name)
                archive.write(doc, doc.name)
    elif source.is_file() and source.suffix.lower() == '.zip':
        if source.resolve() != zip_path.resolve():
            shutil.copy2(source, zip_path)
        if prefix == 'CS':
            with ZipFile(zip_path) as archive:
                require_guide = any(n == BUNDLED_GUIDE_NAME or n.endswith('/' + BUNDLED_GUIDE_NAME) for n in archive.namelist())
    else:
        raise ValueError(f'Source must be a version directory or .zip file: {source}')
    verify_analyzer_zip(zip_path, prefix, require_guide=require_guide)
    print(f'{zip_path.name} {file_digest(zip_path)}')
    if verify_only:
        print(f'Verified local archive package {zip_path.name} (no upload)')
        return zip_path
    upload_to_archive(repo, prefix, version, zip_path)
    return zip_path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    command = parser.add_subparsers(dest='command', required=True)
    p = command.add_parser('plan')
    p.add_argument('--branch', required=True)
    p.add_argument('--before', default='')
    p.add_argument('--repo', default='')
    p.add_argument('--verify-only', action='store_true')
    p.add_argument('--archive-skipped-only', action='store_true')
    for name in ('build', 'finish'):
        p = command.add_parser(name)
        p.add_argument('--prefix', required=True)
        p.add_argument('--version', required=True)
        p.add_argument('--out', type=Path, required=True)
        if name == 'finish':
            p.add_argument('--repo', required=True)
            p.add_argument('--commit', required=True)
            p.add_argument('--verify-only', action='store_true')
    p = command.add_parser('archive-skipped')
    p.add_argument('--branch', required=True)
    p.add_argument('--version', required=True)
    p.add_argument('--out', type=Path, required=True)
    p.add_argument('--repo', required=True)
    p.add_argument('--commit', required=True)
    p.add_argument('--verify-only', action='store_true')
    p = command.add_parser('archive-local')
    p.add_argument('--prefix', required=True)
    p.add_argument('--version', required=True)
    p.add_argument('--source', type=Path, required=True)
    p.add_argument('--out', type=Path, required=True)
    p.add_argument('--repo', required=True)
    p.add_argument('--verify-only', action='store_true')
    p = command.add_parser('rename-published')
    p.add_argument('--prefix', required=True)
    p.add_argument('--version', required=True)
    p.add_argument('--out', type=Path, required=True)
    p.add_argument('--repo', required=True)
    p.add_argument('--commit', default='')
    p.add_argument('--verify-only', action='store_true')
    args = parser.parse_args()
    if args.command == 'plan':
        plan(args.branch, args.before, args.verify_only, repo=args.repo, archive_only_dispatch=args.archive_skipped_only)
    elif args.command == 'build':
        build(args.prefix, args.version, args.out)
    elif args.command == 'finish':
        finish(args.prefix, args.version, args.out, args.repo, args.commit, args.verify_only)
    elif args.command == 'archive-skipped':
        archive_skipped(args.branch, args.version, args.out, args.repo, args.commit, verify_only=args.verify_only)
    elif args.command == 'archive-local':
        archive_local(args.prefix, args.version, args.source, args.out, args.repo, verify_only=args.verify_only)
    else:
        rename_published(args.prefix, args.version, args.out, args.repo, args.verify_only)


if __name__ == '__main__':
    main()
