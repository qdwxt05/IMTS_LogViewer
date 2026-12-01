using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Imts;

namespace Imts.Desktop;

public partial class MainWindow {
    sealed record MonitorDrag(MonitorPanel Panel,MonitorItem? Item);
    readonly record struct DropSite(MonitorPanel Panel,int Boundary,double Y,double Indent);
    (MonitorDrag Drag,Point Origin)? monitorDragCandidate;
    MonitorDrag? activeMonitorDrag;
    DropSite? monitorDropSite;
    bool temporarilyFolding;

    void ArmMonitorDrag(MonitorPanel panel,MonitorItem? item,MouseButtonEventArgs e){
        if(busy||activeMonitorDrag is not null||e.ClickCount!=1||(item is not null&&Keyboard.Modifiers!=ModifierKeys.None))return;
        monitorDragCandidate=(new(panel,item),e.GetPosition(this));
    }

    void StartMonitorDrag(MouseEventArgs e){
        if(e.LeftButton!=MouseButtonState.Pressed){monitorDragCandidate=null;return;}
        if(busy||activeMonitorDrag is not null||monitorDragCandidate is not {} candidate)return;
        var p=e.GetPosition(this);
        if(Math.Abs(p.Y-candidate.Origin.Y)<SystemParameters.MinimumVerticalDragDistance&&
           Math.Abs(p.X-candidate.Origin.X)<SystemParameters.MinimumHorizontalDragDistance)return;
        e.Handled=true;
        monitorDragCandidate=null;
        var drag=activeMonitorDrag=candidate.Drag;
        monitorDropSite=null;
        var snapshot=drag.Item is null?SetMonitorGroupsCollapsed():null;
        var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(65)};
        timer.Tick+=(_,_)=>{
            var point=Mouse.GetPosition(MonitorScroll);
            if(point.X<0||point.X>MonitorScroll.ViewportWidth||point.Y<0||point.Y>MonitorScroll.ViewportHeight){ShowMonitorInsertion(null);return;}
            if(point.Y<24)MonitorScroll.ScrollToVerticalOffset(MonitorScroll.VerticalOffset-16);
            else if(point.Y>MonitorScroll.ViewportHeight-24)MonitorScroll.ScrollToVerticalOffset(MonitorScroll.VerticalOffset+16);
            else return;
            MonitorScroll.UpdateLayout();
            ShowMonitorInsertion(FindMonitorDrop(drag,point));
        };
        var effect=DragDropEffects.None;
        try {
            timer.Start();
            effect=DragDrop.DoDragDrop(MonitorScroll,new DataObject(typeof(MonitorDrag),drag),DragDropEffects.Move);
        } finally {
            timer.Stop();activeMonitorDrag=null;ShowMonitorInsertion(null);
            if(snapshot is not null)RestoreMonitorGroups(snapshot);
        }
        if(effect==DragDropEffects.Move&&monitorDropSite is {} site)ApplyMonitorDrop(drag,site);
        monitorDropSite=null;
    }

    (Expander Group,bool Open)[] SetMonitorGroupsCollapsed(){
        var snapshot=MonitorList.Children.OfType<Expander>().Select(group=>(Group:group,Open:group.IsExpanded)).ToArray();
        temporarilyFolding=true;
        foreach(var (group,_) in snapshot)group.IsExpanded=false;
        MonitorScroll.UpdateLayout();
        return snapshot;
    }
    void RestoreMonitorGroups((Expander Group,bool Open)[] snapshot){
        try {foreach(var (group,open) in snapshot)group.IsExpanded=open;}
        finally {temporarilyFolding=false;}
    }

    double MonitorY(FrameworkElement element,double y=0)=>element.TranslatePoint(new Point(0,y),MonitorScroll).Y;
    DropSite? FindMonitorDrop(MonitorDrag drag,Point p){
        if(busy||p.X<0||p.X>MonitorScroll.ViewportWidth||p.Y<0||p.Y>MonitorScroll.ViewportHeight)return null;
        var groups=MonitorList.Children.OfType<Expander>().ToArray();
        if(groups.Length==0)return null;
        if(drag.Item is null){
            for(int i=0;i<groups.Length;i++){
                var group=groups[i];
                if(p.Y<MonitorY(group,group.ActualHeight/2))return new((MonitorPanel)group.Tag,i,MonitorY(group),4);
            }
            var last=groups[^1];return new((MonitorPanel)last.Tag,groups.Length,MonitorY(last,last.ActualHeight),4);
        }
        for(int i=0;i<groups.Length;i++){
            var group=groups[i];
            // Gaps between groups belong to the preceding group; the viewport
            // below the last group is its append area.
            if(i+1<groups.Length&&p.Y>=MonitorY(groups[i+1]))continue;
            var panel=(MonitorPanel)group.Tag;
            if(!ReferenceEquals(panel,drag.Panel)&&panel.Items.Any(item=>item.Signal.Key==drag.Item.Signal.Key))return null;
            var list=memberLists[panel];
            if(!group.IsExpanded||panel.Items.Count==0)return new(panel,panel.Items.Count,MonitorY(group,group.ActualHeight),12);
            if(p.Y<MonitorY(list))return new(panel,panel.Items.Count,MonitorY(list,list.ActualHeight),14);
            for(int j=0;j<list.Items.Count;j++){
                var row=(ListBoxItem)list.Items[j];
                if(p.Y<MonitorY(row,row.ActualHeight/2))return new(panel,j,MonitorY(row),14);
            }
            return new(panel,panel.Items.Count,MonitorY(list,list.ActualHeight),14);
        }
        return null;
    }

    void ShowMonitorInsertion(DropSite? target){
        if(target is not {} site){MonitorInsertionLine.Visibility=Visibility.Collapsed;return;}
        Canvas.SetLeft(MonitorInsertionLine,site.Indent);
        Canvas.SetTop(MonitorInsertionLine,Math.Clamp(site.Y-2,0,Math.Max(0,MonitorScroll.ViewportHeight-4)));
        MonitorInsertionLine.Width=Math.Max(0,MonitorScroll.ViewportWidth-site.Indent-5);
        MonitorInsertionLine.Visibility=Visibility.Visible;
    }

    void MonitorDragOver(object sender,DragEventArgs e)=>RouteMonitorDrag(e,false);
    void MonitorDrop(object sender,DragEventArgs e)=>RouteMonitorDrag(e,true);
    void RouteMonitorDrag(DragEventArgs e,bool drop){
        if(activeMonitorDrag is not {} drag||!ReferenceEquals(e.Data.GetData(typeof(MonitorDrag)),drag))return;
        var site=FindMonitorDrop(drag,e.GetPosition(MonitorScroll));
        if(drop)monitorDropSite=site;
        ShowMonitorInsertion(drop?null:site);
        e.Effects=site.HasValue?DragDropEffects.Move:DragDropEffects.None;e.Handled=true;
    }
    void MonitorDragLeave(object sender,DragEventArgs e){
        if(activeMonitorDrag is not null){var point=e.GetPosition(MonitorScroll);if(point.X<0||point.X>=MonitorScroll.ViewportWidth||point.Y<0||point.Y>=MonitorScroll.ViewportHeight)ShowMonitorInsertion(null);}
    }

    bool ApplyMonitorDrop(MonitorDrag drag,DropSite site){
        if(busy||!panels.Contains(drag.Panel)||!panels.Contains(site.Panel))return false;
        mutating=true;
        try {
            if(drag.Item is {} item){
                if(!drag.Panel.MoveItemTo(item,site.Panel,site.Boundary))return false;
            } else {
                int from=panels.IndexOf(drag.Panel),to=site.Boundary>from?site.Boundary-1:site.Boundary;
                if(to<0||to>=panels.Count||from==to)return false;
                panels.Move(from,to);
            }
            PanelPicker.SelectedItem=drag.Item is null?drag.Panel:site.Panel;
        } finally {mutating=false;}
        FilterDirectory();RebuildMonitor();Render();SaveConfiguration();
        return true;
    }
}
