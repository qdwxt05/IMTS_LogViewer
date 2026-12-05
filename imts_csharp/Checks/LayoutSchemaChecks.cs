using System.Buffers.Binary;
using Imts;

static class LayoutSchemaChecks {
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    const string Sample1203St = """
VAR_GLOBAL CONSTANT
    LOG_CAP_ROWS: UINT := 7500;
    LOG_ROWS: UINT := 9000;
    LOG_PDO_NUM: UINT := 30;
    LOG_MOVER_NUM: UINT := 8;
    LOG_STATION_NUM: UINT := 8;
    LOG_IMPORT_NUM: UINT := 3;
    LOG_EXPORT_NUM: UINT := 3;
    LOG_LINE_NUM: UINT := 2;
END_VAR

TYPE ST_CommFromPLC :
STRUCT
    byImportTargetStation_0: BYTE;
    byImportTargetStation_1: BYTE;
    byImportTargetStation_2: BYTE;
    byImportTargetStation_3: BYTE;
END_STRUCT
END_TYPE

TYPE ST_CommToPLC :
STRUCT
    byImportNearestMoverTargetStaID_0: BYTE;
    byImportNearestMoverTargetStaID_1: BYTE;
    byImportNearestMoverTargetStaID_2: BYTE;
    byImportNearestMoverTargetStaID_3: BYTE;
END_STRUCT
END_TYPE

TYPE ST_Communication :
STRUCT
    stComToPLC: ST_CommToPLC;
    stComFromPLC: ST_CommFromPLC;
END_STRUCT
END_TYPE

TYPE ST_SysState :
STRUCT
    nAxisErrorID: INT;
    nDriverErrorID: INT;
    nDriveErrorCode: UDINT;
    nSysErrorCode: UDINT;
END_STRUCT
END_TYPE

TYPE ST_ImportState :
STRUCT
    bRequestEnter: BOOL;
    bAllowEnter: BOOL;
    bMoverEnterLine: BOOL;
    nStep: INT;
    nTempTarId: INT;
    nFirstMoverId: INT;
    nImportID: INT;
    /// 目标工位
    nTargetStationID: INT;
END_STRUCT
END_TYPE

TYPE ST_ExportState :
STRUCT
    bRequestExit: BOOL;
    bMoverExitLine: BOOL;
    bAllowExit: BOOL;
    nStep: INT;
    nCuMoverId: INT;
    nFirstMoverId: INT;
    nExportID: INT;
    /// 目标工位
    nTargetStationID: INT;
END_STRUCT
END_TYPE

TYPE ST_MoverState :
STRUCT
    nMoverId: INT;
    nCurDrvID: INT;
    nLastDrvID: INT;
    nNextDrvID: INT;
    nLeftMoveId   :INT;    // 左侧动子ID
    nrightMoveId  :INT;    // 右侧动子ID
    nLeftColliGap   :UINT;  // 左侧防撞间距
    nRightColliGap  :UINT;  // 右侧防撞间距
    nReserve_1      :INT;
    nReserve_2      :INT;
    nReserve_3      :INT;
    nReserve_4      :INT;
    nRunState: UDINT;
    nCuPos: DINT;
    nTarVelocity: DINT;
    nCuVelocity: DINT;
    fPrePos: REAL; // 预测位置
END_STRUCT
END_TYPE

TYPE ST_StationState :
STRUCT
    ///到位
    bMoverArrived: BOOL;
    bDepartureEnable: BOOL;
    bMoverExitSta: BOOL;
    bProcessComplete: BOOL;
    bSafeSignal: BOOL;
    nStep: INT;
    nCuMoverId: INT;
    nTempCurMoverID: INT;
    nStationID: INT;
    /// 目标工位
    nTargetStationID: INT;
    nTempTargetStaID: INT;
END_STRUCT
END_TYPE

TYPE ST_LineInfo :
STRUCT
    nMoverNum: UINT;
    nLeftConnectState   :INT;    // 12.03 左连接状态
    nRightConnectState  :INT;    // 12.03 右连接状态
    nReserve_1          :INT;
    nReserve_2          :INT;
    arnPDOActPosition: ARRAY[0..(GVL_log.LOG_PDO_NUM - 1)] OF DINT;
    arnMoverState: ARRAY[0..(GVL_log.LOG_MOVER_NUM - 1)] OF ST_MoverState;
    arnStationState: ARRAY[0..(GVL_log.LOG_STATION_NUM - 1)] OF ST_StationState;
END_STRUCT
END_TYPE

TYPE ST_LogInfo :
STRUCT
    arstLineState: ARRAY[0..(GVL_log.LOG_LINE_NUM - 1)] OF ST_LineInfo;
    arstImportState: ARRAY[0..(GVL_log.LOG_IMPORT_NUM - 1)] OF ST_ImportState;
    arstExportState: ARRAY[0..(GVL_log.LOG_EXPORT_NUM - 1)] OF ST_ExportState;
    stCommunication: ST_Communication;
    stSysState: ST_SysState;
END_STRUCT
END_TYPE

TYPE ST_LogRow :
STRUCT
    dtStamp: DT;
    nMs: UDINT;
    nSeq: DINT;
    stLogInfo: ST_LogInfo;
END_STRUCT
END_TYPE
""";

    static string BuildSample1176St() => Sample1203St
        .Replace("\r\n", "\n")
        .Replace("    nLeftConnectState   :INT;    // 12.03 左连接状态\n", "")
        .Replace("    nRightConnectState  :INT;    // 12.03 右连接状态\n", "")
        .Replace("    nReserve_1          :INT;\n", "")
        .Replace("    nReserve_2          :INT;\n", "")
        .Replace("    nLeftMoveId   :INT;    // 左侧动子ID\n", "")
        .Replace("    nrightMoveId  :INT;    // 右侧动子ID\n", "")
        .Replace("    nLeftColliGap   :UINT;  // 左侧防撞间距\n", "")
        .Replace("    nRightColliGap  :UINT;  // 右侧防撞间距\n", "")
        .Replace("    nReserve_1      :INT;\n", "")
        .Replace("    nReserve_2      :INT;\n", "")
        .Replace("    nReserve_3      :INT;\n", "")
        .Replace("    nReserve_4      :INT;\n", "")
        .Replace("    fPrePos: REAL; // 预测位置", "    fPrePos: LREAL;");

    internal static void Run(string[] args) {
        CheckBuiltInLayoutsAndFieldTypes();
        CheckStCompilerExactMatches();
        CheckPlcOpenXmlCompiler();
        CheckUnknownFutureFormatWorkflow();

        foreach (string arg in args) {
            if (arg.EndsWith(".project", StringComparison.OrdinalIgnoreCase) && File.Exists(arg)) {
                string? verifyDir = args.FirstOrDefault(Directory.Exists);
                CheckRealCodesysProject(arg, verifyDir);
            } else if (Directory.Exists(arg)) {
                CheckRealDirectory(arg);
            }
        }

        Console.WriteLine("PASS: multi-layout engine, float32, ST/XML compiler, diff, unknown probe, companion schema");
    }

    static void CheckBuiltInLayoutsAndFieldTypes() {
        var b1176 = LayoutRegistry.BuiltIn1176;
        var b1372 = LayoutRegistry.BuiltIn1372;
        Check(b1176.Size == 1176 && b1176.Fields.Length == 442, "built-in 1176B layout");
        Check(b1372.Size == 1372 && b1372.Fields.Length == 578, "built-in 1372B layout");

        // Verify all 10 primitive types
        byte[] buf = new byte[64];
        buf[12] = 200;
        buf[13] = unchecked((byte)(sbyte)-42);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(14), -1234);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(16), 54321);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(20), -123456);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24), 3_000_000_000u);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(32), -9_000_000_000L);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(40), 12_000_000_000UL);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(48), 655.25f);
        BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(56), 12345.625);

        Check(new Field(12, 'B', "u8").Read(buf) == 200, "B");
        Check(new Field(13, 'b', "i8").Read(buf) == -42, "b");
        Check(new Field(14, 'h', "i16").Read(buf) == -1234, "h");
        Check(new Field(16, 'H', "u16").Read(buf) == 54321, "H");
        Check(new Field(20, 'i', "i32").Read(buf) == -123456, "i");
        Check(new Field(24, 'I', "u32").Read(buf) == 3_000_000_000d, "I");
        Check(new Field(32, 'q', "i64").Read(buf) == -9_000_000_000d, "q");
        Check(new Field(40, 'Q', "u64").Read(buf) == 12_000_000_000d, "Q");
        Check(Math.Abs(new Field(48, 'f', "f32").Read(buf) - 655.25) < 1e-6, "f");
        Check(Math.Abs(new Field(56, 'd', "f64").Read(buf) - 12345.625) < 1e-9, "d");

        // Round-trip TSV serialization
        using var reader = new StringReader(b1372.ToTsv());
        var roundTrip = LogLayout.ParseTsv(reader, "rt", "rt");
        Check(roundTrip.Size == 1372 && roundTrip.Fields.Length == 578, "TSV round-trip preserves size and fields");
        Check(roundTrip.Fields.Zip(b1372.Fields).All(p => p.First.Offset == p.Second.Offset && p.First.Type == p.Second.Type && p.First.Name == p.Second.Name),
            "TSV round-trip exact field equality");
    }

    static void CheckStCompilerExactMatches() {
        var r1372 = PlcSchemaImporter.ImportFromStText(Sample1203St, "line3_1203.st");
        Check(r1372.RootStructName == "ST_LogRow", $"root struct expected ST_LogRow, got {r1372.RootStructName}");
        Check(r1372.Layout.Size == 1372 && r1372.Layout.Fields.Length == 578, $"12.03 compiled {r1372.Layout.Size}B / {r1372.Layout.Fields.Length} fields");

        var expected1372 = LayoutRegistry.BuiltIn1372.Fields;
        for (int i = 0; i < expected1372.Length; i++) {
            var a = r1372.Layout.Fields[i];
            var b = expected1372[i];
            Check(a.Offset == b.Offset && a.Type == b.Type && a.Name == b.Name,
                $"12.03 field #{i} mismatch: got ({a.Offset},{a.Type},{a.Name}) vs ({b.Offset},{b.Type},{b.Name})");
        }
        Check(r1372.Layout.Fields.Single(f => f.Name == "line0_mover0_nLeftColliGap").Comment == "左侧防撞间距", "inline comment extracted");
        Check(r1372.Layout.Fields.Single(f => f.Name == "line0_station0_bMoverArrived").Comment == "到位", "leading comment extracted");
        Check(r1372.DiffFromBaseline.Added.Length == 136 && r1372.DiffFromBaseline.SizeDelta == 196, "diff vs 1176B finds 136 added fields and +196B");

        var r1176 = PlcSchemaImporter.ImportFromStText(BuildSample1176St(), "legacy_1176.st");
        Check(r1176.Layout.Size == 1176 && r1176.Layout.Fields.Length == 442, $"legacy compiled {r1176.Layout.Size}B / {r1176.Layout.Fields.Length} fields");
        var expected1176 = LayoutRegistry.BuiltIn1176.Fields;
        for (int i = 0; i < expected1176.Length; i++) {
            var a = r1176.Layout.Fields[i];
            var b = expected1176[i];
            Check(a.Offset == b.Offset && a.Type == b.Type && a.Name == b.Name,
                $"1176 field #{i} mismatch: got ({a.Offset},{a.Type},{a.Name}) vs ({b.Offset},{b.Type},{b.Name})");
        }
    }

    static void CheckPlcOpenXmlCompiler() {
        const string xml = """
<?xml version="1.0" encoding="utf-8"?>
<project xmlns="http://www.plcopen.org/xml/tc6_0200">
  <types>
    <dataTypes>
      <dataType name="ST_Extra">
        <baseType>
          <struct>
            <variable name="nTemp"><type><INT/></type><documentation><xhtml>温度值</xhtml></documentation></variable>
            <variable name="fForce"><type><REAL/></type></variable>
          </struct>
        </baseType>
      </dataType>
      <dataType name="ST_LogRow">
        <baseType>
          <struct>
            <variable name="dtStamp"><type><DT/></type></variable>
            <variable name="nMs"><type><UDINT/></type></variable>
            <variable name="nSeq"><type><DINT/></type></variable>
            <variable name="stExtra"><type><derived name="ST_Extra"/></type></variable>
            <variable name="arVals"><type><array><dimension lower="0" upper="3"/><baseType><DINT/></baseType></array></type></variable>
          </struct>
        </baseType>
      </dataType>
    </dataTypes>
  </types>
</project>
""";
        var dir = Directory.CreateTempSubdirectory("imts-xml-check-");
        try {
            string path = Path.Combine(dir.FullName, "sample.xml");
            File.WriteAllText(path, xml);
            var res = PlcSchemaImporter.ImportFromTextOrXmlFile(path);
            // 12 (header) + ST_Extra(align 4: nTemp@12(2B), pad 2B, fForce@16(4B) -> 8B) + arVals[0..3]@20..36 (16B) = 36B
            Check(res.Layout.Size == 36, $"XML size expected 36, got {res.Layout.Size}");
            Check(res.Layout.Fields.Length == 6, $"XML fields expected 6, got {res.Layout.Fields.Length}");
            Check(res.Layout.Fields[0] == new Field(12, 'h', "stExtra_nTemp", "温度值"), "XML field 0 + doc");
            Check(res.Layout.Fields[1] == new Field(16, 'f', "stExtra_fForce"), "XML field 1 alignment");
            Check(res.Layout.Fields[5] == new Field(32, 'i', "arVals3"), "XML array element 3");
        } finally {
            dir.Delete(true);
        }
    }

    static void CheckUnknownFutureFormatWorkflow() {
        // Simulate a future 1500+ byte PLC revision with a brand new mover field + a brand new top-level sensor struct
        string futureSt = Sample1203St
            .Replace("    fPrePos: REAL; // 预测位置", "    fPrePos: REAL; // 预测位置\n    fMotorTemp: REAL; // 电机温度\n    nTorqueCmd: DINT; // 转矩指令")
            .Replace("    stSysState: ST_SysState;", "    stSysState: ST_SysState;\n    stLaser: ST_LaserSensor;")
            + """

TYPE E_LaserMode :
(
    IDLE,
    RUN
);
END_TYPE

TYPE ST_LaserSensor :
STRUCT
    eMode: E_LaserMode;
    fPowerKw: REAL;
    sLabel: STRING(15);
    nAlarmCode: DINT;
END_STRUCT
END_TYPE
""";
        var compiled = PlcSchemaImporter.ImportFromStText(futureSt, "future_v3.st");
        int rowSize = compiled.Layout.Size;
        Check(rowSize > 1372 && rowSize % 4 == 0, $"future layout size {rowSize}");
        Check(compiled.Layout.Fields.Any(f => f.Name == "line0_mover0_fMotorTemp" && f.Type == 'f'), "future mover float field");
        Check(compiled.Layout.Fields.Any(f => f.Name == "stLaser_fPowerKw" && f.Type == 'f'), "future top-level sensor field");
        Check(compiled.Warnings.Any(w => w.Contains("sLabel")), "STRING skipped with warning while keeping alignment");

        // Build synthetic binary log matching this brand new unknown layout
        var dir = Directory.CreateTempSubdirectory("imts-future-log-");
        try {
            int rows = 40;
            byte[] bin = new byte[rows * rowSize];
            uint sec0 = (uint)(new DateTime(2026, 12, 6, 8, 0, 0) - DateTime.UnixEpoch).TotalSeconds;
            var fMoverId = compiled.Layout.Fields.Single(f => f.Name == "line0_mover0_nMoverId");
            var fMotorTemp = compiled.Layout.Fields.Single(f => f.Name == "line0_mover0_fMotorTemp");
            var fLaserPower = compiled.Layout.Fields.Single(f => f.Name == "stLaser_fPowerKw");

            for (int r = 0; r < rows; r++) {
                var span = bin.AsSpan(r * rowSize, rowSize);
                BinaryPrimitives.WriteUInt32LittleEndian(span, sec0 + (uint)(r / 250));
                BinaryPrimitives.WriteUInt32LittleEndian(span[4..], (uint)(r * 4 % 1000));
                BinaryPrimitives.WriteInt32LittleEndian(span[8..], 1000 + r);
                BinaryPrimitives.WriteInt16LittleEndian(span[fMoverId.Offset..], 7);
                BinaryPrimitives.WriteSingleLittleEndian(span[fMotorTemp.Offset..], 42.5f + r * 0.25f);
                BinaryPrimitives.WriteSingleLittleEndian(span[fLaserPower.Offset..], 1.75f);
            }
            File.WriteAllBytes(Path.Combine(dir.FullName, "rec_0.txt"), bin);

            // 1. Without layout file -> UnknownLogLayoutException with exact probed row size
            bool threwUnknown = false;
            try {
                _ = LogCatalog.Open(dir.FullName);
            } catch (UnknownLogLayoutException uex) {
                threwUnknown = uex.DetectedRowSize == rowSize;
            }
            Check(threwUnknown, $"expected UnknownLogLayoutException with DetectedRowSize={rowSize}");

            // 2. Verify compiler against the real binary log
            var verified = PlcSchemaImporter.Verify(compiled.Layout, dir.FullName);
            Check(verified.ExactMatch && verified.ValidRows == rows && verified.InvalidRows == 0, $"verify failed: {verified.Summary}");

            // 3. Drop schema.st into the log directory -> auto-compiled and readable with zero manual config!
            File.WriteAllText(Path.Combine(dir.FullName, "schema.st"), futureSt);
            var catalog = LogCatalog.Open(dir.FullName);
            Check(catalog.Layout.Size == rowSize && catalog.Pieces.Sum(p => p.Count) == rows, "auto-loaded via companion schema.st");
            var scan = SignalDirectory.Scan(catalog, null);
            var tempSig = scan.Active.Single(s => s.Key == "line0_mover/7/fMotorTemp");
            var laserSig = scan.Active.Single(s => s.Key == "stLaser_fPowerKw");
            Check(laserSig.Category == "扩展", "new top-level struct grouped into 扩展");
            var view = DataView.Build(catalog, null, [tempSig, laserSig]);
            Check(Math.Abs(view.Blocks[0].Values[tempSig.Key][4] - 43.5) < 1e-5, "future float32 mover signal value exact");
            Check(Math.Abs(view.Blocks[0].Values[laserSig.Key][0] - 1.75) < 1e-5, "future float32 laser signal value exact");

            string csv = Path.Combine(dir.FullName, "total.csv");
            int exported = TotalCsv.Write(csv, catalog);
            Check(exported == rows, "total CSV exported for future layout");
            string header = File.ReadLines(csv).First();
            Check(header.Contains("line0_mover0_fMotorTemp") && header.Contains("stLaser_fPowerKw"), "total CSV header includes future fields");
        } finally {
            dir.Delete(true);
        }
    }

    static void CheckRealDirectory(string dir) {
        var catalog = LogCatalog.Open(dir);
        int validRows = catalog.Pieces.Where(p => p.Valid).Sum(p => p.Count);
        var scan = SignalDirectory.Scan(catalog, null);
        Console.WriteLine($"REAL DIR [{Path.GetFileName(dir)}]: layout={catalog.Layout.Name} ({catalog.Layout.Size}B, {catalog.Layout.Fields.Length} fields), files={catalog.FileCount}, validRows={validRows:N0}, period={catalog.Period}ms, signals={scan.Active.Length}, issues={catalog.Issues.Count}");
        Check(validRows > 0, $"real dir {dir} had 0 valid rows");
        if (catalog.Layout.Size == 1372) {
            Check(catalog.Period == 4, $"expected 4ms period for 1372B sample, got {catalog.Period}");
            Check(scan.Active.Any(s => s.Key == "line0_nLeftConnectState"), "1372B line0_nLeftConnectState present");
            Check(scan.Active.Any(s => s.DisplayName == "nLeftColliGap"), "1372B mover nLeftColliGap present");
            var sampleSig = scan.Active.First(s => s.Key == "line0_nLeftConnectState");
            var view = DataView.Build(catalog, "rec_0.txt", [sampleSig]);
            Check(view.Blocks.Length > 0 && view.Blocks[0].Values[sampleSig.Key].Length == 7500, "1372B rec_0.txt DataView 7500 samples");
        }
    }

    static void CheckRealCodesysProject(string projectPath, string? verifyDir) {
        Console.WriteLine($"Testing live CODESYS .project extraction: {Path.GetFileName(projectPath)}");
        var res = PlcSchemaImporter.ImportFromCodesysProjectAsync(projectPath, verifyLogPath: verifyDir).GetAwaiter().GetResult();
        Console.WriteLine($"  -> root={res.RootStructName}, size={res.Layout.Size}B, fields={res.Layout.Fields.Length}, pack={res.PackMode}");
        Console.WriteLine($"  -> verify: {res.Verification.Summary}");
        Console.WriteLine($"  -> diff vs {res.DiffFromBaseline.Baseline.Name}: +{res.DiffFromBaseline.Added.Length} added, {res.DiffFromBaseline.Changed.Length} changed, -{res.DiffFromBaseline.Removed.Length} removed");
        Check(res.Layout.Size == 1372 && res.Layout.Fields.Length == 578, $"real .project compiled {res.Layout.Size}B / {res.Layout.Fields.Length} fields");
        var expected = LayoutRegistry.BuiltIn1372.Fields;
        for (int i = 0; i < expected.Length; i++) {
            var a = res.Layout.Fields[i];
            var b = expected[i];
            Check(a.Offset == b.Offset && a.Type == b.Type && a.Name == b.Name,
                $"real .project field #{i} mismatch: got ({a.Offset},{a.Type},{a.Name}) vs ({b.Offset},{b.Type},{b.Name})");
        }
        if (verifyDir is not null) Check(res.Verification.ExactMatch, $"real .project verification failed: {res.Verification.Summary}");
    }
}
