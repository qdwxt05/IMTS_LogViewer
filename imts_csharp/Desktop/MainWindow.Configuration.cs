using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Imts;
using Microsoft.Win32;

namespace Imts.Desktop;
public partial class MainWindow {
    readonly string? configPath;
    bool configReady;
    static readonly JsonSerializerOptions ConfigJson=new(){WriteIndented=true,PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    sealed record SavedSignal(string Key,string? Color,bool Shown);
    sealed record SavedPanel(string Name,bool Expanded,SavedSignal[] Channels,string? Group=null);
    sealed record DisplayConfig(int Version,SavedPanel[] Panels,int Target,bool EventsRight,double SidebarWidth,double DirectoryRatio,double RightSize,double BottomSize,bool Seeded,string? SshAddress=null,string? SshRemoteRoot=null,string? SshLocalRoot=null,int? SshThreads=null);
    static string? ValidColor(string? value)=>value is not null&&Regex.IsMatch(value,"^#[0-9a-fA-F]{6}$")?value:null;
    DisplayConfig CaptureConfiguration(){
        var total=DirectoryRow.ActualHeight+MonitorRow.ActualHeight;
        var height=directoryExpandedHeight??DirectoryRow.Height;
        var ratio=directoryExpandedHeight is null&&total>0?DirectoryRow.ActualHeight/total:height.Value/(height.Value+MonitorRow.Height.Value);
        bool right=eventsRight;
        return new(2,panels.Select(p=>new SavedPanel(p.Name,expanded.GetValueOrDefault(p,true),p.Items.Select(i=>new SavedSignal(i.Signal.Key,i.CustomColor,i.Shown)).ToArray(),p.Group)).ToArray(),
            Math.Max(0,PanelPicker.SelectedIndex),right,SidebarColumn.Width.Value,ratio,
            right&&!eventsCollapsed?Math.Max(160,RightPane.Width.Value):rightSize,!right&&!eventsCollapsed?Math.Max(90,BottomPane.Height.Value):bottomSize,seeded,SshAddressBox?.Text?.Trim(),SshRemoteBox?.Text?.Trim(),sshSavedLocalRoot,SshThreadsPicker?.SelectedItem is int t?t:null);
    }
    void LoadInitialConfiguration(){
        if(configPath is not null&&File.Exists(configPath))try{var (state,ignored)=ReadConfiguration(configPath);ApplyConfiguration(state);if(ignored>0)Status.Text=$"配置中有 {ignored} 项无法映射。";}
        catch(Exception ex){DesktopEntry.Mark("CONFIG_REJECTED",$"{ex.GetType().Name}: {ex.Message}");Status.Text=$"未应用显示配置：{ex.Message}";}
        configReady=true;
        AddHandler(System.Windows.Controls.Primitives.Thumb.DragCompletedEvent,new System.Windows.Controls.Primitives.DragCompletedEventHandler((s,e)=>{if(e.Source is GridSplitter splitter){if(splitter==RightSplitter||splitter==BottomSplitter)RememberEventPaneSize();SaveConfiguration();}}));
    }
    void SaveConfiguration(){
        if(!configReady||mutating||configPath is null)return;
        string temp=configPath+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{File.WriteAllText(temp,JsonSerializer.Serialize(CaptureConfiguration(),ConfigJson));File.Move(temp,configPath,true);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){Status.ToolTip=$"无法自动保存显示配置：{ex.Message}";}
        finally {if(File.Exists(temp))try{File.Delete(temp);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }
    static (DisplayConfig State,int Ignored) ReadConfiguration(string path){
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(stream.Length>4*1024*1024)throw new InvalidDataException("配置文件过大。");
        using var doc=JsonDocument.Parse(stream);
        var root=doc.RootElement;
        if(root.TryGetProperty("schema",out var schema)&&schema.GetInt32()==1)return ReadLegacy(root.GetProperty("display"));
        var state=root.Deserialize<DisplayConfig>(ConfigJson);
        if(state is null||state.Version!=2||state.Panels is not {Length:>=1 and <=MaxPanels}||state.Panels.Any(p=>p is null||string.IsNullOrWhiteSpace(p.Name)||p.Channels is null||p.Channels.Any(c=>c is null||string.IsNullOrWhiteSpace(c.Key))))throw new InvalidDataException("不支持的显示配置格式。");
        return (state,state.Panels.Sum(p=>p.Channels.Count(c=>SignalDirectory.ResolveAny(c.Key) is null)));
    }
    static (DisplayConfig State,int Ignored) ReadLegacy(JsonElement display){
        var result=new List<SavedPanel>();int ignored=0,target=0;
        int active=display.TryGetProperty("active_panel",out var a)&&a.TryGetInt32(out int id)?id:-1;
        bool custom=display.GetProperty("custom").GetBoolean();
        var legacyPanels=display.GetProperty("panels").EnumerateArray().ToArray();
        SavedSignal Translate(string key,string? color,bool shown){var signal=SignalDirectory.ResolveAny(key);if(signal is null)ignored++;return new(signal?.Key??key,ValidColor(color),shown);}
        if(custom){
            foreach(var p in legacyPanels.Take(MaxPanels)){
                bool shown=p.GetProperty("shown").GetBoolean();
                var members=p.GetProperty("channels").EnumerateArray().Select(c=>Translate(c.GetProperty("key").GetString()!,c.GetProperty("color").GetString(),shown&&c.GetProperty("shown").GetBoolean())).ToArray();
                if(p.GetProperty("id").GetInt32()==active)target=result.Count;
                result.Add(new(p.GetProperty("name").GetString()??"分图",p.GetProperty("expanded").GetBoolean(),members));
            }
            ignored+=legacyPanels.Skip(MaxPanels).Sum(p=>p.GetProperty("channels").GetArrayLength());
        }else{
            var pdo=display.GetProperty("pdo").EnumerateArray().Select((entry,i)=>Translate($"pdo:{i/30}:{i%30}",null,entry.GetBoolean())).ToArray();
            if(display.GetProperty("split").GetBoolean()){result.Add(new("线体 1",true,pdo.Take(30).ToArray()));result.Add(new("线体 2",true,pdo.Skip(30).ToArray()));}
            else result.Add(new("PDO 趋势",true,pdo));
            if(display.TryGetProperty("extras",out var extra)){
                var list=extra.EnumerateArray().SelectMany(x=>x.GetProperty("checked").EnumerateArray()).Select(x=>Translate(x.GetString()!,null,true)).DistinctBy(x=>x.Key).ToArray();
                if(list.Length!=0)result.Add(new("设备信号",true,list));
            }
        }
        if(result.Count==0)throw new InvalidDataException("旧版配置没有分图。");
        return (new(2,result.ToArray(),target,false,363,.45,320,164,true),ignored);
    }
    void ApplyConfiguration(DisplayConfig state){
        static string? LineGroup(string? name)=>name switch{
            "线体 1" or "线体 1 PDO" or "线体0"=>"线体0",
            "线体 2" or "线体 2 PDO" or "线体1"=>"线体1",
            _=>null
        };
        var rebuilt=state.Panels.Select(saved=>{
            string? line=LineGroup(saved.Group??saved.Name);
            string? group=line??saved.Group??(saved.Name is "动子" or "工位" or "入口" or "出口" or "线体与通讯" or "系统"?saved.Name:null);
            // Rename the old stock panels, never a user-defined panel title or its saved channels.
            string name=line is not null&&LineGroup(saved.Name)==line?line:saved.Name;
            var panel=new MonitorPanel(name,group);
            foreach(var m in saved.Channels)if(SignalDirectory.ResolveAny(m.Key,catalog?.Layout) is {} s&&panel.Add(s)){
                panel.Items[^1].Shown=m.Shown;panel.Items[^1].SetColor(ValidColor(m.Color));
            }
            return panel;
        }).ToArray();
        mutating=true;
        try{
            foreach(var p in panels)p.PropertyChanged-=PanelPropertyChanged;
            panels.Clear();expanded.Clear();
            for(int i=0;i<rebuilt.Length;i++){var p=rebuilt[i];panels.Add(p);expanded[p]=state.Panels[i].Expanded;Attach(p);}
            nextPanel=Math.Max(nextPanel,panels.Count);seeded=state.Seeded;
            PanelPicker.SelectedIndex=Math.Clamp(state.Target,0,panels.Count-1);
            SidebarColumn.Width=new(Math.Clamp(state.SidebarWidth,275,540));double ratio=Math.Clamp(state.DirectoryRatio,.20,.80);
            var configuredHeight=new GridLength(ratio,GridUnitType.Star);
            if(directoryExpandedHeight.HasValue)directoryExpandedHeight=configuredHeight;else DirectoryRow.Height=configuredHeight;
            MonitorRow.Height=new(1-ratio,GridUnitType.Star);
            rightSize=Math.Clamp(state.RightSize,160,650);bottomSize=Math.Clamp(state.BottomSize,90,450);
            eventsRight=state.EventsRight;PositionEvents();ApplySshConfiguration(state.SshAddress,state.SshRemoteRoot,state.SshLocalRoot,state.SshThreads);
            FilterDirectory();RebuildMonitor();Render();
        }finally{mutating=false;}
    }
    void BackupConfig(object s,RoutedEventArgs e){
        var dialog=new SaveFileDialog{Title="备份显示配置",Filter="JSON 文件|*.json",DefaultExt=".json",FileName=$"IMTS_配置备份_{DateTime.Now:yyyyMMdd_HHmmss}.json"};
        if(dialog.ShowDialog(this)!=true)return;
        try{using var stream=new FileStream(dialog.FileName,FileMode.CreateNew,FileAccess.Write,FileShare.None);JsonSerializer.Serialize(stream,CaptureConfiguration(),ConfigJson);Status.Text="显示配置备份完成。";}catch(Exception ex){Status.Text=$"备份失败：{ex.Message}";}
    }
    async void RestoreConfig(object s,RoutedEventArgs e){
        if(busy)return;var dialog=new OpenFileDialog{Title="恢复显示配置（支持 Python V2.0.0）",Filter="JSON 文件|*.json"};if(dialog.ShowDialog(this)!=true)return;
        try{var (state,ignored)=ReadConfiguration(dialog.FileName);ApplyConfiguration(state);SaveConfiguration();
            if(catalog is {} current){var token=StartTask("正在应用显示配置…");try{await ReadSource(current,SelectedSource,token,false,SelectedPiece,SelectedSegment);InvalidateInspection();}finally{FinishTask(token);}}
            Status.Text=ignored>0?$"配置已恢复，有 {ignored} 项旧变量无法映射。":"显示配置已恢复。";
        }catch(OperationCanceledException){}catch(Exception ex){Status.Text=$"恢复失败：{ex.Message}";}
    }
}


