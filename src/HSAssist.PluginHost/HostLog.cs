using System.Text;

namespace HSAssist.PluginHost;

/// <summary>
/// A diagnostic log for the host: lines go to %LOCALAPPDATA%\HSAssist\logs\pluginhost.log (and to the console
/// when one is attached). Off unless HSASSIST_HOSTLOG is set or the probe runs, so a normal session writes nothing.
/// </summary>
internal static class HostLog
{
    private static readonly object Gate = new();
    private static StreamWriter? _file;
    private static bool? _enabled;

    public static bool Enabled
    {
        get => _enabled ??= Environment.GetEnvironmentVariable("HSASSIST_HOSTLOG") is { Length: > 0 };
        set => _enabled = value;
    }

    /// <summary>Echo to the console too (the probe).</summary>
    public static bool Console { get; set; }

    public static string? Path { get; private set; }

    /// <summary>Opens a new log file named for the run (the probe uses its own name).</summary>
    public static string Open(string name)
    {
        lock (Gate)
        {
            string folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HSAssist", "logs");
            Directory.CreateDirectory(folder);
            Path = System.IO.Path.Combine(folder, $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            _file?.Dispose();
            _file = new StreamWriter(new FileStream(Path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
            return Path;
        }
    }

    public static void Line(string text)
    {
        if (!Enabled) return;
        lock (Gate)
        {
            if (_file is null) Open("pluginhost");
            _file!.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {text}");
            if (Console) System.Console.WriteLine(text);
        }
    }
}
