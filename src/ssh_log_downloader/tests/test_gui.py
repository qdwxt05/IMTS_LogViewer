import sys
import os
from pathlib import Path
import tempfile
import time
import tkinter as tk
import unittest

from datetime import datetime

import paramiko
from unittest.mock import patch

from app import App, default_config, endpoint_config, human_bytes, program_root, remote_directory, reserve_download_directory
from downloader import Config
from test_sftp import Loopback, REMOTE


class GuiTests(unittest.TestCase):
    def test_packaged_location_is_exe_directory(self):
        with tempfile.TemporaryDirectory() as folder:
            exe = Path(folder) / 'tool.exe'
            with patch.object(sys, 'frozen', True, create=True), patch.object(sys, 'executable', str(exe)):
                self.assertEqual(program_root(), exe.parent.resolve())

    def test_launcher_path_used_instead_of_extracted_runtime(self):
        with tempfile.TemporaryDirectory() as folder:
            exe = Path(folder) / '工具.exe'
            with patch.dict(os.environ, {'SINSEGYE_LOG_DOWNLOADER_EXE': str(exe)}):
                self.assertEqual(program_root(), exe.parent.resolve())

    def test_repository_layout_defaults_logs_to_local_data(self):
        with tempfile.TemporaryDirectory() as folder:
            logs = Path(folder) / 'sample logs'
            with patch.dict(os.environ, {'SINSEGYE_LOG_DOWNLOADER_LOGS': str(logs)}):
                config = default_config()
            self.assertEqual(config.local_root, logs)

    def test_speed_units(self):
        self.assertEqual(human_bytes(0), '0 B')
        self.assertEqual(human_bytes(1024), '1.0 KiB')
        self.assertEqual(human_bytes(1_048_576), '1.0 MiB')

    def test_defaults_and_masking(self):
        root = tk.Tk()
        root.withdraw()
        try:
            app = App(root)
            root.update()
            self.assertEqual(app.config.host, '192.168.250.150')
            self.assertEqual(app.config.port, 2224)
            self.assertEqual(app.config.user, 'sinsegye')
            self.assertEqual(app.address.get(), 'sinsegye@192.168.250.150:2224')
            self.assertFalse(app.address_entry.instate(['readonly']))
            self.assertEqual(app.remote_path.get(), '/opt/SinsegyeRTE/PlcLogic/Log/')
            self.assertEqual(app.local_path.get(), str(program_root() / 'Logs'))
            self.assertFalse(app.remote_entry.instate(['readonly']))
            self.assertFalse(app.local_entry.instate(['readonly']))
            self.assertEqual(app.suffix.get(), '')
            self.assertEqual(app.config.remote_root, '/opt/SinsegyeRTE/PlcLogic/Log/')
            self.assertEqual(app.config.local_root, program_root() / 'Logs')
            self.assertEqual(app.threads.get(), '4')
            self.assertTrue(app.password_entry.cget('show'))
            self.assertEqual(app.password.get(), '')
            self.assertTrue(app.cancel_button.instate(['disabled']))
        finally:
            root.update_idletasks()
            app._destroy()


    def test_endpoint_validation_and_pins_per_host_and_port(self):
        with tempfile.TemporaryDirectory() as folder:
            base = Path(folder)
            cfg = Config('192.168.250.150', 2224, 'sinsegye', REMOTE + '/',
                         base / 'log', base / '192.168.250.150_2224.fingerprint')
            same = endpoint_config('other@192.168.250.150:2224', cfg)
            self.assertEqual(same.user, 'other')
            self.assertEqual(same.pin_path, cfg.pin_path)
            port = endpoint_config('other@192.168.250.150:22', cfg)
            dns = endpoint_config('name@Plc-1.Lan:22', cfg)
            ip6 = endpoint_config('name@[2001:db8::1]:2224', cfg)
            self.assertEqual((port.host, port.port, port.local_root), (cfg.host, 22, cfg.local_root))
            self.assertEqual(dns.host, 'plc-1.lan')
            self.assertEqual(ip6.host, '2001:db8::1')
            self.assertEqual(len({cfg.pin_path, port.pin_path, dns.pin_path, ip6.pin_path}), 4)
            for config in (port, dns, ip6):
                self.assertEqual(config.pin_path.parent, cfg.pin_path.parent)
                self.assertEqual(config.remote_root, cfg.remote_root)
            for text in ('host:22', 'foo@:22', '@host:22', 'foo@host', 'foo@host:0',
                         'foo@host:65536', 'foo@../host:22', 'foo@bad host:22',
                         'foo@[not-ip6]:22', 'foo@[::1]:bad', 'foo@::1:22'):
                with self.subTest(text=text), self.assertRaises(ValueError):
                    endpoint_config(text, cfg)

    def test_remote_directory_still_editable_and_validated(self):
        self.assertEqual(remote_directory('/var/log/plc/'), '/var/log/plc/')
        for remote in ('not-absolute', '', '/bad\x00remote', '/foo/../bar'):
            with self.subTest(remote=remote), self.assertRaises(ValueError):
                remote_directory(remote)

    def test_timestamped_subdirectories_never_reuse_same_second(self):
        with tempfile.TemporaryDirectory() as folder:
            base = Path(folder).resolve() / 'Logs'
            stamp = datetime(2026, 11, 27, 8, 4, 5)
            first = reserve_download_directory(base, stamp)
            (first / 'previous.log').write_bytes(b'previous')
            second = reserve_download_directory(base, stamp)
            self.assertEqual(first, base / '2026-11-27_08-04-05')
            self.assertEqual(second, base / '2026-11-27_08-04-05_02')
            self.assertTrue(second.is_dir())
            self.assertEqual((first / 'previous.log').read_bytes(), b'previous')
            self.assertFalse((second / 'previous.log').exists())

    def test_suffix_naming_empty_spaces_chinese_and_collision(self):
        with tempfile.TemporaryDirectory() as folder:
            base = Path(folder).resolve() / 'new' / 'custom logs'
            stamp = datetime(2026, 11, 27, 8, 4, 5)
            self.assertEqual(reserve_download_directory(base, stamp, '  ').name,
                             '2026-11-27_08-04-05')
            self.assertEqual(reserve_download_directory(base, stamp, '  一号设备  ').name,
                             '2026-11-27_08-04-05_一号设备')
            self.assertEqual(reserve_download_directory(base, stamp, '一号设备').name,
                             '2026-11-27_08-04-05_一号设备_02')
            invalid_base = base / 'must-not-create'
            for suffix in ('a/b', 'a\\b', '..', 'a:bad', 'abc.', 'x' * 240):
                with self.subTest(suffix=suffix), self.assertRaises(ValueError):
                    reserve_download_directory(invalid_base, stamp, suffix)
            self.assertFalse(invalid_base.exists())

    def test_browse_changes_base_without_appending_timestamp(self):
        root = tk.Tk()
        root.withdraw()
        app = App(root)
        try:
            with tempfile.TemporaryDirectory() as folder, \
                    patch('app.filedialog.askdirectory', return_value=folder):
                app.browse_button.invoke()
                self.assertEqual(app.local_path.get(), str(Path(folder)))
                self.assertEqual(list(Path(folder).iterdir()), [])
                with patch('app.os.startfile') as explorer:
                    app.folder_button.invoke()
                explorer.assert_called_once_with(Path(os.path.abspath(folder)))
        finally:
            root.update_idletasks()
            app._destroy()

    def test_invalid_address_does_not_start_worker(self):
        root = tk.Tk()
        root.withdraw()
        try:
            app = App(root)
            app.address.set('invalid')
            app.password.set('test')
            with patch('app.threading.Thread') as worker, patch('app.reserve_download_directory') as create:
                app.start_button.invoke()
            worker.assert_not_called()
            create.assert_not_called()
            self.assertFalse(app.running)
            self.assertEqual(app.password.get(), 'test')
            self.assertIn('用户名@主机:端口', app.phase.get())
        finally:
            root.update_idletasks()
            app._destroy()

    def test_live_sftp_updates_and_finishes(self):
        contents = b'a' * (2 * 1024 * 1024)
        key = paramiko.RSAKey.generate(2048)
        with tempfile.TemporaryDirectory() as folder, Loopback(
                key, {f'{REMOTE}/内层/文件.log': contents}, read_delay=0.015) as server:
            root = tk.Tk()
            root.withdraw()
            base = Path(folder)
            conf = Config('192.168.250.150', 2224, 'sinsegye', '/old-default/',
                          base / 'Logs', base / 'pin')
            custom_base = base / 'new' / '客户日志'
            selected = custom_base / '2026-11-27_08-04-05_一号设备'
            try:
                with patch('app.default_config', return_value=conf), \
                        patch('app.messagebox.askyesno', return_value=True) as trust, \
                        patch('app.messagebox.showerror') as failures, \
                        patch('app.datetime') as clock:
                    clock.now.return_value = datetime(2026, 11, 27, 8, 4, 5)
                    app = App(root)
                    app.address.set(f'tester@127.0.0.1:{server.port}')
                    app.remote_path.set(REMOTE + '/')
                    app.local_path.set(str(custom_base))
                    app.suffix.set('一号设备')
                    app.password.set('loopback-test')
                    app.start_button.invoke()
                    self.assertEqual(app.password.get(), '')
                    self.assertTrue(app.address_entry.instate(['disabled']))
                    self.assertTrue(app.remote_entry.instate(['disabled']))
                    self.assertTrue(app.local_entry.instate(['disabled']))
                    self.assertTrue(app.suffix_entry.instate(['disabled']))
                    self.assertEqual(app.local_path.get(), str(custom_base))
                    self.assertEqual(app.batch_path.get(), str(selected))
                    progress_seen = rate_seen = False
                    end = time.monotonic() + 10
                    while app.running and time.monotonic() < end:
                        root.update()
                        progress_seen |= 0 < float(app.percent.get().rstrip('%')) < 100
                        rate_seen |= app.rate.get() not in ('0 B/s', '—')
                        time.sleep(0.015)
                    self.assertFalse(app.running)
                    failures.assert_not_called()
                    self.assertEqual(server.auth_attempts, ['tester'])
                    self.assertIn(f'127.0.0.1:{server.port}', trust.call_args.args[1])
                    self.assertFalse(conf.pin_path.exists())
                    self.assertTrue(endpoint_config(app.address.get(), conf).pin_path.is_file())
                    self.assertTrue(progress_seen)
                    self.assertTrue(rate_seen)
                    self.assertEqual(app.percent.get(), '100.0%')
                    self.assertEqual(app.phase.get(), '下载完成')
                    self.assertEqual(app.tree.set('0', 'status'), '完成')
                    self.assertFalse(conf.local_root.exists())
                    self.assertEqual(list(custom_base.iterdir()), [selected])
                    self.assertEqual((selected / '内层' / '文件.log').read_bytes(), contents)
                    with patch('app.os.startfile') as explorer:
                        app.folder_button.invoke()
                    explorer.assert_called_once_with(selected)
            finally:
                root.update_idletasks()
                app._destroy()


if __name__ == '__main__':
    unittest.main()





