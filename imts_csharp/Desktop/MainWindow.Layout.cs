using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Imts;
using Microsoft.Win32;

namespace Imts.Desktop;
public partial class MainWindow {
    double rightSize=320,bottomSize=164;
    bool eventsRight,eventsCollapsed;
    GridLength? directoryExpandedHeight;
    double directoryExpandedMinHeight;
    void ToggleDirectory(object s,RoutedEventArgs e){
        if(directoryExpandedHeight is {} height){
            DirectoryRow.Height=height;
            DirectoryRow.MinHeight=directoryExpandedMinHeight;
            directoryExpandedHeight=null;
        }else{
            directoryExpandedHeight=DirectoryRow.Height;
            directoryExpandedMinHeight=DirectoryRow.MinHeight;
            DirectoryRow.MinHeight=0;
            DirectoryRow.Height=new(0);
        }
        bool collapsed=directoryExpandedHeight.HasValue;
        DirectoryBody.Visibility=DirectorySplitter.Visibility=collapsed?Visibility.Collapsed:Visibility.Visible;
        DirectoryGap.Height=new(collapsed?0:9);
        DirectoryToggleButton.Content=collapsed?"展开":"收起";
    }
    (MonitorPanel Panel,Point Origin)? dragPanel;
    record SegmentRow(Piece Piece) {
        public string Name=>Piece.Name;
        public string Kind=>!Piece.Valid?"占位 / 非数据":Piece.Snapshot?"快照":"连续卷";
        public string Rows=>$"{Piece.First}–{Piece.Last}";
        public string Count=>Piece.Valid?Piece.Count.ToString("N0"):"—";
        public string First=>Piece.Valid?Layout.LocalTime(Piece.StartTime):"—";
        public string Last=>Piece.Valid?Layout.LocalTime(Piece.EndTime):"—";
        public string Sequences=>Piece.Valid?$"{Piece.StartSeq}–{Piece.EndSeq}":"—";
        public string Group=>Piece.Group;
    }
    void Navigate(object s,RoutedEventArgs e){
        if(OverviewPage is null||TrendPage is null||GroupPage is null)return;
        bool overview=OverviewNav.IsChecked==true,group=Inspecting;
        TrendPage.Visibility=overview||group?Visibility.Collapsed:Visibility.Visible;
        GroupPage.Visibility=group?Visibility.Visible:Visibility.Collapsed;
        OverviewPage.Visibility=overview?Visibility.Visible:Visibility.Collapsed;
        UpdateTrendButtons();
        if(group)_=LoadInspection();else if(inspectionRead is not null)CancelInspection();
    }
    void SetOverview(LogCatalog data){Segments.ItemsSource=data.Pieces.Select(p=>new SegmentRow(p)).ToArray();Diagnostics.ItemsSource=data.Issues;OverviewSummary.Text=$"{data.FileCount} 个日志文件 · {data.Pieces.Count(p=>p.Valid)} 个有效片段 · {data.Pieces.Where(p=>p.Valid).Sum(p=>(long)p.Count):N0} 个有效样本 · {data.Issues.Count} 条诊断";}
    void OpenSegment(object s,MouseButtonEventArgs e){
        if(catalog is null||Segments.SelectedItem is not SegmentRow{Piece:{Valid:true} p})return;
        if(e.OriginalSource is not DependencyObject origin||ItemsControl.ContainerFromElement(Segments,origin) is not DataGridRow)return;
        var sources=SourcePicker.Items.OfType<SourceOption>().Where(x=>x.PieceId is null||x.PieceId==p.Id).ToList();
        var opt=sources.FirstOrDefault(x=>x.PieceId==p.Id)??new(p.Name,$"片段 #{p.Id} · {p.Name}",p.Id);
        if(!sources.Contains(opt))sources.Add(opt);
        settingSources=true;SourcePicker.ItemsSource=sources;settingSources=false;SourcePicker.SelectedItem=opt;TrendNav.IsChecked=true;
    }
    void OpenTotalMenu(object s,RoutedEventArgs e){
        if(s is not Button{ContextMenu:{} menu} button)return;
        ((MenuItem)menu.Items[0]).IsEnabled=Segments.SelectedItem is SegmentRow{Piece.Valid:true};
        ((MenuItem)menu.Items[1]).IsEnabled=catalog?.Pieces.Any(p=>p.Valid&&!p.Snapshot)==true;
        menu.PlacementTarget=button;menu.Placement=System.Windows.Controls.Primitives.PlacementMode.Bottom;menu.IsOpen=true;
    }
    async void ExportSegment(object s,RoutedEventArgs e){if(Segments.SelectedItem is SegmentRow{Piece:{Valid:true} p})await ExportTotal(p.Id);}
    async void ExportContinuous(object s,RoutedEventArgs e)=>await ExportTotal(null);
    async Task ExportTotal(int? pieceId){
        if(catalog is not {} current||busy)return;
        var dialog=new SaveFileDialog{Title="导出总 CSV",Filter="CSV 文件|*.csv",DefaultExt=".csv",FileName=$"IMTS_总采样_{DateTime.Now:yyyyMMdd_HHmmss}.csv"};
        if(dialog.ShowDialog(this)!=true)return;
        var token=StartTask("正在导出总 CSV…");var progress=new Progress<string>(text=>{if(!token.IsCancellationRequested&&busy)Status.Text=text;});
        try{int rows=await Task.Run(()=>TotalCsv.Write(dialog.FileName,current,pieceId,progress,token));if(!token.IsCancellationRequested)Status.Text=$"总 CSV 已导出：{rows:N0} 行";}
        catch(Exception ex){if(!token.IsCancellationRequested)Status.Text=$"导出失败：{ex.Message}";}
        finally{FinishTask(token);}
    }
    void RememberEventPaneSize(){
        if(eventsCollapsed)return;
        if(eventsRight)rightSize=RightPane.Width.Value;
        else bottomSize=BottomPane.Height.Value;
    }
    void ToggleEventDock(object s,RoutedEventArgs e){RememberEventPaneSize();eventsRight=!eventsRight;PositionEvents();SaveConfiguration();}
    void ToggleEventsPane(object s,RoutedEventArgs e){RememberEventPaneSize();eventsCollapsed=!eventsCollapsed;PositionEvents();}
    void PositionEvents(){
        EventDockButton.Content=eventsRight?"移到下侧":"移到右侧";
        EventsToggleButton.Content=eventsCollapsed?"展开跳变":"收起跳变";
        Grid.SetColumn(EventsPane,eventsRight?2:0);Grid.SetRow(EventsPane,eventsRight?0:2);
        bool showRight=!eventsCollapsed&&eventsRight,showBottom=!eventsCollapsed&&!eventsRight;
        RightGap.Width=new(showRight?8:0);RightPane.MinWidth=showRight?160:0;RightPane.Width=new(showRight?FitRightPane(rightSize):0);
        BottomGap.Height=new(showBottom?8:0);BottomPane.MinHeight=showBottom?90:0;BottomPane.Height=new(showBottom?bottomSize:0);
        EventsPane.Visibility=eventsCollapsed?Visibility.Collapsed:Visibility.Visible;
        RightSplitter.Visibility=showRight?Visibility.Visible:Visibility.Collapsed;
        BottomSplitter.Visibility=showBottom?Visibility.Visible:Visibility.Collapsed;
        SizeEventColumns();
    }
    void EventPaneResized(object s,SizeChangedEventArgs e)=>SizeEventColumns();
    void SizeEventColumns(){
        if(EventTimeColumn is null||EventsPane is null)return;
        bool right=eventsRight;
        var width=right?Math.Max(126,EventsPane.ActualWidth-32):0;
        EventTimeColumn.Width=right?Math.Min(102,width*.35):118;
        EventNameColumn.Width=right?Math.Min(155,width*.32):240;
        EventValueColumn.Width=right?Math.Max(42,width-EventTimeColumn.Width-EventNameColumn.Width):200;
    }
    double FitRightPane(double size)=>Math.Clamp(size,160,PlotLayout.ActualWidth>0?Math.Max(160,PlotLayout.ActualWidth-205):Math.Max(160,Width-720));
    void ScrollWhilePlotDragging(){
        double y=Mouse.GetPosition(PlotScroll).Y;
        if(y<22)PlotScroll.ScrollToVerticalOffset(PlotScroll.VerticalOffset-18);
        else if(y>PlotScroll.ViewportHeight-22)PlotScroll.ScrollToVerticalOffset(PlotScroll.VerticalOffset+18);
    }
    void DeleteSelected(object s,RoutedEventArgs e){if(Target is {} panel)RemoveSelected(panel);}
    void MonitorKey(object s,KeyEventArgs e){if(e.Key==Key.Delete&&Target is {} p){RemoveSelected(p);e.Handled=true;}else if(e.Key==Key.F2&&Target is {} target){RenamePanel(target);e.Handled=true;}}
    void RemoveSelected(MonitorPanel panel){
        if(busy||!memberLists.TryGetValue(panel,out var list))return;
        var items=list.SelectedItems.OfType<ListBoxItem>().Select(x=>x.Tag).OfType<MonitorItem>().ToArray();
        if(items.Length==0){Status.Text="请单击变量名称选中，或用 Ctrl / Shift 多选后删除。";return;}
        mutating=true;try{foreach(var item in items)panel.Remove(item);}finally{mutating=false;}
        FilterDirectory();RebuildMonitor();Render();SaveConfiguration();Status.Text=$"已从「{panel.Name}」删除 {items.Length} 条变量";
    }
    void OpenPanelMenu(object s,RoutedEventArgs e){
        if(busy||Target is not {} panel||s is not Button button)return;
        var menu=new ContextMenu{PlacementTarget=button};
        void Add(string text,Action run,bool enabled=true){var item=new MenuItem{Header=text,IsEnabled=enabled};item.Click+=(_,_)=>run();menu.Items.Add(item);}
        Add("改名…",()=>RenamePanel(panel));
        Add("上移",()=>MovePanel(panel,panels[panels.IndexOf(panel)-1]),panels.IndexOf(panel)>0);
        Add("下移",()=>MovePanel(panel,panels[panels.IndexOf(panel)+1]),panels.IndexOf(panel)<panels.Count-1);
        Add("删除此分图…",()=>DeletePanel(panel),panels.Count>1);
        menu.IsOpen=true;
    }
    void RenamePanel(MonitorPanel panel){
        var dialog=new Window{Owner=this,Title="分图改名",SizeToContent=SizeToContent.Height,Width=340,ResizeMode=ResizeMode.NoResize,WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false};
        var content=new StackPanel{Margin=new(15)};var edit=new TextBox{Text=panel.Name,MaxLength=80,Margin=new(0,0,0,8)};content.Children.Add(edit);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};var ok=new Button{Content="确定",IsDefault=true};ok.Click+=(_,_)=>{if(!string.IsNullOrWhiteSpace(edit.Text))dialog.DialogResult=true;};buttons.Children.Add(ok);buttons.Children.Add(new Button{Content="取消",IsCancel=true});content.Children.Add(buttons);dialog.Content=content;
        dialog.Loaded+=(_,_)=>{edit.Focus();edit.SelectAll();};if(dialog.ShowDialog()!=true)return;panel.Rename(edit.Text.Trim());RebuildMonitor();SaveConfiguration();
    }
    void DeletePanel(MonitorPanel panel){
        if(busy||panels.Count<=1||MessageBox.Show(this,$"删除分图「{panel.Name}」及其中的变量配置？","删除分图",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
        panel.PropertyChanged-=PanelPropertyChanged;expanded.Remove(panel);panels.Remove(panel);
        if(Target is null)PanelPicker.SelectedIndex=0;
        FilterDirectory();RebuildMonitor();Render();SaveConfiguration();
    }
    void ChooseColor(MonitorItem item,Button button){
        var c=((SolidColorBrush)TrendPlot.Ink(item)).Color;
        using var dialog=new System.Windows.Forms.ColorDialog{Color=System.Drawing.Color.FromArgb(c.R,c.G,c.B),FullOpen=true};
        var owner=new FormsOwner(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        if(dialog.ShowDialog(owner)!=System.Windows.Forms.DialogResult.OK)return;
        var rgb=dialog.Color;item.SetColor($"#{rgb.R:X2}{rgb.G:X2}{rgb.B:X2}");button.Background=TrendPlot.Ink(item);
    }
    sealed record FormsOwner(IntPtr Handle):System.Windows.Forms.IWin32Window;
    void StartPanelDrag(MouseEventArgs e){
        if(e.LeftButton!=MouseButtonState.Pressed){dragPanel=null;return;}if(dragPanel is not {} drag)return;
        var p=e.GetPosition(this);if(Math.Abs(p.Y-drag.Origin.Y)<SystemParameters.MinimumVerticalDragDistance&&Math.Abs(p.X-drag.Origin.X)<SystemParameters.MinimumHorizontalDragDistance)return;
        dragPanel=null;
        var timer=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromMilliseconds(85)};
        timer.Tick+=(_,_)=>{var y=Mouse.GetPosition(MonitorScroll).Y;if(y<24&&y>-30)MonitorScroll.LineUp();else if(y>MonitorScroll.ActualHeight-24&&y<MonitorScroll.ActualHeight+30)MonitorScroll.LineDown();};
        timer.Start();try{DragDrop.DoDragDrop(MonitorList,drag.Panel,DragDropEffects.Move);}finally{timer.Stop();}
    }
    void MovePlotPanel(MonitorPanel from,MonitorPanel to)=>MovePanel(from,to);
    void MovePanel(MonitorPanel from,MonitorPanel to){var a=panels.IndexOf(from);var b=panels.IndexOf(to);if(a<0||b<0||a==b)return;panels.Move(a,b);PanelPicker.SelectedItem=from;RebuildMonitor();Render();SaveConfiguration();}
}





