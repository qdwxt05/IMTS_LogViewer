# IMTS C# 完整版实施计划

**Spec:** `docs/superpowers/specs/2026-11-28-imts-csharp-full-edition-design.md`

1. 先扩展 WPF 检查：隐藏曲线读数、筛选批量添加、跨图删除、面板切换；确认现状失败。改 MainWindow XAML / code-behind 和 MonitorPanel，重跑真实日志检查。
2. 建总览选段和流式总 CSV。用 Python V2 对照字段、单段、连续卷、快照、未知周期和异常原值。
3. 设置显示配置、导入映射、分图编辑和布局记忆；用独立临时配置验证重启与跨源，不污染现场项目。
4. 验证真实 Logs 与 logs_old、构建多文件包、核验内嵌图标及解压启动。没有 Git HEAD，不建 worktree 或提交未跟踪现场日志。
