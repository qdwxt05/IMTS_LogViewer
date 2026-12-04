using System.Buffers.Binary;
using Imts;

static class SshChecks {
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    internal static void Run() {
        // 1. Endpoint parsing (default IPv4, hostname, IPv6, invalid formats)
        var ep = SshLogService.ParseEndpoint(SshLogService.DefaultEndpointText);
        Check(ep.User == "sinsegye" && ep.Host == "192.168.250.150" && ep.Port == 2224 && ep.Display == "sinsegye@192.168.250.150:2224",
            "default SSH endpoint parses accurately");
        var ipv6 = SshLogService.ParseEndpoint("admin@[2001:db8::1]:22");
        Check(ipv6.User == "admin" && ipv6.Host == "2001:db8::1" && ipv6.Port == 22 && ipv6.HostAndPort == "[2001:db8::1]:22",
            "IPv6 SSH endpoint parses accurately");
        foreach (string bad in new[] { "", "sinsegye", "sinsegye@192.168.250.150", "sinsegye@192.168.250.150:0", "sinsegye@192.168.250.150:70000", "bad user@192.168.250.150:22", "u@999.1.1.1:22" }) {
            bool threw = false;
            try { SshLogService.ParseEndpoint(bad); } catch (ArgumentException) { threw = true; }
            Check(threw, $"invalid SSH endpoint rejected: {bad}");
        }

        // 2. Remote root & safe component validation
        Check(SshLogService.ValidateRemoteRoot(SshLogService.DefaultRemoteRoot) == "/opt/SinsegyeRTE/PlcLogic/Log/",
            "default remote root accepted");
        foreach (string badRemote in new[] { "opt/log", "/opt/../etc", "/opt/./log", "/opt/a\nb" }) {
            bool threw = false;
            try { SshLogService.ValidateRemoteRoot(badRemote); } catch (ArgumentException) { threw = true; }
            Check(threw, $"invalid remote path rejected: {badRemote}");
        }
        foreach (string badName in new[] { "", "CON", "aux.txt", "a:b", "bad.", "bad " }) {
            bool threw = false;
            try { SshLogService.SafeComponent(badName); } catch (ArgumentException) { threw = true; }
            Check(threw, $"unsafe Windows component rejected: {badName}");
        }

        // 3. Default Logs resolution (primary writable & read-only fallback)
        var tempDir = Directory.CreateTempSubdirectory("imts-ssh-checks-");
        try {
            var primary = SshLogService.ResolveDefaultLogsDirectory(tempDir.FullName);
            Check(!primary.FellBack && primary.Notice is null && primary.Path == Path.Combine(tempDir.FullName, "Logs"),
                "writable install dir uses <installDir>\\Logs without fallback");

            string primaryPath = Path.Combine(tempDir.FullName, "Logs");
            var fallback = SshLogService.ResolveDefaultLogsDirectory(
                tempDir.FullName,
                probeWritable: dir => !string.Equals(dir, primaryPath, StringComparison.OrdinalIgnoreCase));
            Check(fallback.FellBack && !string.IsNullOrWhiteSpace(fallback.Notice) && fallback.Path != primaryPath,
                "read-only install dir falls back cleanly with user notice");

            // 4. Relative & quoted local directory normalization
            string norm = SshLogService.NormalizeLocalDirectory("\"Logs\"", tempDir.FullName);
            Check(norm == primaryPath, "quoted relative download dir resolves against app root");

            // 5. Batch directory reservation & collision numbering
            var t = new DateTime(2026, 12, 5, 5, 40, 12);
            string b1 = SshLogService.ReserveBatchDirectory(primaryPath, t, "配对超声波");
            string b2 = SshLogService.ReserveBatchDirectory(primaryPath, t, "配对超声波");
            Check(Path.GetFileName(b1) == "2026-12-05_05-40-12_配对超声波" &&
                  Path.GetFileName(b2) == "2026-12-05_05-40-12_配对超声波_02",
                "batch directory increments collision suffix cleanly");

            // 6. SSH host-key fingerprint pinning (reject, first trust, repeat match, mismatch block)
            string pinPath = SshLogService.ResolvePinPath(primaryPath, ep);
            Check(pinPath.StartsWith(Path.Combine(primaryPath, ".ssh-pins"), StringComparison.OrdinalIgnoreCase) &&
                  pinPath.EndsWith("192.168.250.150_2224.fingerprint", StringComparison.OrdinalIgnoreCase),
                "default endpoint pin stored under Logs\\.ssh-pins");
            string fp1 = SshLogService.FormatFingerprint("host-key-v1"u8.ToArray());
            string fp2 = SshLogService.FormatFingerprint("host-key-v2"u8.ToArray());
            Check(fp1.StartsWith("SHA256:", StringComparison.Ordinal) && fp1 != fp2, "SHA256 fingerprint formatted");

            bool rejected = false;
            try { SshLogService.VerifyHostKey(pinPath, fp1, _ => false); } catch (SshHostKeyException) { rejected = true; }
            Check(rejected && !File.Exists(pinPath), "declining first-time fingerprint aborts without pinning");

            int promptCount = 0;
            SshLogService.VerifyHostKey(pinPath, fp1, _ => { promptCount++; return true; });
            Check(promptCount == 1 && File.Exists(pinPath), "accepting first-time fingerprint pins it");
            SshLogService.VerifyHostKey(pinPath, fp1, _ => { promptCount++; return true; });
            Check(promptCount == 1, "subsequent matching fingerprint succeeds without re-prompting");

            bool mismatch = false;
            try { SshLogService.VerifyHostKey(pinPath, fp2, _ => true); } catch (SshHostKeyException) { mismatch = true; }
            Check(mismatch, "changed server fingerprint is strictly rejected");

            // 7. Progress tracking math
            var prog = new SshDownloadProgress();
            prog.Plan(1000, 2);
            prog.Add(0, 500);
            prog.End(0, ok: true);
            prog.Add(1, 250);
            Check(Math.Abs(prog.Snapshot().Percent - 75.0) < 0.01 && prog.Snapshot().OkFiles == 1, "progress tracks partial concurrent bytes");
            prog.End(1, ok: false, countAsFailure: true);
            Check(prog.Snapshot().DownloadedBytes == 500 && prog.Snapshot().FailedFiles == 1, "failed file rolls back downloaded bytes");

            // 8. LocalLogsScanner (folders, nested children, standalone logs, skips .ssh-pins)
            File.WriteAllBytes(Path.Combine(b1, "rec_10.txt"), new byte[Layout.Size]);
            File.WriteAllBytes(Path.Combine(b1, "rec_2.txt"), new byte[Layout.Size * 2]);
            File.WriteAllBytes(Path.Combine(b1, "log_1.txt"), new byte[Layout.Size]);
            File.WriteAllBytes(Path.Combine(primaryPath, "log_4.txt"), new byte[Layout.Size]);
            File.WriteAllBytes(Path.Combine(primaryPath, "rec_99.txt"), new byte[Layout.Size]);
            var scan = LocalLogsScanner.Scan(primaryPath);
            Check(scan.Folders.All(f => !f.Name.StartsWith('.')), "dot-directories like .ssh-pins are hidden from Logs browser");
            var foundB1 = scan.Folders.Single(f => f.FullPath == b1);
            Check(foundB1.FileCount == 3 && foundB1.Files.Select(x => x.Name).SequenceEqual(new[] { "rec_2.txt", "rec_10.txt", "log_1.txt" }),
                "folder files sort rec numerically before snapshots");
            Check(scan.StandaloneFiles.Select(x => x.Name).Order().SequenceEqual(new[] { "log_4.txt", "rec_99.txt" }),
                "standalone logs in root Logs directory are discovered");

            // 9. Explorer argument formatting (strip trailing backslash, keep drive root, /select format)
            Check(SshLogService.BuildExplorerArguments(primaryPath + @"\", selectItem: false) == $"\"{primaryPath}\"",
                "explorer folder args strip trailing slash to avoid escaped quote bug");
            Check(SshLogService.BuildExplorerArguments(Path.Combine(primaryPath, "log_4.txt"), selectItem: true) == $"/select,\"{Path.Combine(primaryPath, "log_4.txt")}\"",
                "explorer select args quote exact file path");
            Check(SshLogService.BuildExplorerArguments(@"C:\", selectItem: false) == "\"C:\\\"",
                "drive root keeps trailing backslash");

            Console.WriteLine("PASS: SSH endpoint/path validation, writable Logs fallback, host-key pinning, progress math, and local Logs scanner");
        } finally {
            tempDir.Delete(true);
        }
    }
}
