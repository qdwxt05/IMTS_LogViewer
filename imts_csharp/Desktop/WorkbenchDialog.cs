using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
namespace Imts.Desktop;

// Product dialogs share the workbench palette and typography. File/folder selection remains native.
internal sealed class WorkbenchDialog : Window {
    readonly StackPanel body=new();
    readonly Button accept;
    public WorkbenchDialog(Window owner,string title,string action,bool defaultAccept=true){
        Owner=owner;Title=title;Width=368;SizeToContent=SizeToContent.Height;
        ResizeMode=ResizeMode.NoResize;WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
        FontFamily=owner.FontFamily;FontSize=owner.FontSize;Background=(Brush)FindResource("WorkbenchBackground");
        var layout=new StackPanel{Margin=new(16)};
        layout.Children.Add(new Border{Background=Brushes.White,BorderBrush=(Brush)FindResource("Border"),BorderThickness=new(1),CornerRadius=new(8),Padding=new(14),Child=body});
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new(0,12,0,0)};
        accept=new Button{Content=action,IsDefault=defaultAccept,Style=(Style)FindResource(defaultAccept?"PrimaryButton":"SoftButton"),Padding=new(14,6,14,6)};
        accept.Click+=(_,_)=>DialogResult=true;
        buttons.Children.Add(accept);buttons.Children.Add(new Button{Content="取消",IsCancel=true,IsDefault=!defaultAccept,Padding=new(14,6,14,6),Margin=new(0)});
        layout.Children.Add(buttons);Content=layout;
    }
    public static bool Confirm(Window owner,string title,string message,string action){
        var dialog=new WorkbenchDialog(owner,title,action,false);
        dialog.body.Children.Add(new TextBlock{Text=message,TextWrapping=TextWrapping.Wrap});
        return dialog.ShowDialog()==true;
    }
    public static string? Edit(Window owner,string title,string value,bool color=false){
        var dialog=new WorkbenchDialog(owner,title,"确定");
        dialog.body.Children.Add(new TextBlock{Text=color?"选择颜色，或输入 #RRGGBB":"分图名称",Foreground=(Brush)dialog.FindResource("Muted"),Margin=new(0,0,0,6)});
        var input=new TextBox{Text=value,MaxLength=color?7:80,Height=30,Padding=new(8,0,8,0)};
        dialog.body.Children.Add(input);
        if(color){
            var palette=new UniformGrid{Columns=8,Margin=new(0,10,0,0)};
            foreach(var hex in new[]{"#0565BE","#B54708","#008267","#9B30AE","#C32A49","#007A94","#69550E","#4149C1","#AC376A","#186639","#263752","#917114","#5C2380","#426B00","#AD472D","#22547B"}){
                var swatch=new Button{Background=(Brush)new BrushConverter().ConvertFromString(hex)!,Height=24,ToolTip=hex,Margin=new(2.5),Padding=new(0),BorderThickness=new(0)};
                System.Windows.Automation.AutomationProperties.SetName(swatch,hex);swatch.Click+=(_,_)=>input.Text=hex;palette.Children.Add(swatch);
            }
            dialog.body.Children.Add(palette);
        }
        void Validate()=>dialog.accept.IsEnabled=color?System.Text.RegularExpressions.Regex.IsMatch(input.Text,"^#[0-9a-fA-F]{6}$"):!string.IsNullOrWhiteSpace(input.Text);
        input.TextChanged+=(_,_)=>Validate();Validate();dialog.Loaded+=(_,_)=>{input.Focus();input.SelectAll();};
        return dialog.ShowDialog()==true?input.Text.Trim():null;
    }
}
