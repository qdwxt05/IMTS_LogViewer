using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows.Forms;

internal static class Launcher
{
    private const string Title = "SSH 日志下载器";

    private static string CreateRuntimeDirectory(string parent)
    {
        var root = Path.GetFullPath(parent);
        var path = Path.GetFullPath(Path.Combine(root, "SSHLogDownloader-" + Guid.NewGuid().ToString("N")));
        if (!String.Equals(Path.GetDirectoryName(path).TrimEnd(Path.DirectorySeparatorChar),
                           root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("无法确定运行目录");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string PrepareRuntimeDirectory(string executableDirectory)
    {
        try { return CreateRuntimeDirectory(Path.GetTempPath()); }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }
        // The portable EXE can use its own writable folder if Windows TEMP is unavailable.
        return CreateRuntimeDirectory(executableDirectory);
    }

    [STAThread]
    private static int Main()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var executable = Path.GetFullPath(assembly.Location);
        string temp = null;
        try
        {
            temp = PrepareRuntimeDirectory(Path.GetDirectoryName(executable));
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
                if (temp != null && Directory.Exists(temp) &&
                    (File.GetAttributes(temp) & FileAttributes.ReparsePoint) == 0)
                    Directory.Delete(temp, true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
