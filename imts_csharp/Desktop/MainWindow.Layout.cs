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
        DirectoryGap.Height=new(collapsed?0:12);
        DirectoryToggleButton.Content=collapsed?"展开 ⌄":"收起 ⌃";
    }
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
        if(OverviewPage is null||TrendPage is null||GroupPage is null||SshPage is null)return;
        bool overview=OverviewNav.IsChecked==true,group=Inspecting,ssh=SshNav?.IsChecked==true;
        ClearEvents();
        AnalysisPage.Visibility=overview||ssh?Visibility.Collapsed:Visibility.Visible;
        TrendPage.Visibility=overview||group||ssh?Visibility.Collapsed:Visibility.Visible;
        GroupPage.Visibility=group?Visibility.Visible:Visibility.Collapsed;
        OverviewPage.Visibility=overview?Visibility.Visible:Visibility.Collapsed;
        SshPage.Visibility=ssh?Visibility.Visible:Visibility.Collapsed;
        UpdateTrendButtons();
        if(group)_=LoadInspection();else if(inspectionRead is not null)CancelInspection();
        if(ssh)_=RefreshLocalLogsAsync();
    }
    void SetOverview(LogCatalog data){Segments.ItemsSource=data.Pieces.Select(p=>new SegmentRow(p)).ToArray();Diagnostics.ItemsSource=data.Issues;OverviewSummary.Text=$"布局 {data.Layout.Name}（{data.Layout.Size} B · {data.Layout.Fields.Length} 字段） · {data.FileCount} 个日志文件 · {data.Pieces.Count(p=>p.Valid)} 个有效片段 · {data.Pieces.Where(p=>p.Valid).Sum(p=>(long)p.Count):N0} 个有效样本 · {data.Issues.Count} 条诊断";}
    void OpenSegment(object s,MouseButtonEventArgs e){
        if(catalog is null||Segments.SelectedItem is not SegmentRow{Piece:{Valid:true} p})return;
        if(e.OriginalSource is not DependencyObject origin||ItemsControl.ContainerFromElement(Segments,origin) is not DataGridRow)return;
        var sources=SourcePicker.Items.OfType<SourceOption>().Where(x=>x.PieceId is null||x.PieceId==p.Id).ToList();
        var opt=sources.FirstOrDefault(x=>x.PieceId==p.Id)??new(p.Name,$"片段 #{p.Id} · {p.Name}",p.Id);
        if(!sources.Contains(opt))sources.Add(opt);
        settingSources=true;SourcePicker.ItemsSource=sources;settingSources=false;SourcePicker.SelectedItem=opt;TrendNav.IsChecked=true;
    }
    void OpenConfigMenu(object s,RoutedEventArgs e){
        if(s is not Button{ContextMenu:{} menu} button)return;
        menu.PlacementTarget=button;menu.Placement=System.Windows.Controls.Primitives.PlacementMode.Bottom;menu.IsOpen=true;
    }
    void UpdateLayoutIndicator(){
        if(LayoutButtonText is null||LayoutButton is null)return;
        if(catalog is not null){
            var l=catalog.Layout;
            LayoutButtonText.Text=$"布局 {l.Size}B{(catalog.LayoutAutoDetected?"":"*")} ▾";
            LayoutButton.ToolTip=$"当前布局：{l.Name}（{l.Size} B · {l.Fields.Length} 字段 · 来源：{l.SourceKind} · {(catalog.LayoutAutoDetected?"自动识别":"手动指定")}）\n点击切换布局，或从 CODESYS .project / .xml / .st 自动导入新变量";
        }else{
            LayoutButtonText.Text=manualLayout is not null?$"布局 {manualLayout.Size}B* ▾":"布局 自动 ▾";
            LayoutButton.ToolTip="查看/切换日志布局，或从 CODESYS .project / .xml / .st 自动解析新变量";
        }
    }
    void OpenLayoutMenu(object s,RoutedEventArgs e){
        if(s is not Button{ContextMenu:{} menu} button)return;
        menu.Items.Clear();
        var autoItem=new MenuItem{Header="自动识别布局（推荐）",IsCheckable=true,IsChecked=manualLayout is null};
        autoItem.Click+=async (_,_)=>{manualLayout=null;UpdateLayoutIndicator();if(path is not null)await Load(path,ParseCurrentManualPeriod());};
        menu.Items.Add(autoItem);
        menu.Items.Add(new Separator());

        var available=LayoutRegistry.GetAvailableLayouts(path);
        foreach(var layout in available){
            bool active=catalog is not null&&catalog.Layout.Id==layout.Id&&catalog.Layout.Size==layout.Size&&string.Equals(catalog.Layout.SourcePath,layout.SourcePath,StringComparison.OrdinalIgnoreCase);
            var item=new MenuItem{
                Header=$"[{layout.SourceKind}] {layout.Name}  ({layout.Size} B · {layout.Fields.Length} 字段)",
                IsCheckable=true,
                IsChecked=active,
                ToolTip=layout.OriginInfo??layout.SourcePath
            };
            var chosen=layout;
            item.Click+=async (_,_)=>{
                manualLayout=chosen;
                UpdateLayoutIndicator();
                if(path is not null)await LoadWithLayout(path,ParseCurrentManualPeriod(),chosen,keepManualLayout:true);
            };
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        var importItem=new MenuItem{Header="从 PLC 工程 / 源码自动导入布局… (.project / .xml / .st)"};
        importItem.Click+=(_,_)=>OpenLayoutImportDialog();
        menu.Items.Add(importItem);

        var openDirItem=new MenuItem{Header="打开布局目录 (layouts)…"};
        openDirItem.Click+=(_,_)=>{
            try{string dir=LayoutRegistry.ResolveWritableLayoutsDirectory();OpenInExplorer(dir,selectItem:false);}
            catch(Exception ex){Status.Text=$"无法打开布局目录：{ex.Message}";}
        };
        menu.Items.Add(openDirItem);

        menu.PlacementTarget=button;menu.Placement=System.Windows.Controls.Primitives.PlacementMode.Bottom;menu.IsOpen=true;
    }
    int? ParseCurrentManualPeriod()=>int.TryParse(PeriodInput?.Text,out int p)&&p is >=1 and <=1000?p:null;
    async void OpenLayoutImportDialog(string? initialSourcePath=null,string? introHint=null){
        if(busy)return;
        var dialog=new LayoutImportDialog(this,path,initialSourcePath,introHint);
        if(dialog.ShowDialog()==true&&dialog.SavedLayout is {} saved){
            manualLayout=saved;
            UpdateLayoutIndicator();
            Status.Text=$"已保存布局：{saved.Name}（{saved.Size} B · {saved.Fields.Length} 字段）";
            if(path is not null){
                if(SshNav.IsChecked==true)TrendNav.IsChecked=true;
                await LoadWithLayout(path,ParseCurrentManualPeriod(),saved,keepManualLayout:true);
            }
        }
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
        DockPanel.SetDock(EventTitle,eventsRight?Dock.Top:Dock.Left);
        EventTitle.Margin=eventsRight?new(2,0,0,5):new(2,0,0,0);
        EventDockButton.Content=eventsRight?"移到下侧":"移到右侧";
        ExpandEventsButton.Visibility=eventsCollapsed?Visibility.Visible:Visibility.Collapsed;
        Grid.SetColumn(EventsPane,eventsRight?2:0);Grid.SetRow(EventsPane,eventsRight?0:2);
        bool showRight=!eventsCollapsed&&eventsRight,showBottom=!eventsCollapsed&&!eventsRight;
        RightGap.Width=new(showRight?8:0);RightPane.MinWidth=showRight?226:0;RightPane.Width=new(showRight?FitRightPane(rightSize):0);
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
        var width=right?Math.Max(160,EventsPane.ActualWidth-32):0;
        EventTimeColumn.Width=right?Math.Min(96,Math.Max(90,width*.36)):114;
        EventNameColumn.Width=right?new(Math.Max(60,Math.Min(142,width*.33))):new(1,DataGridLengthUnitType.Star);
        EventValueColumn.Width=right?Math.Max(62,width-EventTimeColumn.Width.Value-EventNameColumn.Width.Value):200;
    }
    double FitRightPane(double size)=>Math.Clamp(size,226,PlotLayout.ActualWidth>0?Math.Max(226,PlotLayout.ActualWidth-352):Math.Max(226,Width-720));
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
        Add("删除所选变量",()=>RemoveSelected(panel));
        Add("上移",()=>MovePanel(panel,panels[panels.IndexOf(panel)-1]),panels.IndexOf(panel)>0);
        Add("下移",()=>MovePanel(panel,panels[panels.IndexOf(panel)+1]),panels.IndexOf(panel)<panels.Count-1);
        Add("删除此分图…",()=>DeletePanel(panel),panels.Count>1);
        menu.IsOpen=true;
    }
    void RenamePanel(MonitorPanel panel){
        if(WorkbenchDialog.Edit(this,"分图改名",panel.Name) is not {} name)return;
        panel.Rename(name);RebuildMonitor();SaveConfiguration();
    }
    void DeletePanel(MonitorPanel panel){
        if(busy||panels.Count<=1||!WorkbenchDialog.Confirm(this,"删除分图",$"删除分图「{panel.Name}」及其中的变量配置？","删除"))return;
        panel.PropertyChanged-=PanelPropertyChanged;expanded.Remove(panel);panels.Remove(panel);
        if(Target is null)PanelPicker.SelectedIndex=0;
        FilterDirectory();RebuildMonitor();Render();SaveConfiguration();
    }
    void ChooseColor(MonitorItem item,Button button){
        var c=((SolidColorBrush)TrendPlot.Ink(item)).Color;
        if(WorkbenchDialog.Edit(this,"曲线颜色",$"#{c.R:X2}{c.G:X2}{c.B:X2}",color:true) is not {} hex)return;
        item.SetColor(hex.ToUpperInvariant());button.Background=TrendPlot.Ink(item);
    }
    void MovePlotPanel(MonitorPanel from,MonitorPanel to)=>MovePanel(from,to);
    void MovePanel(MonitorPanel from,MonitorPanel to){var a=panels.IndexOf(from);var b=panels.IndexOf(to);if(a<0||b<0||a==b)return;panels.Move(a,b);PanelPicker.SelectedItem=from;RebuildMonitor();Render();SaveConfiguration();}
}





