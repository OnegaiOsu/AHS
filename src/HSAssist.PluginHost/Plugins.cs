using System.Text.Json;
using System.Text.Json.Nodes;
using HSAssist.Plugins;
using NAudio.Vst3;

namespace HSAssist.PluginHost;

/// <summary>The plug-ins loaded in this host, by instance id, and the operations on them.</summary>
internal sealed class Plugins(Control ui) : IDisposable
{
    private sealed record Loaded(Vst3Module Module, Vst3Plugin Plugin, string Path);
    private readonly Dictionary<int, Loaded> _loaded = [];
    private int _next;

    public Control Ui { get; } = ui;

    public object? Handle(string op, JsonNode? args) => op switch
    {
        Ops.Hello => new HelloResult(Protocol.Version, Environment.ProcessId, "NAudio.Vst3 3.3.0"),
        Ops.Scan => Scan(Parse<ScanArgs>(args).Path),
        Ops.Load => Load(Parse<LoadArgs>(args)),
        Ops.Unload => Unload(Parse<InstanceArgs>(args).Instance),
        Ops.Parameters => ParametersOf(Get(Parse<InstanceArgs>(args).Instance)),
        Ops.SetParameter => SetParameter(Parse<SetParameterArgs>(args)),
        Ops.GetState => GetState(Parse<InstanceArgs>(args).Instance),
        Ops.SetState => SetState(Parse<StateBlob>(args)),
        Ops.Render => ChainRenderer.Render(Parse<RenderArgs>(args)),
        _ => throw new InvalidOperationException($"Unknown operation \"{op}\"."),
    };

    private static T Parse<T>(JsonNode? args) =>
        args.Deserialize<T>(Protocol.Json) ?? throw new InvalidOperationException($"Missing arguments ({typeof(T).Name}).");

    private Loaded Get(int instance) =>
        _loaded.TryGetValue(instance, out var loaded) ? loaded : throw new InvalidOperationException($"No plug-in instance {instance} (the host may have restarted).");

    /// <summary>The audio classes in a module, without creating any of them.</summary>
    private static List<PluginClass> Scan(string path)
    {
        using var module = Vst3Module.Load(PluginScanner.Binary(path));
        string vendor = FactoryVendor(module);
        return module.GetClasses().Where(c => c.IsAudioModule).Select(c => ToClass(c, vendor)).ToList();
    }

    /// <summary>The vendor the module's factory names, for classes that leave theirs empty (FabFilter does).</summary>
    private static string FactoryVendor(Vst3Module module)
    {
        try { return module.GetFactoryInfo().Vendor ?? ""; }
        catch (Exception e) when (e is not OutOfMemoryException) { return ""; }
    }

    private static PluginClass ToClass(Vst3ClassInfo c, string vendor) => new(
        c.ClassId.ToString() ?? "", c.Name ?? "", string.IsNullOrWhiteSpace(c.Vendor) ? vendor : c.Vendor, c.Version ?? "", c.Category ?? "",
        c.SubCategories ?? "", c.IsInstrument, c.IsEffect);

    private LoadResult Load(LoadArgs args)
    {
        var module = Vst3Module.Load(PluginScanner.Binary(args.Path));
        try
        {
            var cls = module.GetClasses().FirstOrDefault(c => c.IsAudioModule && c.ClassId.ToString() == args.ClassId)
                      ?? throw new InvalidOperationException($"No plug-in {args.ClassId} in {Path.GetFileName(args.Path)}.");
            var plugin = module.CreatePlugin(cls, args.SampleRate, args.BlockSize);
            int instance = ++_next;
            _loaded[instance] = new(module, plugin, args.Path);
            bool hasEditor;
            using (var view = plugin.CreateView()) hasEditor = view is not null;
            return new(instance, cls.Name ?? "", string.IsNullOrWhiteSpace(cls.Vendor) ? FactoryVendor(module) : cls.Vendor, plugin.IsInstrument, (int)plugin.LatencySamples, (int)Math.Min(int.MaxValue, plugin.TailSamples),
                       plugin.InputChannelCount, plugin.OutputChannelCount, Visible(plugin).Count(), hasEditor);
        }
        catch
        {
            module.Dispose();
            throw;
        }
    }

    private object? Unload(int instance)
    {
        if (_loaded.Remove(instance, out var loaded))
        {
            loaded.Plugin.Dispose();
            loaded.Module.Dispose();
        }
        return null;
    }

    private static IEnumerable<Vst3Parameter> Visible(Vst3Plugin plugin) =>
        plugin.Parameters.Where(p => !p.IsBypass && !p.IsHidden && !p.IsReadOnly && !p.IsProgramChange);

    private static List<ParameterInfo> ParametersOf(Loaded loaded) =>
        Visible(loaded.Plugin).Select(p => new ParameterInfo(p.Id, p.Title ?? "", p.Units ?? "", p.StepCount, p.DefaultNormalizedValue,
                                                             p.NormalizedValue, p.CanAutomate, p.DisplayValue ?? "")).ToList();

    private ParameterInfo SetParameter(SetParameterArgs args)
    {
        var p = Get(args.Instance).Plugin.Parameters.GetById(args.Id);
        p.NormalizedValue = Math.Clamp(args.Value, 0, 1);
        return new(p.Id, p.Title ?? "", p.Units ?? "", p.StepCount, p.DefaultNormalizedValue, p.NormalizedValue, p.CanAutomate, p.DisplayValue ?? "");
    }

    /// <summary>
    /// The plug-in's state. Parameter changes reach the processor only with a process call, so one
    /// short block of silence goes through first; otherwise the saved state misses the latest edits.
    /// </summary>
    private StateBlob GetState(int instance)
    {
        var plugin = Get(instance).Plugin;
        Flush(plugin);
        return new(instance, Convert.ToBase64String(plugin.SaveState()));
    }

    private static void Flush(Vst3Plugin plugin)
    {
        const int frames = 32;
        var input = new float[frames * Math.Max(1, plugin.InputChannelCount)];
        var output = new float[frames * Math.Max(1, plugin.OutputChannelCount)];
        plugin.Process(input, output, frames);
    }

    private object? SetState(StateBlob blob)
    {
        Get(blob.Instance).Plugin.LoadState(Convert.FromBase64String(blob.State));
        return null;
    }

    public void Dispose()
    {
        foreach (int instance in _loaded.Keys.ToList()) Unload(instance);
    }
}
