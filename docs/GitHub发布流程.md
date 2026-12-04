# 磁驱日志分析器：GitHub 发布流程

正常发版分两步：**本机提高版本号、提交并推送源码；GitHub Actions 在云端构建、校验和发布。** 无需从本机手动上传 ZIP。

## 1. 本机准备

| 版本 | 维护分支 | 版本号位置 | 累计更新日志 |
| --- | --- | --- | --- |
| C# | `main/csharp-net8` | `imts_csharp/Desktop/Desktop.csproj` 的 `<Version>` | `imts_csharp/更新日志.md` |
| Python | `main/python` | `src/release_tools/build_windows.py` 的 `CURRENT` | `src/release_tools/更新日志.md` |

1. 在对应分支提高版本号。
2. 在该版本线的累计日志里新增唯一非空的 `## Vx.y.z` 章节，写清本版改动。
3. 提交并推送。只提交源码、测试和文档；不提交现场日志、EXE 或 ZIP。

## 2. GitHub Actions 自动发布

1. **判断是否升版。** 运行发布规则测试，对比推送前后的版本号。只有版本号提高才自动发 Release；只改文档或发布规则不会发新版。手动运行工作流仅构建和核验，不发布。
2. **构建发布包。** Windows runner 构建并检查分析器 ZIP，强校验压缩包内主 `.exe` 同级目录已附带非空随包文档（C# 为 `IMTS_LogViewer/更新日志.md` 与 `IMTS_LogViewer/使用说明.md`，Python 为 ZIP 根目录与便携 `.exe` 同级的 `更新日志.md`）；Python 版及历史 C# `< V2.1.0` 从独立下载器 Release 取出 `SSHLogDownloader-win-x64.exe` 并校验 SHA-256，C# `>= V2.1.0` 已内置「SSH 下载」页签，不再附带独立下载器。
3. **生成 Release 正文。** 以同一版本线上一个 GitHub 正式 Release 为起点，取它之后到本版为止的所有版本章节，按版本倒序列出。不比较另一版本线，不计草稿、预发布或归档，不在 Release 顶层单独上传 `CHANGELOG.md`（更新日志已随包放在 ZIP 内与主 `.exe` 同路径）。
4. **先建草稿，校验后发布。** 草稿绑定本次提交，上传分析器 ZIP（C# 版自 `V2.0.8` 起固定命名 `IMTS_LogViewer.zip`，并附 `latest-cs.json` 供客户端检查更新与加速站校验 SHA-256；自 `V2.1.0` 起 C# 版不再附带独立 SSH 下载器，Python 版仍附 `SSHLogDownloader-win-x64.exe`）。确认全部附件的文件名、大小和 SHA-256 匹配后，才转为正式 Release。C# 标记为 **Latest**，Python 不标记为 Latest。支持公开仓库发布；已正式发布的同标签版本不会被自动覆盖。

工作流入口：`.github/workflows/imts-release.yml`；版本判断、构建编排和发布逻辑：`.github/scripts/release_version.py`。

> 发布者身份：工作流优先使用仓库 Secret `RELEASE_PAT`（个人账号的 Fine-grained PAT，仅授予本仓库 `Contents: Read and write` 权限），配置后 Release 作者显示个人 GitHub ID；未配置时回退默认 `github.token`（显示 `[github-actions]`）。

## 3. 实例：CS_V2.0.2

上一个 C# 正式 Release 是 `CS_V1.0.14`，所以 `CS_V2.0.2` 正文列出 **V2.0.2、V2.0.1、V2.0.0**，不重复列出 `V1.0.14`。

`CS_V2.0.2` 发布后曾通过 GitHub API 补齐正文并移除单独的 `CHANGELOG.md` 附件。这是修订现有 Release，不是重新发版：没有升版、重新打包或移动标签，原分析器 ZIP 和 SSH 下载器未改动。
