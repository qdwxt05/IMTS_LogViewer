import posixpath
import socket
import tempfile
import threading
import time
import unittest
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import paramiko

from downloader import Cancelled, Config, HostKeyError, Progress, run_download


REMOTE = '/opt/SinsegyeRTE/PlcLogic/Log'


def attributes(name, mode, size):
    entry = paramiko.SFTPAttributes()
    entry.filename, entry.st_mode, entry.st_size = name, mode, size
    return entry


class MemoryFiles(paramiko.SFTPServerInterface):
    def __init__(self, server, fixture):
        super().__init__(server)
        self.fixture = fixture

    def list_folder(self, path):
        if path not in self.fixture.dirs:
            return paramiko.SFTP_NO_SUCH_FILE
        entries = [self.lstat(child) for child in self.fixture.files | self.fixture.links | self.fixture.dirs
                if child != path and posixpath.dirname(child) == path]
        if path == REMOTE and self.fixture.invalid:
            entries.append(attributes(b'bad\xff.log', 0o100644, 4))
        return entries

    def lstat(self, path):
        name = posixpath.basename(path)
        if path == REMOTE and self.fixture.root_link:
            return attributes(name, 0o120777, 0)
        if path in self.fixture.dirs:
            return attributes(name, 0o040755, 0)
        if path in self.fixture.links:
            return attributes(name, 0o120777, 0)
        if path in self.fixture.files:
            return attributes(name, 0o100644, len(self.fixture.files[path]))
        return paramiko.SFTP_NO_SUCH_FILE

    def open(self, path, flags, attr):
        if flags != 0:
            self.fixture.writes.append((path, flags))
            return paramiko.SFTP_PERMISSION_DENIED
        if path not in self.fixture.files:
            return paramiko.SFTP_NO_SUCH_FILE
        handle = paramiko.SFTPHandle(flags)

        def read(offset, length):
            if offset == 0:
                self.fixture.reading.set()
                if self.fixture.barrier is not None:
                    try:
                        self.fixture.barrier.wait(4)
                    except threading.BrokenBarrierError:
                        return paramiko.SFTP_FAILURE
                if self.fixture.pause:
                    self.fixture.release.wait(4)
            if self.fixture.read_delay:
                time.sleep(self.fixture.read_delay)
            return self.fixture.files[path][offset:offset + length]

        handle.read = read
        return handle


class AuthServer(paramiko.ServerInterface):
    def __init__(self, fixture):
        self.fixture = fixture

    def get_allowed_auths(self, username):
        return 'password'

    def check_auth_password(self, username, password):
        self.fixture.auth_attempts.append(username)
        return (paramiko.AUTH_SUCCESSFUL if (username, password) == ('tester', 'loopback-test')
                else paramiko.AUTH_FAILED)

    def check_channel_request(self, kind, chanid):
        if kind == 'session' and chanid < self.fixture.max_channels:
            self.fixture.channels.append(chanid)
            return paramiko.OPEN_SUCCEEDED
        return paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED


class Loopback:
    def __init__(self, key, files=None, parallel=0, pause=False, max_channels=10, read_delay=0):
        self.key, self.files, self.pause = key, files or {}, pause
        self.invalid = False
        self.root_link = False
        self.dirs = {REMOTE: True, REMOTE + '/内层': True}
        self.links = {REMOTE + '/symbolic.log': True}
        self.max_channels = max_channels
        self.read_delay = read_delay
        self.barrier = threading.Barrier(parallel) if parallel else None
        self.channels, self.auth_attempts, self.writes = [], [], []
        self.done, self.reading, self.release = (threading.Event() for _ in range(3))
        self.sock = socket.socket()
        self.sock.bind(('127.0.0.1', 0))
        self.port = self.sock.getsockname()[1]
        self.sock.listen(1)
        self.sock.settimeout(5)
        self.thread = threading.Thread(target=self.serve, daemon=True)
        self.error = None

    def serve(self):
        try:
            client, _ = self.sock.accept()
            with client, paramiko.Transport(client) as t:
                t.add_server_key(self.key)
                t.set_subsystem_handler('sftp', paramiko.SFTPServer, MemoryFiles, fixture=self)
                t.start_server(server=AuthServer(self))
                while t.is_active() and not self.done.wait(0.05):
                    pass
        except (EOFError, ConnectionResetError):
            pass
        except Exception as exc:
            self.error = exc

    def __enter__(self):
        self.thread.start()
        return self

    def __exit__(self, *_):
        self.done.set()
        self.release.set()
        self.sock.close()
        self.thread.join(6)
        if self.error is not None:
            raise self.error


class IntegrationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.key = paramiko.RSAKey.generate(2048)
        cls.other_key = paramiko.RSAKey.generate(2048)

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.base = Path(tmp.name)
        self.progress = Progress()
        self.stop = threading.Event()
        self.events = []

    def run_fixture(self, fixture, workers=4, trust=lambda _: True):
        config = Config('127.0.0.1', fixture.port, 'tester', REMOTE + '/',
                        self.base / 'log', self.base / 'pin')
        return run_download(config, 'loopback-test', workers, self.stop, self.progress,
                            lambda *event: self.events.append(event), trust)

    def test_parallel_download_of_nested_unicode_files(self):
        data = {f'{REMOTE}/内层/日志{i}.txt': bytes([i]) * 530_999 for i in range(4)}
        with Loopback(self.key, data, parallel=4) as server:
            self.assertEqual(self.run_fixture(server), 0)
            self.assertEqual(server.channels, [0, 1, 2, 3])
            self.assertEqual(server.auth_attempts, ['tester'])
            self.assertEqual(server.writes, [])
        for name, contents in data.items():
            self.assertEqual((self.base / 'log' / name.removeprefix(REMOTE + '/')).read_bytes(), contents)
        s = self.progress.snapshot()
        self.assertEqual((s.ok, s.files, s.downloaded, s.percent), (4, 4, sum(map(len, data.values())), 100))
        self.assertTrue(any(event[0] == 'skip' for event in self.events))

    def test_changed_or_declined_key_authenticates_neither(self):
        with Loopback(self.key) as server:
            with self.assertRaises(HostKeyError):
                self.run_fixture(server, trust=lambda _: False)
            self.assertEqual(server.auth_attempts, [])
        with Loopback(self.key) as server:
            self.assertEqual(self.run_fixture(server), 0)
            self.assertEqual(self.progress.snapshot().percent, 100)
        with Loopback(self.other_key) as server:
            with self.assertRaises(HostKeyError):
                self.run_fixture(server, trust=lambda _: self.fail('changed key cannot prompt'))
            self.assertEqual(server.auth_attempts, [])

    def test_cancel_interrupts_blocked_read_and_preserves_old_file(self):
        root = self.base / 'log'
        root.mkdir()
        target = root / 'existing.log'
        target.write_bytes(b'old')
        with Loopback(self.key, {f'{REMOTE}/existing.log': b'new' * 500_000}, pause=True) as server:
            with ThreadPoolExecutor(1) as pool:
                future = pool.submit(self.run_fixture, server)
                self.assertTrue(server.reading.wait(5))
                self.stop.set()
                with self.assertRaises(Cancelled):
                    future.result(timeout=3)
        self.assertEqual(target.read_bytes(), b'old')
        self.assertEqual(list(root.glob('.sftp-*.part')), [])
        self.assertEqual(self.progress.snapshot().failed, 0)

    def test_invalid_utf8_name_does_not_block_its_siblings(self):
        with Loopback(self.key, {f'{REMOTE}/good.log': b'ok'}) as server:
            server.invalid = True
            self.assertEqual(self.run_fixture(server), 1)
        self.assertEqual((self.base / 'log' / 'good.log').read_bytes(), b'ok')
        self.assertTrue(any(kind == 'issue' for kind, _ in self.events))

    def test_remote_root_symlink_is_rejected(self):
        with Loopback(self.key, {f'{REMOTE}/external.log': b'no'}) as server:
            server.root_link = True
            with self.assertRaises(OSError):
                self.run_fixture(server)
        self.assertFalse((self.base / 'log').exists())

    def test_fewer_server_channels_fallback(self):
        data = {f'{REMOTE}/{i}.log': bytes([i]) * 500 for i in range(4)}
        with Loopback(self.key, data, max_channels=1) as server:
            self.assertEqual(self.run_fixture(server), 0)
            self.assertEqual(server.channels, [0])
        self.assertEqual(self.progress.snapshot().ok, 4)
        self.assertTrue(any(kind == 'phase' and '1 线程' in phase for kind, phase in self.events))


if __name__ == '__main__':
    unittest.main()


