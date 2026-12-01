using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Imts;
namespace Imts.Desktop;
public sealed class TrendPlot:FrameworkElement {
    static readonly Brush Text=Brush("#18323D"), Muted=Brush("#536D78"), Teal=Brush("#087972"), Grid=Brush("#E2EAEE");
    static readonly Pen GridPen=Pen(Grid,1), RulerPen=Pen(Teal,1);
    static readonly Pen PassiveRulerPen=DashedRulerPen();
    static Pen DashedRulerPen(){var p=new Pen(Teal,1){DashStyle=DashStyles.Dash};p.Freeze();return p;}
    static readonly Brush[] colors=new[]{"#0565be","#b54708","#008267","#9b30ae","#c32a49","#007a94","#69550e","#4149c1","#ac376a","#186639","#263752","#917114","#5c2380","#426b00","#ad472d","#22547b","#a5264f","#657c20","#00786c","#5a5caa","#7c4623","#207891","#5d3850","#87369a","#604c21","#355f47","#484ba2","#795672","#b03819","#305565"}.Select(Brush).ToArray();
    static readonly Pen[] pens=colors.Select(c=>Pen(c,1.45)).ToArray();
    static readonly Typeface Face=new("Segoe UI"), Mono=new("Consolas");
    const double Left=76, Right=21;
    DataView? view;TrendWindow? window;
    DrawingGroup? waveforms;
    (double Lo,double Hi,Size Size) waveformKey;
    (double Top,double Bottom,double Low,double High)[] scales=[];
    (MonitorPanel Panel,MonitorItem[] Items)[] panels=[];
    (MonitorPanel Panel,Point Start)? panelDrag;
    readonly System.Windows.Threading.DispatcherTimer dragScrolling=new(){Interval=TimeSpan.FromMilliseconds(85)};
    public event Action? PanelDragTick;
    public event Action<MonitorPanel,MonitorPanel>? PanelMoved;
    static readonly Dictionary<string,Pen> customPens=new(StringComparer.OrdinalIgnoreCase);
    static Pen InkPen(MonitorItem item){if(item.CustomColor is not {} c){
        var key=item.Signal.Key;int index=item.Color;
        if((key.StartsWith("line0_pdo")||key.StartsWith("line3_pdo"))&&int.TryParse(key[^2..],out int slot))index=slot+(key[4]=='3'?3:0);
        return pens[index%pens.Length];
    }if(!customPens.TryGetValue(c,out var pen))customPens[c]=pen=Pen(Brush(c),1.45);return pen;}
    public static Brush Ink(MonitorItem item)=>InkPen(item).Brush;
    int PanelAt(double y)=>Math.Clamp((int)(y/Math.Max(1,(ActualHeight-24)/panels.Length)),0,panels.Length-1);
    (double Start,double Lo,double Span,bool Marker,bool Moved)? drag;
    double SpanPixels=>Math.Max(1,ActualWidth-Left-Right);
    public event Action? Changed;
    public TrendPlot(){Focusable=true;ClipToBounds=true;Cursor=Cursors.Hand;dragScrolling.Tick+=(_,_)=>{if(panelDrag is not {} d)return;var y=Mouse.GetPosition(this).Y;if(Math.Abs(d.Start.Y-y)<SystemParameters.MinimumVerticalDragDistance)return;PanelDragTick?.Invoke();};}
    static Brush Brush(string value){var b=(SolidColorBrush)new BrushConverter().ConvertFromString(value)!;b.Freeze();return b;}
    static Pen Pen(Brush b,double width){var p=new Pen(b,width);p.Freeze();return p;}
    public void Set(DataView? data,TrendWindow? range,IEnumerable<MonitorPanel> groups,Func<MonitorItem,bool>? include=null){waveforms=null;view=data;window=range;panels=groups.Select(g=>(g,g.Items.Where(i=>i.Shown && (include is null||include(i)) && data?.Blocks.Any(b=>b.Values.ContainsKey(i.Signal.Key))==true).ToArray())).Where(g=>g.Item2.Length>0).ToArray();InvalidateVisual();}
    void PaintText(DrawingContext dc,string value,double x,double y,Brush ink,double size=12,bool mono=false) {
        var t=new FormattedText(value,CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,mono?Mono:Face,size,ink,VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(t,new(x,y));
    }
    double Pixel(double tick)=>Left+(tick-window!.Lo)/window.Span*SpanPixels;
    double Fraction(double px)=>Math.Clamp((px-Left)/SpanPixels,0,1);
    double At(double x)=>window!.Lo+Fraction(x)*window.Span;
    protected override void OnRender(DrawingContext dc) {
        base.OnRender(dc);dc.DrawRectangle(Brushes.Transparent,null,new Rect(RenderSize));
        if(view is null||window is null||ActualHeight<100)return;
        if(panels.Length==0){DrawRulers(dc,view,window);return;}
        var key=(window.Lo,window.Hi,RenderSize);
        if(waveforms is null||waveformKey!=key){
            var drawing=new DrawingGroup();using(var target=drawing.Open())DrawWaveforms(target,view,window);
            drawing.Freeze();waveformKey=key;waveforms=drawing;
        }
        dc.DrawDrawing(waveforms);
        DrawRulers(dc,view,window);
    }
    void DrawWaveforms(DrawingContext dc,DataView view,TrendWindow window){
        var slice=view.Blocks.Select(b=>(Block:b,Slice:view.Slice(b,window.Lo,window.Hi))).Where(x=>x.Slice.First<=x.Slice.Last).ToArray();
        double height=(ActualHeight-24)/panels.Length;scales=new (double,double,double,double)[panels.Length];
        for(int j=0;j<panels.Length;j++) {
            var (panel,items)=panels[j];double y=j*height,top=y+28,bottom=y+height-9;if(bottom<=top)break;
            PaintText(dc,panel.Name,12,y+4,Text,13);
            double legendX=Math.Min(270,ActualWidth*.38);
            foreach(var item in items.Take(8)){
                double remaining=ActualWidth-legendX-22;if(remaining<30)break;
                var title=new FormattedText(item.Signal.DisplayLabel,CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,Mono,10,Muted,VisualTreeHelper.GetDpi(this).PixelsPerDip){
                    MaxTextWidth=remaining,MaxLineCount=1,Trimming=TextTrimming.CharacterEllipsis
                };
                dc.DrawLine(InkPen(item),new(legendX,y+13),new(legendX+13,y+13));
                dc.DrawText(title,new(legendX+17,y+5));legendX+=title.WidthIncludingTrailingWhitespace+30;
            }
            var bounds=items.SelectMany(item=>slice.Where(s=>s.Block.Values.ContainsKey(item.Signal.Key)).Select(s=>Extrema(s.Block,item.Signal.Key,s.Slice.First,s.Slice.Last))).ToArray();
            var low=bounds.Where(b=>b.Min< double.PositiveInfinity).Select(b=>b.Min).DefaultIfEmpty(0).Min();
            var high=bounds.Where(b=>b.Max> double.NegativeInfinity).Select(b=>b.Max).DefaultIfEmpty(1).Max();
            if(low==high){double d=Math.Max(1,Math.Abs(low)*.04);low-=d;high+=d;}else{double pad=(high-low)*.07;low-=pad;high+=pad;}
            scales[j]=(top,bottom,low,high);
            double Pos(double n)=>bottom-(n-low)/(high-low)*(bottom-top);
            var right=ActualWidth-Right;int ticks=ActualWidth>710?6:4;
            for(int k=0;k<=3;k++){double yy=top+k*(bottom-top)/3;dc.DrawLine(GridPen,new(Left,yy),new(right,yy));PaintText(dc,(high-(high-low)*k/3).ToString("G5",CultureInfo.InvariantCulture),5,yy-7,Muted,11,true);}
            for(int k=0;k<=ticks;k++) {double tick=window.Lo+window.Span*k/ticks,x=Pixel(tick);dc.DrawLine(GridPen,new(x,top),new(x,bottom));if(j==panels.Length-1)PaintText(dc,view.Time(tick),Math.Clamp(x-34,0,Math.Max(0,ActualWidth-73)),ActualHeight-20,Muted,11,true);}
            dc.PushClip(new RectangleGeometry(new Rect(Left,top,SpanPixels,bottom-top)));
            int target=Math.Max(1,(int)Math.Min(1<<29,Math.Ceiling(window.Span/Math.Max(1,SpanPixels/2))));
            int stride=target<32?target:(int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)target);
            foreach(var item in items) {
                var g=new StreamGeometry();using(var ctx=g.Open()) {
                    bool continuing=false;long previous=0;string group="";
                    foreach(var (b,range) in slice) {
                        if(!b.Values.TryGetValue(item.Signal.Key,out var a)){continuing=false;continue;}
                        if(previous+1!=b.Start+range.First||group!=b.Piece.Group)continuing=false;
                        group=b.Piece.Group;
                        var index=b.Index[item.Signal.Key].Value;
                        foreach(var (a0,z0) in index.Runs) {
                            int first=Math.Max(a0,range.First),last=Math.Min(z0,range.Last);
                            if(first>last)continue;
                            if(previous+1!=b.Start+first)continuing=false;
                            void Add(int n){var p=new Point(Pixel(b.Start+n),Pos(a[n]));if(!continuing){ctx.BeginFigure(p,false,false);continuing=true;}else ctx.LineTo(p,true,false);}
                            for(int i=first;i<=last;){
                                int end=Math.Min(last,(i/stride+1)*stride-1); var (min,max)=index.Range(i,end);
                                Add(i);int earlier=Math.Min(min,max),later=Math.Max(min,max);
                                if(earlier>i)Add(earlier);if(later>earlier&&later>i)Add(later);if(end>later&&end>i)Add(end);
                                i=end+1;
                            }
                            if(first==last)ctx.LineTo(new(Pixel(b.Start+first)+.25,Pos(a[first])),true,false);
                            previous=b.Start+last;
                        }
                    }
                }
                g.Freeze();dc.DrawGeometry(null,InkPen(item),g);
            }
            dc.Pop();
        }
    }
    void DrawRulers(DrawingContext dc,DataView data,TrendWindow window){
        if(window.DualRulers&&window.PassiveCursor!=window.Cursor)Draw(window.PassiveCursor,3-window.ActiveRuler,false);
        Draw(window.Cursor,window.DualRulers?window.ActiveRuler:0,true);
        void Draw(double position,int number,bool active){
            if(!window.Contains(position))return;
            var pen=active?RulerPen:PassiveRulerPen;
            if(panels.Length>0)DrawRuler(dc,data,position,pen,active,number);
            else{
                double x=Pixel(position);
                dc.DrawLine(pen,new(x,25),new(x,ActualHeight-28));
                PaintText(dc,"▼",x-6,6,Teal);
                if(number!=0)PaintText(dc,number.ToString(CultureInfo.InvariantCulture),x+7,6,Teal,10);
                if(active)PaintText(dc,data.Time(position),Math.Clamp(x-37,0,Math.Max(0,ActualWidth-80)),ActualHeight-21,Muted,11,true);
            }
        }
    }
    void DrawRuler(DrawingContext dc,DataView data,double position,Pen pen,bool active,int number){
        double x=Pixel(position);var hit=active?data.Find(position):null;
        for(int j=0;j<scales.Length;j++){
            var (top,bottom,low,high)=scales[j];if(bottom<=top)continue;
            dc.PushClip(new RectangleGeometry(new Rect(Left,top,SpanPixels,bottom-top)));
            dc.DrawLine(pen,new(x,top),new(x,bottom));
            if(hit is not null)foreach(var item in panels[j].Items){
                double v=hit.Value(item.Signal);if(double.IsFinite(v))dc.DrawEllipse(Brushes.White,InkPen(item),new(x,bottom-(v-low)/(high-low)*(bottom-top)),3,3);
            }
            dc.Pop();
            if(j==0){var triangle=new StreamGeometry();using(var ctx=triangle.Open()){ctx.BeginFigure(new(x-6,top-8),true,true);ctx.LineTo(new(x+6,top-8),true,false);ctx.LineTo(new(x,top),true,false);}triangle.Freeze();dc.DrawGeometry(Teal,null,triangle);if(number!=0)PaintText(dc,number.ToString(CultureInfo.InvariantCulture),x+7,top-13,Teal,10);}
        }
    }
    static (double Min,double Max) Extrema(DataBlock block,string key,int first,int last) {
        var (min,max)=block.Index[key].Value.Range(first,last);var a=block.Values[key];
        return min<0?(double.PositiveInfinity,double.NegativeInfinity):(a[min],a[max]);
    }
    void Refresh(){InvalidateVisual();Changed?.Invoke();}
    protected override void OnMouseWheel(MouseWheelEventArgs e){if(window is null || drag!=null || panelDrag!=null || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))return;window.Zoom(Fraction(e.GetPosition(this).X),e.Delta>0?.68:1/.68);e.Handled=true;Refresh();}
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e){
        if(window is null)return;Focus();var p=e.GetPosition(this);
        if(PanelMoved is not null&&panels.Length>0&&p.X<Left&& p.Y-PanelAt(p.Y)*((ActualHeight-24)/panels.Length)<25){panelDrag=(panels[PanelAt(p.Y)].Panel,p);CaptureMouse();dragScrolling.Start();Cursor=Cursors.SizeNS;e.Handled=true;return;}
        bool marker=p.Y<=28||(window.Contains(window.Cursor)&&Math.Abs(p.X-Pixel(window.Cursor))<=12);
        drag=(p.X,window.Lo,window.Span,marker,false);CaptureMouse();Cursor=marker?Cursors.SizeWE:Cursors.ScrollAll;
        if(marker){window.Move(At(p.X));Refresh();}e.Handled=true;
    }
    protected override void OnMouseMove(MouseEventArgs e){
        if(window is null ||drag is not {} d)return;var x=e.GetPosition(this).X;
        if(d.Marker)window.Move(At(x));else {if(Math.Abs(d.Start-x)>3){d.Moved=true;drag=d;}if(!d.Moved)return;window.Set(d.Lo+(d.Start-x)*d.Span/SpanPixels,d.Span);}Refresh();
    }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e){if(panelDrag is {} pd){var at=e.GetPosition(this);panelDrag=null;dragScrolling.Stop();ReleaseMouseCapture();if(Math.Abs(at.Y-pd.Start.Y)>=SystemParameters.MinimumVerticalDragDistance&&panels.Length>0)PanelMoved?.Invoke(pd.Panel,panels[PanelAt(at.Y)].Panel);e.Handled=true;return;}if(window is null||drag is not {} d)return;var x=e.GetPosition(this).X;if(d.Marker||(!d.Moved&&Math.Abs(d.Start-x)<=3&&x>=Left&&x<=ActualWidth-Right))window.Move(At(x));drag=null;ReleaseMouseCapture();Cursor=Cursors.Hand;Refresh();e.Handled=true;}
    protected override void OnLostMouseCapture(MouseEventArgs e){drag=null;panelDrag=null;dragScrolling.Stop();Cursor=Cursors.Hand;base.OnLostMouseCapture(e);}
    protected override void OnKeyDown(KeyEventArgs e){if(window is not null&&e.Key is Key.Left or Key.Right){window.Scroll(Math.Round(window.Cursor,MidpointRounding.AwayFromZero)+(e.Key==Key.Left?-1:1));Refresh();e.Handled=true;}base.OnKeyDown(e);}
}









