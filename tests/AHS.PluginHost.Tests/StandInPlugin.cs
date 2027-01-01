using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;
using NAudio.Vst3;
using NAudio.Vst3.Interop;

namespace AHS.PluginHost.Tests;

/// <summary>
/// A plug-in made of managed objects, which the host loads and calls as any other: an effect with one knob, whose settings are the
/// knob's value as text. It writes down what is done with it, and does what plug-ins do: it lets messages in, opens a menu, and so on.
/// </summary>
internal static class StandIn
{
    public const string ClassId = "00112233445566778899AABBCCDDEEFF";

    /// <summary>What was done with the plug-ins, in order.</summary>
    public static ConcurrentQueue<string> Log { get; private set; } = new();
    public static ConcurrentDictionary<int, StandInComponent> All { get; private set; } = new();
    /// <summary>What a plug-in does as it is created, as it gets its window and as that is taken from it.</summary>
    public static Action<StandInComponent>? OnCreate, OnAttach, OnRemove;
    /// <summary>What it does before it takes settings.</summary>
    public static Action<StandInComponent>? OnSettings;
    /// <summary>What it does in each block of sound.</summary>
    public static Action<StandInComponent>? OnProcess;
    /// <summary>What it makes of the sound that comes in (each side's), written over it. Null: it leaves the output as the host gave it.</summary>
    public static Action<StandInComponent, float[][]>? OnSound;
    public static bool HasWindow;
    /// <summary>The size its window has at first (at 100%), and whether that can be changed.</summary>
    public static Size WindowSize;
    public static bool Resizes;
    /// <summary>What it makes of a size it is offered (null: any will do).</summary>
    public static Func<Size, Size>? Allows;
    /// <summary>What it does as its window is told a size, after it has taken it.</summary>
    public static Action<StandInView, Size>? OnSized;
    /// <summary>It takes one channel only and gives two.</summary>
    public static bool Mono;
    /// <summary>It is an instrument.</summary>
    public static bool Instrument;
    /// <summary>How long it says it rings on, samples.</summary>
    public static uint Tail;
    /// <summary>Its sound and its knobs are two objects, as most plug-ins have it (<see cref="StandInSound"/>, <see cref="StandInKnobs"/>).</summary>
    public static bool TwoHalves;
    private static int _number;

    /// <summary>Every file is this plug-in from here on.</summary>
    public static IDisposable Install()
    {
        (Log, All) = (new(), new());
        (OnCreate, OnAttach, OnRemove, OnSettings, OnProcess, OnSound, HasWindow) = (null, null, null, null, null, null, true);
        (_number, Mono, TwoHalves, Instrument, Tail) = (0, false, false, false, 0);
        (WindowSize, Resizes, Allows, OnSized) = (new(300, 200), false, null, null);
        (StandInSound.Refuses, StandInKnobs.Refuses) = (false, false);
        var before = (Vst3Module.SharedLibrary.LoadNative, Vst3Module.SharedLibrary.FactoryNative, Vst3Module.SharedLibrary.ExitNative);
        Vst3Module.SharedLibrary.LoadNative = path => { Log.Enqueue($"file {Path.GetFileNameWithoutExtension(path)}"); return (1, true); };
        Vst3Module.SharedLibrary.FactoryNative = _ => Pointer(new StandInFactory(), Vst3StandardInterfaceIds.IPluginFactory);
        Vst3Module.SharedLibrary.ExitNative = _ => Log.Enqueue("file told of the end");
        return new Installed(() =>
        {
            Vst3Module.ExitAll();
            (Vst3Module.SharedLibrary.LoadNative, Vst3Module.SharedLibrary.FactoryNative, Vst3Module.SharedLibrary.ExitNative) = before;
        });
    }

    private sealed class Installed(Action undo) : IDisposable { public void Dispose() => undo(); }

    internal static int Next() => Interlocked.Increment(ref _number);

    /// <summary>Its settings with the knob there, as the app has them.</summary>
    public static string Settings(double value)
    {
        byte[] text = Encoding.ASCII.GetBytes(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return Convert.ToBase64String([.. "V3ST"u8, .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(text.Length), .. text, .. BitConverter.GetBytes(0)]);
    }

    /// <summary>A managed object as a plug-in hands it out: with a reference for whoever gets it.</summary>
    internal static nint Pointer(object of, Guid iid)
    {
        nint unknown = Vst3ComWrappers.Instance.GetOrCreateComInterfaceForObject(of, CreateComInterfaceFlags.None);
        try { return Marshal.QueryInterface(unknown, in iid, out nint pointer) == 0 ? pointer : 0; }
        finally { Marshal.Release(unknown); }
    }

    /// <summary>A message loop of the plug-in's own, as a menu or a dialog has one.</summary>
    public static void Loop(Func<bool> until)
    {
        while (!until())
        {
            while (PeekMessage(out var m, 0, 0, 0, 1)) { TranslateMessage(in m); DispatchMessage(in m); }
            Thread.Sleep(1);
        }
    }

    /// <summary>The same for some time.</summary>
    public static void Loop(int ms) { long end = Environment.TickCount64 + ms; Loop(() => Environment.TickCount64 >= end); }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg { public nint Window; public uint Message; public nint W, L; public uint Time; public int X, Y; }
    [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
    private static extern bool PeekMessage(out Msg message, nint window, uint first, uint last, uint remove);
    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(in Msg message);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern nint DispatchMessage(in Msg message);
}

[GeneratedComClass]
internal sealed unsafe partial class StandInFactory : IPluginFactory, IPluginFactory2
{
    public int GetFactoryInfo(out PFactoryInfo info) { info = default; return 0; }
    public int CountClasses() => 1;

    public int GetClassInfo(int index, out PClassInfo info)
    {
        info = default;
        fixed (byte* id = info.Cid, category = info.Category, name = info.Name)
        {
            Convert.FromHexString(StandIn.ClassId).CopyTo(new Span<byte>(id, 16));
            "Audio Module Class"u8.CopyTo(new Span<byte>(category, 32));
            "Stand-in"u8.CopyTo(new Span<byte>(name, 64));
        }
        return 0;
    }

    public int GetClassInfo2(int index, out PClassInfo2 info)
    {
        info = default;
        if (!StandIn.Instrument) return 1;
        fixed (byte* id = info.Cid, category = info.Category, name = info.Name, kind = info.SubCategories)
        {
            Convert.FromHexString(StandIn.ClassId).CopyTo(new Span<byte>(id, 16));
            "Audio Module Class"u8.CopyTo(new Span<byte>(category, 32));
            "Stand-in"u8.CopyTo(new Span<byte>(name, 64));
            "Instrument|Synth"u8.CopyTo(new Span<byte>(kind, 128));
        }
        return 0;
    }

    public int CreateInstance(nint cid, nint iid, out nint obj)
    {
        if (!StandIn.TwoHalves) obj = StandIn.Pointer(new StandInComponent(), Vst3StandardInterfaceIds.IComponent);
        else if (new ReadOnlySpan<byte>((void*)cid, 16).SequenceEqual(StandInKnobs.Id)) obj = StandIn.Pointer(new StandInKnobs(), Vst3StandardInterfaceIds.IEditController);
        else obj = StandIn.Pointer(new StandInSound(), Vst3StandardInterfaceIds.IComponent);
        return obj != 0 ? 0 : 1;
    }
}

/// <summary>The plug-in: processor and controller in one.</summary>
[GeneratedComClass]
internal sealed unsafe partial class StandInComponent : IComponent, IAudioProcessor, IEditController
{
    public int Number { get; } = StandIn.Next();
    public double Value;
    /// <summary>What its sound has the knob at: from its settings, or from what came with the last block that had something for it.</summary>
    public double Sound;
    public uint Latency;
    /// <summary>Something of it is under way (its menu is open).</summary>
    public bool Inside;
    public StandInView? View;
    private IComponentHandler? _host;

    public void Say(string what) => StandIn.Log.Enqueue($"{Number} {what}{(Inside ? " INSIDE" : "")}");

    /// <summary>A part of its sound. New settings bring a new one.</summary>
    private sealed class Part { public bool Gone; }
    private Part _part = new();
    /// <summary>What was turned and its sound has not heard of yet: the part it is for.</summary>
    private readonly ConcurrentQueue<Part> _turned = new();
    /// <summary>The blocks of sound it has had, and how many those were each time it got settings.</summary>
    public int Blocks;
    /// <summary>The transport it was given with the last block.</summary>
    public (double Tempo, int Beats, int Unit, double Place) Transport;
    /// <summary>All the host said of the song with the last block.</summary>
    public ProcessContext Song;
    public List<int> BlocksAtSettings { get; } = [];
    /// <summary>What the host said of the silence in the last block's input and output (a bit for each side), before it ran.</summary>
    public (ulong In, ulong Out) Told;
    /// <summary>What it says of its output in each block (null: nothing).</summary>
    public ulong? Says;
    /// <summary>Values it reports by itself with the next block.</summary>
    public readonly ConcurrentQueue<(uint Id, double Value)> Reports = new();
    /// <summary>What it does as its window is told a value.</summary>
    public Action<uint, double>? Shown;

    /// <summary>What a hand on its knob does.</summary>
    public void Turn(double to)
    {
        Value = to;
        _turned.Enqueue(_part);
        _host!.BeginEdit(1);
        _host.PerformEdit(1, to);
        _host.EndEdit(1);
    }

    /// <summary>It takes longer from now on, and says so.</summary>
    public void NewLatency(uint samples) { Latency = samples; _host!.RestartComponent(8); }

    public int Initialize(nint context) { StandIn.All[Number] = this; Say("created"); StandIn.OnCreate?.Invoke(this); return 0; }
    public int Terminate() { Say(IsWindow(Holder) ? "gone BEFORE ITS WINDOW" : "gone"); _host = null; return 0; }

    /// <summary>The host's window that its own was last in.</summary>
    public nint Holder;
    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint window);

    public int GetControllerClassId(nint classId) => 1;
    public int SetIoMode(IoMode mode) => 0;
    public int GetBusCount(MediaType type, BusDirection dir) => type == MediaType.Audio || StandIn.Instrument && dir == BusDirection.Input ? 1 : 0;
    public int GetBusInfo(MediaType type, BusDirection dir, int index, out BusInfo bus) { bus = default; bus.ChannelCount = 2; return 0; }
    public int GetRoutingInfo(ref RoutingInfo inInfo, out RoutingInfo outInfo) { outInfo = default; return 1; }
    public int ActivateBus(MediaType type, BusDirection dir, int index, byte state) => 0;
    public int SetActive(byte state) => 0;
    public int SetState(nint state)
    {
        StandIn.OnSettings?.Invoke(this);
        var text = new byte[64];
        int read = 0;
        fixed (byte* to = text) Stream(state).Read((nint)to, text.Length, (nint)(&read));
        Sound = Value = double.Parse(Encoding.ASCII.GetString(text, 0, read).Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);
        BlocksAtSettings.Add(Blocks);
        _part.Gone = true;
        _part = new();
        Say($"has {Encoding.ASCII.GetString(text, 0, read)}");
        return 0;
    }
    /// <summary>Its preset, which is in its settings after the knob (null: none).</summary>
    public volatile string? Preset;
    /// <summary>How often it was asked for its settings.</summary>
    public int Saves;
    public int GetState(nint state)
    {
        Interlocked.Increment(ref Saves);
        byte[] text = Encoding.ASCII.GetBytes(Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + (Preset is { } preset ? $" {preset}" : ""));
        fixed (byte* from = text) Stream(state).Write((nint)from, text.Length, 0);
        return 0;
    }
    private static IBStream Stream(nint pointer) => (IBStream)Vst3ComWrappers.Instance.GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.UniqueInstance);

    private const ulong OneChannel = 1UL << 19;
    public int SetBusArrangements(nint inputs, int numIns, nint outputs, int numOuts) => *(ulong*)inputs == (StandIn.Mono ? OneChannel : 3) ? 0 : 1;
    public int GetBusArrangement(BusDirection dir, int index, ref ulong arr) { arr = StandIn.Mono && dir == BusDirection.Input ? OneChannel : 3; return 0; }
    public int CanProcessSampleSize(int symbolicSampleSize) => 0;
    public uint GetLatencySamples() => Latency;
    public int SetupProcessing(ref ProcessSetup setup) => 0;
    public int SetProcessing(byte state) => 0;
    public int Process(ref ProcessData data)
    {
        Blocks++;
        if (data.InputParameterChanges != 0)
        {
            var all = (IParameterChanges)Vst3ComWrappers.Instance.GetOrCreateObjectForComInstance(data.InputParameterChanges, CreateObjectFlags.UniqueInstance);
            for (int i = 0; i < all.GetParameterCount(); i++)
            {
                var values = (IParamValueQueue)Vst3ComWrappers.Instance.GetOrCreateObjectForComInstance(all.GetParameterData(i), CreateObjectFlags.UniqueInstance);
                if (values.GetPointCount() is > 0 and var points && values.GetPoint(points - 1, out _, out double to) == 0) Volatile.Write(ref Sound, to);
            }
        }
        if (data.ProcessContext != 0)
        {
            var at = (ProcessContext*)data.ProcessContext;
            Song = *at;
            Transport = (at->Tempo, at->TimeSigNumerator, at->TimeSigDenominator, at->ProjectTimeMusic - at->BarPositionMusic);
        }
        if (data is { Inputs: not 0, Outputs: not 0 })
        {
            var result = (AudioBusBuffers*)data.Outputs;
            Told = (((AudioBusBuffers*)data.Inputs)->SilenceFlags, result->SilenceFlags);
            if (Says is { } says) result->SilenceFlags = says;
        }
        if (data.OutputParameterChanges != 0) while (Reports.TryDequeue(out var report)) Report(data.OutputParameterChanges, report.Id, report.Value);
        while (_turned.TryDequeue(out var part)) if (part.Gone) Say("went to a part that is GONE");
        StandIn.OnProcess?.Invoke(this);
        if (StandIn.OnSound is { } made && data is { Inputs: not 0, Outputs: not 0 })
        {
            int n = data.NumSamples;
            float** from = (float**)((AudioBusBuffers*)data.Inputs)->ChannelBuffers, to = (float**)((AudioBusBuffers*)data.Outputs)->ChannelBuffers;
            float[][] sound = [new Span<float>(from[0], n).ToArray(), new Span<float>(from[StandIn.Mono ? 0 : 1], n).ToArray()];
            made(this, sound);
            for (int c = 0; c < 2; c++) sound[c].CopyTo(new Span<float>(to[c], n));
        }
        return 0;
    }
    /// <summary>Straight through the interfaces' tables, as a plug-in does it: nothing of it is allocated here.</summary>
    private static void Report(nint changes, uint id, double value)
    {
        int index;
        nint values = ((delegate* unmanaged[Stdcall]<nint, uint*, int*, nint>)(*(nint**)changes)[5])(changes, &id, &index);
        if (values != 0) ((delegate* unmanaged[Stdcall]<nint, int, double, int*, int>)(*(nint**)values)[6])(values, 0, value, &index);
    }
    public uint GetTailSamples() => StandIn.Tail;

    int IEditController.SetState(nint state) => 0;
    int IEditController.GetState(nint state) => 0;
    public int SetComponentState(nint state) => 0;
    /// <summary>A knob, and a meter nobody can turn.</summary>
    public const uint Knob = 1, Meter = 2;
    public double Level;
    public int GetParameterCount() => 2;
    public int GetParameterInfo(int paramIndex, out NAudio.Vst3.Interop.ParameterInfo info)
    {
        info = default;
        info.Id = paramIndex == 0 ? Knob : Meter;
        info.Flags = paramIndex == 0 ? 1 : 2;
        fixed (char* title = info.Title) (paramIndex == 0 ? "Knob" : "Meter").CopyTo(new Span<char>(title, 128));
        return 0;
    }
    public int GetParamStringByValue(uint id, double valueNormalized, nint stringOut) => 1;
    public int GetParamValueByString(uint id, nint stringIn, out double valueNormalized) { valueNormalized = 0; return 1; }
    public double NormalizedParamToPlain(uint id, double valueNormalized) => valueNormalized;
    public double PlainParamToNormalized(uint id, double plainValue) => plainValue;
    public double GetParamNormalized(uint id) => id == Meter ? Level : Value;
    public int SetParamNormalized(uint id, double value)
    {
        if (id == Meter) Level = value; else Value = value;
        Shown?.Invoke(id, value);
        return 0;
    }
    /// <summary>It says that a knob moved, and nothing else.</summary>
    public void Echo(uint id, double value) { _host!.BeginEdit(id); _host.PerformEdit(id, value); _host.EndEdit(id); _host.RestartComponent(4); }
    public int SetComponentHandler(nint handler)
    {
        _host = handler == 0 ? null : (IComponentHandler)Vst3ComWrappers.Instance.GetOrCreateObjectForComInstance(handler, CreateObjectFlags.UniqueInstance);
        return 0;
    }
    public nint CreateView(nint name)
    {
        if (!StandIn.HasWindow) return 0;
        Say("asked for a window");
        return StandIn.Pointer(new StandInView(this), Vst3StandardInterfaceIds.IPlugView);
    }
}

/// <summary>Its window: one of its own in the host's, whose messages it handles.</summary>
[GeneratedComClass]
internal sealed partial class StandInView(StandInComponent plugin) : IPlugView, IPlugViewContentScaleSupport
{
    /// <summary>Its menu opens and stays open until <see cref="MenuClosed"/>.</summary>
    public const int Menu = 0x8005, Click = 0x0201;
    public volatile bool MenuOpen, MenuClosed;
    /// <summary>What a click in it does.</summary>
    public Action? Clicked;
    public nint Handle => _window?.Handle ?? 0;
    private Window? _window;
    private nint _parent;
    private IPlugFrame? _frame;
    /// <summary>The size it draws at.</summary>
    public Size Size = StandIn.WindowSize;
    /// <summary>It keeps its size, whatever it is told.</summary>
    public bool Stubborn;
    /// <summary>The sizes it was told: on which thread, and how big the part of the host's window that it is in was just then.</summary>
    public readonly ConcurrentQueue<(Size Told, int Thread, Size Room)> Sized = new();

    /// <summary>It asks to be this size, from any thread.</summary>
    public int Ask(int width, int height)
    {
        var size = new ViewRect { Right = width, Bottom = height };
        return _frame?.ResizeView(0, ref size) ?? 1;
    }

    private void Take(Size size)
    {
        Size = size;
        if (_window is { } window) SetWindowPos(window.Handle, 0, 0, 0, size.Width, size.Height, 0x0016);
    }

    private sealed class Window(StandInView view) : NativeWindow
    {
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Menu) view.OpenMenu();
            else if (m.Msg == Click) view.Clicked?.Invoke();
            else base.WndProc(ref m);
        }
    }

    private void OpenMenu()
    {
        plugin.Inside = MenuOpen = true;
        StandIn.Loop(() => MenuClosed);
        plugin.Say("menu closes");
        plugin.Inside = MenuOpen = MenuClosed = false;
    }

    public int IsPlatformTypeSupported(nint type) => 0;
    public int Attached(nint parent, nint type)
    {
        _parent = parent;
        _window = new Window(this);
        _window.CreateHandle(new CreateParams { Parent = parent, Style = 0x50000000, Width = Size.Width, Height = Size.Height });     // WS_CHILD | WS_VISIBLE
        plugin.View = this;
        plugin.Holder = GetAncestor(parent, 2);
        plugin.Say("window opened");
        StandIn.OnAttach?.Invoke(plugin);
        return 0;
    }
    public int Removed()
    {
        plugin.Say($"window taken{(IsWindow(_parent) ? "" : " AFTER ITS PARENT")}");
        StandIn.OnRemove?.Invoke(plugin);
        _window?.DestroyHandle();
        _window = null;
        plugin.View = null;
        plugin.Say("window through");
        return 0;
    }
    public int OnWheel(float distance) => 1;
    public int OnKeyDown(ushort key, short keyCode, short modifiers) => 1;
    public int OnKeyUp(ushort key, short keyCode, short modifiers) => 1;
    public int GetSize(out ViewRect size) { size = new ViewRect { Right = Size.Width, Bottom = Size.Height }; return 0; }
    public int OnSize(ref ViewRect newSize)
    {
        var told = new Size(newSize.Width, newSize.Height);
        GetClientRect(_parent, out var room);
        Sized.Enqueue((told, Environment.CurrentManagedThreadId, new(room.Right, room.Bottom)));
        if (!Stubborn) Take(told);
        StandIn.OnSized?.Invoke(this, told);
        return 0;
    }
    private float _scale = 1;
    /// <summary>It gets bigger or smaller by that much from what it is.</summary>
    public int SetContentScaleFactor(float factor)
    {
        Take(new((int)Math.Round(Size.Width * factor / _scale), (int)Math.Round(Size.Height * factor / _scale)));
        _scale = factor;
        return 0;
    }
    public int OnFocus(byte state) => 0;
    public int SetFrame(nint frame)
    {
        _frame = frame == 0 ? null : (IPlugFrame)Vst3ComWrappers.Instance.GetOrCreateObjectForComInstance(frame, CreateObjectFlags.UniqueInstance);
        return 0;
    }
    public int CanResize() => StandIn.Resizes ? 0 : 1;
    public int CheckSizeConstraint(ref ViewRect rect)
    {
        if (StandIn.Allows?.Invoke(new(rect.Width, rect.Height)) is { } size) (rect.Right, rect.Bottom) = (rect.Left + size.Width, rect.Top + size.Height);
        return 0;
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint which);
    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint window, out ViewRect rect);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}

/// <summary>The halves of a plug-in that has two: each writes down whom it was connected to and who left it.</summary>
internal sealed class StandInWire(string name)
{
    private nint _peer;
    public void Say(string what) => StandIn.Log.Enqueue($"{name} {what}");
    public int Connect(nint other, bool refuses)
    {
        if (refuses) { Say("refuses"); return 1; }
        _peer = other;
        Say("connected");
        return 0;
    }
    public int Disconnect(nint other)
    {
        Say(other == 0 ? "disconnected from NOTHING" : other == _peer ? "disconnected" : "disconnected from ANOTHER");
        _peer = 0;
        return 0;
    }
    /// <summary>The end of this half.</summary>
    public int Gone() { Say(_peer == 0 ? "gone" : "gone STILL CONNECTED"); return 0; }
}

[GeneratedComClass]
internal sealed unsafe partial class StandInSound : IComponent, IAudioProcessor, IConnectionPoint
{
    /// <summary>It does not let itself be connected.</summary>
    public static bool Refuses;
    private readonly StandInWire _wire = new("sound");

    public int Connect(nint other) => _wire.Connect(other, Refuses);
    public int Disconnect(nint other) => _wire.Disconnect(other);
    public int Notify(nint message) => 0;
    public int Initialize(nint context) => 0;
    public int Terminate() => _wire.Gone();
    public int GetControllerClassId(nint classId) { StandInKnobs.Id.CopyTo(new Span<byte>((void*)classId, 16)); return 0; }
    public int SetIoMode(IoMode mode) => 0;
    public int GetBusCount(MediaType type, BusDirection dir) => type == MediaType.Audio ? 1 : 0;
    public int GetBusInfo(MediaType type, BusDirection dir, int index, out BusInfo bus) { bus = default; bus.ChannelCount = 2; return 0; }
    public int GetRoutingInfo(ref RoutingInfo inInfo, out RoutingInfo outInfo) { outInfo = default; return 1; }
    public int ActivateBus(MediaType type, BusDirection dir, int index, byte state) => 0;
    public int SetActive(byte state) => 0;
    public int SetState(nint state) => 0;
    public int GetState(nint state) => 0;
    public int SetBusArrangements(nint inputs, int numIns, nint outputs, int numOuts) => 0;
    public int GetBusArrangement(BusDirection dir, int index, ref ulong arr) { arr = 3; return 0; }
    public int CanProcessSampleSize(int symbolicSampleSize) => 0;
    public uint GetLatencySamples() => 0;
    public int SetupProcessing(ref ProcessSetup setup) => 0;
    public int SetProcessing(byte state) => 0;
    public int Process(ref ProcessData data) => 0;
    public uint GetTailSamples() => 0;
}

[GeneratedComClass]
internal sealed unsafe partial class StandInKnobs : IEditController, IConnectionPoint
{
    public static readonly byte[] Id = Convert.FromHexString("FFEEDDCCBBAA99887766554433221100");
    /// <summary>It does not let itself be connected.</summary>
    public static bool Refuses;
    private readonly StandInWire _wire = new("knobs");

    public int Connect(nint other) => _wire.Connect(other, Refuses);
    public int Disconnect(nint other) => _wire.Disconnect(other);
    public int Notify(nint message) => 0;
    public int Initialize(nint context) => 0;
    public int Terminate() => _wire.Gone();
    public int SetComponentState(nint state) => 0;
    public int SetState(nint state) => 0;
    public int GetState(nint state) => 0;
    public int GetParameterCount() => 0;
    public int GetParameterInfo(int paramIndex, out NAudio.Vst3.Interop.ParameterInfo info) { info = default; return 1; }
    public int GetParamStringByValue(uint id, double valueNormalized, nint stringOut) => 1;
    public int GetParamValueByString(uint id, nint stringIn, out double valueNormalized) { valueNormalized = 0; return 1; }
    public double NormalizedParamToPlain(uint id, double valueNormalized) => valueNormalized;
    public double PlainParamToNormalized(uint id, double plainValue) => plainValue;
    public double GetParamNormalized(uint id) => 0;
    public int SetParamNormalized(uint id, double value) => 0;
    public int SetComponentHandler(nint handler) { _wire.Say(handler == 0 ? "has no host" : "has a host"); return 0; }
    public nint CreateView(nint name) => 0;
}
