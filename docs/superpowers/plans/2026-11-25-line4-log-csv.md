# Line 4 Batch Log CSV Export Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement task-by-task. Steps use checkbox syntax for tracking.

**Goal:** Deliver a Windows-friendly offline tool that batch decodes the current Line 4 PLC binary log schema into CSV.

**Architecture:** `log_csv_tool/decoder.py` provides the local binary layout, validates file generations and groups sequential physical rows. `log_csv_tool/export_logs.py` adds CLI filtering, separates recorded timeline groups and writes full data, segment index and diagnostic CSVs. A Windows launcher and README make it runnable without PLC access.

**Tech Stack:** Python 3.10+ standard library, Windows CMD launcher, UTF-8 BOM CSV.

**Spec:** User selected the batch tool first; the approved scope is current 1176-byte `ST_LogRow`, read-only source, timeline discontinuity markings, raw plus estimated time, and the known unreliable export request. GUI is a follow-up. Known field evidence is documented in `line4_prgLog与日志分析.md`.

## Global Constraints

- Do not modify source logs or the PLC project; no PLC connection.
- Current layout only; unknown/invalid rows are rejected or reported, never silently interpreted. `log_` snapshot compatibility is implemented against the shared source layout and tested on synthetic data only.
- Preserve physical source row, raw time, sequence and raw bit values; explicitly label the duplicated exit request field.
- Read in bounded per-file batches; do not load the entire directory into memory.
- CSV output directory must be new. Do not overwrite any existing export.
- This repository has no HEAD and all user data is untracked; add files in a distinct tool folder, do not commit or create a worktree.

## Review Focus

- Bad layout falsely accepted: test invalid IDs, ms, datetime and dummy check.
- Mixed ring generation hidden by file size: test two independent segments in one file, with a different file in between by timestamp.
- False timing across a reset/clock gap: test continuous ID restart and raw ms preservation.
- Snapshot contamination of stream continuity: test independent snapshot with dummy and overlapping time.
- Inputs and outputs accidentally modified: verify exclusive output, source hashes and short/trailing data reporting.

## Task 1: Schema, segments, export

- [x] Write tests for schema decoding with explicit offsets, short and spliced volumes, timeline resets, snapshot behavior, invalid rows, filtering and guarded output.
- [x] Run tests and confirm red before writing implementation.
- [x] Implement decoder, chronological segment planner, UTF-8 BOM data/index/issues CSV generation and CLI.
- [x] Run unit tests green. Check the differences against the scope and review focus.

## Task 2: Launch and verify

- [x] Add Windows launcher and Chinese run instructions; retain reusable decoder for GUI.
- [x] Run entire 40-file export into a disposable new output location, independently verify sample count, segment count, known boundaries, root data hashes and representative decoded values.
- [x] Run launcher with a small filtered export to verify Windows paths and arguments. Report actual snapshot-validation limitation.
