using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Imts;

public sealed record UpdateProbeStatus(int Step, int Total, string SourceLabel, string Detail);
public sealed record UpdateDownloadProgress(
    long ReceivedBytes,
    long? TotalBytes,
    double BytesPerSecond,
    string SourceLabel,
    string Stage,
    int ChannelIndex = 1,
    int ChannelCount = 1,
    string? Note = null);

public sealed class UpdateDownloadControl : IDisposable {
    readonly object gate = new();
    CancellationTokenSource? channelCts;
    bool switchedManually;

    internal CancellationToken BeginChannel(CancellationToken outer) {
        lock (gate) {
            channelCts?.Dispose();
            switchedManually = false;
            channelCts = CancellationTokenSource.CreateLinkedTokenSource(outer);
            return channelCts.Token;
        }
    }

    internal bool WasSwitchedManually {
        get { lock (gate) return switchedManually; }
    }

    public void SwitchNext() {
        lock (gate) {
            if (channelCts is null || channelCts.IsCancellationRequested) return;
            switchedManually = true;
            try { channelCts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public void Dispose() {
        lock (gate) {
            channelCts?.Dispose();
            channelCts = null;
        }
    }
}
public sealed record UpdateInfo(
    string CurrentVersion,
    string LatestVersion,
    bool HasUpdate,
    string Tag,
    string AssetName,
    long? Size,
    string? Sha256,
    string Notes,
    string DownloadUrl,
    string? PreferredMirror,
    string SourceLabel,
    string ReleaseUrl);
public sealed record UpdateDownloadResult(string ZipPath, string Sha256, string SourceLabel, long Size);

public sealed class UpdateService : IDisposable {
    public const string Repository = "qdwxt05/IMTS_LogViewer";
    public const string TagPrefix = "CS_V";
    public const string AssetFileName = "IMTS_LogViewer.zip";
    public const string ManifestFileName = "latest-cs.json";
    public const string ApiLatestUrl = $"https://api.github.com/repos/{Repository}/releases/latest";
    public const string ManifestLatestUrl = $"https://github.com/{Repository}/releases/latest/download/{ManifestFileName}";
    public const string AssetLatestUrl = $"https://github.com/{Repository}/releases/latest/download/{AssetFileName}";
    public const string ReleasesLatestPageUrl = $"https://github.com/{Repository}/releases/latest";

    public static readonly string[] Mirrors = [
        "https://gh.dpik.top",
        "https://gh-proxy.com",
        "https://hk.gh-proxy.com",
        "https://edgeone.gh-proxy.com"
    ];

    readonly HttpClient http;
    readonly bool ownsClient;
    readonly TimeSpan probeTimeout;
    readonly TimeSpan readIdleTimeout;
    readonly TimeSpan slowWarmup;
    readonly TimeSpan slowWindow;
    readonly double minBytesPerSecond;

    public UpdateService(
        HttpMessageHandler? handler = null,
        TimeSpan? probeTimeout = null,
        TimeSpan? readIdleTimeout = null,
        TimeSpan? slowWarmup = null,
        TimeSpan? slowWindow = null,
        double minBytesPerSecond = 150 * 1024) {
        this.probeTimeout = probeTimeout ?? TimeSpan.FromSeconds(8);
        this.readIdleTimeout = readIdleTimeout ?? TimeSpan.FromSeconds(25);
        this.slowWarmup = slowWarmup ?? TimeSpan.FromSeconds(6);
        this.slowWindow = slowWindow ?? TimeSpan.FromSeconds(5);
        this.minBytesPerSecond = minBytesPerSecond;
        http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = Timeout.InfiniteTimeSpan;
        http.DefaultRequestHeaders.UserAgent.Clear();
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("IMTS-LogViewer", "2.0"));
        ownsClient = true;
    }

    public void Dispose() {
        if (ownsClient) http.Dispose();
    }

    public static string BuildUrl(string? mirror, string targetUrl) =>
        string.IsNullOrWhiteSpace(mirror) ? targetUrl : $"{mirror.TrimEnd('/')}/{targetUrl}";

    public static string SourceLabel(string? mirror) {
        if (string.IsNullOrWhiteSpace(mirror)) return "直连 GitHub";
        return Uri.TryCreate(mirror, UriKind.Absolute, out var uri) ? uri.Host : mirror;
    }

    public static string NormalizeVersion(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return "0.0.0";
        string s = raw.Trim();
        if (s.StartsWith(TagPrefix, StringComparison.OrdinalIgnoreCase)) s = s[TagPrefix.Length..];
        else if (s.StartsWith("Py_V", StringComparison.OrdinalIgnoreCase)) s = s[4..];
        else if (s.StartsWith('V') || s.StartsWith('v')) s = s[1..];
        int cut = s.IndexOfAny(['+', '-', ' ']);
        if (cut >= 0) s = s[..cut];
        return s;
    }

    public static bool TryParseVersion(string? raw, out Version version) {
        version = new Version(0, 0, 0);
        string norm = NormalizeVersion(raw);
        var parts = norm.Split('.');
        if (parts.Length is < 3 or > 4) return false;
        if (!int.TryParse(parts[0], out int major) || major < 0 ||
            !int.TryParse(parts[1], out int minor) || minor < 0 ||
            !int.TryParse(parts[2], out int patch) || patch < 0)
            return false;
        version = new Version(major, minor, patch);
        return true;
    }

    public static bool IsNewer(string latest, string current) =>
        TryParseVersion(latest, out var l) && TryParseVersion(current, out var c) && l > c;

    public static string? NormalizeSha256(string? digest) {
        if (string.IsNullOrWhiteSpace(digest)) return null;
        string s = digest.Trim();
        if (s.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) s = s[7..];
        s = s.Trim().ToLowerInvariant();
        return s.Length == 64 && s.All(Uri.IsHexDigit) ? s : null;
    }

    public async Task<UpdateInfo> CheckAsync(string currentVersion, IProgress<UpdateProbeStatus>? progress = null, CancellationToken token = default) {
        string current = TryParseVersion(currentVersion, out var parsedCurrent) ? parsedCurrent.ToString(3) : NormalizeVersion(currentVersion);
        string?[] channels = [null, .. Mirrors];
        var errors = new List<string>();
        for (int i = 0; i < channels.Length; i++) {
            token.ThrowIfCancellationRequested();
            string? mirror = channels[i];
            string label = SourceLabel(mirror);
            progress?.Report(new(i + 1, channels.Length, label,
                i == 0 ? "正在直连 GitHub 检查最新版本…" : $"正在尝试加速站 {label}（{i + 1} / {channels.Length}）…"));
            try {
                UpdateInfo? info = mirror is null
                    ? await TryCheckDirectAsync(current, token).ConfigureAwait(false)
                    : await TryCheckMirrorAsync(current, mirror, label, token).ConfigureAwait(false);
                if (info is not null) return info;
                errors.Add($"{label}: 未返回有效发布信息");
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                throw;
            } catch (Exception ex) {
                errors.Add($"{label}: {ex.Message}");
            }
        }
        throw new InvalidOperationException($"直连 GitHub 及全部 {Mirrors.Length} 个加速站均无法获取最新版本。\n" + string.Join("\n", errors));
    }

    async Task<UpdateInfo?> TryCheckDirectAsync(string current, CancellationToken token) {
        Exception? apiError = null;
        try {
            string json = await GetStringAsync(ApiLatestUrl, acceptGithubJson: true, token).ConfigureAwait(false);
            var parsed = ParseGitHubReleaseJson(json, current, null, SourceLabel(null));
            if (parsed is not null) {
                if (parsed.Sha256 is null) {
                    try {
                        string mfJson = await GetStringAsync(ManifestLatestUrl, acceptGithubJson: false, token).ConfigureAwait(false);
                        var mf = ParseManifestJson(mfJson, current, null, SourceLabel(null));
                        if (mf is not null && mf.LatestVersion == parsed.LatestVersion && mf.Sha256 is not null)
                            return parsed with { Sha256 = mf.Sha256, Size = parsed.Size ?? mf.Size };
                    } catch (Exception) when (!token.IsCancellationRequested) { }
                }
                return parsed;
            }
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            apiError = ex;
        }

        try {
            string mfJson = await GetStringAsync(ManifestLatestUrl, acceptGithubJson: false, token).ConfigureAwait(false);
            var mf = ParseManifestJson(mfJson, current, null, SourceLabel(null));
            if (mf is not null) return mf;
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            throw;
        } catch (Exception) when (apiError is not null) {
            throw apiError;
        }
        if (apiError is not null) throw apiError;
        return null;
    }

    async Task<UpdateInfo?> TryCheckMirrorAsync(string current, string mirror, string label, CancellationToken token) {
        Exception? manifestError = null;
        try {
            string mfJson = await GetStringAsync(BuildUrl(mirror, ManifestLatestUrl), acceptGithubJson: false, token).ConfigureAwait(false);
            var mf = ParseManifestJson(mfJson, current, mirror, label);
            if (mf is not null) return mf;
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            manifestError = ex;
        }

        try {
            string apiJson = await GetStringAsync(BuildUrl(mirror, ApiLatestUrl), acceptGithubJson: true, token).ConfigureAwait(false);
            var parsed = ParseGitHubReleaseJson(apiJson, current, mirror, label);
            if (parsed is not null) return parsed;
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            throw;
        } catch (Exception) when (manifestError is not null) {
            throw manifestError;
        }
        if (manifestError is not null) throw manifestError;
        return null;
    }

    async Task<string> GetStringAsync(string url, bool acceptGithubJson, CancellationToken token) {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(probeTimeout);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (acceptGithubJson) req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
    }

    public static UpdateInfo? ParseManifestJson(string json, string currentVersion, string? mirror, string sourceLabel) {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        string? rawVersion = root.TryGetProperty("version", out var vProp) ? vProp.GetString() : null;
        string? tag = root.TryGetProperty("tag", out var tProp) ? tProp.GetString() : null;
        if (!TryParseVersion(rawVersion ?? tag, out var parsedVer)) return null;
        string latest = parsedVer.ToString(3);
        tag ??= $"{TagPrefix}{latest}";
        string asset = root.TryGetProperty("asset", out var aProp) && !string.IsNullOrWhiteSpace(aProp.GetString())
            ? aProp.GetString()! : AssetFileName;
        long? size = root.TryGetProperty("size", out var sProp) && sProp.ValueKind == JsonValueKind.Number && sProp.TryGetInt64(out long sz) && sz > 0 ? sz : null;
        string? sha = root.TryGetProperty("sha256", out var hProp) ? NormalizeSha256(hProp.GetString()) : null;
        string notes = root.TryGetProperty("notes", out var nProp) ? (nProp.GetString() ?? "") : "";
        string downloadUrl = $"https://github.com/{Repository}/releases/download/{tag}/{asset}";
        string releaseUrl = $"https://github.com/{Repository}/releases/tag/{tag}";
        return new(currentVersion, latest, IsNewer(latest, currentVersion), tag, asset, size, sha, notes.Trim(), downloadUrl, mirror, sourceLabel, releaseUrl);
    }

    public static UpdateInfo? ParseGitHubReleaseJson(string json, string currentVersion, string? mirror, string sourceLabel) {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty("draft", out var dProp) && dProp.ValueKind == JsonValueKind.True) return null;
        string? tag = root.TryGetProperty("tag_name", out var tProp) ? tProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(tag) || !TryParseVersion(tag, out var parsedVer)) return null;
        string latest = parsedVer.ToString(3);
        string body = root.TryGetProperty("body", out var bProp) ? (bProp.GetString() ?? "") : "";
        string htmlUrl = root.TryGetProperty("html_url", out var uProp) && !string.IsNullOrWhiteSpace(uProp.GetString())
            ? uProp.GetString()! : $"https://github.com/{Repository}/releases/tag/{tag}";

        string assetName = AssetFileName;
        string downloadUrl = $"https://github.com/{Repository}/releases/download/{tag}/{AssetFileName}";
        long? size = null;
        string? sha = null;
        if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array) {
            JsonElement? chosen = null;
            foreach (var asset in assetsProp.EnumerateArray()) {
                string? name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (string.Equals(name, AssetFileName, StringComparison.OrdinalIgnoreCase)) { chosen = asset; break; }
            }
            if (chosen is null) {
                foreach (var asset in assetsProp.EnumerateArray()) {
                    string? name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                    if (name is not null && name.StartsWith("IMTS_LogViewer", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) {
                        chosen = asset; break;
                    }
                }
            }
            if (chosen is { } found) {
                assetName = found.GetProperty("name").GetString() ?? AssetFileName;
                if (found.TryGetProperty("browser_download_url", out var dl) && !string.IsNullOrWhiteSpace(dl.GetString()))
                    downloadUrl = dl.GetString()!;
                if (found.TryGetProperty("size", out var sz) && sz.TryGetInt64(out long sVal) && sVal > 0) size = sVal;
                if (found.TryGetProperty("digest", out var dig)) sha = NormalizeSha256(dig.GetString());
            }
        }
        return new(currentVersion, latest, IsNewer(latest, currentVersion), tag, assetName, size, sha, CleanReleaseBody(body), downloadUrl, mirror, sourceLabel, htmlUrl);
    }

    static string CleanReleaseBody(string body) {
        if (string.IsNullOrWhiteSpace(body)) return "";
        int marker = body.IndexOf("<!-- managed-by-imts-release-workflow -->", StringComparison.Ordinal);
        return (marker >= 0 ? body[..marker] : body).Trim();
    }

    public static string?[] OrderedDownloadChannels(string? preferredMirror) {
        var list = new List<string?>(Mirrors.Length + 1);
        if (!string.IsNullOrWhiteSpace(preferredMirror)) {
            list.Add(preferredMirror);
            foreach (var m in Mirrors)
                if (!string.Equals(m, preferredMirror, StringComparison.OrdinalIgnoreCase)) list.Add(m);
            list.Add(null);
        } else {
            list.Add(null);
            list.AddRange(Mirrors);
        }
        return list.ToArray();
    }

    sealed class SlowChannelException(string message) : Exception(message);

    public async Task<UpdateDownloadResult> DownloadAsync(
        UpdateInfo info,
        string destinationDirectory,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken token = default,
        UpdateDownloadControl? control = null) {
        Directory.CreateDirectory(destinationDirectory);
        var channels = OrderedDownloadChannels(info.PreferredMirror);
        var errors = new List<string>();
        string finalPath = Path.Combine(destinationDirectory, info.AssetName);
        string? switchNote = null;

        for (int idx = 0; idx < channels.Length; idx++) {
            token.ThrowIfCancellationRequested();
            string? mirror = channels[idx];
            string label = SourceLabel(mirror);
            int channelNum = idx + 1;
            bool hasMore = idx + 1 < channels.Length;
            string url = BuildUrl(mirror, info.DownloadUrl);
            string partPath = Path.Combine(destinationDirectory, $".{Guid.NewGuid():N}.part");
            CancellationToken channelToken = control?.BeginChannel(token) ?? token;
            try {
                progress?.Report(new(0, info.Size, 0, label, "connecting", channelNum, channels.Length, switchNote));
                using var headCts = CancellationTokenSource.CreateLinkedTokenSource(channelToken);
                headCts.CancelAfter(probeTimeout);
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headCts.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                long? total = resp.Content.Headers.ContentLength ?? info.Size;
                long received = 0;
                var watch = Stopwatch.StartNew();
                long lastReportMs = -200;
                double lastSampleSec = -1;
                double sampleInterval = Math.Min(0.25, Math.Max(0.02, slowWindow.TotalSeconds / 6.0));
                var windowSamples = new Queue<(double Sec, long Bytes)>();
                windowSamples.Enqueue((0, 0));
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var remote = await resp.Content.ReadAsStreamAsync(headCts.Token).ConfigureAwait(false))
                await using (var local = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true)) {
                    byte[] buffer = new byte[81920];
                    while (true) {
                        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(channelToken);
                        readCts.CancelAfter(readIdleTimeout);
                        int read = await remote.ReadAsync(buffer.AsMemory(), readCts.Token).ConfigureAwait(false);
                        if (read == 0) break;
                        await local.WriteAsync(buffer.AsMemory(0, read), channelToken).ConfigureAwait(false);
                        hasher.AppendData(buffer, 0, read);
                        received += read;

                        double elapsedSec = watch.Elapsed.TotalSeconds;
                        if (elapsedSec - lastSampleSec >= sampleInterval) {
                            windowSamples.Enqueue((elapsedSec, received));
                            lastSampleSec = elapsedSec;
                            double cutoff = elapsedSec - slowWindow.TotalSeconds;
                            while (windowSamples.Count > 2 && windowSamples.Peek().Sec < cutoff)
                                windowSamples.Dequeue();
                        }

                        var oldest = windowSamples.Peek();
                        double spanSec = elapsedSec - oldest.Sec;
                        double recentSpeed = spanSec > 0.05 ? (received - oldest.Bytes) / spanSec : (elapsedSec > 0.05 ? received / elapsedSec : 0);

                        if (hasMore && minBytesPerSecond > 0 &&
                            watch.Elapsed >= slowWarmup &&
                            spanSec >= slowWindow.TotalSeconds * 0.75 &&
                            !(total.HasValue && total.Value > 0 && received >= total.Value * 0.85) &&
                            recentSpeed < minBytesPerSecond) {
                            throw new SlowChannelException($"{label} 速度过慢（{recentSpeed / 1024.0:F0} KB/s），已自动切换下一线路");
                        }

                        long nowMs = watch.ElapsedMilliseconds;
                        if (nowMs - lastReportMs >= 120 || (total.HasValue && received >= total.Value)) {
                            progress?.Report(new(received, total, recentSpeed, label, "downloading", channelNum, channels.Length, switchNote));
                            lastReportMs = nowMs;
                        }
                    }
                }

                progress?.Report(new(received, total ?? received, 0, label, "verifying", channelNum, channels.Length, null));
                string actualSha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(info.Sha256) &&
                    !string.Equals(actualSha, NormalizeSha256(info.Sha256), StringComparison.OrdinalIgnoreCase)) {
                    throw new InvalidDataException($"SHA-256 校验失败（期望 {info.Sha256[..12]}…，实际 {actualSha[..12]}…）");
                }
                ValidateZipPackage(partPath);
                if (File.Exists(finalPath)) File.Delete(finalPath);
                File.Move(partPath, finalPath);
                return new(finalPath, actualSha, label, received);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                TryDeleteFile(partPath);
                throw;
            } catch (OperationCanceledException) when (control?.WasSwitchedManually == true) {
                TryDeleteFile(partPath);
                switchNote = hasMore ? $"已手动跳过 {label}，切换下一线路" : null;
                errors.Add($"{label}: 用户手动切换线路");
                if (hasMore) progress?.Report(new(0, info.Size, 0, label, "switching", channelNum, channels.Length, switchNote));
            } catch (SlowChannelException ex) {
                TryDeleteFile(partPath);
                switchNote = ex.Message;
                errors.Add($"{label}: {ex.Message}");
                if (hasMore) progress?.Report(new(0, info.Size, 0, label, "switching", channelNum, channels.Length, switchNote));
            } catch (Exception ex) {
                TryDeleteFile(partPath);
                switchNote = hasMore ? $"{label} 异常，自动切换下一线路" : null;
                errors.Add($"{label}: {ex.Message}");
                if (hasMore) progress?.Report(new(0, info.Size, 0, label, "switching", channelNum, channels.Length, switchNote));
            }
        }
        throw new InvalidOperationException("所有下载线路均失败或校验未通过：\n" + string.Join("\n", errors));
    }

    public static void ValidateZipPackage(string zipPath) {
        using var zip = ZipFile.OpenRead(zipPath);
        if (zip.Entries.Count == 0) throw new InvalidDataException("更新压缩包为空。");
        bool hasExe = false, hasCore = false;
        foreach (var entry in zip.Entries) {
            string norm = entry.FullName.Replace('\\', '/');
            if (norm.EndsWith("/IMTS.LogWorkbench.exe", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("IMTS.LogWorkbench.exe", StringComparison.OrdinalIgnoreCase)) hasExe = true;
            if (norm.EndsWith("/coreclr.dll", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase)) hasCore = true;
        }
        if (!hasExe || !hasCore)
            throw new InvalidDataException("更新压缩包缺少核心程序文件（IMTS.LogWorkbench.exe 或 coreclr.dll）。");
    }

    public static bool CanWriteInstallDirectory(string directory) {
        try {
            if (!Directory.Exists(directory)) return false;
            string probe = Path.Combine(directory, $".imts-update-probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        } catch (Exception) {
            return false;
        }
    }

    public static string ResolveWorkDirectory(params string?[] candidates) {
        var tried = new List<string>();
        foreach (string? dir in candidates) {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try {
                Directory.CreateDirectory(dir);
                if (CanWriteInstallDirectory(dir)) return dir;
                tried.Add($"{dir}（无写权限）");
            } catch (Exception ex) {
                tried.Add($"{dir}（{ex.Message}）");
            }
        }
        throw new IOException("无法创建可写的更新暂存目录：\n" + string.Join("\n", tried));
    }

    public static string ExtractVerifiedPackage(string zipPath, string stageDirectory) {
        ValidateZipPackage(zipPath);
        if (Directory.Exists(stageDirectory)) Directory.Delete(stageDirectory, true);
        Directory.CreateDirectory(stageDirectory);
        string fullRoot = Path.GetFullPath(stageDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        using var zip = ZipFile.OpenRead(zipPath);
        var fileEntries = zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToArray();
        string? commonTop = null;
        bool allShareTop = fileEntries.Length > 0;
        foreach (var entry in fileEntries) {
            string norm = entry.FullName.Replace('\\', '/');
            int slash = norm.IndexOf('/');
            if (slash <= 0) { allShareTop = false; break; }
            string top = norm[..slash];
            if (commonTop is null) commonTop = top;
            else if (!string.Equals(commonTop, top, StringComparison.OrdinalIgnoreCase)) { allShareTop = false; break; }
        }
        string stripPrefix = allShareTop && commonTop is not null ? commonTop + "/" : "";

        foreach (var entry in fileEntries) {
            string norm = entry.FullName.Replace('\\', '/');
            if (stripPrefix.Length > 0 && norm.StartsWith(stripPrefix, StringComparison.OrdinalIgnoreCase))
                norm = norm[stripPrefix.Length..];
            if (string.IsNullOrWhiteSpace(norm)) continue;
            string dest = Path.GetFullPath(Path.Combine(stageDirectory, norm.Replace('/', Path.DirectorySeparatorChar)));
            if (!dest.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"压缩包包含非法路径：{entry.FullName}");
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            entry.ExtractToFile(dest, overwrite: true);
        }

        if (!File.Exists(Path.Combine(stageDirectory, "IMTS.LogWorkbench.exe")) ||
            !File.Exists(Path.Combine(stageDirectory, "coreclr.dll")))
            throw new InvalidDataException("解压后的更新包缺少 IMTS.LogWorkbench.exe 或 coreclr.dll。");
        return stageDirectory;
    }

    public static string WriteApplyScript(string scriptPath, int processId, string stageDir, string targetDir, string exeName, string zipPath) {
        static string PsQuote(string s) => "'" + s.Replace("'", "''") + "'";
        targetDir = targetDir.TrimEnd('\\', '/');
        string workRoot = Path.GetDirectoryName(stageDir)!;
        string backupDir = Path.Combine(workRoot, $"backup-{Guid.NewGuid():N}");
        string script = $$"""
            $ErrorActionPreference = 'Stop'
            $waitPid = {{processId}}
            $stageDir = {{PsQuote(stageDir)}}
            $targetDir = {{PsQuote(targetDir)}}
            $workRoot = {{PsQuote(workRoot)}}
            $backupDir = {{PsQuote(backupDir)}}
            $zipPath = {{PsQuote(zipPath)}}
            $exePath = Join-Path $targetDir {{PsQuote(exeName)}}
            $selfPath = $MyInvocation.MyCommand.Path
            Set-Location -LiteralPath $targetDir

            for ($i = 0; $i -lt 150; $i++) {
                if (-not (Get-Process -Id $waitPid -ErrorAction SilentlyContinue)) { break }
                Start-Sleep -Milliseconds 200
            }
            Start-Sleep -Milliseconds 350

            $copied = New-Object System.Collections.Generic.List[string]
            try {
                New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
                $stageRoot = $stageDir.TrimEnd('\', '/')
                $files = Get-ChildItem -LiteralPath $stageDir -Recurse -File
                foreach ($item in $files) {
                    $rel = $item.FullName.Substring($stageRoot.Length + 1)
                    if ($rel -ieq 'IMTS_显示配置.json') { continue }
                    $dest = Join-Path $targetDir $rel
                    $destDir = Split-Path -Parent $dest
                    if (-not (Test-Path -LiteralPath $destDir)) { New-Item -ItemType Directory -Path $destDir -Force | Out-Null }
                    if (Test-Path -LiteralPath $dest) {
                        $bak = Join-Path $backupDir $rel
                        $bakDir = Split-Path -Parent $bak
                        if (-not (Test-Path -LiteralPath $bakDir)) { New-Item -ItemType Directory -Path $bakDir -Force | Out-Null }
                        Copy-Item -LiteralPath $dest -Destination $bak -Force
                    }
                    $ok = $false
                    for ($try = 0; $try -lt 8; $try++) {
                        try {
                            Copy-Item -LiteralPath $item.FullName -Destination $dest -Force
                            $ok = $true
                            break
                        } catch {
                            if ($try -eq 7) { throw }
                            Start-Sleep -Milliseconds 250
                        }
                    }
                    if ($ok) { $copied.Add($rel) }
                }
                Start-Process -FilePath $exePath -WorkingDirectory $targetDir
                Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
                Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
                Remove-Item -LiteralPath $zipPath -Force -ErrorAction SilentlyContinue
                Remove-Item -LiteralPath $selfPath -Force -ErrorAction SilentlyContinue
                if ((Split-Path -Leaf $workRoot) -ieq '.imts-update' -and (Get-ChildItem -LiteralPath $workRoot -Force -ErrorAction SilentlyContinue | Measure-Object).Count -eq 0) {
                    Remove-Item -LiteralPath $workRoot -Force -ErrorAction SilentlyContinue
                }
            } catch {
                $err = $_.Exception.Message
                if (Test-Path -LiteralPath $backupDir) {
                    $bakRoot = $backupDir.TrimEnd('\', '/')
                    foreach ($bakFile in Get-ChildItem -LiteralPath $backupDir -Recurse -File -ErrorAction SilentlyContinue) {
                        $rel = $bakFile.FullName.Substring($bakRoot.Length + 1)
                        Copy-Item -LiteralPath $bakFile.FullName -Destination (Join-Path $targetDir $rel) -Force -ErrorAction SilentlyContinue
                    }
                }
                Add-Type -AssemblyName PresentationFramework -ErrorAction SilentlyContinue
                [System.Windows.MessageBox]::Show("自动覆盖更新失败，已回滚原版本：`n$err", 'IMTS 磁驱日志分析器 · 更新失败', 'OK', 'Error') | Out-Null
                if (Test-Path -LiteralPath $exePath) { Start-Process -FilePath $exePath -WorkingDirectory $targetDir }
            }
            """;
        Directory.CreateDirectory(Path.GetDirectoryName(scriptPath)!);
        // UTF-8 with BOM so Windows PowerShell 5.1 preserves Chinese directory names.
        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return scriptPath;
    }

    static void TryDeleteFile(string path) {
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
    }
}
