import os
import stat
from pathlib import Path
import tempfile
import threading
import unittest
from unittest.mock import patch

from downloader import (Cancelled, HostKeyError, Job, Progress, _channel, copy_file,
                        safe_component, safe_directory, verify_host_key)


class FakeRead:
    def __init__(self, data, fail_after_read=False, after_read=None):
        self.data, self.fail, self.after_read = data, fail_after_read, after_read

    def __enter__(self):
        return self

    def __exit__(self, *args):
        return False

    def readv(self, chunks, **kwargs):
        for offset, count in chunks:
            if self.fail:
                raise OSError('模拟传输中断')
            if self.after_read is not None:
                self.after_read()
            yield self.data[offset:offset + count]


class FakeSftp:
    def __init__(self, *args, **kwargs):
        self.stream = FakeRead(*args, **kwargs)

    def open(self, path, mode):
        assert mode == 'rb'
        return self.stream

    def lstat(self, path):
        return type('Attrs', (), {'st_mode': 0o100644 if path.endswith('.log') else stat.S_IFDIR})()


class TransferTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.local = self.root / 'log'

    def test_names(self):
        self.assertEqual(safe_component('西门子 日志.txt'), '西门子 日志.txt')
        for name in ('', '.', '..', '../x', 'a\\b', 'drive:ads', 'con.txt', 'LPT¹',
                     'COM1 .txt', 'abc.', 'abc ', 'x\x05', 'x*', 'x\x7f', '\ud800'):
            with self.subTest(name=name), self.assertRaises(ValueError):
                safe_component(name)

    @unittest.skipUnless(os.name == 'nt', 'Windows reparse-point behavior')
    def test_reparse_denied(self):
        with patch('downloader.os.lstat') as lstat:
            lstat.return_value.st_mode = 0o040755
            lstat.return_value.st_file_attributes = 0x400
            with self.assertRaises(ValueError):
                safe_directory(self.local, ())

    def test_pin(self):
        pin = self.root / 'prefs' / 'pin'
        with self.assertRaises(HostKeyError):
            verify_host_key(pin, 'SHA256:first', lambda _: False)
        self.assertFalse(pin.exists())
        verify_host_key(pin, 'SHA256:first', lambda fp: fp == 'SHA256:first')
        verify_host_key(pin, 'SHA256:first', lambda _: self.fail('already pinned'))
        with self.assertRaises(HostKeyError):
            verify_host_key(pin, 'SHA256:changed', lambda _: self.fail('cannot override'))
        self.assertEqual(pin.read_text().strip(), 'SHA256:first')

    def test_success_replaces_only_after_copy(self):
        d = self.local / 'nested'
        d.mkdir(parents=True)
        target = d / 'first.log'
        target.write_bytes(b'old')
        seen = []
        job = Job(('nested', 'first.log'), '/nested/first.log', 3)
        copy_file(FakeSftp(b'newer'), self.local, job, threading.Event(),
                  lambda n: seen.append((n, target.read_bytes())))
        self.assertEqual(seen, [(3, b'old')])
        self.assertEqual(target.read_bytes(), b'new')
        self.assertEqual(list(d.iterdir()), [target])

    def test_failure_cancel_and_truncation_preserve_existing_file(self):
        self.local.mkdir()
        target = self.local / 'first.log'
        target.write_bytes(b'old')
        job = Job(('first.log',), '/first.log', 4)
        for mode in ('failure', 'truncate', 'cancel'):
            with self.subTest(mode=mode):
                stop = threading.Event()
                remote = (FakeSftp(b'new!', fail_after_read=True) if mode == 'failure'
                          else FakeSftp(b'n') if mode == 'truncate'
                          else FakeSftp(b'new!', after_read=stop.set))
                with self.assertRaises(Cancelled if mode == 'cancel' else OSError):
                    copy_file(remote, self.local, job, stop, lambda n: None)
                self.assertEqual(target.read_bytes(), b'old')
                self.assertEqual(list(self.local.iterdir()), [target])

    def test_empty_file(self):
        job = Job(('empty.log',), '/empty.log', 0)
        copy_file(FakeSftp(b''), self.local, job, threading.Event(), lambda n: None)
        self.assertEqual((self.local / 'empty.log').read_bytes(), b'')

    @unittest.skipUnless(os.name == 'nt', 'Windows directory handles')
    def test_local_directory_cannot_move_while_transfer_is_opening(self):
        self.local.mkdir()
        remote = FakeSftp(b'bytes')
        open_remote = remote.open

        def attack(path, mode):
            with self.assertRaises(PermissionError):
                self.local.rename(self.root / 'moved')
            return open_remote(path, mode)

        remote.open = attack
        copy_file(remote, self.local, Job(('new.log',), '/new.log', 5),
                  threading.Event(), lambda _: None)
        self.assertEqual((self.local / 'new.log').read_bytes(), b'bytes')

    def test_subsystem_has_its_own_timeout(self):
        closed = threading.Event()

        class SilentChannel:
            def settimeout(self, timeout):
                pass

            def invoke_subsystem(self, name):
                if closed.wait(0.6):
                    raise OSError('closed')
                raise AssertionError('subsystem had no deadline')

            close = staticmethod(closed.set)

        class SilentTransport:
            def open_session(self, timeout):
                return SilentChannel()

        with patch('downloader._SUBSYSTEM_TIMEOUT', 0.08, create=True):
            with self.assertRaises(TimeoutError):
                _channel(SilentTransport())

    def test_progress_drops_partial_failure_but_counts_traffic(self):
        progress = Progress()
        progress.plan(10, 2)
        progress.add(0, 3)
        progress.end(0, False)
        progress.add(1, 6)
        progress.end(1, True)
        s = progress.snapshot()
        self.assertEqual((s.total, s.downloaded, s.traffic, s.ok, s.failed), (10, 6, 9, 1, 1))
        self.assertEqual(s.percent, 60)
        progress = Progress()
        progress.plan(0, 1)
        self.assertEqual(progress.snapshot().percent, 0)
        progress.end(0, True)
        self.assertEqual(progress.snapshot().percent, 100)


if __name__ == '__main__':
    unittest.main()


