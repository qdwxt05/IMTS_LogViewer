using System.Buffers.Binary;
using Imts;

static class DeviceChecks {
    static void Check(bool ok,string message){if(!ok)throw new Exception(message);}
    internal static void Run(string[] args){
        var dir=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),$"imts-device-{Guid.NewGuid():N}"));
        string first=Path.Combine(dir.FullName,"rec_9.txt"), second=Path.Combine(dir.FullName,"rec_1.txt"),csv=Path.Combine(dir.FullName,"chart.csv");
        try{
            // ID 0 is mirrored in two slots, and the third entrance slot changes identity.
            File.WriteAllBytes(first,Row(1,23,41,140,0,100).Concat(Row(2,52,99,0,140,200)).ToArray());
            File.WriteAllBytes(second,Row(5,52,120,140,0,300,mirrorStep:9));
            var c=LogCatalog.Open(dir.FullName,4);
            var scan=SignalDirectory.Scan(c,null);
            InspectionGroup[] Charts(string group)=>SignalDirectory.InspectionCharts(scan,[],group);
            Check(Charts("入口").Single().Signals.Select(s=>s.DeviceId).Distinct().SequenceEqual(new short?[]{0,23,52}),"entry chart combines actual observed IDs only");
            Check(Charts("出口").Single().Signals.Select(s=>s.DeviceId).Distinct().SequenceEqual(new short?[]{31,60}),"exit chart combines observed IDs; blank exit 0 omitted");
            Check(Charts("线体0-动子数据").Single().Signals.Select(s=>s.DeviceId).Distinct().SequenceEqual(new short?[]{140})&&Charts("线体1-动子数据").Single().Signals.Select(s=>s.DeviceId).Distinct().SequenceEqual(new short?[]{140}),"line mover charts keep observed IDs without clamping");
            Check(Charts("线体0").Single().Signals.Count(s=>SignalDirectory.IsPdo(s.Field))==30&&Charts("线体1").Single().Signals.Any(s=>s.Key=="line3_pdo29"),"one chart per record bank, all its PDOs");
            var entrySignals=Charts("入口").Single().Signals;
            var entryZero=entrySignals.Where(s=>s.DeviceId==0).ToArray();
            Check(entryZero.Count(s=>s.DisplayName=="bAllowEnter")==1,"mirrored member appears once even if another member differs");
            var conflict=entryZero.Where(s=>s.DisplayName=="nStep").ToArray();
            Check(conflict.Length==2&&conflict.All(s=>s.Key.Contains("/slot")),"conflicting simultaneous payloads remain visible separately");
            var entrance=entrySignals.Single(s=>s.DeviceId==23&&s.DisplayName=="nStep");
            var mover=SignalDirectory.Resolve("mover/140/nCuPos")!;
            var data=DataView.Build(c,null,[entrance,mover,..conflict]);
            Check(data.Blocks[0].Values[entrance.Key][0]==41&&double.IsNaN(data.Blocks[0].Values[entrance.Key][1]),"do not leak old entry ID across changes");
            Check(data.Blocks[0].Values[mover.Key].SequenceEqual(new double[]{100,200}),"same mover follows its position across both banks");
            Check(data.Blocks[1].Values[conflict[0].Key][0]==7&&data.Blocks[1].Values[conflict[1].Key][0]==9,"conflicting original samples preserved");
            data.WriteCsv(csv,[entrance,..conflict],data.Lo,data.Hi);
            string header=File.ReadLines(csv).First();
            Check(header.EndsWith(",入口23 · nStep,入口0 · nStep · 槽0,入口0 · nStep · 槽2"),"chart headers keep observed channel identity rather than a fabricated source slot");
            Check(data.Blocks.Select(b=>b.Piece.Group).Distinct().Count()==2,"gap splits continuous runs");
            var segment=DataView.Build(c,null,[mover],segment:data.Blocks[1].Piece.Group);
            Check(segment.Blocks.Single().Piece.StartSeq==5&&segment.Blocks[0].Values[mover.Key][0]==300,"segment filter preserves mover identity and excludes other runs");
            var inSegment=SignalDirectory.Scan(c,null,segment:segment.Blocks[0].Piece.Group);
            Check(SignalDirectory.InspectionCharts(inSegment,[],"入口").Single().Signals.Select(s=>s.DeviceId).Distinct().SequenceEqual(new short?[]{0,52}),"observed IDs are local to the selected run");
            var canonical=SignalDirectory.Resolve("entry/0/nStep")!;
            var canonicalData=DataView.Build(c,null,[canonical]);
            Check(canonicalData.Blocks[0].Values[canonical.Key][0]==7&&double.IsNaN(canonicalData.Blocks[1].Values[canonical.Key][0]),"saved canonical binding leaves disagreement blank instead of selecting a slot");
            Check(SignalDirectory.Resolve("line3_pdo29") is not null&&SignalDirectory.Resolve("entry/0/slot2/nStep") is not null,"legacy raw and slot-qualified keys still resolve");
        }finally{File.Delete(first);File.Delete(second);File.Delete(csv);dir.Delete();}
        if(args.Length>0)CheckSite(args[0]);
        Console.WriteLine("PASS: device identities, zero versus unused slot, mirrors, conflicts, line tables, continuous runs, legacy keys");
    }
    static byte[] Row(int seq,short ioId,short ioStep,short firstMover,short secondMover,int pos,short mirrorStep=7){
        var row=new byte[Layout.Size];
        BinaryPrimitives.WriteUInt32LittleEndian(row,1_800_000_000);I(8,seq);
        H(1082,0);H(1076,7);row[1073]=1;H(1110,0);H(1104,mirrorStep);row[1101]=1;
        H(1096,ioId);H(1090,ioStep);H(1138,(short)(ioId==23?31:60));
        foreach(var (offset,id) in new[]{(144,firstMover),(672,secondMover)}){H(offset,id);I(offset+12,id==0?-9:pos);}
        return row;
        void H(int offset,short value)=>BinaryPrimitives.WriteInt16LittleEndian(row.AsSpan(offset),value);
        void I(int offset,int value)=>BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(offset),value);
    }
    static void CheckSite(string root){
        var batches=new[]{("2026-11-27_04-05-28_卷绕预热",253676,3,2,115,1),("2026-11-27_08-10-37_转接盘入壳",299050,2,1,126,2),("2026-11-27_08-12-12_入壳顶盖焊",297825,2,1,23,1)};
        foreach(var (folder,rows,entries,exits,movers,segments) in batches){
            var c=LogCatalog.Open(Path.Combine(root,folder));var scan=SignalDirectory.Scan(c,null);
            InspectionGroup[] Charts(string g)=>SignalDirectory.InspectionCharts(scan,[],g);
            Check(c.Pieces.Where(p=>p.Valid).Sum(p=>p.Count)==rows&&c.Pieces.Where(p=>p.Valid).Select(p=>p.Group).Distinct().Count()==segments,$"{folder}: records/segments");
            Check(Charts("入口").Single().Signals.Select(s=>s.DeviceId).Distinct().Count()==entries&&Charts("出口").Single().Signals.Select(s=>s.DeviceId).Distinct().Count()==exits&&Charts("线体0-动子数据").Concat(Charts("线体1-动子数据")).SelectMany(g=>g.Signals).Select(s=>s.DeviceId).Distinct().Count()==movers,$"{folder}: physical IDs");
            Check(Charts("入口").Single().Signals.Where(s=>s.DeviceId==0).Count(s=>s.DisplayName=="nStep")==1&&Charts("出口").Single().Signals.All(s=>s.DeviceId!=0),$"{folder}: deduplicate entry0; do not invent exit0");
            Console.WriteLine($"PASS: {folder}: {rows:N0} rows, {segments} segment(s), {movers} movers");
        }
    }
}
