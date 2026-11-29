# IMTS C# 趋势首版实施计划

> **For agentic workers:** Use superpowers:executing-plans. Steps use checkbox (`- [x]`) syntax for tracking.

**Goal:** 交付可运行的 WPF 趋势首版，读真实控制器日志并验证变量添加与父子勾选。

**Architecture:** .NET 核心负责日志格式、时间窗、变量和显示状态；WPF 只负责绑定、输入和绘制；独立无依赖回归程序与旧 Python 基线逐批比对。

**Tech Stack:** C#、.NET 10、WPF，无第三方画图库。

**Spec:** `docs/superpowers/specs/2026-11-28-imts-csharp-rebuild-design.md`。

## Global Constraints

Windows x64；只读原始日志；仅 1176 字节布局；不连接 PLC；不改 Python 基线。无 Git 首次提交，不能创建工作树；新代码隔离在 `imts_csharp`，不暂存现有文件。

## Review Focus

连续卷跨文件不误断；快照仅最后一段；异常 IO 保留原值；父项清空包括不可见子项；标尺与图面手势不互抢。第二阶段继续补齐全部验收项，首版不视为旧版替代。

- [x] 写回归：固定布局、周期/断点与现场数据，目标图去重和父项清空；先验证失败，再实现核心。
- [x] 实现 WPF 打开、变量目录和两线体工作区；实现缩放/平移/标尺、读数及跳变；编译并验证。
- [x] 用 `Logs` 和 `logs_old` 与 Python 基线对照；构建便携包并记录剩余范围。

