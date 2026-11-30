# 默认回复风格

- 新对话默认使用已安装的 `caveman` 技能：先给结论，保留技术细节。
- 用户说 `stop caveman` 时，仅在当前对话恢复正常风格；不修改此文件。

# 分支维护

- `codex/python`：维护 Python 桌面版、CSV 导出器和 Python 发布工具。
- `codex/csharp-net8`：维护 C# WPF 桌面版；目标框架保持 `net8.0` / `net8.0-windows`，交付 Windows x64 自包含多文件包。
- 更新前确认当前分支；跨版本需求在两条分支分别实现和测试，不整体合并两条分支。
- 仅提交源码、测试和相关文档。现场采样、配置、诊断日志、编译产物与发布包留在本机。
- 切换和发布入口见《维护分支.md》。

# GitHub 发布

- 两条分支分别提高版本号并推送后自动发布：C# 标题和标签 `CS_V1.2.3`，Python 为 `Py_V1.2.3`。
- 分析器附件统一命名为 `IMTS_LogViewer_CS_V1.2.3.zip` / `IMTS_LogViewer_Py_V1.2.3.zip`；每版必须同时附独立的 `SSHLogDownloader-win-x64.exe`。
- C# 版本的 Release 为 **Latest**，Python 版本始终非 Latest；规则对两条分支同时生效。
- 不提交二进制、不覆盖已发布版本。详见《维护分支.md》。
