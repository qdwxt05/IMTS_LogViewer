# SSH 日志下载器 — 已确认设计

目标：Windows x64 单文件 GUI，固定 SSH/SFTP 地址 192.168.250.150:2224，用户名 sinsegy，运行时输入密码。递归只读下载 /opt/SinsegyeRTE/PlcLogic/Log/ 到 EXE 旁的 log 目录，保留子目录；默认 4 线程可调，进度、速度、每份文件状态、取消。启动时核对首次 SSH 密钥，拒绝不匹配；成功后原子替换，失败保留旧文件。不提供上传或远程命令。

方案：Windows EXE 而不是命令行脚本，用户无需安装运行时。用 Python/Tkinter、Paramiko 和 PyInstaller；多个独立 SFTP 通道共享经验证的 SSH 连接。文件按扫描时大小取快照前缀，若截短则报错，避免持续增长的日志无法结束。跳过远程符号链接和本地不安全路径。以本机模拟 SSH/SFTP 验证，不在真实设备上测试。
