using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows.Forms;

internal static class Launcher
{
    private const string Title = "SSH 日志下载器";

    [STAThread]
    private static int Main()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var executable = Path.GetFullPath(assembly.Location);
        var tempParent = Path.GetFullPath(Path.GetTempPath());
        var temp = Path.GetFullPath(Path.Combine(tempParent, "SSHLogDownloader-" + Guid.NewGuid().ToString("N")));
        if (!String.Equals(Path.GetDirectoryName(temp), tempParent.TrimEnd(Path.DirectorySeparatorChar),
                           StringComparison.OrdinalIgnoreCase))
            return 1;
        bool created = false;
        try
        {
            Directory.CreateDirectory(temp);
            created = true;
            using (var payload = assembly.GetManifestResourceStream("Runtime.zip"))
            {
                if (payload == null) throw new InvalidDataException("找不到应用运行文件");
                using (var zip = new ZipArchive(payload, ZipArchiveMode.Read)) zip.ExtractToDirectory(temp);
            }
            var options = new ProcessStartInfo
            {
                FileName = Path.Combine(temp, "pythonw.exe"),
                Arguments = "-E -s -B \"" + Path.Combine(temp, "app.py") + "\"",
                WorkingDirectory = temp,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            options.EnvironmentVariables["SINSEGYE_LOG_DOWNLOADER_EXE"] = executable;
            var logs = Environment.GetEnvironmentVariable("SINSEGYE_LOG_DOWNLOADER_LOGS");
            if (String.IsNullOrWhiteSpace(logs))
                logs = Path.Combine(Path.GetDirectoryName(executable), "Logs");
            options.EnvironmentVariables["SINSEGYE_LOG_DOWNLOADER_LOGS"] = logs;
            options.EnvironmentVariables.Remove("TCL_LIBRARY");
            options.EnvironmentVariables.Remove("TK_LIBRARY");
            using (var app = Process.Start(options))
            {
                if (app == null) throw new InvalidOperationException("启动窗口失败");
                app.WaitForExit();
                if (app.ExitCode != 0)
                    throw new InvalidOperationException("窗口进程退出，错误码 " + app.ExitCode);
            }
            return 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show("无法启动：" + ex.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        finally
        {
            try
            {
                if (created && Directory.Exists(temp) &&
                    (File.GetAttributes(temp) & FileAttributes.ReparsePoint) == 0)
                    Directory.Delete(temp, true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
