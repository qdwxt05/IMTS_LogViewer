using System.Text.RegularExpressions;
namespace Imts;

public sealed record SignalScan(Signal[] Active,short[][] IoIds);
public sealed record InspectionGroup(string Name,Signal[] Signals,bool ObservedId=false);

public static class SignalDirectory {
    static readonly Dictionary<string,Field> fields=Layout.Fields.ToDictionary(f=>f.Name);
    static readonly Regex slot=new(@"^(line[03])_(mover|station)(\d+)_(.+)$",RegexOptions.CultureInvariant);
    static readonly Regex pdo=new(@"^line[03]_pdo\d\d$",RegexOptions.CultureInvariant);
    static readonly string[] kinds=["entry","exit","mover","station"];
    static readonly string[] captions=["入口","出口","动子","工位"];
    static readonly Field[][] ioSlots=Enumerable.Range(0,6).Select(i=>{
        string prefix=$"{kinds[i/3]}{i%3}_";
        return Layout.Fields.Where(f=>f.Name.StartsWith(prefix,StringComparison.Ordinal)).ToArray();
    }).ToArray();
    static readonly Field[] ioIds=Enumerable.Range(0,6).Select(i=>fields[$"{kinds[i/3]}{i%3}_n{(i<3?"Import":"Export")}ID"]).ToArray();
    static readonly Field[][] trackedIds=[
        Layout.Fields.Where(f=>f.Name.EndsWith("_nMoverId",StringComparison.Ordinal)&&slot.IsMatch(f.Name)).ToArray(),
        Layout.Fields.Where(f=>f.Name.EndsWith("_nStationID",StringComparison.Ordinal)&&slot.IsMatch(f.Name)).ToArray()];
    static readonly Field[][] lineMoverIds=[
        trackedIds[0].Where(f=>f.Name.StartsWith("line0_",StringComparison.Ordinal)).ToArray(),
        trackedIds[0].Where(f=>f.Name.StartsWith("line3_",StringComparison.Ordinal)).ToArray()];
    static readonly string[][] members=[..ioSlots.Where((_,i)=>i is 0 or 3).Select(fs=>fs.Select(Member).ToArray()),
        ..trackedIds.Select(ids=>Layout.Fields.Where(f=>f.Name.StartsWith(Prefix(ids[0]),StringComparison.Ordinal)).Select(Member).ToArray())];
    static readonly Signal[] common=Layout.Fields.Where(f=>!slot.IsMatch(f.Name)&&IoKind(f.Name)<0).Select(Raw).ToArray();
    public static string LineMoverCategory(int line)=>$"线体{line}-动子数据";
    public static bool IsLineMoverCategory(string category)=>category is "线体0-动子数据" or "线体1-动子数据";
    public static string DeviceNoun(string category)=>category switch{"入口"=>"入口","出口"=>"出口","工位"=>"工位","线体0-动子数据" or "线体1-动子数据"=>"动子",_=>"设备"};
    public static string[] MoverMembers=>[..members[2]];
    public static string[] CategoryMembers(string category)=>category switch{"入口"=>[..members[0]],"出口"=>[..members[1]],"线体0-动子数据" or "线体1-动子数据"=>[..members[2]],"工位"=>[..members[3]],_=>[]};

    static string Prefix(Field id)=>id.Name[..(id.Name.LastIndexOf('_')+1)];
    static string Member(Field field){
        var match=slot.Match(field.Name);
        return match.Success?match.Groups[4].Value:field.Name[(field.Name.IndexOf('_')+1)..];
    }
    static int IoKind(string name)=>name.StartsWith("entry",StringComparison.Ordinal)?0:name.StartsWith("exit",StringComparison.Ordinal)?1:-1;
    static int IoStart(int i)=>ioIds[i].Offset-10;
    // The fourth byte is alignment padding, not evidence that a zero-ID slot is in use.
    static bool HasIoPayload(ReadOnlySpan<byte> row,int i)=>BindingSlot.HasPayload(row,IoStart(i),14,3);
    public static bool IsPdo(Field field)=>pdo.IsMatch(field.Name);
    public static string TrendGroup(Signal signal)=>IsLineMoverCategory(signal.Category)?signal.Category:Group(signal.Field.Name);
    static string Group(string name){
        var match=slot.Match(name);
        if(match.Success)return match.Groups[2].Value=="mover"?LineMoverCategory(match.Groups[1].Value=="line0"?0:1):"工位";
        int io=IoKind(name);if(io>=0)return captions[io];
        if(name.StartsWith("line0_",StringComparison.Ordinal))return "线体0";
        if(name.StartsWith("line3_",StringComparison.Ordinal))return "线体1";
        return name.StartsWith("sys_",StringComparison.Ordinal)?"系统":"通讯";
    }
    public static Signal Raw(Field f)=>new(f.Name,f.Name,Group(f.Name),f);
    public static Signal? Resolve(string key){
        if(fields.TryGetValue(key,out var raw))return Raw(raw);
        var part=key.Replace(':','/').Split('/');
        if(part.Length is not (3 or 4)||!short.TryParse(part[1],out short id)||id<0)return null;
        if(part[0]=="pdo"&&part.Length==3&&id is 0 or 1&&int.TryParse(part[2],out int index)&&index is >=0 and <30)
            return Raw(fields[$"line{(id==0?0:3)}_pdo{index:D2}"]);
        if(part.Length==3&&id>0&&part[0] is "line0_mover" or "line1_mover"&&members[2].Contains(part[2],StringComparer.Ordinal))
            return LineMover(part[0][4]-'0',id,part[2]);
        int kind=Array.IndexOf(kinds,part[0]);
        if(kind<0||(kind==2&&id==0))return null;
        int? onlySlot=null;
        if(part.Length==4){
            if(kind>=2||part[2] is not ("slot0" or "slot1" or "slot2"))return null;
            onlySlot=part[2][4]-'0';
        }
        return members[kind].Contains(part[^1],StringComparer.Ordinal)?Device(kind,id,part[^1],onlySlot):null;
    }
    static Signal LineMover(int line,short id,string member){
        var bindings=lineMoverIds[line].Select(source=>new BindingSlot(source,fields[Prefix(source)+member])).ToArray();
        return new($"line{line}_mover/{id}/{member}",member,LineMoverCategory(line),bindings[0].Value,id,bindings,ScopeLabel:$"线体{line} · 动子{id}");
    }
    static Signal Device(int kind,short id,string member,int? onlySlot=null){
        bool io=kind<2;
        var sources=io?ioIds.Skip(kind*3).Take(3):trackedIds[kind-2].AsEnumerable();
        if(onlySlot is int slotIndex)sources=sources.Skip(slotIndex).Take(1);
        if(kind==3&&id==0)sources=sources.Take(1);
        var bindings=sources.Select(source=>{
            var f=fields[Prefix(source)+member];
            return id!=0?new BindingSlot(source,f):io?new(source,f,source.Offset-10,14,3):new(source,f,source.Offset-12,18);
        }).ToArray();
        string category=captions[kind],scope=$"{captions[kind]}{id}",key=$"{kinds[kind]}/{id}/"+(onlySlot is int s?$"slot{s}/":"")+member;
        return new(key,member,category,bindings[0].Value,id,bindings,RequireAgreement:io&&onlySlot is null,ScopeLabel:scope);
    }
    public static bool HasDeviceIds(string group)=>group is "入口" or "出口" or "工位" or "线体0-动子数据" or "线体1-动子数据";
    public static InspectionGroup[] Inspect(SignalScan scan,IEnumerable<Signal> configured,string group)=>
        InspectionCharts(scan,configured,group);
    public static InspectionGroup[] InspectionCharts(SignalScan scan,IEnumerable<Signal> configured,string category)=>
        scan.Active.Where(s=>TrendGroup(s)==category&&(!HasDeviceIds(category)||s.DeviceId.HasValue))
            .GroupBy(s=>s.Category).Select(g=>new InspectionGroup(g.Key,g.ToArray(),g.First().DeviceId.HasValue)).ToArray();

    public static Signal[] Build(LogCatalog c,string? name,CancellationToken token=default,int? pieceId=null,string? segment=null)=>Scan(c,name,token,pieceId,segment).Active;
    public static SignalScan Scan(LogCatalog c,string? name,CancellationToken token=default,int? pieceId=null,string? segment=null){
        var seenIo=ioIds.Select(_=>new SortedSet<short>()).ToArray();
        var seenLineMovers=new[]{new SortedSet<short>(),new SortedSet<short>()};
        var seenStations=new SortedSet<short>();
        var conflicts=new HashSet<(int Kind,short Id,int Member)>();
        string? prior=null;byte[] bytes=[];
        Span<short> activeIo=stackalloc short[6];
        foreach(var piece in DataView.Source(c,name,pieceId,segment)){
            token.ThrowIfCancellationRequested();if(prior!=piece.Path){bytes=c.Verified(piece.Path);prior=piece.Path;}
            for(int i=piece.First;i<=piece.Last;i++){
                if((i&1023)==0)token.ThrowIfCancellationRequested();
                var row=bytes.AsSpan((i-1)*Layout.Size,Layout.Size);
                for(int j=0;j<6;j++){
                    short id=(short)ioIds[j].Read(row);
                    if(id==0&&!HasIoPayload(row,j))id=-1;
                    activeIo[j]=id;
                    if(id<0)continue;
                    seenIo[j].Add(id);
                    for(int k=j/3*3;k<j;k++)if(activeIo[k]==id)
                        for(int f=0;f<ioSlots[j].Length;f++)if(ioSlots[k][f].Read(row)!=ioSlots[j][f].Read(row))conflicts.Add((j/3,id,f));
                }
                for(int line=0;line<2;line++){
                    foreach(var field in lineMoverIds[line]){
                        short id=(short)field.Read(row);
                        if(id>0)seenLineMovers[line].Add(id);
                    }
                }
                foreach(var field in trackedIds[1]){
                    short id=(short)field.Read(row);
                    if(id>0)seenStations.Add(id);
                }
                var main=trackedIds[1][0];
                if(main.Read(row)==0&&BindingSlot.HasPayload(row,main.Offset-12,18,-1))seenStations.Add(0);
            }
        }
        var result=new List<Signal>();
        for(int line=0;line<2;line++){
            string lineName=$"线体{line}";
            result.AddRange(common.Where(s=>s.Category==lineName));
            foreach(short id in seenLineMovers[line])
                foreach(string member in members[2])result.Add(LineMover(line,id,member));
        }
        foreach(short id in seenStations)
            foreach(string member in members[3])result.Add(Device(3,id,member));
        for(int kind=0;kind<2;kind++){
            int start=kind*3;
            var slots=Enumerable.Range(start,3).ToArray();
            foreach(short id in slots.SelectMany(s=>seenIo[s]).Distinct().Order())
                for(int f=0;f<members[kind].Length;f++){
                    string member=members[kind][f];
                    if(conflicts.Contains((kind,id,f))){
                        foreach(int s in slots.Where(s=>seenIo[s].Contains(id)))result.Add(Device(kind,id,member,s-start));
                    }else result.Add(Device(kind,id,member));
                }
        }
        result.AddRange(common.Where(s=>s.Category is not ("线体0" or "线体1")));
        return new(result.ToArray(),seenIo.Select(ids=>ids.ToArray()).ToArray());
    }
}
