using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Imts;

namespace Imts.Desktop;
public partial class MainWindow {
    static readonly string[] InspectionGroups=["线体0","线体0-动子数据","线体1","线体1-动子数据","工位","入口","出口","通讯","系统"];
    enum Coverage { Missing, Zero, Present }
    sealed class InspectionSection:INotifyPropertyChanged {
        public List<MonitorItem> Items {get;}=[];
        public bool? AllShown=>Items.Count>0&&Items.All(i=>i.Shown)?true:Items.Any(i=>i.Shown)?null:false;
        public void Refresh()=>PropertyChanged?.Invoke(this,new(nameof(AllShown)));
        public event PropertyChangedEventHandler? PropertyChanged;
    }
    sealed class InspectionMoverGroup(short id,string noun,bool expanded,Action<short,bool> onExpanded):INotifyPropertyChanged {
        bool isExpanded=expanded;
        public short Id {get;}=id;
        public string Title=>$"{noun} {Id}";
        public List<MonitorItem> Items {get;}=[];
        public bool IsExpanded {
            get=>isExpanded;
            set{if(isExpanded==value)return;isExpanded=value;onExpanded(Id,value);Changed(nameof(IsExpanded));}
        }
        public bool? AllShown=>Items.Count>0&&Items.All(i=>i.Shown)?true:Items.Any(i=>i.Shown)?null:false;
        public string SelectedSummary=>$"{Items.Count(i=>i.Shown)}/{Items.Count} 已选";
        public void Refresh(){Changed(nameof(AllShown));Changed(nameof(SelectedSummary));}
        void Changed(string name)=>PropertyChanged?.Invoke(this,new(name));
        public event PropertyChangedEventHandler? PropertyChanged;
    }
    sealed class InspectionRow:INotifyPropertyChanged {
        readonly MonitorItem item;
        public InspectionRow(MonitorItem item,InspectionMoverGroup? moverGroup=null){
            this.item=item;MoverGroup=moverGroup;
            item.PropertyChanged+=(_,e)=>{if(e.PropertyName==nameof(MonitorItem.Shown))Changed(nameof(Shown));};
        }
        public InspectionMoverGroup? MoverGroup {get;}
        public Thickness LabelMargin=>MoverGroup is null?new(4,0,2,0):new(10,0,2,0);
        public string Label=>item.Signal.DisplayName+item.Signal.SlotHint;
        public string Key=>item.Signal.Key;
        public string Description=>string.IsNullOrWhiteSpace(item.Signal.Field.Comment)?$"{item.Signal.DisplayLabel}\n{Key}":$"{item.Signal.DisplayLabel}\nPLC 注释：{item.Signal.Field.Comment}\n{Key}";
        public Brush Color=>TrendPlot.Ink(item);
        public bool Shown {get=>item.Shown;set=>item.Shown=value;}
        public Coverage? DataState {get;private set;}
        public string State=>DataState switch{Coverage.Present=>"有数据",Coverage.Zero=>"全零",Coverage.Missing=>"无有效数据",_=>"读取中"};
        public string StateCell=>DataState switch{Coverage.Present=>"",Coverage.Missing=>"无样本",_=>State};
        public string StateHint=>DataState switch{
            Coverage.Present=>"当前数据源有有效样本，且至少有一个非零值。",
            Coverage.Zero=>"当前数据源有有效样本，但有效值均为 0。",
            Coverage.Missing=>"当前数据源没有这个变量的有效样本，与是否勾选无关。",
            _=>"正在检查当前数据源。"
        };
        public string Value1 {get;private set;}="—";
        public string Value2 {get;private set;}="—";
        public void UpdateState(Coverage state){DataState=state;Changed(nameof(State));Changed(nameof(StateCell));Changed(nameof(StateHint));}
        public void UpdateValues(Sample? first,Sample? second){
            string Read(Sample? sample)=>sample is null?"—":Format(sample.Value(item.Signal));
            var a=Read(first);var b=Read(second);
            if(a!=Value1){Value1=a;Changed(nameof(Value1));}if(b!=Value2){Value2=b;Changed(nameof(Value2));}
        }
        void Changed(string name)=>PropertyChanged?.Invoke(this,new(name));
        public event PropertyChangedEventHandler? PropertyChanged;
    }
    readonly Dictionary<string,bool> inspectionChecks=[];
    readonly Dictionary<(string Group,short Id),bool> inspectionMoverExpanded=[];
    bool inspectionReady;
    DataView? inspectionView;
    TrendWindow? inspectionRange;
    MonitorPanel? inspectionPanel;
    InspectionRow[] inspectionRows=[];
    InspectionMoverGroup[] inspectionMoverGroups=[];
    InspectionSection? inspectionSection;
    bool settingInspectionChecks,settingBatchField;
    (DataView? View,double Cursor,double Passive,int Active,int Rows) inspectionDetailCache;
    Dictionary<string,Coverage> inspectionState=[];
    string? inspectionCategory;
    InspectionGroup? inspectionChart;
    readonly Dictionary<string,string> lastInspectionChart=[];
    bool settingChart;
    CancellationTokenSource? inspectionRead;
    Task? inspectionLoad;
    sealed record InspectionData(DataView View,Dictionary<string,Coverage> States,long StorageBytes);
    // Retain only recent decoded groups from the current source, with both an entry and a payload cap.
    const int InspectionCacheCount=4;
    const long InspectionCacheBytes=96L*1024*1024;
    readonly LinkedList<((string Category,string Name) Key,InspectionData Data)> inspectionCache=[];
    long inspectionCacheUsed;
    bool Inspecting=>GroupNav?.IsChecked==true;
    DataView? ActiveData=>Inspecting?inspectionView:view;
    TrendWindow? ActiveRange=>Inspecting?inspectionRange:range;
    string[] OrderedBatchFields(string category){
        string[] preferred=category switch{
            "线体0-动子数据" or "线体1-动子数据"=>["nCuPos","nCuVelocity","nTarVelocity","nRunState","nMoverId","nCurDrvID","nLastDrvID","nNextDrvID","nLeftMoveId","nrightMoveId","nLeftColliGap","nRightColliGap","fPrePos"],
            "工位"=>["nStep","nCuMoverId","bMoverArrived","bDepartureEnable","bMoverExitSta","bProcessComplete","bSafeSignal","nStationID","nTargetStationID","nTempCurMoverID","nTempTargetStaID"],
            "入口"=>["nStep","bRequestEnter","bAllowEnter","bMoverEnterLine","nImportID","nFirstMoverId","nTargetStationID","nTempTarId"],
            "出口"=>["nStep","bAllowExit","bMoverExitLine","bRequestExit_raw_unreliable","nExportID","nCuMoverId","nFirstMoverId","nTargetStationID"],
            _=>[]
        };
        var actual=SignalDirectory.CategoryMembers(catalog?.Layout,category);
        string placeholder=SignalDirectory.IsLineMoverCategory(category)?"按字段加全线…":"按字段全选…";
        return new[]{placeholder}.Concat(preferred.Where(p=>actual.Contains(p,StringComparer.Ordinal)).Concat(actual).Distinct()).ToArray();
    }
    void SyncInspectionGroups(LogCatalog source){
        var baseList=InspectionGroups.ToList();
        foreach(var f in source.Layout.Fields){
            string grp=SignalDirectory.Raw(source.Layout,f).Category;
            if(!baseList.Contains(grp,StringComparer.Ordinal))baseList.Add(grp);
        }
        string? prev=InspectionPicker.SelectedItem as string;
        settingChart=true;
        try{
            InspectionPicker.ItemsSource=baseList.ToArray();
            InspectionPicker.SelectedItem=prev is not null&&baseList.Contains(prev)?prev:baseList[0];
        }finally{settingChart=false;}
    }
    void InitializeInspection(){
        InspectionAll.ToggleMembers=ToggleInspectionSection;
        InspectionPicker.ItemsSource=InspectionGroups;
        InspectionPicker.SelectedIndex=0;
        settingBatchField=true;
        try{
            InspectionBatchFieldPicker.ItemsSource=OrderedBatchFields("线体0-动子数据");
            InspectionBatchFieldPicker.SelectedIndex=0;
        }finally{settingBatchField=false;}
        InspectionCalendarRange.RangeApplied+=RenderInspection;
        InspectionPlot.Changed+=RefreshInspectionValues;
    }
    void InspectionChanged(object sender,SelectionChangedEventArgs e){if(Inspecting&&!settingChart)_=LoadInspection();}
    void ResetInspection(){
        inspectionReady=false;
        inspectionChecks.Clear();inspectionMoverExpanded.Clear();lastInspectionChart.Clear();
        ClearInspection("未打开日志");
    }
    void InvalidateInspection(){ClearInspection("等待选择类别");if(Inspecting)_=LoadInspection();}
    void CancelInspection(){
        inspectionRead?.Cancel();inspectionRead=null;inspectionLoad=null;
    }
    void ClearInspection(string message){
        ClearChart(message);
        inspectionCache.Clear();inspectionCacheUsed=0;
        inspectionRange=null;inspectionCategory=null;
        settingChart=true;try{InspectionChartPicker.ItemsSource=null;InspectionDeviceRow.Visibility=Visibility.Collapsed;}finally{settingChart=false;}
    }
    void ClearChart(string message){
        CancelInspection();
        if(Inspecting)ClearEvents();
        inspectionDetailCache=default;
        if(inspectionPanel is {} old)old.PropertyChanged-=InspectionChecksChanged;
        inspectionPanel=null;inspectionView=null;inspectionRows=[];inspectionMoverGroups=[];inspectionSection=null;inspectionState=[];inspectionChart=null;
        InspectionAll.DataContext=null;InspectionAll.IsEnabled=false;
        InspectionMoverBar.Visibility=Visibility.Collapsed;
        InspectionList.ItemsSource=null;
        InspectionTime.Text="未载入采样";
        InspectionCalendarRange?.Sync(null,null);
        InspectionEmpty.Text=message;InspectionEmpty.ToolTip=null;InspectionEmpty.Visibility=Visibility.Visible;
        InspectionPlot.Set(null,null,[]);
        UpdateTrendButtons();
    }
    Task LoadInspection(){
        if(!Inspecting||!inspectionReady||catalog is not {} source||directoryScan is not {} scan||InspectionPicker.SelectedItem is not string group)return Task.CompletedTask;
        if(inspectionCategory!=group){
            var charts=SignalDirectory.InspectionCharts(scan,panels.SelectMany(p=>p.Items).Select(i=>i.Signal),group);
            inspectionCategory=group;
            settingChart=true;
            try{
                InspectionChartPicker.ItemsSource=charts;
                InspectionDeviceRow.Visibility=charts.Length>1?Visibility.Visible:Visibility.Collapsed;
                InspectionChartPicker.SelectedItem=charts.FirstOrDefault(c=>c.Name==lastInspectionChart.GetValueOrDefault(group))
                    ??charts.FirstOrDefault(c=>c.ObservedId)??charts.FirstOrDefault(c=>c.Signals.All(s=>s.DeviceId is null))??charts.FirstOrDefault();
            }finally{settingChart=false;}
        }
        if(InspectionChartPicker.SelectedItem is not InspectionGroup chart){
            ClearChart(SignalDirectory.IsLineMoverCategory(group)?"当前线体未发现动子数据"
                :SignalDirectory.HasDeviceIds(group)?$"当前日志未发现{SignalDirectory.DeviceNoun(group)}数据"
                :"没有可用设备图");
            return Task.CompletedTask;
        }
        if(ReferenceEquals(inspectionChart,chart)){
            if(inspectionRead is not null&&inspectionLoad is not null)return inspectionLoad;
            if(inspectionView is not null)return Task.CompletedTask;
        }
        ClearChart("正在读取变量…");
        inspectionChart=chart;lastInspectionChart[group]=chart.Name;
        var panel=new MonitorPanel(chart.Name);var section=new InspectionSection();
        bool linear=group.StartsWith("线体",StringComparison.Ordinal)&&!SignalDirectory.IsLineMoverCategory(group);
        bool lineMover=SignalDirectory.IsLineMoverCategory(group);
        bool groupedDevices=SignalDirectory.HasDeviceIds(group);
        string deviceNoun=SignalDirectory.DeviceNoun(group);
        var moverGroups=new Dictionary<short,InspectionMoverGroup>();
        short? firstDevice=null;
        if(groupedDevices){
            var ids=chart.Signals.Select(s=>s.DeviceId).OfType<short>().Distinct().ToArray();
            if(ids.Length>0)firstDevice=ids[0];
            foreach(short id in ids){
                bool open=inspectionMoverExpanded.GetValueOrDefault((group,id),id==firstDevice);
                moverGroups[id]=new(id,deviceNoun,open,(deviceId,expanded)=>inspectionMoverExpanded[(group,deviceId)]=expanded);
            }
        }
        var rows=new List<InspectionRow>(chart.Signals.Length);
        foreach(var signal in chart.Signals){
            panel.Add(signal);
            var item=panel.Items[^1];
            bool defaultShown=lineMover
                ?signal.DeviceId==firstDevice&&signal.DisplayName=="nCuPos"
                :groupedDevices
                    ?signal.DeviceId==firstDevice
                    :linear
                        ?SignalDirectory.IsPdo(signal.Field)&&signal.Key.EndsWith("pdo00",StringComparison.Ordinal)
                        :chart.ObservedId||signal.DeviceId is null;
            item.Shown=inspectionChecks.GetValueOrDefault(signal.Key,defaultShown);
            section.Items.Add(item);
            InspectionMoverGroup? moverGroup=groupedDevices&&signal.DeviceId is short id&&moverGroups.TryGetValue(id,out var found)?found:null;
            moverGroup?.Items.Add(item);
            rows.Add(new(item,moverGroup));
        }
        inspectionPanel=panel;inspectionSection=section;
        inspectionRows=rows.ToArray();
        inspectionMoverGroups=moverGroups.Values.ToArray();
        InspectionAll.DataContext=section;InspectionAll.IsEnabled=section.Items.Count>0;
        if(groupedDevices&&inspectionMoverGroups.Length>0){
            var grouped=new ListCollectionView(inspectionRows);
            grouped.GroupDescriptions.Add(new PropertyGroupDescription(nameof(InspectionRow.MoverGroup)));
            InspectionList.ItemsSource=grouped;
            InspectionMoverSummary.Text=lineMover
                ?$"{(group=="线体0-动子数据"?"线体0 槽位":"线体1 槽位")} · 共 {inspectionMoverGroups.Length} 个动子"
                :$"按编号分组 · 共 {inspectionMoverGroups.Length} 个{deviceNoun}";
            InspectionSelectAllMoversButton.Content=lineMover?"全选本线动子":$"全选全部{deviceNoun}";
            InspectionSelectAllMoversButton.ToolTip=lineMover?"将当前线体全部动子的所有变量一起加入趋势图":$"将当前全部{deviceNoun}的所有变量一起加入趋势图";
            InspectionClearMoversButton.ToolTip=lineMover?"取消勾选当前线体所有动子变量":$"取消勾选当前全部{deviceNoun}变量";
            InspectionBatchFieldPicker.ToolTip=lineMover?"一键将当前线体全部动子的同一字段加入趋势图":$"一键将当前全部{deviceNoun}的同一字段加入趋势图";
            settingBatchField=true;
            try{
                InspectionBatchFieldPicker.ItemsSource=OrderedBatchFields(group);
                InspectionBatchFieldPicker.SelectedIndex=0;
            }finally{settingBatchField=false;}
            InspectionMoverBar.Visibility=Visibility.Visible;
        }else{
            InspectionList.ItemsSource=inspectionRows;
            InspectionMoverBar.Visibility=Visibility.Collapsed;
        }
        panel.PropertyChanged+=InspectionChecksChanged;
        var key=(group,chart.Name);
        for(var node=inspectionCache.First;node is not null;node=node.Next){
            if(node.Value.Key!=key)continue;
            inspectionCache.Remove(node);inspectionCache.AddFirst(node);
            ShowInspection(node.Value.Data);
            return Task.CompletedTask;
        }
        var request=new CancellationTokenSource();inspectionRead=request;
        return inspectionLoad=ReadInspection(source,SelectedSource,SelectedPiece,SelectedSegment,key,chart.Signals,request);
    }
    async Task ReadInspection(LogCatalog source,string? file,int? piece,string? segment,(string Category,string Name) cacheKey,Signal[] signals,CancellationTokenSource request){
        var token=request.Token;
        try{
            var result=await Task.Run(()=>{
                var built=DataView.Build(source,file,signals,token,piece,compactConstants:true,segment:segment);
                var states=signals.ToDictionary(s=>s.Key,_=>Coverage.Missing);
                HashSet<double[]> countedValues=[];HashSet<TraceIndex> countedTraces=[];
                long bytes=0;
                foreach(var block in built.Blocks){
                    bytes+=4L*(block.Seconds.Length+(long)block.Millis.Length);
                    foreach(var (key,lazy) in block.Index){
                        token.ThrowIfCancellationRequested();
                        // Warm every trace so toggling a checkbox does not index it on the UI thread.
                        var trace=lazy.Value;var values=block.Values[key];
                        if(countedValues.Add(values))bytes+=8L*values.Length;
                        if(countedTraces.Add(trace))bytes+=trace.StorageBytes;
                        if(states[key]==Coverage.Present||trace.Runs.Length==0)continue;
                        states[key]=trace.IsConstant&&values[trace.Runs[0].First]==0?Coverage.Zero:Coverage.Present;
                    }
                }
                return new InspectionData(built,states,bytes);
            },token);
            token.ThrowIfCancellationRequested();
            if(!ReferenceEquals(inspectionRead,request))return;
            RememberInspection(cacheKey,result);
            ShowInspection(result);
        }catch(OperationCanceledException)when(token.IsCancellationRequested){}
        catch(Exception ex){if(!token.IsCancellationRequested){
            InspectionEmpty.Text="读取失败";InspectionEmpty.ToolTip=ex.Message;
            Status.Text=$"分类读取失败：{ex.Message}";
        }}finally{if(ReferenceEquals(inspectionRead,request))inspectionRead=null;request.Dispose();}
    }
    void RememberInspection((string Category,string Name) key,InspectionData data){
        if(data.StorageBytes>InspectionCacheBytes)return;
        while(inspectionCache.Count>=InspectionCacheCount||inspectionCacheUsed+data.StorageBytes>InspectionCacheBytes){
            inspectionCacheUsed-=inspectionCache.Last!.Value.Data.StorageBytes;inspectionCache.RemoveLast();
        }
        inspectionCache.AddFirst((key,data));inspectionCacheUsed+=data.StorageBytes;
    }
    void ShowInspection(InspectionData data){
        inspectionDetailCache=default;
        inspectionView=data.View;inspectionState=data.States;
        inspectionRange??=new(inspectionView.Lo,inspectionView.Hi,inspectionView.Snapshot?inspectionView.Hi:inspectionView.Lo,dualRulers:true,pinRulers:PinRulersButton?.IsChecked==true);
        int active=InspectionRuler2.IsChecked==true?2:1;
        inspectionRange.SelectRuler(active);
        InspectionList.Tag=active.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach(var row in inspectionRows)row.UpdateState(inspectionState[row.Key]);
        RenderInspection();
    }
    void SetInspectionShown(IEnumerable<MonitorItem> items,bool show){
        if(inspectionPanel is not {} panel)return;
        settingInspectionChecks=true;
        try{foreach(var item in items)item.Shown=show;}
        finally{settingInspectionChecks=false;}
        UpdateInspectionChecks(panel);
    }
    void ToggleInspectionSection(){
        if(inspectionSection is not {} section)return;
        SetInspectionShown(section.Items,section.AllShown!=true);
    }
    void ToggleInspectionMoverGroup(object sender,RoutedEventArgs e){
        if((sender as FrameworkElement)?.Tag is not InspectionMoverGroup group)return;
        SetInspectionShown(group.Items,group.AllShown!=true);
    }
    void InspectionMoverHeaderClick(object sender,MouseButtonEventArgs e){
        if((sender as FrameworkElement)?.Tag is not InspectionMoverGroup group)return;
        for(var cur=e.OriginalSource as DependencyObject;cur is not null&&!ReferenceEquals(cur,sender);cur=VisualTreeHelper.GetParent(cur))
            if(cur is System.Windows.Controls.Primitives.ButtonBase)return;
        group.IsExpanded=!group.IsExpanded;
    }
    void ExpandAllInspectionMovers(object sender,RoutedEventArgs e){foreach(var g in inspectionMoverGroups)g.IsExpanded=true;}
    void CollapseAllInspectionMovers(object sender,RoutedEventArgs e){foreach(var g in inspectionMoverGroups)g.IsExpanded=false;}
    void SelectAllInspectionMovers(object sender,RoutedEventArgs e){if(inspectionSection is {} s)SetInspectionShown(s.Items,true);}
    void ClearAllInspectionMovers(object sender,RoutedEventArgs e){if(inspectionSection is {} s)SetInspectionShown(s.Items,false);}
    void InspectionBatchFieldChanged(object sender,SelectionChangedEventArgs e){
        if(settingBatchField||InspectionBatchFieldPicker.SelectedIndex<=0||InspectionBatchFieldPicker.SelectedItem is not string field||inspectionPanel is not {} panel)return;
        SetInspectionShown(panel.Items.Where(i=>i.Signal.DisplayName==field),true);
        settingBatchField=true;
        try{InspectionBatchFieldPicker.SelectedIndex=0;}
        finally{settingBatchField=false;}
    }
    void InspectionChecksChanged(object? sender,PropertyChangedEventArgs e){
        if(settingInspectionChecks||sender is not MonitorPanel p||!ReferenceEquals(p,inspectionPanel))return;
        UpdateInspectionChecks(p);
    }
    void UpdateInspectionChecks(MonitorPanel panel){
        if(Inspecting)ClearEvents();
        foreach(var item in panel.Items)inspectionChecks[item.Signal.Key]=item.Shown;
        inspectionSection?.Refresh();
        foreach(var g in inspectionMoverGroups)g.Refresh();
        if(inspectionView is not null)RenderInspection();
    }
    IEnumerable<Signal> InspectionVisible()=>inspectionPanel?.Items.Where(i=>i.Shown).Select(i=>i.Signal)??[];
    void RenderInspection(){
        var groups=inspectionPanel is {} panel?new[]{panel}:[];
        InspectionPlot.Set(inspectionView,inspectionRange,groups,i=>inspectionState.GetValueOrDefault(i.Signal.Key)!=Coverage.Missing);
        bool any=InspectionVisible().Any(s=>inspectionState.GetValueOrDefault(s.Key)!=Coverage.Missing);
        InspectionEmpty.Visibility=any?Visibility.Collapsed:Visibility.Visible;
        if(!any)InspectionEmpty.Text=InspectionVisible().Any()?"已勾选变量无有效数据":"未勾选变量";
        RefreshInspectionValues();UpdateTrendButtons();
    }
    void FocusInspectionPlot(object s,RoutedEventArgs e)=>InspectionPlot.Focus();
    void SelectInspectionRuler(object s,RoutedEventArgs e){
        int active=ReferenceEquals(s,InspectionRuler2)?2:1;
        if(InspectionList is not null)InspectionList.Tag=active.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if(inspectionRange is not {} r)return;
        r.SelectRuler(active);
        InspectionPlot.InvalidateVisual();RefreshInspectionValues();
    }
    void RefreshInspectionValues(){
        InspectionCalendarRange?.Sync(inspectionView,inspectionRange);
        int active=inspectionRange?.ActiveRuler??(InspectionRuler2.IsChecked==true?2:1);
        var key=(inspectionView,inspectionRange?.Cursor??double.NaN,inspectionRange?.PassiveCursor??double.NaN,active,inspectionRows.Length);
        if(inspectionDetailCache.View is not null&&ReferenceEquals(inspectionDetailCache.View,key.inspectionView)&&inspectionDetailCache==key)return;
        inspectionDetailCache=key;
        var hit=inspectionView?.Find(inspectionRange?.Cursor??0);
        InspectionTime.Text=inspectionView is {} data&&inspectionRange is {} time&&data.Blocks.Length>0?
            hit is null?$"{data.Time(time.Cursor)}   ·   无采样":$"{data.Time(time.Cursor)}   ·   {hit.Name}   ·   行 {hit.Row:N0}   ·   nSeq {hit.Sequence}   ·   PLC {Layout.LocalTime(hit.Block.Seconds[hit.Index])}":"未载入采样";
        var other=inspectionView?.Find(inspectionRange?.PassiveCursor??0);
        if(inspectionView?.Blocks.Length>0&&inspectionRange is {} r)InspectionTime.Text=$"标尺{r.ActiveRuler} · {InspectionTime.Text}";
        var (first,second)=inspectionRange?.ActiveRuler==2?(other,hit):(hit,other);
        foreach(var row in inspectionRows)row.UpdateValues(first,second);
    }
    void RenderActivePlot(){if(Inspecting)RenderInspection();else Render();}
    void UpdateTrendButtons(){
        if(FullButton is null||CsvButton is null||TailButton is null)return;
        var data=ActiveData;
        FullButton.IsEnabled=CsvButton.IsEnabled=!busy&&data?.Blocks.Length>0;
        TailButton.IsEnabled=!busy&&data?.Blocks.Length>0&&data.Period.HasValue;
    }
}
