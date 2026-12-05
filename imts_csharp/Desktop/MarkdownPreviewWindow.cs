using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace Imts.Desktop;

/// <summary>
/// 随包 Markdown 文档只读预览窗口（使用说明 / 更新日志），支持目录导航、页内搜索与字号缩放。
/// </summary>
public sealed class MarkdownPreviewWindow : Window
{
    public enum BuiltInDoc { Help, Changelog }

    const string HelpFileName = "使用说明.md";
    const string ChangelogFileName = "更新日志.md";
    const double MinFontSize = 12.0;
    const double MaxFontSize = 18.0;

    static readonly Brush MatchHighlightBrush = CreateFrozenBrush(0xFF, 0xF3, 0xB0);
    static readonly Brush ActiveMatchBrush = CreateFrozenBrush(0xF6, 0xC4, 0x45);

    readonly Button helpTabButton;
    readonly Button changelogTabButton;
    readonly Button tocToggleButton;
    readonly TextBox searchBox;
    readonly TextBlock searchCountText;
    readonly Button prevMatchButton;
    readonly Button nextMatchButton;
    readonly TextBlock fontSizeLabel;
    readonly TextBlock footerSummary;
    readonly ColumnDefinition tocColumn;
    readonly ColumnDefinition splitterColumn;
    readonly Border tocCard;
    readonly GridSplitter tocSplitter;
    readonly ListBox tocList;
    readonly FlowDocumentScrollViewer docViewer;

    readonly List<(TextRange Range, object? OriginalBackground)> searchMatches = new();
    IReadOnlyList<MarkdownDocumentBuilder.HeadingEntry> currentHeadings = [];
    string currentRawMarkdown = string.Empty;
    double bodyFontSize = 13.5;
    int activeMatchIndex = -1;
    bool tocVisible = true;
    bool updatingTocSelection;

    public BuiltInDoc CurrentDoc { get; private set; }
    public int HeadingCount => currentHeadings.Count;
    public int SearchMatchCount => searchMatches.Count;
    public FlowDocument? CurrentDocument => docViewer.Document;

    public MarkdownPreviewWindow(Window? owner, BuiltInDoc initialDoc)
    {
        bool hasOwner = owner is { IsLoaded: true };
        if (hasOwner) Owner = owner;
        Width = 1020;
        Height = 740;
        MinWidth = 720;
        MinHeight = 480;
        WindowStartupLocation = hasOwner ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        if (owner is not null)
        {
            Icon = owner.Icon;
            FontFamily = owner.FontFamily;
            FontSize = owner.FontSize;
        }
        Background = (Brush)FindResource("WorkbenchBackground");

        var root = new Grid { Margin = new Thickness(12, 10, 12, 12) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 顶部栏：文档切换 + 只读标识 + 搜索 + 字号
        var topCard = new Border
        {
            Style = (Style)FindResource("WorkbenchCard"),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 8)
        };
        var topDock = new DockPanel { LastChildFill = true };

        var leftBar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        helpTabButton = new Button
        {
            Content = "使用说明",
            Height = 28,
            Padding = new Thickness(12, 0, 12, 0),
            Margin = new Thickness(0, 0, 6, 0),
            ToolTip = "查看软件使用说明"
        };
        helpTabButton.Click += (_, _) => ShowDocument(BuiltInDoc.Help);

        changelogTabButton = new Button
        {
            Content = "更新日志",
            Height = 28,
            Padding = new Thickness(12, 0, 12, 0),
            Margin = new Thickness(0, 0, 8, 0),
            ToolTip = "查看软件更新日志"
        };
        changelogTabButton.Click += (_, _) => ShowDocument(BuiltInDoc.Changelog);

        tocToggleButton = new Button
        {
            Content = "隐藏目录",
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(0),
            ToolTip = "展开或收起左侧章节目录"
        };
        tocToggleButton.Click += (_, _) => ToggleToc();

        leftBar.Children.Add(helpTabButton);
        leftBar.Children.Add(changelogTabButton);
        leftBar.Children.Add(tocToggleButton);
        DockPanel.SetDock(leftBar, Dock.Left);
        topDock.Children.Add(leftBar);

        var rightBar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        searchBox = new TextBox
        {
            Width = 176,
            Height = 28,
            FontSize = 12.5,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "输入关键字搜索（Ctrl+F 聚焦，Enter 下一处，Shift+Enter 上一处）"
        };
        searchBox.TextChanged += (_, _) => Search(searchBox.Text);
        searchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                StepMatch((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && !string.IsNullOrEmpty(searchBox.Text))
            {
                searchBox.Clear();
                e.Handled = true;
            }
        };

        searchCountText = new TextBlock
        {
            Text = "0/0",
            MinWidth = 42,
            TextAlignment = TextAlignment.Center,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            Foreground = (Brush)FindResource("Muted"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        };

        prevMatchButton = new Button
        {
            Content = "↑",
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 4, 0),
            ToolTip = "上一处匹配（Shift+Enter）",
            IsEnabled = false
        };
        prevMatchButton.Click += (_, _) => StepMatch(-1);

        nextMatchButton = new Button
        {
            Content = "↓",
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 8, 0),
            ToolTip = "下一处匹配（Enter）",
            IsEnabled = false
        };
        nextMatchButton.Click += (_, _) => StepMatch(1);

        var zoomOutButton = new Button
        {
            Content = "A-",
            Width = 30,
            Height = 28,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 4, 0),
            ToolTip = "缩小字号"
        };
        zoomOutButton.Click += (_, _) => AdjustFontSize(-1.0);

        fontSizeLabel = new TextBlock
        {
            Text = $"{bodyFontSize:0.#}",
            MinWidth = 28,
            TextAlignment = TextAlignment.Center,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            Foreground = (Brush)FindResource("Muted"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        };

        var zoomInButton = new Button
        {
            Content = "A+",
            Width = 30,
            Height = 28,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            ToolTip = "放大字号"
        };
        zoomInButton.Click += (_, _) => AdjustFontSize(1.0);

        rightBar.Children.Add(searchBox);
        rightBar.Children.Add(searchCountText);
        rightBar.Children.Add(prevMatchButton);
        rightBar.Children.Add(nextMatchButton);
        rightBar.Children.Add(zoomOutButton);
        rightBar.Children.Add(fontSizeLabel);
        rightBar.Children.Add(zoomInButton);
        DockPanel.SetDock(rightBar, Dock.Right);
        topDock.Children.Add(rightBar);
        topDock.Children.Add(new Border());

        topCard.Child = topDock;
        Grid.SetRow(topCard, 0);
        root.Children.Add(topCard);

        // 主体区：左目录 + 拖动分隔条 + 右侧只读 FlowDocumentScrollViewer
        var bodyGrid = new Grid();
        tocColumn = new ColumnDefinition { Width = new GridLength(240), MinWidth = 170 };
        splitterColumn = new ColumnDefinition { Width = new GridLength(6) };
        bodyGrid.ColumnDefinitions.Add(tocColumn);
        bodyGrid.ColumnDefinitions.Add(splitterColumn);
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        tocCard = new Border
        {
            Style = (Style)FindResource("WorkbenchCard"),
            Padding = new Thickness(6)
        };
        var tocDock = new DockPanel();
        var tocTitle = new TextBlock
        {
            Text = "章节目录",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("Muted"),
            Margin = new Thickness(6, 4, 6, 6)
        };
        DockPanel.SetDock(tocTitle, Dock.Top);
        tocDock.Children.Add(tocTitle);

        tocList = new ListBox
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            DisplayMemberPath = nameof(MarkdownDocumentBuilder.HeadingEntry.DisplayTitle)
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(tocList, ScrollBarVisibility.Disabled);
        tocList.SelectionChanged += (_, _) =>
        {
            if (updatingTocSelection) return;
            if (tocList.SelectedItem is MarkdownDocumentBuilder.HeadingEntry entry)
                entry.TargetBlock.BringIntoView();
        };
        tocDock.Children.Add(tocList);
        tocCard.Child = tocDock;
        Grid.SetColumn(tocCard, 0);
        bodyGrid.Children.Add(tocCard);

        tocSplitter = new GridSplitter
        {
            Width = 6,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = Brushes.Transparent,
            Cursor = Cursors.SizeWE
        };
        Grid.SetColumn(tocSplitter, 1);
        bodyGrid.Children.Add(tocSplitter);

        var docCard = new Border
        {
            Style = (Style)FindResource("WorkbenchCard"),
            Padding = new Thickness(2)
        };
        docViewer = new FlowDocumentScrollViewer
        {
            IsToolBarVisible = false,
            IsSelectionEnabled = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Background = Brushes.White
        };
        docCard.Child = docViewer;
        Grid.SetColumn(docCard, 2);
        bodyGrid.Children.Add(docCard);

        Grid.SetRow(bodyGrid, 1);
        root.Children.Add(bodyGrid);

        // 底部栏：章节统计与快捷键提示（不暴露外部文件路径）
        var footer = new DockPanel { Margin = new Thickness(2, 6, 2, 0) };
        var hint = new TextBlock
        {
            Text = "Ctrl+F 页内查找 · Ctrl+C 复制选中文本 · Esc 关闭",
            FontSize = 11.5,
            Foreground = (Brush)FindResource("Muted")
        };
        DockPanel.SetDock(hint, Dock.Right);
        footerSummary = new TextBlock
        {
            FontSize = 11.5,
            Foreground = (Brush)FindResource("Muted"),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        footer.Children.Add(hint);
        footer.Children.Add(footerSummary);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                searchBox.Focus();
                searchBox.SelectAll();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        };

        ShowDocument(initialDoc);
    }

    public void ShowDocument(BuiltInDoc doc)
    {
        CurrentDoc = doc;
        var fileName = doc == BuiltInDoc.Help ? HelpFileName : ChangelogFileName;
        var titlePrefix = doc == BuiltInDoc.Help ? "软件使用说明" : "软件更新日志";
        Title = $"{titlePrefix} · IMTS 磁驱日志分析器";

        helpTabButton.Style = (Style)FindResource(doc == BuiltInDoc.Help ? "SoftButton" : typeof(Button));
        changelogTabButton.Style = (Style)FindResource(doc == BuiltInDoc.Changelog ? "SoftButton" : typeof(Button));

        var content = ReadEmbeddedDocument(fileName);
        if (content is not null)
        {
            LoadMarkdownForPreview(content);
            return;
        }

        var fallback = ResolveDocumentPath(fileName);
        if (!string.IsNullOrEmpty(fallback) && File.Exists(fallback))
        {
            try
            {
                using var stream = new FileStream(fallback, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                LoadMarkdownForPreview(reader.ReadToEnd());
                return;
            }
            catch (Exception ex)
            {
                LoadMarkdownForPreview(BuildMissingMarkdown(fileName, ex.Message));
                return;
            }
        }

        LoadMarkdownForPreview(BuildMissingMarkdown(fileName, null));
    }

    internal void LoadMarkdownForPreview(string markdown)
    {
        currentRawMarkdown = markdown ?? string.Empty;
        RenderCurrentMarkdown();
    }

    void RenderCurrentMarkdown()
    {
        ClearSearchHighlights();
        var rendered = MarkdownDocumentBuilder.Build(currentRawMarkdown, bodyFontSize);
        currentHeadings = rendered.Headings;
        docViewer.Document = rendered.Document;
        footerSummary.Text = $"共 {currentHeadings.Count} 个章节";

        updatingTocSelection = true;
        tocList.ItemsSource = currentHeadings;
        tocList.SelectedIndex = currentHeadings.Count > 0 ? 0 : -1;
        updatingTocSelection = false;

        if (!string.IsNullOrWhiteSpace(searchBox.Text))
            Search(searchBox.Text);
        else
            UpdateSearchControls();
    }

    public int Search(string query)
    {
        ClearSearchHighlights();
        if (docViewer.Document is null || string.IsNullOrWhiteSpace(query))
        {
            UpdateSearchControls();
            return 0;
        }

        var keyword = query.Trim();
        var pointer = docViewer.Document.ContentStart;
        var docEnd = docViewer.Document.ContentEnd;

        while (pointer is not null && pointer.CompareTo(docEnd) < 0)
        {
            if (pointer.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.Text)
            {
                var runText = pointer.GetTextInRun(LogicalDirection.Forward);
                var searchFrom = 0;
                while (searchFrom < runText.Length)
                {
                    var found = runText.IndexOf(keyword, searchFrom, StringComparison.OrdinalIgnoreCase);
                    if (found < 0) break;

                    var start = pointer.GetPositionAtOffset(found);
                    var end = start?.GetPositionAtOffset(keyword.Length);
                    if (start is not null && end is not null)
                    {
                        var range = new TextRange(start, end);
                        var orig = range.GetPropertyValue(TextElement.BackgroundProperty);
                        if (ReferenceEquals(orig, DependencyProperty.UnsetValue))
                            orig = null;
                        searchMatches.Add((range, orig));
                    }

                    searchFrom = found + keyword.Length;
                }
            }
            pointer = pointer.GetNextContextPosition(LogicalDirection.Forward);
        }

        foreach (var (range, _) in searchMatches)
            range.ApplyPropertyValue(TextElement.BackgroundProperty, MatchHighlightBrush);

        if (searchMatches.Count > 0)
            ActivateMatch(0);
        else
            UpdateSearchControls();

        return searchMatches.Count;
    }

    void StepMatch(int delta)
    {
        if (searchMatches.Count == 0) return;
        var next = activeMatchIndex < 0
            ? 0
            : (activeMatchIndex + delta + searchMatches.Count) % searchMatches.Count;
        ActivateMatch(next);
    }

    void ActivateMatch(int index)
    {
        if (activeMatchIndex >= 0 && activeMatchIndex < searchMatches.Count)
            searchMatches[activeMatchIndex].Range.ApplyPropertyValue(TextElement.BackgroundProperty, MatchHighlightBrush);

        activeMatchIndex = index;
        var active = searchMatches[activeMatchIndex].Range;
        active.ApplyPropertyValue(TextElement.BackgroundProperty, ActiveMatchBrush);
        if (active.Start.Paragraph is { } para)
            para.BringIntoView();
        UpdateSearchControls();
    }

    void ClearSearchHighlights()
    {
        foreach (var (range, originalBackground) in searchMatches)
            range.ApplyPropertyValue(TextElement.BackgroundProperty, originalBackground);
        searchMatches.Clear();
        activeMatchIndex = -1;
    }

    void UpdateSearchControls()
    {
        var total = searchMatches.Count;
        searchCountText.Text = total == 0 ? "0/0" : $"{activeMatchIndex + 1}/{total}";
        prevMatchButton.IsEnabled = total > 0;
        nextMatchButton.IsEnabled = total > 0;
    }

    void AdjustFontSize(double delta)
    {
        var next = Math.Clamp(bodyFontSize + delta, MinFontSize, MaxFontSize);
        if (Math.Abs(next - bodyFontSize) < 0.01) return;
        bodyFontSize = next;
        fontSizeLabel.Text = $"{bodyFontSize:0.#}";
        RenderCurrentMarkdown();
    }

    void ToggleToc()
    {
        tocVisible = !tocVisible;
        if (tocVisible)
        {
            tocColumn.Width = new GridLength(240);
            tocColumn.MinWidth = 170;
            splitterColumn.Width = new GridLength(6);
            tocCard.Visibility = Visibility.Visible;
            tocSplitter.Visibility = Visibility.Visible;
            tocToggleButton.Content = "隐藏目录";
        }
        else
        {
            tocColumn.MinWidth = 0;
            tocColumn.Width = new GridLength(0);
            splitterColumn.Width = new GridLength(0);
            tocCard.Visibility = Visibility.Collapsed;
            tocSplitter.Visibility = Visibility.Collapsed;
            tocToggleButton.Content = "显示目录";
        }
    }

    public static string? ReadEmbeddedDocument(string fileName)
    {
        var asm = typeof(MarkdownPreviewWindow).Assembly;
        using var stream = asm.GetManifestResourceStream($"Imts.Desktop.Docs.{fileName}");
        if (stream is null)
            return null;
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    public static string? ResolveDocumentPath(string fileName)
    {
        var baseDir = AppContext.BaseDirectory;
        var direct = Path.Combine(baseDir, fileName);
        if (File.Exists(direct))
            return direct;

        var dir = new DirectoryInfo(baseDir);
        for (var depth = 0; depth < 6 && dir is not null; depth++, dir = dir.Parent)
        {
            var csharpDoc = Path.Combine(dir.FullName, "imts_csharp", fileName);
            if (File.Exists(csharpDoc))
                return csharpDoc;

            var siblingDoc = Path.Combine(dir.FullName, fileName);
            if (File.Exists(siblingDoc))
                return siblingDoc;
        }

        return null;
    }

    static string BuildMissingMarkdown(string fileName, string? error)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# 未找到 `{fileName}`");
        sb.AppendLine();
        sb.AppendLine($"软件未能定位随包文档 `{fileName}`。");
        sb.AppendLine();
        sb.AppendLine("- 请确认已完整解压 `IMTS_LogViewer.zip`。");
        if (!string.IsNullOrWhiteSpace(error))
            sb.AppendLine($"- 读取详情：`{error}`");
        return sb.ToString();
    }

    static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
