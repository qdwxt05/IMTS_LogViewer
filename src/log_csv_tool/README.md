# Line 4 磁驱日志：批量解码和 CSV 导出

## Windows 使用

1. 将 `decoder.py`、`export_logs.py`、`start_export.cmd` 放在一起。三者都在当前 `log_csv_tool` 目录。
2. **双击 `start_export.cmd`**：不带参数时优先读取 `local_data/logs/Logs`，否则读取 `local_data/logs/logs_old`；结果写入当前目录的 `csv_exports/run_日期_时间_微秒`，窗口会显示具体路径。
3. 可将别处的日志文件夹或一个 `rec_*.txt` / `log_*.txt` 拖到该启动器。目录仅读取直接下挂的匹配文件，不递归。

需要 Python 3.10+。启动器优先使用本机 Codex 已配置的缓存 Python，找不到才尝试 `py` 或 `python`，不需要 pip 包。不连接 PLC，不改工程、不改原始日志。每次导出单独建目录；`--out` 必须给尚不存在的路径。请先将日志复制完整，再对静态副本导出；程序发现文件在扫描与读取之间发生变化会中止，不混用不同版本的内容。

### 命令行用法（从工程目录运行）

```powershell
.\src\log_csv_tool\start_export.cmd .\local_data\logs\Logs --out .\local_data\csv_exports\全部日志
.\src\log_csv_tool\start_export.cmd .\local_data\logs\Logs --mover 83 --out .\local_data\csv_exports\动子83
.\src\log_csv_tool\start_export.cmd .\local_data\logs\Logs --station 22 --start 2026-11-25T00:40:00 --end 2026-11-25T00:45:00 --out .\local_data\csv_exports\工位22
.\src\log_csv_tool\start_export.cmd .\local_data\logs\Logs\rec_12.txt --out .\local_data\csv_exports\rec12
```

也可直接运行 `py -3 .\log_csv_tool\export_logs.py --help`。时间过滤按 PLC 本地时间整秒，包含 `--start`，不包含 `--end`。动子和工位过滤按两组线体的采样槽 ID；不代表搜索进出口 FB 中的动子或目标工位字段。多个筛选条件取交集。筛选只影响 `samples.csv`，索引显示全体输入段及各段实际导出行数。只选中零行不代表解码失败。

## 输出怎么看

| 文件 | 内容 |
|---|---|
| `samples.csv` | 每个采样一行，含来源文件与物理行号、PLC 秒时间、原始 `nMs`、`nSeq`、连续段内估算毫秒、两线体的 PDO/动子/工位、进出站、通讯和系统错误码。系统错误码另附十六进制列。 |
| `segments.csv` | 按各段起点排序，标出文件段、起止行、起止序号和实际导出行。一个文件可以分成多个段。建议先看这个小文件。 |
| `issues.csv` | 短卷、超长卷、尾部残字节、无效行、PLC 快照占位行、文件内断点、连续记录缺段或可能重置/重叠。报告缺段不等于确认 PLC 丢采样。 |

三个文件都是带 BOM 的 UTF-8 CSV。本批 40 个文件的全量 `samples.csv` 约 365 MB，建议先筛选再用 Excel 打开。导出失败或中断如果留下 `.incomplete`，同目录 CSV 尚未完整写出，不要作为正式结果使用。

### 时间轴和字段口径

- `R…` 是连续录制中互相衔接的片段，`S…` 是单独的快照段，`P…` 是无真实时间的占位段。快照不会推进连续录制时间轴。片段按起点排序，重叠原始行保留，不强行插值、去重或跨断点连线；不保证重叠段间全局逐行时间递增。
- `plc_local_time` 已是 PLC 本地秒时间，不再用电脑时区转换。`ms_raw` 保留 PLC 原值；原 PLC 代码每行加 4 ms 并封顶 `999`，不要把它当真实毫秒。`elapsed_est_ms` 在每个连续段内从 0 起算，用序号差 × 2 ms，**不是绝对壁钟时间**。
- `entry2_bAllowEnter`、`exit2_bRequestExit_raw_unreliable`、`exit2_bAllowExit` 的非 0/1 原始字节保留；`NON_BINARY_IO_VALUE` 诊断按文件和字段汇总，不截断时间序列。不把非 0/1 值当作允许或请求。其余布尔字段仍执行 0/1 校验。
- `exit*_bRequestExit_raw_unreliable` 是保留的原始字段，已分析工程中抄自 `AllowExit`；不能用来判定是否发请求。出口槽 0 在部分日志中存在业务数据，取实际记录；全零业务字段不证明有测量。已分析工程中两个线体的 PDO 槽 0–3 共用同一组原始地址。
- `line0_station0_nStationID` 的 `station0` 是记录槽，不代表工位 ID；工位应看 `nStationID` 列。动子同理，应看 `nMoverId`，ID 不大于 0 的槽不代表有效动子。位置与 PDO 输出原始工程数值，不自行换算。
- 只支持已核对的 **1176 字节 Line 4 `ST_LogRow`**。检查时间头（正常行要求 PLC 日期不早于 2000-01-01）、进出口 ID 非负以及严格 BOOL 字段。进出口 ID 不是布局签名，可改号或重复。异常行不导出，只在诊断表留位置；超过 7500 个完整记录的文件不按本布局解读。同尺寸且这些特征相同的其它工程无法仅凭文件可靠识别，布局变更须重新核对结构。已用现场 `rec_*.txt` 和 `log_*.txt` 验证。
