# 默认回复风格

- 新对话默认使用已安装的 `caveman` 技能：先给结论，保留技术细节。
- 用户说 `stop caveman` 时，仅在当前对话恢复正常风格；不修改此文件。

# 分支维护

- `main/python`：维护 Python 桌面版、CSV 导出器和 Python 发布工具。
- `main/csharp-net8`：维护 C# WPF 桌面版；目标框架保持 `net8.0` / `net8.0-windows`，交付 Windows x64 自包含多文件包。
- 更新前确认当前分支；跨版本需求在两条分支分别实现和测试，不整体合并两条分支。
- 仅提交源码、测试和相关文档。现场采样、配置、诊断日志、编译产物与发布包留在本机。
- 每次新增功能或调整界面入口、交互方式、快捷键时，必须同步将新功能的使用方法与操作说明补充到使用说明文档（C# 版为 `imts_csharp/使用说明.md`），避免只改代码或更新日志而遗漏使用说明。
- 切换和发布入口见《维护分支.md》。

# 本机发布

- 发布根目录为 `local_data/releases/`，直接分 `CSharp/`、`Python/`，不建 `发布/` 中间层。该目录不进入 Git。
- 每次打包（C# / Python，本机与 GitHub Actions 均生效）必须在压缩包内附带对应版本线的非空 `更新日志.md`，且与主 `.exe` 位于同一目录（C# 为 `IMTS_LogViewer/更新日志.md` 并同时附带同级非空 `IMTS_LogViewer/使用说明.md`，Python 为与便携 `.exe` 同级的 `更新日志.md`）；本机版本目录 `Vx.y.z/` 同样保留同级随包文档。打包脚本强制校验，缺失、为空或路径不一致时直接中止。
- 每次本机 C# 发版（V2.0.8 起）同时交付 `local_data/releases/CSharp/release/IMTS_LogViewer.zip`（附 `latest-cs.json`）和 `local_data/releases/CSharp/Vx.y.z/`，后者必须含可直接执行的 `IMTS.LogWorkbench.exe`、`更新日志.md`、`使用说明.md`、运行时和所有依赖，不能只放 EXE；不修改历史已发版本。
- 优先运行 `tools/Publish-CSharpLocal.ps1`；不覆盖已有版本。Python 本机版本目录和 ZIP 分别放在 `local_data/releases/Python/Vx.y.z/`、`local_data/releases/Python/release/`。
- 每次本机发版成功后刷新项目根目录的 `IMTS Python.lnk`、`IMTS CSharp.lnk`，按各自目录中可运行的最高版本设置目标。手动放入本机版本后运行 `tools/Update-LocalShortcuts.ps1`；快捷方式不进入 Git。

# GitHub 发布

- 两条分支分别提高版本号并推送后自动发布：C# 标题和标签 `CS_V1.2.3`，Python 为 `Py_V1.2.3`。
- C# 版（V2.0.8 起）分析器附件固定命名为 `IMTS_LogViewer.zip`（不带版本号），另附 `latest-cs.json`（供客户端与加速站读取版本和 SHA-256）；自 V2.1.0 起 C# 版已内置「SSH 下载」页签，不再附带独立 `SSHLogDownloader-win-x64.exe`；Python 版仍为 `IMTS_LogViewer_Py_V1.2.3.zip` 并附独立 `SSHLogDownloader-win-x64.exe`。历史已发布版本保持原文件名不动。Release 正文列出同一版本线自上一个 GitHub 正式 Release 之后的所有版本改动（含本版），不单独上传 `CHANGELOG.md`。提版时在累计日志写唯一非空的 `## Vx.y.z` 章节。
- C# 版本的 Release 为 **Latest**，Python 版本始终非 Latest；规则对两条分支同时生效。
- **跳版本发布归档规则**：若本次正式发布与同一版本线上一个正式 Release 之间存在跳过的版本，须将跳过的版本打包放入对应发布归档（C#：`csharp-release-archive`，Python：`python-release-archive`），附件统一带版本号命名（`IMTS_LogViewer_CS_Vx.y.z.zip` / `IMTS_LogViewer_Py_Vx.y.z.zip`）并满足同级随包文档校验，不覆盖已有归档附件、不改动 Latest 标记。Git 历史有提交的跳过版本由 CI 自动检出构建并归档；本机先发试用版但暂不推 GitHub 时，应先为该版本单独提交一次源码以便后续跳发自动归档（未提交源码的纯本机版本可用 `release_version.py archive-local` 补传）。
- 不提交二进制、不覆盖已发布版本。详见《维护分支.md》。
