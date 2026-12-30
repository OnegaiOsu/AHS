using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;

namespace HSAssist.Plugins;

/// <summary>What the plug-in host does with a plug-in. The numbers are in the record: a new one goes at the end.</summary>
public enum HostStep { None, Load, SettingsIn, SettingsOut, WarmUp, OpenWindow, CloseWindow, Remove, Message, Knobs, Values, Render, Scan }

/// <summary>A plug-in in the record: loaded, or gone since <see cref="Changed"/>.</summary>
/// <param name="Lane">The track it is on ("": none, it was loaded for something else).</param>
/// <param name="Path">Its file.</param>
/// <param name="Window">Its window is open.</param>
public sealed record RecordedPlugin(string Name, string Lane, string Device, string Path, bool Loaded, bool Window, DateTime Changed, DateTime WindowChanged);

/// <summary>Something the host did: a step with a plug-in (<see cref="Text"/> is its name), or in words.</summary>
/// <param name="Ms">How long it took (null: it had not ended).</param>
/// <param name="Times">How many of the same came one after the other.</param>
/// <param name="Megabytes">The host's memory then.</param>
public sealed record RecordedLine(DateTime At, int? Ms, int Times, HostStep Step, string Lane, string Text, int Megabytes);

/// <summary>What the host's UI thread was in: the step and its plug-in, and for a window's message its number.</summary>
public sealed record RecordedMark(HostStep Step, RecordedPlugin? Plugin, int Message);

/// <summary>A plug-in host's record, as it was when it was read.</summary>
/// <param name="Playing">The plug-in the audio thread was in (null: in none).</param>
/// <param name="Rendering">The plug-in a render was in.</param>
/// <param name="CameWith">Files that were loaded by a plug-in, other than Windows' own: their names, and the plug-ins' files.</param>
public sealed record HostSnapshot(int Process, DateTime Started, bool Ended, IReadOnlyList<RecordedPlugin> Plugins, RecordedMark Ui,
                                  RecordedPlugin? Playing, RecordedPlugin? Rendering, IReadOnlyList<RecordedLine> Lines,
                                  IReadOnlyList<(string File, string Plugin)> CameWith);

/// <summary>
/// What the plug-in host has loaded, which windows are open and what it did last: a small file, mapped into the host's memory.
/// A plug-in can take the process down from one instruction to the next, so everything is in there as it happens, and marking
/// which plug-in runs costs the audio thread no more than a store. The app reads the file once the host is gone (<see cref="Read"/>).
/// </summary>
public sealed unsafe class HostRecord : IDisposable
{
    /// <summary>What its file is called after the name.</summary>
    public const string Extension = ".hostrecord";
    internal const int MostPlugins = 256, MostLines = 256, MostFiles = 512;
    private const int Magic = 0x52534841, Version = 1, HeadSize = 4096;
    /// <summary>The marks: the UI thread's (step, plug-in, message), the audio thread's plug-in and a render's, each on a cache line of its own.</summary>
    private const int UiAt = 64, AudioAt = 192, RenderAt = 256;

    [StructLayout(LayoutKind.Sequential)]
    private struct Head
    {
        public int Magic, Version, Process, Ended;
        public long Started;
        public int Lines, Files;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PluginData
    {
        /// <summary>0: never used, 1: loaded, 2: gone.</summary>
        public int State, Window;
        public long At, WindowAt;
        public fixed byte Name[72];
        public fixed byte Lane[64];
        public fixed byte Device[40];
        public fixed byte Path[312];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LineData
    {
        public long At;
        public int Ms, Times, Step, Megabytes;
        public fixed byte Lane[64];
        public fixed byte Text[168];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileData
    {
        public int Of;
        public fixed byte Name[60];
    }

    private static readonly int PluginsAt = HeadSize, LinesAt = PluginsAt + MostPlugins * sizeof(PluginData),
                                FilesAt = LinesAt + MostLines * sizeof(LineData), Size = FilesAt + MostFiles * sizeof(FileData);

    private readonly object _gate = new();
    private readonly MemoryMappedFile? _file;
    private readonly MemoryMappedViewAccessor? _view;
    /// <summary>Stays valid until the process ends: whoever still marks in it after <see cref="Dispose"/> does no harm.</summary>
    private readonly byte* _data;

    private HostRecord(string? path)
    {
        if (path is null)
        {
            _data = (byte*)NativeMemory.AllocZeroed((nuint)Size);
        }
        else
        {
            // It cannot be deleted while the host runs: another copy of the app clears away what is left of hosts that are gone.
            var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite);
            _file = MemoryMappedFile.CreateFromFile(stream, null, Size, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
            _view = _file.CreateViewAccessor(0, Size);
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref _data);
        }
        *(Head*)_data = new Head { Version = Version, Process = Environment.ProcessId, Started = DateTime.UtcNow.Ticks };
        MarkUi(HostStep.None, -1);
        Mark(AudioAt, -1);
        Mark(RenderAt, -1);
        Volatile.Write(ref ((Head*)_data)->Magic, Magic);
    }

    public static HostRecord Create(string path) => new(path);

    /// <summary>One nobody reads (a host started by hand, the tests).</summary>
    public static HostRecord InMemory() => new(null);

    private ref Head TheHead => ref *(Head*)_data;
    private PluginData* PluginAt(int number) => (PluginData*)(_data + PluginsAt) + number;
    private LineData* LineAt(int number) => (LineData*)(_data + LinesAt) + number % MostLines;

    // ---- The marks -------------------------------------------------------------------------------

    private void Mark(int at, int plugin) => Volatile.Write(ref *(int*)(_data + at), plugin + 1);

    /// <summary>The audio thread goes into a plug-in (by its number), or is out of it again (-1).</summary>
    public void Playing(int plugin) { Volatile.Write(ref _playingCall, _playingCall + 1); Mark(AudioAt, plugin); }
    /// <summary>The same for a render, which runs on the UI thread while playback may go on.</summary>
    public void Rendering(int plugin) { Volatile.Write(ref _renderingCall, _renderingCall + 1); Mark(RenderAt, plugin); }

    private int _playingCall, _renderingCall, _uiCall;

    /// <summary>The plug-in the audio thread is in (-1: none), and a number that changes with every call: the same again is the same call still.</summary>
    public (int Plugin, int Call) InPlayback => (Volatile.Read(ref *(int*)(_data + AudioAt)) - 1, Volatile.Read(ref _playingCall));
    /// <summary>The same for a render.</summary>
    public (int Plugin, int Call) InRender => (Volatile.Read(ref *(int*)(_data + RenderAt)) - 1, Volatile.Read(ref _renderingCall));
    /// <summary>The same for the UI thread, with the step.</summary>
    public (HostStep Step, int Plugin, int Call) InWindow
    {
        get
        {
            int call = Volatile.Read(ref _uiCall), step = Volatile.Read(ref *(int*)(_data + UiAt)), plugin = Volatile.Read(ref *(int*)(_data + UiAt + 4)) - 1;
            return ((HostStep)step, plugin, call);
        }
    }

    private void MarkUi(HostStep step, int plugin, int message = 0)
    {
        Volatile.Write(ref _uiCall, _uiCall + 1);
        int* mark = (int*)(_data + UiAt);
        Volatile.Write(ref mark[0], (int)step);
        Volatile.Write(ref mark[1], plugin + 1);
        Volatile.Write(ref mark[2], message);
    }

    /// <summary>The UI thread is about to handle a window's message (0: it waits for the next one).</summary>
    public void Message(int message, int plugin) => MarkUi(message == 0 ? HostStep.None : HostStep.Message, plugin, message);

    /// <summary>A step the UI thread is in until this is disposed.</summary>
    public readonly struct Doing : IDisposable
    {
        private readonly HostRecord? _record;
        private readonly int _line, _step, _plugin, _message, _of;
        private readonly long _started;

        internal Doing(HostRecord record, HostStep step, int plugin, int line)
        {
            int* mark = (int*)(record._data + UiAt);
            (_record, _line, _step, _plugin, _message, _of, _started) = (record, line, mark[0], mark[1] - 1, mark[2], plugin, Stopwatch.GetTimestamp());
            record.MarkUi(step, plugin);
        }

        /// <summary>The next part of it (loading a plug-in: its file, then its settings).</summary>
        public void Now(HostStep step) => _record?.MarkUi(step, _of);

        public void Dispose()
        {
            if (_record is null) return;
            _record.MarkUi((HostStep)_step, _plugin, _message);
            if (_line >= 0) _record.Finish(_line, _started);
        }
    }

    /// <summary>A step with a plug-in, with a line about it.</summary>
    public Doing Do(HostStep step, int plugin)
    {
        lock (_gate)
        {
            string name = "", lane = "";
            if (plugin >= 0) { var p = PluginAt(plugin); (name, lane) = (Text(p->Name, 72), Text(p->Lane, 64)); }
            return new(this, step, plugin, Write(step, lane, name, running: true));
        }
    }

    /// <summary>A step with a plug-in that comes too often for a line.</summary>
    public Doing In(HostStep step, int plugin) => new(this, step, plugin, -1);

    /// <summary>Something else the UI thread does (a request of the app's), with a line about it.</summary>
    public Doing Do(string what)
    {
        lock (_gate) return new(this, HostStep.None, -1, Write(HostStep.None, "", what, running: true));
    }

    // ---- The plug-ins ----------------------------------------------------------------------------

    /// <summary>A plug-in is about to be loaded: its number in the record (-1: there is no room).</summary>
    public int Add(string name, string path, string lane, string device)
    {
        lock (_gate)
        {
            // A free place, or the one of the plug-in that is gone longest.
            int number = -1;
            for (int i = 0; i < MostPlugins; i++)
            {
                var p = PluginAt(i);
                if (p->State == 0) { number = i; break; }
                if (p->State == 2 && (number < 0 || p->At < PluginAt(number)->At)) number = i;
            }
            if (number < 0) return -1;
            var data = PluginAt(number);
            Volatile.Write(ref data->State, 0);
            (data->Window, data->WindowAt, data->At) = (0, 0, DateTime.UtcNow.Ticks);
            Put(name, data->Name, 72);
            Put(lane, data->Lane, 64);
            Put(device, data->Device, 40);
            Put(path, data->Path, 312);
            Volatile.Write(ref data->State, 1);
            return number;
        }
    }

    /// <summary>What the plug-in calls itself (its file is read by now).</summary>
    public void Name(int plugin, string name)
    {
        if (plugin >= 0 && name.Length > 0) lock (_gate) Put(name, PluginAt(plugin)->Name, 72);
    }

    /// <summary>A plug-in's name, its track and its place there (null: it is not in the record any more).</summary>
    public (string Name, string Lane, string Device)? Of(int plugin)
    {
        if (plugin < 0) return null;
        lock (_gate)
        {
            var p = PluginAt(plugin);
            return p->State == 1 ? (Text(p->Name, 72), Text(p->Lane, 64), Text(p->Device, 40)) : null;
        }
    }

    public void Gone(int plugin)
    {
        if (plugin < 0) return;
        lock (_gate)
        {
            var p = PluginAt(plugin);
            p->At = DateTime.UtcNow.Ticks;
            Volatile.Write(ref p->State, 2);
        }
    }

    public void Window(int plugin, bool open)
    {
        if (plugin < 0) return;
        lock (_gate)
        {
            var p = PluginAt(plugin);
            p->WindowAt = DateTime.UtcNow.Ticks;
            Volatile.Write(ref p->Window, open ? 1 : 0);
        }
    }

    /// <summary>Files that came into the process with a plug-in (not Windows' own), so a crash in one of them names the plug-in.</summary>
    public void CameWith(string pluginPath, IEnumerable<string> files)
    {
        lock (_gate)
            foreach (string file in files)
            {
                int at = TheHead.Files;
                if (at >= MostFiles) return;
                var data = (FileData*)(_data + FilesAt) + at;
                data->Of = Hash(pluginPath);
                Put(Path.GetFileName(file), data->Name, 60);
                Volatile.Write(ref TheHead.Files, at + 1);
            }
    }

    // ---- The lines -------------------------------------------------------------------------------

    /// <summary>Something that happened, in words. The same again counts up.</summary>
    public void Line(string text) { lock (_gate) Write(HostStep.None, "", text, running: false); }

    private int Write(HostStep step, string lane, string text, bool running)
    {
        int count = TheHead.Lines;
        if (count > 0)
        {
            var last = LineAt(count - 1);
            if (last->Step == (int)step && last->Ms >= 0 && Text(last->Lane, 64) == lane && Text(last->Text, 168) == text)
            {
                last->At = DateTime.UtcNow.Ticks;
                last->Times++;
                last->Ms = running ? -1 : 0;
                return count - 1;
            }
        }
        var line = LineAt(count);
        // Off while it is written: a line is whole or not there.
        line->Times = 0;
        (line->At, line->Ms, line->Step, line->Megabytes) = (DateTime.UtcNow.Ticks, running ? -1 : 0, (int)step, Megabytes());
        Put(lane, line->Lane, 64);
        Put(text, line->Text, 168);
        Volatile.Write(ref line->Times, 1);
        Volatile.Write(ref TheHead.Lines, count + 1);
        return count;
    }

    private void Finish(int number, long started)
    {
        lock (_gate)
        {
            if (TheHead.Lines - number > MostLines) return;       // written over meanwhile
            var line = LineAt(number);
            line->Megabytes = Megabytes();
            line->Ms = (int)Math.Min(int.MaxValue, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryCounters
    {
        public uint Size, PageFaults;
        public nuint PeakWorkingSet, WorkingSet, PeakPaged, Paged, PeakNonPaged, NonPaged, Pagefile, PeakPagefile, Private;
    }

    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
    private static extern int GetProcessMemoryInfo(nint process, out MemoryCounters counters, uint size);

    /// <summary>The memory this process has (Process.PrivateMemorySize64 asks about every process there is).</summary>
    private static int Megabytes() =>
        GetProcessMemoryInfo(-1, out var counters, (uint)sizeof(MemoryCounters)) != 0 ? (int)(counters.Private >> 20) : 0;

    // ---- Text ------------------------------------------------------------------------------------

    /// <summary>Text into its place, cut between two letters when it is too long, with a 0 after it.</summary>
    private static void Put(string text, byte* to, int size)
    {
        Utf8.FromUtf16(text, new Span<byte>(to, size - 1), out _, out int written);
        new Span<byte>(to + written, size - written).Clear();
    }

    private static string Text(byte* from, int size)
    {
        var bytes = new ReadOnlySpan<byte>(from, size);
        int end = bytes.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? bytes : bytes[..end]);
    }

    /// <summary>The same in every process (string.GetHashCode is not), whatever the letters' case.</summary>
    private static int Hash(string path)
    {
        uint hash = 2166136261;
        foreach (char c in path) hash = (hash ^ char.ToUpperInvariant(c)) * 16777619;
        return (int)hash;
    }

    // ---- Reading ---------------------------------------------------------------------------------

    /// <summary>A host's record from its file; null when there is none, or it is not one.</summary>
    public static HostSnapshot? Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < Size) return null;
            var data = new byte[Size];
            stream.ReadExactly(data);
            fixed (byte* from = data) return Snapshot(from);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>This record, as it is now.</summary>
    public HostSnapshot? Now() { lock (_gate) return Snapshot(_data); }

    private static HostSnapshot? Snapshot(byte* data)
    {
        var head = (Head*)data;
        if (head->Magic != Magic || head->Version != Version) return null;
        var all = new RecordedPlugin?[MostPlugins];
        for (int i = 0; i < MostPlugins; i++)
        {
            var p = (PluginData*)(data + PluginsAt) + i;
            if (p->State is 1 or 2)
                all[i] = new(Text(p->Name, 72), Text(p->Lane, 64), Text(p->Device, 40), Text(p->Path, 312), p->State == 1, p->State == 1 && p->Window == 1, When(p->At), When(p->WindowAt));
        }
        RecordedPlugin? Of(int* mark) => *mark is >= 1 and <= MostPlugins and var number ? all[number - 1] : null;
        int* ui = (int*)(data + UiAt);
        var plugins = all.OfType<RecordedPlugin>().ToList();
        var lines = new List<RecordedLine>();
        for (int i = Math.Max(0, head->Lines - MostLines); i < head->Lines; i++)
        {
            var line = (LineData*)(data + LinesAt) + i % MostLines;
            if (line->Times > 0)
                lines.Add(new(When(line->At), line->Ms < 0 ? null : line->Ms, line->Times, (HostStep)line->Step, Text(line->Lane, 64), Text(line->Text, 168), line->Megabytes));
        }
        var files = new List<(string, string)>();
        for (int i = 0; i < Math.Min(head->Files, MostFiles); i++)
        {
            var file = (FileData*)(data + FilesAt) + i;
            if (plugins.Find(p => Hash(p.Path) == file->Of) is { } plugin) files.Add((Text(file->Name, 60), plugin.Path));
        }
        return new(head->Process, When(head->Started), head->Ended != 0, plugins, new((HostStep)ui[0], Of(ui + 1), ui[2]),
                   Of((int*)(data + AudioAt)), Of((int*)(data + RenderAt)), lines, files);
    }

    private static DateTime When(long ticks) => new(Math.Clamp(ticks, 0, DateTime.MaxValue.Ticks), DateTimeKind.Utc);

    /// <summary>The host ends as it should.</summary>
    public void Dispose() => Volatile.Write(ref TheHead.Ended, 1);

    /// <summary>For the tests, which go on: the file is let go, and nothing may be marked any more.</summary>
    internal void Close()
    {
        _view?.SafeMemoryMappedViewHandle.ReleasePointer();
        _view?.Dispose();
        _file?.Dispose();
    }
}
