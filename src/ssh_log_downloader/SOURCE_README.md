# SSH 日志下载器：源码与构建说明

本程序是 IMTS 日志链的独立第一步：先下载控制器日志，再用任一分析器打开。源码位于 `src/ssh_log_downloader/`，不依赖 `src/log_csv_tool/` 或 C# 分析器。

## 目录

| 路径 | 内容 |
| --- | --- |
| `app.py`、`downloader.py` | 程序源码。 |
| `tests/` | 下载安全、SFTP、界面和目录命名测试。 |
| `build_runtime.py`、`Launcher.cs` | Windows 单 EXE 构建输入。 |
| `thirdparty/` | 第三方许可及 Paramiko 源码。 |
| `local_data/downloader/` | 本机的 EXE、运行时和日志；不提交 Git。 |

- `app.py`：Tkinter 界面、可编辑的 SSH 地址和远程目录、可选择的下载上级目录，以及含可选后缀的批次目录。
- `downloader.py`：SSH 主机密钥验证、目录扫描、多通道下载、进度与取消。
- `Launcher.cs`：Windows 单 EXE 启动器，释放内置运行时到临时目录，退出清理。
- `build_runtime.py`：构造内置运行时压缩包。
- `thirdparty/`：打包的第三方许可和 Paramiko 对应源代码。

## 在 Windows x64 构建

使用带 Tcl/Tk 和 `pythonw.exe` 的完整 Python 3.12 安装，不用 embeddable ZIP。

```powershell
cd src\ssh_log_downloader
py -3.12 -m venv ..\..\local_data\venv-ssh
..\..\local_data\venv-ssh\Scripts\python.exe -m pip install -r requirements.txt
..\..\local_data\venv-ssh\Scripts\python.exe -m unittest discover -s tests -v
..\..\local_data\venv-ssh\Scripts\python.exe build_runtime.py
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /target:winexe /platform:x64 /optimize+ /reference:System.Windows.Forms.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll /resource:Runtime.zip,Runtime.zip /out:..\..\local_data\downloader\SSHLogDownloader.exe Launcher.cs
```

若要使用替换后的第三方库，安装该版本后重建即可；本发行版已附未修改的 Paramiko Python 模块和许可。也可从源码直接运行 `python app.py`；未设置 `SINSEGYE_LOG_DOWNLOADER_LOGS` 时，默认下载目录为 `app.py` 同级 `Logs`。打包后的启动器默认写入 EXE 同级 `Logs`，也可通过该环境变量指定。每批创建 `YYYY-MM-DD_HH-mm-ss` 下级目录；填写后缀时加 `_后缀`。

本地测试只访问 `127.0.0.1`，不用设备密码。程序不会保存 SSH 密码。

## 下载和使用

Windows x64 便携版见 [GitHub Releases：SSH 日志下载器](https://github.com/wangzong233/IMTS_LogViewer/releases/tag/ssh-log-downloader)。运行方法见 [使用说明](使用说明.txt)。这是两条维护分支共用的独立工具，不依赖 Python 或 C# 日志分析器。EXE、构建产物、下载的日志和本机主机指纹不提交到 Git。
