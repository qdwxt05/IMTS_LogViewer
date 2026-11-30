# IMTS 磁驱日志工具

本仓库保存 IMTS 日志分析器、Windows 发布工具和独立的 SSH 日志下载器。

## 目录

| 路径 | 内容 |
| --- | --- |
| `src/log_csv_tool/` | Python 桌面分析器、日志解码和 CSV 导出。 |
| `src/release_tools/` | Python 分析器构建、历史源码和发布工具。 |
| `src/ssh_log_downloader/` | SSH/SFTP 日志下载器源码、测试、构建脚本及第三方许可。 |
| `imts_csharp/` | C# WPF 版源码；只在 `codex/csharp-net8` 分支维护，本分支不包含。 |
| `tools/` | 本机开发和检查入口。 |
| `docs/` | 使用说明、维护规则、字段复核和设计记录。 |
| `local_data/` | 日志样本、配置、快捷方式、测试环境和发布包；不提交 Git。 |

## 启动

- `启动磁驱日志分析器.cmd`：用源码启动 Python 分析器。
- `启动SSH日志下载器.cmd`：启动已迁移的下载器，并把新批次默认放入 `local_data/logs/SSH/`。
- `启动CSharp趋势试用版.cmd`：启动 C# 试用包；仅在该分支已有构建产物时可用。

## 检查

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tools\check.ps1
```

发布与分支规则见 [docs/维护分支.md](docs/维护分支.md)，SSH 下载器构建见 [src/ssh_log_downloader/SOURCE_README.md](src/ssh_log_downloader/SOURCE_README.md)。
