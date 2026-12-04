# 跨设备日志分类 Implementation Plan

> For agentic workers: execute inline, test first, verify both core and desktop.

**Goal:** 用记录实际 ID 和连续段替代硬编码槽位分类。

**Architecture:** `SignalDirectory` 生成按 ID 绑定的稳定信号键，`Signal` 逐行匹配数据；日志目录的连续段传入数据源，不改变二进制解码；WPF 分类页只显示每设备/每线体一张变量表。

**Tech Stack:** .NET 8、WPF、现有 console checks。

**Spec:** `docs/superpowers/specs/2026-12-03-device-log-classification-design.md`。

## Global Constraints

- 保留现有 C# 分支的未提交修改、旧配置键和原始 CSV；现场验证只读 `logs/Logs`；不发布。

## Review Focus

- ID 0 空白与有效样本、两个相同 ID 值冲突、同一槽换 ID、动子换线和高编号、断档、PDO 多选、旧配置。

### 1. 核心分类

- [x] 在 `imts_csharp/Checks/Program.cs` 增加合成记录和三批现场核对入口；先看测试失败。
- [x] 在 `Core/SignalDirectory.cs` 和 `Core/Trend.cs` 实现逐行身份、去重、原名、旧键解析及按段筛选。
- [x] 跑 Core checks 和三批核对。

### 2. WPF 接线

- [x] 在 `imts_csharp/DesktopChecks/Program.cs` 写或调整线体变量表、观察 ID、连续段数据源断言。
- [x] 在 `Desktop/MainWindow.xaml.cs`、`.Inspection.cs`、`.xaml` 接入单线变量表和连续段，择需刷新旧测试。
- [x] 跑 Desktop checks、验证构建和 diff，更新使用说明。

验证：.NET 8 Release 构建 0 错误；三批共 850,551 条现场记录，连续段 1/2/1；WPF 实测 PDO 多选、旧配置、双标尺及 456 列总 CSV。
