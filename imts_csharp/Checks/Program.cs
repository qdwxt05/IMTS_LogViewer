using Imts;

static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
static void CheckTraceIndex(){
    var rawTrace=Enumerable.Range(0,180).Select(i=>(double)i).ToArray();
    rawTrace[42]=-900;rawTrace[83]=900;rawTrace[89]=double.NaN;
    var index=new TraceIndex(rawTrace);
    Check(index.Range(2,122)==(42,83)&&index.Runs.SequenceEqual(new[]{(0,88),(90,179)}),"indexed extrema and real gap");
    for(int count=32;count<=rawTrace.Length;count*=2)for(int first=0;first+count<=rawTrace.Length;first+=count){
        var finite=Enumerable.Range(first,count).Where(i=>double.IsFinite(rawTrace[i])).ToArray();
        Check(index.Range(first,first+count-1)==(finite.MinBy(i=>rawTrace[i]),finite.MaxBy(i=>rawTrace[i])),"aligned bucket keeps exact extrema");
    }
    var flatWithGap=new TraceIndex([7,7,double.NaN,7]);
    Check(flatWithGap.IsConstant&&flatWithGap.Runs.SequenceEqual(new[]{(0,1),(3,3)})&&!index.IsConstant&&!new TraceIndex([double.NaN]).IsConstant,
        "constant fast path distinguishes finite plateaus, real gaps, spikes and missing data");
    Check(new TraceIndex(Enumerable.Repeat(double.NaN,64).ToArray()).Range(0,63)==(-1,-1),"aligned missing bucket stays missing");
}
if (args.Length == 0) throw new ArgumentException("Supply comparison rows as a TSV file.");
if(args[0]=="--trace-index"){CheckTraceIndex();Console.WriteLine("PASS: trace index extrema, plateaus, singleton runs and gaps");return;}
if(args[0]=="--device-classification"){DeviceChecks.Run(args.Skip(1).ToArray());return;}
if(args[0]=="--update-service"){UpdateChecks.Run();return;}
if(args[0]=="--ssh-downloader"){SshChecks.Run();return;}
if(args[0]=="--layout-schema"){LayoutSchemaChecks.Run(args.Skip(1).ToArray());return;}
if(args[0]=="--dual-rulers"){
    var dual=new TrendWindow(0,100,0,dualRulers:true);
    Check(dual.DualRulers&&dual.ActiveRuler==1&&dual.Cursor==0&&dual.PassiveCursor==100,"distinct ruler defaults");
    dual.Move(15); dual.SelectRuler(2);
    Check(dual.Cursor==100&&dual.PassiveCursor==15,"selection does not reposition rulers");
    dual.Scroll(82); dual.Set(30,20);
    Check(dual.Cursor==50&&dual.PassiveCursor==30,"out-of-range rulers clamp to left and right viewport edges");
    dual.Move(42); dual.Zoom(.5,.5);
    Check(dual.Cursor==42&&dual.PassiveCursor==35,"in-range ruler stays put while offscreen ruler clamps to edge");
    dual.Set(60,20);
    Check(dual.Cursor==60&&dual.PassiveCursor==60,"both rulers past left edge dock to left edge");
    dual.Set(10,20);
    Check(dual.Cursor==30&&dual.PassiveCursor==30,"both rulers past right edge dock to right edge");
    dual.Scroll(45);
    Check(dual.Hi==45&&dual.Cursor==45&&dual.PassiveCursor==30,"scrolling right brings active to right edge while in-range passive stays");
    dual.SelectRuler(1); dual.Scroll(-10);
    Check(dual.Cursor==0&&dual.PassiveCursor==20,"active ruler is limited by data range and other ruler clamps to right edge");
    var single=new TrendWindow(0,100,5);single.Set(20,30);
    Check(!single.DualRulers&&single.Cursor==20,"inspection single ruler still follows viewport bounds");
    // PinRulers: relative screen fractions remain locked across zoom-out, zoom-in and pan.
    var pinned=new TrendWindow(0,100,0,dualRulers:true);
    pinned.Set(30,20); // ruler1 docks to Lo(30)=0%, ruler2 docks to Hi(50)=100%
    Check(pinned.Cursor==30&&pinned.PassiveCursor==50,"rulers dock at edges before pinning");
    pinned.SetPinRulers(true);
    pinned.Set(0,100);
    Check(pinned.Cursor==0&&pinned.PassiveCursor==100,"zooming out keeps pinned edge rulers docked on both sides");
    pinned.Move(25); pinned.SelectRuler(2); pinned.Move(75);
    pinned.Set(20,40);
    Check(Math.Abs(pinned.Cursor-50)<1e-9&&Math.Abs(pinned.PassiveCursor-30)<1e-9,"zooming in preserves 25%/75% relative positions");
    pinned.Set(40,40);
    Check(Math.Abs(pinned.Cursor-70)<1e-9&&Math.Abs(pinned.PassiveCursor-50)<1e-9,"panning preserves 25%/75% relative positions");
    pinned.SetPinRulers(false);
    pinned.Set(0,100);
    Check(Math.Abs(pinned.Cursor-70)<1e-9&&Math.Abs(pinned.PassiveCursor-50)<1e-9,"unpinning restores data-anchored ruler behavior");
    Console.WriteLine("Dual ruler checks passed.");return;
}
if(args[0]=="--monitor-drag"){
    var sourcePanel=new MonitorPanel("A");var targetPanel=new MonitorPanel("B");
    foreach(var n in new[]{"line0_pdo00","line0_pdo01","line0_pdo02"})sourcePanel.Add(SignalDirectory.Resolve(n)!);
    targetPanel.Add(sourcePanel.Items[0].Signal);
    var x=sourcePanel.Items[0];var y=sourcePanel.Items[1];var z=sourcePanel.Items[2];
    y.SetColor("#123456");y.Shown=false;
    Check(!sourcePanel.MoveItemTo(x,targetPanel,0)&&sourcePanel.Items[0]==x&&targetPanel.Items.Count==1,"duplicate drop is rejected");
    Check(sourcePanel.MoveItemTo(x,sourcePanel,3)&&sourcePanel.Items.SequenceEqual(new[]{y,z,x}),"same group moves forward by boundary");
    Check(sourcePanel.MoveItemTo(x,sourcePanel,0)&&sourcePanel.Items.SequenceEqual(new[]{x,y,z}),"same group moves backward by boundary");
    Check(!sourcePanel.MoveItemTo(x,sourcePanel,1)&&!sourcePanel.MoveItemTo(x,targetPanel,-1),"adjacent no-op and invalid boundary");
    Check(sourcePanel.MoveItemTo(y,targetPanel,0)&&targetPanel.Items[0]==y&&sourcePanel.Items.SequenceEqual(new[]{x,z})&&y.CustomColor=="#123456"&&!y.Shown,"cross group retains exact item and state");
    int old=0,newOwner=0;sourcePanel.PropertyChanged+=(_,_)=>old++;targetPanel.PropertyChanged+=(_,_)=>newOwner++;y.Shown=true;
    Check(old==0&&newOwner==1,"moved checkbox notifies only its new owner");
    var empty=new MonitorPanel("Empty");Check(targetPanel.MoveItemTo(y,empty,0)&&empty.Items[0]==y,"empty group accepts its first item");
    Console.WriteLine("PASS: drag boundaries, duplicate protection, empty group, item state and event ownership");return;
}
if(args[0]=="--raw-names"){
    Check(Layout.Fields.All(f=>SignalDirectory.Raw(f).DisplayName==f.Name),"all raw fields keep their complete original identifier");
    var mover=SignalDirectory.Resolve("mover/3/nCuPos")!;
    var line0Mover=SignalDirectory.Resolve("line0_mover/3/nCuPos")!;
    var line1Mover=SignalDirectory.Resolve("line1_mover/3/nCuPos")!;
    var station=SignalDirectory.Resolve("station/2/nStationID")!;
    Check(mover.DisplayName=="nCuPos"&&mover.DisplayLabel=="动子3 · nCuPos"&&station.Category=="工位"&&station.ScopeLabel=="工位2"&&station.DisplayName=="nStationID"&&station.DisplayLabel=="工位2 · nStationID","dynamic devices use category grouping and preserve display labels");
    Check(line0Mover.Category=="线体0-动子数据"&&line0Mover.DisplayName=="nCuPos"&&line0Mover.DisplayLabel=="线体0 · 动子3 · nCuPos"&&line0Mover.Slots!.Length==8&&line0Mover.Slots.All(s=>s.Value.Name.StartsWith("line0_mover")),"line 0 mover binds only line 0 mover slots");
    Check(line1Mover.Category=="线体1-动子数据"&&line1Mover.DisplayName=="nCuPos"&&line1Mover.DisplayLabel=="线体1 · 动子3 · nCuPos"&&line1Mover.Slots!.Length==8&&line1Mover.Slots.All(s=>s.Value.Name.StartsWith("line3_mover")),"line 1 mover binds only line 3 mover slots");
    var io=SignalDirectory.Resolve("entry/2/nStep")!;
    var separate=SignalDirectory.Resolve("entry/2/slot1/nStep")!;
    Check(io.Category=="入口"&&io.ScopeLabel=="入口2"&&io.DisplayName=="nStep"&&io.SlotHint==""&&separate.Category=="入口"&&separate.ScopeLabel=="入口2"&&separate.DisplayName=="nStep"&&separate.SlotHint==" · 槽1","conflicts retain original member names with separate slot hint");
    Check(SignalDirectory.Resolve("entry0_nStep")!.Label=="entry0_nStep","existing CSV label stays unchanged");
    Console.WriteLine("PASS: all raw field names, dynamic device members and duplicate ID slot names");return;
}
if(args[0]=="--time-range"){
    var dir=Directory.CreateTempSubdirectory("imts-axis-test-");
    try {
        var epoch=new DateTime(2026,11,29,23,59,58);
        uint sec=(uint)(epoch-DateTime.UnixEpoch).TotalSeconds;
        var raw=new byte[1200*Layout.Size];
        for(int j=0;j<1200;j++){
            var row=raw.AsSpan(j*Layout.Size,Layout.Size);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(row,sec+(uint)(j/250));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(row[4..],(uint)(j*4%1000));
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(row[8..],j+1);
        }
        var rec=Path.Combine(dir.FullName,"rec_1.txt"); var log=Path.Combine(dir.FullName,"log_1.txt");
        File.WriteAllBytes(rec,raw); File.WriteAllBytes(log,raw);
        var catalog=LogCatalog.Open(dir.FullName,4);
        foreach(var data in new[]{DataView.Build(catalog,null,[]),DataView.Build(catalog,"log_1.txt",[])}){
            var win=new TrendWindow(data.Lo,data.Hi,data.Lo);
            Check(data.VisibleCalendarRange(win.Lo,win.Hi)==(epoch,epoch.AddSeconds(4)),"full calendar range");
            Check(data.TryCalendarWindow(epoch.AddSeconds(1),epoch.AddSeconds(2),out var first,out var last,out _),"cross-midnight range");
            Check(first==data.Lo+250&&last==data.Lo+749,"end second is inclusive");
            win.Set(first,last-first);
            Check(data.VisibleCalendarRange(win.Lo,win.Hi)==(epoch.AddSeconds(1),epoch.AddSeconds(2)),"applied range follows viewport");
            win.Zoom(.5,.25);
            Check(data.VisibleCalendarRange(win.Lo,win.Hi)==(epoch.AddSeconds(1),epoch.AddSeconds(2)),"fractional zoom");
            win.Set(data.Lo+1000,100);
            Check(data.VisibleCalendarRange(win.Lo,win.Hi)==(epoch.AddSeconds(4),epoch.AddSeconds(4)),"pan to same-second view");
            Check(data.TryCalendarWindow(epoch.AddSeconds(4),epoch.AddSeconds(4),out first,out last,out _)&&first==data.Lo+1000&&last==data.Hi,"single-second range");
            Check(!data.TryCalendarWindow(epoch.AddSeconds(4),epoch,out _,out _,out _),"reject reversed dates");
            Check(!data.TryCalendarWindow(epoch.AddDays(1),epoch.AddDays(1),out _,out _,out _),"reject outside log");
        }
        File.WriteAllBytes(log,raw[..(750*Layout.Size)]);
        var unknown=DataView.Build(LogCatalog.Open(log),"log_1.txt",[]);
        Check(unknown.Period is null&&unknown.TryCalendarWindow(epoch.AddSeconds(2),epoch.AddSeconds(2),out var a0,out var z0,out _)&&a0==unknown.Lo+500&&z0==unknown.Lo+749,"unknown period uses PLC seconds");
    } finally {dir.Delete(true);}
    Console.WriteLine("PASS: range, cross midnight, snapshot, viewport, unknown period");return;
}
if(args[0]=="--total"){
    var catalog=LogCatalog.Open(args[1]);
    int? id=args.Length<4?null:int.Parse(args[3]);
    var count=TotalCsv.Write(args[2],catalog,id);
    int expected=catalog.Pieces.Where(p=>p.Valid&&(id.HasValue?p.Id==id:!p.Snapshot)).Sum(p=>p.Count);
    Check(count==expected,"total CSV selected scope");
    try{TotalCsv.Write(args[2],catalog,id);throw new Exception("total CSV overwrote a file");}catch(IOException){}
    Console.WriteLine($"PASS: total CSV {count:N0} rows, {catalog.Period?.ToString()??"unknown"} ms");return;
}
Check(Layout.Fields.Length == 442 && Layout.Fields[1].Offset == 20, "verified schema");
var panel = new MonitorPanel("A"); var other = new MonitorPanel("B");
var a = new Signal("a", "位置", "PDO", Layout.Fields[1]);
var b = new Signal("b", "速度", "PDO", Layout.Fields[2]);
Check(panel.Add(a) && panel.Add(b) && !panel.Add(a), "add/select/deduplicate");
other.Add(b); panel.Items[0].Shown = false;
Check(panel.AllShown is null, "parent mixed");
panel.SetAll(false);
Check(panel.AllShown == false && panel.Items.Count == 2 && other.Items[0].Shown, "clear every child, keep members, isolate other panel");
panel.Items[1].Shown = true;
Check(panel.AllShown is null, "one child restored");
panel.SetAll(true); Check(panel.AllShown == true, "recheck selects all");
var range = new TrendWindow(0, 1500, 900);
range.Zoom(.4,.68); Check(Math.Abs(range.Lo-192)<1e-6 && Math.Abs(range.Span-1020)<1e-6,"wheel anchor");
range.Set(345,range.Span); Check(range.Cursor==900,"pan preserves cursor");
range.Move(840); Check(range.Lo==345 && range.Cursor==840,"cursor does not pan");
CheckTraceIndex();
var lines = File.ReadAllLines(args[0]);
foreach (var line in lines) {
    var x = line.Split('\t'); var c = LogCatalog.Open(x[0]);
    var sig = new Signal("pdo", "PDO", "PDO", Layout.Fields[1]);
    var view = DataView.Build(c, x[0].EndsWith(".txt",StringComparison.OrdinalIgnoreCase) ? Path.GetFileName(x[0]) : null, new[]{sig});
    Check((c.Period?.ToString() ?? "-") == x[1], $"period {x[0]}: {c.Period}");
    Check(c.Pieces.Sum(p=>p.Valid?p.Count:0).ToString()==x[2], $"valid rows {x[0]}");
    Check(c.Pieces.Count(p=>p.Valid).ToString()==x[3], $"pieces {x[0]}");
    Check(view.Blocks.Sum(b=>b.Piece.Count).ToString()==x[4], $"trend rows {x[0]}");
    Check(view.Blocks.Sum(b=>b.Values[sig.Key].Sum()).ToString("F0",System.Globalization.CultureInfo.InvariantCulture)==x[5], $"PDO values {x[0]}");
    Check(c.Issues.Count(i=>i.Code=="NON_BINARY_IO_VALUE").ToString()==x[6], $"raw IO warnings {x[0]}");
    var hit = view.Find(view.Hi);
    Check(hit is not null && hit.Row==x[7].Split(':')[1].ToInt() && hit.Sequence==x[7].Split(':')[2].ToInt() && hit.Name==x[7].Split(':')[0], "source row / sequence at end");
    if(x[0].EndsWith("log_4.txt",StringComparison.OrdinalIgnoreCase)) {
        Check(view.Snapshot&&view.Hi==0&&SignalDirectory.Build(c,Path.GetFileName(x[0])).Any(s=>s.Category=="入口"&&s.DeviceId==0&&s.ScopeLabel=="入口0"&&s.Field.Name.EndsWith("nImportID")),"terminal snapshot and active slot 0 retained");
        var temp=Path.Combine(Path.GetTempPath(),$"imts-check-{Guid.NewGuid():N}.csv");
        try {
            Check(view.WriteCsv(temp,new[]{sig},-2,0)==3,"window CSV exact sample count");
            Check(File.ReadAllBytes(temp).AsSpan().StartsWith(new byte[]{239,187,191}),"CSV BOM");
            var csv=File.ReadAllLines(temp);
            Check(csv.Length==4&&csv[^1].Contains($",{hit!.Row},")&&csv[^1].Contains($",{hit.Sequence},"),"CSV source row and nSeq");
            try {view.WriteCsv(temp,new[]{sig},-2,0);throw new Exception("CSV overwrote existing file");}catch(IOException){}
        } finally {if(File.Exists(temp))File.Delete(temp);}
    }
    Console.WriteLine($"OK {Path.GetFileName(x[0])}: {c.Period?.ToString()??"?"} ms, {x[2]} valid, {x[4]} trend");
}
Console.WriteLine($"PASS: {lines.Length} Python parity fixtures + monitor/window checks");
static class Ext { public static int ToInt(this string value)=>int.Parse(value,System.Globalization.CultureInfo.InvariantCulture); }



