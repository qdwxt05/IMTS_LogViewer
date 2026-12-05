using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Imts;
using Imts.Desktop;

static class Smoke {
    static int InstantRange(){
        var folder=Directory.CreateTempSubdirectory("imts-instant-range-");
        try {
            var epoch=new DateTime(2026,11,29,23,59,30);
            uint seconds=(uint)(epoch-DateTime.UnixEpoch).TotalSeconds;
            var bytes=new byte[7000*Layout.Size];
            for(int i=0;i<7000;i++){
                var row=bytes.AsSpan(i*Layout.Size,Layout.Size);
                BinaryPrimitives.WriteUInt32LittleEndian(row,seconds+(uint)(i/50));
                BinaryPrimitives.WriteUInt32LittleEndian(row[4..],(uint)(i%50*20));
                BinaryPrimitives.WriteInt32LittleEndian(row[8..],i+1);
            }
            File.WriteAllBytes(Path.Combine(folder.FullName,"rec_1.txt"),bytes);
            var data=DataView.Build(LogCatalog.Open(folder.FullName,20),null,[]);
            var viewport=new TrendWindow(data.Lo,data.Hi,data.Lo);
            var picker=new CalendarRangePicker();
            int applied=0;picker.RangeApplied+=()=>{applied++;picker.Sync(data,viewport);};
            picker.Sync(data,viewport);
            Check(picker.FindName("ApplyRange") is null,"explicit range button is removed");
            var start=(TimeWheelPicker)picker.FindName("StartTime"); var end=(TimeWheelPicker)picker.FindName("EndTime");
            var endDate=(DatePicker)picker.FindName("EndDate");
            var input=(TextBox)start.FindName("ClockText");
            void Click(Button button)=>button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            end.Text="23:59:39";
            endDate.SelectedDate=epoch.Date;
            Check(viewport.Lo==0&&viewport.Hi==499,"calendar selection takes effect immediately");
            int before=applied;
            input.Text="23:59:";
            Check(applied==before&&viewport.Hi==499,"incomplete clock leaves plot alone");
            input.Text="23:59:45";
            Check(applied==before+1&&viewport.Lo==750&&viewport.Hi==3799&&end.Text=="00:00:45"&&endDate.SelectedDate==epoch.AddDays(1).Date,"full typed clock applies and shifts end by one minute across midnight");
            input.Text="25:00:00";
            Check(applied==before+1&&viewport.Lo==750,"invalid clock does not change viewport");
            input.Text="23:59:45";
            before=applied;
            Click((Button)end.FindName("OpenButton"));
            var columns=(System.Windows.Controls.Primitives.UniformGrid)end.FindName("WheelColumns");
            Check(columns.Children.Count==3&&columns.Children.Cast<StackPanel>().All(c=>c.Children.Count==8),"three seven-position wheels");
            Click((Button)((StackPanel)columns.Children[2]).Children[5]);
            Check(applied==before&&end.Text=="00:00:45","unconfirmed wheel movement leaves plot alone");
            Click((Button)end.FindName("ConfirmTime"));
            Check(applied==before+1&&end.Text=="00:00:46"&&viewport.Hi==3849,"wheel confirmation immediately updates plot");
            viewport.Set(0,viewport.Last);picker.Sync(data,viewport);
            Check(start.Text=="23:59:30"&&end.Text=="00:01:49","viewport changes update both edits without committing them");
            viewport.Set(1500,viewport.Last-1500);picker.Sync(data,viewport);
            end.Text="00:01:20";
            input.Text="00:01:30";
            Check(viewport.Lo==6000&&viewport.Hi==data.Hi&&end.Text=="00:02:30","one-minute correction is retained even past the last sample");
            var dual=new TrendWindow(data.Lo,data.Hi,data.Lo,dualRulers:true);
            var plot=new TrendPlot();plot.Set(data,dual,[]);
            plot.Measure(new(600,180));plot.Arrange(new(0,0,600,180));
            var draws=typeof(TrendPlot).GetMethod("DrawRulers",BindingFlags.Instance|BindingFlags.NonPublic)!;
            (double X,bool Dashed)[] RulerLines(){
                var drawing=new DrawingGroup();
                using(var dc=drawing.Open())draws.Invoke(plot,[dc,data,dual]);
                return drawing.Children.OfType<GeometryDrawing>().Where(d=>d.Geometry is LineGeometry&&d.Pen is not null)
                    .Select(d=>(((LineGeometry)d.Geometry).StartPoint.X,d.Pen!.DashStyle.Dashes.Count>0)).ToArray();
            }
            var lines=RulerLines();
            Check(lines.Length==2&&lines[0].Dashed&&!lines[1].Dashed&&lines[0].X>lines[1].X,"passive is dashed and active is solid");
            dual.SelectRuler(2);
            var switched=RulerLines();
            Check(switched.Length==2&&switched[0]==(lines[1].X,true)&&switched[1]==(lines[0].X,false),"selection switches line styles without moving either ruler");
            using(var keySource=new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("IMTS ruler checks"){WindowStyle=0})){
                var keys=new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,keySource,0,System.Windows.Input.Key.Left){RoutedEvent=System.Windows.Input.Keyboard.KeyDownEvent};
                plot.RaiseEvent(keys);
                Check(keys.Handled&&dual.Cursor==data.Hi-1&&dual.PassiveCursor==data.Lo,"left key moves selected ruler only");
            }
            dual.Set(data.Hi-300,300);
            var visible=RulerLines();
            Check(visible.Length==2&&visible[0].Dashed&&!visible[1].Dashed&&dual.PassiveCursor==dual.Lo&&dual.Cursor==data.Hi-1,"left-overflow passive ruler docks to left viewport edge");
            dual.Set(data.Lo,300);
            var dockedRight=RulerLines();
            Check(dual.Cursor==dual.Hi&&dual.PassiveCursor==dual.Hi&&dockedRight.Length==1&&!dockedRight[0].Dashed,"both right-overflow rulers dock to right edge without duplicate line");
            var flags=BindingFlags.Instance|BindingFlags.NonPublic;
            var b1=(Rect)typeof(TrendPlot).GetField("badge1Rect",flags)!.GetValue(plot)!;
            var b2=(Rect)typeof(TrendPlot).GetField("badge2Rect",flags)!.GetValue(plot)!;
            Check(!b1.IsEmpty&&!b2.IsEmpty&&!b1.IntersectsWith(b2),"docked overlapping rulers expose separate clickable 1 and 2 badges");
            var beginLeft=typeof(TrendPlot).GetMethod("BeginLeftPress",flags)!;
            var dragMove=typeof(TrendPlot).GetMethod("ApplyDragMove",flags)!;
            var endLeft=typeof(TrendPlot).GetMethod("EndLeftRelease",flags)!;
            Point Center(Rect r)=>new(r.Left+r.Width/2,r.Top+r.Height/2);
            beginLeft.Invoke(plot,[Center(b1)]);endLeft.Invoke(plot,[Center(b1)]);
            Check(dual.ActiveRuler==1&&dual.Cursor==dual.Hi&&dual.PassiveCursor==dual.Hi,"clicking badge 1 switches active ruler without jumping position");
            RulerLines();
            b2=(Rect)typeof(TrendPlot).GetField("badge2Rect",flags)!.GetValue(plot)!;
            var c2=Center(b2);
            beginLeft.Invoke(plot,[c2]);dragMove.Invoke(plot,[c2.X-60]);endLeft.Invoke(plot,[new Point(c2.X-60,c2.Y)]);
            Check(dual.ActiveRuler==2&&dual.Cursor<dual.Hi&&dual.PassiveCursor==dual.Hi,"dragging badge 2 switches to ruler 2 and drags it smoothly while ruler 1 stays docked");
            dual.Set(dual.First,dual.Last-dual.First);dual.SelectRuler(1);dual.Move(dual.First);dual.SelectRuler(2);dual.Move(dual.Last);
            RulerLines();
            b1=(Rect)typeof(TrendPlot).GetField("badge1Rect",flags)!.GetValue(plot)!;
            beginLeft.Invoke(plot,[Center(b1)]);endLeft.Invoke(plot,[Center(b1)]);
            Check(dual.ActiveRuler==1&&dual.Cursor==dual.First&&dual.PassiveCursor==dual.Last,"clicking separated badge 1 switches control without moving either ruler");
            var sig=SignalDirectory.Resolve("entry0_nStep")!;
            var multi=DataView.Build(LogCatalog.Open(folder.FullName,20),null,[sig]);
            var panels=new[]{new MonitorPanel("上图"),new MonitorPanel("下图")};foreach(var panel in panels)panel.Add(sig);
            dual.Set(dual.First,dual.Last-dual.First);plot.Set(multi,dual,panels);
            var drawing=new DrawingGroup();using(var dc=drawing.Open())typeof(TrendPlot).GetMethod("DrawWaveforms",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(plot,[dc,multi,dual]);
            using(var dc=drawing.Open())draws.Invoke(plot,[dc,multi,dual]);
            var strokes=drawing.Children.OfType<GeometryDrawing>().Select(d=>d.Geometry).OfType<LineGeometry>().ToArray();
            Check(strokes.Length==2&&strokes.All(l=>l.StartPoint.Y<40&&l.EndPoint.Y>140),"each ruler is one stroke across both panels and their gutter");
            Console.WriteLine("PASS: solid/dashed switch, selected-only keyboard motion, and offscreen marker visibility");
            Console.WriteLine("PASS: immediate date, typed time, wheel confirmation, midnight correction, invalid input and viewport sync");
            return 0;
        } finally {folder.Delete(true);}
    }
    static int MonitorDragCheck(){
        var w=new MainWindow(null);
        try {
            var flags=BindingFlags.Instance|BindingFlags.NonPublic;
            var type=typeof(MainWindow);
            object Invoke(string name,params object?[] args)=>type.GetMethod(name,flags)!.Invoke(w,args)!;
            T Field<T>(string name)=>(T)type.GetField(name,flags)!.GetValue(w)!;
            var panels=Field<ObservableCollection<MonitorPanel>>("panels");
            var first=panels[0];var second=panels[1];
            var third=new MonitorPanel("Empty");panels.Add(third);
            foreach(var p in panels)foreach(var item in p.Items.ToArray())p.Remove(item);
            foreach(var key in new[]{"line0_pdo00","line0_pdo01","line0_pdo02"})first.Add(SignalDirectory.Resolve(key)!);
            second.Add(SignalDirectory.Resolve("line0_pdo00")!);
            second.Add(SignalDirectory.Resolve("line3_pdo00")!);
            Field<Dictionary<MonitorPanel,bool>>("expanded")[second]=false;
            Invoke("RebuildMonitor");w.Show();w.UpdateLayout();
            var scroll=(ScrollViewer)w.FindName("MonitorScroll");
            var stack=(StackPanel)w.FindName("MonitorList");
            var bar=(Border)w.FindName("MonitorInsertionLine");
            var firstItem=first.Items[0];var moved=first.Items[1];moved.SetColor("#123456");moved.Shown=false;
            object Drag(MonitorPanel p,MonitorItem? item)=>Activator.CreateInstance(type.GetNestedType("MonitorDrag",BindingFlags.NonPublic)!,p,item)!;
            Point Position(FrameworkElement element,double y)=>element.TranslatePoint(new Point(18,y),scroll);
            Expander Header(int index)=>(Expander)stack.Children[index];
            var duplicate=Invoke("FindMonitorDrop",Drag(first,firstItem),Position(Header(1),8));
            Check(duplicate is null,"duplicate destination does not get an insertion line");
            var list=Field<Dictionary<MonitorPanel,ListBox>>("memberLists")[first];
            var row=(ListBoxItem)list.Items[2];var drag=Drag(first,moved);
            var site=Invoke("FindMonitorDrop",drag,Position(row,row.ActualHeight*.8));
            Invoke("ShowMonitorInsertion",site);
            Check(bar.Visibility==Visibility.Visible&&bar.Height==4&&Canvas.GetLeft(bar)>8,"thick, indented variable insertion marker");
            Check((bool)Invoke("ApplyMonitorDrop",drag,site)&&first.Items[2]==moved,"row lower half inserts after target");
            w.UpdateLayout();
            site=Invoke("FindMonitorDrop",drag,Position(Header(1),8));
            Check((bool)Invoke("ApplyMonitorDrop",drag,site)&&second.Items.Last()==moved&&!moved.Shown&&moved.CustomColor=="#123456","collapsed destination appends with state intact");
            w.UpdateLayout();
            var transfer=Drag(second,moved);
            site=Invoke("FindMonitorDrop",transfer,Position(Header(2),8));
            Check((bool)Invoke("ApplyMonitorDrop",transfer,site)&&third.Items.Single()==moved,"empty destination accepts drop");
            var snapshot=Invoke("SetMonitorGroupsCollapsed");
            Check(stack.Children.OfType<Expander>().All(p=>!p.IsExpanded),"dragging a group temporarily collapses all groups");
            var groupDrag=Drag(first,null);
            site=Invoke("FindMonitorDrop",groupDrag,Position(Header(2),Header(2).ActualHeight*.8));
            Invoke("ShowMonitorInsertion",site);
            Check(bar.Visibility==Visibility.Visible&&Canvas.GetLeft(bar)==4,"group insertion line spans the list");
            Invoke("ShowMonitorInsertion",new object?[]{null});
            Invoke("RestoreMonitorGroups",snapshot);
            Check(Header(0).IsExpanded&&!Header(1).IsExpanded&&Header(2).IsExpanded&&bar.Visibility==Visibility.Collapsed,"cancel/end restores expansion and clears the marker");
            Check((bool)Invoke("ApplyMonitorDrop",groupDrag,site)&&panels.Last()==first&&Header(2).IsExpanded&&!Header(0).IsExpanded,"group boundary moves panel with its expansion state");
            var saved=System.Text.Json.JsonSerializer.SerializeToElement(Invoke("CaptureConfiguration")).GetProperty("Panels");
            var channel=saved[1].GetProperty("Channels")[0];
            Check(saved[2].GetProperty("Name").GetString()==first.Name&&!saved[0].GetProperty("Expanded").GetBoolean()&&
                channel.GetProperty("Key").GetString()==moved.Signal.Key&&channel.GetProperty("Color").GetString()=="#123456"&&!channel.GetProperty("Shown").GetBoolean(),"saved configuration captures new ownership, order and original state");
            Console.WriteLine("PASS: WPF monitor row and group drop targets, insertion markers, state and expansion restoration");return 0;
        } finally {w.Close();}
    }
    static void Check(bool condition,string item){if(!condition)throw new InvalidOperationException(item);}
    [STAThread] public static int Main(string[] args){
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app=new App();app.InitializeComponent();app.ShutdownMode=ShutdownMode.OnExplicitShutdown;
        if(args[0]=="--classified-workspace"){try{return ClassifiedWorkspace(args[1]);}finally{app.Shutdown();}}
        if(args[0]=="--v2-workspace"){try{return WorkspaceV2();}catch(Exception e){Console.Error.WriteLine(e);return 1;}finally{app.Shutdown();}}
        if(args[0]=="--inspection-perf"){try{return InspectionPerf(args[1]);}finally{app.Shutdown();}}
        if(args[0]=="--inspection-demo"){try{return InspectionDemo(args[1],args[2],args.Length>3?int.Parse(args[3]):1340);}finally{app.Shutdown();}}
        if(args[0]=="--mover-demo"){try{return MoverDemo(args[1],args[2],args[3],args.Length>4?args[4]:null);}finally{app.Shutdown();}}
        if(args[0]=="--update-demo"){try{return UpdateDemo(args[1],args.Length>2?args[2]:null);}finally{app.Shutdown();}}
        if(args[0]=="--ssh-workspace"){try{return SshWorkspace();}catch(Exception e){Console.Error.WriteLine(e);return 1;}finally{app.Shutdown();}}
        if(args[0]=="--layout-workspace"){try{return LayoutWorkspace(args.Length>1?args[1]:null);}catch(Exception e){Console.Error.WriteLine(e);return 1;}finally{app.Shutdown();}}
        if(args[0]=="--docs-preview"){try{return DocsPreview();}catch(Exception e){Console.Error.WriteLine(e);return 1;}finally{app.Shutdown();}}
        if(args[0]=="--docs-demo"){try{return DocsDemo(args[1],args[2],args[3],args.Length>4?args[4]:null);}catch(Exception e){Console.Error.WriteLine(e);return 1;}finally{app.Shutdown();}}
        if(args[0]=="--ssh-demo"){try{return SshDemo(args[1],args[2],args[3]);}finally{app.Shutdown();}}
        if(args[0]=="--perf"){try{return Perf(args[1]);}finally{app.Shutdown();}}
        if(args[0]=="--instant-range"){try{return InstantRange();}finally{app.Shutdown();}}
        if(args[0]=="--monitor-drag"){try{return MonitorDragCheck();}finally{app.Shutdown();}}
        if(args[0]=="--event-grid"){
            try {
                var probe=new MainWindow(null);
                Check(probe.FindName("EventList") is DataGrid{CanUserResizeColumns:true,IsReadOnly:true},"event list uses resizable DataGrid headers without WPF stream-backed cursors");
                probe.Show();probe.UpdateLayout();probe.Close();
                Console.WriteLine("PASS: event grid headers and main window layout");return 0;
            } finally {app.Shutdown();}
        }
        var testDir=Environment.GetEnvironmentVariable("IMTS_TEST_SCRATCH") is { Length:>0 } scratch
            ? Directory.CreateDirectory(Path.Combine(scratch,"imts-ui-test-"+Guid.NewGuid().ToString("N")))
            : Directory.CreateTempSubdirectory("imts-ui-test-");
        var config=Path.Combine(testDir.FullName,"display.json");
        var v103=Path.Combine(testDir.FullName,"v103.json");
        var mapped=Path.Combine(testDir.FullName,"rec_9999.txt");
        var window=new MainWindow(config);
        try {
            var load=typeof(MainWindow).GetMethod("Load",BindingFlags.Instance|BindingFlags.NonPublic)!;
            Wait((Task)load.Invoke(window,[args[0],null])!);
            var timeline=(CalendarRangePicker)window.FindName("TrendCalendarRange");
            var startDate=(DatePicker)timeline.FindName("StartDate"); var endDate=(DatePicker)timeline.FindName("EndDate");
            var startClock=(TimeWheelPicker)timeline.FindName("StartTime"); var endClock=(TimeWheelPicker)timeline.FindName("EndTime");
            var viewport=(TrendWindow)GetField("range"); var data=(DataView)GetField("view");
            void CheckTimeline(string item){
                var expected=data.VisibleCalendarRange(viewport.Lo,viewport.Hi)!.Value;
                Check(startDate.SelectedDate==expected.First.Date&&endDate.SelectedDate==expected.Last.Date&&
                    startClock.Text==expected.First.ToString("HH:mm:ss",System.Globalization.CultureInfo.InvariantCulture)&&
                    endClock.Text==expected.Last.ToString("HH:mm:ss",System.Globalization.CultureInfo.InvariantCulture),item);
            }
            CheckTimeline("default calendar range matches viewport");
            var ruler1=window.FindName("Ruler1Selector") as RadioButton;
            var ruler2=window.FindName("Ruler2Selector") as RadioButton;
            Check(ruler1 is {IsChecked:true}&&ruler2 is {IsChecked:false},"ruler column selectors default to ruler 1");
            Check(viewport.DualRulers&&viewport.ActiveRuler==1,"trend uses dual rulers");
            var startRuler=viewport.Cursor;
            ruler2!.IsChecked=true;
            Check(ruler1!.IsChecked==false&&viewport.ActiveRuler==2&&viewport.PassiveCursor==startRuler,"ruler column selects active position without moving either marker");
            ruler1.IsChecked=true;
            var initial=viewport.Span;
            viewport.Zoom(.5,.1);Method("RefreshDetails").Invoke(window,null);
            Check(viewport.Span<initial,"test zoom reduced span");CheckTimeline("zoom sync updates date/time inputs");
            Method("FullRange").Invoke(window,[window,new RoutedEventArgs()]);CheckTimeline("full range restores visible dates");
            var initialDirectory=(ListBox)window.FindName("DirectoryList");
            Check(initialDirectory.Items.Count>0&&initialDirectory.Items.Cast<object>().All(entry=>{
                var type=entry.GetType();var signal=(Signal)type.GetProperty("Signal")!.GetValue(entry)!;
                var caption=(string)type.GetProperty("Caption")!.GetValue(entry)!;
                return caption==signal.DisplayLabel||caption=="✓  "+signal.DisplayLabel;
            }),"manual variable directory uses original identifiers");
            var model=(ObservableCollection<MonitorPanel>)typeof(MainWindow).GetField("panels",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)!;
            Check(model[0].Items.Count>1&&model[1].Items.Count>0,"two seeded PDO groups");
            var picker=(ComboBox)window.FindName("PanelPicker");
            Check(window.FindName("GroupNav") is RadioButton,"independent grouped navigation exists");
            Check(picker.SelectedIndex==0&&picker.Items.Count==model.Count,"target picker contains only manual panels");
            Check(window.FindName("PageCaption") is null&&window.FindName("PlotScroll") is ScrollViewer,"all plots share one scrolling trend page");
            Check(window.FindName("AddCategoryButton") is Button whole && ((Panel)whole.Parent).Children.Count==3,"no PDO shortcut next to Add Category");
            picker.SelectedItem=model[0];
            var list=(StackPanel)window.FindName("MonitorList");
            var exp=(Expander)list.Children[0];var dock=(DockPanel)exp.Header;var group=(GroupCheckBox)dock.Children[0]; exp.IsExpanded=false;
            var provider=(IToggleProvider)new CheckBoxAutomationPeer(group).GetPattern(PatternInterface.Toggle)!;
            provider.Toggle();Check(group.IsChecked==false&&model[0].Items.All(x=>!x.Shown)&&model[1].Items.All(x=>x.Shown),"collapsed group clear; independent other group");
            model[0].Items[0].Shown=true;Check(group.IsChecked==null,"actual checkbox is indeterminate");
            provider.Toggle();Check(group.IsChecked==true&&model[0].Items.All(x=>x.Shown),"half selected becomes all checked");
            Check(window.FindName("EventList") is DataGrid{CanUserResizeColumns:true,IsReadOnly:true},"event list uses resizable DataGrid headers without WPF stream-backed cursors");
            var events=(DataGrid)window.FindName("EventList");
            Wait((Task)Method("QueryEvents").Invoke(window,null)!);
            Check(events.Items.Count==0,"PDO-only plot must not report jumps");
            int n=model[0].Items.Count; var add=typeof(MainWindow).GetMethod("Add",BindingFlags.Instance|BindingFlags.NonPublic)!;
            var extra=SignalDirectory.Resolve("entry0_nStep")!;
            Wait((Task)add.Invoke(window,new object[]{new[]{extra,extra}})!);Check(model[0].Items.Count==n+1&&model[0].Items.Last().Shown,"bulk add is visible and deduplicated");
            var source=(ComboBox)window.FindName("SourcePicker"); Check(source.Items.Count>1&&source.DisplayMemberPath=="Caption","file picker shows source captions");
            var dockToggle=(Button?)window.FindName("EventDockButton");Check(dockToggle?.Content as string=="移到右侧","event dock is a two-state button, initially below");
            var pane=(FrameworkElement)window.FindName("EventsPane");
            Wait((Task)Method("QueryEvents").Invoke(window,null)!);
            var result=events.ItemsSource;Check(events.Items.Count>0,"non-PDO jumps remain available");
            Check(events.Items.Cast<object>().All(hit=>(string?)hit.GetType().GetProperty("Name")?.GetValue(hit)==extra.DisplayLabel),"mixed lookup excludes PDO on both lines");
            var root=(FrameworkElement)window.Content;
            void ArrangeWindow(double width=1340){root.Measure(new Size(width,835));root.Arrange(new Rect(0,0,width,835));root.UpdateLayout();}
            var eventsToggle=(Button?)window.FindName("EventsToggleButton");
            Check(eventsToggle?.Content as string=="收起跳变","plot toolbar has a collapse button");
            var plot=(FrameworkElement)window.FindName("Plot");
            var rightPane=(ColumnDefinition)window.FindName("RightPane");
            var bottomPane=(RowDefinition)window.FindName("BottomPane");
            var rightSplitter=(GridSplitter)window.FindName("RightSplitter");
            var bottomSplitter=(GridSplitter)window.FindName("BottomSplitter");
            void CheckEventsCollapse(bool right){
                ArrangeWindow();
                var shown=new Size(plot.ActualWidth,plot.ActualHeight);
                eventsToggle!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                ArrangeWindow();
                Check(pane.Visibility==Visibility.Collapsed&&window.FindName("ExpandEventsButton") is Button{Visibility:Visibility.Visible}&&rightPane.ActualWidth==0&&bottomPane.ActualHeight==0&&rightSplitter.Visibility==Visibility.Collapsed&&bottomSplitter.Visibility==Visibility.Collapsed,"collapse hides panel, gaps and splitters");
                Check(right?plot.ActualWidth>shown.Width:plot.ActualHeight>shown.Height,"collapse increases plot area");
                if(right){ArrangeWindow(1210);Check(rightPane.ActualWidth==0,"resizing cannot reopen a collapsed right dock");ArrangeWindow();}
                ((Button)window.FindName("ExpandEventsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                ArrangeWindow();
                Check(pane.Visibility==Visibility.Visible&&eventsToggle.Content as string=="收起跳变"&&Grid.GetColumn(pane)==(right?2:0)&&Grid.GetRow(pane)==(right?0:2)&&ReferenceEquals(events.ItemsSource,result)&&Math.Abs((right?plot.ActualWidth-shown.Width:plot.ActualHeight-shown.Height))<.01,"expand restores dock, size and results");
            }
            bottomPane.Height=new(148);
            CheckEventsCollapse(false);
            dockToggle!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Check(dockToggle.Content as string=="移到下侧"&&Grid.GetColumn(pane)==2&&Grid.GetRow(pane)==0&&ReferenceEquals(events.ItemsSource,result),"one click docks right without clearing results");
            rightPane.Width=new(283);
            CheckEventsCollapse(true);
            dockToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Check(dockToggle.Content as string=="移到右侧"&&Grid.GetColumn(pane)==0&&Grid.GetRow(pane)==2&&ReferenceEquals(events.ItemsSource,result),"second click docks below without clearing results");
            var values=(Dictionary<MonitorItem,(TextBlock First,TextBlock Second)>)GetField("valueCells");
            var real=model[0].Items[0]; var cells=values[real]; var before=cells.First.Text;var secondBefore=cells.Second.Text;
            string ExpectedRuler(double pos)=>data.Find(pos)?.Value(real.Signal) is double value&&double.IsFinite(value)?value.ToString("R",System.Globalization.CultureInfo.InvariantCulture):"—";
            Check(before==ExpectedRuler(viewport.Cursor)&&secondBefore==ExpectedRuler(viewport.PassiveCursor),"ruler columns show their own raw values");
            ruler2.IsChecked=true;
            Check(cells.First.Text==before&&cells.Second.Text==secondBefore,"switching selection does not swap displayed columns");
            ruler1.IsChecked=true;
            Check(before!="—","real ruler value on variable row");real.Shown=false;
            Check(cells.First.Text==before&&cells.Second.Text==secondBefore&&model[1].Items.All(x=>x.Shown),"hidden values remain and other panel unchanged");
            model[0].SetAll(false);model[1].SetAll(false);
            Check(cells.First.Text==before&&cells.Second.Text==secondBefore,"readout still present even when no curve is visible");
            model[0].SetAll(true);model[1].SetAll(true);real.Shown=false;
            var categories=(ComboBox)window.FindName("CategoryPicker");categories.SelectedItem="线体0";
            var directory=(ListBox)window.FindName("DirectoryList");
            var getSignals=Method("DirectorySignals");
            var all=(Signal[])getSignals.Invoke(window,["category"])!;
            Check(all.Length>4,"fixture has a real PDO bank");
            directory.SelectedItems.Add(directory.Items[1]);directory.SelectedItems.Add(directory.Items[3]);
            Check(((Signal[])getSignals.Invoke(window,["selected"])!).Length==2,"multiple selected results independent of category size");
            var search=(TextBox)window.FindName("SearchBox");search.Text=real.Signal.Key;
            var page=(Signal[])getSignals.Invoke(window,["page"])!;
            Check(page.Length==1&&((Signal[])getSignals.Invoke(window,["category"])!).Length==all.Length,"page obeys filter; whole category ignores filter");
            var target=(ComboBox)window.FindName("PanelPicker");target.SelectedItem=model[1];
            int originalSecond=model[1].Items.Count;
            Wait((Task)add.Invoke(window,new object[]{all})!);
            Check(model[1].Items.Count==originalSecond+all.Length&&model[0].Items.Contains(real),"whole category adds to target only");
            target.SelectedItem=model[0];
            Wait((Task)add.Invoke(window,new object[]{page})!);
            Check(model[0].Items.Count==n+1&&!real.Shown,"current page deduplicates and leaves hidden state alone");
            var memberLists=(Dictionary<MonitorPanel,ListBox>)GetField("memberLists");
            memberLists[model[0]].SelectedItems.Add(memberLists[model[0]].Items[0]);
            Method("RemoveSelected").Invoke(window,[model[0]]);
            Check(!model[0].Items.Contains(real)&&model[1].Items.Any(i=>i.Signal.Key==real.Signal.Key),"delete affects selected target only");
            Check(((DataGrid)window.FindName("Segments")).Items.Count>1,"overview populated from sample");
            Check(window.Icon is not null,"WPF window icon embedded");
            var status=(TextBlock)window.FindName("Status");
            Check(((DockPanel)status.Parent).Children.OfType<TextBlock>().All(t=>t==status||t==window.FindName("PathHint")),"status bar has no permanent gesture instructions");
            Check(!((TextBlock)window.FindName("OverviewSummary")).Text.Contains("双击"),"overview summary only shows data");
            dockToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var directoryRow=(RowDefinition)window.FindName("DirectoryRow");
            var monitorRow=(RowDefinition)window.FindName("MonitorRow");
            directoryRow.Height=new(3,GridUnitType.Star);
            monitorRow.Height=new(2,GridUnitType.Star);
            var directoryToggle=(Button?)window.FindName("DirectoryToggleButton");
            Check(directoryToggle?.Content as string=="收起 ⌃","variable directory toggle is visible and starts expanded");
            var directoryBody=(FrameworkElement)window.FindName("DirectoryBody");
            var directorySplitter=(GridSplitter)window.FindName("DirectorySplitter");
            ArrangeWindow();
            var expandedMonitorHeight=monitorRow.ActualHeight;
            directoryToggle!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ArrangeWindow();
            Check(directoryToggle.Content as string=="展开 ⌄"&&directoryBody.Visibility==Visibility.Collapsed&&directorySplitter.Visibility==Visibility.Collapsed&&directoryRow.ActualHeight==0&&monitorRow.ActualHeight>expandedMonitorHeight,"collapse gives directory space to the monitor");
            rightPane.Width=new(283);
            eventsToggle!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ArrangeWindow();
            Method("SaveConfiguration").Invoke(window,null);
            var reopened=new MainWindow(config);
            try{
                Check(((Button)reopened.FindName("EventDockButton")).Content as string=="移到下侧"&&Grid.GetColumn((FrameworkElement)reopened.FindName("EventsPane"))==2,"dock setting loaded after restart");
                Check(((ColumnDefinition)reopened.FindName("RightPane")).Width.Value==283,"saving while collapsed preserves the expanded dock size");
                Check(Math.Abs(((RowDefinition)reopened.FindName("DirectoryRow")).Height.Value-.6)<1e-6,"variable splitter ratio persists");
                var reopenedPanels=(ObservableCollection<MonitorPanel>)Field("panels").GetValue(reopened)!;
                Check(((ComboBox)reopened.FindName("PanelPicker")).SelectedItem==reopenedPanels[0],"manual target persists by panel, not combo index");
                Check(reopenedPanels[0].Items.All(i=>i.Signal.Key!=real.Signal.Key)&&reopenedPanels[1].Items.Any(i=>i.Signal.Key==real.Signal.Key),"deleted membership persists separately");
            }finally{reopened.Close();}
            var currentSearch=search.Text;
            eventsToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            directoryToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ArrangeWindow();
            Check(directoryToggle.Content as string=="收起 ⌃"&&directoryBody.Visibility==Visibility.Visible&&directorySplitter.Visibility==Visibility.Visible&&Math.Abs(monitorRow.ActualHeight-expandedMonitorHeight)<1e-6&&search.Text==currentSearch,"expand restores split and search");
            var legacy=Path.GetFullPath(Path.Combine("发布","V2.0.0","IMTS_配置备份_卷绕预热入口PDO.json"));
            if(File.Exists(legacy)){
                var imported=new MainWindow(legacy);
                try{var importedPanels=(ObservableCollection<MonitorPanel>)Field("panels").GetValue(imported)!;
                    Check(importedPanels.Count==6&&importedPanels[1].Items[0].Signal.Key=="line0_pdo00"&&importedPanels[1].Items[0].CustomColor=="#0565be","legacy JSON maps PDO, groups, and colors");
                }finally{Field("configReady").SetValue(imported,false);imported.Close();}
            }
            File.WriteAllText(v103,"""
                {"version":2,"panels":[{"name":"线体 1","expanded":false,"channels":[{"key":"line0_pdo00","shown":false}]},
                {"name":"自定义","expanded":true,"channels":[{"key":"entry0_nStep","shown":true,"color":"#123456"}]}],
                "target":1,"pageSize":6,"eventsRight":false,"sidebarWidth":363,"directoryRatio":0.45,"rightSize":320,"bottomSize":164,"seeded":true,"autoGroup":true}
                """);
            var migrated=new MainWindow(v103);
            try{
                var migratedPanels=(ObservableCollection<MonitorPanel>)Field("panels").GetValue(migrated)!;
                Check(migratedPanels[0].Group=="线体0"&&migratedPanels[0].Name=="线体0"&&!migratedPanels[0].Items[0].Shown&&migratedPanels[1].Group is null&&
                    migratedPanels[1].Items[0].Signal.Key=="entry0_nStep"&&migratedPanels[1].Items[0].CustomColor=="#123456",
                    "older config does not move or reveal existing channels");
            }finally{migrated.Close();}
            object GetField(string name)=>Field(name).GetValue(window)!;
            var scanned=(Signal[])GetField("directory");
            var missingId=Enumerable.Range(1,128).First(id=>!scanned.Any(s=>s.DeviceId==id&&SignalDirectory.IsLineMoverCategory(s.Category)));
            var absent=SignalDirectory.Resolve($"mover/{missingId}/nCuPos")!;
            Check(model[0].Add(absent),"add a configured device address with no current sample");
            var stateBefore=model.Select(p=>p.Items.Select(i=>(i.Signal.Key,i.Shown)).ToArray()).ToArray();
            var groupNav=(RadioButton)window.FindName("GroupNav");
            groupNav.IsChecked=true;
            var groupPicker=(ComboBox)window.FindName("InspectionPicker");
            var groupList=(DataGrid)window.FindName("InspectionList");
            var charts=(ComboBox)window.FindName("InspectionChartPicker");
            void Choose(string category){groupPicker.SelectedItem=category;Wait((Task)Method("LoadInspection").Invoke(window,null)!);}
            object Prop(object row,string name)=>row.GetType().GetProperty(name)!.GetValue(row)!;
            bool Shown(object row)=>(bool)Prop(row,"Shown");
            string Key(object row)=>(string)Prop(row,"Key");
            string State(object row)=>(string)Prop(row,"State");
            Check(((FrameworkElement)window.FindName("TrendPage")).Visibility==Visibility.Collapsed&&
                ((FrameworkElement)window.FindName("GroupPage")).Visibility==Visibility.Visible,"inspection is a separate page");
            foreach(string line in new[]{"线体0","线体1"}){
                Choose(line);
                Check(charts.Items.Count==1&&groupList.Items.Count==31&&groupList.Items.Cast<object>().Single(Shown) is {} shown&&Key(shown).EndsWith("pdo00"),"each line offers a single variable table with one PDO selected by default");
                Check(groupList.Items.Cast<object>().All(r=>(string)Prop(r,"Label")==Key(r)),"grouped PDO shows complete original identifiers");
                Check(groupList.Items.Cast<object>().All(r=>State(r) is "有数据" or "全零"),"unchecked PDO still reports sample state");
            }
            var groupedTimeline=(CalendarRangePicker)window.FindName("InspectionCalendarRange");
            var groupedStart=(DatePicker)groupedTimeline.FindName("StartDate");
            Check(groupedTimeline.IsEnabled&&groupedStart.SelectedDate.HasValue,"calendar range is available on grouped trends");
            var groupedRange=(TrendWindow)GetField("inspectionRange");
            groupedRange.Zoom(.75,.08);Method("RefreshInspectionValues").Invoke(window,null);
            var groupData=(DataView)GetField("inspectionView");
            var groupBounds=groupData.VisibleCalendarRange(groupedRange.Lo,groupedRange.Hi)!.Value;
            Check(groupedStart.SelectedDate==groupBounds.First.Date&&((TimeWheelPicker)groupedTimeline.FindName("StartTime")).Text==groupBounds.First.ToString("HH:mm:ss",System.Globalization.CultureInfo.InvariantCulture),"grouped timeline follows its own viewport");
            void CheckDefaultId(){
                Check(charts.Items.Count==1&&((FrameworkElement)window.FindName("InspectionDeviceRow")).Visibility==Visibility.Collapsed&&((FrameworkElement)window.FindName("InspectionMoverBar")).Visibility==Visibility.Visible&&groupList.Items.Groups is not null&&groupList.Items.Groups.Count>=1,"device category uses one combined chart with collapsible observed ID groups");
                var groups=(Array)GetField("inspectionMoverGroups");var firstGroup=groups.GetValue(0)!;var firstId=(short)Prop(firstGroup,"Id");Check((bool)Prop(firstGroup,"IsExpanded")&&groups.Cast<object>().Skip(1).All(g=>!(bool)Prop(g,"IsExpanded"))&&groupList.Items.Cast<object>().Where(r=>(short)Prop(Prop(r,"MoverGroup"),"Id")==firstId).All(Shown)&&groupList.Items.Cast<object>().Where(r=>(short)Prop(Prop(r,"MoverGroup"),"Id")!=firstId).All(r=>!Shown(r)),"first device group starts expanded and checked while others start collapsed and unchecked");
            }
            Choose("入口");
            Check(groupList.Items.Cast<object>().Any(r=>((string)Prop(r,"Label")).StartsWith("nStep")),"entry step retains original identifier");
            CheckDefaultId();
            Check(groupList.Items.Cast<object>().Any(r=>State(r)=="全零"),"zero-only raw field is not missing");
            var first=groupList.Items[0];var dataState=State(first);
            first.GetType().GetProperty("Shown")!.SetValue(first,false);
            Check(groupList.Items.Contains(first)&&State(first)==dataState&&!Shown(first),"unchecked row remains visible with its existing data state");
            ArrangeWindow();
            var check=(GroupCheckBox)window.FindName("InspectionAll");
            var toggleHeader=(IToggleProvider)new CheckBoxAutomationPeer(check).GetPattern(PatternInterface.Toggle)!;
            Check(check.IsChecked is null,"partially checked table header is indeterminate");
            toggleHeader.Toggle();
            Check(check.IsChecked==true&&Shown(first),"subgroup header selects all on partial state");
            toggleHeader.Toggle();
            Check(check.IsChecked==false&&!Shown(first),"subgroup header clears entire group");
            Check(!groupPicker.Items.Cast<string>().Contains("动子")&&groupPicker.Items.Cast<string>().Contains("线体0-动子数据")&&groupPicker.Items.Cast<string>().Contains("线体1-动子数据"),"movers are grouped by line instead of a standalone mover class");
            bool testedLineMover=false;
            foreach(string lineMoverCat in new[]{"线体0-动子数据","线体1-动子数据"}){
                Choose(lineMoverCat);
                if(charts.Items.Count==0)continue;
                testedLineMover=true;
                Check(charts.Items.Count==1&&((FrameworkElement)window.FindName("InspectionDeviceRow")).Visibility==Visibility.Collapsed,"line mover category uses one combined chart without device sub-dropdown");
                Check(((FrameworkElement)window.FindName("InspectionMoverBar")).Visibility==Visibility.Visible,"line mover category displays fold and batch selection bar");
                Check(groupList.Items.Groups is not null&&groupList.Items.Groups.Count>=1,"line movers are grouped into collapsible mover ID sections");
                Check(charts.Items.Cast<InspectionGroup>().All(c=>c.Signals.All(s=>s.Key!=absent.Key)),"configured absent IDs do not create phantom device classes");
                var shownDefaults=groupList.Items.Cast<object>().Where(Shown).ToArray();
                Check(shownDefaults.Length==1&&((string)Prop(shownDefaults[0],"Label"))=="nCuPos","first mover nCuPos is checked by default");
                ((Button)window.FindName("InspectionSelectAllMoversButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(groupList.Items.Cast<object>().All(Shown),"select-all button plots every mover on the selected line together");
                ((Button)window.FindName("InspectionClearMoversButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(groupList.Items.Cast<object>().All(r=>!Shown(r)),"clear button unchecks all line movers");
                var batchPicker=(ComboBox)window.FindName("InspectionBatchFieldPicker");
                batchPicker.SelectedItem="nCuVelocity";
                Check(batchPicker.SelectedIndex==0&&groupList.Items.Cast<object>().Where(Shown).All(r=>(string)Prop(r,"Label")=="nCuVelocity")&&groupList.Items.Cast<object>().Count(Shown)==groupList.Items.Groups!.Count,"batch field picker selects one field across all movers on the line");
            }
            Check(testedLineMover,"real log verified at least one line mover category");
            // Verified above per line mover category.
            string[] allCategories=groupPicker.Items.Cast<string>().ToArray();
            var scan=(SignalScan)GetField("directoryScan");
            var raw=allCategories.SelectMany(category=>SignalDirectory.Inspect(scan,[],category)).SelectMany(section=>section.Signals).Where(s=>s.DeviceId is null).Select(s=>s.Key).ToArray();
            Check(raw.Length==raw.Distinct().Count()&&raw.All(k=>k.StartsWith("sys_")||k.StartsWith("comm_")||k.Contains("_pdo")||k.EndsWith("_count")),"only unique line, system and communication variables are exposed as raw");
            Choose("出口");CheckDefaultId();
            Choose("工位");
            CheckDefaultId();
            Choose("入口");
            Check(!Shown(groupList.Items.Cast<object>().Single(r=>Key(r)==Key(first))),"manual checkbox remains independent across class switches");
            Check(model.Select((p,i)=>p.Items.Select(v=>(v.Signal.Key,v.Shown)).SequenceEqual(stateBefore[i])).All(x=>x),"inspection never changes manual plots");
            ((RadioButton)window.FindName("TrendNav")).IsChecked=true;
            if(args.Length>2){
                Wait((Task)Method("QueryEvents").Invoke(window,null)!);
                ArrangeWindow();SaveRender(args[2],1340);
                if(args.Length>3){ArrangeWindow(980);SaveRender(args[3],980);}
            }
            void SaveRender(string filePath,int pixels){
                var image=new RenderTargetBitmap(pixels,835,96,96,PixelFormats.Pbgra32);image.Render(root);
                var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(image));using var output=File.Create(filePath);encoder.Save(output);
            }
            if(args.Length>1){
                groupNav.IsChecked=true;Choose("入口");
                ArrangeWindow();
                var bmp=new RenderTargetBitmap(1340,835,96,96,PixelFormats.Pbgra32);bmp.Render(root);
                var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bmp));using var file=File.Create(args[1]);png.Save(file);
            }
            var current=(LogCatalog)GetField("catalog");
            var snapshotPath=current.Pieces.FirstOrDefault(p=>p.Valid&&p.Snapshot)?.Path;
            if(File.Exists(snapshotPath)){
                groupNav.IsChecked=true;
                Wait((Task)load.Invoke(window,[snapshotPath,null])!);
                Choose("线体0");
                Check(Field("inspectionView").GetValue(window) is DataView{Snapshot:true} groupView&&groupView.Hi==0&&groupList.Items.Count==31&&charts.Items.Count==1,
                    "snapshot refresh replaces previous continuous data and still lists every PDO channel");
                Console.WriteLine("PASS: snapshot source refresh and all PDO channels");
            }
            VerifyIoIdentity(mapped);
            Console.WriteLine("PASS: real-log WPF, independent grouped inspection and sample states, unchecked ruler values, tri-state group, add scopes, duplicate rejection, cross-panel delete, non-PDO jump lookup, event docking, collapsible events and directory, compact overview, legacy/restart config, icon.");return 0;
        } finally {window.Close();app.Shutdown();if(File.Exists(config))File.Delete(config);if(File.Exists(v103))File.Delete(v103);if(File.Exists(mapped))File.Delete(mapped);Directory.Delete(testDir.FullName); }
    }
    static int ClassifiedWorkspace(string path){
        var w=new MainWindow(null);
        try {
            T Named<T>(string name) where T:class => (T)w.FindName(name);
            Wait((Task)Method("Load").Invoke(w,[path,null])!);
            var source=Named<ComboBox>("SourcePicker");
            source.SelectedItem=source.Items.Cast<object>().Single(o=>((string)o.GetType().GetProperty("Caption")!.GetValue(o)!).StartsWith("连续段 R0002"));
            var stop=System.Diagnostics.Stopwatch.StartNew();
            while((bool)Field("busy").GetValue(w)!&&stop.Elapsed<TimeSpan.FromSeconds(60)){
                w.Dispatcher.Invoke(()=>{},DispatcherPriority.Background);Thread.Sleep(10);
            }
            var data=(DataView)Field("view").GetValue(w)!;
            Check(data.Blocks.Sum(b=>b.Piece.Count)==7500&&data.Blocks.All(b=>b.Piece.Group=="R0002"),"source selector isolates real second continuous segment");
            Named<RadioButton>("GroupNav").IsChecked=true;
            var kind=Named<ComboBox>("InspectionPicker");var charts=Named<ComboBox>("InspectionChartPicker");var list=Named<DataGrid>("InspectionList");
            void Choose(string name){kind.SelectedItem=name;Wait((Task)Method("LoadInspection").Invoke(w,null)!);}
            Choose("线体1");
            var lineView=(DataView)Field("inspectionView").GetValue(w)!;
            string Key(object row)=>(string)row.GetType().GetProperty("Key")!.GetValue(row)!;
            var pdo=list.Items.Cast<object>().Where(r=>Key(r).StartsWith("line3_pdo",StringComparison.Ordinal)).ToArray();
            Check(charts.Items.Count==1&&pdo.Length==30,"one chart/table offers all PDOs on line 1");
            var panel=(MonitorPanel)Field("inspectionPanel").GetValue(w)!;
            foreach(var row in pdo.TakeLast(2))row.GetType().GetProperty("Shown")!.SetValue(row,true);
            Check(panel.Items.Where(x=>x.Shown).Select(x=>x.Signal.Key).ToHashSet().IsSupersetOf(new[]{"line3_pdo28","line3_pdo29"}),"multiple PDO variables can be plotted together");
            Choose("入口");
            Check(charts.Items.Count==1&&Named<FrameworkElement>("InspectionDeviceRow").Visibility==Visibility.Collapsed,"entry uses one combined grouped chart");
            Check(list.Items.Groups is not null&&list.Items.Groups.Count==2&&charts.Items.Cast<InspectionGroup>().Single().Signals.Select(s=>s.DeviceId).Distinct().SequenceEqual(new short?[]{0,1}),"only observed entry IDs appear as groups");
            Check(list.Items.Cast<object>().Count(r=>Key(r).StartsWith("entry/0/",StringComparison.Ordinal)&&(string)r.GetType().GetProperty("Label")!.GetValue(r)! == "nStep")==1,"mirrored step shown once under original name");
            Choose("线体1");
            Check(ReferenceEquals(lineView,Field("inspectionView").GetValue(w)),"revisiting the line reuses its decoded samples and indexes");
            source.SelectedIndex=0;
            stop.Restart();
            while((bool)Field("busy").GetValue(w)!&&stop.Elapsed<TimeSpan.FromSeconds(60)){
                w.Dispatcher.Invoke(()=>{},DispatcherPriority.Background);Thread.Sleep(10);
            }
            Choose("线体1");
            Check(Field("inspectionView").GetValue(w) is DataView all&&!ReferenceEquals(lineView,all)&&all.Blocks.Sum(b=>b.Piece.Count)>7500,
                "changing the source invalidates cached decoded data");
            Console.WriteLine("PASS: continuous source, line PDO table, multi-select, deduplicated IDs and source-scoped reuse");return 0;
        } finally {w.Close();}
    }
    static int WorkspaceV2(){
        var folder=Directory.CreateTempSubdirectory("imts-v2-");
        var w=new MainWindow(null);
        try {
            ComboBox Picker(string name)=>(ComboBox)w.FindName(name);
            var configButton=w.FindName("ConfigButton") as Button;
            Check(configButton?.ContextMenu?.Items.Count==2,"single configuration menu retains backup and restore");
            Check(w.FindName("UpdateButton") is Button&&w.FindName("UpdateBadgeDot") is System.Windows.Shapes.Ellipse{Visibility:Visibility.Collapsed}&&w.FindName("UpdateButtonText") is TextBlock{Text:"检查更新"},"update button defaults to quiet idle state");
            var fakeUpdate=new UpdateInfo("2.0.8","2.0.9",true,"CS_V2.0.9","IMTS_LogViewer.zip",70_100_000,new string('a',64),"## V2.0.9\n- 测试更新","https://github.com/qdwxt05/IMTS_LogViewer/releases/download/CS_V2.0.9/IMTS_LogViewer.zip","https://gh.dpik.top","gh.dpik.top","https://github.com/qdwxt05/IMTS_LogViewer/releases/tag/CS_V2.0.9");
            Method("ApplyUpdateHint").Invoke(w,[fakeUpdate]);
            Check(((System.Windows.Shapes.Ellipse)w.FindName("UpdateBadgeDot")).Visibility==Visibility.Visible&&((TextBlock)w.FindName("UpdateButtonText")).Text=="新版本 V2.0.9","silent update hit shows subtle badge on update button");
            Method("ApplyUpdateHint").Invoke(w,[fakeUpdate with{HasUpdate=false}]);
            Check(((System.Windows.Shapes.Ellipse)w.FindName("UpdateBadgeDot")).Visibility==Visibility.Collapsed&&((TextBlock)w.FindName("UpdateButtonText")).Text=="检查更新","up-to-date result clears update badge");
            Check(w.FindName("SearchShortcutHint") is TextBlock{Text:"Ctrl+F"},"search shows keyboard hint");
            Check(w.FindName("ChartCard") is Border,"time controls and plot share a card");
            var chart=Picker("InspectionChartPicker");
            Check(chart!=null,"group workspace has a device / PDO chart picker");
            var path=Path.Combine(folder.FullName,"rec_1.txt"); VerifyIoIdentity(path);
            Wait((Task)Method("Load").Invoke(w,[path,(int?)4])!);
            void Ready()=>Wait((Task)Method("LoadInspection").Invoke(w,null)!);
            var g=(RadioButton)w.FindName("GroupNav");g.IsChecked=true;
            Picker("InspectionPicker").SelectedItem="入口"; Ready();
            var list=(DataGrid)w.FindName("InspectionList");
            Check(chart!.Items.Count==1&&((FrameworkElement)w.FindName("InspectionDeviceRow")).Visibility==Visibility.Collapsed&&((FrameworkElement)w.FindName("InspectionMoverBar")).Visibility==Visibility.Visible&&(string)((Button)w.FindName("InspectionSelectAllMoversButton")).Content=="全选全部入口"&&list.Items.Groups is not null&&list.Items.Groups.Count==3,"entry category folds into 3 observed ID groups without secondary dropdown");
            var entryGroups=((Array)Field("inspectionMoverGroups").GetValue(w)!).Cast<object>().ToArray();Check(entryGroups.Select(x=>(string)x.GetType().GetProperty("Title")!.GetValue(x)!).SequenceEqual(new[]{"入口 0","入口 2","入口 7"})&&(bool)entryGroups[0].GetType().GetProperty("IsExpanded")!.GetValue(entryGroups[0])!&&!(bool)entryGroups[1].GetType().GetProperty("IsExpanded")!.GetValue(entryGroups[1])!,"entry group headers start with first expanded and rest collapsed");
            Check(w.FindName("InspectionRuler1") is RadioButton{IsChecked:true},"first ruler visibly selected by default");
            var otherWindow=new MainWindow(null);otherWindow.Close();
            Check(w.FindName("InspectionRuler1") is RadioButton{IsChecked:true}&&w.FindName("Ruler1Selector") is RadioButton{IsChecked:true}&&g.IsChecked==true,"another window cannot clear page or ruler selectors");
            Check(list.Items.Cast<object>().Where(r=>((string)r.GetType().GetProperty("Key")!.GetValue(r)!).StartsWith("entry/0/")).All(r=>(bool)r.GetType().GetProperty("Shown")!.GetValue(r)!)&&list.Items.Cast<object>().Where(r=>!((string)r.GetType().GetProperty("Key")!.GetValue(r)!).StartsWith("entry/0/")).All(r=>!(bool)r.GetType().GetProperty("Shown")!.GetValue(r)!),"first entry fully checked by default and others unchecked");((Button)w.FindName("InspectionClearMoversButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));var entryBatch=Picker("InspectionBatchFieldPicker");entryBatch.SelectedItem="nStep";Check(entryBatch.SelectedIndex==0&&list.Items.Cast<object>().Where(r=>(bool)r.GetType().GetProperty("Shown")!.GetValue(r)!).Select(r=>(string)r.GetType().GetProperty("Key")!.GetValue(r)!).Order().SequenceEqual(new[]{"entry/0/nStep","entry/2/slot0/nStep","entry/2/slot1/nStep","entry/7/nStep"}),"batch field picker selects nStep across all observed entries including duplicate slots");((Button)w.FindName("InspectionClearMoversButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Method("ToggleInspectionMoverGroup").Invoke(w,[new FrameworkElement{Tag=entryGroups[1]},new RoutedEventArgs()]);Check(list.Items.Cast<object>().Where(r=>(bool)r.GetType().GetProperty("Shown")!.GetValue(r)!).All(r=>((string)r.GetType().GetProperty("Key")!.GetValue(r)!).StartsWith("entry/2/")),"toggling entry 2 group selects only entry 2");
            var row=list.Items.Cast<object>().Single(r=>(string?)r.GetType().GetProperty("Key")!.GetValue(r)=="entry/2/slot1/nStep");
            Check((string?)row.GetType().GetProperty("Value1")?.GetValue(row)=="200"&&(string?)row.GetType().GetProperty("Value2")?.GetValue(row)=="220","both rulers read raw duplicate-slot samples");
            ((RadioButton)w.FindName("InspectionRuler2")).IsChecked=true;
            var range=(TrendWindow)Field("inspectionRange").GetValue(w)!;
            Check(range.DualRulers&&range.ActiveRuler==2,"group ruler 2 selected");
            range.Move(1); Picker("InspectionPicker").SelectedItem="工位"; Ready(); Check(chart!.Items.Count==1&&((FrameworkElement)w.FindName("InspectionDeviceRow")).Visibility==Visibility.Collapsed&&list.Items.Groups!.Count==2&&(string)((Button)w.FindName("InspectionSelectAllMoversButton")).Content=="全选全部工位","station category uses collapsible station ID groups"); Picker("InspectionPicker").SelectedItem="出口"; Ready(); Check(chart!.Items.Count==1&&((FrameworkElement)w.FindName("InspectionDeviceRow")).Visibility==Visibility.Collapsed&&list.Items.Groups!.Count==2&&(string)((Button)w.FindName("InspectionSelectAllMoversButton")).Content=="全选全部出口","exit category uses collapsible exit ID groups");
            Check(ReferenceEquals(range,Field("inspectionRange").GetValue(w))&&range.Cursor==1,"switching devices keeps the viewport and rulers");
            Picker("InspectionPicker").SelectedItem="入口"; Ready(); range.Move(0);
            var events=(DataGrid)w.FindName("EventList");
            Wait((Task)Method("QueryEvents").Invoke(w,null)!);
            Check(events.Items.Count>0&&events.Items.Cast<object>().All(x=>((string)x.GetType().GetProperty("Name")!.GetValue(x)!).StartsWith("入口2 · ")),"jump lookup uses only visible signals from the current device chart");
            var root=(FrameworkElement)w.Content;root.Measure(new(1340,835));root.Arrange(new(0,0,1340,835));root.UpdateLayout();
            var candidate=events.Items.Cast<object>().First(x=>Convert.ToDouble(x.GetType().GetProperty("X")!.GetValue(x))!=range.Cursor);
            var gridRow=(DataGridRow)events.ItemContainerGenerator.ContainerFromItem(candidate);
            var jump=new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice,0,System.Windows.Input.MouseButton.Left){RoutedEvent=Control.MouseDoubleClickEvent,Source=gridRow};
            double fixedRuler=range.PassiveCursor;
            Method("JumpEvent").Invoke(w,[events,jump]);
            Check(range.Cursor==Convert.ToDouble(candidate.GetType().GetProperty("X")!.GetValue(candidate))&&range.PassiveCursor==fixedRuler,"jump moves only the selected inspection ruler");
            using(var keys=new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("IMTS device plot keys"){WindowStyle=0})){
                var plot=(TrendPlot)w.FindName("InspectionPlot");
                void Key(System.Windows.Input.Key key)=>plot.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,keys,0,key){RoutedEvent=System.Windows.Input.Keyboard.KeyDownEvent});
                Key(System.Windows.Input.Key.D1);Check(range.ActiveRuler==1,"digit shortcut selects first inspection ruler");
                double r1Pos=range.Cursor,r2Pos=range.PassiveCursor;
                void RightClick(){
                    plot.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice,0,System.Windows.Input.MouseButton.Right){RoutedEvent=UIElement.MouseRightButtonDownEvent});
                    plot.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice,0,System.Windows.Input.MouseButton.Right){RoutedEvent=UIElement.MouseRightButtonUpEvent});
                }
                RightClick();Check(range.ActiveRuler==2&&((RadioButton)w.FindName("InspectionRuler2")).IsChecked==true&&range.Cursor==r2Pos&&range.PassiveCursor==r1Pos,"right-click switches ruler 1 to 2 without moving markers");
                RightClick();Check(range.ActiveRuler==1&&((RadioButton)w.FindName("InspectionRuler1")).IsChecked==true&&range.Cursor==r1Pos&&range.PassiveCursor==r2Pos,"second right-click switches ruler 2 back to 1");
                range.Set(range.First+1,1.5);range.Move(range.Lo+range.Span*.5);
                double loBefore=range.Lo,cursorBefore=range.Cursor;
                plot.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice,0,System.Windows.Input.MouseButton.Middle){RoutedEvent=UIElement.MouseDownEvent});
                var dragField=typeof(TrendPlot).GetField("drag",BindingFlags.Instance|BindingFlags.NonPublic)!;
                var dragValue=dragField.GetValue(plot)!;
                var dragStart=(double)dragValue.GetType().GetField("Item1")!.GetValue(dragValue)!;
                var applyMove=typeof(TrendPlot).GetMethod("ApplyDragMove",BindingFlags.Instance|BindingFlags.NonPublic)!;
                applyMove.Invoke(plot,[dragStart-40d]);
                Check(range.Lo>loBefore,"middle-button drag left pans viewport right");
                applyMove.Invoke(plot,[dragStart+40d]);
                Check(range.Lo<loBefore,"middle-button drag right pans viewport left");
                plot.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice,0,System.Windows.Input.MouseButton.Middle){RoutedEvent=UIElement.MouseUpEvent});
                Check(dragField.GetValue(plot) is null&&range.Cursor==cursorBefore,"middle-button release ends pan without moving in-range active ruler");
                // Render once to populate badge hit rects, then click badge 2 to switch MainWindow selector.
                var bRender=new RenderTargetBitmap(800,300,96,96,PixelFormats.Pbgra32);bRender.Render(plot);
                var pf=BindingFlags.Instance|BindingFlags.NonPublic;
                var pb2=(Rect)typeof(TrendPlot).GetField("badge2Rect",pf)!.GetValue(plot)!;
                Check(!pb2.IsEmpty,"inspection plot exposes badge 2 rect");
                var pCenter=new Point(pb2.Left+pb2.Width/2,pb2.Top+pb2.Height/2);
                typeof(TrendPlot).GetMethod("BeginLeftPress",pf)!.Invoke(plot,[pCenter]);
                typeof(TrendPlot).GetMethod("EndLeftRelease",pf)!.Invoke(plot,[pCenter]);
                Check(range.ActiveRuler==2&&((RadioButton)w.FindName("InspectionRuler2")).IsChecked==true,"clicking badge 2 syncs inspection ruler radio button");
                range.Zoom(.5,.5);Key(System.Windows.Input.Key.Home);Check(range.Lo==range.First&&range.Hi==range.Last,"Home restores bounds");
                var pinBtn=(System.Windows.Controls.Primitives.ToggleButton)w.FindName("PinRulersButton");
                Check(pinBtn.IsChecked!=true&&!range.PinRulers,"pin rulers defaults to off");
                range.SelectRuler(1);range.Move(range.First);range.SelectRuler(2);range.Move(range.Last);
                range.Set(range.First+.5,1.5); // docks ruler 1 to Lo, ruler 2 to Hi
                pinBtn.IsChecked=true;
                Check(range.PinRulers,"toolbar toggle enables ruler pinning on active viewport");
                Key(System.Windows.Input.Key.Home);
                Check(range.Lo==range.First&&range.Hi==range.Last&&range.PassiveCursor==range.First&&range.Cursor==range.Last,"zooming out with pin enabled keeps rulers docked on both edges");
                pinBtn.IsChecked=false;
                Check(!range.PinRulers,"toggling off disables ruler pinning");
            }
            Picker("InspectionPicker").SelectedItem="线体1";Ready();
            Check(chart!.Items.Count==1&&list.Items.Count==31&&list.Items.Cast<object>().Any(r=>(string?)r.GetType().GetProperty("Key")!.GetValue(r)=="line3_pdo29"),"PDO table includes the last channel");
            Check(events.Items.Count==0,"switching charts clears old jumps");
            Wait((Task)Method("QueryEvents").Invoke(w,null)!);Check(events.Items.Count==0,"PDO-only inspection has no digital jumps");
            var collapse=(Button)w.FindName("EventsToggleButton");var dock=(Button)w.FindName("EventDockButton");var find=(Button)w.FindName("FindEventsButton");
            Check(collapse.Parent==dock.Parent&&dock.Parent==find.Parent,"all jump actions share a toolbar");
            collapse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(w.FindName("ExpandEventsButton") is Button{Visibility:Visibility.Visible},"visible reopen action after collapse");
            ((RadioButton)w.FindName("OverviewNav")).IsChecked=true;((RadioButton)w.FindName("TrendNav")).IsChecked=true;
            // Verify TrendPage directory groups line movers into collapsible mover ID sections and adds entire line movers at once.
            var dirCat=Picker("CategoryPicker");
            var dirList=(ListBox)w.FindName("DirectoryList");
            var addCatBtn=(Button)w.FindName("AddCategoryButton");
            var dirFoldBtn=(Button)w.FindName("DirectoryFoldButton");
            dirCat.SelectedItem="线体0-动子数据";
            Check(dirList.Items.Groups is not null&&dirList.Items.Groups.Count==2&&dirFoldBtn.Visibility==Visibility.Visible,"trend directory folds line 0 movers by mover ID");
            Check((string)addCatBtn.Content=="添加全线动子","add category button reflects adding all movers on the line");
            var dirGroups=(Array)Field("directoryMoverGroups").GetValue(w)!;
            var g0=dirGroups.GetValue(0)!;var g1=dirGroups.GetValue(1)!;
            Check((bool)g0.GetType().GetProperty("IsExpanded")!.GetValue(g0)!&&!(bool)g1.GetType().GetProperty("IsExpanded")!.GetValue(g1)!,"first mover expanded by default, others collapsed");
            dirFoldBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check((bool)g1.GetType().GetProperty("IsExpanded")!.GetValue(g1)!,"fold button expands all mover groups");
            dirFoldBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(!(bool)g0.GetType().GetProperty("IsExpanded")!.GetValue(g0)!,"second fold click collapses all mover groups");
            var panelsCollection=(ObservableCollection<MonitorPanel>)Field("panels").GetValue(w)!;
            var targetPanel=panelsCollection[0];
            int beforeCount=targetPanel.Items.Count;
            Wait((Task)Method("Add").Invoke(w,new object[]{Method("DirectorySignals").Invoke(w,new object[]{"category"})!})!);
            Check(targetPanel.Items.Count==beforeCount+18&&targetPanel.Items.Any(i=>i.Signal.Key=="line0_mover/1/nCuPos")&&targetPanel.Items.Any(i=>i.Signal.Key=="line0_mover/3/nCuPos"),"adding entire line-mover category adds all movers on that line even when collapsed");
            dirCat.SelectedItem="入口";
            Check(dirList.Items.Groups is not null&&dirList.Items.Groups.Count==3&&dirFoldBtn.Visibility==Visibility.Visible&&(string)addCatBtn.Content=="添加全部入口","trend directory folds entry category by observed entry ID");
            Check(dirList.Items.Cast<object>().Any(x=>(string)x.GetType().GetProperty("Caption")!.GetValue(x)! == "nStep · 槽1"),"folded entry directory keeps slot hint on conflicting fields");
            dirCat.SelectedItem="工位";
            Check(dirList.Items.Groups is not null&&dirList.Items.Groups.Count==2&&dirFoldBtn.Visibility==Visibility.Visible&&(string)addCatBtn.Content=="添加全部工位","trend directory folds station category by observed station ID");
            dirCat.SelectedItem="出口";
            Check(dirList.Items.Groups is not null&&dirList.Items.Groups.Count==2&&dirFoldBtn.Visibility==Visibility.Visible&&(string)addCatBtn.Content=="添加全部出口","trend directory folds exit category by observed exit ID");
            g.IsChecked=true;Ready();
            Check(list.Items.Count==31&&chart.SelectedIndex==0,"rapid navigation keeps the selected chart");
            Console.WriteLine("PASS: device charts, line PDO table, independent dual readings, event toolbar and page switching");return 0;
        } finally {w.Close();folder.Delete(true);}
    }
    static void VerifyIoIdentity(string path){
        var raw=new byte[4*Layout.Size];
        for(int i=0;i<4;i++){
            var row=raw.AsSpan(i*Layout.Size,Layout.Size);
            BinaryPrimitives.WriteUInt32LittleEndian(row,1_750_000_000);
            BinaryPrimitives.WriteUInt32LittleEndian(row[4..],(uint)(4*i));
            BinaryPrimitives.WriteInt32LittleEndian(row[8..],1+i);
        }
        void Set(int row,string field,short value){
            int offset=Layout.Fields.Single(f=>f.Name==field).Offset;
            BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(row*Layout.Size+offset),value);
        }
        Set(0,"entry0_nImportID",2);Set(0,"entry0_nStep",10);
        Set(0,"entry1_nImportID",2);Set(0,"entry1_nStep",200);
        Set(1,"entry0_nImportID",7);Set(1,"entry0_nStep",30);Set(1,"entry1_nImportID",2);Set(1,"entry1_nStep",210);
        Set(2,"entry0_nStep",15); // Active ID 0; the final all-zero slot is not ID 0.
        Set(3,"entry1_nImportID",2);Set(3,"entry1_nStep",220);
        Set(0,"exit0_nStep",4);Set(1,"exit0_nExportID",9);Set(1,"exit0_nStep",6);
        void SetInt(int row,string field,int value){int offset=Layout.Fields.Single(f=>f.Name==field).Offset;BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(row*Layout.Size+offset),value);}
        Set(0,"line0_mover0_nMoverId",1);SetInt(0,"line0_mover0_nCuPos",1100);
        Set(0,"line0_mover1_nMoverId",3);SetInt(0,"line0_mover1_nCuPos",3100);
        Set(1,"line0_mover0_nMoverId",1);SetInt(1,"line0_mover0_nCuPos",1200);
        Set(0,"line3_mover0_nMoverId",2);SetInt(0,"line3_mover0_nCuPos",2100);
        Set(1,"line3_mover1_nMoverId",3);SetInt(1,"line3_mover1_nCuPos",9300);
        Set(0,"line0_station0_nStationID",1);Set(0,"line0_station0_nStep",11);
        Set(1,"line3_station0_nStationID",5);Set(1,"line3_station0_nStep",55);
        File.WriteAllBytes(path,raw);
        var catalog=LogCatalog.Open(path,4);var scan=SignalDirectory.Scan(catalog,null);
        var entry=SignalDirectory.Inspect(scan,[],"入口");var exit=SignalDirectory.Inspect(scan,[],"出口");var station=SignalDirectory.Inspect(scan,[],"工位");
        var lm0=SignalDirectory.Inspect(scan,[],"线体0-动子数据");var lm1=SignalDirectory.Inspect(scan,[],"线体1-动子数据");
        Check(lm0.Length==1&&lm0[0].Signals.Select(s=>s.DeviceId).Distinct().SequenceEqual(new short?[]{1,3}),"line 0 mover chart isolates line 0 movers");
        Check(lm1.Length==1&&lm1[0].Signals.Select(s=>s.DeviceId).Distinct().SequenceEqual(new short?[]{2,3}),"line 1 mover chart isolates line 1 movers");
        Check(entry.Length==1&&entry[0].Signals.Select(s=>s.DeviceId).Distinct().SequenceEqual(new short?[]{0,2,7})&&exit.Length==1&&exit[0].Signals.Select(s=>s.DeviceId).Distinct().SequenceEqual(new short?[]{0,9})&&station.Length==1&&station[0].Signals.Select(s=>s.DeviceId).Distinct().SequenceEqual(new short?[]{1,5}),"entry, exit and station charts combine only observed IDs");
        var view=DataView.Build(catalog,null,entry.Concat(exit).Concat(station).Concat(lm0).Concat(lm1).SelectMany(g=>g.Signals).Append(SignalDirectory.Resolve("entry0_nStep")!).Append(SignalDirectory.Resolve("mover/3/nCuPos")!));
        var values=view.Blocks.Single().Values;
        double gap=double.NaN;
        Check(values["entry/2/slot0/nStep"].SequenceEqual(new[]{10d,gap,gap,gap}),"changing entry IDs are masked at sample time");
        Check(values["entry/2/slot1/nStep"].SequenceEqual(new[]{200d,210d,gap,220d}),"duplicate ID keeps independent slots");
        Check(values["entry/7/nStep"].SequenceEqual(new[]{gap,30d,gap,gap}),"new ID uses only its own sample");
        Check(values["entry/0/nStep"].SequenceEqual(new[]{gap,gap,15d,gap})&&values["exit/0/nStep"].SequenceEqual(new[]{4d,gap,gap,gap}),"active ID 0 is not conflated with an empty slot");
        Check(values["entry0_nStep"].SequenceEqual(new[]{10d,30d,15d,0d}),"raw slot trace remains unfiltered");
        Check(values["line0_mover/3/nCuPos"].SequenceEqual(new[]{3100d,gap,gap,gap}),"line 0 mover 3 reads only line 0 slots");
        Check(values["line1_mover/3/nCuPos"].SequenceEqual(new[]{gap,9300d,gap,gap}),"line 1 mover 3 reads only line 3 slots");
        Check(values["mover/3/nCuPos"].SequenceEqual(new[]{3100d,9300d,gap,gap}),"legacy cross-line mover key remains readable");
        Console.WriteLine("PASS: device ID slot scoping, duplicate IDs, active zero, and preserved raw data");
    }
    static int InspectionPerf(string path){
        var w=new MainWindow(null);
        try{
            var watch=System.Diagnostics.Stopwatch.StartNew();
            Wait((Task)Method("Load").Invoke(w,[path,null])!);
            Console.WriteLine($"Open: {watch.Elapsed.TotalSeconds:F2}s");
            var nav=(RadioButton)w.FindName("GroupNav");var picker=(ComboBox)w.FindName("InspectionPicker");
            DataView Time(string category,string name){
                watch.Restart();nav.IsChecked=true;picker.SelectedItem=category;
                Wait((Task)Method("LoadInspection").Invoke(w,null)!);
                var data=(DataView)Field("inspectionView").GetValue(w)!;
                Check(data.Blocks.Length>0,"bench loaded samples");
                Console.WriteLine($"{name}: {watch.Elapsed.TotalMilliseconds:F1}ms");return data;
            }
            var first=Time("线体0","Line 0 first");Time("线体1","Line 1 first");
            var again=Time("线体0","Line 0 return");Time("线体1","Line 1 return");
            Console.WriteLine($"Reused decoded view: {ReferenceEquals(first,again)}");return 0;
        }finally{w.Close();}
    }
    static int UpdateDemo(string outputPng,string? downloadPng=null){
        var owner=new MainWindow(null);
        try{
            var dlgType=typeof(MainWindow).Assembly.GetType("Imts.Desktop.UpdateDialog")!;
            var info=new UpdateInfo("2.0.8","2.0.9",true,"CS_V2.0.9","IMTS_LogViewer.zip",70_120_000,new string('a',64),
                "## V2.0.9（2026-12-05）｜更新示例\n\n- 支持从 GitHub Latest Release 检查更新。\n- 直连不可用或持续低速时自动切换 4 个加速站，也可手动一键切线。\n- 下载完成后强制校验 SHA-256，一键覆盖重启并保留 IMTS_显示配置.json。",
                "https://github.com/qdwxt05/IMTS_LogViewer/releases/download/CS_V2.0.9/IMTS_LogViewer.zip","https://gh.dpik.top","gh.dpik.top","https://github.com/qdwxt05/IMTS_LogViewer/releases/tag/CS_V2.0.9");
            void RenderDialog(Window dlg,string outPath){
                var root=(FrameworkElement)dlg.Content;
                root.Measure(new Size(492,600));
                int h=(int)Math.Ceiling(root.DesiredSize.Height);
                root.Arrange(new Rect(0,0,492,h));root.UpdateLayout();
                var bmp=new RenderTargetBitmap(492,h,96,96,PixelFormats.Pbgra32);bmp.Render(root);
                var bg=new DrawingVisual();using(var dc=bg.RenderOpen()){var b=new Rect(0,0,492,h);dc.DrawRectangle(dlg.Background,null,b);dc.DrawImage(bmp,b);}
                var flat=new RenderTargetBitmap(492,h,96,96,PixelFormats.Pbgra32);flat.Render(bg);
                var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(flat));using var f=File.Create(outPath);enc.Save(f);
                Console.WriteLine($"PASS: rendered update dialog {outPath} ({492}x{h})");
            }
            var dlg=(Window)Activator.CreateInstance(dlgType,owner,"2.0.8",info,null,null,null)!;
            RenderDialog(dlg,outputPng);
            if(!string.IsNullOrWhiteSpace(downloadPng)){
                var preview=dlgType.GetMethod("PreviewDownloading",BindingFlags.Instance|BindingFlags.NonPublic)!;
                preview.Invoke(dlg,["IMTS_LogViewer.zip",new UpdateDownloadProgress(38_500_000,70_120_000,6_800_000,"gh.dpik.top","downloading",2,5,"直连 GitHub 速度过慢（38 KB/s），已自动切换下一线路")]);
                RenderDialog(dlg,downloadPng);
            }
            return 0;
        }finally{owner.Close();}
    }
    static int SshWorkspace(){
        var dir=Directory.CreateTempSubdirectory("imts-ssh-ui-");
        var cfgPath=Path.Combine(dir.FullName,"display.json");
        var logsRoot=Path.Combine(dir.FullName,"Logs");
        var batchA=Directory.CreateDirectory(Path.Combine(logsRoot,"2026-12-05_05-40-12_配对超声波")).FullName;
        var batchB=Directory.CreateDirectory(Path.Combine(logsRoot,"2026-12-03_22-51-47_超声波转接片")).FullName;
        var w=new MainWindow(cfgPath);
        try{
            VerifyIoIdentity(Path.Combine(batchA,"rec_1.txt"));
            File.Copy(Path.Combine(batchA,"rec_1.txt"),Path.Combine(batchA,"log_1.txt"));
            File.Copy(Path.Combine(batchA,"rec_1.txt"),Path.Combine(batchB,"rec_2.txt"));
            File.Copy(Path.Combine(batchA,"rec_1.txt"),Path.Combine(logsRoot,"log_4.txt"));
            Directory.CreateDirectory(Path.Combine(logsRoot,".ssh-pins"));

            var sshNav=(RadioButton)w.FindName("SshNav");
            var sshPage=(FrameworkElement)w.FindName("SshPage");
            var analysis=(FrameworkElement)w.FindName("AnalysisPage");
            var overview=(FrameworkElement)w.FindName("OverviewPage");
            var addr=(TextBox)w.FindName("SshAddressBox");
            var remote=(TextBox)w.FindName("SshRemoteBox");
            var localBox=(TextBox)w.FindName("SshLocalBox");
            var pwd=(PasswordBox)w.FindName("SshPasswordBox");
            var threads=(ComboBox)w.FindName("SshThreadsPicker");
            var localGrid=(DataGrid)w.FindName("SshLocalGrid");
            var filter=(TextBox)w.FindName("SshLocalFilterBox");

            Check(addr.Text=="sinsegye@192.168.250.150:2224"&&remote.Text=="/opt/SinsegyeRTE/PlcLogic/Log/"&&(int)threads.SelectedItem==4,"SSH defaults match Python downloader");
            Check(Path.GetFileName((string)Method("GetActiveLogsDirectory").Invoke(w,null)!)=="Logs"&&Path.GetFileName((string)Method("GetOpenLogsInitialDirectory").Invoke(w,null)!)=="Logs","default open & download directory targets Logs folder");

            sshNav.IsChecked=true;
            Check(sshPage.Visibility==Visibility.Visible&&analysis.Visibility==Visibility.Collapsed&&overview.Visibility==Visibility.Collapsed,"SSH tab switches cleanly to dedicated page");

            localBox.Text=logsRoot;
            Method("SshConfigInputChanged").Invoke(w,[localBox,new RoutedEventArgs()]);
            Check((string)Method("GetOpenLogsInitialDirectory").Invoke(w,null)! == logsRoot,"open dialogs follow updated active Logs directory");
            Wait((Task)Method("RefreshLocalLogsAsync").Invoke(w,null)!);
            Check(localGrid.Items.Count==3,"Logs browser lists 2 batch folders and 1 standalone log while hiding .ssh-pins");

            // Expand first folder and verify its 2 children appear.
            var firstFolder=localGrid.Items.Cast<object>().Single(x=>(string)x.GetType().GetProperty("FullPath")!.GetValue(x)! == batchA);
            Method("ToggleLocalFolderRow").Invoke(w,[new FrameworkElement{Tag=firstFolder},new RoutedEventArgs()]);
            Check(localGrid.Items.Count==5,"expanding batchA reveals rec_1.txt and log_1.txt children");

            // Filter matches standalone log_4.txt
            filter.Text="log_4";
            Check(localGrid.Items.Count==1&&(string)localGrid.Items[0].GetType().GetProperty("Name")!.GetValue(localGrid.Items[0])! == "log_4.txt","local Logs filter narrows rows immediately");
            filter.Text="";

            // Quick open batch folder loads it and switches back to TrendNav
            var targetFolder=localGrid.Items.Cast<object>().First(x=>(string)x.GetType().GetProperty("FullPath")!.GetValue(x)! == batchA);
            Wait((Task)Method("OpenLocalLogRowAsync").Invoke(w,[targetFolder])!);
            Check(((RadioButton)w.FindName("TrendNav")).IsChecked==true&&sshPage.Visibility==Visibility.Collapsed&&Field("catalog").GetValue(w) is LogCatalog,"quick open loads selected Logs folder and switches to Trend page");

            // Save config persists SSH address/remote/local/threads without persisting password
            pwd.Password="top-secret-password";
            addr.Text="admin@10.0.0.5:22";
            threads.SelectedItem=6;
            Method("SaveConfiguration").Invoke(w,null);
            string savedJson=File.ReadAllText(cfgPath);
            Check(savedJson.Contains("admin@10.0.0.5:22")&&!savedJson.Contains("top-secret-password"),"config persists SSH settings without password");

            var reopened=new MainWindow(cfgPath);
            try{
                Check(((TextBox)reopened.FindName("SshAddressBox")).Text=="admin@10.0.0.5:22"&&
                      ((TextBox)reopened.FindName("SshLocalBox")).Text==logsRoot&&
                      (int)((ComboBox)reopened.FindName("SshThreadsPicker")).SelectedItem==6,"reopened window restores SSH settings");
            }finally{reopened.Close();}

            Console.WriteLine("PASS: SSH tab defaults, Logs open directory, expandable local Logs browser, quick open, and password-free config persistence");
            return 0;
        }finally{w.Close();dir.Delete(true);}
    }
    static int LayoutWorkspace(string? real1372Dir){
        var tempDir=real1372Dir is null?Directory.CreateTempSubdirectory("imts-layout-ui-"):null;
        var w=new MainWindow(null);
        try{
            string target=real1372Dir!;
            if(tempDir is not null){
                byte[] bin=new byte[16*1372];
                uint sec0=(uint)(new DateTime(2026,12,6,2,0,0)-DateTime.UnixEpoch).TotalSeconds;
                for(int r=0;r<16;r++){
                    var span=bin.AsSpan(r*1372,1372);
                    BinaryPrimitives.WriteUInt32LittleEndian(span,sec0);
                    BinaryPrimitives.WriteUInt32LittleEndian(span[4..],(uint)(r*4));
                    BinaryPrimitives.WriteInt32LittleEndian(span[8..],r+1);
                    BinaryPrimitives.WriteInt16LittleEndian(span[14..],9); // line0_nLeftConnectState
                    BinaryPrimitives.WriteInt16LittleEndian(span[144..],5); // line0_mover0_nMoverId
                    BinaryPrimitives.WriteUInt16LittleEndian(span[156..],85); // line0_mover0_nLeftColliGap
                    BinaryPrimitives.WriteSingleLittleEndian(span[184..],655.5f); // line0_mover0_fPrePos
                }
                target=Path.Combine(tempDir.FullName,"rec_0.txt");
                File.WriteAllBytes(target,bin);
            }
            Check(((TextBlock)w.FindName("LayoutButtonText")).Text=="布局 自动 ▾","layout button starts in auto mode");
            Wait((Task)Method("Load").Invoke(w,[target,null])!);
            Check(((TextBlock)w.FindName("LayoutButtonText")).Text=="布局 1372B ▾","layout button updates to detected 1372B");
            var dirSignals=(Signal[])Field("directory").GetValue(w)!;
            Check(dirSignals.Any(s=>s.Key=="line0_nLeftConnectState"),"1372B line connect state exposed in directory");
            Check(dirSignals.Any(s=>s.DisplayName=="nLeftColliGap"),"1372B mover collision gap exposed in directory");
            ((RadioButton)w.FindName("GroupNav")).IsChecked=true;
            var picker=(ComboBox)w.FindName("InspectionPicker");
            picker.SelectedItem="线体0-动子数据";
            Wait((Task)Method("LoadInspection").Invoke(w,null)!);
            var batch=(ComboBox)w.FindName("InspectionBatchFieldPicker");
            var batchItems=batch.Items.Cast<string>().ToArray();
            Check(batchItems.Contains("nLeftColliGap")&&batchItems.Contains("nLeftMoveId"),"inspection batch field picker dynamically includes 1372B mover fields");
            var dlg=new LayoutImportDialog(w,target);
            try{dlg.Measure(new Size(860,710));dlg.Arrange(new Rect(0,0,860,710));dlg.UpdateLayout();}
            finally{dlg.Close();}
            Console.WriteLine($"PASS: desktop 1372B workspace, dynamic batch fields and LayoutImportDialog ({dirSignals.Length} signals)");
            return 0;
        }finally{w.Close();tempDir?.Delete(true);}
    }
    static int SshDemo(string logsPath,string downloadingPng,string fallbackPng){
        var w=new MainWindow(null);
        try{
            ((RadioButton)w.FindName("SshNav")).IsChecked=true;
            var root=(FrameworkElement)w.Content;const int width=1340,height=835;
            void Capture(string outFile){
                root.Measure(new Size(width,height));root.Arrange(new Rect(0,0,width,height));root.UpdateLayout();
                w.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);root.UpdateLayout();
                var bmp=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);bmp.Render(root);
                var bg=new DrawingVisual();using(var dc=bg.RenderOpen()){var b=new Rect(0,0,width,height);dc.DrawRectangle(w.Background,null,b);dc.DrawImage(bmp,b);}
                var flat=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);flat.Render(bg);
                var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(flat));using var f=File.Create(outFile);enc.Save(f);
            }
            Method("PreviewSshDemo").Invoke(w,[logsPath,true,false]);
            Capture(downloadingPng);
            var tGrid=(DataGrid)w.FindName("SshTransferGrid");
            var lGrid=(DataGrid)w.FindName("SshLocalGrid");
            Check(tGrid.Columns[0].ActualWidth>=200&&lGrid.Columns[0].ActualWidth>=200,"SSH transfer and local Logs grids lay out readable columns");
            Method("PreviewSshDemo").Invoke(w,[logsPath,false,true]);
            Capture(fallbackPng);
            Console.WriteLine($"PASS: rendered SSH demos {downloadingPng} & {fallbackPng}");
            return 0;
        }finally{w.Close();}
    }
    static int MoverDemo(string path,string groupPng,string trendPng,string? category=null){
        var w=new MainWindow(null);
        try{
            Wait((Task)Method("Load").Invoke(w,[path,null])!);
            var root=(FrameworkElement)w.Content;const int width=1340,height=835;
            void Capture(string outFile){
                root.Measure(new Size(width,height));root.Arrange(new Rect(0,0,width,height));root.UpdateLayout();
                w.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);root.UpdateLayout();
                var bmp=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);bmp.Render(root);
                var bg=new DrawingVisual();using(var dc=bg.RenderOpen()){var b=new Rect(0,0,width,height);dc.DrawRectangle(w.Background,null,b);dc.DrawImage(bmp,b);}
                var flat=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);flat.Render(bg);
                var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(flat));using var f=File.Create(outFile);enc.Save(f);
            }
            ((RadioButton)w.FindName("GroupNav")).IsChecked=true;
            var picker=(ComboBox)w.FindName("InspectionPicker");
            string chosen=category??"线体0-动子数据";
            picker.SelectedItem=chosen;
            Wait((Task)Method("LoadInspection").Invoke(w,null)!);
            if(category is null&&((ComboBox)w.FindName("InspectionChartPicker")).Items.Count==0){
                chosen="线体1-动子数据";
                picker.SelectedItem=chosen;
                Wait((Task)Method("LoadInspection").Invoke(w,null)!);
            }
            if(SignalDirectory.IsLineMoverCategory(chosen))((ComboBox)w.FindName("InspectionBatchFieldPicker")).SelectedItem="nCuPos";
            Method("RenderInspection").Invoke(w,null);
            Capture(groupPng);
            var gList=(DataGrid)w.FindName("InspectionList");
            Check(gList.Columns[0].ActualWidth>=105&&gList.Columns.Skip(2).All(c=>c.ActualWidth>=65),$"grouped device table columns readable ({string.Join(",",gList.Columns.Select(c=>c.ActualWidth.ToString("F0")))})");
            ((RadioButton)w.FindName("TrendNav")).IsChecked=true;
            var dirCat=(ComboBox)w.FindName("CategoryPicker");
            dirCat.SelectedItem=dirCat.Items.Cast<string>().FirstOrDefault(c=>c==chosen)??dirCat.Items.Cast<string>().First(SignalDirectory.HasDeviceIds);
            Capture(trendPng);
            Console.WriteLine($"PASS: rendered device group demo ({chosen}) {groupPng} & {trendPng}");return 0;
        }finally{w.Close();}
    }
    static int InspectionDemo(string path,string output,int width){
        var w=new MainWindow(null);
        try{
            Wait((Task)Method("Load").Invoke(w,[path,null])!);
            ((RadioButton)w.FindName("GroupNav")).IsChecked=true;
            ((ComboBox)w.FindName("InspectionPicker")).SelectedItem="线体1";
            Wait((Task)Method("LoadInspection").Invoke(w,null)!);
            var view=(DataView)Field("inspectionView").GetValue(w)!;
            var panel=(MonitorPanel)Field("inspectionPanel").GetValue(w)!;
            var pdo=panel.Items.Where(x=>SignalDirectory.IsPdo(x.Signal.Field)).ToArray();
            const int viewport=3600,hop=180;
            var best=(Score:0,Start:view.Lo,Span:view.Hi-view.Lo,Shown:Array.Empty<MonitorItem>());
            foreach(var block in view.Blocks)for(int from=0;from<block.Piece.Count;from+=viewport){
                int until=Math.Min(from+viewport-1,block.Piece.Count-1);
                var candidates=pdo.Select(item=>{
                    var index=block.Index[item.Signal.Key].Value;var values=block.Values[item.Signal.Key];int score=0;
                    if(!index.IsConstant)for(int i=from;i<=until;i+=hop){
                        var (min,max)=index.Range(i,Math.Min(i+hop-1,until));
                        if(min>=0&&values[min]!=values[max])score++;
                    }
                    return (Item:item,Score:score);
                }).Where(x=>x.Score>0).OrderByDescending(x=>x.Score).Take(4).ToArray();
                int score=candidates.Sum(x=>x.Score);
                if(score>best.Score)best=(score,block.Start+from,until-from,candidates.Select(x=>x.Item).ToArray());
            }
            Check(best.Shown.Length>0,"demo requires varying line PDO data");
            foreach(var item in panel.Items)item.Shown=best.Shown.Contains(item);
            var range=(TrendWindow)Field("inspectionRange").GetValue(w)!;
            range.Set(best.Start,best.Span);range.SelectRuler(2);range.Move(best.Start+Math.Round(best.Span*.68));
            range.SelectRuler(1);range.Move(best.Start+Math.Round(best.Span*.34));
            Method("RenderInspection").Invoke(w,null);Method("ToggleEventsPane").Invoke(w,[w,new RoutedEventArgs()]);
            var root=(FrameworkElement)w.Content;const int height=835;
            root.Measure(new Size(width,height));root.Arrange(new Rect(0,0,width,height));root.UpdateLayout();
            // WPF defers DataGrid column sizing until the dispatcher processes layout/render work.
            w.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);root.UpdateLayout();
            var list=(DataGrid)w.FindName("InspectionList");
            Check(list.Columns[0].ActualWidth>=105&&list.Columns.Skip(2).All(c=>c.ActualWidth>=65),"demo lays out all four readable table columns");
            var bitmap=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);bitmap.Render(root);
            var background=new DrawingVisual();using(var dc=background.RenderOpen()){
                var bounds=new Rect(0,0,width,height);dc.DrawRectangle(w.Background,null,bounds);dc.DrawImage(bitmap,bounds);
            }
            var preview=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);preview.Render(background);
            var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(preview));using var file=File.Create(output);png.Save(file);
            Console.WriteLine($"WPF demo {width}x{height}: {string.Join(", ",best.Shown.Select(x=>x.Signal.DisplayName))}; {view.Time(range.Lo,true)} – {view.Time(range.Hi,true)}");
            return 0;
        }finally{w.Close();}
    }
    static int DocsDemo(string mainPng,string helpPng,string changelogPng,string? tablePng=null){
        static void SaveVisual(FrameworkElement root,Brush bgBrush,int width,int height,string outPath,int? cropHeight=null){
            var bmp=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
            bmp.Render(root);
            int finalH=cropHeight??height;
            var dv=new DrawingVisual();
            using(var dc=dv.RenderOpen()){
                dc.DrawRectangle(bgBrush,null,new Rect(0,0,width,finalH));
                dc.DrawImage(bmp,new Rect(0,0,width,height));
            }
            var flat=new RenderTargetBitmap(width,finalH,96,96,PixelFormats.Pbgra32);
            flat.Render(dv);
            var enc=new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(flat));
            using var f=File.Create(outPath);
            enc.Save(f);
            Console.WriteLine($"PASS: rendered {outPath} ({width}x{finalH})");
        }
        static void FlushRender(Window w){
            w.UpdateLayout();
            var frame=new DispatcherFrame();
            w.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>frame.Continue=false));
            Dispatcher.PushFrame(frame);
            w.UpdateLayout();
        }

        var main=new MainWindow(null){Width=1280,Height=760};
        try{
            main.Show();
            FlushRender(main);
            var root=(FrameworkElement)main.Content;
            int rw=Math.Max(1,(int)Math.Ceiling(root.ActualWidth+24));
            int rh=Math.Max(1,(int)Math.Ceiling(root.ActualHeight+8));
            var dv=new DrawingVisual();
            using(var dc=dv.RenderOpen()){
                dc.DrawRectangle(main.Background,null,new Rect(0,0,rw,155));
                dc.PushTransform(new TranslateTransform(12,8));
                var vb=new VisualBrush(root){Stretch=Stretch.None,AlignmentX=AlignmentX.Left,AlignmentY=AlignmentY.Top};
                dc.DrawRectangle(vb,null,new Rect(-12,-8,rw,rh));
                dc.Pop();
            }
            var flat=new RenderTargetBitmap(rw,155,96,96,PixelFormats.Pbgra32);
            flat.Render(dv);
            var enc=new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(flat));
            using var f=File.Create(mainPng);
            enc.Save(f);
            Console.WriteLine($"PASS: rendered {mainPng} ({rw}x155)");
        }finally{main.Close();}

        var help=new MarkdownPreviewWindow(null,MarkdownPreviewWindow.BuiltInDoc.Help){Width=1020,Height=740};
        try{
            help.Show();
            FlushRender(help);
            var root=(FrameworkElement)help.Content;
            int rw=Math.Max(1,(int)Math.Ceiling(root.ActualWidth));
            int rh=Math.Max(1,(int)Math.Ceiling(root.ActualHeight));
            SaveVisual(root,help.Background,rw,rh,helpPng);
            if(!string.IsNullOrWhiteSpace(tablePng)){
                var firstTable=help.CurrentDocument?.Blocks.OfType<System.Windows.Documents.Table>().FirstOrDefault();
                firstTable?.BringIntoView();
                FlushRender(help);
                SaveVisual(root,help.Background,rw,rh,tablePng);
            }
        }finally{help.Close();}

        var log=new MarkdownPreviewWindow(null,MarkdownPreviewWindow.BuiltInDoc.Changelog){Width=1020,Height=740};
        try{
            log.Show();
            FlushRender(log);
            var box=FindVisualChild<TextBox>(log);
            if(box is not null)box.Text="V2.1.2";
            else log.Search("V2.1.2");
            FlushRender(log);
            var root=(FrameworkElement)log.Content;
            int rw=Math.Max(1,(int)Math.Ceiling(root.ActualWidth));
            int rh=Math.Max(1,(int)Math.Ceiling(root.ActualHeight));
            SaveVisual(root,log.Background,rw,rh,changelogPng);
        }finally{log.Close();}
        return 0;
    }
    static T? FindVisualChild<T>(DependencyObject parent) where T:DependencyObject{
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++){
            var child=VisualTreeHelper.GetChild(parent,i);
            if(child is T match)return match;
            var nested=FindVisualChild<T>(child);
            if(nested is not null)return nested;
        }
        return null;
    }
    static int DocsPreview(){
        var main=new MainWindow(null);
        try{
            var logBtn=main.FindName("ChangelogButton") as Button;
            var helpBtn=main.FindName("HelpButton") as Button;
            Check(logBtn is not null,"main window exposes ChangelogButton in top-right bar");
            Check(helpBtn is not null,"main window exposes HelpButton in top-right bar");
            var rightPanel=(StackPanel)logBtn!.Parent;
            Check(rightPanel.Children.IndexOf(logBtn)==0&&rightPanel.Children.IndexOf(helpBtn!)==1,"top-right bar places 更新日志 and 帮助 before 打开文件夹/打开日志");
        }finally{main.Close();}

        var helpEmbedded=MarkdownPreviewWindow.ReadEmbeddedDocument("使用说明.md");
        var logEmbedded=MarkdownPreviewWindow.ReadEmbeddedDocument("更新日志.md");
        Check(!string.IsNullOrWhiteSpace(helpEmbedded),"embedded 使用说明.md present");
        Check(!string.IsNullOrWhiteSpace(logEmbedded),"embedded 更新日志.md present");

        var helpPath=MarkdownPreviewWindow.ResolveDocumentPath("使用说明.md");
        var logPath=MarkdownPreviewWindow.ResolveDocumentPath("更新日志.md");
        Check(helpPath is not null&&File.Exists(helpPath),"resolve 使用说明.md");
        Check(logPath is not null&&File.Exists(logPath),"resolve 更新日志.md");
        Check(helpEmbedded==File.ReadAllText(helpPath!,System.Text.Encoding.UTF8),"embedded help matches source file");
        Check(logEmbedded==File.ReadAllText(logPath!,System.Text.Encoding.UTF8),"embedded changelog matches source file");
        var helpInfo=new FileInfo(helpPath!);
        var logInfo=new FileInfo(logPath!);
        var helpStamp=helpInfo.LastWriteTimeUtc;
        var helpLen=helpInfo.Length;
        var logStamp=logInfo.LastWriteTimeUtc;
        var logLen=logInfo.Length;

        var preview=new MarkdownPreviewWindow(null,MarkdownPreviewWindow.BuiltInDoc.Help);
        try{
            preview.Show();
            preview.UpdateLayout();
            Check(!preview.Title.Contains("只读",StringComparison.Ordinal),"title hides read-only wording");
            Check(AllVisualText(preview).All(t=>!t.Contains("只读预览",StringComparison.Ordinal)&&!t.Contains("只读源文件",StringComparison.Ordinal)),"UI hides read-only badge and file paths");
            Check(preview.CurrentDoc==MarkdownPreviewWindow.BuiltInDoc.Help,"initial doc is Help");
            Check(preview.HeadingCount>=20,$"help headings parsed ({preview.HeadingCount})");
            Check(preview.CurrentDocument is not null,"help FlowDocument created");
            Check(preview.CurrentDocument!.TextAlignment==TextAlignment.Left,"FlowDocument left-aligned without justify gaps");
            var firstTable=preview.CurrentDocument!.Blocks.OfType<System.Windows.Documents.Table>().FirstOrDefault();
            Check(firstTable is not null,"help markdown renders GFM tables");
            Check(firstTable!.Columns.Count==3,"first help table has 3 columns");
            Check(firstTable.Columns[0].Width.IsAbsolute&&firstTable.Columns[0].Width.Value<=210,"compact col 0 uses Pixel width");
            Check(firstTable.Columns[1].Width.IsAbsolute&&firstTable.Columns[1].Width.Value<=210,"compact col 1 uses Pixel width");
            Check(firstTable.Columns[0].Width.Value+firstTable.Columns[1].Width.Value<=340,"compact columns respect total cap");
            Check(firstTable.Columns[2].Width.IsStar,"long description col 2 uses Star width");
            Check(preview.CurrentDocument!.Blocks.OfType<System.Windows.Documents.List>().Any(),"help markdown renders nested lists");
            int helpHits=preview.Search("标尺停靠");
            Check(helpHits>=1&&preview.SearchMatchCount==helpHits,$"help search hits ({helpHits})");

            preview.ShowDocument(MarkdownPreviewWindow.BuiltInDoc.Changelog);
            preview.UpdateLayout();
            Check(preview.CurrentDoc==MarkdownPreviewWindow.BuiltInDoc.Changelog,"switched doc is Changelog");
            Check(preview.HeadingCount>=30,$"changelog headings parsed ({preview.HeadingCount})");
            int logHits=preview.Search("V2.1.2");
            Check(logHits>=1&&preview.SearchMatchCount==logHits,$"changelog search hits ({logHits})");
            int log213Hits=preview.Search("V2.1.3");
            Check(log213Hits>=1&&preview.SearchMatchCount==log213Hits,$"changelog V2.1.3 hits ({log213Hits})");
            int log214Hits=preview.Search("V2.1.4");
            Check(log214Hits>=1&&preview.SearchMatchCount==log214Hits,$"changelog V2.1.4 hits ({log214Hits})");

            var loadMd=typeof(MarkdownPreviewWindow).GetMethod("LoadMarkdownForPreview",BindingFlags.Instance|BindingFlags.NonPublic)!;
            loadMd.Invoke(preview,["# 未找到 `不存在的文档.md`\n\n未能定位文档。"]);
            preview.UpdateLayout();
            Check(preview.HeadingCount==1&&preview.Search("未能定位")>=1,"fallback markdown renders cleanly");
        }finally{
            preview.Close();
        }

        helpInfo.Refresh();
        logInfo.Refresh();
        Check(helpInfo.LastWriteTimeUtc==helpStamp&&helpInfo.Length==helpLen,"使用说明.md remains untouched");
        Check(logInfo.LastWriteTimeUtc==logStamp&&logInfo.Length==logLen,"更新日志.md remains untouched");
        Console.WriteLine("PASS: embedded docs, hidden read-only wording/paths, markdown tables/lists/headings, search, fallback");
        return 0;
    }
    static IEnumerable<string> AllVisualText(DependencyObject root){
        if(root is TextBlock tb&&!string.IsNullOrEmpty(tb.Text))yield return tb.Text;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++){
            foreach(var nested in AllVisualText(VisualTreeHelper.GetChild(root,i)))
                yield return nested;
        }
    }
    static int Perf(string path){
        var watch=System.Diagnostics.Stopwatch.StartNew();
        var catalog=LogCatalog.Open(path);
        var signals=Enumerable.Range(0,36).Select(i=>SignalDirectory.Resolve($"pdo:{i/30}:{i%30}")!).ToArray();
        var groups=signals.Chunk(6).Select((part,i)=>{var p=new MonitorPanel($"分图 {i+1}");foreach(var x in part)p.Add(x);return p;}).ToArray();
        var view=DataView.Build(catalog,null,signals);
        foreach(var block in view.Blocks)foreach(var trace in block.Index.Values)_=trace.Value;
        var loaded=watch.Elapsed.TotalSeconds;
        var range=new TrendWindow(view.Lo,view.Hi,view.Lo);
        var plot=new TrendPlot();plot.Set(view,range,groups);plot.Measure(new(1000,650));plot.Arrange(new(0,0,1000,650));plot.UpdateLayout();
        var target=new RenderTargetBitmap(1000,650,96,96,PixelFormats.Pbgra32);target.Render(plot);
        var times=new List<double>();
        for(int i=0;i<12;i++){
            range.Set(range.First+(range.Last-range.First)*i/30,(range.Last-range.First)*.22);
            watch.Restart();plot.InvalidateVisual();plot.UpdateLayout();target.Clear();target.Render(plot);times.Add(watch.Elapsed.TotalMilliseconds);
        }
        Console.WriteLine($"WPF {view.Blocks.Sum(b=>b.Piece.Count):N0} rows, 6 groups × 6 channels, scan/index {loaded:F2}s, redraw median {times.Order().ElementAt(times.Count/2):F1}ms, max {times.Max():F1}ms");return 0;
    }
    static FieldInfo Field(string name)=>typeof(MainWindow).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!;
    static MethodInfo Method(string name)=>typeof(MainWindow).GetMethod(name,BindingFlags.Instance|BindingFlags.NonPublic)!;
    static void Wait(Task work){
        var frame=new DispatcherFrame();
        work.ContinueWith(_=>frame.Continue=false,TaskScheduler.Default);
        if(!work.IsCompleted)Dispatcher.PushFrame(frame);work.GetAwaiter().GetResult();
    }
}






