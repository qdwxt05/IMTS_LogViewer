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


def run(*args, capture=False):
    return subprocess.run(args, cwd=ROOT, check=True, text=True, encoding='utf-8',
                          stdout=subprocess.PIPE if capture else None).stdout


def plan(branch, previous_commit, verify_only):
    if branch not in BRANCHES:
        raise ValueError(f'Not an IMTS release branch: {branch}')
    prefix, path = BRANCHES[branch]
    current = parse_version(branch, (ROOT / path).read_text(encoding='utf-8-sig'))
    previous = None
    if not verify_only and previous_commit and previous_commit != '0' * 40:
        if not SHA.fullmatch(previous_commit):
            raise ValueError('Invalid before-commit SHA')
        run('git', 'merge-base', '--is-ancestor', previous_commit, 'HEAD')
        previous_path = path
        if prefix == 'Py' and not run('git', 'ls-tree', previous_commit, '--', path, capture=True).strip():
            previous_path = 'release_tools/build_windows.py'
        previous = parse_version(branch, run('git', 'show', f'{previous_commit}:{previous_path}', capture=True).lstrip('\ufeff'))
    tag = release_tag(branch, current, previous, verify_only=verify_only)
    print(f'{branch}: {previous or "no prior push version"} -> {current}; {tag or "skip (version not increased)"}')
    with Path(os.environ['GITHUB_OUTPUT']).open('a', encoding='utf-8') as output:
        output.write(f'version={current}\nprefix={prefix}\ntag={tag or ""}\n')

def analyzer_name(prefix, version):
    version_parts(version)
    if prefix not in EDITION_LABEL:
        raise ValueError('Invalid edition prefix')
    return CS_ASSET_NAME if prefix == 'CS' else f'IMTS_LogViewer_{prefix}_V{version}.zip'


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


def python_checks():
    # The hosted Windows desktop does not provide the layout used by local Tk GUI tests.
    env = dict(os.environ, PYTHONPATH=os.pathsep.join(filter(None, ('src', os.environ.get('PYTHONPATH')))))
    for pattern in ('test_export.py', 'test_recorded_variables.py', 'test_timing_and_total.py', 'test_viewer.py'):
        subprocess.run((sys.executable, '-B', '-m', 'unittest', 'discover', '-s', 'src/log_csv_tool/tests',
                        '-p', pattern, '-q'), cwd=ROOT, check=True, env=env)
    subprocess.run((sys.executable, '-B', '-m', 'unittest', 'discover', '-s', 'src/release_tools/tests',
                    '-p', 'test_parity_release.py', '-q'), cwd=ROOT, check=True, env=env)


def verify_analyzer_zip(zip_path, prefix):
    if prefix not in EDITION_LABEL:
        raise ValueError('Invalid edition prefix')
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
        required_docs = (BUNDLED_CHANGELOG_NAME, BUNDLED_GUIDE_NAME) if prefix == 'CS' else (BUNDLED_CHANGELOG_NAME,)
        for doc_name in required_docs:
            doc_entry = f'{exe_dir}/{doc_name}' if exe_dir else doc_name
            info = infos.get(doc_entry)
            if info is None or info.file_size <= 0:
                raise ValueError(f'Analyzer ZIP must bundle non-empty {doc_entry} alongside {exe_entries[0]}')


def build(prefix, version, out):
    name = analyzer_name(prefix, version)
    out.mkdir(parents=True, exist_ok=False)
    stage = out / 'build'
    if prefix == 'CS':
        dest = stage / Path(name).stem
        desk = ROOT / 'imts_csharp' / 'Desktop'
        run('dotnet', 'run', '-c', 'Release', '--project', 'imts_csharp/Checks', '--', '--time-range')
        run('dotnet', 'run', '-c', 'Release', '--no-build', '--project', 'imts_csharp/Checks', '--', '--raw-names')
        run('dotnet', 'run', '-c', 'Release', '--no-build', '--project', 'imts_csharp/Checks', '--', '--ssh-downloader')
        run('dotnet', 'run', '-c', 'Release', '--no-build', '--project', 'imts_csharp/Checks', '--', '--layout-schema')
        run('dotnet', 'publish', str(desk / 'Desktop.csproj'), '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
            '-p:PublishSingleFile=false', '-p:DebugType=none', '-p:DebugSymbols=false', '-o', str(dest))
        for filename in ('Start-Safe.cmd', 'IMTS_HostDiag.cmd'):
            shutil.copy2(desk / filename, dest / filename)
        for filename in ('IMTS.LogWorkbench.exe', BUNDLED_CHANGELOG_NAME, BUNDLED_GUIDE_NAME, 'coreclr.dll'):
            if not (dest / filename).is_file():
                raise ValueError(f'Incomplete C# package: missing {filename}')
        files = sorted(f for f in dest.rglob('*') if f.is_file())
    else:
        python_checks()
        run(sys.executable, '-B', 'src/release_tools/build_windows.py', '--version', version, '--out', str(stage))
        version_dir = stage / f'V{version}'
        exe_files = list(version_dir.glob('*.exe'))
        if len(exe_files) != 1:
            raise ValueError('Expected exactly one Python analyzer EXE')
        changelog_src = ROOT / CHANGELOG_SOURCES['Py']
        if not changelog_src.is_file() or changelog_src.stat().st_size <= 0:
            raise ValueError(f'Incomplete Python package: missing {changelog_src}')
        changelog_dst = version_dir / BUNDLED_CHANGELOG_NAME
        if not changelog_dst.is_file():
            shutil.copy2(changelog_src, changelog_dst)
        files = [exe_files[0], changelog_dst]
    with ZipFile(out / name, 'w', ZIP_DEFLATED, compresslevel=6) as archive:
        for file in files:
            archive.write(file, file.relative_to(stage).as_posix() if prefix == 'CS' else file.name)
    verify_analyzer_zip(out / name, prefix)
    print(f'Built {name}')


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


def releases_for_tag(repo, tag):
    return [release for release in github_releases(repo) if release['tag_name'] == tag]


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


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    command = parser.add_subparsers(dest='command', required=True)
    p = command.add_parser('plan')
    p.add_argument('--branch', required=True)
    p.add_argument('--before', default='')
    p.add_argument('--verify-only', action='store_true')
    for name in ('build', 'finish'):
        p = command.add_parser(name)
        p.add_argument('--prefix', required=True)
        p.add_argument('--version', required=True)
        p.add_argument('--out', type=Path, required=True)
        if name == 'finish':
            p.add_argument('--repo', required=True)
            p.add_argument('--commit', required=True)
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
        plan(args.branch, args.before, args.verify_only)
    elif args.command == 'build':
        build(args.prefix, args.version, args.out)
    elif args.command == 'finish':
        finish(args.prefix, args.version, args.out, args.repo, args.commit, args.verify_only)
    else:
        rename_published(args.prefix, args.version, args.out, args.repo, args.verify_only)


if __name__ == '__main__':
    main()
