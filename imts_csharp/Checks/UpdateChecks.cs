using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Imts;

static class UpdateChecks {
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler {
        public List<string> Urls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            Urls.Add(request.RequestUri!.ToString());
            return Task.FromResult(respond(request));
        }
    }

    sealed class SlowStream(byte[] data, int chunkSize, int delayMs, Action? onFirstChunk = null) : Stream {
        int pos;
        bool fired;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
            if (pos >= data.Length) return 0;
            await Task.Delay(delayMs, cancellationToken);
            int n = Math.Min(Math.Min(chunkSize, buffer.Length), data.Length - pos);
            data.AsMemory(pos, n).CopyTo(buffer);
            pos += n;
            if (!fired) { fired = true; onFirstChunk?.Invoke(); }
            return n;
        }
    }

    static byte[] BuildZip((string Path, string Text)[] entries) {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true)) {
            foreach (var (path, text) in entries) {
                var e = zip.CreateEntry(path);
                using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
                w.Write(text);
            }
        }
        return ms.ToArray();
    }

    public static void Run() {
        // 1. Semantic version parsing & comparison
        Check(UpdateService.IsNewer("CS_V2.0.10", "2.0.9"), "numeric patch comparison treats 2.0.10 > 2.0.9");
        Check(!UpdateService.IsNewer("CS_V2.0.8", "2.0.8+abc123"), "same version with git metadata is not newer");
        Check(!UpdateService.IsNewer("2.0.7", "2.0.8"), "older version is not newer");
        Check(UpdateService.Mirrors.SequenceEqual(new[] {
            "https://gh.dpik.top", "https://gh-proxy.com", "https://hk.gh-proxy.com", "https://edgeone.gh-proxy.com"
        }), "mirrors keep exact user-specified order");

        var validZip = BuildZip([
            ("IMTS_LogViewer/IMTS.LogWorkbench.exe", "MZ-exe"),
            ("IMTS_LogViewer/coreclr.dll", "MZ-coreclr"),
            ("IMTS_LogViewer/更新日志.md", "## V2.0.9\n- 测试")
        ]);
        var validSha = Convert.ToHexString(SHA256.HashData(validZip)).ToLowerInvariant();
        var badZip = BuildZip([("IMTS_LogViewer/readme.txt", "incomplete")]);
        var manifestJson = JsonSerializer.Serialize(new {
            version = "2.0.9",
            tag = "CS_V2.0.9",
            asset = "IMTS_LogViewer.zip",
            size = validZip.Length,
            sha256 = validSha,
            notes = "## V2.0.9\n- 新增更新测试"
        });
        var githubApiJson = JsonSerializer.Serialize(new {
            tag_name = "CS_V2.0.9",
            draft = false,
            html_url = "https://github.com/qdwxt05/IMTS_LogViewer/releases/tag/CS_V2.0.9",
            body = "## V2.0.9\n- 直连正文\n\n<!-- managed-by-imts-release-workflow -->",
            assets = new[] {
                new {
                    name = "IMTS_LogViewer.zip",
                    size = validZip.Length,
                    digest = $"sha256:{validSha}",
                    browser_download_url = "https://github.com/qdwxt05/IMTS_LogViewer/releases/download/CS_V2.0.9/IMTS_LogViewer.zip"
                }
            }
        });

        // 2. Direct GitHub API succeeds
        var directHandler = new FakeHandler(req => {
            if (req.RequestUri!.ToString() == UpdateService.ApiLatestUrl)
                return new(HttpStatusCode.OK) { Content = new StringContent(githubApiJson, Encoding.UTF8, "application/json") };
            return new(HttpStatusCode.NotFound);
        });
        using (var svc = new UpdateService(directHandler, TimeSpan.FromSeconds(2))) {
            var info = svc.CheckAsync("2.0.8").GetAwaiter().GetResult();
            Check(info.HasUpdate && info.LatestVersion == "2.0.9" && info.PreferredMirror is null &&
                  info.SourceLabel == "直连 GitHub" && info.AssetName == "IMTS_LogViewer.zip" &&
                  info.Sha256 == validSha && !info.Notes.Contains("managed-by-imts"),
                  "direct GitHub latest release check parses tag, asset, digest and cleaned notes");
        }

        // 3. Direct fails -> falls back through gh.dpik.top, gh-proxy.com -> succeeds on hk.gh-proxy.com via latest-cs.json
        var mirrorHandler = new FakeHandler(req => {
            string u = req.RequestUri!.ToString();
            if (u == $"https://hk.gh-proxy.com/{UpdateService.ManifestLatestUrl}")
                return new(HttpStatusCode.OK) { Content = new StringContent(manifestJson, Encoding.UTF8, "application/json") };
            return new(HttpStatusCode.BadGateway);
        });
        UpdateInfo mirrorInfo;
        using (var svc = new UpdateService(mirrorHandler, TimeSpan.FromSeconds(2))) {
            mirrorInfo = svc.CheckAsync("2.0.8").GetAwaiter().GetResult();
            Check(mirrorInfo.HasUpdate && mirrorInfo.PreferredMirror == "https://hk.gh-proxy.com" &&
                  mirrorInfo.SourceLabel == "hk.gh-proxy.com" && mirrorInfo.Sha256 == validSha,
                  "falls back across mirrors to hk.gh-proxy.com manifest");
            Check(mirrorHandler.Urls.Any(u => u.StartsWith("https://gh.dpik.top/", StringComparison.Ordinal)) &&
                  mirrorHandler.Urls.Any(u => u.StartsWith("https://gh-proxy.com/", StringComparison.Ordinal)) &&
                  !mirrorHandler.Urls.Any(u => u.StartsWith("https://edgeone.gh-proxy.com/", StringComparison.Ordinal)),
                  "tries mirrors strictly in order and stops on first hit");
        }

        // 4. All 5 channels fail -> clean error
        var deadHandler = new FakeHandler(_ => new(HttpStatusCode.ServiceUnavailable));
        using (var svc = new UpdateService(deadHandler, TimeSpan.FromSeconds(2))) {
            bool threw = false;
            try { svc.CheckAsync("2.0.8").GetAwaiter().GetResult(); } catch (InvalidOperationException) { threw = true; }
            Check(threw && deadHandler.Urls.Any(u => u.StartsWith("https://edgeone.gh-proxy.com/", StringComparison.Ordinal)),
                  "all 5 channels attempted before reporting failure");
        }

        // 5. Download: winning mirror returns tampered bytes (SHA-256 mismatch) -> skips to next mirror with valid ZIP
        var tmpDir = Directory.CreateTempSubdirectory("imts-upd-test-");
        try {
            var dlHandler = new FakeHandler(req => {
                string u = req.RequestUri!.ToString();
                if (u.StartsWith("https://hk.gh-proxy.com/", StringComparison.Ordinal))
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(badZip) };
                if (u.StartsWith("https://gh.dpik.top/", StringComparison.Ordinal))
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(validZip) };
                return new(HttpStatusCode.BadGateway);
            });
            using var svc = new UpdateService(dlHandler, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
            var dl = svc.DownloadAsync(mirrorInfo, tmpDir.FullName).GetAwaiter().GetResult();
            Check(dl.SourceLabel == "gh.dpik.top" && dl.Sha256 == validSha && File.Exists(dl.ZipPath),
                  "tampered mirror download fails SHA-256 and automatically fails over to valid mirror");
            Check(Directory.GetFiles(tmpDir.FullName, "*.part").Length == 0, "failed partial download files are cleaned up");

            // 6. Safe extraction strips top-level IMTS_LogViewer/ and verifies core files
            string stage = Path.Combine(tmpDir.FullName, "stage");
            UpdateService.ExtractVerifiedPackage(dl.ZipPath, stage);
            Check(File.Exists(Path.Combine(stage, "IMTS.LogWorkbench.exe")) &&
                  File.Exists(Path.Combine(stage, "coreclr.dll")) &&
                  File.Exists(Path.Combine(stage, "更新日志.md")),
                  "extraction strips shared top-level IMTS_LogViewer folder");

            // 7. Zip-slip rejection
            string evilZipPath = Path.Combine(tmpDir.FullName, "evil.zip");
            File.WriteAllBytes(evilZipPath, BuildZip([
                ("IMTS_LogViewer/IMTS.LogWorkbench.exe", "x"),
                ("IMTS_LogViewer/coreclr.dll", "x"),
                ("IMTS_LogViewer/../../escaped.txt", "boom")
            ]));
            bool slipBlocked = false;
            try { UpdateService.ExtractVerifiedPackage(evilZipPath, Path.Combine(tmpDir.FullName, "evil-stage")); }
            catch (InvalidDataException) { slipBlocked = true; }
            Check(slipBlocked, "zip-slip path traversal is rejected");

            // 8. Apply script writes UTF-8 with BOM and preserves IMTS_显示配置.json
            string scriptPath = Path.Combine(tmpDir.FullName, "apply.ps1");
            string installDir = Path.Combine(tmpDir.FullName, "磁驱日志分析", "V2.0.8");
            UpdateService.WriteApplyScript(scriptPath, 999999, stage, installDir, "IMTS.LogWorkbench.exe", dl.ZipPath);
            byte[] scriptBytes = File.ReadAllBytes(scriptPath);
            Check(scriptBytes.Length >= 3 && scriptBytes[0] == 0xEF && scriptBytes[1] == 0xBB && scriptBytes[2] == 0xBF,
                  "PowerShell 5.1 apply script uses UTF-8 BOM for Chinese paths");
            string scriptText = File.ReadAllText(scriptPath, Encoding.UTF8);
            Check(scriptText.Contains("IMTS_显示配置.json") && scriptText.Contains("磁驱日志分析") && scriptText.Contains(".imts-update"),
                  "apply script protects user configuration, preserves Chinese paths and cleans .imts-update");

            // 8b. ResolveWorkDirectory skips invalid/blocked path and falls back to writable candidate
            string blockingFile = Path.Combine(tmpDir.FullName, "not-a-dir");
            File.WriteAllText(blockingFile, "block");
            string fallbackDir = Path.Combine(tmpDir.FullName, ".imts-update");
            string chosenWork = UpdateService.ResolveWorkDirectory(Path.Combine(blockingFile, "sub"), fallbackDir);
            Check(chosenWork == fallbackDir && Directory.Exists(fallbackDir),
                  "ResolveWorkDirectory falls back cleanly when first candidate cannot be created");

            // 8c. End-to-end Windows PowerShell 5.1 apply script execution (Chinese path, config preservation, .imts-update cleanup)
            string psExe = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (OperatingSystem.IsWindows() && File.Exists(psExe)) {
                string e2eTarget = Path.Combine(tmpDir.FullName, "磁驱实测目录");
                string e2eWork = Path.Combine(e2eTarget, ".imts-update");
                string e2eStage = Path.Combine(e2eWork, "stage-e2e");
                Directory.CreateDirectory(e2eStage);
                File.WriteAllText(Path.Combine(e2eTarget, "IMTS_显示配置.json"), "{\"keep\":true}", Encoding.UTF8);
                File.WriteAllText(Path.Combine(e2eTarget, "IMTS.LogWorkbench.dll"), "old-v208", Encoding.UTF8);
                File.WriteAllText(Path.Combine(e2eStage, "IMTS.LogWorkbench.dll"), "new-v2010", Encoding.UTF8);
                File.WriteAllText(Path.Combine(e2eStage, "IMTS_显示配置.json"), "{\"bad\":true}", Encoding.UTF8);
                string e2eZip = Path.Combine(e2eWork, "IMTS_LogViewer.zip");
                File.WriteAllText(e2eZip, "zip");
                string e2eScript = Path.Combine(e2eWork, "apply-e2e.ps1");
                UpdateService.WriteApplyScript(e2eScript, 999999, e2eStage, e2eTarget + "\\", "IMTS.LogWorkbench.exe", e2eZip);
                string rawPs = File.ReadAllText(e2eScript, Encoding.UTF8);
                Check(rawPs.Contains("Start-Process -FilePath $exePath -WorkingDirectory $targetDir"), "apply script launches updated exe from install dir");
                // Validate unmodified script AST, then execute with Start-Process stubbed so no stray process holds temp dir locks.
                string dryScript = Path.Combine(e2eWork, "apply-dry.ps1");
                File.WriteAllText(dryScript, rawPs.Replace("Start-Process -FilePath $exePath -WorkingDirectory $targetDir",
                    "Set-Content -LiteralPath (Join-Path $targetDir 'restarted.txt') -Value $exePath -Encoding UTF8"), new UTF8Encoding(true));
                File.Delete(e2eScript);
                using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo {
                    FileName = psExe,
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{dryScript}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = e2eTarget
                })!;
                Check(proc.WaitForExit(15000) && proc.ExitCode == 0, "apply script exits cleanly under PowerShell 5.1");
                Check(File.ReadAllText(Path.Combine(e2eTarget, "IMTS.LogWorkbench.dll"), Encoding.UTF8) == "new-v2010", "apply script replaces binaries");
                Check(File.ReadAllText(Path.Combine(e2eTarget, "IMTS_显示配置.json"), Encoding.UTF8) == "{\"keep\":true}", "apply script preserves IMTS_显示配置.json");
                Check(File.ReadAllText(Path.Combine(e2eTarget, "restarted.txt"), Encoding.UTF8).Trim().EndsWith("IMTS.LogWorkbench.exe"), "apply script targets IMTS.LogWorkbench.exe");
                Check(!Directory.Exists(e2eWork), "apply script removes empty .imts-update folder cleanly");
            }

            // 9. Low-speed auto-failover: direct trickles below threshold -> auto-switches to gh.dpik.top
            var noise = new byte[12000];
            new Random(42).NextBytes(noise);
            var paddedZip = BuildZip([
                ("IMTS_LogViewer/IMTS.LogWorkbench.exe", "MZ-exe"),
                ("IMTS_LogViewer/coreclr.dll", "MZ-coreclr"),
                ("IMTS_LogViewer/payload.bin", Convert.ToBase64String(noise))
            ]);
            Check(paddedZip.Length > 8000, "incompressible test ZIP stays large enough for slow-channel check");
            var paddedSha = Convert.ToHexString(SHA256.HashData(paddedZip)).ToLowerInvariant();
            var directPaddedInfo = new UpdateInfo("2.0.8", "2.0.9", true, "CS_V2.0.9", "IMTS_LogViewer.zip",
                paddedZip.Length, paddedSha, "", UpdateService.AssetLatestUrl, null, "直连 GitHub", UpdateService.ReleasesLatestPageUrl);

            var slowEvents = new List<UpdateDownloadProgress>();
            var slowSyncProgress = new SyncProgress<UpdateDownloadProgress>(p => slowEvents.Add(p));
            var slowHandler = new FakeHandler(req => {
                string u = req.RequestUri!.ToString();
                if (u == UpdateService.AssetLatestUrl) {
                    var content = new StreamContent(new SlowStream(paddedZip, 256, 45));
                    content.Headers.ContentLength = paddedZip.Length;
                    return new(HttpStatusCode.OK) { Content = content };
                }
                if (u.StartsWith("https://gh.dpik.top/", StringComparison.Ordinal))
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(paddedZip) };
                return new(HttpStatusCode.BadGateway);
            });
            using (var slowSvc = new UpdateService(slowHandler, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5),
                slowWarmup: TimeSpan.FromMilliseconds(120), slowWindow: TimeSpan.FromMilliseconds(120), minBytesPerSecond: 100_000)) {
                var res = slowSvc.DownloadAsync(directPaddedInfo, tmpDir.FullName, slowSyncProgress).GetAwaiter().GetResult();
                Check(res.SourceLabel == "gh.dpik.top" && res.Sha256 == paddedSha,
                      "slow direct channel automatically switches to faster mirror");
                Check(slowEvents.Any(e => e.Stage == "switching" && (e.Note?.Contains("速度过慢") ?? false)),
                      "auto-switch reports slow speed note");
            }

            // 10. Last fallback channel is never aborted for low speed
            var lastOnlyHandler = new FakeHandler(req => {
                string u = req.RequestUri!.ToString();
                if (u.StartsWith("https://edgeone.gh-proxy.com/", StringComparison.Ordinal)) {
                    var content = new StreamContent(new SlowStream(validZip, 128, 15));
                    content.Headers.ContentLength = validZip.Length;
                    return new(HttpStatusCode.OK) { Content = content };
                }
                return new(HttpStatusCode.ServiceUnavailable);
            });
            var directValidInfo = directPaddedInfo with { Size = validZip.Length, Sha256 = validSha };
            using (var lastSvc = new UpdateService(lastOnlyHandler, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5),
                slowWarmup: TimeSpan.FromMilliseconds(40), slowWindow: TimeSpan.FromMilliseconds(40), minBytesPerSecond: 10_000_000)) {
                var res = lastSvc.DownloadAsync(directValidInfo, tmpDir.FullName).GetAwaiter().GetResult();
                Check(res.SourceLabel == "edgeone.gh-proxy.com" && res.Sha256 == validSha,
                      "last fallback channel completes even when slow");
            }

            // 11. Manual SwitchNext() skips current channel cleanly without cancelling outer token
            using var control = new UpdateDownloadControl();
            var manualEvents = new List<UpdateDownloadProgress>();
            var manualProgress = new SyncProgress<UpdateDownloadProgress>(p => manualEvents.Add(p));
            var manualHandler = new FakeHandler(req => {
                string u = req.RequestUri!.ToString();
                if (u == UpdateService.AssetLatestUrl) {
                    var content = new StreamContent(new SlowStream(paddedZip, 256, 80, onFirstChunk: () => control.SwitchNext()));
                    content.Headers.ContentLength = paddedZip.Length;
                    return new(HttpStatusCode.OK) { Content = content };
                }
                if (u.StartsWith("https://gh.dpik.top/", StringComparison.Ordinal))
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(paddedZip) };
                return new(HttpStatusCode.BadGateway);
            });
            using (var manualSvc = new UpdateService(manualHandler, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5))) {
                var res = manualSvc.DownloadAsync(directPaddedInfo, tmpDir.FullName, manualProgress, default, control).GetAwaiter().GetResult();
                Check(res.SourceLabel == "gh.dpik.top" && res.Sha256 == paddedSha,
                      "manual SwitchNext moves cleanly to next mirror");
                Check(manualEvents.Any(e => e.Stage == "switching" && (e.Note?.Contains("手动跳过") ?? false)),
                      "manual switch emits clear switch notification");
            }
        } finally {
            for (int t = 0; t < 10; t++) {
                try { if (tmpDir.Exists) tmpDir.Delete(true); break; }
                catch (IOException) when (t < 9) { Thread.Sleep(100); }
            }
        }
        Console.WriteLine("PASS: update version compare, direct & 4-mirror fallback, SHA-256 tamper failover, slow-speed & manual switchover, safe extract and UTF-8 BOM apply script");
    }

    sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T> {
        public void Report(T value) => onReport(value);
    }
}
