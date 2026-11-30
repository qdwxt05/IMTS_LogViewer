from pathlib import Path
from zipfile import ZipFile, ZIP_DEFLATED
import sys
import importlib.metadata as metadata

root = Path(__file__).resolve().parent
base = Path(sys.base_prefix)
packages = Path(sys.prefix) / 'Lib' / 'site-packages'
thirdparty = ('paramiko', 'bcrypt', 'cryptography', 'invoke', 'pynacl', 'cffi', 'pycparser')

with ZipFile(root / 'Runtime.zip', 'w', ZIP_DEFLATED, compresslevel=6) as zip:
    for name in ('pythonw.exe', 'python312.dll', 'python3.dll', 'vcruntime140.dll', 'vcruntime140_1.dll', 'LICENSE.txt'):
        zip.write(base / name, name)
    for folder in ('DLLs', 'Lib', 'tcl'):
        for item in (base / folder).rglob('*'):
            rel = item.relative_to(base)
            if (item.is_file() and not {'__pycache__', 'site-packages', 'ensurepip', 'test', 'tests', 'idlelib', 'turtledemo'}.intersection(rel.parts)
                    and item.suffix not in ('.pyc', '.pyo')):
                zip.write(item, rel.as_posix())
    for name in thirdparty:
        package = metadata.distribution(name)
        for item in package.files:
            if '..' not in item.parts and '__pycache__' not in item.parts and item.suffix != '.pyc':
                path = package.locate_file(item)
                if path.is_file():
                    zip.write(path, 'Lib/site-packages/' + item.as_posix())
    for name in ('app.py', 'downloader.py'):
        zip.write(root / name, name)
