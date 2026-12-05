using System.Buffers.Binary;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Imts;

public sealed record LayoutMatch(LogLayout Layout, int ExactDivFiles, int TotalFiles, int ValidRows, int PlaceholderRows, int AdjacentRows, int InvalidRows, int Score);

public sealed record LayoutProbeResult(int RowSize, int MatchingFiles, int TotalFiles, int CheckedRows, uint FirstSeconds, int? EstimatedPeriodMs);

public sealed class UnknownLogLayoutException(string inputPath, LayoutProbeResult? probe, string message) : IOException(message) {
    public string InputPath { get; } = inputPath;
    public LayoutProbeResult? Probe { get; } = probe;
    public int? DetectedRowSize => Probe?.RowSize;
}

public sealed class LogLayout {
    static readonly Regex BoolFieldRegex = new(@"(?:^|_)b[A-Z]", RegexOptions.CultureInvariant);

    public string Id { get; }
    public string Name { get; }
    public int Size { get; }
    public int MaxRows { get; }
    public Field[] Fields { get; }
    public bool IsBuiltIn { get; }
    public string? SourcePath { get; }
    public string SourceKind { get; }
    public string? OriginInfo { get; }
    public int HeaderBytes { get; }
    internal Field[] RawIo { get; }
    internal int[] FlagOffsets { get; }
    internal int[] ChannelIdOffsets { get; }
    internal Field? DriveErrorField { get; }
    internal Field? SysErrorField { get; }

    readonly Lazy<SignalSchema> schema;
    internal SignalSchema Schema => schema.Value;

    public string ShortLabel => $"{Size}B · {Name}";

    public LogLayout(
        string id,
        string name,
        int size,
        Field[] fields,
        bool isBuiltIn = false,
        string? sourcePath = null,
        string sourceKind = "布局库",
        string? originInfo = null,
        int maxRows = Layout.MaxRows) {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("布局 ID 不能为空。", nameof(id));
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("布局名称不能为空。", nameof(name));
        if (size < 12) throw new ArgumentOutOfRangeException(nameof(size), "单行字节数不能小于 12 字节。");
        if (maxRows < 1) throw new ArgumentOutOfRangeException(nameof(maxRows), "最大行数必须大于 0。");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in fields) {
            int fSize = Field.ByteSize(f.Type);
            if (f.Offset < 12 || f.Offset + fSize > size)
                throw new InvalidDataException($"字段 {f.Name} 偏移越界：{f.Offset}..{f.Offset + fSize}（行长 {size}）。");
            if (string.IsNullOrWhiteSpace(f.Name))
                throw new InvalidDataException($"偏移 {f.Offset} 的字段名为空。");
            if (!seen.Add(f.Name))
                throw new InvalidDataException($"布局包含重复字段名：{f.Name}");
        }

        Id = id.Trim();
        Name = name.Trim();
        Size = size;
        MaxRows = maxRows;
        Fields = fields.OrderBy(f => f.Offset).ThenBy(f => f.Name, StringComparer.Ordinal).ToArray();
        IsBuiltIn = isBuiltIn;
        SourcePath = sourcePath;
        SourceKind = sourceKind;
        OriginInfo = string.IsNullOrWhiteSpace(originInfo) ? null : originInfo.Trim();
        HeaderBytes = Fields.Length > 0 ? Math.Clamp(Fields[0].Offset, 12, Math.Min(16, Size)) : 12;

        RawIo = Fields.Where(f => f.Type == 'B' && f.Name is "entry2_bAllowEnter" or "exit2_bRequestExit_raw_unreliable" or "exit2_bAllowExit" or "exit2_bRequestExit").ToArray();
        var rawSet = RawIo.ToHashSet();
        FlagOffsets = Fields
            .Where(f => f.Type == 'B' && !rawSet.Contains(f) && !f.Name.StartsWith("comm_", StringComparison.Ordinal) && BoolFieldRegex.IsMatch(f.Name))
            .Select(f => f.Offset)
            .ToArray();
        ChannelIdOffsets = Fields
            .Where(f => f.Type == 'h' && (f.Name.EndsWith("_nImportID", StringComparison.Ordinal) || f.Name.EndsWith("_nExportID", StringComparison.Ordinal)))
            .Select(f => f.Offset)
            .ToArray();

        DriveErrorField = Fields.FirstOrDefault(f => f.Name.Equals("sys_nDriveErrorCode", StringComparison.OrdinalIgnoreCase))
            ?? (Fields.Length >= 2 ? Fields[^2] : null);
        SysErrorField = Fields.FirstOrDefault(f => f.Name.Equals("sys_nSysErrorCode", StringComparison.OrdinalIgnoreCase))
            ?? (Fields.Length >= 1 ? Fields[^1] : null);

        schema = new Lazy<SignalSchema>(() => new SignalSchema(this));
    }

    internal int Classify(ReadOnlySpan<byte> r, uint seconds, uint ms) {
        if (r.Length < Size) return 0;
        if (seconds == 0 && ms == 0 && !r[HeaderBytes..Size].ContainsAnyExcept((byte)0)) return 1;
        if (seconds < 946684800 || ms > 999) return 0;
        foreach (var p in ChannelIdOffsets) if ((r[p + 1] & 128) != 0) return 0;
        foreach (var p in FlagOffsets) if (r[p] > 1) return 0;
        return 2;
    }

    public static LogLayout ParseTsv(
        TextReader reader,
        string defaultId,
        string defaultName,
        bool isBuiltIn = false,
        string? sourcePath = null,
        string sourceKind = "布局库") {
        string id = defaultId;
        string name = defaultName;
        int? declaredSize = null;
        int maxRows = Layout.MaxRows;
        string? origin = null;
        List<Field> fields = [];

        int lineNo = 0;
        while (reader.ReadLine() is { } raw) {
            lineNo++;
            string trimmed = raw.Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed.StartsWith('#')) {
                int sep = trimmed.IndexOf(':');
                if (sep > 1) {
                    string key = trimmed[1..sep].Trim().ToLowerInvariant();
                    string val = trimmed[(sep + 1)..].Trim();
                    if (val.Length > 0) {
                        switch (key) {
                            case "id": id = val; break;
                            case "name": name = val; break;
                            case "size":
                                if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sz) && sz >= 12)
                                    declaredSize = sz;
                                break;
                            case "max_rows":
                                if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mr) && mr > 0)
                                    maxRows = mr;
                                break;
                            case "source": origin = val; break;
                        }
                    }
                }
                continue;
            }

            var parts = raw.Split('\t');
            if (parts.Length < 3)
                throw new InvalidDataException($"布局第 {lineNo} 行格式错误（需要至少 3 列：偏移、类型、字段名）：{trimmed}");
            if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int offset))
                throw new InvalidDataException($"布局第 {lineNo} 行偏移无效：{parts[0]}");
            string typeText = parts[1].Trim();
            if (typeText.Length != 1)
                throw new InvalidDataException($"布局第 {lineNo} 行类型码无效：{typeText}");
            char type = typeText[0];
            _ = Field.ByteSize(type); // validate type char
            string fieldName = parts[2].Trim();
            string? comment = parts.Length >= 4 && !string.IsNullOrWhiteSpace(parts[3]) ? parts[3].Trim() : null;
            fields.Add(new Field(offset, type, fieldName, comment));
        }

        if (fields.Count == 0)
            throw new InvalidDataException("布局文件未包含任何字段定义。");

        int maxEnd = fields.Max(f => f.Offset + f.Size);
        int size = declaredSize ?? maxEnd;
        if (size < maxEnd)
            throw new InvalidDataException($"布局声明行长 {size} 小于末字段结束位置 {maxEnd}。");

        return new LogLayout(id, name, size, [.. fields], isBuiltIn, sourcePath, sourceKind, origin, maxRows);
    }

    public static LogLayout LoadFile(string path, string sourceKind = "布局库") {
        string full = Path.GetFullPath(path);
        string stem = Path.GetFileNameWithoutExtension(full);
        using var reader = new StreamReader(full, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return ParseTsv(reader, $"file-{stem}", stem, isBuiltIn: false, sourcePath: full, sourceKind: sourceKind);
    }

    public string ToTsv() {
        var sb = new StringBuilder(Fields.Length * 42);
        sb.Append("# id: ").AppendLine(Id);
        sb.Append("# name: ").AppendLine(Name);
        sb.Append("# size: ").AppendLine(Size.ToString(CultureInfo.InvariantCulture));
        if (MaxRows != Layout.MaxRows)
            sb.Append("# max_rows: ").AppendLine(MaxRows.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(OriginInfo))
            sb.Append("# source: ").AppendLine(OriginInfo);
        foreach (var f in Fields) {
            sb.Append(f.Offset.ToString(CultureInfo.InvariantCulture))
              .Append('\t').Append(f.Type)
              .Append('\t').Append(f.Name);
            if (!string.IsNullOrWhiteSpace(f.Comment))
                sb.Append('\t').Append(f.Comment.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '));
            sb.AppendLine();
        }
        return sb.ToString();
    }
}

public static class LayoutRegistry {
    public static LogLayout BuiltIn1176 { get; } = LoadEmbedded("layout.tsv", "builtin-1176", "标准 1176B (旧版)");
    public static LogLayout BuiltIn1372 { get; } = LoadEmbedded("layout_1372.tsv", "builtin-1372", "标准 1372B (12.03新版)");

    public static LogLayout[] BuiltIns => [BuiltIn1176, BuiltIn1372];

    internal static Func<string, LogLayout?>? ExternalSchemaFileLoader { get; set; }

    static LogLayout LoadEmbedded(string suffix, string id, string name) {
        var asm = typeof(LogLayout).Assembly;
        string res = asm.GetManifestResourceNames().Single(s => s.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase) || s.Equals(suffix, StringComparison.OrdinalIgnoreCase));
        using var stream = asm.GetManifestResourceStream(res) ?? throw new InvalidOperationException($"找不到内置布局资源：{suffix}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return LogLayout.ParseTsv(reader, id, name, isBuiltIn: true, sourcePath: null, sourceKind: "内置");
    }

    public static string PrimaryLayoutsDirectory => Path.Combine(AppContext.BaseDirectory, "layouts");

    public static string FallbackLayoutsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "IMTS_LogViewer",
        "layouts");

    public static string[] SearchDirectories(string? extraDir = null) {
        List<string> dirs = [];
        void Add(string? d) {
            if (string.IsNullOrWhiteSpace(d)) return;
            string full = Path.GetFullPath(d);
            if (!dirs.Contains(full, StringComparer.OrdinalIgnoreCase)) dirs.Add(full);
        }
        Add(extraDir);
        Add(PrimaryLayoutsDirectory);
        Add(FallbackLayoutsDirectory);
        return [.. dirs];
    }

    public static string ResolveWritableLayoutsDirectory(string? preferredRoot = null) {
        foreach (string dir in SearchDirectories(preferredRoot)) {
            if (SshLogService.TryEnsureWritableDirectory(dir)) return dir;
        }
        throw new IOException("无法创建或写入 layouts 布局目录。");
    }

    public static LogLayout[] GetAvailableLayouts(string? logInputPath = null, string? extraLayoutsDir = null) {
        List<LogLayout> list = [];
        HashSet<string> seenPaths = new(StringComparer.OrdinalIgnoreCase);

        void TryAddTsv(string file, string kind) {
            string full = Path.GetFullPath(file);
            if (!seenPaths.Add(full)) return;
            try {
                list.Add(LogLayout.LoadFile(full, kind));
            } catch {
                // Skip malformed external layout files so valid layouts still load.
            }
        }

        // 1. Directory-local layout files take highest priority.
        string? logDir = ResolveInputDirectory(logInputPath);
        if (logDir is not null && Directory.Exists(logDir)) {
            string directTsv = Path.Combine(logDir, "layout.tsv");
            if (File.Exists(directTsv)) TryAddTsv(directTsv, "日志目录");
            try {
                foreach (string f in Directory.EnumerateFiles(logDir, "*.layout.tsv").OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                    TryAddTsv(f, "日志目录");
                PlcSchemaImporter.EnsureRegistered();
                if (ExternalSchemaFileLoader is { } loader) {
                    foreach (string name in new[] { "schema.st", "layout.st", "layout.xml", "schema.xml" }) {
                        string candidate = Path.Combine(logDir, name);
                        if (!File.Exists(candidate) || !seenPaths.Add(Path.GetFullPath(candidate))) continue;
                        try {
                            if (loader(candidate) is { } compiled) list.Add(compiled);
                        } catch {
                            // Ignore malformed companion schema files.
                        }
                    }
                }
            } catch {
                // Directory enumeration errors should not block built-in layouts.
            }
        }

        // 2. Installed / user layouts directory.
        foreach (string dir in SearchDirectories(extraLayoutsDir)) {
            if (!Directory.Exists(dir)) continue;
            try {
                foreach (string f in Directory.EnumerateFiles(dir, "*.tsv")
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .ThenBy(x => x, StringComparer.OrdinalIgnoreCase)) {
                    TryAddTsv(f, "布局库");
                }
            } catch {
                // Ignore unreadable external directories.
            }
        }

        // 3. Built-in verified layouts.
        list.Add(BuiltIn1372);
        list.Add(BuiltIn1176);

        return [.. list];
    }

    public static string SaveCustomLayout(LogLayout layout, string? alsoCopyToLogDir = null, string? preferredLayoutsDir = null) {
        string dir = ResolveWritableLayoutsDirectory(preferredLayoutsDir);
        string safeStem = SanitizeFileName(layout.Name);
        if (string.IsNullOrWhiteSpace(safeStem)) safeStem = $"layout_{layout.Size}B";
        if (!safeStem.Contains($"{layout.Size}", StringComparison.Ordinal)) safeStem = $"{safeStem}_{layout.Size}B";
        string targetPath = Path.Combine(dir, safeStem + ".tsv");
        string content = layout.ToTsv();
        WriteAtomic(targetPath, content);

        if (!string.IsNullOrWhiteSpace(alsoCopyToLogDir)) {
            string? logDir = ResolveInputDirectory(alsoCopyToLogDir);
            if (logDir is not null && Directory.Exists(logDir)) {
                WriteAtomic(Path.Combine(logDir, "layout.tsv"), content);
            }
        }
        return targetPath;
    }

    static void WriteAtomic(string path, string content) {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            File.WriteAllText(temp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temp, path, overwrite: true);
        } finally {
            if (File.Exists(temp)) {
                try { File.Delete(temp); } catch { }
            }
        }
    }

    static string? ResolveInputDirectory(string? path) {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try {
            string full = Path.GetFullPath(path);
            if (Directory.Exists(full)) return full;
            if (File.Exists(full)) return Path.GetDirectoryName(full);
            return Directory.Exists(Path.GetDirectoryName(full)) ? Path.GetDirectoryName(full) : null;
        } catch {
            return null;
        }
    }

    public static string SanitizeFileName(string raw) {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw.Trim()) {
            if (Array.IndexOf(invalid, ch) >= 0 || ch is ' ' or '/' or '\\') sb.Append('_');
            else sb.Append(ch);
        }
        string cleaned = Regex.Replace(sb.ToString(), "_+", "_").Trim('_', '.');
        return cleaned.Length > 64 ? cleaned[..64] : cleaned;
    }
}

public static class LogLayoutProber {
    const int SampleHeaderBytes = 256 * 1024;
    const int MaxSampleFiles = 8;
    const int MaxSampleRowsPerFile = 48;

    sealed record SampleFile(string Path, long Length, byte[] Head);

    static SampleFile[] ReadSamples(string[] logPaths) {
        var ordered = logPaths
            .Select(p => (Path: p, Info: new FileInfo(p)))
            .Where(x => x.Info.Exists)
            .OrderByDescending(x => x.Info.Length > 0)
            .ThenBy(x => Path.GetFileName(x.Path).StartsWith("log_", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(x => x.Info.Length)
            .Take(MaxSampleFiles)
            .ToArray();

        List<SampleFile> samples = [];
        foreach (var (p, info) in ordered) {
            int toRead = (int)Math.Min(info.Length, SampleHeaderBytes);
            byte[] buf = new byte[toRead];
            if (toRead > 0) {
                using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read);
                fs.ReadExactly(buf);
            }
            samples.Add(new SampleFile(p, info.Length, buf));
        }
        return [.. samples];
    }

    public static LayoutMatch Evaluate(LogLayout layout, string[] logPaths) =>
        Evaluate(layout, ReadSamples(logPaths), priorityBonus: 0);

    static LayoutMatch Evaluate(LogLayout layout, SampleFile[] samples, int priorityBonus) {
        int totalFiles = samples.Length;
        int nonEmptyFiles = 0;
        int exactDivFiles = 0;
        int withinMaxRowsFiles = 0;
        int validRows = 0;
        int placeholderRows = 0;
        int adjacentRows = 0;
        int invalidRows = 0;

        foreach (var f in samples) {
            if (f.Length == 0) continue;
            nonEmptyFiles++;
            bool exact = f.Length % layout.Size == 0;
            if (exact) exactDivFiles++;
            if (f.Length / layout.Size <= layout.MaxRows) withinMaxRowsFiles++;

            int rowsInHead = Math.Min(f.Head.Length / layout.Size, MaxSampleRowsPerFile);
            uint prevSec = 0;
            int prevSeq = 0;
            bool hasPrevValid = false;

            for (int i = 0; i < rowsInHead; i++) {
                var row = f.Head.AsSpan(i * layout.Size, layout.Size);
                uint sec = Layout.Seconds(row);
                uint ms = Layout.Millis(row);
                int seq = Layout.Sequence(row);
                int cls = layout.Classify(row, sec, ms);
                if (cls == 2) {
                    validRows++;
                    if (hasPrevValid && (long)seq - prevSeq == 1 && (long)sec - prevSec is >= 0 and <= 1)
                        adjacentRows++;
                    prevSec = sec;
                    prevSeq = seq;
                    hasPrevValid = true;
                } else if (cls == 1) {
                    placeholderRows++;
                    hasPrevValid = false;
                } else {
                    invalidRows++;
                    hasPrevValid = false;
                }
            }
        }

        int checkedRows = validRows + placeholderRows + invalidRows;
        int score = 0;
        if (nonEmptyFiles > 0) {
            score += (int)Math.Round(1000.0 * exactDivFiles / nonEmptyFiles);
            score += (int)Math.Round(220.0 * withinMaxRowsFiles / nonEmptyFiles);
        }
        if (checkedRows > 0) {
            score += (int)Math.Round(600.0 * validRows / checkedRows);
            score += (int)Math.Round(300.0 * placeholderRows / checkedRows);
            score -= (int)Math.Round(1400.0 * invalidRows / checkedRows);
        }
        if (validRows > 1) {
            score += (int)Math.Round(450.0 * adjacentRows / (validRows - 1));
        }

        // Only award priority tie-breaker if this candidate actually matches structurally.
        bool plausible = (validRows > 0 && validRows > invalidRows && (adjacentRows > 0 || validRows == checkedRows || exactDivFiles == nonEmptyFiles))
            || (placeholderRows > 0 && invalidRows == 0 && exactDivFiles == nonEmptyFiles);
        if (plausible) score += priorityBonus;
        else score = Math.Min(score, -1);

        return new LayoutMatch(layout, exactDivFiles, nonEmptyFiles, validRows, placeholderRows, adjacentRows, invalidRows, score);
    }

    public static LogLayout? AutoSelect(string[] logPaths, IReadOnlyList<LogLayout> candidates, out LayoutProbeResult? probed, out LayoutMatch[] rankings) {
        probed = null;
        if (candidates.Count == 0) {
            rankings = [];
            return null;
        }
        var samples = ReadSamples(logPaths);
        // If all files are empty (0 bytes), preserve legacy behavior by returning BuiltIn1176 (or first candidate).
        if (samples.All(s => s.Length == 0)) {
            var fallback = candidates.FirstOrDefault(c => c.Id == LayoutRegistry.BuiltIn1176.Id) ?? candidates[0];
            rankings = [new LayoutMatch(fallback, 0, 0, 0, 0, 0, 0, 0)];
            return fallback;
        }

        List<LayoutMatch> evaluated = [];
        for (int i = 0; i < candidates.Count; i++) {
            var c = candidates[i];
            int bonus = c.SourceKind == "日志目录" ? 90 : c.SourceKind == "布局库" ? 40 : 0;
            // Slight ordering preference earlier in list among equal kinds.
            bonus += Math.Max(0, 20 - i);
            evaluated.Add(Evaluate(c, samples, bonus));
        }

        rankings = evaluated.OrderByDescending(m => m.Score).ToArray();
        var best = rankings[0];

        // Accept if positive score and actually matched valid/placeholder rows with good integrity.
        if (best.Score > 0 && (best.ValidRows > 0 || best.PlaceholderRows > 0)) {
            // Double-check against a suspicious case: only row 0 matched (offset 0 header), row 1+ failed.
            bool singleHeadCoincidence = best.ValidRows <= samples.Length && best.InvalidRows > 0 && best.AdjacentRows == 0 && best.ExactDivFiles == 0;
            if (!singleHeadCoincidence) return best.Layout;
        }

        // All known layouts failed; probe unknown row size directly from raw binary.
        probed = ProbeRowSize(samples);

        // If files are corrupt/random and probing also found no valid row cadence, fall back to BuiltIn1176 so
        // LogCatalog.Scan reports INVALID_ROWS / TRAILING_BYTES instead of falsely claiming a valid unknown layout.
        if (probed is null) {
            return candidates.FirstOrDefault(c => c.Id == LayoutRegistry.BuiltIn1176.Id) ?? candidates[0];
        }

        return null;
    }

    public static LayoutProbeResult? ProbeRowSize(string[] logPaths) => ProbeRowSize(ReadSamples(logPaths));

    static LayoutProbeResult? ProbeRowSize(SampleFile[] samples) {
        var nonEmpty = samples.Where(s => s.Head.Length >= 128).ToArray();
        if (nonEmpty.Length == 0) return null;

        // Pick a file whose start (or early aligned offset) contains a valid timestamp header.
        SampleFile? anchorFile = null;
        int startOffset = -1;
        foreach (var f in nonEmpty) {
            int maxScan = Math.Min(f.Head.Length - 12, 65536);
            for (int off = 0; off <= maxScan; off += 4) {
                uint sec = BinaryPrimitives.ReadUInt32LittleEndian(f.Head.AsSpan(off));
                uint ms = BinaryPrimitives.ReadUInt32LittleEndian(f.Head.AsSpan(off + 4));
                if (sec is >= 946684800 and <= 4102444800 && ms <= 999) {
                    anchorFile = f;
                    startOffset = off;
                    break;
                }
            }
            if (anchorFile is not null) break;
        }

        if (anchorFile is null || startOffset < 0) return null;

        ReadOnlySpan<byte> data = anchorFile.Head;
        uint sec0 = BinaryPrimitives.ReadUInt32LittleEndian(data[startOffset..]);
        int seq0 = BinaryPrimitives.ReadInt32LittleEndian(data[(startOffset + 8)..]);
        int maxStride = Math.Min(65536, (data.Length - startOffset) / 2);

        LayoutProbeResult? best = null;
        int bestScore = -1;

        for (int stride = 64; stride <= maxStride; stride += 4) {
            int nextOff = startOffset + stride;
            int seq1 = BinaryPrimitives.ReadInt32LittleEndian(data[(nextOff + 8)..]);
            if ((long)seq1 - seq0 != 1) continue;

            uint sec1 = BinaryPrimitives.ReadUInt32LittleEndian(data[nextOff..]);
            uint ms1 = BinaryPrimitives.ReadUInt32LittleEndian(data[(nextOff + 4)..]);
            if ((long)sec1 - sec0 is < 0 or > 1 || ms1 > 999) continue;

            // Verify consecutive rows with this stride.
            int verified = 2;
            uint prevSec = sec1;
            int prevSeq = seq1;
            Dictionary<int, int> msDeltaVotes = [];
            uint prevMs = ms1;

            int maxRows = Math.Min(64, (data.Length - startOffset) / stride);
            for (int r = 2; r < maxRows; r++) {
                int o = startOffset + r * stride;
                uint s = BinaryPrimitives.ReadUInt32LittleEndian(data[o..]);
                uint m = BinaryPrimitives.ReadUInt32LittleEndian(data[(o + 4)..]);
                int q = BinaryPrimitives.ReadInt32LittleEndian(data[(o + 8)..]);
                if ((long)q - prevSeq != 1 || (long)s - prevSec is < 0 or > 1 || m > 999) break;
                verified++;
                if (s == prevSec && m > prevMs) {
                    int dm = (int)(m - prevMs);
                    msDeltaVotes[dm] = msDeltaVotes.GetValueOrDefault(dm) + 1;
                }
                prevSec = s;
                prevMs = m;
                prevSeq = q;
            }

            if (verified < 3) continue;

            int exactDiv = nonEmpty.Count(f => f.Length % stride == 0);
            int score = verified * 100 + exactDiv * 1000;
            if (startOffset % stride == 0) score += 200;

            if (score > bestScore) {
                bestScore = score;
                int? estPeriod = msDeltaVotes.Count > 0 ? msDeltaVotes.MaxBy(kv => kv.Value).Key : null;
                best = new LayoutProbeResult(stride, exactDiv, nonEmpty.Length, verified, sec0, estPeriod);
            }
        }

        return best;
    }
}
