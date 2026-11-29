using System.Text.RegularExpressions;
namespace Imts;
public sealed record SignalScan(Signal[] Active,short[][] IoIds);
public sealed record InspectionGroup(string Name,Signal[] Signals,bool ObservedId=false);
public static class SignalDirectory {
    static readonly Dictionary<string,Field> fields=Layout.Fields.ToDictionary(f=>f.Name);
    const int IoSlotBytes=14;
    static readonly Field[] ioIdFields=Enumerable.Range(0,6).Select(i=>fields[$"{(i<3?"entry":"exit")}{i%3}_n{(i<3?"Import":"Export")}ID"]).ToArray();
    static int IoStart(int slotIndex)=>(slotIndex<3?1072:1114)+slotIndex%3*IoSlotBytes;
    static readonly Regex slot=new(@"^(line[03])_(mover|station)(\d+)_(.+)$",RegexOptions.CultureInvariant);
    static readonly Regex pdo=new(@"^line([03])_pdo(\d\d)$",RegexOptions.CultureInvariant);
    static readonly Dictionary<string,string> labels=new(){["nMoverId"]="动子 ID",["nStationID"]="工位 ID",["nImportID"]="入口 ID",["nExportID"]="出口 ID",["nCuPos"]="当前位置",["nStep"]="步序",["nTarVelocity"]="目标速度（原始值）",["nCuVelocity"]="当前速度（原始值）",["bRequestExit_raw_unreliable"]="退出请求（原始值，不可作独立请求）",["bAllowEnter"]="允许进入",["bAllowExit"]="允许退出"};
    static string Caption(string name)=>labels.GetValueOrDefault(name,name);
    public static bool IsPdo(Field field)=>pdo.IsMatch(field.Name);
    public static string TrendGroup(Signal signal){
        string name=signal.Field.Name;
        if(IsPdo(signal.Field))return name[4]=='0'?"线体 1 PDO":"线体 2 PDO";
        var match=slot.Match(name);
        if(match.Success)return match.Groups[2].Value=="mover"?"动子":"工位";
        if(name.StartsWith("entry",StringComparison.Ordinal))return "入口";
        if(name.StartsWith("exit",StringComparison.Ordinal))return "出口";
        if(name.StartsWith("sys_",StringComparison.Ordinal))return "系统";
        return "线体与通讯";
    }
    public static Signal Raw(Field f,string? overrideCategory=null) {
        var n=f.Name;var m=pdo.Match(n);if(m.Success){string line=m.Groups[1].Value=="0"?"1":"2";return new(n,$"线体 {line} · PDO [{m.Groups[2].Value}]",$"线体 {line} · PDO 位置",f);}
        m=slot.Match(n);if(m.Success){string line=m.Groups[1].Value=="line0"?"1":"2", kind=m.Groups[2].Value=="mover"?"动子":"工位";return new(n,$"线体 {line} · {kind}槽 {m.Groups[3].Value} · {Caption(m.Groups[4].Value)}",$"原始槽位 · 线体 {line} · {kind}",f);}
        var parts=n.Split('_',2);string warning=n is "entry2_bAllowEnter" or "exit2_bAllowExit"?"（原始字节）":"";
        return new(n,overrideCategory is not null?$"{overrideCategory} · {Caption(parts[1])}{warning}":n,n.StartsWith("sys_")?"系统":n.StartsWith("comm_")?"通讯":overrideCategory??"线体状态",f);
    }
    public static Signal? Resolve(string key) {
        if(fields.TryGetValue(key,out var raw))return Raw(raw);
        var split=key.Replace(':','/').Split('/');
        if(split.Length!=3||!short.TryParse(split[1],out short id))return null;
        if(split[0]=="pdo"&&id is 0 or 1&&int.TryParse(split[2],out int index)&&index is >=0 and <30)
            return Raw(fields[$"line{(id==0?0:3)}_pdo{index:D2}"]);
        var kind=split[0];if(kind!="mover"&&kind!="station")return null;
        if(kind=="mover"?id is <1 or >128:id is <0 or >63)return null;
        var suffix=kind=="mover"?"nMoverId":"nStationID";
        var sources=Layout.Fields.Where(f=>f.Name.EndsWith("_"+suffix,StringComparison.Ordinal)&&slot.IsMatch(f.Name))
            .Where(f=>id!=0||f.Name=="line0_station0_nStationID")
            .Select(f=>(Id:f,Value:fields.GetValueOrDefault(f.Name[..^suffix.Length]+split[2])))
            .Where(s=>s.Value is not null).Select(s=>new BindingSlot(s.Id,s.Value!)).ToArray();
        if(sources.Length==0)return null;
        string category=$"{(kind=="mover"?"动子":"工位")} ID {id}";
        return new($"{kind}/{id}/{split[2]}",$"{category} · {Caption(split[2])}",category,sources[0].Value,id,sources);
    }
    public static bool HasDeviceIds(string group)=>group is "动子" or "工位" or "入口" or "出口";
    public static InspectionGroup[] Inspect(SignalScan scan,IEnumerable<Signal> configured,string group){
        var present=scan.Active.ToDictionary(s=>s.Key);
        bool grouped=HasDeviceIds(group);
        var raw=Layout.Fields.Select(f=>!grouped&&present.TryGetValue(f.Name,out var known)?known:InspectionRaw(f))
            .Where(s=>TrendGroup(s)==group).ToArray();
        if(!grouped)return [new(group,raw)];
        var sections=group is "入口" or "出口"?IoInspection(scan.IoIds,group):DeviceInspection(present,configured,group);
        return [..sections,new("原始槽位",raw)];
    }
    static IEnumerable<InspectionGroup> DeviceInspection(Dictionary<string,Signal> present,IEnumerable<Signal> configured,string group){
        string kind=group=="动子"?"mover":"station";
        bool InKind(Signal s)=>s.DeviceId.HasValue&&s.Key.StartsWith(kind+"/",StringComparison.Ordinal);
        var observed=present.Values.Where(InKind).Select(s=>s.DeviceId!.Value).ToHashSet();
        var ids=observed.Concat(configured.Where(InKind).Select(s=>s.DeviceId!.Value)).Distinct().Order();
        var suffixes=Layout.Fields.Select(f=>slot.Match(f.Name)).Where(m=>m.Success&&m.Groups[2].Value==kind)
            .Select(m=>m.Groups[4].Value).Distinct().ToArray();
        foreach(short id in ids){
            string name=$"{group} ID {id}";
            var signals=suffixes.Select(suffix=>{
                string key=$"{kind}/{id}/{suffix}";
                return present.GetValueOrDefault(key)??Resolve(key);
            }).OfType<Signal>();
            if(kind=="station"&&id==0){
                int start=fields["line0_station0_bMoverArrived"].Offset;
                int length=fields["line0_station1_bMoverArrived"].Offset-start;
                signals=signals.Select(s=>s with{Slots=s.Slots!.Select(binding=>binding with{PresenceOffset=start,PresenceLength=length}).ToArray()});
            }
            yield return new(name,signals.ToArray(),observed.Contains(id));
        }
    }
    static IEnumerable<InspectionGroup> IoInspection(short[][] seen,string group){
        bool entry=group=="入口";string kind=entry?"entry":"exit";
        var indices=Enumerable.Range(entry?0:3,3).ToArray();
        foreach(short id in indices.SelectMany(i=>seen[i]).Distinct().Order()){
            string name=$"{group} ID {id}";
            var slots=indices.Where(i=>seen[i].Contains(id)).ToArray();
            var signals=new List<Signal>();
            foreach(int i in slots){
                string prefix=$"{kind}{i%3}_";
                // A duplicate ID in two slots is not proof that their samples are interchangeable.
                string label=slots.Length>1?$"{name} · 槽 {i%3}":name;
                foreach(var f in Layout.Fields.Where(f=>f.Name.StartsWith(prefix,StringComparison.Ordinal))){
                    var signal=Raw(f,label);
                    signals.Add(signal with{Key=$"{kind}/{id}/slot{i%3}/{f.Name[prefix.Length..]}",Category=name,DeviceId=id,
                        Slots=[new(ioIdFields[i],f,IoStart(i),id==0?IoSlotBytes:0)]});
                }
            }
            yield return new(name,signals.ToArray(),true);
        }
    }
    static Signal InspectionRaw(Field field){
        var parts=field.Name.Split('_',2);
        var label=parts[0].StartsWith("entry",StringComparison.Ordinal)?"入口槽 "+parts[0][5..]:
            parts[0].StartsWith("exit",StringComparison.Ordinal)?"出口槽 "+parts[0][4..]:null;
        return Raw(field,label);
    }
    public static Signal[] Build(LogCatalog c,string? name,CancellationToken token=default,int? pieceId=null)=>Scan(c,name,token,pieceId).Active;
    public static SignalScan Scan(LogCatalog c,string? name,CancellationToken token=default,int? pieceId=null) {
        var activity=new bool[Layout.Fields.Length];
        var candidates=Enumerable.Range(0,activity.Length).ToList();
        var ids=ioIdFields;
        var ioIds=ids.Select(_=>new SortedSet<short>()).ToArray();
        var variants=new Dictionary<(string Kind,short Id),HashSet<string>>();
        var map=Layout.Fields.Select(f=>(Field:f,Match:slot.Match(f.Name))).Where(x=>x.Match.Success).GroupBy(x=>x.Match.Groups[1].Value+"_"+x.Match.Groups[2].Value+x.Match.Groups[3].Value).Select(g=>{
            var kind=g.First().Match.Groups[2].Value;string id=kind=="mover"?"nMoverId":"nStationID";
            return (Kind:kind,Id:fields[g.Key+"_"+id], Fields:g.Select(x=>(Name:x.Match.Groups[4].Value, Field:x.Field)).ToArray());
        }).ToArray();
        string? prior=null;byte[] bytes=[];
        foreach(var p in DataView.Source(c,name,pieceId)) {
            token.ThrowIfCancellationRequested();if(prior!=p.Path){bytes=c.Verified(p.Path);prior=p.Path;}
            for(int i=p.First;i<=p.Last;i++) {
                var row=bytes.AsSpan((i-1)*Layout.Size,Layout.Size);
                for(int j=candidates.Count-1;j>=0;j--){int f=candidates[j];var v=Layout.Fields[f].Read(row);if(v!=0&&double.IsFinite(v)){activity[f]=true;candidates.RemoveAt(j);}}
                for(int j=0;j<ids.Length;j++) {
                    int start=IoStart(j);
                    if(!row.Slice(start,IoSlotBytes).ContainsAnyExcept((byte)0))continue;
                    if(ioIds[j].Count<128)ioIds[j].Add((short)ids[j].Read(row));
                }
                ulong seenMover0=0,seenMover1=0,seenStation=0;
                foreach(var m in map) {
                    short id=(short)m.Id.Read(row); bool mover=m.Kind=="mover";
                    if(mover?id is <1 or >128:id is <0 or >63)continue;
                    ref ulong mask=ref (mover?ref (id<=64?ref seenMover0:ref seenMover1):ref seenStation);
                    ulong bit=1UL<<((mover?id-1:id)&63);if((mask&bit)!=0)continue;mask|=bit;
                    var key=(m.Kind,id);if(!variants.TryGetValue(key,out var names))variants[key]=names=[];
                    if(names.Count==m.Fields.Length)continue;
                    foreach(var f in m.Fields)if(!names.Contains(f.Name)){double value=f.Field.Read(row);if(value!=0&&double.IsFinite(value))names.Add(f.Name);}
                }
            }
        }
        var result=new List<Signal>();
        for(int i=0;i<activity.Length;i++) {
            var field=Layout.Fields[i]; string? category=null; int io=Array.FindIndex(ids,id=>id.Name.Split('_')[0]==field.Name.Split('_')[0]);
            if(io>=0&&ioIds[io].Count>0) {
                string label=io<3?"入口":"出口";var observed=ioIds[io];
                bool unique=observed.Count==1 && !ioIds.Where((_,j)=>j!=io && (io<3)==(j<3)).Any(set=>set.Contains(observed.Min));
                category=unique?$"{label} {observed.Min}":$"{label} {string.Join("/",observed.Take(4))}（槽 {io%3}）";
            }
            if(activity[i]||category is not null&&field==ids[io])result.Add(Raw(field,category));
        }
        foreach(var (key,names) in variants.OrderBy(v=>v.Key)) {
            string category=$"{(key.Kind=="mover"?"动子":"工位")} ID {key.Id}";
            foreach(var f in names.OrderBy(n=>n,StringComparer.Ordinal)) {
                var sources=map.Where(x=>x.Kind==key.Kind&&(key.Id!=0||x.Id.Name=="line0_station0_nStationID")).Select(x=>new BindingSlot(x.Id,x.Fields.Single(y=>y.Name==f).Field)).ToArray();
                if(sources.Length>0)result.Add(new($"{key.Kind}/{key.Id}/{f}",$"{category} · {Caption(f)}",category,sources[0].Value,key.Id,sources));
            }
        }
        return new(result.ToArray(),ioIds.Select(ids=>ids.ToArray()).ToArray());
    }
}


