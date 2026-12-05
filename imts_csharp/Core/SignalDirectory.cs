using System.Text.RegularExpressions;
namespace Imts;

public sealed record SignalScan(Signal[] Active,short[][] IoIds);
public sealed record InspectionGroup(string Name,Signal[] Signals,bool ObservedId=false);

internal sealed class SignalSchema {
    static readonly Regex SlotRegex=new(@"^(line\d+)_(mover|station)(\d+)_(.+)$",RegexOptions.CultureInvariant);
    static readonly Regex IoRegex=new(@"^(entry|exit)(\d+)_(.+)$",RegexOptions.CultureInvariant);
    static readonly Regex LinePrefixRegex=new(@"^line(\d+)_",RegexOptions.CultureInvariant);
    static readonly Regex PdoRegex=new(@"^line\d+_pdo\d+$",RegexOptions.CultureInvariant);
    static readonly string[] Kinds=["entry","exit","mover","station"];
    static readonly string[] Captions=["入口","出口","动子","工位"];

    public LogLayout Layout {get;}
    readonly Dictionary<string,Field> fields;
    readonly string[] linePrefixes;
    readonly Dictionary<string,int> lineIndexByPrefix;
    readonly IoSlotInfo[][] ioSlotsByKind; // [0]=entry, [1]=exit
    readonly Field[][] trackedIds; // [0]=all movers, [1]=all stations
    readonly Dictionary<int,Field[]> lineMoverIds;
    readonly Dictionary<Field,SlotSpan> slotSpans=[];
    readonly string[][] members; // [0]=entry, [1]=exit, [2]=mover, [3]=station
    readonly Signal[] common;

    sealed record IoSlotInfo(int SlotIndex,Field IdField,Field[] Fields,int StartOffset,int Length,int SkipByte);
    sealed record SlotSpan(int StartOffset,int Length,int SkipByte);

    public SignalSchema(LogLayout layout) {
        Layout=layout;
        fields=layout.Fields.ToDictionary(f=>f.Name,StringComparer.Ordinal);

        // Discover line prefixes in structural order (preserve line0->0, line3->1 compatibility).
        var discoveredLines=new List<string>();
        foreach(var f in layout.Fields) {
            var lm=LinePrefixRegex.Match(f.Name);
            if(lm.Success) {
                string lp="line"+lm.Groups[1].Value;
                if(!discoveredLines.Contains(lp,StringComparer.Ordinal))discoveredLines.Add(lp);
            }
        }
        linePrefixes=[..discoveredLines];
        lineIndexByPrefix=new Dictionary<string,int>(StringComparer.Ordinal);
        for(int i=0;i<linePrefixes.Length;i++) {
            string lp=linePrefixes[i];
            int mapped=lp switch { "line0"=>0, "line3"=>1, _=>i };
            if(lineIndexByPrefix.ContainsValue(mapped))mapped=i;
            lineIndexByPrefix[lp]=mapped;
        }

        // Discover entry/exit slots dynamically.
        ioSlotsByKind=new IoSlotInfo[2][];
        for(int k=0;k<2;k++) {
            string kind=Kinds[k];
            string idSuffix=k==0?"_nImportID":"_nExportID";
            var groups=layout.Fields
                .Select(f=>(Field:f,Match:IoRegex.Match(f.Name)))
                .Where(x=>x.Match.Success&&x.Match.Groups[1].Value==kind)
                .GroupBy(x=>int.Parse(x.Match.Groups[2].Value))
                .OrderBy(g=>g.Key)
                .ToArray();
            var slots=new List<IoSlotInfo>();
            for(int gIdx=0;gIdx<groups.Length;gIdx++) {
                var grp=groups[gIdx];
                var slotFields=grp.Select(x=>x.Field).OrderBy(f=>f.Offset).ToArray();
                var idField=slotFields.FirstOrDefault(f=>f.Name.EndsWith(idSuffix,StringComparison.OrdinalIgnoreCase));
                if(idField is null)continue;
                int start=slotFields[0].Offset;
                int end=slotFields.Max(f=>f.Offset+f.Size);
                int length=end-start;
                if(gIdx+1<groups.Length) {
                    int nextStart=groups[gIdx+1].Min(x=>x.Field.Offset);
                    if(nextStart>start&&nextStart-start>=length&&nextStart-start<=length+8)length=nextStart-start;
                }
                int skipByte=FindPaddingOffset(slotFields,start,length);
                slots.Add(new(grp.Key,idField,slotFields,start,length,skipByte));
                slotSpans[idField]=new(start,length,skipByte);
            }
            ioSlotsByKind[k]=[..slots];
        }

        // Discover mover and station slots dynamically.
        var moverGroups=layout.Fields
            .Select(f=>(Field:f,Match:SlotRegex.Match(f.Name)))
            .Where(x=>x.Match.Success&&x.Match.Groups[2].Value=="mover")
            .GroupBy(x=>(Line:x.Match.Groups[1].Value,Slot:int.Parse(x.Match.Groups[3].Value)))
            .OrderBy(g=>LineOrder(g.Key.Line)).ThenBy(g=>g.Key.Slot)
            .ToArray();
        var stationGroups=layout.Fields
            .Select(f=>(Field:f,Match:SlotRegex.Match(f.Name)))
            .Where(x=>x.Match.Success&&x.Match.Groups[2].Value=="station")
            .GroupBy(x=>(Line:x.Match.Groups[1].Value,Slot:int.Parse(x.Match.Groups[3].Value)))
            .OrderBy(g=>LineOrder(g.Key.Line)).ThenBy(g=>g.Key.Slot)
            .ToArray();

        var moverIdList=new List<Field>();
        var moverByLine=new Dictionary<int,List<Field>>();
        for(int i=0;i<moverGroups.Length;i++) {
            var fs=moverGroups[i].Select(x=>x.Field).OrderBy(f=>f.Offset).ToArray();
            var idField=fs.FirstOrDefault(f=>f.Name.EndsWith("_nMoverId",StringComparison.OrdinalIgnoreCase));
            if(idField is null)continue;
            moverIdList.Add(idField);
            int lineIdx=LineIndex(moverGroups[i].Key.Line);
            if(!moverByLine.TryGetValue(lineIdx,out var list))moverByLine[lineIdx]=list=[];
            list.Add(idField);
            int start=fs[0].Offset;
            int length=fs.Max(f=>f.Offset+f.Size)-start;
            slotSpans[idField]=new(start,length,-1);
        }

        var stationIdList=new List<Field>();
        for(int i=0;i<stationGroups.Length;i++) {
            var fs=stationGroups[i].Select(x=>x.Field).OrderBy(f=>f.Offset).ToArray();
            var idField=fs.FirstOrDefault(f=>f.Name.EndsWith("_nStationID",StringComparison.OrdinalIgnoreCase));
            if(idField is null)continue;
            stationIdList.Add(idField);
            int start=fs[0].Offset;
            int end=fs.Max(f=>f.Offset+f.Size);
            int length=end-start;
            if(i+1<stationGroups.Length&&stationGroups[i+1].Key.Line==stationGroups[i].Key.Line) {
                int nextStart=stationGroups[i+1].Min(x=>x.Field.Offset);
                if(nextStart>start&&nextStart-start>=length&&nextStart-start<=length+8)length=nextStart-start;
            }
            slotSpans[idField]=new(start,length,-1);
        }

        trackedIds=[moverIdList.ToArray(),stationIdList.ToArray()];
        lineMoverIds=moverByLine.ToDictionary(kv=>kv.Key,kv=>kv.Value.ToArray());

        members=[
            ioSlotsByKind[0].Length>0?ioSlotsByKind[0][0].Fields.Select(Member).ToArray():[],
            ioSlotsByKind[1].Length>0?ioSlotsByKind[1][0].Fields.Select(Member).ToArray():[],
            trackedIds[0].Length>0?layout.Fields.Where(f=>f.Name.StartsWith(Prefix(trackedIds[0][0]),StringComparison.Ordinal)).Select(Member).ToArray():[],
            trackedIds[1].Length>0?layout.Fields.Where(f=>f.Name.StartsWith(Prefix(trackedIds[1][0]),StringComparison.Ordinal)).Select(Member).ToArray():[]
        ];

        common=layout.Fields.Where(f=>!SlotRegex.IsMatch(f.Name)&&!IoRegex.IsMatch(f.Name)).Select(Raw).ToArray();
    }

    static int FindPaddingOffset(Field[] slotFields,int start,int length) {
        if(length<=3)return -1;
        // Preserve historical rule: if byte +3 is an alignment padding byte (uncovered by any field), skip it when checking payload.
        int target=start+3;
        bool covered=slotFields.Any(f=>target>=f.Offset&&target<f.Offset+f.Size);
        return covered?-1:3;
    }

    int LineOrder(string prefix)=>lineIndexByPrefix.TryGetValue(prefix,out int idx)?idx:99;
    int LineIndex(string prefix)=>lineIndexByPrefix.TryGetValue(prefix,out int idx)?idx:0;

    static string Prefix(Field id)=>id.Name[..(id.Name.LastIndexOf('_')+1)];
    static string Member(Field field) {
        var match=SlotRegex.Match(field.Name);
        if(match.Success)return match.Groups[4].Value;
        var io=IoRegex.Match(field.Name);
        if(io.Success)return io.Groups[3].Value;
        int sep=field.Name.IndexOf('_');
        return sep>=0?field.Name[(sep+1)..]:field.Name;
    }

    public string[] MoverMembers=>[..members[2]];
    public string[] CategoryMembers(string category)=>category switch {
        "入口"=>[..members[0]],
        "出口"=>[..members[1]],
        "工位"=>[..members[3]],
        _ when SignalDirectory.IsLineMoverCategory(category)=>[..members[2]],
        _=>[]
    };

    public string Group(string name) {
        var match=SlotRegex.Match(name);
        if(match.Success)return match.Groups[2].Value=="mover"?SignalDirectory.LineMoverCategory(LineIndex(match.Groups[1].Value)):"工位";
        var io=IoRegex.Match(name);
        if(io.Success)return io.Groups[1].Value=="entry"?"入口":"出口";
        var lm=LinePrefixRegex.Match(name);
        if(lm.Success)return $"线体{LineIndex("line"+lm.Groups[1].Value)}";
        if(name.StartsWith("sys_",StringComparison.Ordinal))return "系统";
        if(name.StartsWith("comm_",StringComparison.Ordinal))return "通讯";
        return "扩展";
    }

    public Signal Raw(Field f)=>new(f.Name,f.Name,Group(f.Name),f);

    public Signal? Resolve(string key) {
        if(fields.TryGetValue(key,out var raw))return Raw(raw);
        var part=key.Replace(':','/').Split('/');
        if(part.Length is not (3 or 4)||!short.TryParse(part[1],out short id)||id<0)return null;
        if(part[0]=="pdo"&&part.Length==3&&int.TryParse(part[2],out int index)&&index>=0) {
            string? lp=lineIndexByPrefix.FirstOrDefault(kv=>kv.Value==id).Key;
            if(lp is not null&&fields.TryGetValue($"{lp}_pdo{index:D2}",out var pf))return Raw(pf);
            return null;
        }
        if(part.Length==3&&id>0&&part[0].StartsWith("line",StringComparison.Ordinal)&&part[0].EndsWith("_mover",StringComparison.Ordinal)
            &&int.TryParse(part[0][4..^6],out int lineIdx)&&lineMoverIds.ContainsKey(lineIdx)
            &&members[2].Contains(part[2],StringComparer.Ordinal))
            return LineMover(lineIdx,id,part[2]);

        int kind=Array.IndexOf(Kinds,part[0]);
        if(kind<0||(kind==2&&id==0))return null;
        int? onlySlot=null;
        if(part.Length==4) {
            if(kind>=2||!part[2].StartsWith("slot",StringComparison.Ordinal)||!int.TryParse(part[2][4..],out int sIdx))return null;
            if(sIdx<0||sIdx>=ioSlotsByKind[kind].Length)return null;
            onlySlot=sIdx;
        }
        return members[kind].Contains(part[^1],StringComparer.Ordinal)?Device(kind,id,part[^1],onlySlot):null;
    }

    Signal LineMover(int line,short id,string member) {
        var bindings=lineMoverIds[line]
            .Where(source=>fields.ContainsKey(Prefix(source)+member))
            .Select(source=>new BindingSlot(source,fields[Prefix(source)+member]))
            .ToArray();
        return new($"line{line}_mover/{id}/{member}",member,SignalDirectory.LineMoverCategory(line),bindings[0].Value,id,bindings,ScopeLabel:$"线体{line} · 动子{id}");
    }

    Signal Device(int kind,short id,string member,int? onlySlot=null) {
        bool io=kind<2;
        IEnumerable<Field> sources=io
            ?ioSlotsByKind[kind].Select(s=>s.IdField)
            :trackedIds[kind-2].AsEnumerable();
        if(onlySlot is int slotIndex)sources=sources.Skip(slotIndex).Take(1);
        if(kind==3&&id==0)sources=sources.Take(1);
        var bindings=sources
            .Where(source=>fields.ContainsKey(Prefix(source)+member))
            .Select(source=>{
                var f=fields[Prefix(source)+member];
                if(id!=0)return new BindingSlot(source,f);
                if(slotSpans.TryGetValue(source,out var span))return new BindingSlot(source,f,span.StartOffset,span.Length,span.SkipByte);
                return io?new BindingSlot(source,f,source.Offset-10,14,3):new BindingSlot(source,f,source.Offset-12,18);
            }).ToArray();
        string category=Captions[kind],scope=$"{Captions[kind]}{id}",key=$"{Kinds[kind]}/{id}/"+(onlySlot is int s?$"slot{s}/":"")+member;
        return new(key,member,category,bindings[0].Value,id,bindings,RequireAgreement:io&&onlySlot is null,ScopeLabel:scope);
    }

    public SignalScan Scan(LogCatalog c,string? name,CancellationToken token,int? pieceId,string? segment) {
        var allIoSlots=ioSlotsByKind[0].Concat(ioSlotsByKind[1]).ToArray();
        int entryCount=ioSlotsByKind[0].Length;
        var seenIo=allIoSlots.Select(_=>new SortedSet<short>()).ToArray();
        var lineIndices=lineIndexByPrefix.Values.Distinct().Order().ToArray();
        var seenLineMovers=lineIndices.ToDictionary(idx=>idx,_=>new SortedSet<short>());
        var seenStations=new SortedSet<short>();
        var conflicts=new HashSet<(int Kind,short Id,int Member)>();
        string? prior=null;byte[] bytes=[];
        short[] activeIo=new short[allIoSlots.Length];
        int rowSize=Layout.Size;

        foreach(var piece in DataView.Source(c,name,pieceId,segment)) {
            token.ThrowIfCancellationRequested();if(prior!=piece.Path){bytes=c.Verified(piece.Path);prior=piece.Path;}
            for(int i=piece.First;i<=piece.Last;i++) {
                if((i&1023)==0)token.ThrowIfCancellationRequested();
                var row=bytes.AsSpan((i-1)*rowSize,rowSize);
                for(int j=0;j<allIoSlots.Length;j++) {
                    var slot=allIoSlots[j];
                    short id=(short)slot.IdField.Read(row);
                    if(id==0&&!BindingSlot.HasPayload(row,slot.StartOffset,slot.Length,slot.SkipByte))id=-1;
                    activeIo[j]=id;
                    if(id<0)continue;
                    seenIo[j].Add(id);
                    int kind=j<entryCount?0:1;
                    int groupStart=kind==0?0:entryCount;
                    for(int k=groupStart;k<j;k++) if(activeIo[k]==id) {
                        int mCount=Math.Min(allIoSlots[k].Fields.Length,slot.Fields.Length);
                        for(int f=0;f<mCount;f++) if(allIoSlots[k].Fields[f].Read(row)!=slot.Fields[f].Read(row))conflicts.Add((kind,id,f));
                    }
                }
                foreach(int line in lineIndices) {
                    if(!lineMoverIds.TryGetValue(line,out var ids))continue;
                    foreach(var field in ids) {
                        short id=(short)field.Read(row);
                        if(id>0)seenLineMovers[line].Add(id);
                    }
                }
                foreach(var field in trackedIds[1]) {
                    short id=(short)field.Read(row);
                    if(id>0)seenStations.Add(id);
                }
                if(trackedIds[1].Length>0) {
                    var main=trackedIds[1][0];
                    if(main.Read(row)==0) {
                        var span=slotSpans.TryGetValue(main,out var sp)?sp:new SlotSpan(main.Offset-12,18,-1);
                        if(BindingSlot.HasPayload(row,span.StartOffset,span.Length,span.SkipByte))seenStations.Add(0);
                    }
                }
            }
        }

        var result=new List<Signal>();
        foreach(int line in lineIndices) {
            string lineName=$"线体{line}";
            result.AddRange(common.Where(s=>s.Category==lineName));
            if(seenLineMovers.TryGetValue(line,out var moverIds))
                foreach(short id in moverIds)
                    foreach(string member in members[2])result.Add(LineMover(line,id,member));
        }
        foreach(short id in seenStations)
            foreach(string member in members[3])result.Add(Device(3,id,member));
        for(int kind=0;kind<2;kind++) {
            int start=kind==0?0:entryCount;
            int count=ioSlotsByKind[kind].Length;
            var slots=Enumerable.Range(start,count).ToArray();
            foreach(short id in slots.SelectMany(s=>seenIo[s]).Distinct().Order())
                for(int f=0;f<members[kind].Length;f++) {
                    string member=members[kind][f];
                    if(conflicts.Contains((kind,id,f))) {
                        foreach(int s in slots.Where(s=>seenIo[s].Contains(id)))result.Add(Device(kind,id,member,s-start));
                    } else result.Add(Device(kind,id,member));
                }
        }
        var lineNames=lineIndices.Select(l=>$"线体{l}").ToHashSet(StringComparer.Ordinal);
        result.AddRange(common.Where(s=>!lineNames.Contains(s.Category)));
        return new(result.ToArray(),seenIo.Select(ids=>ids.ToArray()).ToArray());
    }

    public static bool IsPdo(Field field)=>PdoRegex.IsMatch(field.Name);
}

public static class SignalDirectory {
    static readonly Regex LineMoverCategoryRegex=new(@"^线体\d+-动子数据$",RegexOptions.CultureInvariant);

    public static string LineMoverCategory(int line)=>$"线体{line}-动子数据";
    public static bool IsLineMoverCategory(string category)=>LineMoverCategoryRegex.IsMatch(category);
    public static string DeviceNoun(string category)=>category switch {
        "入口"=>"入口",
        "出口"=>"出口",
        "工位"=>"工位",
        _ when IsLineMoverCategory(category)=>"动子",
        _=>"设备"
    };
    public static string[] MoverMembers=>Layout.Default.Schema.MoverMembers;
    public static string[] MoverMembersFor(LogLayout? layout)=>(layout??Layout.Default).Schema.MoverMembers;
    public static string[] CategoryMembers(string category)=>CategoryMembers(Layout.Default,category);
    public static string[] CategoryMembers(LogLayout? layout,string category)=>(layout??Layout.Default).Schema.CategoryMembers(category);

    public static bool IsPdo(Field field)=>SignalSchema.IsPdo(field);
    public static string TrendGroup(Signal signal)=>
        IsLineMoverCategory(signal.Category)||signal.Category is "入口" or "出口" or "工位" or "系统" or "通讯" or "扩展"||signal.Category.StartsWith("线体",StringComparison.Ordinal)
            ?signal.Category
            :Layout.Default.Schema.Group(signal.Field.Name);
    public static Signal Raw(Field f)=>Layout.Default.Schema.Raw(f);
    public static Signal Raw(LogLayout layout,Field f)=>layout.Schema.Raw(f);

    public static Signal? Resolve(LogLayout layout,string key)=>layout.Schema.Resolve(key);
    public static Signal? Resolve(string key)=>ResolveAny(key,Layout.Default);
    public static Signal? ResolveAny(string key,LogLayout? preferred=null) {
        if(preferred is not null&&preferred.Schema.Resolve(key) is {} hit)return hit;
        if(LayoutRegistry.BuiltIn1176.Schema.Resolve(key) is {} b1)return b1;
        if(LayoutRegistry.BuiltIn1372.Schema.Resolve(key) is {} b2)return b2;
        foreach(var l in LayoutRegistry.GetAvailableLayouts()) {
            if(l.Id==LayoutRegistry.BuiltIn1176.Id||l.Id==LayoutRegistry.BuiltIn1372.Id)continue;
            if(l.Schema.Resolve(key) is {} custom)return custom;
        }
        return null;
    }

    public static bool HasDeviceIds(string group)=>group is "入口" or "出口" or "工位"||IsLineMoverCategory(group);
    public static InspectionGroup[] Inspect(SignalScan scan,IEnumerable<Signal> configured,string group)=>
        InspectionCharts(scan,configured,group);
    public static InspectionGroup[] InspectionCharts(SignalScan scan,IEnumerable<Signal> configured,string category)=>
        scan.Active.Where(s=>TrendGroup(s)==category&&(!HasDeviceIds(category)||s.DeviceId.HasValue))
            .GroupBy(s=>s.Category).Select(g=>new InspectionGroup(g.Key,g.ToArray(),g.First().DeviceId.HasValue)).ToArray();

    public static Signal[] Build(LogCatalog c,string? name,CancellationToken token=default,int? pieceId=null,string? segment=null)=>Scan(c,name,token,pieceId,segment).Active;
    public static SignalScan Scan(LogCatalog c,string? name,CancellationToken token=default,int? pieceId=null,string? segment=null)=>
        c.Layout.Schema.Scan(c,name,token,pieceId,segment);
}
