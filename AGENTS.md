# 默认回复风格

- 新对话默认使用已安装的 `caveman` 技能：先给结论，保留技术细节。
- 用户说 `stop caveman` 时，仅在当前对话恢复正常风格；不修改此文件。

# 项目目录

- `src/`：源码、测试、构建脚本和第三方许可。分析器、发布工具与 SSH 下载器分别放在子目录。
- `tools/`：供开发或本机检查使用的辅助脚本。不是源码，也不放构建产物。
- `docs/`：使用说明、维护规则、字段复核、设计稿和实施记录。
- `local_data/`：日志样本、本机配置、构建产物和发布包。全部留在本机，不进入 Git。
- 根目录只放仓库说明、项目约束和供双击的启动入口。

# 分支维护

- `main/python`：维护 Python 桌面版、CSV 导出器和 Python 发布工具。
- `main/csharp-net8`：维护 C# WPF 桌面版；目标框架保持 `net8.0` / `net8.0-windows`，交付 Windows x64 自包含多文件包。
- 更新前确认当前分支；跨版本需求在两条分支分别实现和测试，不整体合并两条分支。
- 仅提交源码、测试和相关文档。现场采样、配置、诊断日志、编译产物与发布包留在本机。
- Python、C# 与 SSH 下载器的源码都在 `src/`。本机检查入口保留在 `tools/`。
- 切换和发布入口见 `docs/维护分支.md`。

# 本机发布

- 发布根目录是 `local_data/releases/`，直接分 `Python/` 和 `CSharp/`，不建 `发布/` 中间层。
- 每次打包（Python / C#，本机与 GitHub Actions 均生效）必须在压缩包内附带对应版本线的非空 `更新日志.md`，且与主 `.exe` 位于同一目录（Python 为与便携 `.exe` 同级的 `更新日志.md`，C# 为与 `IMTS.LogWorkbench.exe` 同级的 `更新日志.md`）；本机版本目录 `Vx.y.z/` 同样保留同级 `更新日志.md`。打包脚本强制校验，缺失、为空或路径不一致时直接中止。
- 每次本机发版成功后刷新项目根目录的 `IMTS Python.lnk`、`IMTS CSharp.lnk`，按各自目录中可运行的最高版本设置目标。手动放入本机版本后运行 `tools/Update-LocalShortcuts.ps1`；快捷方式不进入 Git。

# GitHub 发布

- 两条分支分别提高版本号并推送后自动发布：C# 标题和标签 `CS_V1.2.3`，Python 为 `Py_V1.2.3`。
- 分析器附件统一命名为 `IMTS_LogViewer_CS_V1.2.3.zip` / `IMTS_LogViewer_Py_V1.2.3.zip`；另附独立的 `SSHLogDownloader-win-x64.exe`。Release 正文列出同一版本线自上一个 GitHub 正式 Release 之后的所有版本改动（含本版），不单独上传 `CHANGELOG.md`。提版时在累计日志写唯一非空的 `## Vx.y.z` 章节。
- C# 版本的 Release 为 **Latest**，Python 版本始终非 Latest；规则对两条分支同时生效。
- 不提交二进制、不覆盖已发布版本。详见 `docs/维护分支.md`。
