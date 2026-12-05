using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Imts;
public record Field(int Offset, char Type, string Name, string? Comment = null) {
    public int Size => ByteSize(Type);
    public static int ByteSize(char type) => type switch {
        'B' or 'b' => 1,
        'h' or 'H' => 2,
        'i' or 'I' or 'f' => 4,
        'q' or 'Q' or 'd' => 8,
        _ => throw new InvalidDataException($"不支持的字段类型码：{type}")
    };
    public double Read(ReadOnlySpan<byte> row)=>Type switch {
        'B'=>row[Offset],
        'b'=>(sbyte)row[Offset],
        'h'=>BinaryPrimitives.ReadInt16LittleEndian(row[Offset..]),
        'H'=>BinaryPrimitives.ReadUInt16LittleEndian(row[Offset..]),
        'i'=>BinaryPrimitives.ReadInt32LittleEndian(row[Offset..]),
        'I'=>BinaryPrimitives.ReadUInt32LittleEndian(row[Offset..]),
        'q'=>BinaryPrimitives.ReadInt64LittleEndian(row[Offset..]),
        'Q'=>BinaryPrimitives.ReadUInt64LittleEndian(row[Offset..]),
        'f'=>BinaryPrimitives.ReadSingleLittleEndian(row[Offset..]),
        'd'=>BinaryPrimitives.ReadDoubleLittleEndian(row[Offset..]),
        _=>throw new InvalidDataException(Name)
    };
}
public static class Layout {
    public const int Size=1176, MaxRows=7500;
    public static LogLayout Default => LayoutRegistry.BuiltIn1176;
    public static Field[] Fields => Default.Fields;
    public static uint Seconds(ReadOnlySpan<byte> row)=>BinaryPrimitives.ReadUInt32LittleEndian(row);
    public static uint Millis(ReadOnlySpan<byte> row)=>BinaryPrimitives.ReadUInt32LittleEndian(row[4..]);
    public static int Sequence(ReadOnlySpan<byte> row)=>BinaryPrimitives.ReadInt32LittleEndian(row[8..]);
    public static string LocalTime(uint seconds)=>DateTime.UnixEpoch.AddSeconds(seconds).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
    internal static Field[] RawIo => Default.RawIo;
    internal static int Classify(ReadOnlySpan<byte> r,uint seconds,uint ms)=>Default.Classify(r,seconds,ms);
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
    public LogLayout Layout {get;}
    public bool LayoutAutoDetected {get;}
    public int? Period {get;private set;}
    public Piece[] Pieces {get;private set;}=[];
    public List<Issue> Issues {get;}=[];
    public int FileCount=>hashes.Count;
    readonly Dictionary<string,byte[]> hashes=new(StringComparer.OrdinalIgnoreCase);

    LogCatalog(LogLayout layout, bool layoutAutoDetected) {
        Layout = layout;
        LayoutAutoDetected = layoutAutoDetected;
    }

    static byte[] Read(string path, LogLayout layout) {
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        long limit=(long)(layout.MaxRows+1)*layout.Size;
        byte[] data=new byte[Math.Min(stream.Length,limit)]; stream.ReadExactly(data); return data;
    }
    internal byte[] Verified(string path) {
        var bytes=Read(path, Layout);
        if(!hashes.TryGetValue(path,out var hash)||!SHA256.HashData(bytes).AsSpan().SequenceEqual(hash))throw new IOException($"日志已变化，请重新加载：{Path.GetFileName(path)}");
        return bytes;
    }

    public static string[] DiscoverLogFiles(string input) {
        input=Path.GetFullPath(input);
        return (Directory.Exists(input)?Directory.EnumerateFiles(input):new[]{input})
            .Where(p=>Names.IsMatch(Path.GetFileName(p)))
            .OrderBy(p=>p,StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static LogCatalog Open(string input,int? manual=null,IProgress<string>? progress=null,CancellationToken token=default,LogLayout? explicitLayout=null,string? extraLayoutsDir=null) {
        if(manual is <1 or >1000)throw new ArgumentOutOfRangeException(nameof(manual));
        input=Path.GetFullPath(input);
        var paths=DiscoverLogFiles(input);
        if(paths.Length==0)throw new InvalidDataException("请选择包含 rec_编号.txt 或 log_编号.txt 的单个控制器目录，或打开单个日志。");

        LogLayout chosen;
        bool autoDetected=explicitLayout is null;
        if(explicitLayout is not null) {
            chosen=explicitLayout;
        } else {
            progress?.Report("识别日志布局…");
            var candidates=LayoutRegistry.GetAvailableLayouts(input, extraLayoutsDir);
            var matched=LogLayoutProber.AutoSelect(paths, candidates, out var probed, out _);
            if(matched is null) {
                string known=string.Join(" / ", candidates.Select(x=>$"{x.Size}B").Distinct());
                string detail=probed is not null
                    ? $"检测到未知日志格式：单行约 {probed.RowSize} 字节（{probed.MatchingFiles}/{probed.TotalFiles} 个样本文件精确整除{(probed.EstimatedPeriodMs is int pm ? $"，约 {pm} ms 周期" : "")}），与当前已知布局（{known}）不匹配。请点击「布局 / 导入工程」或直接拖入对应 CODESYS .project / .xml / .st 文件自动生成布局。"
                    : $"日志与当前已知布局（{known}）不匹配，请导入对应的 PLC 工程或布局文件。";
                throw new UnknownLogLayoutException(input, probed, detail);
            }
            chosen=matched;
        }

        var c=new LogCatalog(chosen, autoDetected);
        List<Piece> pieces=[]; List<(bool Snapshot,Dictionary<int,int> Votes)> measurements=[];
        foreach(var path in paths) {
            token.ThrowIfCancellationRequested(); progress?.Report($"扫描 {Path.GetFileName(path)}（{chosen.Size}B）");
            var bytes=Read(path, chosen); c.hashes.Add(path,SHA256.HashData(bytes));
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
        var votes=new Dictionary<int,int>(); var file=Path.GetFileName(path); int rowSize=Layout.Size; int maxRows=Layout.MaxRows;
        int count=bytes.Length/rowSize, tail=bytes.Length%rowSize;
        void Report(string code,int first,int last,string text)=>Issues.Add(new(code,file,first,last,text));
        if(count>maxRows) {Report("EXCESS_ROWS",maxRows+1,count,$"超过 {maxRows} 行；未解码");return votes;}
        if(count<maxRows)Report("SHORT_FILE",count==0?0:1,count,$"完整行 {count} / {maxRows}");
        if(tail>0)Report("TRAILING_BYTES",count+1,count+1,$"尾部残字节 {tail}");
        int state=-1, first=0, startSeq=0, prevSeq=0; uint startTime=0, prevTime=0; int? edge=null;
        var rawIo=Layout.RawIo;
        var warnings=rawIo.Select(_=>new RawWarning()).ToArray();
        void Finish(int last) {
            if(state<0)return;
            if(state==0)Report("INVALID_ROWS",first,last,"时间头、通道 ID 或布尔字段不符合布局");
            else {pieces.Add(new(path,first,last,startTime,prevTime,startSeq,prevSeq,state==2)); if(state==1)Report("PLACEHOLDER_ROWS",first,last,"快照占位，无实际采样");}
        }
        for(int i=1;i<=count;i++) {
            var row=bytes.AsSpan((i-1)*rowSize,rowSize); uint sec=Imts.Layout.Seconds(row), ms=Imts.Layout.Millis(row); int seq=Imts.Layout.Sequence(row);
            int type=Layout.Classify(row,sec,ms); long delta=(long)sec-prevTime;
            bool adjacent=(long)seq-prevSeq==1 && delta is >=0 and <=1;
            if(type==2) for(int j=0;j<warnings.Length;j++) {int v=row[rawIo[j].Offset]; if(v>1)warnings[j].Add(i,v);}
            if(period is null) {
                if(type!=2 || state!=2 || !adjacent)edge=null;
                else if(delta==1) { if(edge.HasValue){int d=seq-edge.Value; votes[d]=votes.GetValueOrDefault(d)+1;} edge=seq; }
            }
            bool jump=type==state && type!=0 && (!adjacent||!Imts.Layout.Clock((long)sec-startTime,(long)seq-startSeq,period));
            if(type!=state||jump) {
                Finish(i-1); if(jump)Report("FILE_DISCONTINUITY",i-1,i,$"nSeq {prevSeq} → {seq}；秒差 {delta}");
                state=type;first=i;startSeq=seq;startTime=sec;
            }
            prevSeq=seq;prevTime=sec;
        }
        Finish(count);
        for(int j=0;j<warnings.Length;j++) {var w=warnings[j];if(w.Count>0)Report("NON_BINARY_IO_VALUE",w.First,w.Last,$"{rawIo[j].Name}：{w.Count} 行；原值 {string.Join(", ",w.Values)}（不作为许可或请求）");}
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
            var candidates=barrier||!endpoints.TryGetValue(prior,out var list)?[]:list.Where(old=>(long)p.StartTime-old.EndTime is >=0 and <=1&&Imts.Layout.Clock((long)p.EndTime-old.OriginTime,(long)p.EndSeq-old.OriginSequence,Period)).ToArray();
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
