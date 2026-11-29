# Line 4 日志图形分析器 Implementation Plan

> **For agentic workers:** Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox syntax.

**Goal:** Windows 双击打开中文 GUI，直接分析 Line 4 二进制日志并查看两组独立的 30 路可选位置曲线。

**Architecture:** `viewer_model.py` 复用原解码器与分段器，存储分块位置序列和精确来源；`viewer_chart.py` 实现 Canvas 绘图和交互；`viewer_app.py` 组装中文界面并在线程中执行 I/O。原 CLI 不变。

**Tech Stack:** Python 3.10+ 标准库、Tkinter/ttk、Windows CMD 启动器。

**Spec:** `docs/superpowers/specs/2026-11-25-line4-log-viewer.md`

## Global Constraints

- 中文界面和诊断标签，详情保留 PLC 字段名；离线只读 1176 字节结构，源变动时由 SHA-256 拒绝继续分析。
- 快照与连续卷隔离；原始 `nMs` 只用于取证，图横轴为估算坐标；图不跨缺段或未命中动子 ID 连线。
- 无 Git 提交基线，现有 CLI 和实录均为未跟踪文件。新增文件原地交付，不改用户文件、不建空 worktree、不提交实录。

## Review Focus

- 同名卷混入多轮时索引显示多个时间段。
- 缺行或目标离开日志覆盖线体时曲线不能假连线。
- 快照末行的相对时间为零；占位不画。
- 大文件抽样保留尖峰，导出仍用未抽样行。
- 没选通道、没数据或文件有变化时明确提示，不在源文件写入。

## Tasks

- [x] Model / TDD: `tests/test_viewer.py` 先验证 `catalog(path)`, `build_view(catalog, scope, channels)`, `nearest`, `events`, `display_runs` 和 `write_csv`，再实现 `viewer_model.py`。复跑既有 CLI 测试。
- [x] GUI: `viewer_chart.py` 画交互曲线；`viewer_app.py` 接总览/趋势/快照、过滤、选点、跳变及导出。Tk 事件循环后台处理文件加载和导出，主线程更新 UI。
- [x] Launch/QA: Windows 启动器和中文快速上手，真实 `lognew0154` 验证 41 个文件、三个混卷、两组 30 路 PDO 独立偏移、勾选和原值、出口 1 末段 `11→20`、CSV 与源行号；检查实际 Tk 界面。
