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
        if(first>last)return (-1,-1);
        // Waveform buckets often match a whole aligned subtree. Read it directly.
        int count=last-first+1;
        if(count>=Chunk&&(count&(count-1))==0&&(first&(count-1))==0)
            return nodes[(leaves+first/Chunk)/(count/Chunk)];
        int minIdx=-1,maxIdx=-1;
        double minVal=double.PositiveInfinity,maxVal=double.NegativeInfinity;
        int a=(first+Chunk-1)/Chunk,z=(last+1)/Chunk;
        if(a>=z){
            for(int i=first;i<=last;i++){
                double v=values[i];
                if(double.IsFinite(v)){if(v<minVal||minIdx<0){minVal=v;minIdx=i;}if(v>maxVal||maxIdx<0){maxVal=v;maxIdx=i;}}
            }
            return (minIdx,maxIdx);
        }
        int leftEnd=a*Chunk-1;
        for(int i=first;i<=leftEnd;i++){
            double v=values[i];
            if(double.IsFinite(v)){if(v<minVal||minIdx<0){minVal=v;minIdx=i;}if(v>maxVal||maxIdx<0){maxVal=v;maxIdx=i;}}
        }
        for(int i=z*Chunk;i<=last;i++){
            double v=values[i];
            if(double.IsFinite(v)){if(v<minVal||minIdx<0){minVal=v;minIdx=i;}if(v>maxVal||maxIdx<0){maxVal=v;maxIdx=i;}}
        }
        for(a+=leaves,z+=leaves;a<z;a>>=1,z>>=1){
            if((a&1)==1){
                var n=nodes[a++];
                if(n.Min>=0){
                    double loV=values[n.Min],hiV=values[n.Max];
                    if(minIdx<0||loV<minVal||(loV==minVal&&n.Min<minIdx)){minVal=loV;minIdx=n.Min;}
                    if(maxIdx<0||hiV>maxVal||(hiV==maxVal&&n.Max<maxIdx)){maxVal=hiV;maxIdx=n.Max;}
                }
            }
            if((z&1)==1){
                var n=nodes[--z];
                if(n.Min>=0){
                    double loV=values[n.Min],hiV=values[n.Max];
                    if(minIdx<0||loV<minVal||(loV==minVal&&n.Min<minIdx)){minVal=loV;minIdx=n.Min;}
                    if(maxIdx<0||hiV>maxVal||(hiV==maxVal&&n.Max<maxIdx)){maxVal=hiV;maxIdx=n.Max;}
                }
            }
        }
        return (minIdx,maxIdx);
    }
}
