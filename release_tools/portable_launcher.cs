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

    [STAThread]
    private static int Main(string[] args)
    {
        string temp = Path.Combine(Path.GetTempPath(), "IMTS_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temp);
            Unpack(temp);
            var launch = new ProcessStartInfo();
            launch.FileName = Path.Combine(temp, "pythonw.exe");
            launch.UseShellExecute = false;
            launch.CreateNoWindow = true;
            launch.WorkingDirectory = Environment.CurrentDirectory;
            launch.EnvironmentVariables["IMTS_RELEASE_DIR"] = AppDomain.CurrentDomain.BaseDirectory;
            var command = new StringBuilder("-I -B -X utf8 ");
            command.Append(Quote(Path.Combine(temp, "imts_boot.py")));
            foreach (string arg in args) { command.Append(' ').Append(Quote(arg)); }
            launch.Arguments = command.ToString();
            using (Process app = Process.Start(launch))
            {
                app.WaitForExit();
                if (app.ExitCode != 0) { throw new InvalidOperationException("程序退出码：" + app.ExitCode); }
            }
            return 0;
        }
        catch (Exception ex)
        {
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
