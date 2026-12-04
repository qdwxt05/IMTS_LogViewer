"""Build local Windows x64 GUI executables with a private, embedded Python runtime."""
from __future__ import annotations

import argparse
import os
import shutil
import struct
import subprocess
import sys
import tempfile
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile

ROOT = Path(__file__).resolve().parents[2]
SOURCE = ROOT / 'src'
TOOLS = Path(__file__).resolve().parent
CHANGELOG = TOOLS / '更新日志.md'
PRODUCT = 'IMTS_日志分析软件'
CURRENT = '2.1.2'
VERSIONS = ('0.0.1', '0.0.2', '0.0.3', '0.0.4', '1.0.0', '1.0.1', '1.0.2', '1.0.3', '1.1.0', '1.1.1', '1.1.2', '1.1.3', '1.1.4', '1.1.5', '1.1.6', '1.1.7', '2.0.0', '2.1.0', '2.1.1', CURRENT)
ENGINE = ('decoder.py', 'export_logs.py')
VIEWER = ('viewer_app.py', 'viewer_chart.py', 'viewer_model.py')
OMIT_LIB = {'site-packages', '__pycache__', 'test', 'tests', 'ensurepip', 'idlelib', 'turtledemo', 'venv'}


def stage_source(folder: Path, version: str) -> Path:
    package = folder / 'log_csv_tool'
    package.mkdir(parents=True)
    (package / '__init__.py').touch()
    names = ENGINE + (VIEWER if version != '0.0.1' else ())
    parts = tuple(map(int, version.split('.')))
    if parts >= (1, 1, 0):
        names += ('viewer_panels.py',)
    if parts >= (1, 1, 5):
        names += ('viewer_config.py',)
    if parts >= (1, 1, 6):
        names += ('viewer_preview.py',)
    if parts >= (2, 1, 0):
        names += ('viewer_inspection.py', 'viewer_windows.py')
    if version == CURRENT:
        for name in names:
            shutil.copyfile(SOURCE / 'log_csv_tool' / name, package / name)
    else:
        with ZipFile(TOOLS / 'historical_sources.zip') as archive:
            for name in names:
                (package / name).write_bytes(archive.read(f'{version}/{name}'))
    entry = folder / 'imts_entry.py'
    if version == '0.0.1':
        shutil.copyfile(TOOLS / 'batch_gui.py', entry)
    elif parts >= (2, 1, 0):
        entry.write_text(f"""import os
from pathlib import Path
from log_csv_tool import viewer_app

viewer_app.main(config_dir=Path(os.environ['IMTS_RELEASE_DIR']), version={version!r})
""", encoding='utf-8')
    else:
        viewer_args = 'root, config_dir=app_dir' if parts >= (1, 1, 5) else 'root'
        entry.write_text(f'''import os
import sys
import tkinter as tk
from pathlib import Path
from log_csv_tool import viewer_app

app_dir = Path(os.environ['IMTS_RELEASE_DIR'])
root = tk.Tk()
app = viewer_app.Analyzer({viewer_args})
root.title(root.title() + ' V{version}')
# The analyzer loaded its bundled icon during initialization. Browse to the EXE
# folder from now on, not into its private temporary runtime.
viewer_app.ROOT = app_dir
arg = sys.argv[1] if len(sys.argv) > 1 else ''
if arg:
    root.after(50, lambda: app.open_path(Path(arg)))
elif (app_dir / 'lognew0154').is_dir():
    root.after(50, lambda: app.open_path(app_dir / 'lognew0154'))
root.mainloop()
''', encoding='utf-8')
    (folder / 'imts_boot.py').write_text('''import runpy
import sys
from pathlib import Path

# Isolated Python ignores user/site environment; only add the bundled app path.
root = Path(__file__).resolve().parent
sys.path.insert(0, str(root))
runpy.run_path(str(root / 'imts_entry.py'), run_name='__main__')
''', encoding='utf-8')
    shutil.copyfile(SOURCE / '1.ico', folder / '1.ico')
    return entry


def write_runtime(out: Path, python_home: Path):
    essentials = ['pythonw.exe', 'python3.dll', 'LICENSE.txt', f'python{sys.version_info.major}{sys.version_info.minor}.dll']
    if not all((python_home / name).is_file() for name in essentials) or not all(
        (python_home / name).is_dir() for name in ('Lib', 'DLLs', 'tcl')
    ):
        raise ValueError('Use an installed Windows CPython runtime with the standard library and Tcl/Tk.')
    with ZipFile(out, 'w', compression=ZIP_DEFLATED) as archive:
        for name in essentials:
            archive.write(python_home / name, name)
        for f in sorted(python_home.glob('vcruntime*.dll')):
            archive.write(f, f.name)
        for part in ('Lib', 'DLLs', 'tcl'):
            for folder, children, files in os.walk(python_home / part):
                children[:] = sorted(c for c in children if c not in OMIT_LIB)
                for name in sorted(files):
                    f = Path(folder) / name
                    if f.suffix.lower() not in {'.pyc', '.pyo'}:
                        archive.write(f, f.relative_to(python_home).as_posix())


def verify_subsystem(exe: Path):
    with exe.open('rb') as f:
        if f.read(2) != b'MZ':
            raise ValueError(f'Not a Windows executable: {exe}')
        f.seek(0x3c)
        offset = struct.unpack('<I', f.read(4))[0]
        f.seek(offset)
        if f.read(4) != b'PE\0\0' or struct.unpack('<H', f.read(2))[0] != 0x8664:
            raise ValueError(f'Expected AMD64 PE: {exe}')
        f.seek(offset + 24 + 68)
        if struct.unpack('<H', f.read(2))[0] != 2:
            raise ValueError(f'Expected Windows GUI subsystem: {exe}')


def build(version: str, scratch: Path, csc: Path, runtime: Path) -> Path:
    stage = scratch / version
    stage_source(stage, version)
    payload = scratch / f'{version}.zip'
    shutil.copyfile(runtime, payload)
    with ZipFile(payload, 'a', compression=ZIP_DEFLATED) as archive:
        for f in sorted(stage.rglob('*')):
            if f.is_file():
                archive.write(f, f.relative_to(stage).as_posix())
    exe = scratch / f'{PRODUCT}_V{version}.exe'
    metadata = scratch / 'version.cs'
    metadata.write_text(f'''using System.Reflection;
[assembly: AssemblyTitle("{PRODUCT}")]
[assembly: AssemblyProduct("{PRODUCT}")]
[assembly: AssemblyDescription("IMTS offline log analyzer")]
[assembly: AssemblyVersion("{version}.0")]
[assembly: AssemblyFileVersion("{version}.0")]
[assembly: AssemblyInformationalVersion("{version}")]
''', encoding='utf-8-sig')
    subprocess.run([str(csc), '/nologo', '/target:winexe', '/platform:x64', '/optimize+',
                    '/reference:System.Windows.Forms.dll', '/reference:System.IO.Compression.dll',
                    f'/win32icon:{stage / "1.ico"}', f'/resource:{payload},IMTS.Payload', f'/out:{exe}',
                    str(TOOLS / 'portable_launcher.cs'), str(metadata)], check=True, cwd=scratch)
    verify_subsystem(exe)
    return exe


def bundle_changelog(dest: Path, source: Path = CHANGELOG) -> Path:
    if not source.is_file() or source.stat().st_size <= 0:
        raise ValueError(f'Missing non-empty changelog: {source}')
    target = dest / '更新日志.md'
    shutil.copy2(source, target)
    return target


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--version', action='append', choices=VERSIONS, help='repeat to select versions (default: build all)')
    local_out = ROOT / 'local_data' / 'releases' / 'Python'
    p.add_argument('--out', type=Path, default=local_out,
                   help='destination directory; version folders must not exist')
    p.add_argument('--csc', type=Path, default=Path(os.environ.get('WINDIR', 'C:/Windows')) /
                   'Microsoft.NET/Framework64/v4.0.30319/csc.exe')
    args = p.parse_args(argv)
    if sys.platform != 'win32' or sys.maxsize < 2**32:
        p.error('Build on Windows with 64-bit Python and Tkinter.')
    if not args.csc.is_file():
        p.error('The .NET Framework C# compiler was not found. Specify it with --csc.')
    if not CHANGELOG.is_file() or CHANGELOG.stat().st_size <= 0:
        p.error(f'Missing non-empty changelog: {CHANGELOG}')
    versions = tuple(dict.fromkeys(args.version or VERSIONS))
    for version in versions:
        if (args.out / f'V{version}').exists():
            p.error(f'Will not overwrite {args.out / f"V{version}"}')
    with tempfile.TemporaryDirectory(prefix='imts-build-') as tmp:
        scratch = Path(tmp)
        runtime = scratch / 'runtime.zip'
        write_runtime(runtime, Path(sys.base_prefix))
        built = []
        for version in versions:
            print(f'Building V{version}', flush=True)
            built.append((version, build(version, scratch, args.csc.resolve(), runtime)))
        for version, exe in built:
            dest = args.out / f'V{version}'
            dest.mkdir(parents=True, exist_ok=False)
            print(shutil.copy2(exe, dest / exe.name), flush=True)
            print(bundle_changelog(dest), flush=True)
    if args.out.resolve() == local_out.resolve():
        subprocess.run(['powershell.exe', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
                        '-File', str(ROOT / 'tools' / 'Update-LocalShortcuts.ps1')], check=True, cwd=ROOT)
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
