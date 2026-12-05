using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Imts;

namespace Imts.Desktop;
public partial class MainWindow:Window {
    const int MaxPanels=12;
    readonly ObservableCollection<MonitorPanel> panels=[new("线体0","线体0"),new("线体1","线体1")];

    Signal[] directory=[];
    SignalScan? directoryScan;
    LogCatalog? catalog;
    LogLayout? manualLayout;
    DataView? view;
    TrendWindow? range;
    CancellationTokenSource? pending;
    CancellationTokenSource? updateCheckCts;
    UpdateInfo? latestUpdate;
    string? path;
    bool settingSources,settingCategories,busy,mutating,seeded;
    int nextPanel=2;
    readonly Dictionary<MonitorPanel,bool> expanded=[];
    readonly Dictionary<(string Category,short Id),bool> directoryMoverExpanded=[];
    DirectoryMoverGroup[] directoryMoverGroups=[];
    record SourceOption(string? File,string Caption,int? PieceId=null,string? Segment=null);
    sealed class DirectoryMoverGroup(short id,string noun,Signal[] signals,bool expanded,Action<short,bool> onExpanded):System.ComponentModel.INotifyPropertyChanged {
        bool isExpanded=expanded;
        public short Id {get;}=id;
        public Signal[] Signals {get;}=signals;
        public string Title=>$"{noun} {Id}（{Signals.Length} 项）";
        public bool IsExpanded {
            get=>isExpanded;
            set{if(isExpanded==value)return;isExpanded=value;onExpanded(Id,value);PropertyChanged?.Invoke(this,new(nameof(IsExpanded)));}
        }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }
    record DirectoryItem(Signal Signal,string Caption,DirectoryMoverGroup? MoverGroup=null);
    readonly Dictionary<MonitorPanel,(TextBlock Title,TextBlock Count)> panelHeaders=[];
    readonly Dictionary<MonitorItem,(TextBlock First,TextBlock Second)> valueCells=[];
    (DataView? View,double Cursor,double Passive,int Active,int Cells) detailCache;
    readonly Dictionary<MonitorPanel,ListBox> memberLists=[];
    readonly Dictionary<MonitorPanel,GroupCheckBox> groupChecks=[];
    MarkdownPreviewWindow? docsWindow;
    record Change(string Time,string Name,string Value,long X);
    int? SelectedPiece=>(SourcePicker.SelectedItem as SourceOption)?.PieceId;
    string? SelectedSegment=>(SourcePicker.SelectedItem as SourceOption)?.Segment;
    string? SelectedSource=>(SourcePicker.SelectedItem as SourceOption)?.File;
    IEnumerable<Signal> Visible()=>panels.SelectMany(p=>p.Items).Where(i=>i.Shown).Select(i=>i.Signal).DistinctBy(s=>s.Key).Where(s=>view?.Blocks.Any(b=>b.Values.ContainsKey(s.Key))==true);
    MonitorPanel? Target=>PanelPicker.SelectedItem as MonitorPanel;
    Dictionary<string,MonitorPanel> GroupPanels()=>panels.Where(p=>p.Group is not null).GroupBy(p=>p.Group!).ToDictionary(g=>g.Key,g=>g.First());
    public MainWindow():this(Path.Combine(AppContext.BaseDirectory,"IMTS_显示配置.json")){}
    public MainWindow(string? configurationPath){
        configPath=configurationPath;
        DesktopEntry.Mark("XAML_BEGIN");InitializeComponent();DesktopEntry.Mark("XAML_END");PanelPicker.ItemsSource=panels;
        PanelPicker.SelectedIndex=0;foreach(var p in panels)Attach(p);
        InitializeInspection();
        InitializeSsh();
        // Radio groups are per window, including while WPF is attaching templates.
        var scope=Guid.NewGuid().ToString("N");
        TrendNav.GroupName=GroupNav.GroupName=OverviewNav.GroupName=SshNav.GroupName=$"Page-{scope}";
        Ruler1Selector.GroupName=Ruler2Selector.GroupName=$"TrendRuler-{scope}";
        InspectionRuler1.GroupName=InspectionRuler2.GroupName=$"InspectionRulers-{scope}";
        TrendNav.IsChecked=Ruler1Selector.IsChecked=InspectionRuler1.IsChecked=true;
        PeriodInput.ItemsSource=new[]{"自动","1","2","4","5","8","10","20"};PeriodInput.Text="自动";
        TrendCalendarRange.RangeApplied+=Render;
        Plot.Changed+=RefreshDetails;Plot.SizeChanged+=(_,_)=>Render();
        PlotLayout.SizeChanged+=(_,e)=>{if(e.WidthChanged&&eventsRight&&!eventsCollapsed)RightPane.Width=new(FitRightPane(rightSize));};
        DesktopEntry.Mark("CONFIG_BEGIN");LoadInitialConfiguration();DesktopEntry.Mark("CONFIG_END");
        Plot.RulerRequested+=n=>(n==1?Ruler1Selector:Ruler2Selector).IsChecked=true;
        InspectionPlot.RulerRequested+=n=>(n==1?InspectionRuler1:InspectionRuler2).IsChecked=true;
        PreviewKeyDown+=(_,e)=>{
            if(e.Key==Key.F1&&Keyboard.Modifiers==ModifierKeys.None){
                OpenBuiltInDoc(MarkdownPreviewWindow.BuiltInDoc.Help);
                e.Handled=true;
                return;
            }
            if(e.Key!=Key.F||Keyboard.Modifiers!=ModifierKeys.Control||OverviewNav.IsChecked==true)return;
            if(SshNav.IsChecked==true){SshLocalFilterBox.Focus();SshLocalFilterBox.SelectAll();}
            else if(Inspecting){var picker=InspectionDeviceRow.IsVisible?InspectionChartPicker:InspectionPicker;picker.Focus();picker.IsDropDownOpen=true;}
            else{if(directoryExpandedHeight.HasValue)ToggleDirectory(this,new());SearchBox.Focus();SearchBox.SelectAll();}
            e.Handled=true;
        };
        PreviewMouseMove+=(_,e)=>StartMonitorDrag(e);
        PreviewMouseLeftButtonUp+=(_,_)=>monitorDragCandidate=null;
        RebuildMonitor();Render();
        UpdateButton.ToolTip=$"当前版本 V{CurrentAppVersion()} · 点击检查 GitHub 最新版本";
        Loaded+=(_,_)=>StartSilentUpdateCheck();
        Closing+=(_,e)=>{
            if(sshRunning&&!WorkbenchDialog.Confirm(this,"SSH 正在下载","当前有 SSH 日志下载任务正在进行，关闭窗口会取消未完成文件。确定关闭？","停止并关闭")){
                e.Cancel=true;
                return;
            }
            SaveConfiguration();pending?.Cancel();CancelInspection();sshCts?.Cancel();sshCts?.Dispose();sshTickTimer?.Stop();updateCheckCts?.Cancel();updateCheckCts?.Dispose();
        };
    }
    static string CurrentAppVersion(){
        var asm=typeof(MainWindow).Assembly;
        var info=System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(asm)?.InformationalVersion;
        if(UpdateService.TryParseVersion(info,out var parsed))return parsed.ToString(3);
        var v=asm.GetName().Version;
        return v is null?"0.0.0":$"{v.Major}.{v.Minor}.{Math.Max(0,v.Build)}";
    }
    void StartSilentUpdateCheck(){
        if(Environment.GetEnvironmentVariable("IMTS_DISABLE_UPDATE_CHECK")=="1")return;
        updateCheckCts?.Cancel();updateCheckCts?.Dispose();
        var cts=new CancellationTokenSource();updateCheckCts=cts;
        _ = RunSilentUpdateCheckAsync(cts.Token);
    }
    async Task RunSilentUpdateCheckAsync(CancellationToken token){
        try{
            await Task.Delay(2500,token);
            using var service=new UpdateService();
            var info=await service.CheckAsync(CurrentAppVersion(),null,token);
            if(token.IsCancellationRequested)return;
            Dispatcher.Invoke(()=>ApplyUpdateHint(info));
        }catch(Exception){}
    }
    internal void ApplyUpdateHint(UpdateInfo? info){
        latestUpdate=info;
        if(info is {HasUpdate:true}){
            UpdateBadgeDot.Visibility=Visibility.Visible;
            UpdateButtonText.Text=$"新版本 V{info.LatestVersion}";
            UpdateButton.Style=(Style)FindResource("SoftButton");
            UpdateButton.ToolTip=$"发现新版本 V{info.LatestVersion}（当前 V{info.CurrentVersion}，线路：{info.SourceLabel}），点击查看并更新";
        }else{
            UpdateBadgeDot.Visibility=Visibility.Collapsed;
            UpdateButtonText.Text="检查更新";
            UpdateButton.Style=(Style)FindResource(typeof(Button));
            UpdateButton.ToolTip=$"当前版本 V{CurrentAppVersion()} · 点击检查 GitHub 最新版本";
        }
    }
    void CheckUpdates(object s,RoutedEventArgs e){
        if(sshRunning){
            MessageBox.Show(this,"当前正在执行 SSH 日志下载，请等待下载完成或取消后再检查更新。","检查更新",MessageBoxButton.OK,MessageBoxImage.Information);
            return;
        }
        var prefetched=latestUpdate is {HasUpdate:true}?latestUpdate:null;
        var dialog=new UpdateDialog(this,CurrentAppVersion(),prefetched,ApplyUpdateHint,SaveConfiguration);
        dialog.ShowDialog();
    }
    void PinRulersChanged(object s,RoutedEventArgs e){
        bool pinned=PinRulersButton?.IsChecked==true;
        range?.SetPinRulers(pinned);
        inspectionRange?.SetPinRulers(pinned);
    }
    void OpenChangelog(object s,RoutedEventArgs e)=>OpenBuiltInDoc(MarkdownPreviewWindow.BuiltInDoc.Changelog);
    void OpenHelp(object s,RoutedEventArgs e)=>OpenBuiltInDoc(MarkdownPreviewWindow.BuiltInDoc.Help);
    internal void OpenBuiltInDoc(MarkdownPreviewWindow.BuiltInDoc doc){
        if(docsWindow is {IsLoaded:true}){
            docsWindow.ShowDocument(doc);
            if(docsWindow.WindowState==WindowState.Minimized)docsWindow.WindowState=WindowState.Normal;
            docsWindow.Activate();
            return;
        }
        docsWindow=new MarkdownPreviewWindow(this,doc);
        docsWindow.Closed+=(_,_)=>docsWindow=null;
        docsWindow.Show();
    }
    internal Task LoadStartupInput(string input)=>Load(input);
    async void OpenFolder(object s,RoutedEventArgs e){
        var d=new OpenFolderDialog{Title="请选择一个控制器的日志目录",InitialDirectory=GetOpenLogsInitialDirectory()};
        if(d.ShowDialog(this)==true){if(SshNav.IsChecked==true)TrendNav.IsChecked=true;await Load(d.FolderName);}
    }
    async void OpenFile(object s,RoutedEventArgs e){
        var d=new OpenFileDialog{Title="打开单个日志",Filter="日志文件|rec_*.txt;log_*.txt|所有文件|*.*",InitialDirectory=GetOpenLogsInitialDirectory()};
        if(d.ShowDialog(this)==true){if(SshNav.IsChecked==true)TrendNav.IsChecked=true;await Load(d.FileName);}
    }
    async void DropLog(object s,DragEventArgs e){
        if(!e.Data.GetDataPresent(DataFormats.FileDrop))return;
        if(e.Data.GetData(DataFormats.FileDrop) is string[]{Length:1} input){
            string item=input[0];
            if(File.Exists(item)&&IsSchemaSourceFile(item)){OpenLayoutImportDialog(initialSourcePath:item);return;}
            await Load(item);
        }else Status.Text="每次请拖入一个目录、单个日志文件，或单个 .project / .xml / .st / .tsv 布局文件。";
    }
    static bool IsSchemaSourceFile(string filePath)=>Path.GetExtension(filePath).ToLowerInvariant() is ".project" or ".xml" or ".st" or ".tsv";
    bool updatingPeriod;
    async void PeriodKey(object s,KeyEventArgs e){if(e.Key!=Key.Enter||path is null)return;e.Handled=true;await ApplyPeriod(PeriodInput.Text);}
    async void PeriodPreset(object s,SelectionChangedEventArgs e){if(!updatingPeriod&&path is not null&&PeriodInput.SelectedItem is string text)await ApplyPeriod(text);}
    async Task ApplyPeriod(string text){int? p=null;if(!string.IsNullOrWhiteSpace(text)&&text!="自动"){if(!int.TryParse(text,out var n)||n is <1 or >1000){Status.Text="请输入 1–1000 ms，或选择自动。";return;}p=n;}await LoadWithLayout(path!,p,manualLayout,keepManualLayout:true);}
    CancellationToken StartTask(string caption){pending?.Cancel();pending?.Dispose();pending=new();busy=true;Status.Text=caption;UpdateAddButtons();return pending.Token;}
    void FinishTask(CancellationToken token){if(!token.IsCancellationRequested){busy=false;Render();}}
    async Task Load(string input,int? manual=null)=>await LoadWithLayout(input,manual,null,false);
    async Task LoadWithLayout(string input,int? manual,LogLayout? explicitLayout,bool keepManualLayout){
        ResetInspection();
        if(!keepManualLayout&&explicitLayout is null&&!string.Equals(path,input,StringComparison.OrdinalIgnoreCase))manualLayout=null;
        var activeExplicit=explicitLayout??(keepManualLayout?manualLayout:null);
        var token=StartTask("正在扫描日志…");
        var progress=new Progress<string>(message=>{if(!token.IsCancellationRequested&&busy)Status.Text=message;});
        UnknownLogLayoutException? unknownLayout=null;
        try{
            var c=await Task.Run(()=>LogCatalog.Open(input,manual,progress,token,activeExplicit),token);token.ThrowIfCancellationRequested();
            var sources=new List<SourceOption>();
            var segments=c.Pieces.Where(p=>p.Valid&&!p.Snapshot).GroupBy(p=>p.Group).ToArray();
            if(segments.Length>1)sources.Add(new(null,"全部连续段"));
            foreach(var segment in segments)
                sources.Add(new(null,$"连续段 {segment.Key} · {segment.Sum(p=>(long)p.Count):N0} 行",Segment:segment.Key));
            sources.AddRange(c.Pieces.Where(p=>p.Valid).DistinctBy(p=>p.Name,StringComparer.OrdinalIgnoreCase).Select(p=>new SourceOption(p.Name,$"{(p.Snapshot?"快照":"连续卷")} · {p.Name}")));
            catalog=c;path=input;view=null;range=null;directory=[];directoryScan=null;directoryMoverExpanded.Clear();PlotScroll.ScrollToTop();SetOverview(c);UpdateLayoutIndicator();SyncInspectionGroups(c);
            PathHint.Text=Path.GetFullPath(input);PathHint.ToolTip=PathHint.Text;PathHint.Visibility=Visibility.Visible;
            updatingPeriod=true;PeriodInput.Text=manual?.ToString()??"自动";updatingPeriod=false;PeriodCaption.Text=c.Period is {} period?$"{period} ms · {(manual.HasValue?"手动":"自动")}":"未知 · 采样刻度";
            settingSources=true;SourcePicker.ItemsSource=sources;SourcePicker.SelectedIndex=sources.Count==0?-1:0;settingSources=false;
            await ReadSource(c,SelectedSource,token,true,SelectedPiece,SelectedSegment);
        }catch(OperationCanceledException){}
        catch(UnknownLogLayoutException uex){unknownLayout=uex;path=uex.InputPath;PathHint.Text=uex.InputPath;PathHint.Visibility=Visibility.Visible;Status.Text=uex.Message;UpdateLayoutIndicator();}
        catch(Exception ex){Status.Text=ex.Message;}
        finally{FinishTask(token);}
        if(unknownLayout is not null&&IsLoaded&&IsVisible&&Environment.GetEnvironmentVariable("IMTS_DISABLE_UPDATE_CHECK")!="1"){
            OpenLayoutImportDialog(introHint:unknownLayout.Message);
        }
    }
    async void SourceChanged(object s,SelectionChangedEventArgs e){if(settingSources||catalog is null||SourcePicker.SelectedIndex<0)return;ResetInspection();var token=StartTask("正在读取数据源…");try{await ReadSource(catalog,SelectedSource,token,true,SelectedPiece,SelectedSegment);}catch(OperationCanceledException){}catch(Exception ex){Status.Text=ex.Message;}finally{FinishTask(token);}}
    async Task ReadSource(LogCatalog source,string? file,CancellationToken token,bool index,int? pieceId=null,string? segment=null) {
        if(index){
            var scan=await Task.Run(()=>SignalDirectory.Scan(source,file,token,pieceId,segment),token);token.ThrowIfCancellationRequested();directoryScan=scan;directory=scan.Active;
            if(!seeded&&directory.Any(s=>SignalDirectory.IsPdo(s.Field))){
                var groups=GroupPanels();
                mutating=true;try{
                    for(int i=0;i<2;i++)if(groups.TryGetValue($"线体{i}",out var panel))
                        foreach(var sig in directory.Where(d=>d.Category==$"线体{i}"&&SignalDirectory.IsPdo(d.Field)).Take(4))panel.Add(sig);
                    seeded=true;
                }finally{mutating=false;}
            }
            settingCategories=true;CategoryPicker.ItemsSource=new[]{"全部分类"}.Concat(directory.Select(s=>s.Category).Distinct()).ToArray();CategoryPicker.SelectedIndex=0;settingCategories=false;FilterDirectory();RebuildMonitor();
        }
        // Only read data for members already in the workspace; their hidden state never discards the cache.
        var keys=panels.SelectMany(p=>p.Items).Select(i=>i.Signal.Key).ToHashSet();
        var available=directory.ToDictionary(s=>s.Key);
        var selected=keys.Select(key=>available.GetValueOrDefault(key)??LegacyChannel(source.Layout,key,available.Values)).OfType<Signal>().ToArray();
        var oldView=view;
        var visibleKeys=panels.SelectMany(p=>p.Items).Where(i=>i.Shown).Select(i=>i.Signal.Key).ToHashSet();
        var newView=await Task.Run(()=>{
            var built=DataView.Build(source,file,selected,token,pieceId,index?null:oldView,segment:segment);
            foreach(var b in built.Blocks)foreach(var (key,trace) in b.Index)if(visibleKeys.Contains(key)){token.ThrowIfCancellationRequested();_ = trace.Value;}
            return built;
        },token);token.ThrowIfCancellationRequested();
        view=newView;
        if(index||range is null){
            range=new TrendWindow(view.Lo,view.Hi,view.Snapshot?view.Hi:view.Lo,dualRulers:true,pinRulers:PinRulersButton?.IsChecked==true);
            if(Ruler2Selector.IsChecked==true)range.SelectRuler(2);
        }
        Status.Text=$"{source.Layout.Size}B{(source.LayoutAutoDetected?"":"(手动)")}  ·  {view.Blocks.Sum(b=>b.Piece.Count):N0} 行  ·  {view.Blocks.Select(b=>b.Piece.Group).Distinct().Count()} 连续段  ·  {source.Issues.Count} 条诊断";
        Status.ToolTip=source.Issues.Count==0?null:string.Join("\n",source.Issues.Take(12).Select(i=>$"{i.File}:{i.First}–{i.Last} {i.Detail}"));
        ClearEvents();
        if(index){inspectionReady=true;if(Inspecting)_=LoadInspection();}
    }
    void SearchChanged(object s,TextChangedEventArgs e)=>FilterDirectory();
    void CategoryChanged(object s,SelectionChangedEventArgs e){if(!settingCategories)FilterDirectory();}
    void TargetChanged(object s,SelectionChangedEventArgs e){
        if(mutating)return;
        UpdateTargetHighlight();FilterDirectory();SaveConfiguration();
    }
    void UpdateTargetHighlight(){
        var target=Target;
        var accentText=(Brush)FindResource("AccentText");
        var ink=(Brush)FindResource("Ink");
        var subtle=(Brush)FindResource("Subtle");
        foreach(var exp in MonitorList.Children.OfType<Expander>()){
            if(exp.Tag is not MonitorPanel panel)continue;
            bool isTarget=ReferenceEquals(panel,target);
            MonitorPanelStyle.SetIsTarget(exp,isTarget);
            if(panelHeaders.TryGetValue(panel,out var header)){
                header.Title.Foreground=isTarget?accentText:ink;
                header.Count.Text=isTarget?$"目标 · {panel.Items.Count}":panel.Items.Count.ToString(CultureInfo.InvariantCulture);
                header.Count.Foreground=isTarget?accentText:subtle;
            }
        }
    }
    void FilterDirectory(){
        if(DirectoryList is null||SearchBox is null||CategoryPicker is null)return;
        string q=SearchBox.Text.Trim();string? category=CategoryPicker.SelectedIndex>0?CategoryPicker.SelectedItem as string:null;
        var present=Target?.Items.Select(i=>i.Signal.Key).ToHashSet()??[];
        var matched=directory.Where(s=>(category is null||s.Category==category)&&(q.Length==0||s.DisplayLabel.Contains(q,StringComparison.OrdinalIgnoreCase)||s.Key.Contains(q,StringComparison.OrdinalIgnoreCase)||s.Category.Contains(q,StringComparison.OrdinalIgnoreCase)||s.Field.Name.Contains(q,StringComparison.OrdinalIgnoreCase))).ToArray();
        if(category is not null&&SignalDirectory.HasDeviceIds(category)&&q.Length==0&&matched.Length>0){
            string noun=SignalDirectory.DeviceNoun(category);
            var byMover=matched.GroupBy(s=>s.DeviceId??0).ToArray();
            short firstId=byMover[0].Key;
            var groups=new List<DirectoryMoverGroup>(byMover.Length);
            var items=new List<DirectoryItem>(matched.Length);
            foreach(var g in byMover){
                var sigs=g.ToArray();
                bool open=directoryMoverExpanded.GetValueOrDefault((category,g.Key),g.Key==firstId);
                var group=new DirectoryMoverGroup(g.Key,noun,sigs,open,(id,exp)=>{directoryMoverExpanded[(category,id)]=exp;UpdateDirectoryFoldButton();});
                groups.Add(group);
                foreach(var s in sigs){
                    string name=s.DisplayName+s.SlotHint;
                    items.Add(new(s,present.Contains(s.Key)?$"✓  {name}":name,group));
                }
            }
            directoryMoverGroups=groups.ToArray();
            var grouped=new System.Windows.Data.ListCollectionView(items);
            grouped.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(nameof(DirectoryItem.MoverGroup)));
            DirectoryList.ItemsSource=grouped;
            UpdateDirectoryFoldButton();
            DirectoryFoldButton.Visibility=Visibility.Visible;
        }else{
            directoryMoverGroups=[];
            if(DirectoryFoldButton is not null)DirectoryFoldButton.Visibility=Visibility.Collapsed;
            DirectoryList.ItemsSource=matched.Select(s=>new DirectoryItem(s,present.Contains(s.Key)?$"✓  {s.DisplayLabel}":s.DisplayLabel)).ToArray();
        }
        UpdateAddButtons();
    }
    void UpdateDirectoryFoldButton(){
        if(DirectoryFoldButton is null||directoryMoverGroups.Length==0)return;
        DirectoryFoldButton.Content=directoryMoverGroups.Any(g=>!g.IsExpanded)?"全部展开":"全部折叠";
    }
    void ToggleAllDirectoryMovers(object sender,RoutedEventArgs e){
        if(directoryMoverGroups.Length==0)return;
        bool expand=directoryMoverGroups.Any(g=>!g.IsExpanded);
        foreach(var g in directoryMoverGroups)g.IsExpanded=expand;
        UpdateDirectoryFoldButton();
    }
    void DirectoryMoverHeaderClick(object sender,MouseButtonEventArgs e){
        if((sender as FrameworkElement)?.Tag is not DirectoryMoverGroup group)return;
        for(var cur=e.OriginalSource as DependencyObject;cur is not null&&!ReferenceEquals(cur,sender);cur=VisualTreeHelper.GetParent(cur))
            if(cur is System.Windows.Controls.Primitives.ButtonBase)return;
        group.IsExpanded=!group.IsExpanded;
        UpdateDirectoryFoldButton();
    }
    async void AddDirectoryMoverGroup(object sender,RoutedEventArgs e){
        if((sender as FrameworkElement)?.Tag is DirectoryMoverGroup group)await Add(group.Signals);
    }
    void DirectorySelectionChanged(object s,SelectionChangedEventArgs e)=>UpdateAddButtons();
    Signal[] DirectorySignals(string scope)=>scope switch{
        "category"=>CategoryPicker.SelectedIndex>0&&CategoryPicker.SelectedItem is string category?directory.Where(x=>x.Category==category).ToArray():[],
        "page"=>DirectoryList.Items.OfType<DirectoryItem>().Select(i=>i.Signal).ToArray(),
        _=>DirectoryList.SelectedItems.OfType<DirectoryItem>().Select(i=>i.Signal).ToArray()
    };
    void UpdateAddButtons(){
        if(AddCategoryButton is null||DirectoryList is null)return;
        bool enabled=!busy&&Target is not null;
        string? cat=CategoryPicker.SelectedIndex>0?CategoryPicker.SelectedItem as string:null;
        bool lineMover=cat is not null&&SignalDirectory.IsLineMoverCategory(cat);
        bool groupedDevices=cat is not null&&SignalDirectory.HasDeviceIds(cat);
        string noun=cat is not null?SignalDirectory.DeviceNoun(cat):"设备";
        AddSelectedButton.IsEnabled=enabled&&DirectoryList.SelectedItems.Count!=0;
        AddPageButton.IsEnabled=enabled&&DirectoryList.Items.Count!=0;
        AddCategoryButton.IsEnabled=enabled&&CategoryPicker.SelectedIndex>0;
        AddCategoryButton.Content=lineMover?"添加全线动子":groupedDevices?$"添加全部{noun}":"添加整类";
        AddPageButton.ToolTip=$"添加当前筛选的全部 {DirectoryList.Items.Count:N0} 条（含滚动区外）";
        AddCategoryButton.ToolTip=lineMover?"将当前线体全部动子（含已折叠项）一起加入目标分图，忽略搜索"
            :groupedDevices?$"将当前全部{noun}（含已折叠项）一起加入目标分图，忽略搜索"
            :"添加当前分类全部变量，忽略搜索";
    }
    async void AddDouble(object sender,MouseButtonEventArgs e){if((e.OriginalSource as DependencyObject) is {} element && ItemsControl.ContainerFromElement(DirectoryList,element) is ListBoxItem{Content:DirectoryItem item})await Add([item.Signal]);}
    async void DirectoryKey(object sender,KeyEventArgs e){if(e.Key!=Key.Enter)return;e.Handled=true;await Add(DirectorySignals("selected"));}
    async void AddVariables(object sender,RoutedEventArgs e)=>await Add(DirectorySignals("selected"));
    async void AddPage(object sender,RoutedEventArgs e)=>await Add(DirectorySignals("page"));
    async void AddCategory(object sender,RoutedEventArgs e)=>await Add(DirectorySignals("category"));
    async Task Add(Signal[] items){
        if(busy||catalog is not {} current||Target is not {} target||items.Length==0)return;
        var present=target.Items.Select(i=>i.Signal.Key).ToHashSet();
        var additions=items.DistinctBy(s=>s.Key).Where(s=>!present.Contains(s.Key)).ToArray();
        if(additions.Length==0)return;
        if(additions.Length>60&&!WorkbenchDialog.Confirm(this,"批量添加",$"将 {additions.Length:N0} 条变量加入「{target.Name}」。全部显示可能较慢。继续？","添加"))return;
        var token=StartTask($"正在准备 {additions.Length:N0} 条变量…");
        mutating=true;try{foreach(var item in additions)target.Add(item);}finally{mutating=false;}
        try{
            await ReadSource(current,SelectedSource,token,false,SelectedPiece,SelectedSegment);
            DirectoryList.UnselectAll();FilterDirectory();RebuildMonitor();SaveConfiguration();
        }catch(OperationCanceledException){}catch(Exception ex){
            var keys=additions.Select(s=>s.Key).ToHashSet();
            mutating=true;try{foreach(var item in target.Items.Where(i=>keys.Contains(i.Signal.Key)).ToArray())target.Remove(item);}finally{mutating=false;}
            FilterDirectory();RebuildMonitor();SaveConfiguration();Status.Text=ex.Message;
        }finally{FinishTask(token);}
    }
    void NewPanel(object s,RoutedEventArgs e){if(busy)return;if(panels.Count>=MaxPanels){Status.Text=$"最多 {MaxPanels} 张分图。";return;}var p=new MonitorPanel($"分图 {++nextPanel}");panels.Add(p);Attach(p);PanelPicker.SelectedItem=p;RebuildMonitor();SaveConfiguration();}
    void Attach(MonitorPanel panel){panel.PropertyChanged+=PanelPropertyChanged;}
    void PanelPropertyChanged(object? sender,System.ComponentModel.PropertyChangedEventArgs e){
        if(sender is MonitorPanel panel&&groupChecks.TryGetValue(panel,out var check))check.IsChecked=panel.AllShown;
        if(!mutating){Render();SaveConfiguration();}
    }
    // Legacy raw/slot-qualified and cross-line mover channels remain usable from saved panels, not duplicated in the new directory.
    static Signal? LegacyChannel(LogLayout layout,string key,IEnumerable<Signal> observed)=>SignalDirectory.Resolve(layout,key) is {} signal&&
        (signal.Slots is null||signal.SlotHint.Length>0||
         (key.StartsWith("mover/",StringComparison.Ordinal)&&observed.Any(s=>s.DeviceId==signal.DeviceId&&SignalDirectory.IsLineMoverCategory(s.Category)))||
         observed.Any(s=>s.SlotHint.Length>0&&s.Category==signal.Category&&s.DeviceId==signal.DeviceId&&s.DisplayName==signal.DisplayName))?signal:null;
    void RebuildMonitor(){
        detailCache=default;
        MonitorList.Children.Clear();valueCells.Clear();memberLists.Clear();groupChecks.Clear();panelHeaders.Clear();var available=directory.ToDictionary(d=>d.Key);
        var expStyle=(Style)FindResource("MonitorExpander");
        var rowStyle=(Style)FindResource("MonitorItemRowStyle");
        var swatchStyle=(Style)FindResource("SwatchButton");
        var accentText=(Brush)FindResource("AccentText");
        var ink=(Brush)FindResource("Ink");
        var muted=(Brush)FindResource("Muted");
        var subtle=(Brush)FindResource("Subtle");
        var rulerWidth=((GridLength)FindResource("MonitorRulerWidth")).Value;
        foreach(var panel in panels){
            bool isTarget=ReferenceEquals(panel,Target);
            var top=new DockPanel{Background=Brushes.Transparent,MinHeight=22};
            var check=new GroupCheckBox{IsChecked=panel.AllShown,Margin=new(1,0,7,0),ToolTip="切换整图所有曲线",ToggleMembers=()=>panel.SetAll(panel.AllShown!=true)};
            groupChecks.Add(panel,check);AutomationPropertiesSet(check,panel.Name+" · 全部曲线");DockPanel.SetDock(check,Dock.Left);top.Children.Add(check);
            var count=new TextBlock{Text=isTarget?$"目标 · {panel.Items.Count}":panel.Items.Count.ToString(CultureInfo.InvariantCulture),FontSize=11,Foreground=isTarget?accentText:subtle,VerticalAlignment=VerticalAlignment.Center,Margin=new(6,0,2,0)};
            DockPanel.SetDock(count,Dock.Right);top.Children.Add(count);
            var title=new TextBlock{Text=panel.Name,FontSize=12.5,FontWeight=FontWeights.SemiBold,Foreground=isTarget?accentText:ink,VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis,ToolTip="单击选择分图；拖动排序；双击改名",Cursor=Cursors.SizeAll};
            title.PreviewMouseLeftButtonDown+=(_,e)=>{PanelPicker.SelectedItem=panel;if(e.ClickCount==2){monitorDragCandidate=null;RenamePanel(panel);}else ArmMonitorDrag(panel,null,e);e.Handled=true;};
            top.Children.Add(title);
            panelHeaders.Add(panel,(title,count));
            var children=new ListBox{Template=(ControlTemplate)FindResource("MonitorMemberTemplate"),SelectionMode=SelectionMode.Extended,Margin=new(8,2,0,0),BorderThickness=new(0),Padding=new(0),Background=Brushes.Transparent};
            ScrollViewer.SetVerticalScrollBarVisibility(children,ScrollBarVisibility.Disabled);ScrollViewer.SetHorizontalScrollBarVisibility(children,ScrollBarVisibility.Disabled);
            memberLists.Add(panel,children);
            children.GotKeyboardFocus+=(_,_)=>{if(Target!=panel)PanelPicker.SelectedItem=panel;};
            var expansion=new Expander{Style=expStyle,HorizontalContentAlignment=HorizontalAlignment.Stretch,Header=top,Content=panel.Items.Count==0?new TextBlock{Text="尚未添加变量",Foreground=subtle,FontSize=12,Margin=new(18,5,0,5)}:children,IsExpanded=expanded.GetValueOrDefault(panel,true),Margin=new(0,1,0,4),Tag=panel};
            MonitorPanelStyle.SetIsTarget(expansion,isTarget);
            MonitorList.Children.Add(expansion);
            expansion.Expanded+=(_,_)=>{if(!temporarilyFolding){expanded[panel]=true;SaveConfiguration();}};expansion.Collapsed+=(_,_)=>{if(!temporarilyFolding){expanded[panel]=false;SaveConfiguration();}};
            foreach(var item in panel.Items){
                bool has=available.TryGetValue(item.Signal.Key,out var active)||LegacyChannel(catalog?.Layout??Layout.Default,item.Signal.Key,available.Values) is not null;
                string label=(active??item.Signal).DisplayLabel;
                var row=new DockPanel{LastChildFill=true,MinHeight=24};
                TextBlock AddValueCell(){
                    var value=new TextBlock{Text="—",Width=rulerWidth,Padding=new(4,0,6,0),TextAlignment=TextAlignment.Right,TextTrimming=TextTrimming.CharacterEllipsis,VerticalAlignment=VerticalAlignment.Center,FontFamily=new("Consolas"),FontSize=12,Foreground=muted};
                    value.SetBinding(FrameworkElement.ToolTipProperty,new System.Windows.Data.Binding(nameof(TextBlock.Text)){Source=value});
                    DockPanel.SetDock(value,Dock.Right);row.Children.Add(value);return value;
                }
                var second=AddValueCell();var first=AddValueCell();valueCells.Add(item,(first,second));
                var color=new Button{Style=swatchStyle,Background=TrendPlot.Ink(item),ToolTip="单击修改曲线颜色"};
                color.Click+=(_,_)=>ChooseColor(item,color);DockPanel.SetDock(color,Dock.Left);
                var line=new CheckBox{Margin=new(0,0,4,0),ToolTip="控制曲线显示，不影响标尺读数"};AutomationPropertiesSet(line,label);
                line.SetBinding(CheckBox.IsCheckedProperty,new System.Windows.Data.Binding(nameof(MonitorItem.Shown)){Source=item,Mode=System.Windows.Data.BindingMode.TwoWay});DockPanel.SetDock(line,Dock.Left);row.Children.Add(line);row.Children.Add(color);
                var nameLabel=new TextBlock{FontFamily=new("Consolas, Microsoft YaHei UI"),FontSize=12.5,Foreground=has?ink:subtle,Text=label+(has?"":" · 暂不可用"),TextTrimming=TextTrimming.CharacterEllipsis,VerticalAlignment=VerticalAlignment.Center,Padding=new(0,1,4,1),ToolTip=$"{label}\n拖动变量名可排序或移到其他分图"};
                nameLabel.PreviewMouseLeftButtonDown+=(_,e)=>ArmMonitorDrag(panel,item,e);
                row.Children.Add(nameLabel);
                children.Items.Add(new ListBoxItem{Style=rowStyle,Content=row,Tag=item,HorizontalContentAlignment=HorizontalAlignment.Stretch,ToolTip=label});
            }
        }
        RefreshDetails();
    }
    static void AutomationPropertiesSet(DependencyObject o,string caption)=>System.Windows.Automation.AutomationProperties.SetName(o,caption);
    void Render(){
        if(Plot is null||TimeCaption is null)return;
        var visible=panels.Where(p=>p.Items.Any(i=>i.Shown&&view?.Blocks.Any(b=>b.Values.ContainsKey(i.Signal.Key))==true)).ToArray();
        Plot.MinHeight=24+96*visible.Length;
        Plot.Set(view,range,visible);
        EmptyHint.Visibility=visible.Length>0?Visibility.Collapsed:Visibility.Visible;
        EmptyHint.Text=view?.Blocks.Length>0?"未显示曲线":"未打开日志";
        UpdateTrendButtons();
        TotalButton.IsEnabled=catalog?.Pieces.Any(p=>p.Valid)==true;UpdateAddButtons();RefreshDetails();
    }
    static string Format(double n)=>double.IsFinite(n)?n.ToString("R",CultureInfo.InvariantCulture):"—";
    void SelectTrendRuler(object sender,RoutedEventArgs e){
        if(range is not {} r)return;
        r.SelectRuler(ReferenceEquals(sender,Ruler2Selector)?2:1);
        Plot.InvalidateVisual();RefreshDetails();
    }
    void FocusTrendPlot(object sender,RoutedEventArgs e)=>Plot.Focus();
    void RefreshDetails(){
        if(TimeCaption is null)return;
        TrendCalendarRange?.Sync(view,range);
        int activeRuler=range?.ActiveRuler??(Ruler2Selector.IsChecked==true?2:1);
        var key=(view,range?.Cursor??double.NaN,range?.PassiveCursor??double.NaN,activeRuler,valueCells.Count);
        if(detailCache.View is not null&&ReferenceEquals(detailCache.View,key.view)&&detailCache==key)return;
        detailCache=key;
        Sample? hit=null,otherHit=null;
        if(view is null||range is null||view.Blocks.Length==0)TimeCaption.Text="未载入采样";
        else {
            hit=view.Find(range.Cursor);otherHit=view.Find(range.PassiveCursor);var position=view.Period.HasValue?view.Time(range.Cursor):$"采样 {view.Time(range.Cursor)}";
            var head=$"标尺{range.ActiveRuler} · {position}";
            TimeCaption.Text=hit is null?$"{head}   ·   无采样":$"{head}   ·   {hit.Name}   ·   行 {hit.Row:N0}   ·   nSeq {hit.Sequence}   ·   PLC {Layout.LocalTime(hit.Block.Seconds[hit.Index])}";
        }
        var activeBrush=(Brush)FindResource("Ink");
        var passiveBrush=(Brush)FindResource("Muted");
        var (first,second)=activeRuler==2?(otherHit,hit):(hit,otherHit);
        foreach(var (item,cells) in valueCells){
            Update(cells.First,first,item.Signal,activeRuler==1,activeBrush,passiveBrush);
            Update(cells.Second,second,item.Signal,activeRuler==2,activeBrush,passiveBrush);
        }
        static void Update(TextBlock cell,Sample? sample,Signal signal,bool active,Brush activeBrush,Brush passiveBrush){
            var text=sample is null?"—":Format(sample.Value(signal));
            if(cell.Text!=text)cell.Text=text;
            var targetBrush=active&&text!="—"?activeBrush:passiveBrush;
            if(!ReferenceEquals(cell.Foreground,targetBrush))cell.Foreground=targetBrush;
            var targetWeight=active&&text!="—"?FontWeights.SemiBold:FontWeights.Normal;
            if(cell.FontWeight!=targetWeight)cell.FontWeight=targetWeight;
        }
    }
    void FullRange(object s,RoutedEventArgs e){if(ActiveRange is {} r){r.Set(r.First,r.Last-r.First);RenderActivePlot();}}
    void TailRange(object s,RoutedEventArgs e){if(ActiveData?.Period is int p&&ActiveRange is {} r){r.Set(r.Last-1000d/p,1000d/p);RenderActivePlot();}}
    int eventQueryId;
    void ClearEvents(){eventQueryId++;EventList.ItemsSource=null;}
    async void FindEvents(object s,RoutedEventArgs e){try{await QueryEvents();}catch(Exception ex){Status.Text=$"查找失败：{ex.Message}";}}
    async Task QueryEvents(){
        if(busy||ActiveData is not {} v||ActiveRange is not {} w)return;
        int query=++eventQueryId;var sig=(Inspecting?InspectionVisible():Visible()).Where(s=>!SignalDirectory.IsPdo(s.Field)).ToArray();
        if(sig.Length==0){EventList.ItemsSource=null;Status.Text="没有已显示的非 PDO 信号";return;}
        var lo=w.Lo;var hi=w.Hi;
        var result=await Task.Run(()=>{
            List<Change> found=[];var previous=new Dictionary<string,(long X,double Value,string Group)>();
            foreach(var block in v.Blocks){var (a,z)=v.Slice(block,lo,hi);for(int i=a;i<=z;i++){long x=block.Start+i;foreach(var signal in sig){if(!block.Values.TryGetValue(signal.Key,out var values))continue;double current=values[i];if(!double.IsFinite(current)){previous.Remove(signal.Key);continue;}if(previous.TryGetValue(signal.Key,out var old)&&old.X+1==x&&old.Group==block.Piece.Group&&old.Value!=current)found.Add(new(v.Time(x),signal.DisplayLabel,$"{Format(old.Value)} → {Format(current)}",x));previous[signal.Key]=(x,current,block.Piece.Group);if(found.Count>=2000)return found;}}}return found;
        });
        if(query==eventQueryId&&ReferenceEquals(v,ActiveData)){
            EventList.ItemsSource=result;
            Status.Text=result.Count>=2000?"仅显示前 2,000 条跳变":$"{result.Count:N0} 条跳变";
        }
    }
    void JumpEvent(object s,MouseButtonEventArgs e){if(e.OriginalSource is DependencyObject origin&&ItemsControl.ContainerFromElement(EventList,origin) is DataGridRow{Item:Change hit}&&ActiveRange is {} r){r.Scroll(hit.X);RenderActivePlot();(Inspecting?InspectionPlot:Plot).Focus();}}
    async void Export(object s,RoutedEventArgs e){if(ActiveData is not {} v||ActiveRange is not {} w)return;var d=new SaveFileDialog{Title="导出图窗原始采样",Filter="CSV 文件|*.csv",DefaultExt=".csv",FileName=$"IMTS_图窗_{DateTime.Now:yyyyMMdd_HHmmss}.csv"};if(d.ShowDialog(this)!=true)return;var visible=(Inspecting?InspectionVisible():Visible()).ToArray();var lo=w.Lo;var hi=w.Hi;try{int n=await Task.Run(()=>v.WriteCsv(d.FileName,visible,lo,hi));Status.Text=$"图窗导出完成：{n:N0} 行";}catch(Exception ex){Status.Text=ex.Message;}}
}
