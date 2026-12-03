# IMTS 磁驱日志分析器｜Python 版

**用桌面版看曲线，用批量导出器整理 CSV。** 面向 Windows 的 Python / Tkinter 离线工具，适合从磁驱日志定位异常，再把指定设备或时间段的数据交给表格或脚本继续处理。

[下载 Python 版](https://github.com/qdwxt05/IMTS_LogViewer/releases/tag/Py_V2.1.2) · [累计更新日志](src/release_tools/更新日志.md) · [桌面使用说明](docs/磁驱日志分析器_使用说明.md) · [C# 分支](https://github.com/qdwxt05/IMTS_LogViewer/tree/main/csharp-net8)

## 打开一批日志

1. **便携运行**：解压 Python 发布 ZIP，双击其中的 Windows x64 EXE。无需单独安装 Python。
2. **从源码运行**：双击根目录 `启动磁驱日志分析器.cmd`。需要 Python 3.10 或更高版本，且包含 Tkinter；分析器无需额外安装 pip 包。
3. 打开或拖入已复制完成的日志目录，或单个 `rec_编号.txt` / `log_编号.txt`。不同控制器的日志分开打开。

## 桌面分析：先定位，再导出

- **趋势与快照**：查看两线体的 PDO、动子、工位和进出口信号；可用滚轮缩放、拖动图面平移，用标尺读原值及对应采样。
- **自定义分图**：按名称或类别添加变量。每个分图内显示曲线、标尺值和颜色；可改色、排序，并保存显示配置。
- **按类分组**：按线体、设备 ID 或原始槽位排查，区分「全零」和「无有效数据」。
- **日志总览与跳变**：检查连续段、快照和采样断点；查找图窗内已显示的非 PDO 信号变化，双击结果定位。
- **CSV**：按当前图窗导出已显示信号，或把所选片段／全部连续卷导出为总 CSV。

## 批量导出：不打开界面也能筛数据

从根目录运行。示例中的 `--out` 必须指向尚不存在的目录：

```powershell
.\src\log_csv_tool\start_export.cmd .\local_data\logs\Logs --mover 83 --out .\local_data\csv_exports\mover83
```

支持按动子 ID、工位 ID 和 PLC 本地时间筛选。输出 `samples.csv`（采样）、`segments.csv`（片段索引）和 `issues.csv`（诊断）。时间筛选包含 `--start`，不包含 `--end`。详见[命令行说明与字段口径](src/log_csv_tool/README.md)。

**数据边界：** 只支持已核对的 1176 字节 `ST_LogRow` 布局。分析器和导出器只读日志、不连接 PLC；缺样不插值，原始 `nMs` 不当作真实毫秒。

## 源码与维护

| 目录 | 内容 |
| --- | --- |
| [`src/log_csv_tool/`](src/log_csv_tool/) | 分析界面、解码、批量导出及测试。 |
| [`src/release_tools/`](src/release_tools/README.md) | Python 便携版构建与发布。 |
| [`src/ssh_log_downloader/`](src/ssh_log_downloader/SOURCE_README.md) | 独立 SSH/SFTP 日志下载器，可用根目录 `启动SSH日志下载器.cmd` 启动。 |
| [`docs/`](docs/) | 使用指南、字段复核和分支约定。 |

`main/python` 只维护 Python 版；C# 版在另一条分支。本机日志、配置、诊断与发布包放在 `local_data/`，不提交 Git。[查看分支与发布规则](docs/维护分支.md)。
