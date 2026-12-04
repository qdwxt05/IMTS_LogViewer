using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Imts;

namespace Imts.Desktop;

public partial class MainWindow {
    sealed class SshTransferRow(int index, string name, long sizeBytes) : INotifyPropertyChanged {
        string state = "等待", detail = "";
        public int Index { get; } = index;
        public string Name { get; } = name;
        public long SizeBytes { get; } = sizeBytes;
        public string SizeText => SizeBytes >= 0 ? SshLogService.HumanBytes(SizeBytes) : "";
        public string State {
            get => state;
            set {
                if (state == value) return;
                state = value;
                Changed(nameof(State));
                Changed(nameof(StateBg));
                Changed(nameof(StateFg));
            }
        }
        public string Detail {
            get => detail;
            set { if (detail == value) return; detail = value; Changed(nameof(Detail)); }
        }
        public Brush StateBg => State switch {
            "完成" => BrushCache.OkBg,
            "下载中" => BrushCache.RunBg,
            "失败" => BrushCache.ErrBg,
            _ => BrushCache.WaitBg
        };
        public Brush StateFg => State switch {
            "完成" => BrushCache.OkFg,
            "下载中" => BrushCache.RunFg,
            "失败" => BrushCache.ErrFg,
            _ => BrushCache.WaitFg
        };
        void Changed(string prop) => PropertyChanged?.Invoke(this, new(prop));
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    sealed class SshLocalRow : INotifyPropertyChanged {
        bool isExpanded;
        public string Name { get; init; } = "";
        public string FullPath { get; init; } = "";
        public string Kind { get; init; } = "";
        public string SizeSummary { get; init; } = "";
        public string ModifiedText { get; init; } = "";
        public bool IsFolder { get; init; }
        public bool IsChild { get; init; }
        public bool IsNewest { get; init; }
        public string? ParentFolderPath { get; init; }
        public bool IsExpanded {
            get => isExpanded;
            set {
                if (isExpanded == value) return;
                isExpanded = value;
                PropertyChanged?.Invoke(this, new(nameof(IsExpanded)));
                PropertyChanged?.Invoke(this, new(nameof(ChevronText)));
            }
        }
        public string ChevronText => IsFolder ? (IsExpanded ? "▾" : "▸") : "";
        public Visibility ChevronVisibility => IsFolder ? Visibility.Visible : Visibility.Hidden;
        public Visibility NewBadgeVisibility => IsNewest ? Visibility.Visible : Visibility.Collapsed;
        public Visibility LocateVisibility => IsChild ? Visibility.Collapsed : Visibility.Visible;
        public Thickness NamePadding => IsChild ? new(24, 0, 4, 0) : new(2, 0, 4, 0);
        public FontWeight NameWeight => IsFolder ? FontWeights.Medium : FontWeights.Normal;
        public string ActionText => IsChild ? "打开单文件" : "打开分析";
        public Brush KindBg => Kind switch {
            "日志目录" => BrushCache.OkBg,
            "快照" or "独立快照" => BrushCache.RunBg,
            _ => BrushCache.WaitBg
        };
        public Brush KindFg => Kind switch {
            "日志目录" => BrushCache.OkFg,
            "快照" or "独立快照" => BrushCache.RunFg,
            _ => BrushCache.WaitFg
        };
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    static class BrushCache {
        public static readonly Brush OkBg = Freeze("#E1F4F0");
        public static readonly Brush OkFg = Freeze("#075F55");
        public static readonly Brush RunBg = Freeze("#E5F2FA");
        public static readonly Brush RunFg = Freeze("#0E6BA8");
        public static readonly Brush ErrBg = Freeze("#FDEEEE");
        public static readonly Brush ErrFg = Freeze("#B83A3A");
        public static readonly Brush WaitBg = Freeze("#F1F5F4");
        public static readonly Brush WaitFg = Freeze("#5A737E");
        static SolidColorBrush Freeze(string hex) {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }
    }

    readonly ObservableCollection<SshTransferRow> sshTransferRows = [];
    readonly Dictionary<int, SshTransferRow> sshTransferByIndex = [];
    readonly ObservableCollection<SshLocalRow> sshLocalRows = [];
    readonly ConcurrentQueue<SshTransferEvent> sshEventQueue = new();
    readonly Queue<(double TimeSec, long Traffic)> sshRateSamples = new();
    readonly HashSet<string> sshExpandedFolders = new(StringComparer.OrdinalIgnoreCase);

    LogsRootResolution sshDefaultLogs = new(Path.Combine(AppContext.BaseDirectory, "Logs"), false, null);
    LocalLogsSnapshot sshLocalSnapshot = new("", [], []);
    SshDownloadProgress sshProgress = new();
    CancellationTokenSource? sshCts;
    DispatcherTimer? sshTickTimer;
    Stopwatch sshRateClock = Stopwatch.StartNew();
    string? sshLastBatchDirectory;
    string? sshNewestBatchDirectory;
    string? sshSavedLocalRoot;
    bool sshRunning;
    bool sshInitializing;
    int sshLocalScanVersion;

    internal bool SshRunning => sshRunning;

    void InitializeSsh() {
        sshInitializing = true;
        try {
            sshDefaultLogs = SshLogService.ResolveDefaultLogsDirectory(AppContext.BaseDirectory);
            SshAddressBox.Text = SshLogService.DefaultEndpointText;
            SshRemoteBox.Text = SshLogService.DefaultRemoteRoot;
            SshLocalBox.Text = sshDefaultLogs.Path;
            SshThreadsPicker.ItemsSource = new[] { 1, 2, 3, 4, 5, 6, 7, 8 };
            SshThreadsPicker.SelectedItem = SshLogService.DefaultThreads;
            SshTransferGrid.ItemsSource = sshTransferRows;
            SshLocalGrid.ItemsSource = sshLocalRows;
            UpdateSshFallbackBanner();
            UpdateSshPinHint();
            SetSshPhase("等待开始", "idle");
            UpdateSshRunningState(false);

            sshTickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            sshTickTimer.Tick += (_, _) => DrainSshEvents(live: sshRunning);
        } finally {
            sshInitializing = false;
        }
    }

    void ApplySshConfiguration(string? address, string? remoteRoot, string? localRoot, int? threads) {
        sshInitializing = true;
        try {
            if (!string.IsNullOrWhiteSpace(address)) SshAddressBox.Text = address.Trim();
            if (!string.IsNullOrWhiteSpace(remoteRoot)) SshRemoteBox.Text = remoteRoot.Trim();
            if (!string.IsNullOrWhiteSpace(localRoot)) {
                sshSavedLocalRoot = localRoot.Trim();
                SshLocalBox.Text = sshSavedLocalRoot;
            }
            if (threads is >= 1 and <= 8) SshThreadsPicker.SelectedItem = threads.Value;
            UpdateSshFallbackBanner();
            UpdateSshPinHint();
        } finally {
            sshInitializing = false;
        }
    }

    internal string GetActiveLogsDirectory() {
        string text = SshLocalBox?.Text?.Trim() ?? "";
        if (text.Length > 0) {
            try {
                return SshLogService.NormalizeLocalDirectory(text, AppContext.BaseDirectory);
            } catch (ArgumentException) { }
        }
        return sshDefaultLogs.Path;
    }

    internal string GetOpenLogsInitialDirectory() {
        string active = GetActiveLogsDirectory();
        try {
            if (!Directory.Exists(active)) Directory.CreateDirectory(active);
            if (Directory.Exists(active)) return active;
        } catch (Exception) { }
        string? parent = Path.GetDirectoryName(active);
        if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent)) return parent;
        return AppContext.BaseDirectory;
    }

    void UpdateSshFallbackBanner() {
        if (SshFallbackBanner is null) return;
        string current = GetActiveLogsDirectory();
        bool show = sshDefaultLogs.FellBack &&
                    string.Equals(current, sshDefaultLogs.Path, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(sshDefaultLogs.Notice);
        SshFallbackBanner.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) SshFallbackText.Text = sshDefaultLogs.Notice;
    }

    void UpdateSshPinHint() {
        if (SshPinHintText is null) return;
        try {
            var ep = SshLogService.ParseEndpoint(SshAddressBox.Text);
            string pinPath = SshLogService.ResolvePinPath(GetActiveLogsDirectory(), ep);
            string where = pinPath.StartsWith(GetActiveLogsDirectory(), StringComparison.OrdinalIgnoreCase)
                ? @"Logs\.ssh-pins"
                : Path.GetDirectoryName(pinPath) ?? "";
            SshPinHintText.Text = File.Exists(pinPath)
                ? $"指纹校验：已固定（{where}）"
                : $"指纹校验：首次连接需核对（将保存至 {where}）";
        } catch (ArgumentException) {
            SshPinHintText.Text = "指纹校验：请先填写有效 SSH 地址";
        }
    }

    void SshConfigInputChanged(object sender, RoutedEventArgs e) {
        if (sshInitializing || sshRunning) return;
        UpdateSshFallbackBanner();
        UpdateSshPinHint();
        if (ReferenceEquals(sender, SshLocalBox)) {
            string trimmed = SshLocalBox.Text.Trim();
            sshSavedLocalRoot = trimmed.Length == 0 || string.Equals(trimmed, sshDefaultLogs.Path, StringComparison.OrdinalIgnoreCase)
                ? null : trimmed;
            if (SshNav?.IsChecked == true) _ = RefreshLocalLogsAsync();
        }
        SaveConfiguration();
    }

    void SshThreadsChanged(object sender, SelectionChangedEventArgs e) {
        if (sshInitializing || sshRunning) return;
        SaveConfiguration();
    }

    void SshPasswordKeyDown(object sender, KeyEventArgs e) {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        StartSshDownload(sender, new RoutedEventArgs());
    }

    void BrowseSshDirectory(object sender, RoutedEventArgs e) {
        if (sshRunning) return;
        var dlg = new OpenFolderDialog {
            Title = "选择日志下载目录",
            InitialDirectory = GetOpenLogsInitialDirectory()
        };
        if (dlg.ShowDialog(this) != true) return;
        SshLocalBox.Text = dlg.FolderName;
        sshSavedLocalRoot = dlg.FolderName;
        UpdateSshFallbackBanner();
        UpdateSshPinHint();
        SaveConfiguration();
        _ = RefreshLocalLogsAsync();
    }

    void RestoreDefaultSshDirectory(object sender, RoutedEventArgs e) {
        if (sshRunning) return;
        sshDefaultLogs = SshLogService.ResolveDefaultLogsDirectory(AppContext.BaseDirectory);
        sshSavedLocalRoot = null;
        SshLocalBox.Text = sshDefaultLogs.Path;
        UpdateSshFallbackBanner();
        UpdateSshPinHint();
        SaveConfiguration();
        _ = RefreshLocalLogsAsync();
    }

    void SetSshPhase(string text, string mode) {
        SshPhaseText.Text = text;
        (SshPhasePill.Background, SshPhaseText.Foreground) = mode switch {
            "running" => (BrushCache.RunBg, BrushCache.RunFg),
            "done" => (BrushCache.OkBg, BrushCache.OkFg),
            "error" => (BrushCache.ErrBg, BrushCache.ErrFg),
            _ => (BrushCache.WaitBg, BrushCache.WaitFg)
        };
    }

    void UpdateSshRunningState(bool running) {
        sshRunning = running;
        SshAddressBox.IsEnabled = !running;
        SshRemoteBox.IsEnabled = !running;
        SshPasswordBox.IsEnabled = !running;
        SshLocalBox.IsEnabled = !running;
        SshBrowseButton.IsEnabled = !running;
        SshDefaultDirButton.IsEnabled = !running;
        SshSuffixBox.IsEnabled = !running;
        SshThreadsPicker.IsEnabled = !running;
        SshStartButton.IsEnabled = !running;
        SshCancelButton.IsEnabled = running;
        SshActiveDot.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        SshOpenBatchButton.IsEnabled = !running && !string.IsNullOrWhiteSpace(sshLastBatchDirectory) && Directory.Exists(sshLastBatchDirectory);
        SshExploreBatchButton.IsEnabled = (!string.IsNullOrWhiteSpace(sshLastBatchDirectory) && Directory.Exists(sshLastBatchDirectory)) || Directory.Exists(GetActiveLogsDirectory());
    }

    async void StartSshDownload(object sender, RoutedEventArgs e) {
        if (sshRunning) return;
        string password = SshPasswordBox.Password;
        if (string.IsNullOrEmpty(password)) {
            SetSshPhase("请输入 SSH 密码", "error");
            SshPasswordBox.Focus();
            return;
        }

        SshEndpoint endpoint;
        string remoteRoot, localBase;
        try {
            endpoint = SshLogService.ParseEndpoint(SshAddressBox.Text);
        } catch (ArgumentException ex) {
            SetSshPhase(ex.Message, "error");
            SshAddressBox.Focus();
            return;
        }
        try {
            remoteRoot = SshLogService.ValidateRemoteRoot(SshRemoteBox.Text);
        } catch (ArgumentException ex) {
            SetSshPhase(ex.Message, "error");
            SshRemoteBox.Focus();
            return;
        }
        try {
            localBase = SshLogService.NormalizeLocalDirectory(SshLocalBox.Text, AppContext.BaseDirectory);
        } catch (ArgumentException ex) {
            SetSshPhase(ex.Message, "error");
            SshLocalBox.Focus();
            return;
        }

        string batchDir;
        try {
            batchDir = SshLogService.ReserveBatchDirectory(localBase, DateTime.Now, SshSuffixBox.Text);
        } catch (ArgumentException ex) {
            SetSshPhase($"目录名称无效：{ex.Message}", "error");
            SshSuffixBox.Focus();
            return;
        } catch (Exception ex) {
            SetSshPhase("无法创建下载目录", "error");
            MessageBox.Show(this, $"无法创建下载目录：\n{ex.Message}", "SSH 下载", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        int threads = SshThreadsPicker.SelectedItem is int t ? t : SshLogService.DefaultThreads;
        string pinPath = SshLogService.ResolvePinPath(localBase, endpoint);
        var config = new SshDownloadConfig(endpoint, remoteRoot, batchDir, pinPath, threads);

        sshLastBatchDirectory = batchDir;
        SshBatchPathText.Text = batchDir;
        SshBatchPathText.ToolTip = batchDir;
        SshPasswordBox.Password = "";
        while (sshEventQueue.TryDequeue(out _)) { }
        sshTransferRows.Clear();
        sshTransferByIndex.Clear();
        sshProgress = new();
        sshRateSamples.Clear();
        sshRateClock.Restart();
        SshProgressBar.IsIndeterminate = true;
        SshProgressBar.Value = 0;
        SshPercentText.Text = "0.0%";
        SshRateText.Text = "0 B/s";
        SshCountText.Text = "0 / 0";
        SshBytesText.Text = "0 B / 0 B";
        SetSshPhase("正在连接 SSH…", "running");
        UpdateSshRunningState(true);
        Status.Text = $"SSH 正在连接 {endpoint.HostAndPort}…";

        sshCts?.Dispose();
        var cts = new CancellationTokenSource();
        sshCts = cts;
        sshTickTimer?.Start();

        SshDownloadSummary summary;
        try {
            summary = await SshLogService.RunDownloadAsync(
                config,
                password,
                sshProgress,
                ev => sshEventQueue.Enqueue(ev),
                fp => ConfirmSshFingerprintOnUi(endpoint.HostAndPort, fp),
                cts.Token);
        } finally {
            password = "";
        }

        sshTickTimer?.Stop();
        DrainSshEvents(live: false);
        SshProgressBar.IsIndeterminate = false;
        UpdateSshProgressDisplay(live: false);
        SshRateText.Text = "—";
        UpdateSshRunningState(false);
        UpdateSshPinHint();

        if (summary.Cancelled) {
            foreach (var row in sshTransferRows.Where(r => r.State == "等待")) row.State = "未开始";
            SetSshPhase($"已取消 · 保留 {summary.Snapshot.OkFiles} 个已完成文件", "idle");
            Status.Text = $"SSH 下载已取消，保留 {summary.Snapshot.OkFiles} 个已完成文件。";
        } else if (!string.IsNullOrWhiteSpace(summary.ErrorMessage)) {
            SetSshPhase("下载未完成 · 请查看错误详情", "error");
            Status.Text = $"SSH 下载失败：{summary.ErrorMessage}";
            MessageBox.Show(this, summary.ErrorMessage, "SSH 下载", MessageBoxButton.OK, MessageBoxImage.Error);
        } else if (summary.ScanIssues > 0 || summary.Snapshot.FailedFiles > 0) {
            int fails = summary.ScanIssues + summary.Snapshot.FailedFiles;
            SetSshPhase($"未全部完成 · {summary.Snapshot.OkFiles} 个完成 · {fails} 项失败", "error");
            Status.Text = $"SSH 下载部分失败：{summary.Snapshot.OkFiles} 个完成，{fails} 项失败。";
            sshNewestBatchDirectory = summary.BatchDirectory;
        } else {
            string doneText = summary.Snapshot.TotalFiles > 0 ? "下载完成" : "远程目录没有可下载的普通文件";
            SetSshPhase(doneText, "done");
            Status.Text = summary.Snapshot.TotalFiles > 0
                ? $"SSH 下载完成：{summary.Snapshot.OkFiles} 个文件（{SshLogService.HumanBytes(summary.Snapshot.TotalBytes)}），可点击「立即打开本批分析」"
                : "SSH 扫描完成：远程目录没有可下载的普通文件。";
            if (summary.Snapshot.TotalFiles > 0) sshNewestBatchDirectory = summary.BatchDirectory;
        }

        UpdateSshRunningState(false);
        await RefreshLocalLogsAsync();
    }

    bool ConfirmSshFingerprintOnUi(string hostPort, string fingerprint) {
        return Dispatcher.Invoke(() => {
            if (sshCts?.IsCancellationRequested == true) return false;
            var res = MessageBox.Show(
                this,
                $"首次连接 {hostPort}。请向设备管理员核对以下 SSH 指纹。\n\n{fingerprint}\n\n只有确认一致后才选「是」，之后才会发送密码。",
                "核对 SSH 服务器指纹",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            return res == MessageBoxResult.Yes;
        });
    }

    void CancelSshDownload(object sender, RoutedEventArgs e) {
        if (!sshRunning || sshCts is null || sshCts.IsCancellationRequested) return;
        sshCts.Cancel();
        SetSshPhase("正在取消…", "idle");
        SshCancelButton.IsEnabled = false;
    }

    void DrainSshEvents(bool live) {
        for (int n = 0; n < 400 && sshEventQueue.TryDequeue(out var ev); n++) {
            switch (ev.Kind) {
                case "phase":
                    if (sshCts?.IsCancellationRequested != true) SetSshPhase(ev.Detail, "running");
                    break;
                case "queued":
                    var row = new SshTransferRow(ev.Index, ev.Name, ev.Size);
                    sshTransferRows.Add(row);
                    sshTransferByIndex[ev.Index] = row;
                    break;
                case "file":
                    if (sshTransferByIndex.TryGetValue(ev.Index, out var target)) {
                        target.State = ev.State;
                        target.Detail = ev.Detail;
                    }
                    break;
                case "issue":
                case "skip":
                    var special = new SshTransferRow(-1, ev.Name, -1) { State = ev.State, Detail = ev.Detail };
                    sshTransferRows.Add(special);
                    break;
            }
        }
        UpdateSshProgressDisplay(live);
    }

    void UpdateSshProgressDisplay(bool live) {
        var s = sshProgress.Snapshot();
        if (live) {
            double now = sshRateClock.Elapsed.TotalSeconds;
            sshRateSamples.Enqueue((now, s.TrafficBytes));
            while (sshRateSamples.Count > 1 && now - sshRateSamples.Peek().TimeSec > 1.6)
                sshRateSamples.Dequeue();
            var first = sshRateSamples.Peek();
            double dt = now - first.TimeSec;
            double speed = dt > 0.05 ? (s.TrafficBytes - first.Traffic) / dt : 0d;
            SshRateText.Text = SshLogService.HumanBytes(speed) + "/s";
        }
        if (s.Planned) {
            if (SshProgressBar.IsIndeterminate) SshProgressBar.IsIndeterminate = false;
            SshProgressBar.Value = s.Percent;
            SshPercentText.Text = $"{s.Percent:F1}%";
            SshCountText.Text = $"{s.OkFiles} / {s.TotalFiles}";
            SshBytesText.Text = $"{SshLogService.HumanBytes(s.DownloadedBytes)} / {SshLogService.HumanBytes(s.TotalBytes)}";
            if (live && SshNav?.IsChecked != true)
                Status.Text = $"SSH 后台下载中：{s.OkFiles}/{s.TotalFiles} 个文件（{s.Percent:F1}% · {SshRateText.Text}）";
        }
    }

    void SshTransferRowDoubleClick(object sender, MouseButtonEventArgs e) {
        if (SshTransferGrid.SelectedItem is not SshTransferRow row) return;
        string sizeText = string.IsNullOrEmpty(row.SizeText) ? "—" : row.SizeText;
        string body = $"{row.Name}\n\n大小：{sizeText}\n状态：{row.State}" +
                      (string.IsNullOrWhiteSpace(row.Detail) ? "" : $"\n\n{row.Detail}");
        MessageBox.Show(this, body, "文件详情", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    async void OpenLastSshBatch(object sender, RoutedEventArgs e) {
        if (string.IsNullOrWhiteSpace(sshLastBatchDirectory) || !Directory.Exists(sshLastBatchDirectory)) return;
        TrendNav.IsChecked = true;
        await Load(sshLastBatchDirectory);
    }

    void ExploreLastSshBatch(object sender, RoutedEventArgs e) {
        string target = !string.IsNullOrWhiteSpace(sshLastBatchDirectory) && Directory.Exists(sshLastBatchDirectory)
            ? sshLastBatchDirectory
            : GetOpenLogsInitialDirectory();
        OpenInExplorer(target, selectItem: false);
    }

    void ExploreLocalLogsRoot(object sender, RoutedEventArgs e) {
        string root = GetOpenLogsInitialDirectory();
        OpenInExplorer(root, selectItem: false);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    static extern IntPtr ILFindLastID(IntPtr pidl);

    [DllImport("shell32.dll")]
    static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, [MarshalAs(UnmanagedType.LPArray)] IntPtr[]? apidl, uint dwFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr ShellExecuteW(IntPtr hwnd, string? lpOperation, string lpFile, string? lpParameters, string? lpDirectory, int nShowCmd);

    [DllImport("ole32.dll")]
    static extern void CoTaskMemFree(IntPtr pv);

    static bool TryOpenFolderViaShellCom(string folderPath) {
        var shellType = Type.GetTypeFromProgID("Shell.Application");
        if (shellType is null) return false;
        object? shell = null;
        try {
            shell = Activator.CreateInstance(shellType);
            if (shell is null) return false;
            shellType.InvokeMember("Open", BindingFlags.InvokeMethod, null, shell, [folderPath]);
            return true;
        } finally {
            if (shell is not null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
        }
    }

    static bool TrySelectItemViaShellApi(string fullPath) {
        string? parentDir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(parentDir)) return false;
        IntPtr parentPidl = IntPtr.Zero, itemPidl = IntPtr.Zero;
        try {
            if (SHParseDisplayName(parentDir, IntPtr.Zero, out parentPidl, 0, out _) != 0 || parentPidl == IntPtr.Zero)
                return false;
            if (SHParseDisplayName(fullPath, IntPtr.Zero, out itemPidl, 0, out _) != 0 || itemPidl == IntPtr.Zero)
                return false;
            IntPtr childRel = ILFindLastID(itemPidl);
            if (childRel == IntPtr.Zero) return false;
            return SHOpenFolderAndSelectItems(parentPidl, 1, [childRel], 0) == 0;
        } finally {
            if (itemPidl != IntPtr.Zero) CoTaskMemFree(itemPidl);
            if (parentPidl != IntPtr.Zero) CoTaskMemFree(parentPidl);
        }
    }

    void OpenInExplorer(string targetPath, bool selectItem) {
        string cleanPath;
        try {
            cleanPath = SshLogService.NormalizeExplorerPath(targetPath);
        } catch (Exception ex) {
            Status.Text = $"路径无效：{ex.Message}";
            MessageBox.Show(this, $"无法打开目录，路径无效：\n{ex.Message}", "本地 Logs 目录", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!File.Exists(cleanPath) && !Directory.Exists(cleanPath)) {
            MessageBox.Show(this, $"目录还不存在：\n{cleanPath}\n\n首次开始下载或手动创建后会显示。", "本地 Logs 目录", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Use in-process Windows Shell COM IPC to ask the existing desktop Explorer to open/select
        // without spawning a child explorer.exe process (avoids 0xc0000142 under strict endpoint policies).
        string? lastError = null;
        if (selectItem) {
            try {
                if (TrySelectItemViaShellApi(cleanPath)) return;
            } catch (Exception ex) {
                lastError = ex.Message;
            }
            string? parentDir = Path.GetDirectoryName(cleanPath);
            if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir)) {
                try {
                    if (TryOpenFolderViaShellCom(parentDir)) return;
                } catch (Exception ex) {
                    lastError = ex.Message;
                }
            }
        } else {
            try {
                if (TryOpenFolderViaShellCom(cleanPath)) return;
            } catch (Exception ex) {
                lastError = ex.Message;
            }
            try {
                if (TrySelectItemViaShellApi(cleanPath)) return;
            } catch (Exception ex) {
                lastError = ex.Message;
            }
        }

        try {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            string openDir = File.Exists(cleanPath) ? (Path.GetDirectoryName(cleanPath) ?? cleanPath) : cleanPath;
            long code = ShellExecuteW(hwnd, "open", openDir, null, null, 5).ToInt64();
            if (code > 32) return;
            lastError = $"ShellExecuteW 返回错误码 {code}";
        } catch (Exception ex) {
            lastError = ex.Message;
        }

        Status.Text = $"无法打开资源管理器：{lastError ?? "未知错误"}";
        MessageBox.Show(this, $"无法打开资源管理器：{lastError ?? "未知错误"}\n\n路径：{cleanPath}", "打开资源管理器失败", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    internal async Task RefreshLocalLogsAsync() {
        string root = GetActiveLogsDirectory();
        int version = ++sshLocalScanVersion;
        if (SshLocalRootChip is not null) {
            SshLocalRootChip.Text = root;
            SshLocalRootChip.ToolTip = root;
        }
        var snapshot = await Task.Run(() => LocalLogsScanner.Scan(root));
        if (version != sshLocalScanVersion) return;
        sshLocalSnapshot = snapshot;
        RebuildLocalLogsRows();
    }

    void RebuildLocalLogsRows() {
        sshLocalRows.Clear();
        string q = SshLocalFilterBox?.Text?.Trim() ?? "";
        int folderCount = 0, standaloneCount = 0;

        foreach (var folder in sshLocalSnapshot.Folders) {
            bool folderMatch = q.Length == 0 || folder.Name.Contains(q, StringComparison.OrdinalIgnoreCase);
            var matchedFiles = q.Length == 0
                ? folder.Files
                : folder.Files.Where(f => f.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (!folderMatch && matchedFiles.Length == 0) continue;

            folderCount++;
            bool expanded = q.Length > 0
                ? matchedFiles.Length > 0 && !folderMatch
                : sshExpandedFolders.Contains(folder.FullPath);
            bool isNewest = !string.IsNullOrWhiteSpace(sshNewestBatchDirectory) &&
                            string.Equals(folder.FullPath, sshNewestBatchDirectory, StringComparison.OrdinalIgnoreCase);

            var folderRow = new SshLocalRow {
                Name = folder.Name,
                FullPath = folder.FullPath,
                Kind = "日志目录",
                SizeSummary = folder.FileCount > 0 ? $"{folder.FileCount} 个 · {SshLogService.HumanBytes(folder.TotalBytes)}" : "空目录",
                ModifiedText = folder.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                IsFolder = true,
                IsNewest = isNewest,
                IsExpanded = expanded
            };
            sshLocalRows.Add(folderRow);

            if (expanded) {
                var children = folderMatch ? folder.Files : matchedFiles;
                foreach (var child in children) {
                    sshLocalRows.Add(new SshLocalRow {
                        Name = child.Name,
                        FullPath = child.FullPath,
                        Kind = child.Kind,
                        SizeSummary = SshLogService.HumanBytes(child.SizeBytes),
                        ModifiedText = child.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                        IsChild = true,
                        ParentFolderPath = folder.FullPath
                    });
                }
            }
        }

        foreach (var file in sshLocalSnapshot.StandaloneFiles) {
            if (q.Length > 0 && !file.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            standaloneCount++;
            sshLocalRows.Add(new SshLocalRow {
                Name = file.Name,
                FullPath = file.FullPath,
                Kind = file.Kind,
                SizeSummary = SshLogService.HumanBytes(file.SizeBytes),
                ModifiedText = file.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            });
        }

        SshLocalSummaryText.Text = folderCount == 0 && standaloneCount == 0
            ? (Directory.Exists(sshLocalSnapshot.RootPath) ? "当前目录暂无日志文件" : "目录尚未创建（下载后自动生成）")
            : $"{folderCount} 个日志目录 · {standaloneCount} 个独立日志（双击行或点击右侧按钮打开分析）";
        SshLocalExpandAllButton.Content = sshLocalSnapshot.Folders.Length > 0 &&
                                          sshLocalSnapshot.Folders.All(f => sshExpandedFolders.Contains(f.FullPath))
            ? "折叠全部" : "展开全部";
        SshLocalExpandAllButton.IsEnabled = sshLocalSnapshot.Folders.Length > 0;
    }

    void SshLocalFilterChanged(object sender, TextChangedEventArgs e) => RebuildLocalLogsRows();
    void RefreshLocalLogsClick(object sender, RoutedEventArgs e) => _ = RefreshLocalLogsAsync();

    void ToggleLocalFolderRow(object sender, RoutedEventArgs e) {
        if ((sender as FrameworkElement)?.Tag is not SshLocalRow row || !row.IsFolder) return;
        if (!sshExpandedFolders.Add(row.FullPath)) sshExpandedFolders.Remove(row.FullPath);
        RebuildLocalLogsRows();
    }

    void ToggleExpandAllLocalLogs(object sender, RoutedEventArgs e) {
        if (sshLocalSnapshot.Folders.Length == 0) return;
        bool allOpen = sshLocalSnapshot.Folders.All(f => sshExpandedFolders.Contains(f.FullPath));
        sshExpandedFolders.Clear();
        if (!allOpen) foreach (var f in sshLocalSnapshot.Folders) sshExpandedFolders.Add(f.FullPath);
        RebuildLocalLogsRows();
    }

    async void OpenLocalLogButtonClick(object sender, RoutedEventArgs e) {
        if ((sender as FrameworkElement)?.Tag is not SshLocalRow row) return;
        await OpenLocalLogRowAsync(row);
    }

    void LocateLocalLogButtonClick(object sender, RoutedEventArgs e) {
        if ((sender as FrameworkElement)?.Tag is not SshLocalRow row) return;
        OpenInExplorer(row.FullPath, selectItem: true);
    }

    async void SshLocalGridDoubleClick(object sender, MouseButtonEventArgs e) {
        if (e.OriginalSource is DependencyObject origin) {
            for (var cur = origin; cur is not null; cur = VisualTreeHelper.GetParent(cur)) {
                if (cur is System.Windows.Controls.Primitives.ButtonBase) return;
                if (cur is DataGridRow { Item: SshLocalRow row }) {
                    await OpenLocalLogRowAsync(row);
                    return;
                }
            }
        }
    }

    async Task OpenLocalLogRowAsync(SshLocalRow row) {
        if (!Directory.Exists(row.FullPath) && !File.Exists(row.FullPath)) {
            Status.Text = "所选日志已不存在，正在刷新列表…";
            await RefreshLocalLogsAsync();
            return;
        }
        TrendNav.IsChecked = true;
        await Load(row.FullPath);
    }

    internal void PreviewSshDemo(string logsRoot, bool simulateDownloading, bool simulateFallback) {
        sshInitializing = true;
        try {
            if (simulateFallback) {
                sshDefaultLogs = new(logsRoot, true, $@"安装目录 C:\Program Files\IMTS_LogViewer\Logs 无写入权限，已自动切换至 {logsRoot}（可点击「浏览…」自定义）");
            } else {
                sshDefaultLogs = new(logsRoot, false, null);
            }
            SshLocalBox.Text = logsRoot;
            SshSuffixBox.Text = "配对超声波";
            UpdateSshFallbackBanner();
            UpdateSshPinHint();
        } finally {
            sshInitializing = false;
        }

        sshTransferRows.Clear();
        sshTransferByIndex.Clear();
        if (simulateDownloading) {
            sshLastBatchDirectory = Path.Combine(logsRoot, "2026-12-05_05-40-12_配对超声波");
            SshBatchPathText.Text = sshLastBatchDirectory;
            SetSshPhase("正在下载 · 4 线程", "running");
            SshProgressBar.IsIndeterminate = false;
            SshProgressBar.Value = 68.4;
            SshPercentText.Text = "68.4%";
            SshRateText.Text = "18.6 MiB/s";
            SshCountText.Text = "12 / 18";
            SshBytesText.Text = "256.4 MiB / 374.8 MiB";
            sshTransferRows.Add(new(0, "rec_29.txt", 21_810_380) { State = "完成", Detail = "已写入并校验完整字节" });
            sshTransferRows.Add(new(1, "rec_30.txt", 21_810_380) { State = "完成", Detail = "已写入并校验完整字节" });
            sshTransferRows.Add(new(2, "rec_31.txt", 21_810_380) { State = "下载中", Detail = "通道 #2 · 并发读取中…" });
            sshTransferRows.Add(new(3, "rec_32.txt", 21_810_380) { State = "下载中", Detail = "通道 #4 · 并发读取中…" });
            sshTransferRows.Add(new(4, "log_1.txt", 4_404_019) { State = "等待", Detail = "" });
            UpdateSshRunningState(true);
        } else {
            SshBatchPathText.Text = "开始下载时自动生成批次子目录";
            SetSshPhase("等待开始", "idle");
            SshProgressBar.IsIndeterminate = false;
            SshProgressBar.Value = 0;
            SshPercentText.Text = "0.0%";
            SshRateText.Text = "—";
            SshCountText.Text = "0 / 0";
            SshBytesText.Text = "0 B / 0 B";
            UpdateSshRunningState(false);
        }
        sshLocalScanVersion++;
        sshLocalSnapshot = LocalLogsScanner.Scan(logsRoot);
        if (sshLocalSnapshot.Folders.Length > 0) {
            sshNewestBatchDirectory = sshLocalSnapshot.Folders[0].FullPath;
            sshExpandedFolders.Add(sshLocalSnapshot.Folders[0].FullPath);
        }
        SshLocalRootChip.Text = logsRoot;
        RebuildLocalLogsRows();
    }
}
