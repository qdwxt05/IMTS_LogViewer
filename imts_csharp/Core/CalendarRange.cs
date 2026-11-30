namespace Imts;

public sealed partial class DataView {
    // The continuous axis already uses PLC-local wall time, encoded against the Unix
    // epoch without a timezone conversion. Other axes keep their existing units.
    bool AbsoluteAxis=>!Snapshot&&Period.HasValue;
    static DateTime CalendarSecond(long seconds)=>DateTime.SpecifyKind(DateTime.UnixEpoch.AddSeconds(seconds),DateTimeKind.Unspecified);
    long AxisSecond(double x)=> (long)Math.Floor((EpochMs+x*Period!.Value)/1000);

    public (DateTime First,DateTime Last)? VisibleCalendarRange(double lo,double hi){
        if(Blocks.Length==0)return null;
        if(AbsoluteAxis)return (CalendarSecond(AxisSecond(Math.Clamp(lo,Lo,Hi))),CalendarSecond(AxisSecond(Math.Clamp(hi,Lo,Hi))));
        uint low=uint.MaxValue,high=0;
        foreach(var block in Blocks){
            var (first,last)=Slice(block,lo,hi);
            if(first>last)continue;
            low=Math.Min(low,block.Seconds[first]);high=Math.Max(high,block.Seconds[last]);
        }
        return low>high?null:(CalendarSecond(low),CalendarSecond(high));
    }

    public bool TryCalendarWindow(DateTime start,DateTime end,out long first,out long last,out string error){
        first=long.MaxValue;last=long.MinValue;error="";
        if(end<start){error="结束日期时间不能早于开始日期时间。";return false;}
        var a=(long)Math.Floor((start-DateTime.UnixEpoch).TotalSeconds);
        var z=(long)Math.Floor((end-DateTime.UnixEpoch).TotalSeconds);
        foreach(var b in Blocks){
            long x,y;
            if(AbsoluteAxis){
                x=Math.Max(b.Start,(long)Math.Ceiling((a*1000-EpochMs)/Period!.Value));
                y=Math.Min(b.End,(long)Math.Ceiling(((z+1)*1000-EpochMs)/Period.Value)-1);
            } else {
                x=b.Start+SecondBoundary(b.Seconds,a);
                y=b.Start+SecondBoundary(b.Seconds,z+1)-1;
            }
            if(x>y)continue;
            first=Math.Min(x,first);last=Math.Max(y,last);
        }
        if(first>last){error="所选日期时间内没有采样。";return false;}
        // With a sample/relative axis, clock resets can make one calendar range
        // non-contiguous on the plot. Do not silently include unrelated samples.
        if(!AbsoluteAxis)foreach(var b in Blocks){
            long x=Math.Max(b.Start,first),y=Math.Min(b.End,last);
            if(x<=y&&(b.Seconds[(int)(x-b.Start)]<a||b.Seconds[(int)(y-b.Start)]>z)){
                error="该范围跨越日志时钟跳变，请选择单个连续片段后重试。";return false;
            }
        }
        return true;
    }

    static int SecondBoundary(uint[] seconds,long target){
        int lo=0,hi=seconds.Length;
        while(lo<hi){int mid=lo+(hi-lo)/2;if(seconds[mid]<target)lo=mid+1;else hi=mid;}
        return lo;
    }
}
