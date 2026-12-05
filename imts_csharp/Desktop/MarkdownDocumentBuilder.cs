using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Imts.Desktop;

/// <summary>
/// 零依赖纯 WPF 只读 Markdown 渲染器，复用桌面端清雅青绿配色。
/// </summary>
internal static partial class MarkdownDocumentBuilder
{
    public sealed record HeadingEntry(int Level, string Title, Block TargetBlock)
    {
        public string DisplayTitle => Level switch
        {
            <= 1 => Title,
            2 => $"  {Title}",
            3 => $"    {Title}",
            _ => $"      {Title}"
        };
    }

    public sealed record RenderedMarkdown(
        FlowDocument Document,
        IReadOnlyList<HeadingEntry> Headings,
        string PlainText);

    static readonly Brush InkBrush = Freeze(Color.FromRgb(0x16, 0x2E, 0x38));
    static readonly Brush MutedBrush = Freeze(Color.FromRgb(0x5A, 0x73, 0x7E));
    static readonly Brush AccentBrush = Freeze(Color.FromRgb(0x0A, 0x7B, 0x6E));
    static readonly Brush AccentSoftBrush = Freeze(Color.FromRgb(0xE1, 0xF4, 0xF0));
    static readonly Brush BorderBrush = Freeze(Color.FromRgb(0xD5, 0xE3, 0xDF));
    static readonly Brush GridLineBrush = Freeze(Color.FromRgb(0xE4, 0xEF, 0xEA));
    static readonly Brush SurfaceSoftBrush = Freeze(Color.FromRgb(0xF5, 0xF9, 0xF8));
    static readonly Brush CodeBackBrush = Freeze(Color.FromRgb(0xEF, 0xF5, 0xF3));
    static readonly FontFamily BodyFont = new("Microsoft YaHei UI, Segoe UI");
    static readonly FontFamily MonoFont = new("Consolas, Microsoft YaHei UI");

    static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public static RenderedMarkdown Build(string markdown, double baseFontSize = 13.5)
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(24, 18, 24, 24),
            ColumnWidth = double.PositiveInfinity,
            TextAlignment = TextAlignment.Left,
            FontFamily = BodyFont,
            FontSize = baseFontSize,
            LineHeight = Math.Round(baseFontSize * 1.62, 1),
            Foreground = InkBrush,
            Background = Brushes.White,
            IsOptimalParagraphEnabled = false
        };

        var headings = new List<HeadingEntry>();
        var plain = new StringBuilder();
        var normalized = (markdown ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var i = 0;

        while (i < lines.Length)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                i++;
                continue;
            }

            if (TryParseFenceStart(line, out var fenceChar, out var fenceLen))
            {
                i = ParseCodeFence(doc, lines, i + 1, fenceChar, fenceLen, baseFontSize, plain);
                continue;
            }

            if (TryParseHeading(line, out var level, out var headingText))
            {
                AddHeading(doc, level, headingText, baseFontSize, headings, plain);
                i++;
                continue;
            }

            if (IsHorizontalRule(line))
            {
                doc.Blocks.Add(CreateHorizontalRule());
                i++;
                continue;
            }

            if (line.TrimStart().StartsWith('>'))
            {
                i = ParseBlockQuote(doc, lines, i, baseFontSize, plain);
                continue;
            }

            if (i + 1 < lines.Length && IsTableHeader(line, lines[i + 1]))
            {
                i = ParseTable(doc, lines, i, baseFontSize, plain);
                continue;
            }

            if (TryParseListLine(line, out _, out _, out _))
            {
                i = ParseList(doc, lines, i, baseFontSize, plain);
                continue;
            }

            i = ParseParagraph(doc, lines, i, plain);
        }

        return new RenderedMarkdown(doc, headings, plain.ToString());
    }

    static bool TryParseFenceStart(string line, out char fenceChar, out int fenceLen)
    {
        var trimmed = line.TrimStart();
        fenceChar = '\0';
        fenceLen = 0;
        if (trimmed.Length < 3 || (trimmed[0] != '`' && trimmed[0] != '~'))
            return false;
        var ch = trimmed[0];
        var len = 0;
        while (len < trimmed.Length && trimmed[len] == ch)
            len++;
        if (len < 3)
            return false;
        fenceChar = ch;
        fenceLen = len;
        return true;
    }

    static int ParseCodeFence(
        FlowDocument doc,
        string[] lines,
        int startIndex,
        char fenceChar,
        int fenceLen,
        double baseFontSize,
        StringBuilder plain)
    {
        var code = new StringBuilder();
        var i = startIndex;
        while (i < lines.Length)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length >= fenceLen && trimmed.All(c => c == fenceChar))
            {
                i++;
                break;
            }
            if (code.Length > 0) code.Append('\n');
            code.Append(lines[i]);
            i++;
        }

        var text = code.ToString();
        plain.AppendLine(text);

        var para = new Paragraph(new Run(text))
        {
            FontFamily = MonoFont,
            FontSize = Math.Max(11.5, baseFontSize - 1.0),
            LineHeight = Math.Round(baseFontSize * 1.45, 1),
            Foreground = InkBrush,
            Margin = new Thickness(0)
        };
        var box = new Border
        {
            Background = SurfaceSoftBrush,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 9, 12, 9),
            Child = new TextBlock
            {
                Text = text,
                FontFamily = MonoFont,
                FontSize = Math.Max(11.5, baseFontSize - 1.0),
                Foreground = InkBrush,
                TextWrapping = TextWrapping.Wrap
            }
        };
        _ = para;
        doc.Blocks.Add(new BlockUIContainer(box)
        {
            Margin = new Thickness(0, 6, 0, 10)
        });
        return i;
    }

    static bool TryParseHeading(string line, out int level, out string title)
    {
        level = 0;
        title = string.Empty;
        var trimmed = line.TrimStart();
        while (level < trimmed.Length && level < 6 && trimmed[level] == '#')
            level++;
        if (level == 0 || level >= trimmed.Length || trimmed[level] != ' ')
            return false;
        title = trimmed[(level + 1)..].Trim();
        title = Regex.Replace(title, @"[ \t]+#+$", "").Trim();
        return title.Length > 0;
    }

    static void AddHeading(
        FlowDocument doc,
        int level,
        string title,
        double baseFontSize,
        List<HeadingEntry> headings,
        StringBuilder plain)
    {
        var fontSize = level switch
        {
            1 => baseFontSize + 7.5,
            2 => baseFontSize + 3.5,
            3 => baseFontSize + 1.5,
            _ => baseFontSize + 0.5
        };

        var p = new Paragraph
        {
            FontSize = fontSize,
            FontWeight = FontWeights.SemiBold,
            Foreground = level == 1 ? AccentBrush : InkBrush,
            Margin = level switch
            {
                1 => new Thickness(0, 2, 0, 10),
                2 => new Thickness(0, 16, 0, 8),
                3 => new Thickness(0, 12, 0, 6),
                _ => new Thickness(0, 8, 0, 4)
            },
            Padding = level <= 2 ? new Thickness(0, 0, 0, level == 1 ? 6 : 4) : new Thickness(0),
            BorderBrush = level == 1 ? AccentBrush : level == 2 ? GridLineBrush : null,
            BorderThickness = level <= 2 ? new Thickness(0, 0, 0, level == 1 ? 1.5 : 1) : new Thickness(0)
        };
        AppendInlines(p.Inlines, title, baseFontSize);
        doc.Blocks.Add(p);

        var plainTitle = ExtractPlainInlineText(title);
        plain.AppendLine(plainTitle);
        headings.Add(new HeadingEntry(level, plainTitle, p));
    }

    static bool IsHorizontalRule(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length < 3) return false;
        var ch = trimmed[0];
        if (ch != '-' && ch != '*' && ch != '_') return false;
        var count = 0;
        foreach (var c in trimmed)
        {
            if (c == ch) count++;
            else if (c != ' ') return false;
        }
        return count >= 3;
    }

    static Block CreateHorizontalRule()
    {
        var line = new Border
        {
            Height = 1,
            Background = GridLineBrush,
            SnapsToDevicePixels = true
        };
        return new BlockUIContainer(line) { Margin = new Thickness(0, 8, 0, 10) };
    }

    static int ParseBlockQuote(
        FlowDocument doc,
        string[] lines,
        int startIndex,
        double baseFontSize,
        StringBuilder plain)
    {
        var quoteLines = new List<string>();
        var i = startIndex;
        while (i < lines.Length)
        {
            var trimmed = lines[i].TrimStart();
            if (!trimmed.StartsWith('>'))
                break;
            var content = trimmed.Length > 1 && trimmed[1] == ' ' ? trimmed[2..] : trimmed[1..];
            quoteLines.Add(content);
            i++;
        }

        var text = string.Join(" ", quoteLines.Where(l => !string.IsNullOrWhiteSpace(l))).Trim();
        plain.AppendLine(ExtractPlainInlineText(text));

        var para = new Paragraph
        {
            Margin = new Thickness(0, 6, 0, 10),
            Padding = new Thickness(12, 7, 12, 7),
            Background = SurfaceSoftBrush,
            BorderBrush = AccentBrush,
            BorderThickness = new Thickness(3, 0, 0, 0),
            Foreground = MutedBrush
        };
        AppendInlines(para.Inlines, text, baseFontSize);
        doc.Blocks.Add(para);
        return i;
    }

    static bool IsTableHeader(string headerLine, string separatorLine)
    {
        if (!headerLine.Contains('|')) return false;
        return TableSeparatorRegex().IsMatch(separatorLine.Trim());
    }

    static int ParseTable(
        FlowDocument doc,
        string[] lines,
        int startIndex,
        double baseFontSize,
        StringBuilder plain)
    {
        var headerCells = SplitTableRow(lines[startIndex]);
        var alignments = ParseTableAlignments(lines[startIndex + 1]);
        var rows = new List<List<string>>();

        var i = startIndex + 2;
        while (i < lines.Length && lines[i].Contains('|') && !string.IsNullOrWhiteSpace(lines[i]))
        {
            rows.Add(SplitTableRow(lines[i]));
            i++;
        }

        var colCount = Math.Max(headerCells.Count, rows.Count > 0 ? rows.Max(r => r.Count) : 0);
        if (colCount == 0)
            return i;

        var table = new Table
        {
            CellSpacing = 0,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 6, 0, 12)
        };

        var cellFontSize = Math.Max(11.5, baseFontSize - 0.8);
        foreach (var colWidth in BuildTableColumns(colCount, headerCells, rows, cellFontSize))
            table.Columns.Add(new TableColumn { Width = colWidth });

        var headerGroup = new TableRowGroup();
        var headerRow = new TableRow { Background = AccentSoftBrush };
        for (var c = 0; c < colCount; c++)
        {
            var text = c < headerCells.Count ? headerCells[c] : string.Empty;
            plain.Append(ExtractPlainInlineText(text)).Append(' ');
            headerRow.Cells.Add(CreateTableCell(
                text,
                c < alignments.Count ? alignments[c] : TextAlignment.Left,
                isHeader: true,
                cellFontSize));
        }
        plain.AppendLine();
        headerGroup.Rows.Add(headerRow);
        table.RowGroups.Add(headerGroup);

        var bodyGroup = new TableRowGroup();
        for (var r = 0; r < rows.Count; r++)
        {
            var rowData = rows[r];
            var row = new TableRow
            {
                Background = r % 2 == 1 ? SurfaceSoftBrush : Brushes.White
            };
            for (var c = 0; c < colCount; c++)
            {
                var text = c < rowData.Count ? rowData[c] : string.Empty;
                plain.Append(ExtractPlainInlineText(text)).Append(' ');
                row.Cells.Add(CreateTableCell(
                    text,
                    c < alignments.Count ? alignments[c] : TextAlignment.Left,
                    isHeader: false,
                    cellFontSize));
            }
            plain.AppendLine();
            bodyGroup.Rows.Add(row);
        }
        table.RowGroups.Add(bodyGroup);
        doc.Blocks.Add(table);
        return i;
    }

    static TableCell CreateTableCell(string text, TextAlignment align, bool isHeader, double cellFontSize)
    {
        var para = new Paragraph
        {
            Margin = new Thickness(0),
            TextAlignment = align,
            FontWeight = isHeader ? FontWeights.SemiBold : FontWeights.Normal,
            FontSize = cellFontSize,
            LineHeight = Math.Round(cellFontSize * 1.42, 1),
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Foreground = InkBrush
        };
        AppendInlines(para.Inlines, text, cellFontSize);
        return new TableCell(para)
        {
            BorderBrush = GridLineBrush,
            BorderThickness = new Thickness(0.5),
            Padding = new Thickness(8, 4, 8, 4)
        };
    }

    static GridLength[] BuildTableColumns(int colCount, List<string> header, List<List<string>> rows, double cellFontSize)
    {
        var maxScores = new double[colCount];
        var p85Scores = new double[colCount];

        for (var c = 0; c < colCount; c++)
        {
            var scores = new List<double>();
            if (c < header.Count)
            {
                var hs = VisibleWidthScore(header[c]);
                if (hs > 0) scores.Add(hs);
            }
            foreach (var row in rows)
            {
                if (c >= row.Count) continue;
                var s = VisibleWidthScore(row[c]);
                if (s > 0) scores.Add(s);
            }
            if (scores.Count == 0)
            {
                maxScores[c] = 4;
                p85Scores[c] = 4;
                continue;
            }
            scores.Sort();
            maxScores[c] = scores[^1];
            var p85Idx = Math.Clamp((int)Math.Floor((scores.Count - 1) * 0.85), 0, scores.Count - 1);
            p85Scores[c] = scores[p85Idx];
        }

        var overallMax = maxScores.Max();
        var longestCol = Array.IndexOf(maxScores, overallMax);
        var isCompact = new bool[colCount];
        for (var c = 0; c < colCount; c++)
        {
            if (c == longestCol) continue;
            if (maxScores[c] <= 28.0 && (overallMax >= maxScores[c] * 1.6 || overallMax >= 36.0))
                isCompact[c] = true;
        }

        if (isCompact.All(x => x))
            isCompact[longestCol] = false;

        var compactPx = new double[colCount];
        double totalCompactPx = 0;
        for (var c = 0; c < colCount; c++)
        {
            if (!isCompact[c]) continue;
            var px = Math.Clamp(Math.Ceiling(maxScores[c] * (cellFontSize * 0.56) + 24.0), 64.0, 210.0);
            compactPx[c] = px;
            totalCompactPx += px;
        }

        if (totalCompactPx > 340.0)
        {
            var scale = 340.0 / totalCompactPx;
            for (var c = 0; c < colCount; c++)
            {
                if (!isCompact[c]) continue;
                compactPx[c] = Math.Max(56.0, Math.Floor(compactPx[c] * scale));
            }
        }

        var result = new GridLength[colCount];
        for (var c = 0; c < colCount; c++)
        {
            if (isCompact[c])
            {
                result[c] = new GridLength(compactPx[c], GridUnitType.Pixel);
            }
            else
            {
                var weight = Math.Max(12.0, Math.Max(p85Scores[c], maxScores[c] * 0.65));
                result[c] = new GridLength(weight, GridUnitType.Star);
            }
        }
        return result;
    }

    static int VisibleWidthScore(string text)
    {
        var plain = ExtractPlainInlineText(text);
        var score = 0;
        foreach (var ch in plain)
            score += ch > 127 ? 2 : 1;
        return score;
    }

    static List<string> SplitTableRow(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith('|')) trimmed = trimmed[1..];
        if (trimmed.EndsWith('|')) trimmed = trimmed[..^1];
        var cells = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < trimmed.Length; i++)
        {
            if (trimmed[i] == '\\' && i + 1 < trimmed.Length && trimmed[i + 1] == '|')
            {
                current.Append('|');
                i++;
                continue;
            }
            if (trimmed[i] == '|')
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
                continue;
            }
            current.Append(trimmed[i]);
        }
        cells.Add(current.ToString().Trim());
        return cells;
    }

    static List<TextAlignment> ParseTableAlignments(string separatorLine)
    {
        var result = new List<TextAlignment>();
        foreach (var cell in SplitTableRow(separatorLine))
        {
            var left = cell.StartsWith(':');
            var right = cell.EndsWith(':');
            result.Add(left && right ? TextAlignment.Center : right ? TextAlignment.Right : TextAlignment.Left);
        }
        return result;
    }

    static bool TryParseListLine(string line, out int indent, out bool ordered, out string content)
    {
        indent = 0;
        ordered = false;
        content = string.Empty;
        while (indent < line.Length && (line[indent] == ' ' || line[indent] == '\t'))
            indent++;
        var rest = line[indent..];
        if (rest.Length >= 2 && (rest[0] == '-' || rest[0] == '*' || rest[0] == '+') && rest[1] == ' ')
        {
            content = rest[2..].Trim();
            return true;
        }
        var match = OrderedListRegex().Match(rest);
        if (match.Success)
        {
            ordered = true;
            content = rest[match.Length..].Trim();
            return true;
        }
        return false;
    }

    static int ParseList(
        FlowDocument doc,
        string[] lines,
        int startIndex,
        double baseFontSize,
        StringBuilder plain)
    {
        TryParseListLine(lines[startIndex], out var baseIndent, out var baseOrdered, out _);
        var rootList = CreateList(baseOrdered);
        var stack = new Stack<(int Indent, List ListControl, ListItem? LastItem)>();
        stack.Push((baseIndent, rootList, null));

        var i = startIndex;
        while (i < lines.Length)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                if (i + 1 < lines.Length && TryParseListLine(lines[i + 1], out _, out _, out _))
                {
                    i++;
                    continue;
                }
                break;
            }

            if (!TryParseListLine(line, out var indent, out var ordered, out var content))
                break;

            while (stack.Count > 1 && indent < stack.Peek().Indent)
                stack.Pop();

            if (indent > stack.Peek().Indent && stack.Peek().LastItem is { } parentItem)
            {
                var nested = CreateList(ordered);
                nested.Margin = new Thickness(18, 2, 0, 2);
                parentItem.Blocks.Add(nested);
                stack.Push((indent, nested, null));
            }

            var top = stack.Pop();
            var para = new Paragraph { Margin = new Thickness(0, 2, 0, 3) };
            AppendInlines(para.Inlines, content, baseFontSize);
            plain.AppendLine(ExtractPlainInlineText(content));

            var item = new ListItem(para);
            top.ListControl.ListItems.Add(item);
            stack.Push((top.Indent, top.ListControl, item));
            i++;
        }

        doc.Blocks.Add(rootList);
        return i;
    }

    static List CreateList(bool ordered) => new()
    {
        MarkerStyle = ordered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
        MarkerOffset = 14,
        Padding = new Thickness(20, 0, 0, 0),
        Margin = new Thickness(0, 3, 0, 8)
    };

    static int ParseParagraph(FlowDocument doc, string[] lines, int startIndex, StringBuilder plain)
    {
        var sb = new StringBuilder();
        var i = startIndex;
        while (i < lines.Length)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line) ||
                TryParseFenceStart(line, out _, out _) ||
                TryParseHeading(line, out _, out _) ||
                IsHorizontalRule(line) ||
                line.TrimStart().StartsWith('>') ||
                TryParseListLine(line, out _, out _, out _) ||
                (i + 1 < lines.Length && IsTableHeader(line, lines[i + 1])))
            {
                break;
            }
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(line.Trim());
            i++;
        }

        var text = sb.ToString();
        plain.AppendLine(ExtractPlainInlineText(text));
        var para = new Paragraph { Margin = new Thickness(0, 2, 0, 9) };
        AppendInlines(para.Inlines, text, 0);
        doc.Blocks.Add(para);
        return i;
    }

    static void AppendInlines(InlineCollection inlines, string text, double baseFontSize)
    {
        var i = 0;
        var buffer = new StringBuilder();

        void FlushBuffer()
        {
            if (buffer.Length == 0) return;
            inlines.Add(new Run(buffer.ToString()));
            buffer.Clear();
        }

        while (i < text.Length)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                buffer.Append(text[i + 1]);
                i += 2;
                continue;
            }

            if (text[i] == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i + 1)
                {
                    FlushBuffer();
                    var code = text[(i + 1)..end];
                    inlines.Add(new Run($"\u2009{code}\u2009")
                    {
                        FontFamily = MonoFont,
                        FontSize = baseFontSize > 0 ? Math.Max(11.0, baseFontSize - 0.8) : 12.2,
                        Background = CodeBackBrush,
                        Foreground = InkBrush
                    });
                    i = end + 1;
                    continue;
                }
            }

            if (i + 1 < text.Length && text[i] == '*' && text[i + 1] == '*')
            {
                var end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    FlushBuffer();
                    var bold = new Bold();
                    AppendInlines(bold.Inlines, text[(i + 2)..end], baseFontSize);
                    inlines.Add(bold);
                    i = end + 2;
                    continue;
                }
            }

            if (text[i] == '*' && (i + 1 >= text.Length || text[i + 1] != '*'))
            {
                var end = text.IndexOf('*', i + 1);
                if (end > i + 1)
                {
                    FlushBuffer();
                    var italic = new Italic();
                    AppendInlines(italic.Inlines, text[(i + 1)..end], baseFontSize);
                    inlines.Add(italic);
                    i = end + 1;
                    continue;
                }
            }

            if (text[i] == '[')
            {
                var closeBracket = text.IndexOf(']', i + 1);
                if (closeBracket > i + 1 && closeBracket + 1 < text.Length && text[closeBracket + 1] == '(')
                {
                    var closeParen = text.IndexOf(')', closeBracket + 2);
                    if (closeParen > closeBracket + 2)
                    {
                        var label = text[(i + 1)..closeBracket];
                        var url = text[(closeBracket + 2)..closeParen].Trim();
                        FlushBuffer();
                        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                        {
                            var link = new Hyperlink(new Run(label))
                            {
                                NavigateUri = uri,
                                Foreground = AccentBrush,
                                ToolTip = url
                            };
                            link.RequestNavigate += (_, e) =>
                            {
                                try
                                {
                                    Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
                                }
                                catch
                                {
                                }
                                e.Handled = true;
                            };
                            inlines.Add(link);
                        }
                        else
                        {
                            inlines.Add(new Run(label));
                        }
                        i = closeParen + 1;
                        continue;
                    }
                }
            }

            buffer.Append(text[i]);
            i++;
        }

        FlushBuffer();
    }

    static string ExtractPlainInlineText(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var s = Regex.Replace(text, @"\[([^\]]+)\]\([^)]+\)", "$1");
        s = s.Replace("**", "").Replace("`", "");
        s = Regex.Replace(s, @"\\([\\`*_{}\[\]()#+\-.!|])", "$1");
        return s;
    }

    [GeneratedRegex(@"^\|?([ \t]*:?-{3,}:?[ \t]*\|)+([ \t]*:?-{3,}:?[ \t]*\|?)?$")]
    private static partial Regex TableSeparatorRegex();

    [GeneratedRegex(@"^\d+\.[ \t]+")]
    private static partial Regex OrderedListRegex();
}
