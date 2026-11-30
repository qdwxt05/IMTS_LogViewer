"""Read-only, host-key-pinned SFTP transfers; no operations on a local GUI thread."""
from __future__ import annotations

from collections import deque
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass
from contextlib import ExitStack, contextmanager
import ctypes
from ctypes import wintypes
from pathlib import Path
import base64
import hashlib
import hmac
import os
import posixpath
import re
import socket
import stat
import tempfile
import threading

import paramiko
from paramiko.sftp import CMD_CLOSE, CMD_HANDLE, CMD_NAME, CMD_OPENDIR, CMD_READDIR


class Cancelled(Exception):
    pass


class HostKeyError(Exception):
    pass


@dataclass(frozen=True)
class Config:
    host: str
    port: int
    user: str
    remote_root: str
    local_root: Path
    pin_path: Path


@dataclass(frozen=True)
class Job:
    rel: tuple[str, ...]
    remote: str
    size: int

    @property
    def name(self):
        return '/'.join(self.rel)


@dataclass(frozen=True)
class Snapshot:
    total: int
    files: int
    downloaded: int
    traffic: int
    ok: int
    failed: int
    planned: bool

    @property
    def percent(self):
        if not self.planned:
            return 0.0
        if self.ok == self.files:
            return 100.0
        if self.total:
            return min(99.9, 100 * self.downloaded / self.total)
        return 100 * self.ok / self.files


class Progress:
    def __init__(self):
        self._lock = threading.Lock()
        self._total = self._files = self._bytes = self._traffic = self._ok = self._failed = 0
        self._active = {}
        self._planned = False

    def plan(self, total, files):
        with self._lock:
            self._total, self._files, self._planned = total, files, True

    def add(self, index, count):
        with self._lock:
            self._active[index] = self._active.get(index, 0) + count
            self._bytes += count
            self._traffic += count

    def end(self, index, ok, *, failed=True):
        with self._lock:
            count = self._active.pop(index, 0)
            if ok:
                self._ok += 1
            else:
                self._bytes -= count
                self._failed += int(failed)

    def snapshot(self):
        with self._lock:
            return Snapshot(self._total, self._files, self._bytes, self._traffic,
                            self._ok, self._failed, self._planned)


def check_stop(stop):
    if stop.is_set():
        raise Cancelled()


def verify_host_key(pin_path, fingerprint, trust):
    def require_match(current):
        if not hmac.compare_digest(current.encode('utf-8'), fingerprint.encode('ascii')):
            raise HostKeyError(f'SSH 指纹与已保存记录不同，已拒绝连接。\n'
                               f'已保存：{current}\n服务器：{fingerprint}')

    try:
        current = pin_path.read_text(encoding='ascii').strip()
    except FileNotFoundError:
        if not trust(fingerprint):
            raise HostKeyError('未信任 SSH 指纹，未发送密码。') from None
        pin_path.parent.mkdir(parents=True, exist_ok=True)
        try:
            with pin_path.open('x', encoding='ascii') as out:
                out.write(fingerprint + '\n')
        except FileExistsError:
            require_match(pin_path.read_text(encoding='ascii').strip())
    else:
        require_match(current)


_RESERVED = {'CON', 'PRN', 'AUX', 'NUL', 'CONIN$', 'CONOUT$'} | {
    f'{prefix}{digit}' for prefix in ('COM', 'LPT') for digit in '0123456789¹²³'
}
_INVALID = re.compile(r'[<>:"/\\|?*\x00-\x1f\x7f\ud800-\udfff]')


def safe_component(name):
    if (not name or _INVALID.search(name) or name.endswith(('.', ' '))
            or name.split('.')[0].rstrip(' ').upper() in _RESERVED
            or len(name.encode('utf-16-le')) > 510):
        raise ValueError(f'Windows 不支持或不安全的文件名：{name!r}')
    return name


def _check_local(path, *, directory):
    try:
        info = os.lstat(path)
    except FileNotFoundError:
        return False
    if (stat.S_ISLNK(info.st_mode) or
            getattr(info, 'st_file_attributes', 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT):
        raise ValueError(f'拒绝写入本地链接或联接点：{path}')
    if not (stat.S_ISDIR(info.st_mode) if directory else stat.S_ISREG(info.st_mode)):
        raise ValueError(f'本地路径类型冲突：{path}')
    if os.name == 'nt' and path.resolve(strict=True).name.upper() != path.name.upper():
        raise ValueError(f'拒绝使用本地路径别名：{path}')
    return True


if os.name == 'nt':
    _kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    _open_dir = _kernel.CreateFileW
    _open_dir.argtypes = (wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                          wintypes.LPVOID, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE)
    _open_dir.restype = wintypes.HANDLE
    _close_dir = _kernel.CloseHandle
    _close_dir.argtypes = (wintypes.HANDLE,)
    _close_dir.restype = wintypes.BOOL


@contextmanager
def _hold_directory(path):
    if os.name != 'nt':
        _check_local(path, directory=True)
        yield
        return
    list_and_read_attributes, share_read_write, open_existing = 0x81, 0x03, 3
    backup_semantics, open_reparse_point = 0x02000000, 0x00200000
    value = str(path)
    extended = ('\\\\?\\UNC\\' + value[2:] if value.startswith('\\\\')
                else '\\\\?\\' + value)
    handle = _open_dir(extended, list_and_read_attributes, share_read_write, None,
                       open_existing, backup_semantics | open_reparse_point, None)
    if handle in (None, ctypes.c_void_p(-1).value):
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        _check_local(path, directory=True)
        yield
    finally:
        _close_dir(handle)


@contextmanager
def locked_local_directory(root, rel):
    with ExitStack() as holds:
        path = root
        if not _check_local(path, directory=True):
            path.mkdir(parents=True, exist_ok=True)
        holds.enter_context(_hold_directory(path))
        for part in rel:
            path /= safe_component(part)
            if not _check_local(path, directory=True):
                path.mkdir(exist_ok=True)
            holds.enter_context(_hold_directory(path))
        yield path


def safe_directory(root, rel):
    with locked_local_directory(root, rel) as path:
        return path


def _require_remote_directories(sftp, remote, levels):
    dirs = [remote]
    for _ in range(levels):
        dirs.append(posixpath.dirname(dirs[-1]))
    for path in reversed(dirs):
        if not stat.S_ISDIR(sftp.lstat(path).st_mode or 0):
            raise OSError(f'远程路径不是普通目录或已变为链接：{path}')


class _DirectorySFTP(paramiko.SFTPClient):
    def listdir_attr(self, path='.'):
        # SFTP v3 names are byte strings. Decode each name independently so an
        # invalid UTF-8 name cannot prevent valid siblings from being downloaded.
        response, message = self._request(CMD_OPENDIR, self._adjust_cwd(path))
        if response != CMD_HANDLE:
            raise OSError('SFTP 未返回目录句柄')
        handle = message.get_binary()
        entries = []
        try:
            while True:
                try:
                    response, message = self._request(CMD_READDIR, handle)
                except EOFError:
                    break
                if response != CMD_NAME:
                    raise OSError('SFTP 未返回目录条目')
                for _ in range(message.get_int()):
                    name = message.get_binary().decode('utf-8', errors='surrogateescape')
                    message.get_binary()  # Server-formatted long name; not used.
                    entries.append(paramiko.SFTPAttributes._from_msg(message, name))
        finally:
            self._request(CMD_CLOSE, handle)
        return entries


def scan(sftp, remote_root, stop, notify):
    pending = deque([((), remote_root.rstrip('/') or '/')])
    jobs, dirs, issues = [], [], 0
    while pending:
        check_stop(stop)
        rel, remote = pending.popleft()
        try:
            _require_remote_directories(sftp, remote, len(rel))
            entries = sftp.listdir_attr(remote)
        except OSError as exc:
            if not rel:
                raise OSError(f'无法列出远程日志目录：{remote}（{exc}）') from exc
            issues += 1
            notify('issue', ('/'.join(rel), f'无法列出目录：{exc}'))
            continue
        dirs.append(rel)
        occupied = set()
        for attr in sorted(entries, key=lambda item: item.filename):
            check_stop(stop)
            name = attr.filename
            if name in ('.', '..'):
                continue
            mode = attr.st_mode
            if mode is not None and not (stat.S_ISDIR(mode) or stat.S_ISREG(mode)):
                notify('skip', (f'{"/".join(rel)}/{name!r}'.lstrip('/'), '跳过链接或非普通文件'))
                continue
            try:
                name = safe_component(name)
                key = name.upper().casefold()
                if key in occupied:
                    raise ValueError('与同目录文件名冲突（Windows 不区分大小写）')
                if mode is None:
                    raise ValueError('服务器未提供文件类型')
                if stat.S_ISREG(mode) and (attr.st_size is None or attr.st_size < 0):
                    raise ValueError('服务器未提供有效文件大小')
                occupied.add(key)
            except ValueError as exc:
                issues += 1
                notify('issue', (f'{"/".join(rel)}/{name!r}'.lstrip('/'), str(exc)))
                continue
            parts, src = rel + (name,), posixpath.join(remote, name)
            if stat.S_ISDIR(mode):
                pending.append((parts, src))
            else:
                jobs.append(Job(parts, src, attr.st_size))
    return jobs, dirs, issues


def copy_file(sftp, local_root, job, stop, count_bytes):
    check_stop(stop)
    with locked_local_directory(local_root, job.rel[:-1]) as directory:
        _copy_into_directory(sftp, directory, job, stop, count_bytes)


def _copy_into_directory(sftp, directory, job, stop, count_bytes):
    target = directory / safe_component(job.rel[-1])
    _check_local(target, directory=False)
    _require_remote_directories(sftp, posixpath.dirname(job.remote), len(job.rel) - 1)
    if not stat.S_ISREG(sftp.lstat(job.remote).st_mode or 0):
        raise OSError('远程条目已不是普通文件')
    temporary = None
    try:
        with sftp.open(job.remote, 'rb') as src:
            with tempfile.NamedTemporaryFile(mode='wb', dir=directory, prefix='.sftp-',
                                             suffix='.part', delete=False) as out:
                temporary = Path(out.name)
                block = 32 * 1024
                for start in range(0, job.size, block * 16):
                    check_stop(stop)
                    end = min(start + block * 16, job.size)
                    chunks = [(p, min(block, end - p)) for p in range(start, end, block)]
                    for (_, expected), data in zip(chunks, src.readv(
                            chunks, max_concurrent_prefetch_requests=16), strict=True):
                        check_stop(stop)
                        count_bytes(len(data))
                        if len(data) != expected:
                            raise OSError('远程文件已缩短或轮转，未替换本地文件；请重试')
                        out.write(data)
                out.flush()
                os.fsync(out.fileno())
        check_stop(stop)
        _check_local(target, directory=False)
        os.replace(temporary, target)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


_SUBSYSTEM_TIMEOUT = 10.0


def _channel(transport):
    channel = transport.open_session(timeout=10)
    expired = threading.Event()

    def deadline():
        expired.set()
        channel.close()

    timeout = threading.Timer(_SUBSYSTEM_TIMEOUT, deadline)
    timeout.daemon = True
    try:
        channel.settimeout(15)
        timeout.start()
        try:
            channel.invoke_subsystem('sftp')
        except (paramiko.SSHException, OSError) as exc:
            if expired.is_set():
                raise TimeoutError('SFTP 子系统启动超时') from exc
            raise
        finally:
            timeout.cancel()
        if expired.is_set():
            raise TimeoutError('SFTP 子系统启动超时')
        return _DirectorySFTP(channel)
    except BaseException:
        channel.close()
        raise


def run_download(config, password, worker_count, stop, progress, notify, trust):
    """Returns the number of scan/local-directory issues (separate from failed jobs)."""
    check_stop(stop)
    notify('phase', '正在连接 SSH…')
    watched_done = threading.Event()
    with socket.create_connection((config.host, config.port), timeout=8) as sock:
        with paramiko.Transport(sock) as transport:
            transport.banner_timeout = 10
            transport.auth_timeout = 15

            def cancel_connection():
                while not watched_done.wait(0.1):
                    if stop.is_set():
                        transport.close()
                        return

            watcher = threading.Thread(target=cancel_connection, name='ssh-cancel', daemon=True)
            watcher.start()
            channels = []
            try:
                check_stop(stop)
                transport.start_client(timeout=12)
                host_key = transport.get_remote_server_key()
                digest = base64.b64encode(hashlib.sha256(host_key.asbytes()).digest()).decode('ascii')
                verify_host_key(config.pin_path, 'SHA256:' + digest.rstrip('='), trust)
                check_stop(stop)
                transport.auth_password(config.user, password, fallback=False)
                if not transport.is_authenticated():
                    raise paramiko.AuthenticationException('服务器还需要其他身份验证')
                transport.set_keepalive(20)
                notify('phase', '正在扫描远程目录…')
                channel = _channel(transport)
                channels.append(channel)
                jobs, dirs, issues = scan(channel, config.remote_root, stop, notify)
                progress.plan(sum(job.size for job in jobs), len(jobs))
                for index, job in enumerate(jobs):
                    check_stop(stop)
                    notify('queued', (index, job.name, job.size))
                for rel in dirs:
                    check_stop(stop)
                    try:
                        safe_directory(config.local_root, rel)
                    except (ValueError, OSError) as exc:
                        if not rel:
                            raise
                        issues += 1
                        notify('issue', ('/'.join(rel), str(exc)))
                if not jobs:
                    return issues
                requested = min(max(int(worker_count), 1), 8, len(jobs))
                for _ in range(1, requested):
                    check_stop(stop)
                    try:
                        channels.append(_channel(transport))
                    except (paramiko.SSHException, OSError):
                        check_stop(stop)
                        if not transport.is_active():
                            raise
                        break
                actual = len(channels)
                suffix = '；服务器未开放更多 SFTP 通道' if actual < requested else ''
                notify('phase', f'正在下载 · {actual} 线程{suffix}')
                work = deque(enumerate(jobs))
                lock = threading.Lock()

                def worker(sftp):
                    while not stop.is_set():
                        with lock:
                            if not work:
                                return
                            index, job = work.popleft()
                        notify('file', (index, '下载中', ''))
                        try:
                            copy_file(sftp, config.local_root, job, stop,
                                      lambda n: progress.add(index, n))
                        except Exception as exc:
                            cancelled = isinstance(exc, Cancelled) or stop.is_set()
                            progress.end(index, False, failed=not cancelled)
                            notify('file', (index, '已取消' if cancelled else '失败',
                                            '' if cancelled else str(exc) or type(exc).__name__))
                            if cancelled:
                                return
                        else:
                            progress.end(index, True)
                            notify('file', (index, '完成', ''))

                with ThreadPoolExecutor(max_workers=actual, thread_name_prefix='sftp') as pool:
                    futures = [pool.submit(worker, client) for client in channels]
                    for future in futures:
                        future.result()
                check_stop(stop)
                return issues
            finally:
                watched_done.set()
                for channel in channels:
                    channel.close()
                watcher.join(timeout=1)

