# Python V2.1.0 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement task-by-task.

**Goal:** Sync missing C# V1.0.8 workflow features to Python.

**Architecture:** Reuse catalog, indexed row readers, and Trend. Keep classification selection separate from manual plots. Keep launcher a Windows GUI host.

**Tech Stack:** Python 3.12, Tkinter, Win32 drop messages, .NET Framework C# launcher.

**Spec:** `docs/superpowers/specs/2026-11-29-python-csharp-parity.md`.

## Global Constraints

- `codex/python` only; preserve logs, 456-column export, and older display configs. No external packages.

## Review Focus

- Remapped, duplicate, and zero-filled I/O slots; configured-only and missing IDs.
- Unchecked ruler values, source changes during worker tasks, unchanged manual configuration.
- Split/hidden plots, integer and floating changes, old sash and tab settings.
- Multiple/Unicode drop paths and rollback of window hook on close.
- Safe launch skipping writes, historical source copies, contents and startup of release EXE.

## Tasks

- [x] Add targeted tests, extend `viewer_model` readers and observed IDs, add category spec/view model in `viewer_inspection`, then wire separate Tk tab and export.
- [x] Verify red tests, add picker filtering/bulk adds, shared vertical scroll, and docked jump panel. Retest existing config and chart interaction.
- [x] Verify red tests, add native drop and safe/diagnostic launch to source and portable wrapper. Stage old v2.0.0 source independently, and test builder.
- [x] Run Python and GUI tests, validate field samples and packaged EXE, publish V2.1.0 plus SHA256 and release notes.
