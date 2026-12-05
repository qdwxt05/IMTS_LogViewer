using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Imts;
using Microsoft.Win32;

namespace Imts.Desktop;

public sealed class LayoutImportDialog : Window {
    sealed record FilterOption(string Mode, string Caption);

    readonly TextBox verifyLogBox = new() { Height = 28, VerticalContentAlignment = VerticalAlignment.Center };
    readonly ComboBox codesysPicker = new() { Height = 28 };
    readonly ComboBox rootStructPicker = new() { Height = 28, MinWidth = 150 };
    readonly ComboBox packPicker = new() { Height = 28, Width = 78 };
    readonly Border pasteCard = new();
    readonly TextBox pasteBox = new() {
        Height = 148,
        AcceptsReturn = true,
        AcceptsTab = true,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        FontFamily = new("Consolas, Microsoft YaHei UI"),
        FontSize = 12,
        TextWrapping = TextWrapping.NoWrap
    };

    readonly Border progressPanel;
    readonly TextBlock progressText = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
    readonly ProgressBar progressBar = new() { Height = 6, IsIndeterminate = true, Margin = new(0, 8, 0, 0) };
    readonly Button cancelOpButton = new() { Content = "取消解析", Height = 26, Padding = new(10, 0, 10, 0) };

    readonly Border verifyBanner;
    readonly TextBlock verifyTitle = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock verifyDetail = new() { FontSize = 12, Margin = new(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap };
    readonly TextBlock highlightsText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, LineHeight = 19 };
    readonly ComboBox diffFilterPicker = new() { Height = 26, MinWidth = 140, DisplayMemberPath = nameof(FilterOption.Caption) };
    readonly TextBox diffSearchBox = new() { Height = 26, Width = 180, VerticalContentAlignment = VerticalAlignment.Center };
    readonly DataGrid diffGrid = new() {
        AutoGenerateColumns = false,
        IsReadOnly = true,
        HeadersVisibility = DataGridHeadersVisibility.Column,
        GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
        CanUserResizeRows = false,
        RowHeight = 25,
        FontFamily = new("Consolas, Microsoft YaHei UI"),
        FontSize = 12
    };

    readonly TextBox layoutNameBox = new() { Height = 28, MinWidth = 220, VerticalContentAlignment = VerticalAlignment.Center };
    readonly CheckBox saveToLogDirCheck = new() { Content = "同时保存 layout.tsv 到当前日志目录（分享目录免配置打开）", VerticalAlignment = VerticalAlignment.Center };
    readonly Button saveApplyButton;
    readonly TextBlock sourceLabelText = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };

    readonly CodesysInstallation[] codesysInstalls;
    CancellationTokenSource? opCts;
    SchemaImportResult? currentResult;
    string? lastSourcePath;
    string? lastSourceLabel;
    string? cachedStSource;
    bool updatingOptions;
    bool busy;

    public LogLayout? SavedLayout { get; private set; }
    public string? SavedPath { get; private set; }

    public LayoutImportDialog(Window? owner, string? currentLogPath, string? initialSourcePath = null, string? introHint = null) {
        bool hasOwner = owner is { IsLoaded: true };
        if (hasOwner) Owner = owner;

        Title = "从 PLC 工程 / 源码自动解析日志布局 · IMTS";
        Width = 860;
        Height = 710;
        MinWidth = 740;
        MinHeight = 560;
        WindowStartupLocation = hasOwner ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        ShowInTaskbar = false;
        AllowDrop = true;
        if (owner is not null) { FontFamily = owner.FontFamily; FontSize = owner.FontSize; }
        Background = (Brush)FindResource("WorkbenchBackground");

        var ink = (Brush)FindResource("Ink");
        var muted = (Brush)FindResource("Muted");
        var border = (Brush)FindResource("Border");
        var surfaceSoft = (Brush)FindResource("SurfaceSoft");
        var accent = (Brush)FindResource("Accent");

        codesysInstalls = PlcSchemaImporter.DetectCodesysInstallations();
        verifyLogBox.Text = currentLogPath ?? "";
        saveToLogDirCheck.IsChecked = !string.IsNullOrWhiteSpace(currentLogPath);

        if (codesysInstalls.Length > 0) {
            codesysPicker.ItemsSource = codesysInstalls;
            codesysPicker.SelectedIndex = 0;
        } else {
            codesysPicker.ItemsSource = new[] { "未检测到 CODESYS 3.5（可用 .xml / .st 离线导入）" };
            codesysPicker.SelectedIndex = 0;
            codesysPicker.IsEnabled = false;
        }

        packPicker.ItemsSource = new[] { "自动", "8", "4", "2", "1" };
        packPicker.SelectedIndex = 0;
        rootStructPicker.IsEnabled = false;
        packPicker.IsEnabled = false;
        rootStructPicker.SelectionChanged += (_, _) => RecompileFromCache();
        packPicker.SelectionChanged += (_, _) => RecompileFromCache();

        var root = new Grid { Margin = new(14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // top card
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // paste area (collapsible)
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // progress
        root.RowDefinitions.Add(new RowDefinition { Height = new(1, GridUnitType.Star) }); // result
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // footer

        // 1. Top source card
        var topStack = new StackPanel();
        if (!string.IsNullOrWhiteSpace(introHint)) {
            topStack.Children.Add(new Border {
                Background = new SolidColorBrush(Color.FromRgb(255, 248, 232)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(234, 198, 128)),
                BorderThickness = new(1),
                CornerRadius = new(6),
                Padding = new(10, 7, 10, 7),
                Margin = new(0, 0, 0, 10),
                Child = new TextBlock {
                    Text = introHint,
                    FontSize = 12,
                    Foreground = new SolidColorBrush(Color.FromRgb(126, 82, 12)),
                    TextWrapping = TextWrapping.Wrap
                }
            });
        }

        var btnRow = new WrapPanel { Margin = new(0, 0, 0, 8) };
        var pickProjBtn = new Button {
            Content = "选择 CODESYS .project 工程…",
            Style = (Style)FindResource("PrimaryButton"),
            Height = 30,
            Padding = new(12, 0, 12, 0),
            Margin = new(0, 0, 6, 0),
            ToolTip = "自动静默只读读取 .project 中的结构体与 GVL 常量（约 30–50 秒，不修改原工程）"
        };
        pickProjBtn.Click += (_, _) => BrowseProject();

        var pickXmlBtn = new Button {
            Content = "选择 PLCopen .xml / .st / .tsv…",
            Style = (Style)FindResource("SoftButton"),
            Height = 30,
            Padding = new(11, 0, 11, 0),
            Margin = new(0, 0, 6, 0),
            ToolTip = "无需安装 CODESYS，秒级读取导出文件或结构体源码"
        };
        pickXmlBtn.Click += (_, _) => BrowseTextOrXml();

        var togglePasteBtn = new Button {
            Content = "粘贴 ST 结构体源码",
            Height = 30,
            Padding = new(10, 0, 10, 0),
            Margin = new(0, 0, 10, 0),
            ToolTip = "直接粘贴 TYPE ST_LogRow ... STRUCT 与 GVL_Log 常量文本"
        };
        togglePasteBtn.Click += (_, _) => {
            pasteCard.Visibility = pasteCard.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            if (pasteCard.Visibility == Visibility.Visible) pasteBox.Focus();
        };

        sourceLabelText.Foreground = muted;
        sourceLabelText.Text = "提示：也可直接把 .project / .xml / .st 文件拖到此窗口";

        btnRow.Children.Add(pickProjBtn);
        btnRow.Children.Add(pickXmlBtn);
        btnRow.Children.Add(togglePasteBtn);
        btnRow.Children.Add(sourceLabelText);
        topStack.Children.Add(btnRow);

        // Settings grid (verify log + CODESYS + root struct + pack)
        var optGrid = new Grid();
        optGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        optGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new(1, GridUnitType.Star) });
        optGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        optGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        optGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        optGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        optGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        optGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var logLbl = new TextBlock { Text = "验算日志", Foreground = muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 6, 6) };
        Grid.SetRow(logLbl, 0); Grid.SetColumn(logLbl, 0);
        verifyLogBox.Margin = new(0, 0, 6, 6);
        Grid.SetRow(verifyLogBox, 0); Grid.SetColumn(verifyLogBox, 1); Grid.SetColumnSpan(verifyLogBox, 4);
        var browseLogBtn = new Button { Content = "选目录…", Height = 28, Padding = new(9, 0, 9, 0), Margin = new(0, 0, 0, 6) };
        browseLogBtn.Click += (_, _) => BrowseVerifyLog();
        Grid.SetRow(browseLogBtn, 0); Grid.SetColumn(browseLogBtn, 5);

        var cdsLbl = new TextBlock { Text = "CODESYS", Foreground = muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 6, 0) };
        Grid.SetRow(cdsLbl, 1); Grid.SetColumn(cdsLbl, 0);
        codesysPicker.Margin = new(0, 0, 12, 0);
        Grid.SetRow(codesysPicker, 1); Grid.SetColumn(codesysPicker, 1);

        var rootLbl = new TextBlock { Text = "根结构体", Foreground = muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 6, 0) };
        Grid.SetRow(rootLbl, 1); Grid.SetColumn(rootLbl, 2);
        rootStructPicker.Margin = new(0, 0, 12, 0);
        Grid.SetRow(rootStructPicker, 1); Grid.SetColumn(rootStructPicker, 3);

        var packLbl = new TextBlock { Text = "对齐", Foreground = muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 6, 0) };
        Grid.SetRow(packLbl, 1); Grid.SetColumn(packLbl, 4);
        Grid.SetRow(packPicker, 1); Grid.SetColumn(packPicker, 5);

        optGrid.Children.Add(logLbl); optGrid.Children.Add(verifyLogBox); optGrid.Children.Add(browseLogBtn);
        optGrid.Children.Add(cdsLbl); optGrid.Children.Add(codesysPicker);
        optGrid.Children.Add(rootLbl); optGrid.Children.Add(rootStructPicker);
        optGrid.Children.Add(packLbl); optGrid.Children.Add(packPicker);
        topStack.Children.Add(optGrid);

        var topCard = new Border {
            Background = Brushes.White,
            BorderBrush = border,
            BorderThickness = new(1),
            CornerRadius = new(8),
            Padding = new(12),
            Margin = new(0, 0, 0, 8),
            Child = topStack
        };
        Grid.SetRow(topCard, 0);
        root.Children.Add(topCard);

        // 2. Collapsible ST paste card
        var pasteDock = new DockPanel();
        var pasteBar = new DockPanel { Margin = new(0, 0, 0, 6) };
        var parsePasteBtn = new Button {
            Content = "立即解析粘贴的源码",
            Style = (Style)FindResource("PrimaryButton"),
            Height = 26,
            Padding = new(10, 0, 10, 0)
        };
        parsePasteBtn.Click += (_, _) => RunParsePastedSt();
        DockPanel.SetDock(parsePasteBtn, Dock.Right);
        pasteBar.Children.Add(parsePasteBtn);
        pasteBar.Children.Add(new TextBlock {
            Text = "粘贴 CODESYS 的 TYPE ST_LogRow ... END_TYPE（含子结构体与 GVL_Log 常量）",
            FontSize = 12,
            Foreground = muted,
            VerticalAlignment = VerticalAlignment.Center
        });
        DockPanel.SetDock(pasteBar, Dock.Top);
        pasteDock.Children.Add(pasteBar);
        pasteDock.Children.Add(pasteBox);
        pasteCard.Background = Brushes.White;
        pasteCard.BorderBrush = border;
        pasteCard.BorderThickness = new(1);
        pasteCard.CornerRadius = new(8);
        pasteCard.Padding = new(10);
        pasteCard.Margin = new(0, 0, 0, 8);
        pasteCard.Visibility = Visibility.Collapsed;
        pasteCard.Child = pasteDock;
        Grid.SetRow(pasteCard, 1);
        root.Children.Add(pasteCard);

        // 3. Progress panel
        var progDock = new DockPanel();
        cancelOpButton.Click += (_, _) => opCts?.Cancel();
        DockPanel.SetDock(cancelOpButton, Dock.Right);
        progDock.Children.Add(cancelOpButton);
        var progInner = new StackPanel { Margin = new(0, 0, 12, 0) };
        progressText.Foreground = ink;
        progInner.Children.Add(progressText);
        progInner.Children.Add(progressBar);
        progDock.Children.Add(progInner);
        progressPanel = new Border {
            Background = Brushes.White,
            BorderBrush = accent,
            BorderThickness = new(1),
            CornerRadius = new(8),
            Padding = new(12, 10, 12, 10),
            Margin = new(0, 0, 0, 8),
            Visibility = Visibility.Collapsed,
            Child = progDock
        };
        Grid.SetRow(progressPanel, 2);
        root.Children.Add(progressPanel);

        // 4. Result card (verification + highlights + diff grid)
        var resGrid = new Grid();
        resGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // verify banner
        resGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // highlights
        resGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // filter bar
        resGrid.RowDefinitions.Add(new RowDefinition { Height = new(1, GridUnitType.Star) }); // diff grid

        var bannerStack = new StackPanel();
        bannerStack.Children.Add(verifyTitle);
        bannerStack.Children.Add(verifyDetail);
        verifyBanner = new Border {
            Background = surfaceSoft,
            BorderBrush = border,
            BorderThickness = new(1),
            CornerRadius = new(6),
            Padding = new(10, 8, 10, 8),
            Margin = new(0, 0, 0, 8),
            Child = bannerStack
        };
        verifyTitle.Text = "等待导入 PLC 工程或结构体源码";
        verifyTitle.Foreground = ink;
        verifyDetail.Text = "导入后将自动计算精确偏移、对比旧布局列出所有新增/变更变量，并拿当前日志做二进制验算。";
        verifyDetail.Foreground = muted;
        Grid.SetRow(verifyBanner, 0);
        resGrid.Children.Add(verifyBanner);

        var hlBorder = new Border {
            Background = surfaceSoft,
            BorderBrush = border,
            BorderThickness = new(1),
            CornerRadius = new(6),
            Padding = new(10, 7, 10, 7),
            Margin = new(0, 0, 0, 8),
            Child = highlightsText
        };
        highlightsText.Foreground = ink;
        highlightsText.Text = "变量变更摘要将在解析完成后显示在此处。";
        Grid.SetRow(hlBorder, 1);
        resGrid.Children.Add(hlBorder);

        var filterBar = new DockPanel { Margin = new(0, 0, 0, 6) };
        diffSearchBox.ToolTip = "按变量名或注释筛选";
        diffSearchBox.TextChanged += (_, _) => RefreshDiffRows();
        var searchLbl = new TextBlock { Text = "筛选", Foreground = muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new(12, 0, 6, 0) };
        DockPanel.SetDock(diffSearchBox, Dock.Right);
        DockPanel.SetDock(searchLbl, Dock.Right);
        filterBar.Children.Add(diffSearchBox);
        filterBar.Children.Add(searchLbl);
        diffFilterPicker.SelectionChanged += (_, _) => RefreshDiffRows();
        var leftFilter = new StackPanel { Orientation = Orientation.Horizontal };
        leftFilter.Children.Add(new TextBlock { Text = "变量对比清单", FontWeight = FontWeights.SemiBold, FontSize = 13, Foreground = ink, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 10, 0) });
        leftFilter.Children.Add(diffFilterPicker);
        filterBar.Children.Add(leftFilter);
        Grid.SetRow(filterBar, 2);
        resGrid.Children.Add(filterBar);

        diffGrid.Columns.Add(new DataGridTextColumn { Header = "状态", Binding = new Binding(nameof(FieldDiffItem.Kind)), Width = 54 });
        diffGrid.Columns.Add(new DataGridTextColumn { Header = "变量名", Binding = new Binding(nameof(FieldDiffItem.Name)), Width = new(1.2, DataGridLengthUnitType.Star) });
        diffGrid.Columns.Add(new DataGridTextColumn { Header = "旧版偏移 / 类型", Binding = new Binding(nameof(FieldDiffItem.OldSpec)), Width = 160 });
        diffGrid.Columns.Add(new DataGridTextColumn { Header = "新版偏移 / 类型", Binding = new Binding(nameof(FieldDiffItem.NewSpec)), Width = 160 });
        diffGrid.Columns.Add(new DataGridTextColumn { Header = "PLC 注释", Binding = new Binding(nameof(FieldDiffItem.Comment)), Width = new(0.8, DataGridLengthUnitType.Star) });
        Grid.SetRow(diffGrid, 3);
        resGrid.Children.Add(diffGrid);

        var resCard = new Border {
            Background = Brushes.White,
            BorderBrush = border,
            BorderThickness = new(1),
            CornerRadius = new(8),
            Padding = new(12),
            Margin = new(0, 0, 0, 10),
            Child = resGrid
        };
        Grid.SetRow(resCard, 3);
        root.Children.Add(resCard);

        // 5. Footer save bar
        var footDock = new DockPanel();
        var btnGroup = new StackPanel { Orientation = Orientation.Horizontal };
        saveApplyButton = new Button {
            Content = "保存布局并立即应用",
            Style = (Style)FindResource("PrimaryButton"),
            Height = 30,
            Padding = new(14, 0, 14, 0),
            Margin = new(0, 0, 6, 0),
            IsEnabled = false
        };
        saveApplyButton.Click += (_, _) => SaveAndClose();
        var closeBtn = new Button { Content = "关闭", Height = 30, Padding = new(12, 0, 12, 0), IsCancel = true };
        btnGroup.Children.Add(saveApplyButton);
        btnGroup.Children.Add(closeBtn);
        DockPanel.SetDock(btnGroup, Dock.Right);
        footDock.Children.Add(btnGroup);

        var saveLeft = new StackPanel();
        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 0, 0, 4) };
        nameRow.Children.Add(new TextBlock { Text = "布局名称", Foreground = muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 6, 0) });
        nameRow.Children.Add(layoutNameBox);
        saveLeft.Children.Add(nameRow);
        saveLeft.Children.Add(saveToLogDirCheck);
        footDock.Children.Add(saveLeft);

        Grid.SetRow(footDock, 4);
        root.Children.Add(footDock);

        Content = root;

        Drop += (_, e) => {
            if (busy || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: >= 1 } files) {
                _ = LoadSourceFileAsync(files[0]);
            }
        };
        Closing += (_, _) => { opCts?.Cancel(); opCts?.Dispose(); };

        if (!string.IsNullOrWhiteSpace(initialSourcePath) && File.Exists(initialSourcePath)) {
            Loaded += (_, _) => _ = LoadSourceFileAsync(initialSourcePath);
        }
    }

    void BrowseProject() {
        if (busy) return;
        var d = new OpenFileDialog {
            Title = "选择 CODESYS 工程文件",
            Filter = "CODESYS 工程|*.project|所有文件|*.*"
        };
        if (d.ShowDialog(this) == true) _ = LoadSourceFileAsync(d.FileName);
    }

    void BrowseTextOrXml() {
        if (busy) return;
        var d = new OpenFileDialog {
            Title = "选择 PLCopenXML / ST 结构体源码 / 布局 TSV",
            Filter = "PLC 结构体或布局|*.xml;*.st;*.txt;*.tsv|PLCopen XML|*.xml|ST 源码|*.st;*.txt|布局 TSV|*.tsv|所有文件|*.*"
        };
        if (d.ShowDialog(this) == true) _ = LoadSourceFileAsync(d.FileName);
    }

    void BrowseVerifyLog() {
        if (busy) return;
        var d = new OpenFolderDialog { Title = "选择用于验算的日志目录（含 rec_*.txt / log_*.txt）" };
        if (Directory.Exists(verifyLogBox.Text)) d.InitialDirectory = verifyLogBox.Text;
        if (d.ShowDialog(this) == true) {
            verifyLogBox.Text = d.FolderName;
            saveToLogDirCheck.IsChecked = true;
            if (currentResult is not null) RecompileFromCache();
        }
    }

    void RunParsePastedSt() {
        if (busy) return;
        string text = pasteBox.Text;
        if (string.IsNullOrWhiteSpace(text)) {
            ShowError("请先在上方输入框粘贴 CODESYS 结构体 ST 源码（TYPE ST_LogRow ... END_TYPE）。");
            return;
        }
        lastSourcePath = null;
        lastSourceLabel = "粘贴的 ST 源码";
        cachedStSource = text;
        sourceLabelText.Text = "来源：粘贴的 ST 源码";
        try {
            var res = PlcSchemaImporter.ImportFromStText(text, lastSourceLabel, NullIfBlank(verifyLogBox.Text));
            ApplyResult(res);
        } catch (Exception ex) {
            ShowError(ex.Message);
        }
    }

    async Task LoadSourceFileAsync(string filePath) {
        if (busy) return;
        string full = Path.GetFullPath(filePath);
        string ext = Path.GetExtension(full).ToLowerInvariant();
        lastSourcePath = full;
        lastSourceLabel = Path.GetFileName(full);
        cachedStSource = null;
        sourceLabelText.Text = $"来源：{lastSourceLabel}";
        sourceLabelText.ToolTip = full;

        string? verifyPath = NullIfBlank(verifyLogBox.Text);

        opCts?.Cancel();
        opCts?.Dispose();
        opCts = new CancellationTokenSource();
        var token = opCts.Token;

        SetBusy(true, ext == ".project" ? "准备只读提取 CODESYS 工程结构体…" : $"正在解析 {lastSourceLabel}…");
        var progress = new Progress<string>(msg => { if (!token.IsCancellationRequested) progressText.Text = msg; });

        try {
            SchemaImportResult res;
            if (ext == ".project") {
                var cds = codesysPicker.SelectedItem as CodesysInstallation;
                res = await PlcSchemaImporter.ImportFromCodesysProjectAsync(full, cds, verifyPath, progress: progress, token: token);
                cachedStSource = res.ExtractedSourceText;
            } else {
                res = await Task.Run(() => PlcSchemaImporter.ImportFromTextOrXmlFile(full, verifyPath), token);
            }
            if (!token.IsCancellationRequested) ApplyResult(res);
        } catch (OperationCanceledException) {
            ShowError("已取消解析。");
        } catch (Exception ex) {
            ShowError(ex.Message);
        } finally {
            SetBusy(false, "");
        }
    }

    void RecompileFromCache() {
        if (updatingOptions || busy || currentResult is null) return;
        string? root = rootStructPicker.SelectedItem as string;
        int? pack = packPicker.SelectedItem is string p && int.TryParse(p, out int pv) ? pv : null;
        string? verifyPath = NullIfBlank(verifyLogBox.Text);

        try {
            SchemaImportResult res;
            if (!string.IsNullOrWhiteSpace(cachedStSource)) {
                res = PlcSchemaImporter.ImportFromStText(cachedStSource, lastSourceLabel ?? "PLC 工程", verifyPath, root, pack) with { ExtractedSourceText = cachedStSource };
            } else if (!string.IsNullOrWhiteSpace(lastSourcePath) && File.Exists(lastSourcePath) && !lastSourcePath.EndsWith(".project", StringComparison.OrdinalIgnoreCase)) {
                res = PlcSchemaImporter.ImportFromTextOrXmlFile(lastSourcePath, verifyPath, root, pack);
            } else {
                return;
            }
            ApplyResult(res);
        } catch (Exception ex) {
            ShowError(ex.Message);
        }
    }

    void ApplyResult(SchemaImportResult res) {
        currentResult = res;
        updatingOptions = true;
        try {
            rootStructPicker.ItemsSource = res.AvailableRootStructs;
            rootStructPicker.SelectedItem = res.RootStructName;
            rootStructPicker.IsEnabled = res.AvailableRootStructs.Length > 1;
            packPicker.SelectedItem = res.PackMode.ToString();
            packPicker.IsEnabled = res.AvailableRootStructs.Length > 0;
            layoutNameBox.Text = res.Layout.Name;
        } finally {
            updatingOptions = false;
        }

        // Verification banner colors
        var v = res.Verification;
        if (v.HasLogSample && v.ExactMatch) {
            verifyBanner.Background = new SolidColorBrush(Color.FromRgb(235, 248, 240));
            verifyBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(129, 201, 154));
            verifyTitle.Foreground = new SolidColorBrush(Color.FromRgb(18, 102, 52));
            verifyTitle.Text = $"✓ 二进制交叉验算通过 · {res.Layout.Size} B · 共 {res.Layout.Fields.Length} 个字段（根：{res.RootStructName}，pack={res.PackMode}）";
        } else if (v.HasLogSample && !v.ExactMatch) {
            verifyBanner.Background = new SolidColorBrush(Color.FromRgb(254, 242, 242));
            verifyBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(242, 165, 165));
            verifyTitle.Foreground = new SolidColorBrush(Color.FromRgb(160, 32, 32));
            verifyTitle.Text = $"! 验算行长或格式不匹配 · 编译 {res.Layout.Size} B{(v.ProbedRowSize is int pr ? $" / 实测 {pr} B" : "")}（根：{res.RootStructName}，pack={res.PackMode}）";
        } else {
            verifyBanner.Background = new SolidColorBrush(Color.FromRgb(239, 246, 255));
            verifyBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(147, 197, 253));
            verifyTitle.Foreground = new SolidColorBrush(Color.FromRgb(20, 78, 145));
            verifyTitle.Text = $"✓ 结构体编译完成 · {res.Layout.Size} B · 共 {res.Layout.Fields.Length} 个字段（根：{res.RootStructName}，pack={res.PackMode}）";
        }
        verifyDetail.Foreground = (Brush)FindResource("Ink");
        verifyDetail.Text = v.Summary + (res.Warnings.Length > 0 ? "\n提示：" + string.Join("；", res.Warnings) : "");

        // Highlights
        var diff = res.DiffFromBaseline;
        var hlLines = new List<string> {
            $"对比基准：{diff.Baseline.Name}（{diff.Baseline.Size} B，{diff.Baseline.Fields.Length} 字段） → 新布局：{res.Layout.Size} B，{res.Layout.Fields.Length} 字段（新增 {diff.Added.Length} · 变更 {diff.Changed.Length} · 移除 {diff.Removed.Length}）"
        };
        hlLines.AddRange(diff.Highlights.Select(h => "• " + h));
        highlightsText.Text = string.Join("\n", hlLines);

        var options = new FilterOption[] {
            new("added", $"新增变量 ({diff.Added.Length})"),
            new("changed", $"偏移/类型变更 ({diff.Changed.Length})"),
            new("removed", $"移除变量 ({diff.Removed.Length})"),
            new("all", $"全部变量 ({res.Layout.Fields.Length})")
        };
        diffFilterPicker.ItemsSource = options;
        diffFilterPicker.SelectedIndex = diff.Added.Length > 0 ? 0 : diff.Changed.Length > 0 ? 1 : 3;
        RefreshDiffRows();

        saveApplyButton.IsEnabled = true;
    }

    void RefreshDiffRows() {
        if (currentResult is null) { diffGrid.ItemsSource = null; return; }
        var diff = currentResult.DiffFromBaseline;
        string mode = (diffFilterPicker.SelectedItem as FilterOption)?.Mode ?? "all";
        IEnumerable<FieldDiffItem> rows = mode switch {
            "added" => diff.Added,
            "changed" => diff.Changed,
            "removed" => diff.Removed,
            _ => BuildAllRows(diff)
        };
        string q = diffSearchBox.Text.Trim();
        if (q.Length > 0) {
            rows = rows.Where(r =>
                r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (r.Comment?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));
        }
        diffGrid.ItemsSource = rows.ToArray();
    }

    static FieldDiffItem[] BuildAllRows(LayoutDiffResult diff) {
        var oldByName = diff.Baseline.Fields.ToDictionary(f => f.Name, StringComparer.Ordinal);
        return diff.Candidate.Fields.Select(nf => {
            if (!oldByName.TryGetValue(nf.Name, out var of))
                return new FieldDiffItem("新增", nf.Name, null, null, nf.Offset, nf.Type, nf.Comment);
            if (of.Offset != nf.Offset || of.Type != nf.Type)
                return new FieldDiffItem("变更", nf.Name, of.Offset, of.Type, nf.Offset, nf.Type, nf.Comment);
            return new FieldDiffItem("不变", nf.Name, of.Offset, of.Type, nf.Offset, nf.Type, nf.Comment);
        }).ToArray();
    }

    void SaveAndClose() {
        if (currentResult is null) return;
        string customName = layoutNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(customName)) customName = currentResult.Layout.Name;

        string safeId = "custom-" + LayoutRegistry.SanitizeFileName(customName).ToLowerInvariant() + "-" + currentResult.Layout.Size;
        var finalLayout = new LogLayout(
            safeId,
            customName,
            currentResult.Layout.Size,
            currentResult.Layout.Fields,
            isBuiltIn: false,
            sourcePath: null,
            sourceKind: "布局库",
            originInfo: currentResult.Layout.OriginInfo,
            maxRows: currentResult.Layout.MaxRows);

        try {
            string? copyToLog = saveToLogDirCheck.IsChecked == true ? NullIfBlank(verifyLogBox.Text) : null;
            string saved = LayoutRegistry.SaveCustomLayout(finalLayout, alsoCopyToLogDir: copyToLog);
            SavedPath = saved;
            SavedLayout = LogLayout.LoadFile(saved, copyToLog is not null ? "日志目录" : "布局库");
            DialogResult = true;
            Close();
        } catch (Exception ex) {
            ShowError($"保存布局失败：{ex.Message}");
        }
    }

    void ShowError(string message) {
        verifyBanner.Background = new SolidColorBrush(Color.FromRgb(254, 242, 242));
        verifyBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(242, 165, 165));
        verifyTitle.Foreground = new SolidColorBrush(Color.FromRgb(160, 32, 32));
        verifyTitle.Text = "解析未成功";
        verifyDetail.Foreground = (Brush)FindResource("Ink");
        verifyDetail.Text = message;
    }

    void SetBusy(bool state, string text) {
        busy = state;
        progressPanel.Visibility = state ? Visibility.Visible : Visibility.Collapsed;
        progressText.Text = text;
        if (state) saveApplyButton.IsEnabled = false;
    }

    static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
