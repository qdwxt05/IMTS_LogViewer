using System.Globalization;
using System.Text;
namespace Imts;

public static class TotalCsv {
    static readonly CultureInfo Culture=CultureInfo.InvariantCulture;
    public static int Write(string path,LogCatalog catalog,int? pieceId=null,IProgress<string>? progress=null,CancellationToken token=default) {
        if(!string.Equals(Path.GetExtension(path),".csv",StringComparison.OrdinalIgnoreCase))throw new ArgumentException("请选择 .csv 文件。");
        var pieces=catalog.Pieces.Where(p=>p.Valid&&(pieceId.HasValue?p.Id==pieceId:!p.Snapshot)).ToArray();
        if(pieces.Length==0)throw new InvalidOperationException("所选范围没有可导出的样本。");
        token.ThrowIfCancellationRequested();
        var layout=catalog.Layout;
        var fields=layout.Fields;
        int rowSize=layout.Size;
        var driveErr=layout.DriveErrorField;
        var sysErr=layout.SysErrorField;
        var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        try {
            using var writer=new StreamWriter(output,new UTF8Encoding(true),65536);
            writer.WriteLine("kind,continuous_id,segment_id,source_file,source_row,row_status,plc_local_time,plc_seconds_raw,ms_raw,seq,elapsed_est_ms,scan_period_ms,sys_drive_error_hex,sys_error_hex,"+string.Join(',',fields.Select(f=>f.Name)));
            string? current=null;byte[] data=[];int count=0;
            for(int j=0;j<pieces.Length;j++) {
                token.ThrowIfCancellationRequested();var p=pieces[j];progress?.Report($"导出 {j+1}/{pieces.Length}：{p.Name}");
                if(current!=p.Path){data=catalog.Verified(p.Path);current=p.Path;}
                for(int i=p.First;i<=p.Last;i++) {
                    if((i&511)==0)token.ThrowIfCancellationRequested();
                    var row=data.AsSpan((i-1)*rowSize,rowSize);
                    var sec=Layout.Seconds(row);var seq=Layout.Sequence(row);
                    var period=catalog.Period;
                    writer.Write(FormattableString.Invariant($"{(p.Snapshot?"log":"rec")},{p.Group},{p.Id},{p.Name},{i},data,{Layout.LocalTime(sec)},{sec},{Layout.Millis(row)},{seq},"));
                    if(period is int ms)writer.Write(FormattableString.Invariant($"{((long)seq-p.OriginSequence)*ms},{ms}"));else writer.Write(',');
                    uint dErr=driveErr is not null?(uint)driveErr.Read(row):0u;
                    uint sErr=sysErr is not null?(uint)sysErr.Read(row):0u;
                    writer.Write(FormattableString.Invariant($",0x{dErr:X8},0x{sErr:X8}"));
                    foreach(var f in fields){writer.Write(',');var v=f.Read(row);writer.Write(v.ToString("R",Culture));}
                    writer.WriteLine();count++;
                }
            }
            return count;
        }catch{output.Dispose();try{File.Delete(path);}catch(IOException){}catch(UnauthorizedAccessException){}throw;}
    }
}
