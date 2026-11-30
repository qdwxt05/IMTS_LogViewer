using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Imts;

namespace Imts.Desktop;
public partial class MainWindow {
    static readonly string[] InspectionGroups=["线体 1 PDO","线体 2 PDO","动子","工位","入口","出口","线体与通讯","系统"];
    enum Coverage { Missing, Zero, Present }
    sealed class InspectionSection(string name,bool expanded):INotifyPropertyChanged {
        public string Name {get;}=name;
        public bool Expanded {get;set;}=expanded;
        public List<MonitorItem> Items {get;}=[];
        public bool? AllShown=>Items.All(i=>i.Shown)?true:Items.Any(i=>i.Shown)?null:false;
        public void Refresh()=>PropertyChanged?.Invoke(this,new(nameof(AllShown)));
        public event PropertyChangedEventHandler? PropertyChanged;
    }
    sealed class InspectionRow:INotifyPropertyChanged {
        readonly MonitorItem item;
        public InspectionSection Section {get;}
        public InspectionRow(MonitorItem item,InspectionSection section){
            this.item=item;Section=section;
            item.PropertyChanged+=(_,e)=>{if(e.PropertyName==nameof(MonitorItem.Shown))Changed(nameof(Shown));};
        }
        public string Label=>item.Signal.DisplayName;
        public string Key=>item.Signal.Key;
        public string Description=>$"{Label}\n{Key}";
        public Brush Color=>TrendPlot.Ink(item);
        public bool Shown {get=>item.Shown;set=>item.Shown=value;}
        public Coverage? DataState {get;private set;}
        public string State=>DataState switch{Coverage.Present=>"有数据",Coverage.Zero=>"全零",Coverage.Missing=>"无有效数据",_=>"读取中"};
        public string StateHint=>DataState switch{
            Coverage.Present=>"当前数据源有有效样本，且至少有一个非零值。",
            Coverage.Zero=>"当前数据源有有效样本，但有效值均为 0。",
            Coverage.Missing=>"当前数据源没有这个变量的有效样本，与是否勾选无关。",
            _=>"正在检查当前数据源。"
        };
        public string Value {get;private set;}="—";
        public void UpdateState(Coverage state){DataState=state;Changed(nameof(State));Changed(nameof(StateHint));}
        public void UpdateValue(Sample? sample){string next=sample is null?"—":Format(sample.Value(item.Signal));if(next!=Value){Value=next;Changed(nameof(Value));}}
        void Changed(string name)=>PropertyChanged?.Invoke(this,new(name));
        public event PropertyChangedEventHandler? PropertyChanged;
    }
    readonly Dictionary<string,bool> inspectionChecks=[];
    bool inspectionReady;
    DataView? inspectionView;
    TrendWindow? inspectionRange;
    MonitorPanel? inspectionPanel;
    InspectionRow[] inspectionRows=[];
    InspectionSection[] inspectionSections=[];
    bool settingInspectionChecks;
    Dictionary<string,Coverage> inspectionState=[];
    string? inspectionCategory;
    CancellationTokenSource? inspectionRead;
    Task? inspectionLoad;
    bool Inspecting=>GroupNav?.IsChecked==true;
    DataView? ActiveData=>Inspecting?inspectionView:view;
    TrendWindow? ActiveRange=>Inspecting?inspectionRange:range;
    void InitializeInspection(){
        InspectionPicker.ItemsSource=InspectionGroups;
        InspectionPicker.SelectedIndex=0;
        InspectionCalendarRange.RangeApplied+=RenderInspection;
        InspectionPlot.Changed+=RefreshInspectionValues;
    }
    void InspectionChanged(object sender,SelectionChangedEventArgs e){if(Inspecting)_=LoadInspection();}
    void ResetInspection(){
        inspectionReady=false;
        inspectionChecks.Clear();
        ClearInspection("未打开日志");
    }
    void InvalidateInspection(){ClearInspection("等待选择类别");if(Inspecting)_=LoadInspection();}
    void CancelInspection(){
        inspectionRead?.Cancel();inspectionRead=null;inspectionLoad=null;
    }
    void ClearInspection(string message){
        CancelInspection();
        if(inspectionPanel is {} old)old.PropertyChanged-=InspectionChecksChanged;
        inspectionPanel=null;inspectionView=null;inspectionRange=null;inspectionRows=[];inspectionSections=[];inspectionState=[];inspectionCategory=null;
        InspectionList.ItemsSource=null;
        InspectionTime.Text="未载入采样";
        InspectionCalendarRange?.Sync(null,null);
        InspectionEmpty.Text=message;InspectionEmpty.ToolTip=null;InspectionEmpty.Visibility=Visibility.Visible;
        InspectionPlot.Set(null,null,[]);
        UpdateTrendButtons();
    }
    Task LoadInspection(){
        if(!Inspecting||!inspectionReady||catalog is not {} source||directoryScan is not {} scan||InspectionPicker.SelectedItem is not string group)return Task.CompletedTask;
        if(inspectionCategory==group){
            if(inspectionRead is not null&&inspectionLoad is not null)return inspectionLoad;
            if(inspectionView is not null)return Task.CompletedTask;
        }
        ClearInspection("正在读取变量…");
        inspectionCategory=group;
        var specs=SignalDirectory.Inspect(scan,panels.SelectMany(p=>p.Items).Select(i=>i.Signal),group);
        bool grouped=SignalDirectory.HasDeviceIds(group);
        var defaultSection=specs.FirstOrDefault(section=>section.ObservedId)??specs[^1];
        var panel=new MonitorPanel(group);
        var rows=new List<InspectionRow>();
        var sections=new List<InspectionSection>();
        foreach(var spec in specs){
            bool selected=ReferenceEquals(spec,defaultSection);
            var section=new InspectionSection(spec.Name,selected);
            foreach(var signal in spec.Signals){
                panel.Add(signal);
                var item=panel.Items[^1];
                bool shown=grouped?selected:!SignalDirectory.IsPdo(signal.Field)||int.Parse(signal.Field.Name[^2..],System.Globalization.CultureInfo.InvariantCulture)<4;
                item.Shown=inspectionChecks.GetValueOrDefault(signal.Key,shown);
                section.Items.Add(item);rows.Add(new InspectionRow(item,section));
            }
            if(grouped&&section.Items.Any(i=>i.Shown))section.Expanded=true;
            sections.Add(section);
        }
        inspectionPanel=panel;
        inspectionRows=rows.ToArray();inspectionSections=sections.ToArray();
        var sourceView=new ListCollectionView(inspectionRows);
        if(grouped)sourceView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(InspectionRow.Section)));
        InspectionList.ItemsSource=sourceView;
        var signals=specs.SelectMany(section=>section.Signals).ToArray();
        panel.PropertyChanged+=InspectionChecksChanged;
        var request=new CancellationTokenSource();inspectionRead=request;
        return inspectionLoad=ReadInspection(source,SelectedSource,SelectedPiece,signals,request);
    }
    async Task ReadInspection(LogCatalog source,string? file,int? piece,Signal[] signals,CancellationTokenSource request){
        var token=request.Token;
        try{
            var result=await Task.Run(()=>{
                var built=DataView.Build(source,file,signals,token,piece,compactConstants:true);
                var states=signals.ToDictionary(s=>s.Key,_=>Coverage.Missing);
                foreach(var block in built.Blocks)foreach(var (key,lazy) in block.Index){
                    token.ThrowIfCancellationRequested();
                    // Warm every trace so toggling a checkbox does not decode or index it on the UI thread.
                    var trace=lazy.Value;
                    if(states[key]==Coverage.Present||trace.Runs.Length==0)continue;
                    var (min,max)=trace.Range(0,block.Piece.Count-1);
                    var values=block.Values[key];
                    states[key]=values[min]==0&&values[max]==0?Coverage.Zero:Coverage.Present;
                }
                return (built,states);
            },token);
            token.ThrowIfCancellationRequested();
            inspectionView=result.built;inspectionState=result.states;
            inspectionRange=new(inspectionView.Lo,inspectionView.Hi,inspectionView.Snapshot?inspectionView.Hi:inspectionView.Lo);
            foreach(var row in inspectionRows)row.UpdateState(inspectionState[row.Key]);
            RenderInspection();
        }catch(OperationCanceledException)when(token.IsCancellationRequested){}
        catch(Exception ex){if(!token.IsCancellationRequested){
            InspectionEmpty.Text="读取失败";InspectionEmpty.ToolTip=ex.Message;
            Status.Text=$"分类读取失败：{ex.Message}";
        }}finally{if(ReferenceEquals(inspectionRead,request))inspectionRead=null;request.Dispose();}
    }
    void InspectionGroupLoaded(object sender,RoutedEventArgs e){
        if(sender is GroupCheckBox box)box.ToggleMembers=()=>{
            if(box.DataContext is CollectionViewGroup{ Name:InspectionSection section })ToggleInspectionSection(section);
        };
    }
    void ToggleInspectionSection(InspectionSection section){
        if(inspectionPanel is not {} panel||!inspectionSections.Contains(section))return;
        bool show=section.AllShown!=true;
        settingInspectionChecks=true;
        try{foreach(var item in section.Items)item.Shown=show;}
        finally{settingInspectionChecks=false;}
        UpdateInspectionChecks(panel);
    }
    void InspectionChecksChanged(object? sender,PropertyChangedEventArgs e){
        if(settingInspectionChecks||sender is not MonitorPanel p||!ReferenceEquals(p,inspectionPanel))return;
        UpdateInspectionChecks(p);
    }
    void UpdateInspectionChecks(MonitorPanel panel){
        foreach(var item in panel.Items)inspectionChecks[item.Signal.Key]=item.Shown;
        foreach(var section in inspectionSections)section.Refresh();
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
    void RefreshInspectionValues(){
        InspectionCalendarRange?.Sync(inspectionView,inspectionRange);
        var hit=inspectionView?.Find(inspectionRange?.Cursor??0);
        InspectionTime.Text=inspectionView is {} data&&inspectionRange is {} time&&data.Blocks.Length>0?
            hit is null?$"{data.Time(time.Cursor)}   ·   无采样":$"{data.Time(time.Cursor)}   ·   {hit.Name}   ·   行 {hit.Row:N0}   ·   nSeq {hit.Sequence}   ·   PLC {Layout.LocalTime(hit.Block.Seconds[hit.Index])}":"未载入采样";
        foreach(var row in inspectionRows)row.UpdateValue(hit);
    }
    void RenderActivePlot(){if(Inspecting)RenderInspection();else Render();}
    void UpdateTrendButtons(){
        if(FullButton is null||CsvButton is null||TailButton is null)return;
        var data=ActiveData;
        FullButton.IsEnabled=CsvButton.IsEnabled=!busy&&data?.Blocks.Length>0;
        TailButton.IsEnabled=!busy&&data?.Blocks.Length>0&&data.Period.HasValue;
    }
}
