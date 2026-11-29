using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Imts;
public record Field(int Offset, char Type, string Name) {
    public double Read(ReadOnlySpan<byte> row)=>Type switch {
        'B'=>row[Offset], 'h'=>BinaryPrimitives.ReadInt16LittleEndian(row[Offset..]),
        'H'=>BinaryPrimitives.ReadUInt16LittleEndian(row[Offset..]), 'i'=>BinaryPrimitives.ReadInt32LittleEndian(row[Offset..]),
        'I'=>BinaryPrimitives.ReadUInt32LittleEndian(row[Offset..]), 'd'=>BinaryPrimitives.ReadDoubleLittleEndian(row[Offset..]),
        _=>throw new InvalidDataException(Name)
    };
}
public static class Layout {
    public const int Size=1176, MaxRows=7500;
    public static readonly Field[] Fields=Load();
    static Field[] Load() {
        var asm=typeof(Layout).Assembly;
        using var reader=new StreamReader(asm.GetManifestResourceStream(asm.GetManifestResourceNames().Single(s=>s.EndsWith("layout.tsv")))!);
        List<Field> fields=[];
        while(reader.ReadLine() is {} line) { var s=line.Split('\t'); fields.Add(new(int.Parse(s[0]),s[1][0],s[2])); }
        return [..fields];
    }
    public static uint Seconds(ReadOnlySpan<byte> row)=>BinaryPrimitives.ReadUInt32LittleEndian(row);
    public static uint Millis(ReadOnlySpan<byte> row)=>BinaryPrimitives.ReadUInt32LittleEndian(row[4..]);
    public static int Sequence(ReadOnlySpan<byte> row)=>BinaryPrimitives.ReadInt32LittleEndian(row[8..]);
    public static string LocalTime(uint seconds)=>DateTime.UnixEpoch.AddSeconds(seconds).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
    internal static readonly Field[] RawIo=Fields.Where(f=>f.Name is "entry2_bAllowEnter" or "exit2_bRequestExit_raw_unreliable" or "exit2_bAllowExit").ToArray();
    static readonly int[] Flags=Fields.Where(f=>f.Type=='B' && !f.Name.StartsWith("comm_") && !RawIo.Contains(f)).Select(f=>f.Offset).ToArray();
    internal static int Classify(ReadOnlySpan<byte> r,uint seconds,uint ms) {
        if (seconds==0 && ms==0 && !r[16..].ContainsAnyExcept((byte)0)) return 1;
        if (seconds<946684800 || ms>999) return 0;
        for(int p=1082;p<=1152;p+=14) if ((r[p+1]&128)!=0) return 0;
        foreach(var p in Flags) if(r[p]>1)return 0;
        return 2;
    }
    internal static bool Clock(long sec,long seq,int? period)=>period is null || Math.Abs(sec*1000-seq*period.Value)<=1100;
}
public record Issue(string Code,string File,int First,int Last,string Detail);
public record Piece(string Path,int First,int Last,uint StartTime,uint EndTime,int StartSeq,int EndSeq,bool Valid) {
    public int Count=>Last-First+1; public string Name=>System.IO.Path.GetFileName(Path);
    public bool Snapshot=>Name.StartsWith("log_",StringComparison.OrdinalIgnoreCase);
    public string Group {get;internal set;}=""; public uint OriginTime {get;internal set;}=StartTime; public int OriginSequence {get;internal set;}=StartSeq;
    public int Id {get;internal set;}
}
public sealed class LogCatalog {
    static readonly Regex Names=new(@"^(rec|log)_\d+\.txt\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    public int? Period {get;private set;}
    public Piece[] Pieces {get;private set;}=[];
    public List<Issue> Issues {get;}=[];
    public int FileCount=>hashes.Count;
    readonly Dictionary<string,byte[]> hashes=new(StringComparer.OrdinalIgnoreCase);
    static byte[] Read(string path) {
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        byte[] data=new byte[Math.Min(stream.Length,(Layout.MaxRows+1)*Layout.Size)]; stream.ReadExactly(data); return data;
    }
    internal byte[] Verified(string path) {
        var bytes=Read(path);
        if(!hashes.TryGetValue(path,out var hash)||!SHA256.HashData(bytes).AsSpan().SequenceEqual(hash))throw new IOException($"日志已变化，请重新加载：{Path.GetFileName(path)}");
        return bytes;
    }
    public static LogCatalog Open(string input,int? manual=null,IProgress<string>? progress=null,CancellationToken token=default) {
        if(manual is <1 or >1000)throw new ArgumentOutOfRangeException(nameof(manual));
        input=Path.GetFullPath(input);
        var paths=(Directory.Exists(input)?Directory.EnumerateFiles(input):new[]{input}).Where(p=>Names.IsMatch(Path.GetFileName(p))).OrderBy(p=>p,StringComparer.OrdinalIgnoreCase).ToArray();
        if(paths.Length==0)throw new InvalidDataException("请选择包含 rec_编号.txt 或 log_编号.txt 的单个控制器目录，或打开单个日志。");
        var c=new LogCatalog();
        List<Piece> pieces=[]; List<(bool Snapshot,Dictionary<int,int> Votes)> measurements=[];
        foreach(var path in paths) {
            token.ThrowIfCancellationRequested(); progress?.Report($"扫描 {Path.GetFileName(path)}");
            var bytes=Read(path); c.hashes.Add(path,SHA256.HashData(bytes));
            measurements.Add((Path.GetFileName(path).StartsWith("log_",StringComparison.OrdinalIgnoreCase),c.Scan(path,bytes,manual,pieces)));
        }
        c.Period=manual??Estimate(measurements);
        if(manual is null && c.Period.HasValue) {
            c.Issues.Clear(); pieces.Clear();
            foreach(var path in paths) { token.ThrowIfCancellationRequested(); c.Scan(path,c.Verified(path),c.Period,pieces); }
        }
        c.Plan(pieces); return c;
    }
    Dictionary<int,int> Scan(string path,byte[] bytes,int? period,List<Piece> pieces) {
        var votes=new Dictionary<int,int>(); var file=Path.GetFileName(path); int count=bytes.Length/Layout.Size, tail=bytes.Length%Layout.Size;
        void Report(string code,int first,int last,string text)=>Issues.Add(new(code,file,first,last,text));
        if(count>Layout.MaxRows) {Report("EXCESS_ROWS",7501,count,"超过 7500 行；未解码");return votes;}
        if(count<7500)Report("SHORT_FILE",count==0?0:1,count,$"完整行 {count} / 7500");
        if(tail>0)Report("TRAILING_BYTES",count+1,count+1,$"尾部残字节 {tail}");
        int state=-1, first=0, startSeq=0, prevSeq=0; uint startTime=0, prevTime=0; int? edge=null;
        var warnings=Layout.RawIo.Select(_=>new RawWarning()).ToArray();
        void Finish(int last) {
            if(state<0)return;
            if(state==0)Report("INVALID_ROWS",first,last,"时间头、通道 ID 或布尔字段不符合布局");
            else {pieces.Add(new(path,first,last,startTime,prevTime,startSeq,prevSeq,state==2)); if(state==1)Report("PLACEHOLDER_ROWS",first,last,"快照占位，无实际采样");}
        }
        for(int i=1;i<=count;i++) {
            var row=bytes.AsSpan((i-1)*Layout.Size,Layout.Size); uint sec=Layout.Seconds(row), ms=Layout.Millis(row); int seq=Layout.Sequence(row);
            int type=Layout.Classify(row,sec,ms); long delta=(long)sec-prevTime;
            bool adjacent=(long)seq-prevSeq==1 && delta is >=0 and <=1;
            if(type==2) for(int j=0;j<warnings.Length;j++) {int v=row[Layout.RawIo[j].Offset]; if(v>1)warnings[j].Add(i,v);}
            if(period is null) {
                if(type!=2 || state!=2 || !adjacent)edge=null;
                else if(delta==1) { if(edge.HasValue){int d=seq-edge.Value; votes[d]=votes.GetValueOrDefault(d)+1;} edge=seq; }
            }
            bool jump=type==state && type!=0 && (!adjacent||!Layout.Clock((long)sec-startTime,(long)seq-startSeq,period));
            if(type!=state||jump) {
                Finish(i-1); if(jump)Report("FILE_DISCONTINUITY",i-1,i,$"nSeq {prevSeq} → {seq}；秒差 {delta}");
                state=type;first=i;startSeq=seq;startTime=sec;
            }
            prevSeq=seq;prevTime=sec;
        }
        Finish(count);
        for(int j=0;j<warnings.Length;j++) {var w=warnings[j];if(w.Count>0)Report("NON_BINARY_IO_VALUE",w.First,w.Last,$"{Layout.RawIo[j].Name}：{w.Count} 行；原值 {string.Join(", ",w.Values)}（不作为许可或请求）");}
        return votes;
    }
    sealed class RawWarning { public int First,Last,Count; public SortedSet<int> Values=[]; public void Add(int i,int v){if(Count++==0)First=i;Last=i;Values.Add(v);} }
    static int? Estimate(List<(bool Snapshot,Dictionary<int,int> Votes)> all) {
        int? result=null;
        foreach(bool snap in new[]{false,true}) {
            var counts=new Dictionary<int,int>(); int measured=0;
            foreach(var (_,votes) in all.Where(x=>x.Snapshot==snap)) foreach(var (cycles,n) in votes) {
                measured+=n; if(cycles<=0)continue; int p=(int)Math.Round(1000d/cycles);
                if(p is >=1 and <=1000 && Math.Abs(cycles-1000d/p)<=1.01)counts[p]=counts.GetValueOrDefault(p)+n;
            }
            var best=counts.OrderByDescending(x=>x.Value).Take(2).ToArray();
            if(best.Length==2 && best[1].Value>=3)return null;
            if(best.Length>0&&best[0].Value>=3&&best[0].Value>=.9*measured) {if(result.HasValue&&result!=best[0].Key)return null;result=best[0].Key;}
            else if(!snap&&measured>=3)return null;
        }
        return result;
    }
    void Plan(List<Piece> pieces) {
        var barriers=new HashSet<Piece>();
        foreach(var file in pieces.GroupBy(p=>p.Path)) {int last=0; foreach(var p in file){if(p.First!=last+1)barriers.Add(p);last=p.Last;}}
        Pieces=pieces.OrderBy(p=>!p.Valid).ThenBy(p=>p.StartTime).ThenBy(p=>p.StartSeq).ThenBy(p=>p.Name,StringComparer.OrdinalIgnoreCase).ThenBy(p=>p.First).ToArray();
        Dictionary<long,List<Piece>> endpoints=[]; Piece? furthest=null;
        int rec=0,log=0,empty=0,id=0;
        foreach(var p in Pieces) {
            p.Id=++id;
            if(!p.Valid) {p.Group=$"P{++empty:D4}";continue;}
            if(p.Snapshot){p.Group=$"S{++log:D4}";continue;}
            long prior=(long)p.StartSeq-1; bool barrier=barriers.Contains(p);
            var candidates=barrier||!endpoints.TryGetValue(prior,out var list)?[]:list.Where(old=>(long)p.StartTime-old.EndTime is >=0 and <=1&&Layout.Clock((long)p.EndTime-old.OriginTime,(long)p.EndSeq-old.OriginSequence,Period)).ToArray();
            if(candidates.Length==1) {
                var previous=candidates[0]; endpoints[prior].Remove(previous);
                p.Group=previous.Group;p.OriginTime=previous.OriginTime;p.OriginSequence=previous.OriginSequence;
            } else {
                p.Group=$"R{++rec:D4}";
                if(furthest is {} old) {long diff=(long)p.StartSeq-old.EndSeq; string code=barrier?"STREAM_REJECTED_ROWS_BREAK":candidates.Length>1?"STREAM_AMBIGUOUS_PREDECESSOR":diff<=0?"STREAM_RESET_OR_OVERLAP":diff>1?"STREAM_GAP":"STREAM_CLOCK_BREAK";Issues.Add(new(code,p.Name,p.First,p.First,$"{old.Name}:{old.Last} 序号 {old.EndSeq} → {p.StartSeq}"));}
            }
            if(!endpoints.TryGetValue(p.EndSeq,out var end))endpoints[p.EndSeq]=end=[];
            end.Add(p);
            if(furthest is null||(p.EndTime,p.EndSeq).CompareTo((furthest.EndTime,furthest.EndSeq))>=0)furthest=p;
        }
    }
}

