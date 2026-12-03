using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Imts;
namespace Imts.Desktop;
public sealed class TrendPlot:FrameworkElement {
    static readonly Brush Text=Brush("#162E38"), Muted=Brush("#5A737E"), Teal=Brush("#0A7B6E"), Passive=Brush("#78948F"), Grid=Brush("#E4EFEA"), Divider=Brush("#D5E3DF"), PillBg=Brush("#F5F9F8");
    static readonly Pen FramePen=Pen(Grid,1), DividerPen=Pen(Divider,1), RulerPen=Pen(Teal,1.8), PassiveBadgePen=Pen(Passive,1.1);
    static readonly Pen PassiveRulerPen=DashedPen(Passive,1.35,[4,3]);
    static Pen DashedPen(Brush b,double width,double[] dashes){var p=new Pen(b,width){DashStyle=new DashStyle(dashes,0)};p.Freeze();return p;}
    static readonly Brush[] colors=new[]{"#0565be","#b54708","#008267","#9b30ae","#c32a49","#007a94","#69550e","#4149c1","#ac376a","#186639","#263752","#917114","#5c2380","#426b00","#ad472d","#22547b","#a5264f","#657c20","#00786c","#5a5caa","#7c4623","#207891","#5d3850","#87369a","#604c21","#355f47","#484ba2","#795672","#b03819","#305565"}.Select(Brush).ToArray();
    static readonly Pen[] pens=colors.Select(c=>Pen(c,1.55)).ToArray();
    static readonly Typeface Face=new("Microsoft YaHei UI"), HeaderFace=new(new FontFamily("Microsoft YaHei UI"),FontStyles.Normal,FontWeights.SemiBold,FontStretches.Normal), Mono=new("Consolas"), MonoSemi=new(new FontFamily("Consolas"),FontStyles.Normal,FontWeights.SemiBold,FontStretches.Normal);
    const double Left=64, Right=32;
    DataView? view;TrendWindow? window;
    int contentVersion;
    DrawingGroup? chromeCache;
    (int Version,Size Size) chromeKey;
    DrawingGroup? axesCache;
    (int Version,double Lo,double Hi,Size Size) waveformKey;
    readonly List<WaveformSurface> surfaces=[];
    readonly List<(DataBlock Block,int First,int Last)> sliceBuffer=[];
    Rect[] plotRects=[];
    (double Top,double Bottom,double Low,double High)[] scales=[];
    (MonitorPanel Panel,MonitorItem[] Items)[] panels=[];
    (MonitorPanel Panel,Point Start)? panelDrag;
    readonly DispatcherTimer dragScrolling=new(){Interval=TimeSpan.FromMilliseconds(85)};
    bool changeQueued;
    public event Action? PanelDragTick;
    public event Action<MonitorPanel,MonitorPanel>? PanelMoved;
    static readonly Dictionary<string,Pen> customPens=new(StringComparer.OrdinalIgnoreCase);
    static Pen InkPen(MonitorItem item){if(item.CustomColor is not {} c){
        var key=item.Signal.Key;int index=item.Color;
        if((key.StartsWith("line0_pdo")||key.StartsWith("line3_pdo"))&&int.TryParse(key[^2..],out int slot))index=slot+(key[4]=='3'?3:0);
        return pens[index%pens.Length];
    }if(!customPens.TryGetValue(c,out var pen))customPens[c]=pen=Pen(Brush(c),1.55);return pen;}
    public static Brush Ink(MonitorItem item)=>InkPen(item).Brush;
    int PanelAt(double y)=>Math.Clamp((int)(y/Math.Max(1,(ActualHeight-24)/panels.Length)),0,panels.Length-1);
    (double Start,double Lo,double Span,bool Marker,bool Moved,MouseButton Button,bool FromBadge,double StartCursor)? drag;
    Point? rightPress;
    Rect badge1Rect=Rect.Empty,badge2Rect=Rect.Empty;
    double SpanPixels=>Math.Max(1,ActualWidth-Left-Right);
    public event Action? Changed;
    public event Action<int>? RulerRequested;
    public TrendPlot(){Focusable=true;ClipToBounds=true;Cursor=Cursors.Hand;dragScrolling.Tick+=(_,_)=>{if(panelDrag is not {} d)return;var y=Mouse.GetPosition(this).Y;if(Math.Abs(d.Start.Y-y)<SystemParameters.MinimumVerticalDragDistance)return;PanelDragTick?.Invoke();};}
    static Brush Brush(string value){var b=(SolidColorBrush)new BrushConverter().ConvertFromString(value)!;b.Freeze();return b;}
    static Pen Pen(Brush b,double width){var p=new Pen(b,width);p.Freeze();return p;}
    public void Set(DataView? data,TrendWindow? range,IEnumerable<MonitorPanel> groups,Func<MonitorItem,bool>? include=null){
        contentVersion++;chromeCache=null;axesCache=null;
        view=data;window=range;
        panels=groups.Select(g=>(g,g.Items.Where(i=>i.Shown && (include is null||include(i)) && data?.Blocks.Any(b=>b.Values.ContainsKey(i.Signal.Key))==true).ToArray())).Where(g=>g.Item2.Length>0).ToArray();
        InvalidateVisual();
    }
    FormattedText MakeText(string value,Brush ink,double size=12,Typeface? face=null)=>new(value,CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,face??Face,size,ink,VisualTreeHelper.GetDpi(this).PixelsPerDip);
    void PaintText(DrawingContext dc,string value,double x,double y,Brush ink,double size=12,bool mono=false)=>dc.DrawText(MakeText(value,ink,size,mono?Mono:Face),new(x,y));
    static string FormatAxis(double v){
        if(!double.IsFinite(v))return "";
        double abs=Math.Abs(v);
        if(abs<1e-12)return "0";
        if(abs>=1e9)return (v/1e9).ToString("G3",CultureInfo.InvariantCulture)+"G";
        if(abs>=1e6)return (v/1e6).ToString("G3",CultureInfo.InvariantCulture)+"M";
        if(abs>=1e4)return (v/1e3).ToString("G3",CultureInfo.InvariantCulture)+"k";
        return v.ToString("G4",CultureInfo.InvariantCulture);
    }
    double Pixel(double tick)=>Left+(tick-window!.Lo)/window.Span*SpanPixels;
    double Fraction(double px)=>Math.Clamp((px-Left)/SpanPixels,0,1);
    double At(double x)=>window!.Lo+Fraction(x)*window.Span;
    protected override void OnRender(DrawingContext dc) {
        base.OnRender(dc);dc.DrawRectangle(Brushes.Transparent,null,new Rect(RenderSize));
        if(view is null||window is null||ActualHeight<100)return;
        if(panels.Length==0){DrawRulers(dc,view,window);return;}
        var key=(contentVersion,window.Lo,window.Hi,RenderSize);
        if(axesCache is null||waveformKey!=key){
            RebuildFrame(view,window);
            waveformKey=key;
        }
        PaintCachedWaveforms(dc);
        DrawRulers(dc,view,window);
    }
    // Retained signature for DesktopChecks reflection tests.
    void DrawWaveforms(DrawingContext dc,DataView view,TrendWindow window){
        RebuildFrame(view,window);
        waveformKey=(contentVersion,window.Lo,window.Hi,RenderSize);
        PaintCachedWaveforms(dc);
    }
    void PaintCachedWaveforms(DrawingContext dc){
        if(chromeCache is not null)dc.DrawDrawing(chromeCache);
        for(int j=0;j<plotRects.Length;j++){
            var rect=plotRects[j];
            if(rect.Width>0&&rect.Height>0&&j<surfaces.Count){
                var bmp=surfaces[j].PrepareExisting();
                if(bmp is not null)dc.DrawImage(bmp,rect);
            }
        }
        if(axesCache is not null)dc.DrawDrawing(axesCache);
    }
    void RebuildChrome(double height,double dpi){
        var drawing=new DrawingGroup();
        using(var dc=drawing.Open()){
            for(int j=0;j<panels.Length;j++){
                var (panel,items)=panels[j];
                double y=j*height,top=y+38,bottom=y+height-10;
                if(bottom<=top)break;
                if(j>0)dc.DrawLine(DividerPen,new(6,y+1),new(ActualWidth-6,y+1));
                var heading=new FormattedText(panel.Name,CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,HeaderFace,13.5,Text,dpi){MaxTextWidth=Math.Max(1,ActualWidth*.34-18),MaxLineCount=1,Trimming=TextTrimming.CharacterEllipsis};
                dc.DrawText(heading,new(8,y+3));
                double legendX=Math.Min(heading.Width+24,ActualWidth*.36);
                int drawnLegends=0;
                int maxLegend=Math.Min(items.Length,8);
                for(int idx=0;idx<maxLegend;idx++){
                    var item=items[idx];
                    bool hasMore=idx<items.Length-1;
                    double reserve=hasMore?46:12;
                    double remaining=ActualWidth-legendX-reserve-18;
                    if(remaining<36)break;
                    var title=new FormattedText(item.Signal.DisplayLabel,CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,Mono,10.5,Muted,dpi){
                        MaxTextWidth=remaining,MaxLineCount=1,Trimming=TextTrimming.CharacterEllipsis
                    };
                    dc.DrawRoundedRectangle(InkPen(item).Brush,null,new Rect(legendX,y+10.5,11,3),1.5,1.5);
                    dc.DrawText(title,new(legendX+15,y+5.5));
                    legendX+=title.WidthIncludingTrailingWhitespace+28;
                    drawnLegends++;
                }
                if(drawnLegends<items.Length&&legendX<ActualWidth-32){
                    var moreText=MakeText($"+{items.Length-drawnLegends}",Muted,10,Mono);
                    double pillW=moreText.Width+10;
                    dc.DrawRoundedRectangle(PillBg,DividerPen,new Rect(legendX,y+4.5,pillW,15),7,7);
                    dc.DrawText(moreText,new(legendX+5,y+6));
                }
            }
        }
        drawing.Freeze();
        chromeCache=drawing;
        chromeKey=(contentVersion,RenderSize);
    }
    void RebuildFrame(DataView view,TrendWindow window){
        sliceBuffer.Clear();
        var blocks=view.Blocks;
        for(int i=0;i<blocks.Length;i++){
            var b=blocks[i];
            var (first,last)=view.Slice(b,window.Lo,window.Hi);
            if(first<=last)sliceBuffer.Add((b,first,last));
        }
        double height=(ActualHeight-24)/panels.Length;
        if(scales.Length!=panels.Length)scales=new (double,double,double,double)[panels.Length];
        if(plotRects.Length!=panels.Length)plotRects=new Rect[panels.Length];
        while(surfaces.Count<panels.Length)surfaces.Add(new WaveformSurface());

        var dpiInfo=VisualTreeHelper.GetDpi(this);
        double dpi=dpiInfo.PixelsPerDip;
        double scaleX=dpiInfo.DpiScaleX,scaleY=dpiInfo.DpiScaleY;

        if(chromeCache is null||chromeKey!=(contentVersion,RenderSize))RebuildChrome(height,dpi);

        var right=ActualWidth-Right;
        int ticks=Math.Clamp((int)(SpanPixels/122),1,5);
        int pw=Math.Max(1,(int)Math.Ceiling(SpanPixels*scaleX));

        var axes=new DrawingGroup();
        using(var dc=axes.Open()){
            for(int j=0;j<panels.Length;j++){
                var (_,items)=panels[j];
                double y=j*height,top=y+38,bottom=y+height-10;
                if(bottom<=top){plotRects[j]=Rect.Empty;continue;}

                double low=double.PositiveInfinity,high=double.NegativeInfinity;
                for(int ii=0;ii<items.Length;ii++){
                    string key=items[ii].Signal.Key;
                    for(int si=0;si<sliceBuffer.Count;si++){
                        var (b,first,last)=sliceBuffer[si];
                        if(!b.Values.ContainsKey(key))continue;
                        var (mn,mx)=Extrema(b,key,first,last);
                        if(mn<low)low=mn;
                        if(mx>high)high=mx;
                    }
                }
                if(!double.IsFinite(low))low=0;
                if(!double.IsFinite(high))high=1;
                if(low==high){double d=Math.Max(1,Math.Abs(low)*.04);low-=d;high+=d;}
                else{double pad=(high-low)*.07;low-=pad;high+=pad;}
                scales[j]=(top,bottom,low,high);

                double plotH=bottom-top;
                plotRects[j]=new Rect(Left,top,SpanPixels,plotH);
                int ph=Math.Max(1,(int)Math.Ceiling(plotH*scaleY));
                var surface=surfaces[j];
                surface.Prepare(pw,ph,scaleX,scaleY);
                surface.DrawDashedGrid(ticks,scaleX,scaleY);
                for(int ii=0;ii<items.Length;ii++){
                    var item=items[ii];
                    var brush=(SolidColorBrush)InkPen(item).Brush;
                    surface.DrawSeries(sliceBuffer,item.Signal.Key,window.Lo,window.Span,low,high,brush.Color,scaleX,scaleY);
                }
                surface.Commit();

                dc.DrawRoundedRectangle(null,FramePen,plotRects[j],3,3);
                for(int k=0;k<=3;k++){
                    double yy=top+k*plotH/3;
                    var label=new FormattedText(FormatAxis(high-(high-low)*k/3),CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,Mono,10.5,Muted,dpi);
                    dc.DrawText(label,new(Math.Max(2,Left-7-label.Width),yy-label.Height/2));
                }
                if(j==panels.Length-1){
                    double lastLabelEnd=double.NegativeInfinity;
                    for(int k=0;k<=ticks;k++){
                        double tick=window.Lo+window.Span*k/ticks,x=Pixel(tick);
                        var tx=MakeText(view.Time(tick),Muted,10.5,Mono);
                        double txX=k==0?Left:k==ticks?right-tx.Width:Math.Clamp(x-tx.Width/2,Left,Math.Max(Left,right-tx.Width));
                        if(k==ticks&&txX<lastLabelEnd+12)continue;
                        if(k<ticks&&txX<lastLabelEnd+12)continue;
                        dc.DrawText(tx,new(txX,ActualHeight-19));
                        lastLabelEnd=txX+tx.Width;
                    }
                }
            }
        }
        axes.Freeze();
        axesCache=axes;
    }
    void DrawRulers(DrawingContext dc,DataView data,TrendWindow window){
        badge1Rect=Rect.Empty;badge2Rect=Rect.Empty;
        bool overlapped=window.DualRulers&&window.PassiveCursor==window.Cursor;
        if(window.DualRulers&&!overlapped)Draw(window.PassiveCursor,3-window.ActiveRuler,false);
        Draw(window.Cursor,window.DualRulers?window.ActiveRuler:0,true,overlapped);
        void Draw(double position,int number,bool active,bool showPassiveBadge=false){
            if(!window.Contains(position))return;
            var pen=active?RulerPen:PassiveRulerPen;
            if(panels.Length>0)DrawRuler(dc,data,position,pen,active,number,showPassiveBadge?3-window.ActiveRuler:0);
            else{
                double x=Pixel(position);
                dc.DrawLine(pen,new(x,25),new(x,ActualHeight-28));
                DrawRulerBadge(dc,x,25,number,active,showPassiveBadge?3-window.ActiveRuler:0);
                if(active)PaintText(dc,data.Time(position),Math.Clamp(x-37,0,Math.Max(0,ActualWidth-80)),ActualHeight-21,Muted,11,true);
            }
        }
    }
    void DrawRuler(DrawingContext dc,DataView data,double position,Pen pen,bool active,int number,int pairedPassive=0){
        double x=Pixel(position);var hit=active?data.Find(position):null;
        if(scales.Length==0||scales[^1].Bottom<=scales[0].Top)return;
        // One stroke keeps both the solid line and dash phase continuous across panel gutters.
        dc.DrawLine(pen,new(x,scales[0].Top),new(x,scales[^1].Bottom));
        for(int j=0;j<scales.Length;j++){
            var (top,bottom,low,high)=scales[j];if(bottom<=top)continue;
            dc.PushClip(new RectangleGeometry(new Rect(Left-4,top-4,SpanPixels+8,bottom-top+8)));
            if(hit is not null)foreach(var item in panels[j].Items){
                double v=hit.Value(item.Signal);if(double.IsFinite(v))dc.DrawEllipse(Brushes.White,InkPen(item),new(x,bottom-(v-low)/(high-low)*(bottom-top)),3.3,3.3);
            }
            dc.Pop();
        }
        DrawRulerBadge(dc,x,scales[0].Top,number,active,pairedPassive);
    }
    void RecordBadge(int number,Rect rect){if(number==1)badge1Rect=rect;else if(number==2)badge2Rect=rect;}
    void DrawRulerBadge(DrawingContext dc,double x,double top,int number,bool active,int pairedPassive=0){
        const double w=19,h=15;
        double left=Math.Clamp(x-w/2,Left-4,Math.Max(Left-4,ActualWidth-w-4));
        double y=Math.Max(2,top-h-1);
        if(pairedPassive!=0){
            double sideLeft=left+w+2<=ActualWidth-4?left+w+2:Math.Max(Left-4,left-w-2);
            var sideRect=new Rect(sideLeft,y,w,h);
            RecordBadge(pairedPassive,sideRect);
            dc.DrawRoundedRectangle(Brushes.White,PassiveBadgePen,sideRect,3.5,3.5);
            var pt=MakeText(pairedPassive.ToString(CultureInfo.InvariantCulture),Passive,10.5,MonoSemi);
            dc.DrawText(pt,new(sideLeft+(w-pt.Width)/2,y+(h-pt.Height)/2));
        }
        var rect=new Rect(left,y,w,h);
        if(number!=0)RecordBadge(number,rect);
        dc.DrawRoundedRectangle(active?Teal:Brushes.White,active?null:PassiveBadgePen,rect,3.5,3.5);
        if(number!=0){
            var t=MakeText(number.ToString(CultureInfo.InvariantCulture),active?Brushes.White:Passive,10.5,MonoSemi);
            dc.DrawText(t,new(left+(w-t.Width)/2,y+(h-t.Height)/2));
        }
    }
    int BadgeAt(Point p){
        if(window is null||!window.DualRulers)return 0;
        int active=window.ActiveRuler,passive=3-active;
        Rect activeRect=active==1?badge1Rect:badge2Rect;
        Rect passiveRect=passive==1?badge1Rect:badge2Rect;
        if(!activeRect.IsEmpty&&activeRect.Contains(p))return active;
        if(!passiveRect.IsEmpty&&passiveRect.Contains(p))return passive;
        if(!passiveRect.IsEmpty&&Rect.Inflate(passiveRect,2,2).Contains(p))return passive;
        if(!activeRect.IsEmpty&&Rect.Inflate(activeRect,2,2).Contains(p))return active;
        return 0;
    }
    static (double Min,double Max) Extrema(DataBlock block,string key,int first,int last) {
        var (min,max)=block.Index[key].Value.Range(first,last);var a=block.Values[key];
        return min<0?(double.PositiveInfinity,double.NegativeInfinity):(a[min],a[max]);
    }
    void Refresh(){changeQueued=false;InvalidateVisual();Changed?.Invoke();}
    void RefreshCoalesced(){
        InvalidateVisual();
        if(changeQueued)return;
        changeQueued=true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render,new Action(()=>{
            if(!changeQueued)return;
            changeQueued=false;
            Changed?.Invoke();
        }));
    }
    void RequestRuler(int ruler){
        if(window is null||!window.DualRulers)return;
        RulerRequested?.Invoke(ruler);
        if(window.ActiveRuler!=ruler){window.SelectRuler(ruler);Refresh();}
    }
    protected override void OnMouseWheel(MouseWheelEventArgs e){if(window is null || drag!=null || panelDrag!=null || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))return;window.Zoom(Fraction(e.GetPosition(this).X),e.Delta>0?.68:1/.68);e.Handled=true;Refresh();}
    protected override void OnMouseDown(MouseButtonEventArgs e){
        base.OnMouseDown(e);
        if(e.ChangedButton!=MouseButton.Middle||window is null||drag!=null||panelDrag!=null)return;
        Focus();rightPress=null;
        var p=e.GetPosition(this);
        drag=(p.X,window.Lo,window.Span,false,false,MouseButton.Middle,false,window.Cursor);
        CaptureMouse();Cursor=Cursors.ScrollAll;e.Handled=true;
    }
    protected override void OnMouseUp(MouseButtonEventArgs e){
        base.OnMouseUp(e);
        if(e.ChangedButton!=MouseButton.Middle||window is null||drag is not {} d||d.Button!=MouseButton.Middle)return;
        drag=null;ReleaseMouseCapture();Cursor=Cursors.Hand;Refresh();e.Handled=true;
    }
    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e){
        base.OnMouseRightButtonDown(e);
        if(window is null||!window.DualRulers||drag!=null||panelDrag!=null)return;
        Focus();rightPress=e.GetPosition(this);e.Handled=true;
    }
    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e){
        base.OnMouseRightButtonUp(e);
        if(rightPress is not {} start){return;}
        rightPress=null;
        if(window is null||!window.DualRulers||drag!=null||panelDrag!=null)return;
        var p=e.GetPosition(this);
        if(Math.Abs(p.X-start.X)<=8&&Math.Abs(p.Y-start.Y)<=8)RequestRuler(window.ActiveRuler==1?2:1);
        e.Handled=true;
    }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e){
        if(!BeginLeftPress(e.GetPosition(this)))return;
        CaptureMouse();e.Handled=true;
    }
    bool BeginLeftPress(Point p){
        if(window is null||drag!=null||panelDrag!=null)return false;
        Focus();rightPress=null;
        int badge=BadgeAt(p);
        if(badge!=0){
            if(window.ActiveRuler!=badge)RequestRuler(badge);
            drag=(p.X,window.Lo,window.Span,true,false,MouseButton.Left,true,window.Cursor);
            Cursor=Cursors.SizeWE;
            return true;
        }
        if(PanelMoved is not null&&panels.Length>0&&p.X<Left&& p.Y-PanelAt(p.Y)*((ActualHeight-24)/panels.Length)<25){panelDrag=(panels[PanelAt(p.Y)].Panel,p);dragScrolling.Start();Cursor=Cursors.SizeNS;return true;}
        bool marker=p.Y<=38||(window.Contains(window.Cursor)&&Math.Abs(p.X-Pixel(window.Cursor))<=12);
        drag=(p.X,window.Lo,window.Span,marker,false,MouseButton.Left,false,window.Cursor);Cursor=marker?Cursors.SizeWE:Cursors.ScrollAll;
        if(marker){window.Move(At(p.X));Refresh();}
        return true;
    }
    protected override void OnMouseMove(MouseEventArgs e)=>ApplyDragMove(e.GetPosition(this).X);
    void ApplyDragMove(double x){
        if(window is null ||drag is not {} d)return;
        if(d.Marker){
            if(d.FromBadge){
                if(!d.Moved&&Math.Abs(d.Start-x)<=3)return;
                d.Moved=true;drag=d;
                double before=window.Cursor;
                window.Move(d.StartCursor+(x-d.Start)*d.Span/SpanPixels);
                if(window.Cursor==before)return;
                RefreshCoalesced();
            }else{
                double before=window.Cursor;
                window.Move(At(x));
                if(window.Cursor==before)return;
                RefreshCoalesced();
            }
        }else {
            if(d.Button==MouseButton.Middle||Math.Abs(d.Start-x)>3){d.Moved=true;drag=d;}
            if(!d.Moved)return;
            double before=window.Lo;
            window.Set(d.Lo+(d.Start-x)*d.Span/SpanPixels,d.Span);
            if(window.Lo==before)return;
            RefreshCoalesced();
        }
    }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e){
        if(EndLeftRelease(e.GetPosition(this))){ReleaseMouseCapture();e.Handled=true;}
    }
    bool EndLeftRelease(Point at){
        if(panelDrag is {} pd){panelDrag=null;dragScrolling.Stop();if(Math.Abs(at.Y-pd.Start.Y)>=SystemParameters.MinimumVerticalDragDistance&&panels.Length>0)PanelMoved?.Invoke(pd.Panel,panels[PanelAt(at.Y)].Panel);return true;}
        if(window is null||drag is not {} d||d.Button!=MouseButton.Left)return false;
        var x=at.X;
        if(d.FromBadge){
            if(d.Moved)window.Move(d.StartCursor+(x-d.Start)*d.Span/SpanPixels);
        }else if(d.Marker||(!d.Moved&&Math.Abs(d.Start-x)<=3&&x>=Left&&x<=ActualWidth-Right)){
            window.Move(At(x));
        }
        drag=null;Cursor=Cursors.Hand;Refresh();return true;
    }
    protected override void OnLostMouseCapture(MouseEventArgs e){drag=null;panelDrag=null;rightPress=null;dragScrolling.Stop();Cursor=Cursors.Hand;base.OnLostMouseCapture(e);}
    protected override void OnKeyDown(KeyEventArgs e){
        if(window is not null&&Keyboard.Modifiers==ModifierKeys.None){
            switch(e.Key){
                case Key.D1:case Key.NumPad1:case Key.D2:case Key.NumPad2:
                    if(!window.DualRulers)break;
                    int n=e.Key is Key.D1 or Key.NumPad1?1:2;RequestRuler(n);e.Handled=true;break;
                case Key.Home:window.Set(window.First,window.Last-window.First);Refresh();e.Handled=true;break;
                case Key.Left:case Key.Right:
                    window.Scroll(Math.Round(window.Cursor,MidpointRounding.AwayFromZero)+(e.Key==Key.Left?-1:1));Refresh();e.Handled=true;break;
            }
        }
        base.OnKeyDown(e);
    }
}
