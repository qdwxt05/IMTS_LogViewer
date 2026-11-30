using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Imts;

namespace Imts.Desktop;

public partial class CalendarRangePicker : UserControl {
    DataView? data;
    TrendWindow? window;
    double lo=double.NaN,hi=double.NaN;
    bool updatingInputs;
    public event Action? RangeApplied;

    public CalendarRangePicker(){
        InitializeComponent();
        StartTime.SetLabel("开始时间");EndTime.SetLabel("结束时间");
        StartDate.SelectedDateChanged+=(_,_)=>Apply();EndDate.SelectedDateChanged+=(_,_)=>Apply();
        StartTime.TimeCompleted+=Apply;EndTime.TimeCompleted+=Apply;
        StartTime.InvalidInput+=ClockError;EndTime.InvalidInput+=ClockError;
    }

    public void Sync(DataView? source,TrendWindow? viewport){
        bool changed=!ReferenceEquals(window,viewport)||lo!=(viewport?.Lo??0)||hi!=(viewport?.Hi??0)||
            (data?.Blocks.Length>0)!=(source?.Blocks.Length>0);
        data=source;window=viewport;lo=viewport?.Lo??0;hi=viewport?.Hi??0;
        IsEnabled=data?.Blocks.Length>0&&window is not null;
        if(!changed)return; // A ruler move or redraw must not overwrite entered values.
        var bounds=data?.VisibleCalendarRange(lo,hi);
        updatingInputs=true;
        try {Show(StartDate,StartTime,bounds?.First);Show(EndDate,EndTime,bounds?.Last);}
        finally {updatingInputs=false;}
        Error(bounds is null&&IsEnabled?"当前图窗内没有采样，可重新选择日期和时间。":"");
    }

    void CalendarOnly(object sender,RoutedEventArgs e){
        var picker=(DatePicker)sender;picker.ApplyTemplate();
        if(picker.Template.FindName("PART_TextBox",picker) is DatePickerTextBox input)input.IsReadOnly=true;
    }
    static void Show(DatePicker date,TimeWheelPicker time,DateTime? value){
        if(date.SelectedDate!=value?.Date)date.SelectedDate=value?.Date;
        if(value.HasValue&&date.DisplayDate.Date!=value.Value.Date)date.DisplayDate=value.Value.Date;
        time.ShowValue(value);
    }
    void Error(string message){RangeError.Text=message;RangeError.Visibility=message.Length==0?Visibility.Collapsed:Visibility.Visible;}
    void ClockError(){if(IsEnabled&&!updatingInputs)Error("时间请输入 HH:mm:ss（24 小时制）。");}
    void Apply(){
        if(updatingInputs||data is null||window is null||!IsEnabled)return;
        if(StartDate.SelectedDate is not {} a||EndDate.SelectedDate is not {} z){Error("请选择开始和结束日期。");return;}
        if(!StartTime.TryRead(out var start)||!EndTime.TryRead(out var end)){ClockError();return;}
        var firstTime=a+start;var lastTime=z+end;
        if(firstTime>lastTime){
            if(firstTime>DateTime.MaxValue.AddMinutes(-1)){Error("开始时间过晚，无法将结束时间延后 1 分钟。");return;}
            lastTime=firstTime.AddMinutes(1);
            updatingInputs=true;
            try {Show(EndDate,EndTime,lastTime);}
            finally {updatingInputs=false;}
        }
        if(!data.TryCalendarWindow(firstTime,lastTime,out long first,out long last,out string error)){Error(error);return;}
        window.SetSamples(first,last);
        // Keep the requested endpoints, even if data ends before the corrected minute.
        // A subsequent chart zoom or pan will display the actual viewport again.
        lo=window.Lo;hi=window.Hi;
        Error("");
        RangeApplied?.Invoke();
    }
}
