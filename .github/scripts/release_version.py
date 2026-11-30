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
from pathlib import Path
from xml.etree import ElementTree
from zipfile import ZIP_DEFLATED, ZipFile

ROOT = Path(__file__).resolve().parents[2]
BRANCHES = {
    'codex/csharp-net8': ('CS', 'imts_csharp/Desktop/Desktop.csproj'),
    'codex/python': ('Py', 'release_tools/build_windows.py'),
}
VERSION = re.compile(r'(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)')
SHA = re.compile(r'[0-9a-f]{40}')
SSH_TAG = 'ssh-log-downloader'
SSH_ARCHIVE = 'SSHLogDownloader-win-x64.zip'
SSH_SOURCE_NAME = 'SSH日志下载器.exe'
SSH_ASSET_NAME = 'SSHLogDownloader-win-x64.exe'
SSH_DIGEST = 'sha256:dd578292a68d325d826d8c417609af2363733c0f0d255cec16a896e9b72210f6'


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
        previous = parse_version(branch, run('git', 'show', f'{previous_commit}:{path}', capture=True).lstrip('\ufeff'))
    tag = release_tag(branch, current, previous, verify_only=verify_only)
    print(f'{branch}: {previous or "no prior push version"} -> {current}; {tag or "skip (version not increased)"}')
    with Path(os.environ['GITHUB_OUTPUT']).open('a', encoding='utf-8') as output:
        output.write(f'version={current}\nprefix={prefix}\ntag={tag or ""}\n')


def analyzer_name(prefix, version):
    version_parts(version)
    if prefix not in ('CS', 'Py'):
        raise ValueError('Invalid edition prefix')
    return f'IMTS-{prefix}-V{version}.zip'


def python_checks():
    # The hosted Windows desktop does not provide the layout used by local Tk GUI tests.
    for pattern in ('test_export.py', 'test_recorded_variables.py', 'test_timing_and_total.py', 'test_viewer.py'):
        run(sys.executable, '-B', '-m', 'unittest', 'discover', '-s', 'log_csv_tool/tests', '-p', pattern, '-q')
    run(sys.executable, '-B', '-m', 'unittest', 'discover', '-s', 'release_tools/tests', '-p', 'test_parity_release.py', '-q')


def build(prefix, version, out):
    name = analyzer_name(prefix, version)
    out.mkdir(parents=True, exist_ok=False)
    stage = out / 'build'
    if prefix == 'CS':
        dest = stage / Path(name).stem
        desk = ROOT / 'imts_csharp' / 'Desktop'
        run('dotnet', 'run', '-c', 'Release', '--project', 'imts_csharp/Checks', '--', '--time-range')
        run('dotnet', 'run', '-c', 'Release', '--no-build', '--project', 'imts_csharp/Checks', '--', '--raw-names')
        run('dotnet', 'publish', str(desk / 'Desktop.csproj'), '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
            '-p:PublishSingleFile=false', '-p:DebugType=none', '-p:DebugSymbols=false', '-o', str(dest))
        for filename in ('Start-Safe.cmd', 'IMTS_HostDiag.cmd'):
            shutil.copy2(desk / filename, dest / filename)
        for filename in ('IMTS.LogWorkbench.exe', '更新日志.md', 'coreclr.dll'):
            if not (dest / filename).is_file():
                raise ValueError(f'Incomplete C# package: missing {filename}')
        files = sorted(f for f in dest.rglob('*') if f.is_file())
    else:
        python_checks()
        run(sys.executable, '-B', 'release_tools/build_windows.py', '--version', version, '--out', str(stage))
        files = list((stage / f'V{version}').glob('*.exe'))
        if len(files) != 1:
            raise ValueError('Expected exactly one Python analyzer EXE')
    with ZipFile(out / name, 'w', ZIP_DEFLATED, compresslevel=6) as archive:
        for file in files:
            archive.write(file, file.relative_to(stage) if prefix == 'CS' else file.name)
    with ZipFile(out / name) as archive:
        if archive.testzip() is not None:
            raise ValueError('Analyzer ZIP failed its integrity check')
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


def releases_for_tag(repo, tag):
    pages = gh_json('--paginate', '--slurp', f'repos/{repo}/releases?per_page=100')
    return [release for page in pages for release in page if release['tag_name'] == tag]


def release_notes(files):
    return (f'IMTS Windows x64\n\n- `{files[0].name}`: analyzer package.\n'
            f'- `{SSH_ASSET_NAME}`: standalone SSH log downloader.\n\n'
            '<!-- managed-by-imts-release-workflow -->')


def publish(repo, tag, commit, files):
    if gh_json(f'repos/{repo}').get('private') is not True:
        raise ValueError('Automatic publication requires a private repository')
    existing = releases_for_tag(repo, tag)
    if len(existing) > 1:
        raise ValueError(f'Multiple release records for {tag}')
    record = existing[0] if existing else None
    if record and not record['draft']:
        print(f'{tag} already published; unchanged')
        return
    refs = gh_json(f'repos/{repo}/git/matching-refs/tags/{tag}')
    if any(ref['ref'] == f'refs/tags/{tag}' and ref['object']['sha'] != commit for ref in refs):
        raise ValueError(f'Existing {tag} points to a different commit')
    notes = release_notes(files)
    if record is None:
        gh('release', 'create', tag, '--repo', repo, '--target', commit,
           '--title', tag, '--notes', notes, '--draft', '--latest=false')
        record, = releases_for_tag(repo, tag)
    if not record['draft'] or record['target_commitish'] != commit or record['name'] != tag or record['body'] != notes:
        raise ValueError(f'Refusing to change an unrelated draft: {tag}')
    endpoint = f'repos/{repo}/releases/{record["id"]}'
    expected = {f.name: (f.stat().st_size, file_digest(f)) for f in files}

    def matches(asset):
        return (asset['state'] == 'uploaded' and asset['name'] in expected and
                (asset['size'], asset.get('digest')) == expected[asset['name']])

    assets = {a['name']: a for a in gh_json(endpoint + '/assets?per_page=100')}
    if assets.keys() - expected.keys():
        raise ValueError(f'Unexpected attachments in draft: {tag}')
    for file in files:
        asset = assets.get(file.name)
        if not asset or not matches(asset):
            args = ['--clobber'] if asset else []
            gh('release', 'upload', tag, str(file), '--repo', repo, *args)
    verified = gh_json(endpoint + '/assets?per_page=100')
    if len(verified) != 2 or {a['name'] for a in verified} != expected.keys() or not all(map(matches, verified)):
        raise ValueError(f'Attachment checksum mismatch; {tag} left as a draft')
    if gh_json(f'repos/{repo}').get('private') is not True:
        raise ValueError('Repository is no longer private')
    gh('release', 'edit', tag, '--repo', repo, '--draft=false', '--latest=false')
    published = gh_json(endpoint)
    after = gh_json(endpoint + '/assets?per_page=100')
    if (published['draft'] or published['name'] != tag or len(after) != 2 or
            {a['name'] for a in after} != expected.keys() or not all(map(matches, after))):
        raise ValueError(f'Published release {tag} failed readback')
    print(f'Published {tag} with both verified assets')


def finish(prefix, version, out, repo, commit, verify_only):
    if not SHA.fullmatch(commit) or run('git', 'rev-parse', 'HEAD', capture=True).strip() != commit:
        raise ValueError('Release commit must match the checkout')
    filename = analyzer_name(prefix, version)
    tag = f'{prefix}_V{version}'
    archive, downloader = out / SSH_ARCHIVE, out / SSH_ASSET_NAME
    gh('release', 'download', SSH_TAG, '--repo', repo, '--pattern', SSH_ARCHIVE, '--output', str(archive), '--clobber')
    extract_ssh(archive, downloader, SSH_DIGEST)
    files = [out / filename, downloader]
    for f in files:
        print(f'{f.name} {file_digest(f)}')
    if verify_only:
        print(f'Verified {tag} (no publication)')
    else:
        publish(repo, tag, commit, files)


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
    p.add_argument('--repo', required=True)
    p.add_argument('--commit', required=True)
    p.add_argument('--verify-only', action='store_true')
    args = parser.parse_args()
    if args.command == 'plan':
        plan(args.branch, args.before, args.verify_only)
    elif args.command == 'build':
        build(args.prefix, args.version, args.out)
    else:
        finish(args.prefix, args.version, args.out, args.repo, args.commit, args.verify_only)


if __name__ == '__main__':
    main()
