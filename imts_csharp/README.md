# IMTS 磁驱日志分析器 · C# 完整版

[软件使用说明](使用说明.md) ｜ [逐版更新日志](更新日志.md)

## 开始使用

1. 完整解压 Windows x64 多文件包 `IMTS_LogViewer.zip`，双击 `IMTS.LogWorkbench.exe`。不要只复制 EXE；无需单独安装 .NET 或 Python。软件启动后后台静默检查 GitHub 最新 Release（直连受阻或下载持续低速 `< 150 KB/s` 时自动按序切换 `gh.dpik.top`、`gh-proxy.com`、`hk.gh-proxy.com`、`edgeone.gh-proxy.com` 加速站并校验 SHA-256；下载中也可随时点击「切换下一线路」手动换源），一键覆盖重启保留本机配置。
2. 打开或拖入单个控制器的日志目录，或打开单个 `rec_编号.txt` / `log_编号.txt`（默认定位到 `安装目录\Logs`）。也可直接在顶部「SSH 下载」页签输入密码多线程只读 SFTP 拉取控制器日志到 `Logs\`，并在下方「本地 Logs 目录」直接展开或一键打开分析。数据源可选全部连续段、某个连续段、单卷或单独快照；按 `nSeq` 和 PLC 时间判断是否连续，跨断档不连线。
3. 「趋势与快照」是手动分图：先选目标图。双击变量添加单条，或 Ctrl / Shift 多选后点「添加所选」。「添加筛选结果」包括滚动区域外的匹配项；「添加整类」忽略搜索，选「全部分类」时不可用。同图不重复添加。
   - 两页均显示原始变量名。固定槽用完整字段标识，如 `line0_pdo00`；动子按线体归入「线体0-动子数据」「线体1-动子数据」，工位、入口、出口分别归入「工位」「入口」「出口」，选中后均按实际设备编号折叠显示，支持单设备 `+ 加入`、`全部展开／全部折叠` 与「添加全线动子／添加全部工位／入口／出口」一次性加入目标分图。
4. 在「已添加变量」里，复选框控制绘制，点击变量名称才是选中。多选后可点击「删除所选」或按 Delete。未勾选的行仍显示标尺值。分图一级取消会取消全部子项，但不移除变量；从半选点击一级会全选。
   - 拖动变量名可同图排序或跨图移动；粗线指示插入位置。放到空图或折叠图会追加，同图不重复。拖动分图标题时临时折叠所有分图，放下或按 Esc 后恢复；新顺序自动保存。
5. 滚轮以鼠标所在时间为中心缩放；左键拖普通图面或按住鼠标中键拖动均可左右平移；左键拖标尺线定位，单击图面右键或点击标尺上方 `1`/`2` 方块来回切换当前控制标尺。缩放或平移使标尺超出当前图窗时，左超边贴左边缘、右超边贴右边缘并同步显示对应边缘读数；开启工具栏「标尺停靠」后，缩放、改时间范围或平移波形时两条标尺始终固定在当前屏幕相对位置不动，下方数据读数实时随视窗更新。图内左右键移动一采样。无采样或变量不可用时显示 `—`。标尺时间、文件、物理行和 nSeq 在图上方。
   - 日期和时间分开选：日历选日期，时钟弹出时、分、秒三列，也可输入 `HH:mm:ss`。选完日期、确认滚轮时间或输入完整时间后立即生效，范围包含结束秒。开始晚于结束时，结束自动设为开始后 1 分钟（跨天时也更新日期）。缩放和平移自动刷新起止值。快照和周期未知时使用 PLC 原始秒时间定位，不改变图轴单位。
6. 「变量目录」可收起，为已添加变量和标尺值腾空间；展开恢复原高度和筛选。展开时可拖动分隔条，两列表独立滚动。信号跳变用「移到右侧／移到下侧」切换停靠，同一行可「查找跳变」或「收起跳变」，收起后点图上方的「展开跳变」恢复。收起时让出图表空间，展开后保留停靠位置、尺寸和结果；双击跳变可定位。查找跳变仅扫描图窗内已显示的非 PDO 信号，PDO 曲线、标尺和导出不受影响。分图支持改名、改色、删除、拖动排序。图面滚轮仍用于缩放；按住 Shift 滚轮或拖动右侧滚动条查看其它分图。
7. 「按类分组」不用添加变量或指定手动分图。动子按线体分为「线体0-动子数据」「线体1-动子数据」（各自只绑定本线体 `mover0..7` 槽位），连同「工位」「入口」「出口」均以实际出现的设备编号做成可折叠分组，无需二级设备下拉框即可多编号同图对比；动子默认展开第 1 个并勾选 `nCuPos`，工位／入口／出口默认展开第 1 个并勾选其全部字段，均支持分组三态勾选、「全部展开／全部折叠」、「全选／清空」及按字段一键勾选全部设备的同一字段。槽位换 ID 时不会串线；同 ID 的相同字段只列一次，同一采样有冲突值才在该字段后标槽位。全空的入口／出口零 ID 槽不生成设备，有业务值的 ID 0 保留；动子只使用正 `nMoverId`。旧配置中的原始字段与旧跨线动子键仍可读取，但不在新目录重复列出。
   - 「线体0」「线体1」按两块二进制记录区顺序命名，不代表现场 PLC 线体 ID。每条线一张表，可同时勾选 30 个 PDO 中的任意多个。每行保留原始名、采样状态和两列标尺值；不勾选只隐藏曲线。切设备保留同一数据源的图窗和标尺。图窗 CSV 和跳变查询使用当前勾选变量，PDO 不参与跳变查询。
   - 两页均可点表头选择标尺，实线是活动标尺，虚线是参照标尺。图表聚焦时按 `1` / `2` 选尺，左右键逐采样移动，`Home` 恢复全范围。`Ctrl+F` 在趋势页聚焦变量搜索，在分组页打开设备选择器；没有多个设备时打开类别选择器。
8. 「日志总览」查看片段及诊断；双击有效片段进入趋势。「总 CSV」导出选中有效片段或全部连续卷（不含快照），输出与旧版同列序的 456 列。「图窗 CSV」导出窗内原始行及已显示变量。CSV 不覆盖已有文件。
9. `IMTS_显示配置.json` 自动保存到 EXE 同目录；需要该文件夹可写。支持备份/恢复和导入 Python V2.0.0 的分图或普通模式信号配置，也会记住 SSH 地址、远程目录、自定义下载目录与线程数（绝不保存 SSH 密码）。旧版不可映射项会提示。不会保存当前日志路径、采样数据、标尺、图窗或采样周期。
10. 「SSH 下载」页签采用上下布局：上半区配置 SSH 连接参数、并发线程（1–8）并查看实时进度和文件传输队列；下半区实时浏览当前生效 `Logs` 目录下的全部日志文件夹与独立日志文件，支持筛选、展开目录查看单个 `rec_*.txt`/`log_*.txt`、双击或一键打开至「趋势与快照」。若程序位于 `C:\Program Files` 等只读目录，默认 `Logs` 自动回退至 `文档\IMTS_LogViewer\Logs` 并顶部提醒，SSH 主机指纹同步优先保存在当前可写 `Logs\.ssh-pins\`。

日志格式仅支持已核对的 1176 字节 `ST_LogRow`；诊断中的已知非 0/1 出入口字段保留原字节，不应解释为真值。独立 SSH 下载器和旧命令行批量导出器仍单独使用。

## 开发验证

开发机使用 .NET 8 SDK；Python 仅用于旧版对照。原日志样本只读。C# 分支不包含 Python 版源码；执行下方 `python` 对照命令前，在当前 PowerShell 会话准备参照源码（不必切换分支）：

```powershell
$reference = Join-Path $env:TEMP ('imts-python-reference-' + [guid]::NewGuid().ToString('N'))
$zip = "$reference.zip"
git archive --format=zip -o $zip imts-split-baseline log_csv_tool
if ($LASTEXITCODE) { throw '无法导出 Python V2.0.0 参照源码' }
Expand-Archive -LiteralPath $zip -DestinationPath $reference
$env:PYTHONPATH = $reference
```

```powershell
python -B imts_csharp/Checks/python_baseline.py "$env:TEMP/imts-baseline.tsv"
dotnet run -c Release --project imts_csharp/Checks -- "$env:TEMP/imts-baseline.tsv"
$sample = (Get-ChildItem -LiteralPath .\logs\Logs -Directory | Select-Object -First 1).FullName
dotnet run -c Release --project imts_csharp/DesktopChecks -- $sample
dotnet run -c Release --project imts_csharp/Checks -- --time-range
dotnet run -c Release --project imts_csharp/Checks -- --raw-names
dotnet run -c Release --project imts_csharp/Checks -- --dual-rulers
dotnet run -c Release --project imts_csharp/DesktopChecks -- --v2-workspace
dotnet run -c Release --project imts_csharp/DesktopChecks -- --instant-range
dotnet build -c Release imts_csharp/Checks
python -B imts_csharp/Checks/compare_total.py (Get-Command dotnet).Source (Resolve-Path imts_csharp/Checks/bin/Release/net8.0/Checks.dll).Path
dotnet run -c Release --project imts_csharp/DesktopChecks -- --perf $sample
dotnet run -c Release --project imts_csharp/DesktopChecks -- --inspection-perf $sample
dotnet run -c Release --project imts_csharp/Checks -- --trace-index
python -B imts_csharp/Checks/compare_plot_perf.py $sample
dotnet publish imts_csharp/Desktop/Desktop.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:DebugType=none -p:DebugSymbols=false -o imts_csharp/artifacts/win-x64-full
Copy-Item imts_csharp/Desktop/Start-Safe.cmd, imts_csharp/Desktop/IMTS_HostDiag.cmd -Destination imts_csharp/artifacts/win-x64-full
```

可用 `DesktopChecks --inspection-demo <日志目录> <输出 PNG> [宽度]` 渲染实际 WPF 分类页。示例需要线体1存在变化的 PDO，默认宽度为 1340 像素。

本机发布前在 `更新日志.md` 顶部追加版本记录。运行 `tools/Publish-CSharpLocal.ps1` 同时生成两个产物：

- `local_data/releases/CSharp/Vx.y.z/`：直接运行其中的 `IMTS.LogWorkbench.exe`，同目录附带 `更新日志.md` 与 `使用说明.md`，不需要另装 .NET。
- `local_data/releases/CSharp/release/IMTS_LogViewer.zip`（附 `latest-cs.json`）：ZIP 顶层目录为 `IMTS_LogViewer/`，不带版本号，并在与 `IMTS.LogWorkbench.exe` 同路径下强制附带非空 `更新日志.md` 与 `使用说明.md`。

脚本不覆盖历史版本。发布后运行检查并更新 `local_data/releases/` 下的本机发布索引。
