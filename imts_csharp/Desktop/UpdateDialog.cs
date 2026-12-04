using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Imts;
using Microsoft.Win32;

namespace Imts.Desktop;

internal sealed class UpdateDialog : Window {
    readonly string currentVersion;
    readonly Action<UpdateInfo?>? onChecked;
    readonly Action? onBeforeRestart;
    readonly Func<UpdateService> serviceFactory;
    readonly StackPanel cardBody = new();
    readonly DockPanel actionBar = new();
    CancellationTokenSource? opCts;
    UpdateDownloadControl? downloadControl;
    UpdateInfo? currentInfo;

    public UpdateDialog(
        Window? owner,
        string currentVersion,
        UpdateInfo? prefetched,
        Action<UpdateInfo?>? onChecked = null,
        Action? onBeforeRestart = null,
        Func<UpdateService>? serviceFactory = null) {
        bool hasOwner = owner is { IsLoaded: true };
        if (hasOwner) Owner = owner;
        this.currentVersion = currentVersion;
        this.onChecked = onChecked;
        this.onBeforeRestart = onBeforeRestart;
        this.serviceFactory = serviceFactory ?? (() => new UpdateService());
        currentInfo = prefetched;

        Title = "检查更新 · IMTS 磁驱日志分析器";
        Width = 492;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = hasOwner ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        ShowInTaskbar = false;
        if (owner is not null) { FontFamily = owner.FontFamily; FontSize = owner.FontSize; }
        Background = (Brush)FindResource("WorkbenchBackground");

        var root = new StackPanel { Margin = new(16) };
        var header = new DockPanel { Margin = new(0, 0, 0, 10) };
        header.Children.Add(new TextBlock {
            Text = $"当前 V{currentVersion}",
            FontFamily = new("Consolas"),
            FontSize = 12,
            Foreground = (Brush)FindResource("Muted"),
            VerticalAlignment = VerticalAlignment.Center
        }.Dock(Dock.Right));
        header.Children.Add(new TextBlock {
            Text = "软件更新",
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("Ink"),
            VerticalAlignment = VerticalAlignment.Center
        });
        root.Children.Add(header);

        root.Children.Add(new Border {
            Background = Brushes.White,
            BorderBrush = (Brush)FindResource("Border"),
            BorderThickness = new(1),
            CornerRadius = new(8),
            Padding = new(14),
            Child = cardBody
        });

        actionBar.Margin = new(0, 12, 0, 0);
        actionBar.LastChildFill = false;
        root.Children.Add(actionBar);
        Content = root;

        Closing += (_, _) => CancelOperation();
        if (prefetched is not null) ShowResult(prefetched);
        else Loaded += (_, _) => _ = RunCheckAsync();
    }

    void CancelOperation() {
        try { opCts?.Cancel(); } catch (ObjectDisposedException) { }
        opCts?.Dispose();
        opCts = null;
        downloadControl?.Dispose();
        downloadControl = null;
    }

    CancellationToken BeginOperation() {
        CancelOperation();
        opCts = new CancellationTokenSource();
        return opCts.Token;
    }

    async Task RunCheckAsync() {
        var token = BeginOperation();
        var (statusText, bar) = ShowCheckingUi("正在直连 GitHub 检查最新版本…");
        var progress = new Progress<UpdateProbeStatus>(p => {
            statusText.Text = p.Detail;
            bar.IsIndeterminate = false;
            bar.Maximum = p.Total;
            bar.Value = p.Step;
        });
        try {
            using var service = serviceFactory();
            var info = await service.CheckAsync(currentVersion, progress, token);
            if (token.IsCancellationRequested) return;
            currentInfo = info;
            onChecked?.Invoke(info);
            ShowResult(info);
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
        } catch (Exception ex) {
            ShowError("未能连接到更新服务器", ex.Message, retryCheck: true);
        }
    }

    (TextBlock Status, ProgressBar Bar) ShowCheckingUi(string initialText) {
        cardBody.Children.Clear();
        actionBar.Children.Clear();
        cardBody.Children.Add(new TextBlock {
            Text = "正在检查 GitHub 最新版本…",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("Ink")
        });
        var detail = new TextBlock {
            Text = initialText,
            FontSize = 12,
            Foreground = (Brush)FindResource("Muted"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new(0, 5, 0, 10)
        };
        cardBody.Children.Add(detail);
        var bar = new ProgressBar {
            Height = 7,
            IsIndeterminate = true,
            Foreground = (Brush)FindResource("Accent"),
            Background = (Brush)FindResource("GridLine"),
            BorderThickness = new(0)
        };
        cardBody.Children.Add(bar);

        var cancel = MakeButton("取消", false);
        cancel.Click += (_, _) => { CancelOperation(); Close(); };
        actionBar.Children.Add(cancel.Dock(Dock.Right));
        return (detail, bar);
    }

    internal void ShowResult(UpdateInfo info) {
        cardBody.Children.Clear();
        actionBar.Children.Clear();
        if (!info.HasUpdate) {
            var row = new DockPanel();
            row.Children.Add(new Border {
                Width = 24, Height = 24, CornerRadius = new(12),
                Background = (Brush)FindResource("AccentSoft"),
                Margin = new(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock {
                    Text = "✓", FontWeight = FontWeights.Bold, FontSize = 13,
                    Foreground = (Brush)FindResource("Accent"),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            }.Dock(Dock.Left));
            var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            infoStack.Children.Add(new TextBlock {
                Text = $"当前已是最新版本（V{info.CurrentVersion}）",
                FontSize = 14, FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("Ink")
            });
            infoStack.Children.Add(new TextBlock {
                Text = $"远端最新 Release：{info.Tag}  ·  线路：{info.SourceLabel}",
                FontSize = 12, Foreground = (Brush)FindResource("Muted"), Margin = new(0, 3, 0, 0)
            });
            row.Children.Add(infoStack);
            cardBody.Children.Add(row);

            var close = MakeButton("关闭", true);
            close.Click += (_, _) => Close();
            var recheck = MakeButton("重新检查", false);
            recheck.Margin = new(0, 0, 8, 0);
            recheck.Click += (_, _) => _ = RunCheckAsync();
            actionBar.Children.Add(close.Dock(Dock.Right));
            actionBar.Children.Add(recheck.Dock(Dock.Right));
            return;
        }

        var top = new DockPanel { Margin = new(0, 0, 0, 10) };
        top.Children.Add(new Border {
            CornerRadius = new(10),
            Background = (Brush)FindResource("AccentSoft"),
            Padding = new(8, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock {
                Text = $"线路：{info.SourceLabel}",
                FontSize = 11.5, FontWeight = FontWeights.Medium,
                Foreground = (Brush)FindResource("AccentText")
            }
        }.Dock(Dock.Right));
        var heading = new StackPanel();
        heading.Children.Add(new TextBlock {
            Text = $"发现新版本 V{info.LatestVersion}",
            FontSize = 14.5, FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("Accent")
        });
        heading.Children.Add(new TextBlock {
            Text = $"当前 V{info.CurrentVersion}  →  {info.Tag}",
            FontFamily = new("Consolas, Microsoft YaHei UI"),
            FontSize = 12, Foreground = (Brush)FindResource("Muted"), Margin = new(0, 2, 0, 0)
        });
        top.Children.Add(heading);
        cardBody.Children.Add(top);

        string notesText = string.IsNullOrWhiteSpace(info.Notes) ? "包含最新功能改进与问题修复。" : info.Notes;
        cardBody.Children.Add(new Border {
            Background = (Brush)FindResource("SurfaceSoft"),
            BorderBrush = (Brush)FindResource("GridLine"),
            BorderThickness = new(1),
            CornerRadius = new(6),
            Padding = new(10, 8, 10, 8),
            Margin = new(0, 0, 0, 10),
            Child = new ScrollViewer {
                MaxHeight = 170,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = new TextBlock {
                    Text = notesText,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Foreground = (Brush)FindResource("Ink"),
                    LineHeight = 19
                }
            }
        });

        var meta = new DockPanel();
        meta.Children.Add(new TextBlock {
            Text = info.Sha256 is not null ? "SHA-256 校验就绪 ✓" : "将验证压缩包完整性",
            FontFamily = new("Consolas, Microsoft YaHei UI"),
            FontSize = 11.5,
            Foreground = (Brush)FindResource("AccentText")
        }.Dock(Dock.Right));
        string sizeHint = info.Size.HasValue ? $"（{FormatSize(info.Size.Value)}）" : "";
        meta.Children.Add(new TextBlock {
            Text = $"安装包：{info.AssetName}{sizeHint}",
            FontFamily = new("Consolas, Microsoft YaHei UI"),
            FontSize = 11.5,
            Foreground = (Brush)FindResource("Muted")
        });
        cardBody.Children.Add(meta);

        var downloadOnly = MakeButton("仅下载压缩包…", false);
        downloadOnly.Click += (_, _) => _ = RunDownloadAsync(info, applyAndRestart: false);
        actionBar.Children.Add(downloadOnly.Dock(Dock.Left));

        var applyBtn = MakeButton("一键更新并重启", true);
        applyBtn.Click += (_, _) => _ = RunDownloadAsync(info, applyAndRestart: true);
        var laterBtn = MakeButton("稍后提醒", false);
        laterBtn.Margin = new(0, 0, 8, 0);
        laterBtn.Click += (_, _) => Close();
        actionBar.Children.Add(applyBtn.Dock(Dock.Right));
        actionBar.Children.Add(laterBtn.Dock(Dock.Right));
    }

    async Task RunDownloadAsync(UpdateInfo info, bool applyAndRestart) {
        string installDir = AppContext.BaseDirectory;
        string? saveTarget = null;
        if (applyAndRestart && !UpdateService.CanWriteInstallDirectory(installDir)) {
            if (!WorkbenchDialog.Confirm(this, "目录只读提示",
                $"当前程序目录无写权限，无法直接覆盖更新：\n{installDir}\n\n是否改为仅下载 {info.AssetName} 到指定位置手动解压覆盖？",
                "改为下载压缩包"))
                return;
            applyAndRestart = false;
        }
        if (!applyAndRestart) {
            var dialog = new SaveFileDialog {
                Title = "保存更新压缩包",
                Filter = "ZIP 压缩包|*.zip",
                DefaultExt = ".zip",
                FileName = info.AssetName
            };
            if (dialog.ShowDialog(this) != true) return;
            saveTarget = dialog.FileName;
        }

        var token = BeginOperation();
        var control = new UpdateDownloadControl();
        downloadControl = control;
        var ui = ShowDownloadUi(info.AssetName, () => control.SwitchNext());
        var progress = new Progress<UpdateDownloadProgress>(p => ApplyDownloadProgress(ui, info.AssetName, p));

        string localApp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IMTS_LogViewer", "updates");
        string tempUpdates = Path.Combine(Path.GetTempPath(), "IMTS_LogViewer", "updates");
        string installWork = Path.Combine(installDir, ".imts-update");
        string? saveDir = saveTarget is not null ? Path.GetDirectoryName(saveTarget) : null;
        string? downloadTempDir = null;
        try {
            string workRoot = applyAndRestart
                ? UpdateService.ResolveWorkDirectory(installWork, localApp, tempUpdates)
                : (downloadTempDir = UpdateService.ResolveWorkDirectory(
                    saveDir is not null ? Path.Combine(saveDir, $".imts-dl-{Guid.NewGuid():N}") : null,
                    installWork, localApp, tempUpdates));

            using var service = serviceFactory();
            var result = await service.DownloadAsync(info, workRoot, progress, token, control);
            if (token.IsCancellationRequested) return;

            if (!applyAndRestart) {
                File.Move(result.ZipPath, saveTarget!, overwrite: true);
                if (downloadTempDir is not null && Path.GetFileName(downloadTempDir).StartsWith(".imts-dl-", StringComparison.Ordinal)) {
                    try { Directory.Delete(downloadTempDir, true); } catch (Exception) { }
                }
                ShowDownloadOnlyComplete(saveTarget!, result);
                return;
            }

            ui.Title.Text = "正在解压新版并准备重启…";
            ui.SwitchButton.IsEnabled = false;
            ui.Bar.IsIndeterminate = true;
            ui.Detail.Text = "校验通过，保留本机 IMTS_显示配置.json，即将自动重启程序。";
            ui.Note.Visibility = Visibility.Collapsed;
            string stageDir = Path.Combine(workRoot, $"stage-{Guid.NewGuid():N}");
            string scriptPath = Path.Combine(workRoot, $"apply-{Guid.NewGuid():N}.ps1");
            await Task.Run(() => {
                UpdateService.ExtractVerifiedPackage(result.ZipPath, stageDir);
                UpdateService.WriteApplyScript(scriptPath, Environment.ProcessId, stageDir, installDir, "IMTS.LogWorkbench.exe", result.ZipPath);
            }, token);

            string psExe = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (!File.Exists(psExe)) psExe = "powershell.exe";
            onBeforeRestart?.Invoke();
            Process.Start(new ProcessStartInfo {
                FileName = psExe,
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = installDir
            });
            Close();
            Application.Current?.Shutdown();
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            if (downloadTempDir is not null && Path.GetFileName(downloadTempDir).StartsWith(".imts-dl-", StringComparison.Ordinal)) {
                try { Directory.Delete(downloadTempDir, true); } catch (Exception) { }
            }
            if (currentInfo is not null) ShowResult(currentInfo);
        } catch (Exception ex) {
            if (downloadTempDir is not null && Path.GetFileName(downloadTempDir).StartsWith(".imts-dl-", StringComparison.Ordinal)) {
                try { Directory.Delete(downloadTempDir, true); } catch (Exception) { }
            }
            ShowError("更新下载或校验失败", ex.Message, retryCheck: false);
        }
    }

    sealed record DownloadUiRefs(TextBlock Title, TextBlock Pct, ProgressBar Bar, TextBlock Detail, TextBlock Note, Button SwitchButton);

    internal void PreviewDownloading(string assetName, UpdateDownloadProgress sample) {
        var ui = ShowDownloadUi(assetName, () => { });
        ApplyDownloadProgress(ui, assetName, sample);
    }

    static void ApplyDownloadProgress(DownloadUiRefs ui, string assetName, UpdateDownloadProgress p) {
        bool hasNext = p.ChannelIndex < p.ChannelCount;
        ui.SwitchButton.IsEnabled = hasNext && p.Stage is "connecting" or "downloading";
        ui.SwitchButton.ToolTip = hasNext
            ? $"当前第 {p.ChannelIndex}/{p.ChannelCount} 路，点击立即切换下一加速站"
            : "当前已是最后一条备用线路";
        ui.Note.Text = p.Note ?? "";
        ui.Note.Visibility = string.IsNullOrWhiteSpace(p.Note) ? Visibility.Collapsed : Visibility.Visible;

        if (p.Stage == "verifying") {
            ui.Title.Text = "正在校验 SHA-256 与压缩包完整性…";
            ui.Pct.Text = "100%";
            ui.Bar.IsIndeterminate = true;
            ui.Detail.Text = $"线路 {p.ChannelIndex}/{p.ChannelCount}：{p.SourceLabel}  ·  {FormatSize(p.ReceivedBytes)}";
        } else if (p.Stage == "switching") {
            ui.Title.Text = "正在切换下一加速线路…";
            ui.Pct.Text = "";
            ui.Bar.IsIndeterminate = true;
            ui.Detail.Text = $"准备从 {p.SourceLabel} 切换到下一线路…";
        } else if (p.Stage == "connecting") {
            ui.Title.Text = $"正在连接 {p.SourceLabel}…";
            ui.Pct.Text = "";
            ui.Bar.IsIndeterminate = true;
            ui.Detail.Text = $"线路 {p.ChannelIndex}/{p.ChannelCount}  ·  目标文件：{assetName}";
        } else {
            ui.Title.Text = $"正在下载 {assetName}…";
            if (p.TotalBytes is > 0) {
                double pct = Math.Clamp(p.ReceivedBytes * 100.0 / p.TotalBytes.Value, 0, 100);
                ui.Bar.IsIndeterminate = false;
                ui.Bar.Maximum = 100;
                ui.Bar.Value = pct;
                ui.Pct.Text = $"{pct:F0}%";
                ui.Detail.Text = $"线路 {p.ChannelIndex}/{p.ChannelCount}：{p.SourceLabel}  ·  {FormatSize(p.ReceivedBytes)} / {FormatSize(p.TotalBytes.Value)}  ·  {FormatSize((long)p.BytesPerSecond)}/s";
            } else {
                ui.Bar.IsIndeterminate = true;
                ui.Pct.Text = "";
                ui.Detail.Text = $"线路 {p.ChannelIndex}/{p.ChannelCount}：{p.SourceLabel}  ·  已下载 {FormatSize(p.ReceivedBytes)}  ·  {FormatSize((long)p.BytesPerSecond)}/s";
            }
        }
    }

    DownloadUiRefs ShowDownloadUi(string assetName, Action onSwitchNext) {
        cardBody.Children.Clear();
        actionBar.Children.Clear();
        var top = new DockPanel { Margin = new(0, 0, 0, 8) };
        var pct = new TextBlock {
            Text = "0%", FontFamily = new("Consolas"), FontSize = 12,
            FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Accent")
        };
        top.Children.Add(pct.Dock(Dock.Right));
        var title = new TextBlock {
            Text = $"正在下载 {assetName}…",
            FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Ink")
        };
        top.Children.Add(title);
        cardBody.Children.Add(top);

        var bar = new ProgressBar {
            Height = 8, IsIndeterminate = true,
            Foreground = (Brush)FindResource("Accent"),
            Background = (Brush)FindResource("GridLine"),
            BorderThickness = new(0),
            Margin = new(0, 0, 0, 8)
        };
        cardBody.Children.Add(bar);

        var detail = new TextBlock {
            Text = "正在连接最佳线路…",
            FontSize = 12, Foreground = (Brush)FindResource("Muted"),
            TextWrapping = TextWrapping.Wrap
        };
        cardBody.Children.Add(detail);

        var note = new TextBlock {
            FontSize = 11.5, Foreground = (Brush)FindResource("AccentText"),
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 5, 0, 0),
            Visibility = Visibility.Collapsed
        };
        cardBody.Children.Add(note);

        var switchBtn = new Button {
            Content = "切换下一线路",
            Padding = new(11, 5, 11, 5),
            FontSize = 12.5,
            Margin = new(0),
            Style = (Style)FindResource("SoftButton"),
            ToolTip = "当前下载较慢时立即切换到下一加速站"
        };
        switchBtn.Click += (_, _) => onSwitchNext();
        actionBar.Children.Add(switchBtn.Dock(Dock.Left));

        var cancel = MakeButton("取消下载", false);
        cancel.Click += (_, _) => CancelOperation();
        actionBar.Children.Add(cancel.Dock(Dock.Right));
        return new(title, pct, bar, detail, note, switchBtn);
    }

    void ShowDownloadOnlyComplete(string path, UpdateDownloadResult result) {
        cardBody.Children.Clear();
        actionBar.Children.Clear();
        cardBody.Children.Add(new TextBlock {
            Text = "下载并校验完成",
            FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Accent")
        });
        cardBody.Children.Add(new TextBlock {
            Text = $"已保存到：\n{path}\n\n来源：{result.SourceLabel} · {FormatSize(result.Size)}\nSHA-256：{result.Sha256}",
            FontSize = 12, Foreground = (Brush)FindResource("Muted"),
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 0)
        });
        var openFolder = MakeButton("打开所在目录", true);
        openFolder.Click += (_, _) => {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); } catch (Exception) { }
            Close();
        };
        var close = MakeButton("关闭", false);
        close.Margin = new(0, 0, 8, 0);
        close.Click += (_, _) => Close();
        actionBar.Children.Add(openFolder.Dock(Dock.Right));
        actionBar.Children.Add(close.Dock(Dock.Right));
    }

    internal void ShowError(string heading, string message, bool retryCheck) {
        cardBody.Children.Clear();
        actionBar.Children.Clear();
        cardBody.Children.Add(new TextBlock {
            Text = heading,
            FontSize = 14, FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C))
        });
        cardBody.Children.Add(new ScrollViewer {
            MaxHeight = 140,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new(0, 6, 0, 0),
            Content = new TextBlock {
                Text = message,
                FontSize = 12, Foreground = (Brush)FindResource("Muted"),
                TextWrapping = TextWrapping.Wrap
            }
        });
        var close = MakeButton("关闭", false);
        close.Click += (_, _) => Close();
        var retry = MakeButton(retryCheck ? "重试" : "返回", true);
        retry.Margin = new(0, 0, 8, 0);
        retry.Click += (_, _) => {
            if (retryCheck || currentInfo is null) _ = RunCheckAsync();
            else ShowResult(currentInfo);
        };
        actionBar.Children.Add(close.Dock(Dock.Right));
        actionBar.Children.Add(retry.Dock(Dock.Right));
    }

    Button MakeButton(string text, bool primary) => new() {
        Content = primary ? new TextBlock { Text = text, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center } : text,
        Padding = new(13, 5, 13, 5),
        FontSize = 12.5,
        Margin = new(0),
        Style = (Style)FindResource(primary ? "PrimaryButton" : typeof(Button))
    };

    static string FormatSize(long bytes) {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }
}

file static class DockExtensions {
    public static T Dock<T>(this T element, Dock dock) where T : UIElement {
        DockPanel.SetDock(element, dock);
        return element;
    }
}
