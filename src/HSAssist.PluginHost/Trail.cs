using System.Runtime.InteropServices;
using HSAssist.Plugins;

namespace HSAssist.PluginHost;

/// <summary>
/// What this process leaves behind for the app if a plug-in takes it down: its record (<see cref="HostRecord"/>), in the file the app
/// asked for with --record, or in memory for nobody. Written on the UI thread, but for the audio thread's mark.
/// </summary>
internal static class Trail
{
    public static HostRecord Record { get; private set; } = HostRecord.InMemory();

    /// <summary>The app reads the record: the files that come with a plug-in and the messages of its windows are followed too.</summary>
    public static bool Kept { get; private set; }

    public static void Keep(string file)
    {
        try { Record = HostRecord.Create(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"No record of the plug-ins: {e.Message}"); return; }
        Kept = true;
    }

    // ---- The files in the process ----------------------------------------------------------------

    /// <summary>Every file in the process by its handle, and the plug-in it came with (null: Windows' own, ours, or there before).</summary>
    private static readonly Dictionary<nint, (string File, string? Plugin)> Files = [];
    /// <summary>The number of the plug-in loaded last from each file.</summary>
    private static readonly Dictionary<string, int> Numbers = new(StringComparer.OrdinalIgnoreCase);

    public static void Loaded(string plugin, int number)
    {
        if (Kept) Numbers[plugin] = number;
        LookAtFiles(plugin);
    }

    /// <summary>
    /// Keeps the files that came into the process since the last look, and says which came and which went. A plug-in brings others with it
    /// (its own libraries, the graphics driver's) and lets them go itself, some while a thread, a timer or a hook of theirs is still called:
    /// those stay in the process from here on, as the plug-in's own file does. A crash can be in any of them.
    /// </summary>
    /// <param name="plugin">The plug-in that ran since then (null: the process begins).</param>
    public static void LookAtFiles(string? plugin)
    {
        if (Modules() is not { } now) return;
        List<string> came = [], gone = [], own = [];
        foreach (nint handle in Files.Keys.Where(h => !now.Contains(h)).ToList())
        {
            gone.Add(Files[handle].File);
            Files.Remove(handle);
        }
        foreach (nint handle in now.Where(h => !Files.ContainsKey(h)))
        {
            string file = NameOf(handle);
            bool ours = Ours.Any(folder => file.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
            bool theirs = plugin is not null && !ours && !file.StartsWith(Windows, StringComparison.OrdinalIgnoreCase);
            // GET_MODULE_HANDLE_EX_FLAG_PIN, by an address in it.
            if (plugin is not null && !ours) GetModuleHandleEx(0x5, handle, out _);
            Files[handle] = (file, theirs ? plugin : null);
            if (theirs) own.Add(file);
            if (!ours) came.Add(file);
        }
        if (plugin is null || !Kept) return;
        Record.CameWith(plugin, own);
        Say("Files in", came);
        Say("Files out", gone);
    }

    /// <summary>Every file in the process, by its handle.</summary>
    private static HashSet<nint>? Modules()
    {
        for (int most = 1024; ; most *= 2)
        {
            var handles = new nint[most];
            if (!EnumProcessModules(-1, handles, most * IntPtr.Size, out int size)) return null;
            int count = size / IntPtr.Size;
            if (count <= most) return [.. handles.AsSpan(0, count)];
        }
    }

    private static readonly string Windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + Path.DirectorySeparatorChar;
    /// <summary>This program's folder, and .NET's where that is not in it.</summary>
    private static readonly string[] Ours =
    [
        AppContext.BaseDirectory, RuntimeEnvironment.GetRuntimeDirectory(),
        .. Path.GetDirectoryName(typeof(Application).Assembly.Location) is { Length: > 0 } forms ? [forms + Path.DirectorySeparatorChar] : (string[])[],
    ];

    /// <summary>In as many lines as it takes: one holds about 160 letters.</summary>
    private static void Say(string what, List<string> files)
    {
        string line = "";
        foreach (string file in files)
        {
            string name = Path.GetFileName(file);
            if (line.Length > 0 && what.Length + line.Length + name.Length > 155) { Record.Line($"{what}: {line}"); line = ""; }
            line += line.Length > 0 ? $", {name}" : name;
        }
        if (line.Length > 0) Record.Line($"{what}: {line}");
    }

    // ---- The messages ----------------------------------------------------------------------------

    /// <summary>
    /// Follows the message loop: whose window the message is for that is handled now. Most plug-ins run in nothing but those (their
    /// drawing, their timers, the mouse), so that is where most of them crash.
    /// </summary>
    /// <param name="ofWindow">The plug-in whose window of ours it is (null: it is none of those).</param>
    public static void FollowMessages(Func<nint, int?> ofWindow)
    {
        if (!Kept) return;
        Application.AddMessageFilter(new Filter(ofWindow));
        Application.Idle += (_, _) => Record.Message(0, -1);
    }

    private sealed class Filter(Func<nint, int?> ofWindow) : IMessageFilter
    {
        public bool PreFilterMessage(ref Message m)
        {
            Record.Message(m.Msg, ofWindow(GetAncestor(m.HWnd, 2)) ?? OfFile(m));
            return false;
        }

        /// <summary>A hidden window of a plug-in's own (its timers, its other threads), or a timer without one, by the file with its code.</summary>
        private static int OfFile(in Message m)
        {
            nint file = 0;
            if (m.Msg == 0x0113 && m.LParam != 0) GetModuleHandleEx(0x6, m.LParam, out file);      // WM_TIMER with a function to call
            if (file == 0 && m.HWnd != 0) file = GetClassLongPtr(m.HWnd, -16);
            return file != 0 && Files.TryGetValue(file, out var known) && known.Plugin is { } plugin ? Numbers.GetValueOrDefault(plugin, -1) : -1;
        }
    }

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint which);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
    private static extern nint GetClassLongPtr(nint window, int index);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleExW")]
    private static extern bool GetModuleHandleEx(uint flags, nint address, out nint module);

    [DllImport("kernel32.dll", EntryPoint = "K32EnumProcessModules")]
    private static extern bool EnumProcessModules(nint process, [Out] nint[] modules, int size, out int needed);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleFileNameW", CharSet = CharSet.Unicode)]
    private static extern int GetModuleFileName(nint module, [Out] char[] name, int size);

    private static string NameOf(nint module)
    {
        var name = new char[1024];
        return new(name, 0, Math.Min(name.Length, GetModuleFileName(module, name, name.Length)));
    }
}
