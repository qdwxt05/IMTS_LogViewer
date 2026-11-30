using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

internal static class Launcher
{
    // Convert an argument to the quoting expected by Windows CommandLineToArgvW.
    private static string Quote(string arg)
    {
        var text = new StringBuilder();
        text.Append('"');
        int slashes = 0;
        foreach (char ch in arg)
        {
            if (ch == '\\') { slashes++; continue; }
            text.Append('\\', ch == '"' ? slashes * 2 + 1 : slashes);
            text.Append(ch);
            slashes = 0;
        }
        text.Append('\\', slashes * 2);
        return text.Append('"').ToString();
    }

    private static void Unpack(string directory)
    {
        string root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
        using (Stream payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("IMTS.Payload"))
        using (var zip = new ZipArchive(payload, ZipArchiveMode.Read))
        {
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                string file = Path.GetFullPath(Path.Combine(root, entry.FullName));
                if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase)) {
                    throw new InvalidDataException("Invalid packaged path: " + entry.FullName);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var input = entry.Open()) { input.CopyTo(output); }
            }
        }
    }

    private static string StartupLog(string[] args)
    {
        foreach (string arg in args)
        {
            if (arg == "--") break;
            if (arg != "--diagnostic") continue;
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (String.IsNullOrEmpty(local)) local = Path.GetTempPath();
            return Path.Combine(local, "IMTS", "Diagnostics", String.Format("Startup-{0:yyyyMMdd-HHmmss}-{1}.log",
                DateTime.Now, Process.GetCurrentProcess().Id));
        }
        return null;
    }

    private static void Log(string path, string message)
    {
        if (path == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.AppendAllText(path, DateTime.Now.ToString("o") + " launcher: " + message + Environment.NewLine);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        string temp = Path.Combine(Path.GetTempPath(), "IMTS_" + Guid.NewGuid().ToString("N"));
        string log = StartupLog(args);
        try
        {
            Log(log, "entry; OS " + Environment.OSVersion + "; 64-bit=" + Environment.Is64BitProcess);
            Directory.CreateDirectory(temp);
            Unpack(temp);
            Log(log, "runtime and app unpacked");
            var launch = new ProcessStartInfo();
            launch.FileName = Path.Combine(temp, "pythonw.exe");
            launch.UseShellExecute = false;
            launch.CreateNoWindow = true;
            launch.WorkingDirectory = Environment.CurrentDirectory;
            launch.EnvironmentVariables["IMTS_RELEASE_DIR"] = AppDomain.CurrentDomain.BaseDirectory;
            if (log != null) launch.EnvironmentVariables["IMTS_STARTUP_LOG"] = log;
            var command = new StringBuilder("-I -B -X utf8 ");
            command.Append(Quote(Path.Combine(temp, "imts_boot.py")));
            foreach (string arg in args) { command.Append(' ').Append(Quote(arg)); }
            launch.Arguments = command.ToString();
            Log(log, "launching pythonw");
            using (Process app = Process.Start(launch))
            {
                app.WaitForExit();
                Log(log, "pythonw exit code " + app.ExitCode);
                if (app.ExitCode != 0) { throw new InvalidOperationException("程序退出码：" + app.ExitCode); }
            }
            return 0;
        }
        catch (Exception ex)
        {
            Log(log, ex.ToString());
            MessageBox.Show("无法启动 IMTS 日志分析软件。\r\n\r\n" + ex.Message,
                            "IMTS 日志分析软件", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        finally
        {
            try { if (Directory.Exists(temp)) { Directory.Delete(temp, true); } }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
