using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Imts.Desktop;

internal static class DesktopEntry {
    static readonly Stopwatch Clock=Stopwatch.StartNew();
    static string? logPath;
    static bool reported;

    [STAThread]
    public static int Main(string[] args) {
        try {
            var overridePath=Environment.GetEnvironmentVariable("IMTS_STARTUP_LOG_PATH");
            logPath=string.IsNullOrWhiteSpace(overridePath)?Path.Combine(Path.GetTempPath(),"IMTS_Startup.log"):overridePath;
            try {if(new FileInfo(logPath).Length>256*1024)File.WriteAllText(logPath,"");}catch{}
            bool safe=args.Contains("--safe-start",StringComparer.OrdinalIgnoreCase);
            string? input=args.FirstOrDefault(a=>!a.StartsWith("--",StringComparison.Ordinal));
            Mark("MANAGED_ENTRY",$"version={typeof(DesktopEntry).Assembly.GetName().Version}; OS={Environment.OSVersion.Version}; osArch={RuntimeInformation.OSArchitecture}; processArch={RuntimeInformation.ProcessArchitecture}; runtime={RuntimeInformation.FrameworkDescription}; interactive={Environment.UserInteractive}; config={(safe?"off":"on")}; renderer={(safe?"software":"default")}; autoOpen={input is not null}");
            var app=new App{ShutdownMode=ShutdownMode.OnMainWindowClose};
            app.DispatcherUnhandledException+=(_,e)=>{e.Handled=true;Fatal(e.Exception);app.Shutdown(1);};
            app.InitializeComponent();
            Mark("APPLICATION_INITIALIZED");
            if(safe)RenderOptions.ProcessRenderMode=RenderMode.SoftwareOnly;
            Mark("WINDOW_CONSTRUCT_BEGIN");
            var config=safe?null:Path.Combine(AppContext.BaseDirectory,"IMTS_显示配置.json");
            var window=new MainWindow(config);
            Mark("WINDOW_CONSTRUCT_END");
            app.MainWindow=window;
            window.SourceInitialized+=(_,_)=>Mark("WINDOW_HANDLE_CREATED");
            window.Loaded+=(_,_)=>Mark("WINDOW_LOADED");
            window.ContentRendered+=FirstFrame;
            window.Show();
            Mark("SHOW_RETURNED");
            if(input is not null)window.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(async()=>{Mark("LOAD_LOG_BEGIN");await window.LoadStartupInput(input);Mark("LOAD_LOG_END");}));
            int result=app.Run();
            Mark("EXIT",result.ToString());
            return result;

            void FirstFrame(object? sender,EventArgs e){window.ContentRendered-=FirstFrame;Mark("FRAME_RENDERED",$"visible={window.IsVisible}; state={window.WindowState}");}
        }catch(Exception ex){Fatal(ex);return 1;}
    }
    static void Fatal(Exception ex){
        Mark("FATAL",ex.ToString());
        if(reported)return;reported=true;
        try {MessageBox.Show($"程序无法启动或发生未处理错误。\n\n{ex.GetType().Name}: {ex.Message}\n\n启动诊断日志：{logPath??"无法创建"}","IMTS 启动诊断",MessageBoxButton.OK,MessageBoxImage.Error);}catch{}
    }
    internal static void Mark(string stage,string? details=null){
        try {if(logPath is not null)File.AppendAllText(logPath,$"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} PID={Environment.ProcessId} +{Clock.ElapsedMilliseconds}ms {stage}{(details is null?"":" "+details)}{Environment.NewLine}");}catch{}
    }
}

