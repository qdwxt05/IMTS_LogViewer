# Windows 发布工具

面向 Windows x64。`historical_sources.zip` 只保存旧版的 Python 源文件，不含日志和工程。`batch_gui.py` 为初版批量解码器提供无控制台的导出窗口。当前正式版直接使用 `src/log_csv_tool` 下的源码。

构建需要装有 Tcl/Tk 的 Windows x64 CPython 3.12 和 .NET Framework 的 C# 编译器。不需要 pip 包。在工程根目录执行：

```powershell
python .\src\release_tools\build_windows.py --out .\release-rebuild
```

默认构建二十个版本。可用 `--version 2.1.2` 只构建当前正式版，也可多次指定 `--version`。默认使用 `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`；可用 `--csc` 指定编译器。构建程序拒绝覆盖已有版本目录。中间产物生成于临时目录。默认发布根目录为 `local_data/releases/Python/`。本机版本目录 `Vx.y.z/` 与外发 ZIP 均在便携 EXE 同级路径强制附带非空 `更新日志.md`，缺失、为空或放错路径时中止打包。

本机更新请指定要发布的版本，例如 `python .\src\release_tools\build_windows.py --version 2.1.2`（版本目录不得已存在）。构建产物写入本机标准目录后，自动刷新根目录两个快捷方式；使用 `--out` 指向其他目录只生成构建产物，不改快捷方式。手动放置新版后可运行 `.\tools\Update-LocalShortcuts.ps1`。

每个 EXE 内置 Python、Tcl/Tk、图标和对应版本的源码。Windows GUI 启动器通过 `pythonw.exe` 启动界面，不创建控制台；每次启动解包到独立的系统临时目录，正常退出后清理，不在日志目录安装文件。Windows 自带的 .NET Framework 支持启动器。未把任何第三方 Python 包复制到发布文件中。

回归测试（从根目录运行）：

```powershell
$env:PYTHONPATH = 'src/log_csv_tool/tests'
python -m unittest discover -s src/release_tools/tests -v
python -m unittest discover -s src/log_csv_tool/tests -v
```

GitHub 发版前在[累计更新日志](更新日志.md)新增唯一非空的 `## Vx.y.z` 章节。Release 正文显示上一个 Python 正式 Release 之后到本次为止的每版改动，不额外上传累计日志附件。
