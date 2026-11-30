# SSH Log Downloader Implementation Plan

> **For agentic workers:** Use superpowers:executing-plans. Steps use checkbox syntax.

**Goal:** Create and verify a standalone Windows read-only SSH log downloader.

**Architecture:** Tk runs on the main thread; the background coordinator opens a pinned SSH connection, lists SFTP files, then dispatches bounded workers with private channels. The coordinator queues lifecycle events; UI polls thread-safe byte totals.

**Tech Stack:** Python 3.12, Tkinter, Paramiko, PyInstaller.

**Spec:** docs/superpowers/specs/2026-11-26-ssh-log-design.md

## Global Constraints

Fixed host `192.168.250.150:2224`, user `sinsegy`, remote `/opt/SinsegyeRTE/PlcLogic/Log/`, EXE sibling `log`; no stored password or remote writes. Default 4 workers, configurable 1–8. Verify keys before password auth.

## Review Focus

- Wrong or changed host key blocks authentication (Task 1).
- Malicious or Windows-incompatible filenames and reparse points cannot redirect writes (Task 1).
- Truncated/growing logs and cancel preserve existing outputs or copy only the scanned prefix (Task 1).
- Failed files do not report full success; empty files and empty folder finish (Task 1).
- Launch from another working directory must target EXE sibling; desktop executable must have a live GUI (Task 2).

## Task 1 — Transfer engine

**Files:** `downloader.py`, `tests/test_downloader.py`.
**Interfaces:** `Config`, `Progress`, `run_download(config,password,worker_count,stop,progress,notify,trust)`, `verify_host_key(pin_path,fingerprint,trust)`.

- [ ] Write tests for safe component mapping, host pin persistence/rejection, atomic replacement, shortened/growing/empty files, cancel and progress; run and observe missing engine.
- [ ] Implement transport, scanner/path validation, streamed temp-file copy, channel pool, state and progress; run unit tests.
- [ ] Add loopback integration with nested paths, multiple transfer threads and changed/declined key; run on localhost exclusively.

## Task 2 — GUI and packaging

**Files:** `app.py`, `tests/test_gui.py`, `requirements.txt`, final EXE and short instructions in outputs.
**Interfaces:** `program_root()`, `App(tk.Tk())`, read-only default target, masked password, buttons and timers.

- [ ] Write Tk controls/format/root smoke tests; observe missing UI module.
- [ ] Implement GUI queue and masked password, trust dialog, file table, elapsed speed, total bar, cancel/open folder, close grace. Run full suite.
- [ ] Bundle onefile/windowed, start staged EXE from a different working directory, verify window responds and closes. Publish verified EXE and instructions.
