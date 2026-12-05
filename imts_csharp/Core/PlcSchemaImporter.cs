using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Imts;

public sealed record CodesysInstallation(string ExePath, string ProfileName, string VersionLabel) {
    public override string ToString() => $"{VersionLabel} · {ProfileName}";
}

public sealed record FieldDiffItem(
    string Kind, // "新增" | "变更" | "移除" | "不变"
    string Name,
    int? OldOffset,
    char? OldType,
    int? NewOffset,
    char? NewType,
    string? Comment) {
    public string OldSpec => OldOffset is int o && OldType is char t ? $"@{o} ({PlcSchemaImporter.TypeLabel(t)})" : "—";
    public string NewSpec => NewOffset is int o && NewType is char t ? $"@{o} ({PlcSchemaImporter.TypeLabel(t)})" : "—";
}

public sealed record LayoutDiffResult(
    LogLayout Baseline,
    LogLayout Candidate,
    FieldDiffItem[] Added,
    FieldDiffItem[] Changed,
    FieldDiffItem[] Removed,
    string[] Highlights) {
    public int SizeDelta => Candidate.Size - Baseline.Size;
    public int UnchangedCount => Candidate.Fields.Length - Added.Length - Changed.Length;
}

public sealed record LayoutVerificationResult(
    bool HasLogSample,
    bool ExactMatch,
    int ExactDivFiles,
    int TotalFiles,
    int ValidRows,
    int PlaceholderRows,
    int InvalidRows,
    int? ProbedRowSize,
    int? EstimatedPeriodMs,
    string? FirstTime,
    string Summary);

public sealed record SchemaImportResult(
    LogLayout Layout,
    string RootStructName,
    int PackMode,
    string[] AvailableRootStructs,
    string[] Warnings,
    LayoutDiffResult DiffFromBaseline,
    LayoutVerificationResult Verification,
    string? ExtractedSourceText = null);

public static class PlcSchemaImporter {
    sealed record StructFieldDef(string Name, string TypeExpr, string? Comment);
    sealed record StructDef(string Name, StructFieldDef[] Members, int? PackMode, string? BaseStructName = null);
    sealed record ParsedSchema(
        Dictionary<string, StructDef> Structs,
        Dictionary<string, char> Enums,
        Dictionary<string, string> Aliases,
        Dictionary<string, long> Constants,
        List<string> RootHints,
        List<string> Warnings);

    static readonly Regex TypeBlockRegex = new(
        @"(?:\{attribute\s+'pack_mode'\s*:=\s*'(\d+)'\}\s*)*TYPE\s+([A-Za-z_]\w*)\s*(?:EXTENDS\s+([A-Za-z_]\w*)\s*)?:\s*(.*?)END_TYPE",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    static readonly Regex VarGlobalBlockRegex = new(
        @"VAR_GLOBAL(?:\s+CONSTANT)?\b(.*?)END_VAR",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    static readonly Regex ArrayTypeRegex = new(
        @"^ARRAY\s*\[\s*(.+?)\s*\]\s*OF\s+(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    static readonly Regex StringTypeRegex = new(
        @"^(W?STRING)(?:\s*[\(\[]\s*(.+?)\s*[\)\]])?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static readonly Regex SubrangeTypeRegex = new(
        @"^([A-Za-z_]\w*)\s*\(\s*-?\d+\s*\.\.\s*-?\d+\s*\)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static readonly Regex RootArrayHintRegex = new(
        @"\barstRow\w*\s*:\s*ARRAY\s*\[.*?\]\s*OF\s+([A-Za-z_]\w*)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    static readonly Regex SizeOfHintRegex = new(
        @"SIZEOF\s*\(\s*([A-Za-z_][\w\.\[\]0-9]*)\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static readonly Regex CommToPlcIndexRegex = new(@"^byImportNearestMoverTargetStaID_(\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex CommFromPlcIndexRegex = new(@"^byImportTargetStation_(\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static PlcSchemaImporter() {
        LayoutRegistry.ExternalSchemaFileLoader = TryCompileCompanionFile;
    }

    internal static void EnsureRegistered() {
        LayoutRegistry.ExternalSchemaFileLoader ??= TryCompileCompanionFile;
    }

    public static string TypeLabel(char type) => type switch {
        'B' => "BOOL/BYTE (1B)",
        'b' => "SINT (1B)",
        'h' => "INT (2B)",
        'H' => "UINT/WORD (2B)",
        'i' => "DINT (4B)",
        'I' => "UDINT/DT (4B)",
        'q' => "LINT (8B)",
        'Q' => "ULINT (8B)",
        'f' => "REAL (4B)",
        'd' => "LREAL (8B)",
        _ => type.ToString()
    };

    public static LogLayout? TryCompileCompanionFile(string filePath) {
        try {
            var res = ImportFromTextOrXmlFile(filePath, verifyLogPath: null);
            return new LogLayout(
                res.Layout.Id,
                res.Layout.Name,
                res.Layout.Size,
                res.Layout.Fields,
                isBuiltIn: false,
                sourcePath: Path.GetFullPath(filePath),
                sourceKind: "日志目录",
                originInfo: Path.GetFileName(filePath),
                maxRows: res.Layout.MaxRows);
        } catch {
            return null;
        }
    }

    public static SchemaImportResult ImportFromStText(
        string stText,
        string sourceLabel = "ST 结构体源码",
        string? verifyLogPath = null,
        string? preferredRootStruct = null,
        int? preferredPackMode = null) {
        if (string.IsNullOrWhiteSpace(stText))
            throw new InvalidDataException("结构体源码不能为空。");
        var schema = ParseStSources([("ST", stText)]);
        return CompileSchema(schema, sourceLabel, verifyLogPath, preferredRootStruct, preferredPackMode);
    }

    public static SchemaImportResult ImportFromTextOrXmlFile(
        string filePath,
        string? verifyLogPath = null,
        string? preferredRootStruct = null,
        int? preferredPackMode = null) {
        string full = Path.GetFullPath(filePath);
        if (!File.Exists(full)) throw new FileNotFoundException("找不到指定的程序或源码文件。", full);
        string ext = Path.GetExtension(full).ToLowerInvariant();
        string name = Path.GetFileName(full);

        if (ext == ".tsv") {
            var layout = LogLayout.LoadFile(full, "布局文件");
            var baseline = PickBaseline(layout);
            var diff = Compare(baseline, layout);
            var verify = Verify(layout, verifyLogPath);
            return new SchemaImportResult(layout, "(TSV 布局)", 8, [], [], diff, verify);
        }

        string text = File.ReadAllText(full, Encoding.UTF8);
        if (ext == ".xml" || text.TrimStart().StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) || text.TrimStart().StartsWith("<project", StringComparison.OrdinalIgnoreCase)) {
            var schema = ParsePlcOpenXml(text);
            return CompileSchema(schema, name, verifyLogPath, preferredRootStruct, preferredPackMode);
        }

        var stSchema = ParseStSources([(name, text)]);
        return CompileSchema(stSchema, name, verifyLogPath, preferredRootStruct, preferredPackMode);
    }

    public static async Task<SchemaImportResult> ImportFromCodesysProjectAsync(
        string projectPath,
        CodesysInstallation? installation = null,
        string? verifyLogPath = null,
        string? preferredRootStruct = null,
        int? preferredPackMode = null,
        IProgress<string>? progress = null,
        CancellationToken token = default) {
        string full = Path.GetFullPath(projectPath);
        if (!File.Exists(full)) throw new FileNotFoundException("找不到 CODESYS 工程文件。", full);

        var cds = installation ?? DetectCodesysInstallations().FirstOrDefault()
            ?? throw new InvalidOperationException("本机未检测到 CODESYS 3.5 安装目录。如果当前电脑未安装 CODESYS，请在 CODESYS 中导出 PLCopenXML (.xml) 或复制 Log 目录下的结构体 ST 源码后直接导入。");

        var sources = await ExtractSourcesFromProjectAsync(full, cds, progress, token).ConfigureAwait(false);
        progress?.Report("正在编译结构体偏移并比对变量…");
        var schema = ParseStSources(sources);
        string bundle = string.Join("\n\n", sources.Select(s => $"// === {s.Name} ===\n{s.Text}"));
        return CompileSchema(schema, Path.GetFileName(full), verifyLogPath, preferredRootStruct, preferredPackMode) with { ExtractedSourceText = bundle };
    }

    public static CodesysInstallation[] DetectCodesysInstallations() {
        List<CodesysInstallation> found = [];
        string[] programDirs = [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        ];

        var profiles = DiscoverProfiles();

        foreach (string root in programDirs.Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d)).Distinct(StringComparer.OrdinalIgnoreCase)) {
            string[] candidates;
            try {
                candidates = Directory.GetDirectories(root, "CODESYS*");
            } catch {
                continue;
            }
            foreach (string dir in candidates) {
                string exe = Path.Combine(dir, "CODESYS", "Common", "CODESYS.exe");
                if (!File.Exists(exe)) exe = Path.Combine(dir, "Common", "CODESYS.exe");
                if (!File.Exists(exe)) continue;
                string versionLabel = Path.GetFileName(dir);
                string profile = MatchProfileForDirectory(dir, versionLabel, profiles);
                if (!found.Any(x => x.ExePath.Equals(exe, StringComparison.OrdinalIgnoreCase)))
                    found.Add(new CodesysInstallation(exe, profile, versionLabel));
            }
        }

        return found.OrderByDescending(x => x.VersionLabel, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    static string[] DiscoverProfiles() {
        List<string> result = [];
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string[] dirs = [
            Path.Combine(programData, "CODESYS", "Profiles")
        ];
        foreach (string d in dirs) {
            if (!Directory.Exists(d)) continue;
            try {
                foreach (string f in Directory.EnumerateFiles(d, "*.profile")) {
                    string name = Path.GetFileNameWithoutExtension(f);
                    if (!string.IsNullOrWhiteSpace(name)) result.Add(name);
                }
            } catch { }
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    static string MatchProfileForDirectory(string installDir, string versionLabel, string[] globalProfiles) {
        string localProfileDir = Path.Combine(installDir, "CODESYS", "Profiles");
        if (Directory.Exists(localProfileDir)) {
            try {
                var local = Directory.EnumerateFiles(localProfileDir, "*.profile")
                    .Select(Path.GetFileNameWithoutExtension)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .OrderByDescending(s => s, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(local)) return local!;
            } catch { }
        }

        // Match version digits like 3.5.18.50 -> "SP18 Patch 5"
        var m = Regex.Match(versionLabel, @"3\.5\.(\d+)\.(\d+)");
        if (m.Success) {
            string sp = "SP" + m.Groups[1].Value;
            int patch = int.Parse(m.Groups[2].Value) / 10;
            string patchTag = patch > 0 ? $"Patch {patch}" : "";
            var exact = globalProfiles.FirstOrDefault(p =>
                p.Contains(sp, StringComparison.OrdinalIgnoreCase) &&
                (patchTag.Length == 0 || p.Contains(patchTag, StringComparison.OrdinalIgnoreCase)));
            if (exact is not null) return exact;
            var bySp = globalProfiles.FirstOrDefault(p => p.Contains(sp, StringComparison.OrdinalIgnoreCase));
            if (bySp is not null) return bySp;
            return patch > 0 ? $"CODESYS V3.5 {sp} Patch {patch}" : $"CODESYS V3.5 {sp}";
        }

        return globalProfiles.FirstOrDefault() ?? "CODESYS V3.5 SP18 Patch 5";
    }

    static async Task<List<(string Name, string Text)>> ExtractSourcesFromProjectAsync(
        string projectPath,
        CodesysInstallation cds,
        IProgress<string>? progress,
        CancellationToken token) {
        string tempDir = Path.Combine(Path.GetTempPath(), "imts_cds_" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(tempDir);
        try {
            progress?.Report("正在创建只读临时工程副本（不改动原 .project）…");
            string copyPath = Path.Combine(tempDir, "target.project");
            await Task.Run(() => File.Copy(projectPath, copyPath, overwrite: true), token).ConfigureAwait(false);

            string outputJson = Path.Combine(tempDir, "dump.json");
            string scriptPath = Path.Combine(tempDir, "extract.py");
            string script = BuildCodesysExtractScript(copyPath, outputJson);
            await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false), token).ConfigureAwait(false);

            progress?.Report($"正在静默调用 {cds.VersionLabel} 读取结构体与常量（约 30–50 秒）…");
            var psi = new ProcessStartInfo {
                FileName = cds.ExePath,
                Arguments = $"--profile=\"{cds.ProfileName}\" --noUI --runscript=\"{scriptPath}\"",
                WorkingDirectory = tempDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi) ?? throw new IOException($"无法启动 CODESYS：{cds.ExePath}");
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, timeoutCts.Token);
            try {
                await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            } catch (OperationCanceledException) {
                try { proc.Kill(entireProcessTree: true); } catch { }
                if (token.IsCancellationRequested) throw;
                throw new TimeoutException("CODESYS 无界面读取超时（超过 180 秒）。可改用 CODESYS 导出 PLCopenXML (.xml) 后秒级导入。");
            }

            string stderr = await stderrTask.ConfigureAwait(false);
            if (!File.Exists(outputJson)) {
                string stdout = await stdoutTask.ConfigureAwait(false);
                string hint = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
                if (hint.Length > 300) hint = hint[..300] + "…";
                throw new InvalidOperationException($"CODESYS 未产出结构导出文件（退出码 {proc.ExitCode}，Profile：{cds.ProfileName}）。{(hint.Length > 0 ? "输出：" + hint : "")}");
            }

            string rawJson = await File.ReadAllTextAsync(outputJson, Encoding.UTF8, token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.TryGetProperty("error", out var errProp) && errProp.GetString() is { Length: > 0 } errText)
                throw new InvalidOperationException($"CODESYS 读取工程失败：{errText}");

            List<(string Name, string Text)> sources = [];
            if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array) {
                foreach (var item in items.EnumerateArray()) {
                    string objName = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    string decl = item.TryGetProperty("decl", out var d) ? d.GetString() ?? "" : "";
                    string impl = item.TryGetProperty("impl", out var im) ? im.GetString() ?? "" : "";
                    string combined = string.IsNullOrWhiteSpace(impl) ? decl : decl + "\n" + impl;
                    if (!string.IsNullOrWhiteSpace(combined))
                        sources.Add((objName, combined));
                }
            }

            if (sources.Count == 0)
                throw new InvalidDataException("从 CODESYS 工程中未提取到任何 DUT / GVL 声明。");
            return sources;
        } finally {
            try {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            } catch { }
        }
    }

    static string BuildCodesysExtractScript(string projectPath, string outputJsonPath) {
        string pEsc = projectPath.Replace("\\", "\\\\");
        string oEsc = outputJsonPath.Replace("\\", "\\\\");
        return $$"""
import codecs, json

PROJECT_PATH = r"{{pEsc}}"
OUTPUT_PATH = r"{{oEsc}}"

def safe_text(obj, attr):
    try:
        sub = getattr(obj, attr, None)
        if sub is not None:
            return sub.text or ""
    except Exception:
        pass
    return ""

result = {"items": [], "error": ""}
proj = None
try:
    proj = projects.open(PROJECT_PATH, primary=True)
    for node in proj.get_children(recursive=True):
        try:
            name = getattr(node, "get_name", lambda: "")() or ""
            decl = safe_text(node, "textual_declaration")
            impl = safe_text(node, "textual_implementation")
            if not decl and not impl:
                continue
            upper_decl = decl.upper()
            keep = ("TYPE " in upper_decl and "END_TYPE" in upper_decl) or ("VAR_GLOBAL" in upper_decl)
            if not keep:
                probe = (name + "\n" + decl + "\n" + impl).lower()
                if ("sysfilewrite" in probe) or ("st_logrow" in probe) or ("arstrow" in probe) or ("log" in name.lower()):
                    keep = True
            if keep:
                result["items"].append({"name": name, "decl": decl, "impl": impl})
        except Exception:
            pass
except Exception as ex:
    result["error"] = str(ex)
finally:
    if proj is not None:
        try:
            proj.close()
        except Exception:
            pass

with codecs.open(OUTPUT_PATH, "w", "utf-8") as f:
    f.write(json.dumps(result, ensure_ascii=False))
""";
    }

    static ParsedSchema ParsePlcOpenXml(string xmlText) {
        var doc = XDocument.Parse(xmlText, LoadOptions.PreserveWhitespace);
        var structs = new Dictionary<string, StructDef>(StringComparer.OrdinalIgnoreCase);
        var enums = new Dictionary<string, char>(StringComparer.OrdinalIgnoreCase);
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var constants = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        List<string> rootHints = [];
        List<string> warnings = [];
        List<(string Name, string Text)> embeddedSt = [];

        // 1. Parse global constant declarations.
        foreach (var gv in doc.Descendants().Where(e => e.Name.LocalName.Equals("globalVars", StringComparison.OrdinalIgnoreCase))) {
            string gvlName = gv.Attribute("name")?.Value ?? "";
            foreach (var v in gv.Elements().Where(e => e.Name.LocalName.Equals("variable", StringComparison.OrdinalIgnoreCase))) {
                string vName = v.Attribute("name")?.Value ?? "";
                if (string.IsNullOrWhiteSpace(vName)) continue;
                var simple = v.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("simpleValue", StringComparison.OrdinalIgnoreCase));
                string? rawVal = simple?.Attribute("value")?.Value;
                if (rawVal is not null && TryParseIntLiteral(rawVal, out long val)) {
                    constants[vName] = val;
                    if (!string.IsNullOrWhiteSpace(gvlName)) constants[$"{gvlName}.{vName}"] = val;
                }
                // Detect root hint like arstRow : ARRAY[...] OF ST_LogRow
                if (vName.Contains("Row", StringComparison.OrdinalIgnoreCase)) {
                    var derived = v.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("derived", StringComparison.OrdinalIgnoreCase));
                    string? tName = derived?.Attribute("name")?.Value;
                    if (!string.IsNullOrWhiteSpace(tName)) rootHints.Add(tName);
                }
            }
        }

        // 2. Parse <dataType name="..."> nodes.
        foreach (var dt in doc.Descendants().Where(e => e.Name.LocalName.Equals("dataType", StringComparison.OrdinalIgnoreCase))) {
            string name = dt.Attribute("name")?.Value?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(name)) continue;
            var baseType = dt.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("baseType", StringComparison.OrdinalIgnoreCase));
            var inner = baseType?.Elements().FirstOrDefault();
            if (inner is null) continue;

            string kind = inner.Name.LocalName;
            if (kind.Equals("struct", StringComparison.OrdinalIgnoreCase)) {
                List<StructFieldDef> members = [];
                foreach (var v in inner.Elements().Where(e => e.Name.LocalName.Equals("variable", StringComparison.OrdinalIgnoreCase))) {
                    string fName = v.Attribute("name")?.Value?.Trim() ?? "";
                    if (string.IsNullOrWhiteSpace(fName)) continue;
                    var typeEl = v.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("type", StringComparison.OrdinalIgnoreCase))?.Elements().FirstOrDefault();
                    if (typeEl is null) continue;
                    string typeExpr = XmlTypeToSt(typeEl);
                    string? comment = ExtractXmlDoc(v);
                    members.Add(new StructFieldDef(fName, typeExpr, comment));
                }
                if (members.Count > 0) structs[name] = new StructDef(name, [.. members], PackMode: null);
            } else if (kind.Equals("enum", StringComparison.OrdinalIgnoreCase)) {
                enums[name] = 'h';
            } else {
                aliases[name] = XmlTypeToSt(inner);
            }
        }

        // 3. Also pick up any raw ST snippets embedded inside PLCopenXML (e.g. CODESYS InterfaceAsPlainText).
        foreach (var el in doc.Descendants().Where(e => e.Name.LocalName is "InterfaceAsPlainText" or "ST")) {
            string t = el.Value;
            if (t.Contains("TYPE ", StringComparison.OrdinalIgnoreCase) || t.Contains("VAR_GLOBAL", StringComparison.OrdinalIgnoreCase) || t.Contains("SIZEOF", StringComparison.OrdinalIgnoreCase))
                embeddedSt.Add(("XML_ST", t));
        }
        if (embeddedSt.Count > 0) {
            var fromSt = ParseStSources(embeddedSt);
            foreach (var kv in fromSt.Constants) constants.TryAdd(kv.Key, kv.Value);
            foreach (var kv in fromSt.Enums) enums.TryAdd(kv.Key, kv.Value);
            foreach (var kv in fromSt.Aliases) aliases.TryAdd(kv.Key, kv.Value);
            foreach (var kv in fromSt.Structs) structs.TryAdd(kv.Key, kv.Value);
            rootHints.AddRange(fromSt.RootHints);
        }

        return new ParsedSchema(structs, enums, aliases, constants, rootHints, warnings);
    }

    static string XmlTypeToSt(XElement el) {
        string local = el.Name.LocalName;
        if (local.Equals("derived", StringComparison.OrdinalIgnoreCase))
            return el.Attribute("name")?.Value?.Trim() ?? "INT";
        if (local.Equals("array", StringComparison.OrdinalIgnoreCase)) {
            var dims = el.Elements().Where(e => e.Name.LocalName.Equals("dimension", StringComparison.OrdinalIgnoreCase))
                .Select(d => $"{d.Attribute("lower")?.Value?.Trim() ?? "0"}..{d.Attribute("upper")?.Value?.Trim() ?? "0"}")
                .ToArray();
            var elemTypeEl = el.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("baseType", StringComparison.OrdinalIgnoreCase))?.Elements().FirstOrDefault();
            string elemType = elemTypeEl is not null ? XmlTypeToSt(elemTypeEl) : "BYTE";
            return $"ARRAY[{string.Join(", ", dims)}] OF {elemType}";
        }
        if (local.Equals("string", StringComparison.OrdinalIgnoreCase) || local.Equals("wstring", StringComparison.OrdinalIgnoreCase)) {
            string? len = el.Attribute("length")?.Value;
            return len is not null ? $"{local.ToUpperInvariant()}({len})" : local.ToUpperInvariant();
        }
        return local.ToUpperInvariant();
    }

    static string? ExtractXmlDoc(XElement varEl) {
        var docEl = varEl.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("documentation", StringComparison.OrdinalIgnoreCase));
        if (docEl is null) return null;
        string s = Regex.Replace(docEl.Value, @"\s+", " ").Trim();
        return s.Length == 0 ? null : s;
    }

    static ParsedSchema ParseStSources(IEnumerable<(string Name, string Text)> sources) {
        var structs = new Dictionary<string, StructDef>(StringComparer.OrdinalIgnoreCase);
        var enums = new Dictionary<string, char>(StringComparer.OrdinalIgnoreCase);
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var constants = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        List<string> rootHints = [];
        List<string> warnings = [];

        foreach (var (objName, rawText) in sources) {
            if (string.IsNullOrWhiteSpace(rawText)) continue;
            string noBlockComments = StripBlockCommentsPreserveLines(rawText);

            // Extract root struct hints from array/variable declarations or SIZEOF(...)
            foreach (Match m in RootArrayHintRegex.Matches(noBlockComments)) {
                string t = m.Groups[1].Value.Trim();
                if (!rootHints.Contains(t, StringComparer.OrdinalIgnoreCase)) rootHints.Add(t);
            }
            foreach (Match m in SizeOfHintRegex.Matches(noBlockComments)) {
                string expr = m.Groups[1].Value.Trim();
                if (expr.StartsWith("ST_", StringComparison.OrdinalIgnoreCase) && !rootHints.Contains(expr, StringComparer.OrdinalIgnoreCase))
                    rootHints.Add(expr);
            }

            // Parse VAR_GLOBAL [CONSTANT] blocks for array dimension constants.
            foreach (Match gv in VarGlobalBlockRegex.Matches(noBlockComments)) {
                ParseConstantsBlock(gv.Groups[1].Value, objName, constants);
            }

            // Parse TYPE ... END_TYPE declarations.
            foreach (Match tm in TypeBlockRegex.Matches(noBlockComments)) {
                int? packMode = tm.Groups[1].Success && int.TryParse(tm.Groups[1].Value, out int pm) ? pm : null;
                string typeName = tm.Groups[2].Value.Trim();
                string? baseStruct = tm.Groups[3].Success ? tm.Groups[3].Value.Trim() : null;
                string body = tm.Groups[4].Value;

                var structMatch = Regex.Match(body, @"\bSTRUCT\b(.*?)\bEND_STRUCT\b", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
                if (structMatch.Success) {
                    var members = ParseStructMembers(structMatch.Groups[1].Value);
                    structs[typeName] = new StructDef(typeName, members, packMode, baseStruct);
                    continue;
                }

                string cleanBody = StripLineComments(body).Trim();
                if (cleanBody.StartsWith('(')) {
                    // Enumeration: optional base type after ')'
                    int close = cleanBody.LastIndexOf(')');
                    char baseChar = 'h';
                    if (close > 0) {
                        string after = cleanBody[(close + 1)..].Trim().TrimEnd(';').Trim();
                        if (TryPrimitive(after, out _, out _, out char explicitChar)) baseChar = explicitChar;
                    }
                    enums[typeName] = baseChar;
                    continue;
                }

                string aliasTarget = cleanBody.TrimEnd(';').Trim();
                if (!string.IsNullOrWhiteSpace(aliasTarget) && !aliasTarget.Contains('\n')) {
                    aliases[typeName] = aliasTarget;
                }
            }
        }

        // Resolve constants defined in terms of other constants (up to 4 passes).
        return new ParsedSchema(structs, enums, aliases, constants, rootHints, warnings);
    }

    static void ParseConstantsBlock(string body, string gvlName, Dictionary<string, long> constants) {
        var pending = new List<(string Name, string Expr)>();
        foreach (string rawLine in body.Replace("\r", "").Split('\n')) {
            string line = StripLineComments(rawLine).Trim();
            if (line.Length == 0) continue;
            var m = Regex.Match(line, @"^([A-Za-z_]\w*)\s*:\s*[A-Za-z_]\w*\s*:=\s*([^;]+);?", RegexOptions.CultureInvariant);
            if (!m.Success) continue;
            string name = m.Groups[1].Value.Trim();
            string expr = m.Groups[2].Value.Trim();
            if (TryEvaluateIntExpr(expr, constants, out long val)) {
                constants[name] = val;
                if (!string.IsNullOrWhiteSpace(gvlName)) constants[$"{gvlName}.{name}"] = val;
            } else {
                pending.Add((name, expr));
            }
        }
        for (int pass = 0; pass < 4 && pending.Count > 0; pass++) {
            for (int i = pending.Count - 1; i >= 0; i--) {
                if (TryEvaluateIntExpr(pending[i].Expr, constants, out long val)) {
                    constants[pending[i].Name] = val;
                    if (!string.IsNullOrWhiteSpace(gvlName)) constants[$"{gvlName}.{pending[i].Name}"] = val;
                    pending.RemoveAt(i);
                }
            }
        }
    }

    static StructFieldDef[] ParseStructMembers(string structBody) {
        List<StructFieldDef> members = [];
        List<string> pendingComments = [];
        var stmt = new StringBuilder();
        string? inlineComment = null;

        void FlushStatement() {
            string text = stmt.ToString().Trim();
            stmt.Clear();
            string? comment = CombineComments(pendingComments, inlineComment);
            pendingComments.Clear();
            inlineComment = null;
            if (text.Length == 0) return;

            int colon = FindTopLevelColon(text);
            if (colon <= 0) return;
            string lhs = text[..colon].Trim();
            string rhs = text[(colon + 1)..].Trim();
            // Strip initializer `:= ...`
            int assign = FindTopLevelAssign(rhs);
            if (assign >= 0) rhs = rhs[..assign].Trim();
            rhs = rhs.TrimEnd(';').Trim();
            if (rhs.Length == 0) return;

            foreach (string rawName in lhs.Split(',')) {
                string name = rawName.Trim();
                // Ignore attributes like `{attribute ...}` stuck before name
                name = Regex.Replace(name, @"\{[^}]*\}", "").Trim();
                if (Regex.IsMatch(name, @"^[A-Za-z_]\w*$"))
                    members.Add(new StructFieldDef(name, rhs, comment));
            }
        }

        foreach (string rawLine in structBody.Replace("\r", "").Split('\n')) {
            string line = rawLine;
            int slash = line.IndexOf("//", StringComparison.Ordinal);
            string codePart = slash >= 0 ? line[..slash] : line;
            string? commentPart = slash >= 0 ? line[(slash + 2)..].TrimStart('/').Trim() : null;

            string trimmedCode = codePart.Trim();
            if (trimmedCode.Length == 0) {
                if (!string.IsNullOrWhiteSpace(commentPart) && !LooksLikeCommentedOutDecl(commentPart))
                    pendingComments.Add(commentPart);
                continue;
            }

            if (trimmedCode.StartsWith('{') && trimmedCode.EndsWith('}')) continue;

            if (!string.IsNullOrWhiteSpace(commentPart)) inlineComment = commentPart;

            // Split multiple semicolon-terminated declarations on the same line.
            int start = 0;
            for (int i = 0; i < trimmedCode.Length; i++) {
                if (trimmedCode[i] == ';') {
                    stmt.Append(trimmedCode[start..i]);
                    FlushStatement();
                    start = i + 1;
                }
            }
            if (start < trimmedCode.Length) {
                if (stmt.Length > 0) stmt.Append(' ');
                stmt.Append(trimmedCode[start..]);
            }
        }
        FlushStatement();
        return [.. members];
    }

    static bool LooksLikeCommentedOutDecl(string comment) =>
        Regex.IsMatch(comment, @"^[A-Za-z_]\w*\s*:\s*[A-Za-z_]", RegexOptions.CultureInvariant);

    static string? CombineComments(List<string> leading, string? inline) {
        List<string> parts = [];
        foreach (string c in leading) if (!string.IsNullOrWhiteSpace(c)) parts.Add(c);
        if (!string.IsNullOrWhiteSpace(inline)) parts.Add(inline);
        if (parts.Count == 0) return null;
        string joined = string.Join(" / ", parts.Distinct(StringComparer.Ordinal));
        return joined.Length > 80 ? joined[..80] : joined;
    }

    static int FindTopLevelColon(string text) {
        int depth = 0;
        for (int i = 0; i < text.Length; i++) {
            char c = text[i];
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') depth = Math.Max(0, depth - 1);
            else if (c == ':' && depth == 0 && (i + 1 >= text.Length || text[i + 1] != '=')) return i;
        }
        return -1;
    }

    static int FindTopLevelAssign(string text) {
        int depth = 0;
        for (int i = 0; i < text.Length - 1; i++) {
            char c = text[i];
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') depth = Math.Max(0, depth - 1);
            else if (c == ':' && text[i + 1] == '=' && depth == 0) return i;
        }
        return -1;
    }

    static string StripBlockCommentsPreserveLines(string text) {
        var sb = new StringBuilder(text.Length);
        int depth = 0;
        for (int i = 0; i < text.Length; i++) {
            if (i + 1 < text.Length && text[i] == '(' && text[i + 1] == '*') {
                depth++;
                i++;
                continue;
            }
            if (depth > 0 && i + 1 < text.Length && text[i] == '*' && text[i + 1] == ')') {
                depth--;
                i++;
                continue;
            }
            if (depth == 0) sb.Append(text[i]);
            else if (text[i] == '\n') sb.Append('\n');
        }
        return sb.ToString();
    }

    static string StripLineComments(string text) {
        var sb = new StringBuilder(text.Length);
        foreach (string line in text.Replace("\r", "").Split('\n')) {
            int idx = line.IndexOf("//", StringComparison.Ordinal);
            sb.AppendLine(idx >= 0 ? line[..idx] : line);
        }
        return sb.ToString();
    }

    static SchemaImportResult CompileSchema(
        ParsedSchema schema,
        string sourceLabel,
        string? verifyLogPath,
        string? preferredRootStruct,
        int? preferredPackMode) {
        if (schema.Structs.Count == 0)
            throw new InvalidDataException("未在输入中找到任何 `TYPE ... : STRUCT ... END_STRUCT END_TYPE` 结构体定义。");

        string[] candidates = RankRootStructCandidates(schema);
        string rootName = !string.IsNullOrWhiteSpace(preferredRootStruct) && schema.Structs.ContainsKey(preferredRootStruct)
            ? schema.Structs[preferredRootStruct].Name
            : candidates[0];

        int? probedRowSize = null;
        if (!string.IsNullOrWhiteSpace(verifyLogPath)) {
            try {
                var files = LogCatalog.DiscoverLogFiles(verifyLogPath);
                if (files.Length > 0) probedRowSize = LogLayoutProber.ProbeRowSize(files)?.RowSize;
            } catch { }
        }

        // Try pack modes; prefer explicit packMode, otherwise 8 -> 4 -> 2 -> 1 and pick exact match with real log row size if available.
        int[] packModes = preferredPackMode is int pm ? [pm] : [8, 4, 2, 1];
        (LogLayout Layout, int PackMode, List<string> Warnings)? best = null;

        foreach (int pack in packModes) {
            List<string> warnings = [.. schema.Warnings];
            try {
                var built = BuildLayoutFromStruct(schema, rootName, pack, sourceLabel, warnings);
                if (best is null) best = (built, pack, warnings);
                if (probedRowSize is int target && built.Size == target) {
                    best = (built, pack, warnings);
                    break;
                }
                if (probedRowSize is null) break; // Without a log sample to compare against, default CODESYS pack=8 wins.
            } catch (Exception ex) {
                if (best is null && pack == packModes[^1]) throw new InvalidDataException($"编译结构体 {rootName} 失败：{ex.Message}", ex);
            }
        }

        var chosen = best ?? throw new InvalidDataException($"无法编译根结构体 {rootName}。");
        var baseline = PickBaseline(chosen.Layout);
        var diff = Compare(baseline, chosen.Layout);
        var verify = Verify(chosen.Layout, verifyLogPath);

        return new SchemaImportResult(
            chosen.Layout,
            rootName,
            chosen.PackMode,
            candidates,
            [.. chosen.Warnings.Distinct()],
            diff,
            verify);
    }

    static string[] RankRootStructCandidates(ParsedSchema schema) {
        // Count how many other structs reference each struct.
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var st in schema.Structs.Values) {
            if (!string.IsNullOrWhiteSpace(st.BaseStructName)) referenced.Add(st.BaseStructName);
            foreach (var m in st.Members) {
                string baseT = ExtractLeafTypeName(m.TypeExpr);
                if (schema.Structs.ContainsKey(baseT)) referenced.Add(baseT);
            }
        }

        int Score(StructDef st) {
            int s = 0;
            if (schema.RootHints.Contains(st.Name, StringComparer.OrdinalIgnoreCase)) s += 500;
            if (st.Name.Equals("ST_LogRow", StringComparison.OrdinalIgnoreCase)) s += 400;
            else if (st.Name.Contains("LogRow", StringComparison.OrdinalIgnoreCase)) s += 250;
            else if (st.Name.Contains("Log", StringComparison.OrdinalIgnoreCase)) s += 80;
            if (!referenced.Contains(st.Name)) s += 150;
            if (HasTimeHeader(st)) s += 300;
            return s;
        }

        return schema.Structs.Values
            .OrderByDescending(Score)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s => s.Name)
            .ToArray();
    }

    static bool HasTimeHeader(StructDef st) {
        if (st.Members.Length < 3) return false;
        string t0 = st.Members[0].TypeExpr.Trim();
        string t1 = st.Members[1].TypeExpr.Trim();
        string t2 = st.Members[2].TypeExpr.Trim();
        bool m0 = t0.Equals("DT", StringComparison.OrdinalIgnoreCase) || t0.Equals("DATE_AND_TIME", StringComparison.OrdinalIgnoreCase) || t0.Equals("UDINT", StringComparison.OrdinalIgnoreCase);
        bool m1 = t1.Equals("UDINT", StringComparison.OrdinalIgnoreCase) || t1.Equals("DINT", StringComparison.OrdinalIgnoreCase);
        bool m2 = t2.Equals("DINT", StringComparison.OrdinalIgnoreCase) || t2.Equals("UDINT", StringComparison.OrdinalIgnoreCase);
        return m0 && m1 && m2;
    }

    static string ExtractLeafTypeName(string typeExpr) {
        string cur = typeExpr.Trim();
        while (true) {
            var arr = ArrayTypeRegex.Match(cur);
            if (!arr.Success) break;
            cur = arr.Groups[2].Value.Trim();
        }
        return cur;
    }

    enum NamingContext {
        Root,
        Line,
        Mover,
        Station,
        Entry,
        Exit,
        Comm,
        CommToPlc,
        CommFromPlc,
        Sys,
        Generic
    }

    static LogLayout BuildLayoutFromStruct(
        ParsedSchema schema,
        string rootName,
        int defaultPackMode,
        string sourceLabel,
        List<string> warnings) {
        var sizeCache = new Dictionary<string, (int Size, int Align)>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        (int Size, int Align) MeasureType(string typeExpr, int pack) {
            string expr = typeExpr.Trim();
            while (schema.Aliases.TryGetValue(expr, out string? aliasTarget)) expr = aliasTarget.Trim();

            var sub = SubrangeTypeRegex.Match(expr);
            if (sub.Success) expr = sub.Groups[1].Value;

            if (TryPrimitive(expr, out int pSize, out int pAlign, out _))
                return (pSize, Math.Min(pAlign, pack));

            if (schema.Enums.TryGetValue(expr, out char enumChar)) {
                int es = Field.ByteSize(enumChar);
                return (es, Math.Min(es, pack));
            }

            var strMatch = StringTypeRegex.Match(expr);
            if (strMatch.Success) {
                bool wide = strMatch.Groups[1].Value.StartsWith("W", StringComparison.OrdinalIgnoreCase);
                int chars = 80;
                if (strMatch.Groups[2].Success && TryEvaluateIntExpr(strMatch.Groups[2].Value, schema.Constants, out long n) && n > 0)
                    chars = (int)n;
                return wide ? ((chars + 1) * 2, Math.Min(2, pack)) : (chars + 1, 1);
            }

            var arrMatch = ArrayTypeRegex.Match(expr);
            if (arrMatch.Success) {
                int count = ParseArrayElementCount(arrMatch.Groups[1].Value, schema.Constants, warnings);
                var (elemSize, elemAlign) = MeasureType(arrMatch.Groups[2].Value, pack);
                return (count * elemSize, elemAlign);
            }

            if (schema.Structs.TryGetValue(expr, out var st))
                return MeasureStruct(st, pack);

            throw new InvalidDataException($"找不到类型定义：{expr}（请确保其 `TYPE {expr} : STRUCT` 也包含在导入文件中）");
        }

        (int Size, int Align) MeasureStruct(StructDef st, int inheritedPack) {
            int pack = st.PackMode ?? inheritedPack;
            string key = $"{st.Name}@{pack}";
            if (sizeCache.TryGetValue(key, out var cached)) return cached;
            if (!visiting.Add(st.Name)) throw new InvalidDataException($"检测到循环引用结构体：{st.Name}");
            try {
                int off = 0;
                int maxAlign = 1;
                foreach (var m in FlattenInheritanceMembers(schema, st)) {
                    var (ms, ma) = MeasureType(m.TypeExpr, pack);
                    int eff = Math.Min(ma, pack);
                    off = AlignUp(off, eff);
                    off += ms;
                    if (eff > maxAlign) maxAlign = eff;
                }
                int total = off == 0 ? 1 : AlignUp(off, maxAlign);
                var res = (total, maxAlign);
                sizeCache[key] = res;
                return res;
            } finally {
                visiting.Remove(st.Name);
            }
        }

        var rootDef = schema.Structs[rootName];
        var (totalSize, _) = MeasureStruct(rootDef, defaultPackMode);
        if (totalSize < 12)
            throw new InvalidDataException($"结构体 {rootName} 总大小仅 {totalSize} 字节，小于 12 字节时间头。");

        List<Field> emitted = [];
        var usedNames = new HashSet<string>(StringComparer.Ordinal);

        void EmitField(int offset, char typeChar, string name, string? comment) {
            if (offset < 12) return; // Time header [0..12): dtStamp, nMs, nSeq
            string finalName = name;
            if (!usedNames.Add(finalName)) {
                finalName = $"{name}_off{offset}";
                usedNames.Add(finalName);
            }
            emitted.Add(new Field(offset, typeChar, finalName, comment));
        }

        void EmitStruct(StructDef st, int baseOffset, int inheritedPack, string prefix, NamingContext ctx, bool isTopLevel) {
            int pack = st.PackMode ?? inheritedPack;
            int off = 0;
            var allMembers = FlattenInheritanceMembers(schema, st);
            for (int idx = 0; idx < allMembers.Length; idx++) {
                var m = allMembers[idx];
                var (ms, ma) = MeasureType(m.TypeExpr, pack);
                int eff = Math.Min(ma, pack);
                off = AlignUp(off, eff);
                int abs = baseOffset + off;

                // Skip leading time header at root offsets 0, 4, 8.
                if (isTopLevel && abs < 12 && ms == 4 && idx < 3) {
                    off += ms;
                    continue;
                }

                EmitMember(m.Name, m.TypeExpr, m.Comment, abs, pack, prefix, ctx, isTopLevel);
                off += ms;
            }
        }

        void EmitMember(string memberName, string typeExpr, string? comment, int absOffset, int pack, string prefix, NamingContext ctx, bool isTopLevel) {
            string expr = typeExpr.Trim();
            while (schema.Aliases.TryGetValue(expr, out string? aliasTarget)) expr = aliasTarget.Trim();
            var sub = SubrangeTypeRegex.Match(expr);
            if (sub.Success) expr = sub.Groups[1].Value;

            if (TryPrimitive(expr, out _, out _, out char primChar)) {
                EmitField(absOffset, primChar, FormatLeafName(prefix, memberName, ctx), comment);
                return;
            }

            if (schema.Enums.TryGetValue(expr, out char enumChar)) {
                EmitField(absOffset, enumChar, FormatLeafName(prefix, memberName, ctx), comment);
                return;
            }

            if (StringTypeRegex.IsMatch(expr)) {
                warnings.Add($"跳过字符串字段 {prefix}{memberName} ({expr}, @{absOffset})，其占用字节已精确计入后续偏移。");
                return;
            }

            var arrMatch = ArrayTypeRegex.Match(expr);
            if (arrMatch.Success) {
                var dims = ParseArrayDimensions(arrMatch.Groups[1].Value, schema.Constants, warnings);
                string elemExpr = arrMatch.Groups[2].Value.Trim();
                var (elemSize, _) = MeasureType(elemExpr, pack);
                string leafElem = ExtractLeafTypeName(elemExpr);

                int totalElements = 1;
                foreach (var (lo, hi) in dims) totalElements *= Math.Max(0, hi - lo + 1);

                for (int flat = 0; flat < totalElements; flat++) {
                    int elemOffset = absOffset + flat * elemSize;
                    if (ctx == NamingContext.Root && (memberName.Contains("Line", StringComparison.OrdinalIgnoreCase) || leafElem.Contains("LineInfo", StringComparison.OrdinalIgnoreCase))) {
                        string linePrefix = flat switch { 0 => "line0_", 1 => "line3_", _ => $"line{flat}_" };
                        EmitNestedElement(elemExpr, comment, elemOffset, pack, linePrefix, NamingContext.Line);
                    } else if (ctx == NamingContext.Root && (memberName.Contains("Import", StringComparison.OrdinalIgnoreCase) || leafElem.Contains("Import", StringComparison.OrdinalIgnoreCase))) {
                        EmitNestedElement(elemExpr, comment, elemOffset, pack, $"entry{flat}_", NamingContext.Entry);
                    } else if (ctx == NamingContext.Root && (memberName.Contains("Export", StringComparison.OrdinalIgnoreCase) || leafElem.Contains("Export", StringComparison.OrdinalIgnoreCase))) {
                        EmitNestedElement(elemExpr, comment, elemOffset, pack, $"exit{flat}_", NamingContext.Exit);
                    } else if (ctx == NamingContext.Line && (memberName.Contains("PDO", StringComparison.OrdinalIgnoreCase) && TryPrimitive(elemExpr, out _, out _, out char pdoChar))) {
                        EmitField(elemOffset, pdoChar, $"{prefix}pdo{flat:D2}", comment);
                    } else if (ctx == NamingContext.Line && (memberName.Contains("Mover", StringComparison.OrdinalIgnoreCase) || leafElem.Contains("Mover", StringComparison.OrdinalIgnoreCase))) {
                        EmitNestedElement(elemExpr, comment, elemOffset, pack, $"{prefix}mover{flat}_", NamingContext.Mover);
                    } else if (ctx == NamingContext.Line && (memberName.Contains("Station", StringComparison.OrdinalIgnoreCase) || leafElem.Contains("Station", StringComparison.OrdinalIgnoreCase))) {
                        EmitNestedElement(elemExpr, comment, elemOffset, pack, $"{prefix}station{flat}_", NamingContext.Station);
                    } else {
                        string elemName = $"{memberName}{flat}";
                        if (TryPrimitive(elemExpr, out _, out _, out char ec))
                            EmitField(elemOffset, ec, FormatLeafName(prefix, elemName, ctx), comment);
                        else if (schema.Enums.TryGetValue(elemExpr, out char enc))
                            EmitField(elemOffset, enc, FormatLeafName(prefix, elemName, ctx), comment);
                        else
                            EmitNestedElement(elemExpr, comment, elemOffset, pack, $"{prefix}{elemName}_", NamingContext.Generic);
                    }
                }
                return;
            }

            if (schema.Structs.TryGetValue(expr, out var nested)) {
                // Unwrap wrapper struct like stLogInfo : ST_LogInfo inside ST_LogRow.
                if (isTopLevel && (memberName.Equals("stLogInfo", StringComparison.OrdinalIgnoreCase) || nested.Name.Equals("ST_LogInfo", StringComparison.OrdinalIgnoreCase))) {
                    EmitStruct(nested, absOffset, pack, prefix, NamingContext.Root, isTopLevel: false);
                } else if (ctx == NamingContext.Root && (memberName.Contains("Comm", StringComparison.OrdinalIgnoreCase) || nested.Name.Contains("Comm", StringComparison.OrdinalIgnoreCase))) {
                    EmitStruct(nested, absOffset, pack, "comm_", NamingContext.Comm, isTopLevel: false);
                } else if (ctx == NamingContext.Comm && (memberName.Contains("ToPLC", StringComparison.OrdinalIgnoreCase) || nested.Name.Contains("ToPLC", StringComparison.OrdinalIgnoreCase))) {
                    EmitStruct(nested, absOffset, pack, "comm_to_plc", NamingContext.CommToPlc, isTopLevel: false);
                } else if (ctx == NamingContext.Comm && (memberName.Contains("FromPLC", StringComparison.OrdinalIgnoreCase) || nested.Name.Contains("FromPLC", StringComparison.OrdinalIgnoreCase))) {
                    EmitStruct(nested, absOffset, pack, "comm_from_plc", NamingContext.CommFromPlc, isTopLevel: false);
                } else if (ctx == NamingContext.Root && (memberName.Contains("Sys", StringComparison.OrdinalIgnoreCase) || nested.Name.Contains("SysState", StringComparison.OrdinalIgnoreCase))) {
                    EmitStruct(nested, absOffset, pack, "sys_", NamingContext.Sys, isTopLevel: false);
                } else {
                    EmitStruct(nested, absOffset, pack, $"{prefix}{memberName}_", NamingContext.Generic, isTopLevel: false);
                }
            }
        }

        void EmitNestedElement(string elemExpr, string? comment, int elemOffset, int pack, string nextPrefix, NamingContext nextCtx) {
            string expr = elemExpr.Trim();
            while (schema.Aliases.TryGetValue(expr, out string? aliasTarget)) expr = aliasTarget.Trim();
            if (schema.Structs.TryGetValue(expr, out var st)) {
                EmitStruct(st, elemOffset, pack, nextPrefix, nextCtx, isTopLevel: false);
            } else if (TryPrimitive(expr, out _, out _, out char primChar)) {
                EmitField(elemOffset, primChar, nextPrefix.TrimEnd('_'), comment);
            }
        }

        EmitStruct(rootDef, baseOffset: 0, inheritedPack: defaultPackMode, prefix: "", ctx: NamingContext.Root, isTopLevel: true);

        if (emitted.Count == 0)
            throw new InvalidDataException($"结构体 {rootName} 展开后不包含偏移 >= 12 的有效字段。");

        string stem = Path.GetFileNameWithoutExtension(sourceLabel);
        string layoutName = string.IsNullOrWhiteSpace(stem) ? $"自定义 {totalSize}B" : $"{stem} ({totalSize}B)";
        string layoutId = "custom-" + LayoutRegistry.SanitizeFileName(stem).ToLowerInvariant() + "-" + totalSize;

        // Read LOG_CAP_ROWS if present as an informational hint, keep MaxRows >= 7500 unless explicitly changed.
        int maxRows = Layout.MaxRows;
        if (schema.Constants.TryGetValue("LOG_CAP_ROWS", out long capRows) && capRows is >= 100 and <= 100000)
            maxRows = (int)capRows;

        return new LogLayout(
            layoutId,
            layoutName,
            totalSize,
            [.. emitted],
            isBuiltIn: false,
            sourcePath: null,
            sourceKind: "工程解析",
            originInfo: $"{sourceLabel} · {rootName} (pack={defaultPackMode})",
            maxRows: maxRows);
    }

    static string FormatLeafName(string prefix, string memberName, NamingContext ctx) {
        if (ctx == NamingContext.Line && memberName.Equals("nMoverNum", StringComparison.OrdinalIgnoreCase))
            return prefix + "count";
        if (ctx == NamingContext.Exit && memberName.Equals("bRequestExit", StringComparison.OrdinalIgnoreCase))
            return prefix + "bRequestExit_raw_unreliable";
        if (ctx == NamingContext.CommToPlc) {
            var m = CommToPlcIndexRegex.Match(memberName);
            if (m.Success) return prefix + m.Groups[1].Value;
            return prefix + "_" + memberName;
        }
        if (ctx == NamingContext.CommFromPlc) {
            var m = CommFromPlcIndexRegex.Match(memberName);
            if (m.Success) return prefix + m.Groups[1].Value;
            return prefix + "_" + memberName;
        }
        return prefix + memberName;
    }

    static StructFieldDef[] FlattenInheritanceMembers(ParsedSchema schema, StructDef st) {
        List<StructFieldDef> list = [];
        if (!string.IsNullOrWhiteSpace(st.BaseStructName) && schema.Structs.TryGetValue(st.BaseStructName, out var parent))
            list.AddRange(FlattenInheritanceMembers(schema, parent));
        list.AddRange(st.Members);
        return [.. list];
    }

    static int AlignUp(int offset, int align) => align <= 1 ? offset : ((offset + align - 1) / align) * align;

    static int ParseArrayElementCount(string dimList, Dictionary<string, long> constants, List<string> warnings) {
        int total = 1;
        foreach (var (lo, hi) in ParseArrayDimensions(dimList, constants, warnings)) {
            int len = hi - lo + 1;
            if (len <= 0) throw new InvalidDataException($"数组维度范围无效：{lo}..{hi}");
            total *= len;
        }
        return total;
    }

    static List<(int Lo, int Hi)> ParseArrayDimensions(string dimList, Dictionary<string, long> constants, List<string> warnings) {
        List<(int Lo, int Hi)> dims = [];
        foreach (string part in dimList.Split(',')) {
            int dots = part.IndexOf("..", StringComparison.Ordinal);
            if (dots < 0) throw new InvalidDataException($"无法解析数组维度：{part}");
            string loExpr = part[..dots].Trim();
            string hiExpr = part[(dots + 2)..].Trim();
            if (!TryEvaluateIntExpr(loExpr, constants, out long lo))
                throw new InvalidDataException($"无法求值数组下界常量：{loExpr}（请一并包含 GVL 常量定义）");
            if (!TryEvaluateIntExpr(hiExpr, constants, out long hi)) {
                // Fallback: try built-in IMTS defaults if user pasted only UDTs without GVL_Log.
                if (TryEvaluateIntExpr(hiExpr, DefaultImtsConstants, out hi)) {
                    warnings.Add($"未提供 GVL 常量，数组上界 `{hiExpr}` 已按 IMTS 默认常量求值为 {hi}。");
                } else {
                    throw new InvalidDataException($"无法求值数组上界常量：{hiExpr}（请一并包含 GVL_Log 常量定义）");
                }
            }
            dims.Add(((int)lo, (int)hi));
        }
        return dims;
    }

    static readonly Dictionary<string, long> DefaultImtsConstants = new(StringComparer.OrdinalIgnoreCase) {
        ["LOG_LINE_NUM"] = 2,
        ["LOG_PDO_NUM"] = 30,
        ["LOG_MOVER_NUM"] = 8,
        ["LOG_STATION_NUM"] = 8,
        ["LOG_IMPORT_NUM"] = 3,
        ["LOG_EXPORT_NUM"] = 3,
        ["LOG_CAP_ROWS"] = 7500,
        ["LOG_ROWS"] = 9000
    };

    static bool TryPrimitive(string name, out int size, out int align, out char code) {
        switch (name.Trim().ToUpperInvariant()) {
            case "BOOL":
            case "BYTE":
            case "USINT":
            case "BIT":
                size = 1; align = 1; code = 'B'; return true;
            case "SINT":
                size = 1; align = 1; code = 'b'; return true;
            case "INT":
                size = 2; align = 2; code = 'h'; return true;
            case "UINT":
            case "WORD":
                size = 2; align = 2; code = 'H'; return true;
            case "DINT":
                size = 4; align = 4; code = 'i'; return true;
            case "UDINT":
            case "DWORD":
            case "DT":
            case "DATE_AND_TIME":
            case "DATE":
            case "TIME":
            case "TOD":
            case "TIME_OF_DAY":
                size = 4; align = 4; code = 'I'; return true;
            case "LINT":
                size = 8; align = 8; code = 'q'; return true;
            case "ULINT":
            case "LWORD":
            case "LTIME":
            case "LDT":
                size = 8; align = 8; code = 'Q'; return true;
            case "REAL":
                size = 4; align = 4; code = 'f'; return true;
            case "LREAL":
                size = 8; align = 8; code = 'd'; return true;
            default:
                size = 0; align = 0; code = '\0'; return false;
        }
    }

    static bool TryParseIntLiteral(string raw, out long value) {
        string s = raw.Trim().Replace("_", "");
        if (s.StartsWith("16#", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(s[3..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        // Strip typed literal prefix like UINT#30 or INT#8
        int hash = s.IndexOf('#');
        if (hash > 0) s = s[(hash + 1)..];
        return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    static bool TryEvaluateIntExpr(string expr, Dictionary<string, long> constants, out long value) {
        var parser = new IntExprParser(expr, constants);
        if (parser.TryParse(out value)) return true;
        value = 0;
        return false;
    }

    sealed class IntExprParser(string text, Dictionary<string, long> constants) {
        int pos;

        public bool TryParse(out long val) {
            if (!TryAddSub(out val)) return false;
            SkipWs();
            return pos == text.Length;
        }

        void SkipWs() { while (pos < text.Length && char.IsWhiteSpace(text[pos])) pos++; }

        bool TryAddSub(out long val) {
            if (!TryMulDiv(out val)) return false;
            while (true) {
                SkipWs();
                if (pos >= text.Length) return true;
                char op = text[pos];
                if (op is not ('+' or '-')) return true;
                pos++;
                if (!TryMulDiv(out long rhs)) return false;
                val = op == '+' ? val + rhs : val - rhs;
            }
        }

        bool TryMulDiv(out long val) {
            if (!TryUnary(out val)) return false;
            while (true) {
                SkipWs();
                if (pos >= text.Length) return true;
                char op = text[pos];
                if (op is not ('*' or '/')) return true;
                pos++;
                if (!TryUnary(out long rhs)) return false;
                if (op == '/' && rhs == 0) return false;
                val = op == '*' ? val * rhs : val / rhs;
            }
        }

        bool TryUnary(out long val) {
            SkipWs();
            if (pos < text.Length && text[pos] == '+') { pos++; return TryUnary(out val); }
            if (pos < text.Length && text[pos] == '-') { pos++; if (!TryUnary(out val)) return false; val = -val; return true; }
            return TryPrimary(out val);
        }

        bool TryPrimary(out long val) {
            SkipWs();
            val = 0;
            if (pos >= text.Length) return false;
            if (text[pos] == '(') {
                pos++;
                if (!TryAddSub(out val)) return false;
                SkipWs();
                if (pos >= text.Length || text[pos] != ')') return false;
                pos++;
                return true;
            }

            int start = pos;
            while (pos < text.Length && (char.IsLetterOrDigit(text[pos]) || text[pos] is '_' or '.' or '#')) pos++;
            if (pos == start) return false;
            string tok = text[start..pos];
            if (TryParseIntLiteral(tok, out val)) return true;
            if (constants.TryGetValue(tok, out val)) return true;
            int dot = tok.LastIndexOf('.');
            if (dot >= 0 && constants.TryGetValue(tok[(dot + 1)..], out val)) return true;
            return false;
        }
    }

    public static LogLayout PickBaseline(LogLayout candidate) {
        // Prefer comparing against the closest built-in (or 1176B when exact-equal to 1372B so users see what 12.03 added over legacy).
        if (candidate.Size == LayoutRegistry.BuiltIn1176.Size) return LayoutRegistry.BuiltIn1176;
        if (candidate.Size == LayoutRegistry.BuiltIn1372.Size) {
            // If identical to 1372B, still diff against 1176B so user sees the full evolution; otherwise diff against 1372B.
            var diff1372 = Compare(LayoutRegistry.BuiltIn1372, candidate);
            return diff1372.Added.Length == 0 && diff1372.Changed.Length == 0 && diff1372.Removed.Length == 0
                ? LayoutRegistry.BuiltIn1176
                : LayoutRegistry.BuiltIn1372;
        }
        // For brand new sizes > 1372, diff against 1372B (latest built-in).
        return candidate.Size > LayoutRegistry.BuiltIn1176.Size ? LayoutRegistry.BuiltIn1372 : LayoutRegistry.BuiltIn1176;
    }

    public static LayoutDiffResult Compare(LogLayout baseline, LogLayout candidate) {
        var oldByName = baseline.Fields.ToDictionary(f => f.Name, StringComparer.Ordinal);
        var newByName = candidate.Fields.ToDictionary(f => f.Name, StringComparer.Ordinal);

        List<FieldDiffItem> added = [];
        List<FieldDiffItem> changed = [];
        List<FieldDiffItem> removed = [];

        foreach (var nf in candidate.Fields) {
            if (!oldByName.TryGetValue(nf.Name, out var of)) {
                added.Add(new FieldDiffItem("新增", nf.Name, null, null, nf.Offset, nf.Type, nf.Comment));
            } else if (of.Type != nf.Type || of.Offset != nf.Offset) {
                changed.Add(new FieldDiffItem("变更", nf.Name, of.Offset, of.Type, nf.Offset, nf.Type, nf.Comment));
            }
        }
        foreach (var of in baseline.Fields) {
            if (!newByName.ContainsKey(of.Name)) {
                removed.Add(new FieldDiffItem("移除", of.Name, of.Offset, of.Type, null, null, of.Comment));
            }
        }

        List<string> highlights = [];
        if (candidate.Size != baseline.Size) {
            int d = candidate.Size - baseline.Size;
            highlights.Add($"单行字节数：{baseline.Size} B → {candidate.Size} B（{(d >= 0 ? "+" : "")}{d} B）");
        } else {
            highlights.Add($"单行字节数不变：{candidate.Size} B");
        }

        // Summarize repeated pattern additions (e.g. line0/3 mover fields or line0/3 header fields) concisely.
        static string NormalizePattern(string name) {
            if (Regex.IsMatch(name, @"^line\d+_mover\d+_")) return "动子新增字段：" + Regex.Replace(name, @"^line\d+_mover\d+_", "");
            if (Regex.IsMatch(name, @"^line\d+_station\d+_")) return "工位新增字段：" + Regex.Replace(name, @"^line\d+_station\d+_", "");
            if (Regex.IsMatch(name, @"^line\d+_")) return "线体字段：" + name[(name.IndexOf('_') + 1)..];
            if (Regex.IsMatch(name, @"^(entry|exit)\d+_")) return (name.StartsWith("entry") ? "入口字段：" : "出口字段：") + name[(name.IndexOf('_') + 1)..];
            return "顶层/其他字段：" + name;
        }

        var addedGroups = added.GroupBy(a => {
            string p = NormalizePattern(a.Name);
            int colon = p.IndexOf('：');
            return colon > 0 ? (Group: p[..colon], Member: p[(colon + 1)..]) : (Group: "其他", Member: p);
        }).GroupBy(g => g.Key.Group);

        foreach (var grp in addedGroups) {
            var uniqueMembers = grp.Select(x => x.Key.Member).Distinct(StringComparer.Ordinal).ToArray();
            string sample = string.Join(", ", uniqueMembers.Take(10)) + (uniqueMembers.Length > 10 ? $" 等 {uniqueMembers.Length} 项" : "");
            highlights.Add($"{grp.Key}（共 {grp.Sum(x => x.Count())} 通道 / {uniqueMembers.Length} 个成员）：{sample}");
        }

        var typeChanges = changed.Where(c => c.OldType != c.NewType).ToArray();
        if (typeChanges.Length > 0) {
            var uniqueTypeChanges = typeChanges
                .Select(c => {
                    string mem = Regex.Replace(c.Name, @"^line\d+_(mover|station)\d+_", "");
                    return $"{mem} ({TypeLabel(c.OldType!.Value)} → {TypeLabel(c.NewType!.Value)})";
                })
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            highlights.Add($"数据类型变更：{string.Join("；", uniqueTypeChanges.Take(6))}");
        }
        if (removed.Count > 0) {
            highlights.Add($"移除字段：{removed.Count} 项");
        }
        if (added.Count == 0 && typeChanges.Length == 0 && removed.Count == 0 && candidate.Size == baseline.Size) {
            highlights.Add("与基准布局完全一致（无新增、变更或移除字段）。");
        }

        return new LayoutDiffResult(baseline, candidate, [.. added], [.. changed], [.. removed], [.. highlights]);
    }

    public static LayoutVerificationResult Verify(LogLayout layout, string? logPath) {
        if (string.IsNullOrWhiteSpace(logPath)) {
            return new LayoutVerificationResult(false, false, 0, 0, 0, 0, 0, null, null, null, "未选择验算日志目录（仍可直接保存此布局）。");
        }
        string[] files;
        try {
            files = LogCatalog.DiscoverLogFiles(logPath);
        } catch (Exception ex) {
            return new LayoutVerificationResult(false, false, 0, 0, 0, 0, 0, null, null, null, $"无法读取验算日志：{ex.Message}");
        }
        if (files.Length == 0) {
            return new LayoutVerificationResult(false, false, 0, 0, 0, 0, 0, null, null, null, "所选路径下未找到 rec_*.txt 或 log_*.txt 日志文件。");
        }

        var match = LogLayoutProber.Evaluate(layout, files);
        var probe = LogLayoutProber.ProbeRowSize(files);
        bool exact = match.Score > 0 && match.ValidRows > 0 && match.InvalidRows == 0 && (probe is null || probe.RowSize == layout.Size);
        string? firstTime = probe is not null ? Layout.LocalTime(probe.FirstSeconds) : null;

        string summary;
        if (exact) {
            summary = $"验算通过：{layout.Size} B 精确匹配 {match.ExactDivFiles}/{match.TotalFiles} 个样本文件（抽检 {match.ValidRows} 行全部合法，相邻帧连续 {match.AdjacentRows} 次"
                + (probe?.EstimatedPeriodMs is int p ? $"，推算周期 {p} ms" : "")
                + (firstTime is not null ? $"，首行时间 {firstTime}" : "")
                + "）。";
        } else if (probe is not null && probe.RowSize != layout.Size) {
            summary = $"行长不匹配：编译结果 {layout.Size} B，但日志实际行步长约为 {probe.RowSize} B（相差 {layout.Size - probe.RowSize:+#;-#;0} B）。请检查是否选对了对应版本的工程、根结构体或对齐方式。";
        } else {
            summary = $"验算未完全通过：精确整除 {match.ExactDivFiles}/{match.TotalFiles} 文件，合法行 {match.ValidRows}，非法行 {match.InvalidRows}。";
        }

        return new LayoutVerificationResult(
            true,
            exact,
            match.ExactDivFiles,
            match.TotalFiles,
            match.ValidRows,
            match.PlaceholderRows,
            match.InvalidRows,
            probe?.RowSize,
            probe?.EstimatedPeriodMs,
            firstTime,
            summary);
    }
}
