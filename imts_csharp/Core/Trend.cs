using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
namespace Imts;

public record BindingSlot(Field Id,Field Value,int PresenceOffset=0,int PresenceLength=0,int SkipByte=-1) {
    internal static bool HasPayload(ReadOnlySpan<byte> row,int offset,int length,int skipByte){
        var bytes=row.Slice(offset,length);
        return skipByte<0?bytes.ContainsAnyExcept((byte)0):bytes[..skipByte].ContainsAnyExcept((byte)0)||bytes[(skipByte+1)..].ContainsAnyExcept((byte)0);
    }
    internal bool Matches(ReadOnlySpan<byte> row,short? id)=>Id.Read(row)==id&&
        (PresenceLength==0||HasPayload(row,PresenceOffset,PresenceLength,SkipByte));
}
public record Signal(string Key,string Label,string Category,Field Field,short? DeviceId=null,BindingSlot[]? Slots=null,bool RequireAgreement=false,string? ScopeLabel=null) {
    public string DisplayName=>DeviceId.HasValue&&Slots is not null?Key[(Key.LastIndexOf('/')+1)..]:Field.Name;
    public string SlotHint {
        get {int p=Key.IndexOf("/slot",StringComparison.Ordinal);return p<0||p+6>=Key.Length||Key[p+6]!='/'?"":$" · 槽{Key[p+5]}";}
    }
    public string DisplayLabel=>DeviceId.HasValue?$"{ScopeLabel??Category} · {DisplayName}{SlotHint}":DisplayName;
    public string ToolTipText=>string.IsNullOrWhiteSpace(Field.Comment)?DisplayLabel:$"{DisplayLabel}\nPLC 注释：{Field.Comment}";
    internal double Read(ReadOnlySpan<byte> row) {
        if(Slots is null)return Field.Read(row);
        double value=double.NaN;
        foreach(var slot in Slots)if(slot.Matches(row,DeviceId)){
            double next=slot.Value.Read(row);
            if(!RequireAgreement)return next;
            if(!double.IsNaN(value)&&!value.Equals(next))return double.NaN;
            value=next;
        }
        return value;
    }
}
public sealed class MonitorItem(Signal signal,int color):INotifyPropertyChanged {
    public Signal Signal {get;}=signal;
    public int Color {get;}=color;
    public string? CustomColor {get;private set;}
    public void SetColor(string? color){CustomColor=color;PropertyChanged?.Invoke(this,new(nameof(CustomColor)));}
    public string Label=>Signal.Label;
    bool shown=true;
    public bool Shown {get=>shown;set{if(shown==value)return;shown=value;PropertyChanged?.Invoke(this,new(nameof(Shown)));}}
    public event PropertyChangedEventHandler? PropertyChanged;
}
public sealed class MonitorPanel(string name,string? group=null):INotifyPropertyChanged {
    public string? Group {get;}=group;
    public string Name {get;private set;}=name;
    public void Rename(string name){Name=name;PropertyChanged?.Invoke(this,new(nameof(Name)));}
    public ObservableCollection<MonitorItem> Items {get;}=[];
    bool batching;
    public bool? AllShown=>Items.Count==0 || !Items.Any(i=>i.Shown)?false:Items.All(i=>i.Shown)?true:null;
    public bool Add(Signal sig) {
        if(Items.Any(i=>i.Signal.Key==sig.Key))return false;
        var item=new MonitorItem(sig,Items.Count);
        item.PropertyChanged+=ItemChanged; Items.Add(item); Changed(); return true;
    }
    public bool Remove(MonitorItem item) {
        if(!Items.Remove(item))return false;
        item.PropertyChanged-=ItemChanged;Changed();return true;
    }
    public bool MoveItemTo(MonitorItem item,MonitorPanel target,int boundary){
        int from=Items.IndexOf(item);
        if(from<0||boundary<0||boundary>target.Items.Count)return false;
        if(ReferenceEquals(this,target)){
            int to=boundary>from?boundary-1:boundary;
            if(from==to)return false;
            Items.Move(from,to);Changed();return true;
        }
        if(target.Items.Any(other=>other.Signal.Key==item.Signal.Key))return false;
        item.PropertyChanged-=ItemChanged;
        Items.RemoveAt(from);
        item.PropertyChanged+=target.ItemChanged;
        target.Items.Insert(boundary,item);
        Changed();target.Changed();return true;
    }
    void ItemChanged(object? sender,PropertyChangedEventArgs e){if(!batching)Changed();}
    public void SetAll(bool shown) {
        batching=true;
        try {foreach(var item in Items)item.Shown=shown;}
        finally {batching=false;}
        Changed();
    }
    void Changed()=>PropertyChanged?.Invoke(this,new(nameof(AllShown)));
    public event PropertyChangedEventHandler? PropertyChanged;
}
public sealed class TrendWindow {
    public double First{get;} public double Last{get;} public double Lo{get;private set;} public double Hi{get;private set;}
    double ruler1,ruler2,pin1,pin2;
    public double Span=>Hi-Lo;
    public bool DualRulers{get;}
    public bool PinRulers{get;private set;}
    public int ActiveRuler{get;private set;}=1;
    public double Cursor=>ActiveRuler==1?ruler1:ruler2;
    public double PassiveCursor=>ActiveRuler==1?ruler2:ruler1;
    public TrendWindow(double first,double last,double cursor,bool dualRulers=false,bool pinRulers=false) {
        First=first;Last=Math.Max(first+1,last);Lo=First;Hi=Last;DualRulers=dualRulers;LastSample=Math.Max(first,last);
        Move(cursor);ruler2=Math.Abs(ruler1-First)<Math.Abs(ruler1-LastSample)?LastSample:First;
        pin1=Fraction(ruler1);pin2=Fraction(ruler2);PinRulers=pinRulers;
    }
    double Fraction(double sx)=>Span>0?Math.Clamp((sx-Lo)/Span,0,1):0;
    public void SetPinRulers(bool pinned){
        if(PinRulers==pinned)return;
        PinRulers=pinned;
        if(pinned){pin1=Fraction(ruler1);pin2=Fraction(ruler2);}
    }
    public void SelectRuler(int ruler){
        if(ruler==1||(DualRulers&&ruler==2))ActiveRuler=ruler;
        else throw new ArgumentOutOfRangeException(nameof(ruler));
    }
    public bool Contains(double position)=>position>=Lo&&position<=Hi;
    public void Set(double lo,double span)=>SetCore(lo,span,1);
    public void SetSamples(long first,long last)=>SetCore(first-(first==last?.25:0),Math.Max(.5,last-first),.5);
    double ClampToViewport(double sx){double min=Math.Max(First,Lo),max=Math.Min(LastSample,Hi);return min<=max?Math.Clamp(sx,min,max):Math.Clamp(sx,First,LastSample);}
    void SetCore(double lo,double span,double minSpan){
        span=Math.Clamp(span,minSpan,Last-First);Lo=Math.Clamp(lo,First,Last-span);Hi=Lo+span;
        if(PinRulers){ruler1=ClampToViewport(Lo+pin1*Span);ruler2=ClampToViewport(Lo+pin2*Span);}
        else{ruler1=ClampToViewport(ruler1);ruler2=ClampToViewport(ruler2);}
    }
    public void Scroll(double sx){ if(sx<Lo)Set(sx,Span);else if(sx>Hi)Set(sx-Span,Span);Move(sx); }
    public void Move(double sx){
        sx=ClampToViewport(sx);
        if(ActiveRuler==1){ruler1=sx;pin1=Fraction(sx);}else{ruler2=sx;pin2=Fraction(sx);}
    }
    double LastSample{get;}
    public void Zoom(double fraction,double factor){double anchor=Lo+Span*fraction;double length=Math.Clamp(Span*factor,1,Last-First);Set(anchor-length*fraction,length);}
}
public sealed record DataBlock(Piece Piece,long Start,uint[] Seconds,uint[] Millis,Dictionary<string,double[]> Values) {public long End=>Start+Piece.Count-1; public Dictionary<string,Lazy<TraceIndex>> Index {get;}=Values.ToDictionary(kv=>kv.Key,kv=>new Lazy<TraceIndex>(()=>new TraceIndex(kv.Value)));}
public sealed record Sample(DataBlock Block,int Index) {
    public string Name=>Block.Piece.Name;
    public int Row=>Block.Piece.First+Index;
    public int Sequence=>Block.Piece.StartSeq+Index;
    public long X=>Block.Start+Index;
    public double Value(Signal s)=>Block.Values.TryGetValue(s.Key,out var a)?a[Index]:double.NaN;
}
public sealed partial class DataView {
    public bool Snapshot{get;private init;} public int? Period{get;private init;}
    public double EpochMs{get;private init;}
    public DataBlock[] Blocks{get;private init;}=[];
    public long Lo=>Blocks.Length==0?0:Blocks.Min(b=>b.Start);
    public long Hi=>Blocks.Length==0?1:Blocks.Max(b=>b.End);
    public static Piece[] Source(LogCatalog c,string? name,int? pieceId=null,string? segment=null) {
        var pieces=c.Pieces.Where(p=>p.Valid&&(segment is null||!p.Snapshot&&p.Group==segment)&&(pieceId.HasValue?p.Id==pieceId:name is null?!p.Snapshot:p.Name.Equals(name,StringComparison.OrdinalIgnoreCase))).ToArray();
        return pieces.Length>0 && pieces[0].Snapshot?[pieces.MaxBy(p=>p.Last)!]:pieces;
    }
    public static DataView Build(LogCatalog c,string? name,IEnumerable<Signal> requested,CancellationToken token=default,int? pieceId=null,DataView? reuse=null,bool compactConstants=false,string? segment=null) {
        var fields=requested.DistinctBy(s=>s.Key).ToArray();var pieces=Source(c,name,pieceId,segment); var snapshot=pieces.Length>0&&pieces[0].Snapshot;
        long epoch=pieces.Length==0||snapshot?0:pieces.Min(p=>(long)p.OriginTime)*1000;
        string? previous=null; byte[] data=[]; List<DataBlock> blocks=[]; Dictionary<string,long> origins=[]; long next=0;
        var cached=reuse?.Blocks.ToDictionary(b=>b.Piece.Id);
        // Inspection often includes many inactive slots. Share the exact constant data and index rather than storing each copy.
        Dictionary<(int Count,long Bits),(double[] Data,Lazy<TraceIndex> Index)> constants=[];
        foreach(var p in pieces) {
            token.ThrowIfCancellationRequested();
            DataBlock? prior=null;
            if(cached?.TryGetValue(p.Id,out var old)==true&&ReferenceEquals(p,old.Piece))prior=old;
            uint[] sec=prior?.Seconds??new uint[p.Count],ms=prior?.Millis??new uint[p.Count];
            var values=new Dictionary<string,double[]>(fields.Length);var missing=new List<(Signal Signal,double[] Values)>();
            foreach(var f in fields) {
                if(prior?.Values.TryGetValue(f.Key,out var existing)==true)values.Add(f.Key,existing);
                else {var a=new double[p.Count];values.Add(f.Key,a);missing.Add((f,a));}
            }
            if(prior is null||missing.Count>0){
                if(previous!=p.Path){data=c.Verified(p.Path);previous=p.Path;}
                int rowSize=c.Layout.Size;
                var work=missing.ToArray();int offset=(p.First-1)*rowSize;
                for(int i=0;i<p.Count;i++,offset+=rowSize) {
                    if((i&1023)==0)token.ThrowIfCancellationRequested();
                    var row=data.AsSpan(offset,rowSize);if(prior is null){sec[i]=Layout.Seconds(row);ms[i]=Layout.Millis(row);}
                    foreach(var (signal,a) in work){double value=signal.Read(row);a[i]=double.IsFinite(value)?value:double.NaN;}
                }
            }
            long delta=(long)p.StartSeq-p.OriginSequence;
            long start;
            if(snapshot)start=(long)p.StartSeq-p.EndSeq;
            else if(c.Period is int step)start=(p.OriginTime*1000L-epoch)/step+delta;
            else {if(!origins.TryGetValue(p.Group,out var origin))origins[p.Group]=origin=next-delta;start=origin+delta;next=Math.Max(next,start+p.Count+1);}
            var shared=new Dictionary<string,Lazy<TraceIndex>>();
            if(compactConstants)foreach(var (key,a) in values.ToArray()){
                token.ThrowIfCancellationRequested();
                if(a.Length==0)continue;
                long first=BitConverter.DoubleToInt64Bits(a[0]);bool constant=true;
                for(int i=1;i<a.Length;i++)if(BitConverter.DoubleToInt64Bits(a[i])!=first){constant=false;break;}
                if(!constant)continue;
                var entry=(a.Length,first);
                if(!constants.TryGetValue(entry,out var pool)){
                    // Bound the interning cache for traces with a different constant on every piece.
                    if(constants.Count>=4096)continue;
                    constants[entry]=pool=(a,new Lazy<TraceIndex>(()=>new TraceIndex(a)));
                }
                values[key]=pool.Data;shared[key]=pool.Index;
            }
            var block=new DataBlock(p,start,sec,ms,values);
            foreach(var (key,index) in shared)block.Index[key]=index;
            if(prior is not null)foreach(var (key,index) in prior.Index)if(values.ContainsKey(key))block.Index[key]=index;
            blocks.Add(block);
        }
        return new(){Snapshot=snapshot,Period=c.Period,EpochMs=epoch,Blocks=[..blocks.OrderBy(b=>b.Start).ThenBy(b=>b.Piece.Id)]};
    }
    public Sample? Find(double x) {
        var tick=(long)Math.Round(x,MidpointRounding.AwayFromZero); Sample? hit=null;
        foreach(var b in Blocks)if(tick>=b.Start&&tick<=b.End){if(hit is not null)return hit;hit=new(b,(int)(tick-b.Start));}
        return hit;
    }
    public string Time(double units,bool full=false) {
        var culture=CultureInfo.InvariantCulture;
        if(Period is not int p)return units.ToString("0",culture);
        if(Snapshot)return (units*p/1000).ToString("0.000",culture)+" s";
        var time=DateTime.UnixEpoch.AddMilliseconds(EpochMs+units*p);
        return time.ToString(full?"yyyy-MM-dd HH:mm:ss.fff":"HH:mm:ss.fff",culture);
    }
    public (int First,int Last) Slice(DataBlock b,double lo,double hi)=>(Math.Max(0,(int)Math.Ceiling(lo-b.Start)),Math.Min(b.Piece.Count-1,(int)Math.Floor(hi-b.Start)));
    public int WriteCsv(string path,IEnumerable<Signal> selected,double lo,double hi) {
        if(!string.Equals(Path.GetExtension(path),".csv",StringComparison.OrdinalIgnoreCase))throw new ArgumentException("请选择 .csv 文件。");
        var signals=selected.DistinctBy(s=>s.Key).ToArray();int count=0;
        using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        using var writer=new StreamWriter(stream,new UTF8Encoding(true));
        void Line(IEnumerable<string> values)=>writer.WriteLine(string.Join(',',values.Select(s=>s.IndexOfAny([',','"','\r','\n'])<0?s:"\""+s.Replace("\"","\"\"")+"\"")));
        Line(new[]{"文件名","物理行号","PLC本地秒时间","nMs(原始)","nSeq","连续段",Period.HasValue?Snapshot?"相对末行毫秒":"段内估算毫秒":"段内采样序数","文件片段"}.Concat(signals.Select(s=>s.DeviceId.HasValue||s.Label==s.Field.Name?s.DisplayLabel:$"{s.Label} ({s.Field.Name})")));
        foreach(var b in Blocks) {
            var (first,last)=Slice(b,lo,hi);var p=b.Piece;
            for(int i=first;i<=last;i++) {
                string F(double n)=>double.IsFinite(n)?n.ToString("R",CultureInfo.InvariantCulture):"";
                long seq=(long)p.StartSeq+i;long x=(seq-(Snapshot?p.EndSeq:p.OriginSequence))*(Period??1);
                Line(new[]{p.Name,F(p.First+i),Layout.LocalTime(b.Seconds[i]),F(b.Millis[i]),F(seq),p.Group,F(x),F(p.Id)}.Concat(signals.Select(s=>F(b.Values[s.Key][i]))));count++;
            }
        }
        return count;
    }
}




