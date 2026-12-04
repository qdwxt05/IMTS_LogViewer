from ctypes import WinDLL, byref, sizeof, c_size_t, Structure, c_void_p
from ctypes import wintypes as w
import argparse
import os
import pathlib
import subprocess
import time

u = WinDLL('user32', use_last_error=True)
k = WinDLL('kernel32', use_last_error=True)

def api(dll, name, ret, *args):
    f = getattr(dll, name)
    f.restype = ret
    f.argtypes = args
    return f

find = api(u, 'FindWindowW', w.HWND, w.LPCWSTR, w.LPCWSTR)
getpid = api(u, 'GetWindowThreadProcessId', w.DWORD, w.HWND, w.LPDWORD)
msg = api(u, 'SendMessageTimeoutW', w.LPARAM, w.HWND, w.UINT, w.WPARAM,
          w.LPARAM, w.UINT, w.UINT, w.LPVOID)
post = api(u, 'PostMessageW', w.BOOL, w.HWND, w.UINT, w.WPARAM, w.LPARAM)
visible = api(u, 'IsWindowVisible', w.BOOL, w.HWND)
class_name = api(u, 'GetClassNameW', w.INT, w.HWND, w.LPWSTR, w.INT)
open_process = api(k, 'OpenProcess', w.HANDLE, w.DWORD, w.BOOL, w.DWORD)
close_handle = api(k, 'CloseHandle', w.BOOL, w.HANDLE)
query_path = api(k, 'QueryFullProcessImageNameW', w.BOOL, w.HANDLE, w.DWORD,
                 w.LPWSTR, w.LPDWORD)
from ctypes import create_unicode_buffer
class Entry(Structure):
    _fields_ = [('dwSize', w.DWORD), ('usage', w.DWORD), ('pid', w.DWORD),
                ('heap', c_size_t), ('module', w.DWORD), ('threads', w.DWORD),
                ('parent', w.DWORD), ('priority', w.LONG), ('flags', w.DWORD),
                ('exe', w.WCHAR * 260)]


snapshot = api(k, 'CreateToolhelp32Snapshot', w.HANDLE, w.DWORD, w.DWORD)
first = api(k, 'Process32FirstW', w.BOOL, w.HANDLE, w.LPVOID)
next_ = api(k, 'Process32NextW', w.BOOL, w.HANDLE, w.LPVOID)


def parent_of(pid):
    handle = snapshot(2, 0)
    if handle == c_void_p(-1).value:
        return None
    try:
        entry = Entry()
        entry.dwSize = sizeof(entry)
        ok = first(handle, byref(entry))
        while ok:
            if entry.pid == pid:
                return entry.parent
            ok = next_(handle, byref(entry))
    finally:
        close_handle(handle)
    return None



parser = argparse.ArgumentParser()
parser.add_argument('executable', type=pathlib.Path)
parser.add_argument('cwd', type=pathlib.Path)
parser.add_argument('--temp-path', type=pathlib.Path, help='Override TEMP/TMP for the launched executable only')
parser.add_argument('--expect-runtime-parent', type=pathlib.Path, help='Expected parent of the extracted runtime folder')
args = parser.parse_args()
path = args.executable.resolve(strict=True)
cwd = args.cwd.resolve(strict=True)
if cwd == path.parent:
    raise AssertionError('smoke must use an unrelated cwd')
env = os.environ.copy()
if args.temp_path is not None:
    env['TEMP'] = env['TMP'] = str(args.temp_path.resolve(strict=True))
proc = subprocess.Popen([str(path)], cwd=cwd, env=env, creationflags=subprocess.CREATE_NO_WINDOW)
try:
    for _ in range(170):
        if proc.poll() is not None:
            raise AssertionError(f'EXE exited early: {proc.returncode}')
        hwnd = find(None, 'SSH \u65e5\u5fd7\u4e0b\u8f7d\u5668')
        if hwnd:
            pid = w.DWORD()
            getpid(hwnd, byref(pid))
            handle = open_process(0x1000, False, pid.value)
            if handle:
                try:
                    n = w.DWORD(32768)
                    buf = create_unicode_buffer(n.value)
                    if query_path(handle, 0, buf, byref(n)):
                        image = pathlib.Path(buf.value)
                        is_child = (image.name == 'pythonw.exe' and image.parent.name.startswith('SSHLogDownloader-')
                                    and parent_of(pid.value) == proc.pid)
                        kind = create_unicode_buffer(256)
                        class_name(hwnd, kind, len(kind))
                        if (image == path or is_child) and visible(hwnd) and kind.value == 'TkTopLevel':
                            break
                finally:
                    close_handle(handle)
        time.sleep(0.1)
    else:
        raise AssertionError('could not find a visible GUI for the launched EXE')
    result = c_size_t()
    assert msg(hwnd, 0, 0, 0, 2, 2000, byref(result)), 'GUI window unresponsive'
    assert post(hwnd, 0x0010, 0, 0), 'WM_CLOSE failed'
    assert proc.wait(timeout=60) == 0, 'EXE did not close normally'
    if is_child:
        assert not image.parent.exists(), 'temporary runtime was not cleaned'
    if args.expect_runtime_parent is not None:
        expected = args.expect_runtime_parent.resolve(strict=True)
        assert is_child and image.parent.parent.resolve() == expected, f'expected the runtime under {expected}, got {image}'
    print(f'Packaged GUI visible, responsive, and closed normally; executable {path.name!r}; unrelated CWD {cwd}')
finally:
    if proc.poll() is None:
        proc.kill()
        proc.wait(timeout=8)


