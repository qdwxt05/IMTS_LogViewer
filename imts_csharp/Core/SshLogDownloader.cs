using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Imts;

public sealed record SshEndpoint(string User, string Host, int Port) {
    public string HostAndPort => Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
    public string Display => $"{User}@{HostAndPort}";
}

public sealed record SshDownloadConfig(
    SshEndpoint Endpoint,
    string RemoteRoot,
    string LocalRoot,
    string PinPath,
    int ThreadCount);

public sealed record LogsRootResolution(string Path, bool FellBack, string? Notice);

public sealed record SshDownloadSnapshot(
    long TotalBytes,
    int TotalFiles,
    long DownloadedBytes,
    long TrafficBytes,
    int OkFiles,
    int FailedFiles,
    bool Planned) {
    public double Percent {
        get {
            if (!Planned) return 0d;
            if (TotalFiles == 0) return 100d;
            if (OkFiles == TotalFiles) return 100d;
            if (TotalBytes > 0) return Math.Min(99.9d, 100d * DownloadedBytes / TotalBytes);
            return 100d * OkFiles / TotalFiles;
        }
    }
}

public sealed record SshTransferEvent(
    string Kind, // "phase", "queued", "file", "issue", "skip"
    int Index = -1,
    string Name = "",
    long Size = 0,
    string State = "",
    string Detail = "");

public sealed record SshDownloadSummary(
    string BatchDirectory,
    SshDownloadSnapshot Snapshot,
    int ScanIssues,
    bool Cancelled,
    string? ErrorMessage);

public sealed class SshHostKeyException(string message) : Exception(message);

public sealed class SshDownloadProgress {
    readonly object gate = new();
    long totalBytes, downloadedBytes, trafficBytes;
    int totalFiles, okFiles, failedFiles;
    bool planned;
    readonly Dictionary<int, long> active = [];

    public void Plan(long total, int files) {
        lock (gate) {
            totalBytes = total;
            totalFiles = files;
            planned = true;
        }
    }

    public void Add(int index, long count) {
        if (count <= 0) return;
        lock (gate) {
            active[index] = active.GetValueOrDefault(index) + count;
            downloadedBytes += count;
            trafficBytes += count;
        }
    }

    public void End(int index, bool ok, bool countAsFailure = true) {
        lock (gate) {
            long bytes = active.TryGetValue(index, out long prev) ? prev : 0;
            active.Remove(index);
            if (ok) okFiles++;
            else {
                downloadedBytes = Math.Max(0, downloadedBytes - bytes);
                if (countAsFailure) failedFiles++;
            }
        }
    }

    public SshDownloadSnapshot Snapshot() {
        lock (gate) {
            return new(totalBytes, totalFiles, downloadedBytes, trafficBytes, okFiles, failedFiles, planned);
        }
    }
}

public sealed record LocalLogFileItem(
    string Name,
    string FullPath,
    string Kind,
    long SizeBytes,
    DateTime LastWriteTime);

public sealed record LocalLogFolderItem(
    string Name,
    string FullPath,
    int FileCount,
    long TotalBytes,
    DateTime LastWriteTime,
    LocalLogFileItem[] Files);

public sealed record LocalLogsSnapshot(
    string RootPath,
    LocalLogFolderItem[] Folders,
    LocalLogFileItem[] StandaloneFiles);

public static class SshLogService {
    public const string DefaultUser = "sinsegye";
    public const string DefaultHost = "192.168.250.150";
    public const int DefaultPort = 2224;
    public const string DefaultEndpointText = "sinsegye@192.168.250.150:2224";
    public const string DefaultRemoteRoot = "/opt/SinsegyeRTE/PlcLogic/Log/";
    public const int DefaultThreads = 4;

    const string EndpointFormatHint = "请输入用户名@主机:端口，例如 sinsegye@192.168.250.150:2224";
    static readonly Regex DnsLabel = new(@"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.CultureInvariant);
    static readonly Regex InvalidPathChars = new(@"[<>:""/\\|?*\x00-\x1f\x7f]", RegexOptions.CultureInvariant);
    static readonly HashSet<string> ReservedNames = BuildReservedNames();

    static HashSet<string> BuildReservedNames() {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" };
        foreach (string prefix in new[] { "COM", "LPT" })
            foreach (char digit in "0123456789¹²³")
                set.Add(prefix + digit);
        return set;
    }

    public static SshEndpoint ParseEndpoint(string? text) {
        string raw = (text ?? "").Trim();
        int at = raw.LastIndexOf('@');
        if (at <= 0 || at >= raw.Length - 1)
            throw new ArgumentException(EndpointFormatHint);
        string user = raw[..at];
        if (string.IsNullOrEmpty(user) || user.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new ArgumentException(EndpointFormatHint);

        string endpoint = raw[(at + 1)..];
        string host, portText;
        if (endpoint.StartsWith('[')) {
            var m = Regex.Match(endpoint, @"^\[([^\[\]]+)\]:([0-9]{1,5})$", RegexOptions.CultureInvariant);
            if (!m.Success) throw new ArgumentException(EndpointFormatHint);
            string rawHost = m.Groups[1].Value;
            portText = m.Groups[2].Value;
            if (rawHost.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
                !IPAddress.TryParse(rawHost, out var ip6) || ip6.AddressFamily != AddressFamily.InterNetworkV6)
                throw new ArgumentException("IPv6 地址不合法");
            host = ip6.ToString();
        } else {
            int colon = endpoint.LastIndexOf(':');
            if (colon <= 0 || colon >= endpoint.Length - 1)
                throw new ArgumentException(EndpointFormatHint);
            host = endpoint[..colon];
            portText = endpoint[(colon + 1)..];
            if (host.Contains(':')) throw new ArgumentException(EndpointFormatHint);
            try {
                host = new IdnMapping().GetAscii(host).ToLowerInvariant();
            } catch (ArgumentException) {
                throw new ArgumentException("SSH 主机名不合法");
            }
            string trimmed = host.EndsWith('.') ? host[..^1] : host;
            if (trimmed.Length == 0 || trimmed.Length > 253 ||
                trimmed.Split('.').Any(label => !DnsLabel.IsMatch(label)))
                throw new ArgumentException("SSH 主机名不合法");
            if (Regex.IsMatch(host, @"^[0-9.]+$", RegexOptions.CultureInvariant) && host.Contains('.')) {
                if (!IPAddress.TryParse(host, out var ip4) || ip4.AddressFamily != AddressFamily.InterNetwork)
                    throw new ArgumentException("IPv4 地址不合法");
                host = ip4.ToString();
            }
        }

        if (!Regex.IsMatch(portText, @"^[0-9]{1,5}$", RegexOptions.CultureInvariant) ||
            !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
            port is < 1 or > 65535)
            throw new ArgumentException("SSH 端口必须是 1–65535 的数字");

        return new(user, host, port);
    }

    public static string ValidateRemoteRoot(string? text) {
        string remote = (text ?? "").Trim();
        if (!remote.StartsWith('/') || remote.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new ArgumentException("远程目录必须是以 / 开头的绝对路径");
        if (remote.Split('/').Any(part => part is "." or ".."))
            throw new ArgumentException("请填写完整的远程目录，路径中不要用 . 或 ..");
        return remote;
    }

    public static string SafeComponent(string name) {
        if (string.IsNullOrEmpty(name) ||
            InvalidPathChars.IsMatch(name) ||
            name.EndsWith('.') || name.EndsWith(' ') ||
            name.Any(char.IsSurrogate) ||
            Encoding.Unicode.GetByteCount(name) > 510)
            throw new ArgumentException($"Windows 不支持或不安全的文件名：{name}");
        string stem = name.Split('.')[0].TrimEnd(' ');
        if (ReservedNames.Contains(stem))
            throw new ArgumentException($"Windows 不支持或不安全的文件名：{name}");
        return name;
    }

    public static string NormalizeLocalDirectory(string? text, string anchorDirectory) {
        string value = (text ?? "").Trim();
        if (value.Length >= 2 && value.StartsWith('"') && value.EndsWith('"'))
            value = value[1..^1].Trim();
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("请输入或选择下载目录");
        value = Environment.ExpandEnvironmentVariables(value);
        string slashNorm = value.Replace('/', '\\');
        if (slashNorm.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            slashNorm.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new ArgumentException("Windows 设备路径不能用作下载目录");
        if (value == "~" || value.StartsWith("~\\", StringComparison.Ordinal) || value.StartsWith("~/", StringComparison.Ordinal)) {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            value = value.Length == 1 ? home : Path.Combine(home, value[2..]);
        }
        bool isRooted = Path.IsPathRooted(value);
        bool isFullyQualified = Path.IsPathFullyQualified(value);
        if (isRooted && !isFullyQualified)
            throw new ArgumentException("请输入完整路径，或相对于程序目录的路径");

        string full;
        try {
            full = Path.GetFullPath(isFullyQualified ? value : Path.Combine(anchorDirectory, value));
        } catch (Exception ex) {
            throw new ArgumentException($"下载目录不合法：{ex.Message}");
        }

        string? root = Path.GetPathRoot(full);
        string remainder = root is not null && full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            ? full[root.Length..] : full;
        foreach (string part in remainder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            SafeComponent(part);
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static LogsRootResolution ResolveDefaultLogsDirectory(string appBaseDirectory, Func<string, bool>? probeWritable = null) {
        probeWritable ??= TryEnsureWritableDirectory;
        string primary = Path.GetFullPath(Path.Combine(appBaseDirectory, "Logs"));
        if (probeWritable(primary))
            return new(primary, false, null);

        string docs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "IMTS_LogViewer", "Logs");
        string localApp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IMTS_LogViewer", "Logs");
        string temp = Path.Combine(Path.GetTempPath(), "IMTS_LogViewer", "Logs");

        foreach (string candidate in new[] { docs, localApp, temp }) {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            string full = Path.GetFullPath(candidate);
            if (probeWritable(full)) {
                return new(full, true, $"安装目录 {primary} 无写入权限，已自动切换至 {full}（可点击「浏览…」自定义）");
            }
        }
        return new(primary, true, $"安装目录 {primary} 无写入权限，请点击「浏览…」选择可写下载目录。");
    }

    public static bool TryEnsureWritableDirectory(string directory) {
        try {
            Directory.CreateDirectory(directory);
            return UpdateService.CanWriteInstallDirectory(directory);
        } catch (Exception) {
            return false;
        }
    }

    public static string ResolvePinPath(string activeLogsDir, SshEndpoint endpoint, Func<string, bool>? probeWritable = null) {
        probeWritable ??= TryEnsureWritableDirectory;
        string fileName = endpoint.Host == DefaultHost && endpoint.Port == DefaultPort
            ? $"{DefaultHost}_{DefaultPort}.fingerprint"
            : $"ssh-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{endpoint.Host}\0{endpoint.Port}"))).ToLowerInvariant()}.fingerprint";

        string[] candidates = [
            Path.Combine(activeLogsDir, ".ssh-pins"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IMTS_LogViewer", "ssh-pins"),
            Path.Combine(Path.GetTempPath(), "IMTS_LogViewer", "ssh-pins")
        ];
        foreach (string dir in candidates) {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            if (File.Exists(Path.Combine(dir, fileName))) return Path.Combine(dir, fileName);
        }
        foreach (string dir in candidates) {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            if (probeWritable(dir)) return Path.Combine(dir, fileName);
        }
        return Path.Combine(candidates[0], fileName);
    }

    public static string FormatFingerprint(byte[] hostKeyBytes) =>
        "SHA256:" + Convert.ToBase64String(SHA256.HashData(hostKeyBytes)).TrimEnd('=');

    public static void VerifyHostKey(string pinPath, string fingerprint, Func<string, bool> confirmTrust) {
        static void RequireMatch(string saved, string server) {
            byte[] a = Encoding.UTF8.GetBytes(saved);
            byte[] b = Encoding.ASCII.GetBytes(server);
            if (a.Length != b.Length || !CryptographicOperations.FixedTimeEquals(a, b))
                throw new SshHostKeyException($"SSH 指纹与已保存记录不同，已拒绝连接。\n已保存：{saved}\n服务器：{server}");
        }

        if (File.Exists(pinPath)) {
            RequireMatch(File.ReadAllText(pinPath, Encoding.ASCII).Trim(), fingerprint);
            return;
        }

        if (!confirmTrust(fingerprint))
            throw new SshHostKeyException("未信任 SSH 指纹，未发送密码。");

        string? parent = Path.GetDirectoryName(pinPath);
        if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
        try {
            using var fs = new FileStream(pinPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            byte[] data = Encoding.ASCII.GetBytes(fingerprint + "\n");
            fs.Write(data, 0, data.Length);
        } catch (IOException) when (File.Exists(pinPath)) {
            RequireMatch(File.ReadAllText(pinPath, Encoding.ASCII).Trim(), fingerprint);
        }
    }

    static void EnsureNotReparsePoint(string path) {
        if (!File.Exists(path) && !Directory.Exists(path)) return;
        var attr = File.GetAttributes(path);
        if ((attr & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"拒绝写入本地链接或联接点：{path}");
    }

    public static string ReserveBatchDirectory(string logsRoot, DateTime startedAt, string? suffix = null) {
        string stamp = startedAt.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
        string cleanSuffix = (suffix ?? "").Trim();
        if (cleanSuffix.Length > 0) {
            SafeComponent(cleanSuffix);
            stamp = $"{stamp}_{cleanSuffix}";
        }
        SafeComponent(stamp + "_02");

        EnsureNotReparsePoint(logsRoot);
        Directory.CreateDirectory(logsRoot);
        EnsureNotReparsePoint(logsRoot);

        for (int n = 1; ; n++) {
            string name = n == 1 ? stamp : $"{stamp}_{n:D2}";
            string dest = Path.Combine(logsRoot, SafeComponent(name));
            if (Directory.Exists(dest) || File.Exists(dest)) continue;
            Directory.CreateDirectory(dest);
            return dest;
        }
    }

    public static string NormalizeExplorerPath(string targetPath) {
        string full = Path.GetFullPath(targetPath);
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            return full;
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static string BuildExplorerArguments(string targetPath, bool selectItem) {
        string clean = NormalizeExplorerPath(targetPath);
        return selectItem ? $"/select,\"{clean}\"" : $"\"{clean}\"";
    }

    public static string HumanBytes(double value) {
        double size = Math.Max(0d, value);
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        int i = 0;
        while (size >= 1024d && i < units.Length - 1) { size /= 1024d; i++; }
        return i == 0 ? $"{size:F0} {units[i]}" : $"{size:F1} {units[i]}";
    }

    public static string ExplainException(Exception exc, string user) => exc switch {
        SshHostKeyException hk => hk.Message,
        SshAuthenticationException => $"SSH 密码验证失败。请核对密码和 {user} 账户权限。",
        TimeoutException => "连接或读取超时。请检查网络和服务器的 SSH/SFTP 服务。",
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => "服务器拒绝连接。请检查填写的端口是否启用了 SSH。",
        SocketException { SocketErrorCode: SocketError.TimedOut } => "连接或读取超时。请检查网络和服务器的 SSH/SFTP 服务。",
        SocketException { SocketErrorCode: SocketError.HostNotFound } => "找不到 SSH 主机地址，请检查 IP 或主机名。",
        OperationCanceledException => "下载已取消。",
        _ => string.IsNullOrWhiteSpace(exc.Message) ? exc.GetType().Name : exc.Message
    };

    sealed record RemoteJob(string[] RelParts, string RemotePath, long Size) {
        public string DisplayPath => string.Join("/", RelParts);
    }

    static SftpClient CreateSftpClient(SshDownloadConfig config, string password, Func<string, bool> confirmTrust, out Func<SshHostKeyException?> getHostKeyError) {
        SshHostKeyException? captured = null;
        var auth = new PasswordAuthenticationMethod(config.Endpoint.User, password);
        var conn = new ConnectionInfo(config.Endpoint.Host, config.Endpoint.Port, config.Endpoint.User, auth) {
            Timeout = TimeSpan.FromSeconds(12)
        };
        var client = new SftpClient(conn) {
            KeepAliveInterval = TimeSpan.FromSeconds(20),
            OperationTimeout = TimeSpan.FromSeconds(30),
            BufferSize = 64 * 1024
        };
        client.HostKeyReceived += (_, e) => {
            try {
                string fp = FormatFingerprint(e.HostKey);
                VerifyHostKey(config.PinPath, fp, confirmTrust);
                e.CanTrust = true;
            } catch (SshHostKeyException ex) {
                captured = ex;
                e.CanTrust = false;
            } catch (Exception ex) {
                captured = new SshHostKeyException($"核验 SSH 主机指纹失败：{ex.Message}");
                e.CanTrust = false;
            }
        };
        getHostKeyError = () => captured;
        return client;
    }

    static void ConnectWithCancellation(SftpClient client, Func<SshHostKeyException?> getHostKeyError, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        using var reg = token.Register(() => { try { client.Disconnect(); } catch { } });
        try {
            client.Connect();
        } catch (Exception) when (getHostKeyError() is { } hk) {
            throw hk;
        } catch (Exception) when (token.IsCancellationRequested) {
            throw new OperationCanceledException(token);
        }
        if (getHostKeyError() is { } err) throw err;
        token.ThrowIfCancellationRequested();
    }

    static (List<RemoteJob> Jobs, List<string[]> Dirs, int Issues) ScanRemote(
        SftpClient sftp, string remoteRoot, CancellationToken token, Action<SshTransferEvent> notify) {
        string normalizedRoot = remoteRoot == "/" ? "/" : remoteRoot.TrimEnd('/');
        var pending = new Queue<(string[] Rel, string Remote)>();
        pending.Enqueue(([], normalizedRoot));

        List<RemoteJob> jobs = [];
        List<string[]> dirs = [];
        int issues = 0;

        while (pending.Count > 0) {
            token.ThrowIfCancellationRequested();
            var (rel, remote) = pending.Dequeue();
            ISftpFile[] entries;
            try {
                var attr = sftp.GetAttributes(remote);
                if (!attr.IsDirectory || attr.IsSymbolicLink)
                    throw new IOException($"远程路径不是普通目录或已变为链接：{remote}");
                entries = sftp.ListDirectory(remote).OrderBy(x => x.Name, StringComparer.Ordinal).ToArray();
            } catch (Exception ex) when (!token.IsCancellationRequested) {
                if (rel.Length == 0)
                    throw new IOException($"无法列出远程日志目录：{remote}（{ex.Message}）", ex);
                issues++;
                notify(new("issue", Name: string.Join("/", rel), State: "失败", Detail: $"无法列出目录：{ex.Message}"));
                continue;
            }

            dirs.Add(rel);
            var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries) {
                token.ThrowIfCancellationRequested();
                string name = entry.Name;
                if (name is "." or "..") continue;
                string relDisplay = rel.Length == 0 ? name : string.Join("/", rel) + "/" + name;

                if (entry.IsSymbolicLink || (!entry.IsDirectory && !entry.IsRegularFile)) {
                    notify(new("skip", Name: relDisplay, State: "已跳过", Detail: "跳过链接或非普通文件"));
                    continue;
                }
                try {
                    SafeComponent(name);
                    if (!occupied.Add(name))
                        throw new ArgumentException("与同目录文件名冲突（Windows 不区分大小写）");
                    if (entry.IsRegularFile && entry.Length < 0)
                        throw new ArgumentException("服务器未提供有效文件大小");
                } catch (Exception ex) {
                    issues++;
                    notify(new("issue", Name: relDisplay, State: "失败", Detail: ex.Message));
                    continue;
                }

                string[] parts = [.. rel, name];
                string childRemote = remote == "/" ? "/" + name : remote + "/" + name;
                if (entry.IsDirectory) pending.Enqueue((parts, childRemote));
                else jobs.Add(new(parts, childRemote, entry.Length));
            }
        }
        return (jobs, dirs, issues);
    }

    static string EnsureLocalSubdirectory(string localRoot, string[] relParts) {
        string current = localRoot;
        EnsureNotReparsePoint(current);
        Directory.CreateDirectory(current);
        foreach (string part in relParts) {
            current = Path.Combine(current, SafeComponent(part));
            EnsureNotReparsePoint(current);
            if (File.Exists(current)) throw new IOException($"本地路径类型冲突：{current}");
            Directory.CreateDirectory(current);
        }
        return current;
    }

    static void CopyRemoteFile(SftpClient sftp, string localRoot, RemoteJob job, CancellationToken token, Action<long> countBytes) {
        token.ThrowIfCancellationRequested();
        string dir = EnsureLocalSubdirectory(localRoot, job.RelParts[..^1]);
        string target = Path.Combine(dir, SafeComponent(job.RelParts[^1]));
        EnsureNotReparsePoint(target);
        if (Directory.Exists(target)) throw new IOException($"本地路径类型冲突：{target}");

        var attr = sftp.GetAttributes(job.RemotePath);
        if (!attr.IsRegularFile || attr.IsSymbolicLink)
            throw new IOException("远程条目已不是普通文件");

        string tempPath = Path.Combine(dir, $".sftp-{Guid.NewGuid():N}.part");
        try {
            using (var remoteStream = sftp.OpenRead(job.RemotePath))
            using (var localStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024)) {
                byte[] buffer = new byte[64 * 1024];
                long remaining = job.Size;
                while (remaining > 0) {
                    token.ThrowIfCancellationRequested();
                    int toRead = (int)Math.Min(buffer.Length, remaining);
                    int read = remoteStream.Read(buffer, 0, toRead);
                    if (read <= 0)
                        throw new IOException("远程文件已缩短或轮转，未替换本地文件；请重试");
                    localStream.Write(buffer, 0, read);
                    countBytes(read);
                    remaining -= read;
                }
                localStream.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            EnsureNotReparsePoint(target);
            File.Move(tempPath, target, overwrite: true);
            tempPath = "";
        } finally {
            if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath)) {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    public static Task<SshDownloadSummary> RunDownloadAsync(
        SshDownloadConfig config,
        string password,
        SshDownloadProgress progress,
        Action<SshTransferEvent> notify,
        Func<string, bool> confirmTrust,
        CancellationToken token) =>
        Task.Run(() => RunDownloadCore(config, password, progress, notify, confirmTrust, token), CancellationToken.None);

    static SshDownloadSummary RunDownloadCore(
        SshDownloadConfig config,
        string password,
        SshDownloadProgress progress,
        Action<SshTransferEvent> notify,
        Func<string, bool> confirmTrust,
        CancellationToken token) {
        List<SftpClient> clients = [];
        int scanIssues = 0;
        try {
            token.ThrowIfCancellationRequested();
            notify(new("phase", Detail: "正在连接 SSH…"));
            var primary = CreateSftpClient(config, password, confirmTrust, out var getPrimaryErr);
            clients.Add(primary);
            ConnectWithCancellation(primary, getPrimaryErr, token);

            notify(new("phase", Detail: "正在扫描远程目录…"));
            var (jobs, dirs, issues) = ScanRemote(primary, config.RemoteRoot, token, notify);
            scanIssues = issues;
            progress.Plan(jobs.Sum(j => j.Size), jobs.Count);
            for (int i = 0; i < jobs.Count; i++) {
                token.ThrowIfCancellationRequested();
                notify(new("queued", Index: i, Name: jobs[i].DisplayPath, Size: jobs[i].Size, State: "等待"));
            }

            foreach (var rel in dirs) {
                token.ThrowIfCancellationRequested();
                try {
                    EnsureLocalSubdirectory(config.LocalRoot, rel);
                } catch (Exception ex) {
                    if (rel.Length == 0) throw;
                    scanIssues++;
                    notify(new("issue", Name: string.Join("/", rel), State: "失败", Detail: ex.Message));
                }
            }

            if (jobs.Count == 0)
                return new(config.LocalRoot, progress.Snapshot(), scanIssues, false, null);

            int requested = Math.Clamp(config.ThreadCount, 1, 8);
            requested = Math.Min(requested, jobs.Count);
            for (int w = 1; w < requested; w++) {
                token.ThrowIfCancellationRequested();
                SftpClient? extra = null;
                try {
                    // Primary already pinned the host key; secondary workers reject any changed key without prompting again.
                    extra = CreateSftpClient(config, password, _ => false, out var getExtraErr);
                    ConnectWithCancellation(extra, getExtraErr, token);
                    clients.Add(extra);
                } catch (SshHostKeyException) {
                    extra?.Dispose();
                    throw;
                } catch (OperationCanceledException) {
                    extra?.Dispose();
                    throw;
                } catch (Exception) {
                    extra?.Dispose();
                    if (!primary.IsConnected) throw;
                    break;
                }
            }

            int actual = clients.Count;
            string note = actual < requested ? "；服务器未开放更多 SFTP 通道" : "";
            notify(new("phase", Detail: $"正在下载 · {actual} 线程{note}"));

            var queue = new ConcurrentQueue<(int Index, RemoteJob Job)>();
            for (int i = 0; i < jobs.Count; i++) queue.Enqueue((i, jobs[i]));

            var workers = clients.Select((client, slot) => Task.Run(() => {
                using var cancelReg = token.Register(() => { try { client.Disconnect(); } catch { } });
                while (!token.IsCancellationRequested && queue.TryDequeue(out var item)) {
                    notify(new("file", Index: item.Index, State: "下载中", Detail: $"通道 #{slot + 1} · 并发读取中…"));
                    try {
                        CopyRemoteFile(client, config.LocalRoot, item.Job, token, n => progress.Add(item.Index, n));
                        progress.End(item.Index, ok: true);
                        notify(new("file", Index: item.Index, State: "完成", Detail: "已写入并校验完整字节"));
                    } catch (Exception ex) {
                        bool cancelled = ex is OperationCanceledException || token.IsCancellationRequested;
                        progress.End(item.Index, ok: false, countAsFailure: !cancelled);
                        notify(new("file", Index: item.Index,
                            State: cancelled ? "已取消" : "失败",
                            Detail: cancelled ? "" : ExplainException(ex, config.Endpoint.User)));
                        if (cancelled) return;
                    }
                }
            }, CancellationToken.None)).ToArray();

            Task.WaitAll(workers);
            token.ThrowIfCancellationRequested();
            return new(config.LocalRoot, progress.Snapshot(), scanIssues, false, null);
        } catch (OperationCanceledException) {
            return new(config.LocalRoot, progress.Snapshot(), scanIssues, true, null);
        } catch (Exception) when (token.IsCancellationRequested) {
            return new(config.LocalRoot, progress.Snapshot(), scanIssues, true, null);
        } catch (Exception ex) {
            return new(config.LocalRoot, progress.Snapshot(), scanIssues, false, ExplainException(ex, config.Endpoint.User));
        } finally {
            foreach (var c in clients) {
                try { if (c.IsConnected) c.Disconnect(); } catch { }
                try { c.Dispose(); } catch { }
            }
        }
    }
}

public static class LocalLogsScanner {
    static readonly Regex LogNamePattern = new(@"^(rec|log)_.*\.txt$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsLogFileName(string name) => LogNamePattern.IsMatch(name);

    public static string ClassifyFile(string name, bool standalone) {
        bool snapshot = name.StartsWith("log_", StringComparison.OrdinalIgnoreCase);
        return standalone ? (snapshot ? "独立快照" : "独立日志") : (snapshot ? "快照" : "连续卷");
    }

    public static LocalLogsSnapshot Scan(string logsRoot) {
        if (string.IsNullOrWhiteSpace(logsRoot) || !Directory.Exists(logsRoot))
            return new(logsRoot, [], []);

        List<LocalLogFolderItem> folders = [];
        List<LocalLogFileItem> standalone = [];

        try {
            foreach (var dir in new DirectoryInfo(logsRoot).EnumerateDirectories()) {
                if (dir.Name.StartsWith('.')) continue;
                var files = CollectLogFiles(dir);
                if (files.Length == 0 && !dir.EnumerateFileSystemInfos().Any()) continue;
                long total = files.Sum(f => f.SizeBytes);
                DateTime latest = files.Length > 0
                    ? files.Max(f => f.LastWriteTime)
                    : dir.LastWriteTime;
                if (dir.LastWriteTime > latest) latest = dir.LastWriteTime;
                folders.Add(new(dir.Name, dir.FullName, files.Length, total, latest, files));
            }

            foreach (var file in new DirectoryInfo(logsRoot).EnumerateFiles("*.txt")) {
                if (!IsLogFileName(file.Name)) continue;
                standalone.Add(new(file.Name, file.FullName, ClassifyFile(file.Name, standalone: true), file.Length, file.LastWriteTime));
            }
        } catch (Exception) {
            // Gracefully return partial scan on restricted subdirectories.
        }

        return new(
            logsRoot,
            folders.OrderByDescending(f => f.LastWriteTime).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
            standalone.OrderByDescending(f => f.LastWriteTime).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    static LocalLogFileItem[] CollectLogFiles(DirectoryInfo root) {
        List<LocalLogFileItem> found = [];
        void Walk(DirectoryInfo current, int depth) {
            try {
                foreach (var file in current.EnumerateFiles("*.txt")) {
                    if (!IsLogFileName(file.Name)) continue;
                    string rel = Path.GetRelativePath(root.FullName, file.FullName).Replace('\\', '/');
                    found.Add(new(rel, file.FullName, ClassifyFile(file.Name, standalone: false), file.Length, file.LastWriteTime));
                }
                if (depth < 2) {
                    foreach (var sub in current.EnumerateDirectories()) {
                        if (sub.Name.StartsWith('.')) continue;
                        Walk(sub, depth + 1);
                    }
                }
            } catch (Exception) { }
        }
        Walk(root, 0);
        return found
            .OrderBy(f => f.Name.StartsWith("log_", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(f => ExtractOrderNumber(f.Name))
            .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    static long ExtractOrderNumber(string name) {
        var m = Regex.Match(Path.GetFileName(name), @"_(\d+)", RegexOptions.CultureInvariant);
        return m.Success && long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long n) ? n : long.MaxValue;
    }
}
