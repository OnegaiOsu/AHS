using NAudio.Vst3;

/// <summary>The few things the spike needs from a VST3 host library.</summary>
interface ISpikeHost : IDisposable
{
    string Name { get; }
    bool IsInstrument { get; }
    int Latency { get; }
    IReadOnlyList<(uint Id, string Title, double Default, bool Automatable)> Parameters();
    double GetParameter(uint id);
    /// <summary>Sets a normalised value before the next render.</summary>
    void SetParameter(uint id, double value);
    /// <summary>Renders <see cref="Signal.Frames"/> frames offline in 512-sample blocks (an instrument plays C4 from 0 to 0.4 s).</summary>
    float[] Render(float[] stereoInput);
    byte[] SaveState();
    void LoadState(byte[] state);
    /// <summary>Opens the plug-in's editor in a window and returns its size, or null without one.</summary>
    (int Width, int Height)? OpenEditor(IntPtr parent);
    void CloseEditor();
}

static class Hosts
{
    public static ISpikeHost Create(string library, string path) => library switch
    {
        "naudio" => new NAudioHost(path),
        "vst3hostsharp" => new Vst3HostSharpHost(path),
        _ => throw new ArgumentException($"Unknown library {library}"),
    };

    /// <summary>The plug-in's binary inside a .vst3 bundle (Contents\x86_64-win\*.vst3), or the path itself.</summary>
    public static string InnerBinary(string path)
    {
        if (!Directory.Exists(path)) return path;
        string folder = Path.Combine(path, "Contents", "x86_64-win");
        return Directory.EnumerateFiles(folder, "*.vst3").First();
    }
}

/// <summary>NAudio.Vst3 3.3.0.</summary>
sealed class NAudioHost : ISpikeHost
{
    private readonly Vst3Module _module;
    private readonly Vst3Plugin _plugin;
    private Vst3PluginView? _view;

    public NAudioHost(string path)
    {
        _module = Vst3Module.Load(path);
        var cls = _module.GetClasses().First(c => c.IsAudioModule);
        Name = cls.Name;
        _plugin = _module.CreatePlugin(cls, Signal.Rate, Signal.Block);
    }

    public string Name { get; }
    public bool IsInstrument => _plugin.IsInstrument;
    public int Latency => (int)_plugin.LatencySamples;

    public IReadOnlyList<(uint Id, string Title, double Default, bool Automatable)> Parameters() =>
        _plugin.Parameters.Where(p => !p.IsBypass && !p.IsHidden && !p.IsReadOnly && !p.IsProgramChange)
            .Select(p => (p.Id, p.Title, p.DefaultNormalizedValue, p.CanAutomate)).ToList();

    public double GetParameter(uint id) => _plugin.Parameters.GetById(id).NormalizedValue;

    public void SetParameter(uint id, double value) => _plugin.Parameters.GetById(id).NormalizedValue = value;

    public float[] Render(float[] stereoInput)
    {
        int inCh = _plugin.InputChannelCount, outCh = _plugin.OutputChannelCount;
        var output = new float[Signal.Frames * 2];
        if (IsInstrument && Environment.GetEnvironmentVariable("SPIKE_INSTRUMENT_PROVIDER") == "1")
        {
            // The library's own instrument path: Vst3InstrumentSampleProvider drives Process.
            _plugin.ResetEventSchedule();
            _plugin.ScheduleNoteOn(0, 60, 0.8f, 0);
            _plugin.ScheduleNoteOff((long)(0.4 * Signal.Rate), 60, 0f, 0);
            var provider = new Vst3InstrumentSampleProvider(_plugin, null!);
            int ch = provider.WaveFormat.Channels;
            var buffer = new float[Signal.Block * ch];
            for (int start = 0; start < Signal.Frames; start += Signal.Block)
            {
                int n = Math.Min(Signal.Block, Signal.Frames - start);
                provider.Read(buffer.AsSpan(0, n * ch));
                for (int i = 0; i < n; i++)
                {
                    output[(start + i) * 2] = buffer[i * ch];
                    output[(start + i) * 2 + 1] = buffer[i * ch + Math.Min(1, ch - 1)];
                }
            }
            return output;
        }
        if (IsInstrument && Environment.GetEnvironmentVariable("SPIKE_MUSICAL_CONTEXT") == "1")
        {
            var context = new Vst3MusicalContext(true, 0, 0, 0, 120, 4, 4);
            _plugin.SetMusicalContext(ref context);
        }
        var inBlock = new float[Signal.Block * Math.Max(1, inCh)];
        var outBlock = new float[Signal.Block * Math.Max(1, outCh)];
        if (IsInstrument)
        {
            _plugin.ResetEventSchedule();
            _plugin.ScheduleNoteOn(0, 60, 0.8f, 0);
            _plugin.ScheduleNoteOff((long)(0.4 * Signal.Rate), 60, 0f, 0);
        }
        for (int start = 0; start < Signal.Frames; start += Signal.Block)
        {
            int n = Math.Min(Signal.Block, Signal.Frames - start);
            Array.Clear(inBlock);
            if (!IsInstrument)
                for (int i = 0; i < n; i++)
                    for (int c = 0; c < inCh; c++)
                        inBlock[i * inCh + c] = stereoInput[(start + i) * 2 + Math.Min(c, 1)];
            _plugin.Process(inBlock.AsSpan(0, n * inCh), outBlock.AsSpan(0, n * outCh), n);
            for (int i = 0; i < n; i++)
            {
                output[(start + i) * 2] = outBlock[i * outCh];
                output[(start + i) * 2 + 1] = outBlock[i * outCh + Math.Min(1, outCh - 1)];
            }
        }
        return output;
    }

    public byte[] SaveState() => _plugin.SaveState();
    public void LoadState(byte[] state) => _plugin.LoadState(state);

    public (int Width, int Height)? OpenEditor(IntPtr parent)
    {
        _view = _plugin.CreateView();
        if (_view is null) return null;
        _view.AttachTo(parent, 1f);
        var size = _view.GetSize();
        return (size.Width, size.Height);
    }

    public void CloseEditor()
    {
        _view?.Detach();
        _view?.Dispose();
        _view = null;
    }

    public void Dispose()
    {
        CloseEditor();
        _plugin.Dispose();
        _module.Dispose();
    }
}

/// <summary>Vst3HostSharp 1.0.568-r (a C++ interop DLL with a managed wrapper).</summary>
sealed class Vst3HostSharpHost : ISpikeHost
{
    private readonly Vst3HostSharp.Vst3Plugin _plugin;
    private readonly Vst3HostSharp.Vst3PluginInfo _info;

    public Vst3HostSharpHost(string path)
    {
        _info = new Vst3HostSharp.Vst3PluginInfo(path);
        if (!_info.CanLoadVst) throw new InvalidOperationException($"Vst3HostSharp's probe could not load it: {_info.GetInfoList()}");
        Name = _info.Name;
        _plugin = new Vst3HostSharp.Vst3Plugin(_info.InnerVst3FilePath) { PluginType = _info.PluginType };
        _plugin.InitializePlugin(Signal.Block, Signal.Rate, IntPtr.Zero);
        if (_plugin.AudioProcessor is null) throw new InvalidOperationException($"No audio processor: {_plugin.PluginLoadResults}");
    }

    public string Name { get; }
    public bool IsInstrument => _plugin.PluginType == Vst3HostSharp.StructsAndEnums.VstType.VstInstrument;
    public int Latency => -1;    // not exposed

    public IReadOnlyList<(uint Id, string Title, double Default, bool Automatable)> Parameters()
    {
        var list = new List<(uint, string, double, bool)>();
        for (int i = 0; i < _plugin.GetParameterCount(); i++)
        {
            var p = _plugin.GetParameterInfo(i);
            var flags = p.Flags;
            if (flags.HasFlag(Vst3HostSharp.ManagedParameterInfo.ParameterFlags.IsBypass)
                || flags.HasFlag(Vst3HostSharp.ManagedParameterInfo.ParameterFlags.IsHidden)
                || flags.HasFlag(Vst3HostSharp.ManagedParameterInfo.ParameterFlags.IsReadOnly)
                || flags.HasFlag(Vst3HostSharp.ManagedParameterInfo.ParameterFlags.IsProgramChange)) continue;
            list.Add((p.Id, p.Title, p.DefaultNormalizedValue, flags.HasFlag(Vst3HostSharp.ManagedParameterInfo.ParameterFlags.CanAutomate)));
        }
        return list;
    }

    private readonly Dictionary<uint, double> _pending = [];

    public double GetParameter(uint id) => _plugin.GetParameterNormalized(id);

    public void SetParameter(uint id, double value)
    {
        _plugin.SetParameterNormalized(id, value);   // the controller (what the editor shows)
        _pending[id] = value;                        // the processor, with the next block
    }

    public float[] Render(float[] stereoInput)
    {
        var processor = _plugin.AudioProcessor;
        var data = processor.managedProcessData;
        var output = new float[Signal.Frames * 2];
        for (int start = 0; start < Signal.Frames; start += Signal.Block)
        {
            int n = Math.Min(Signal.Block, Signal.Frames - start);
            processor.ClearEvents();
            foreach (var (id, value) in _pending) processor.AddParameterData(id, value);
            _pending.Clear();
            if (IsInstrument)
            {
                long off = (long)(0.4 * Signal.Rate);
                if (start == 0) { var on = Vst3HostSharp.EventFactory.CreateNoteOnEvent(60, 0.8f, 0, 0, 0, 1); processor.AddEvent(ref on); }
                if (off >= start && off < start + n) { var o = Vst3HostSharp.EventFactory.CreateNoteOffEvent(60, 0f, 0, 0, (int)(off - start), 1); processor.AddEvent(ref o); }
            }
            foreach (var bus in data.Inputs ?? [])
                for (int c = 0; c < bus.NumChannels; c++)
                {
                    var buffer = bus.ChannelBuffers32![c];
                    Array.Clear(buffer);
                    if (!IsInstrument)
                        for (int i = 0; i < n; i++) buffer[i] = stereoInput[(start + i) * 2 + Math.Min(c, 1)];
                }
            processor.PerformProcessData();
            var main = data.Outputs![0];
            for (int i = 0; i < n; i++)
            {
                output[(start + i) * 2] = main.ChannelBuffers32![0][i];
                output[(start + i) * 2 + 1] = main.ChannelBuffers32![Math.Min(1, main.NumChannels - 1)][i];
            }
        }
        return output;
    }

    public byte[] SaveState() => _plugin.GetState();
    public void LoadState(byte[] state) => _plugin.SetState(state);

    public (int Width, int Height)? OpenEditor(IntPtr parent)
    {
        if (!_plugin.HasEditor || !_plugin.ShowEditor(parent, 0)) return null;
        int w = 0, h = 0;
        _plugin.GetEditorSize(ref w, ref h);
        return (w, h);
    }

    public void CloseEditor() { }     // no public close: the window is destroyed with its parent

    public void Dispose()
    {
        _plugin.Dispose();
        _info.DisposePointer();
    }
}
