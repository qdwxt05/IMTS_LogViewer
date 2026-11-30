using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Imts.Desktop;

public partial class TimeWheelPicker : UserControl {
    static readonly Brush SelectedBackground=new SolidColorBrush(Color.FromRgb(238,241,255));
    static readonly Brush SelectedText=new SolidColorBrush(Color.FromRgb(0,81,217));
    static readonly Brush OtherText=new SolidColorBrush(Color.FromRgb(91,101,115));
    static readonly string[] Units=["时","分","秒"];
    readonly int[] values=new int[3];
    readonly Button[,] options=new Button[3,7];
    bool displaying;
    public event Action? TimeCompleted;
    public event Action? InvalidInput;
    public TimeWheelPicker(){
        InitializeComponent();
        for(int column=0;column<3;column++){
            int c=column;
            var wheel=new StackPanel{Margin=new Thickness(2,0,2,0)};
            wheel.Children.Add(new TextBlock{Text=Units[c],HorizontalAlignment=HorizontalAlignment.Center,Margin=new Thickness(0,0,0,3)});
            wheel.PreviewMouseWheel+=(_,e)=>{Shift(c,-Math.Sign(e.Delta)*Math.Max(1,Math.Abs(e.Delta)/120));e.Handled=true;};
            wheel.PreviewKeyDown+=(_,e)=>{
                if(e.Key is not (Key.Up or Key.Down))return;
                Shift(c,e.Key==Key.Up?-1:1);options[c,3].Focus();e.Handled=true;
            };
            for(int row=0;row<7;row++){
                int offset=row-3;
                var button=new Button{FontSize=16,Margin=new Thickness(0,1,0,1),Padding=new Thickness(0,3,0,3),
                    Background=offset==0?SelectedBackground:Brushes.Transparent,
                    Foreground=offset==0?SelectedText:OtherText,BorderBrush=Brushes.Transparent};
                button.Click+=(_,_)=>{Shift(c,offset);options[c,3].Focus();};
                options[c,row]=button;wheel.Children.Add(button);
            }
            WheelColumns.Children.Add(wheel);
        }
        ClockText.TextChanged+=(_,_)=>{if(!displaying&&TryRead(out _))TimeCompleted?.Invoke();};
        ClockText.LostKeyboardFocus+=(_,_)=>{if(!displaying&&!TryRead(out _))InvalidInput?.Invoke();};
        ClockText.PreviewKeyDown+=(sender,e)=>{if(e.Key==Key.Enter){if(!TryRead(out _))InvalidInput?.Invoke();e.Handled=true;}};
        ClockPopup.Opened+=(_,_)=>options[0,3].Focus();
        IsVisibleChanged+=(_,e)=>{if(e.NewValue is false)ClockPopup.IsOpen=false;};
    }
    public string Text {get=>ClockText.Text;set=>ClockText.Text=value;}
    public void SetLabel(string label){AutomationProperties.SetName(ClockText,label);AutomationProperties.SetName(OpenButton,$"选择{label}");}
    public bool TryRead(out TimeSpan time)=>TimeSpan.TryParseExact(Text.Trim(),@"hh\:mm\:ss",CultureInfo.InvariantCulture,out time);
    public void ShowValue(DateTime? value){
        string next=value?.ToString("HH:mm:ss",CultureInfo.InvariantCulture)??"";
        displaying=true;
        try {ClockPopup.IsOpen=false;if(Text!=next)Text=next;}
        finally {displaying=false;}
    }
    static int Wrap(int value,int count)=>(value%count+count)%count;
    void Shift(int column,int delta){values[column]=Wrap(values[column]+delta,column==0?24:60);Paint(column);}
    void Paint(int c){
        for(int r=0;r<7;r++){
            string text=Wrap(values[c]+r-3,c==0?24:60).ToString("00",CultureInfo.InvariantCulture);
            options[c,r].Content=text;
            AutomationProperties.SetName(options[c,r],$"{text}{Units[c]}{(r==3?"，当前值":"")}");
        }
    }
    void SetWheel(TimeSpan time){values[0]=time.Hours;values[1]=time.Minutes;values[2]=time.Seconds;for(int c=0;c<3;c++)Paint(c);}
    void OpenClock(object sender,RoutedEventArgs e){SetWheel(TryRead(out var time)?time:TimeSpan.Zero);ClockPopup.IsOpen=true;}
    void NowClock(object sender,RoutedEventArgs e)=>SetWheel(DateTime.Now.TimeOfDay);
    void CommitClock(object sender,RoutedEventArgs e){
        string selected=new TimeSpan(values[0],values[1],values[2]).ToString(@"hh\:mm\:ss",CultureInfo.InvariantCulture);
        if(Text==selected)TimeCompleted?.Invoke();else Text=selected;
        CloseClock();
    }
    void CloseClock(){ClockPopup.IsOpen=false;ClockText.Focus();}
    void ClockKey(object sender,KeyEventArgs e){if(e.Key==Key.Escape){CloseClock();e.Handled=true;}}
}
