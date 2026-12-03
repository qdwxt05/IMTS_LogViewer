namespace Imts;

// Query original samples. The tree indexes extrema only; exports and ruler never
// read decimated values. Finite runs keep target-specific gaps disconnected.
public sealed class TraceIndex {
    const int Chunk=32;
    readonly double[] values;
    readonly (int Min,int Max)[] nodes;
    readonly int leaves;
    public (int First,int Last)[] Runs {get;}
    public bool IsConstant {get;}
    public long StorageBytes=>8L*(nodes.Length+(long)Runs.Length);
    public TraceIndex(double[] data) {
        values=data;leaves=1;while(leaves<(data.Length+Chunk-1)/Chunk)leaves*=2;
        nodes=new (int,int)[leaves*2];Array.Fill(nodes,(-1,-1));List<(int,int)> runs=[];int start=-1;
        for(int i=0;i<data.Length;i++) {
            if(double.IsFinite(data[i])) {if(start<0)start=i;int leaf=leaves+i/Chunk;nodes[leaf]=Merge(nodes[leaf],(i,i));}
            else if(start>=0){runs.Add((start,i-1));start=-1;}
        }
        if(start>=0)runs.Add((start,data.Length-1));Runs=[..runs];
        for(int i=leaves-1;i>0;i--)nodes[i]=Merge(nodes[i*2],nodes[i*2+1]);
        var (min,max)=nodes[1];IsConstant=min>=0&&values[min]==values[max];
    }
    (int Min,int Max) Merge((int Min,int Max) a,(int Min,int Max) b) {
        if(a.Min<0)return b;if(b.Min<0)return a;
        return(values[a.Min]<=values[b.Min]?a.Min:b.Min,values[a.Max]>=values[b.Max]?a.Max:b.Max);
    }
    public (int Min,int Max) Range(int first,int last) {
        (int,int) result=(-1,-1);
        void Scan(int lo,int hi){for(int i=lo;i<=hi;i++)if(double.IsFinite(values[i]))result=Merge(result,(i,i));}
        if(first>last)return result;
        // Waveform buckets often match a whole aligned subtree. Read it directly.
        int count=last-first+1;
        if(count>=Chunk&&(count&(count-1))==0&&(first&(count-1))==0)
            return nodes[(leaves+first/Chunk)/(count/Chunk)];
        int a=(first+Chunk-1)/Chunk,z=(last+1)/Chunk;
        if(a>=z){Scan(first,last);return result;}
        Scan(first,a*Chunk-1);Scan(z*Chunk,last);
        for(a+=leaves,z+=leaves;a<z;a/=2,z/=2){if((a&1)==1)result=Merge(result,nodes[a++]);if((z&1)==1)result=Merge(result,nodes[--z]);}
        return result;
    }
}
