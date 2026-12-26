using HSAssist.Plugins;
using NAudio.Vst3;

namespace HSAssist.PluginHost;

/// <summary>
/// A plug-in in this host: its file and the instance made from it. Plug-ins are loaded, given their settings, asked for them and let go
/// here only, each step marked in the record (<see cref="Trail"/>): if it takes the process down, the app can say which plug-in it was.
/// </summary>
internal sealed class LoadedPlugin : IDisposable
{
    private readonly Vst3Module _module;
    private bool _gone;

    public string Path { get; }
    public Vst3ClassInfo Class { get; }
    public Vst3Plugin Plugin { get; }
    /// <summary>Its number in the record.</summary>
    public int Number { get; }
    /// <summary>Its maker (the file's, for a plug-in that leaves its own empty).</summary>
    public string Vendor => string.IsNullOrWhiteSpace(Class.Vendor) ? Plugins.FactoryVendor(_module) : Class.Vendor;

    /// <param name="path">Its file, one of those installed (<see cref="PluginList"/>): another one is not loaded.</param>
    /// <param name="lane">The track it is on, and <paramref name="device"/> its place there ("": it is loaded for something else).</param>
    public LoadedPlugin(string path, string classId, int rate, int block, Vst3PluginOptions options, string lane = "", string device = "")
    {
        if (!PluginList.Installed.Has(path)) throw new InvalidOperationException($"{System.IO.Path.GetFileNameWithoutExtension(path)} is not one of the plug-ins installed on this computer.");
        Path = path;
        Number = Trail.Record.Add(System.IO.Path.GetFileNameWithoutExtension(path), path, lane, device);
        using var loading = Trail.Record.Do(HostStep.Load, Number);
        Vst3Module? module = null;
        try
        {
            _module = module = Vst3Module.Load(PluginScanner.Binary(path));
            Class = module.GetClasses().FirstOrDefault(c => c.IsAudioModule && c.ClassId.ToString() == classId)
                    ?? throw new InvalidOperationException($"No plug-in {classId} in {System.IO.Path.GetFileName(path)}.");
            Trail.Record.Name(Number, Class.Name ?? "");
            Plugin = module.CreatePlugin(Class, rate, block, options);
        }
        catch
        {
            module?.Dispose();
            Trail.Record.Gone(Number);
            throw;
        }
        Trail.Loaded(path, Number);
    }

    /// <summary>Gives it saved settings.</summary>
    public void LoadState(string state)
    {
        using (Trail.Record.Do(HostStep.SettingsIn, Number)) Plugin.LoadState(StateStore.Bytes(state));
        if (StateStore.IsKept(state)) Tidy();
    }

    /// <summary>Its settings now.</summary>
    public string SaveState()
    {
        string state;
        using (Trail.Record.Do(HostStep.SettingsOut, Number)) state = StateStore.Keep(Plugin.SaveState());
        if (StateStore.IsKept(state)) Tidy();
        return state;
    }

    /// <summary>The copies made on the way are hundreds of megabytes, which .NET would leave lying about. In the background: playback goes on.</summary>
    private static void Tidy() => GC.Collect(2, GCCollectionMode.Forced, blocking: false);

    /// <summary>One block of sound outside of playback.</summary>
    public void Render(ReadOnlySpan<float> input, Span<float> output, int frames)
    {
        Trail.Record.Rendering(Number);
        try { Plugin.Process(input, output, frames); }
        finally { Trail.Record.Rendering(-1); }
    }

    /// <summary>The plug-in goes; its file stays, with those that came with it (<see cref="Trail.LookAtFiles"/>).</summary>
    public void Dispose()
    {
        if (_gone) return;
        _gone = true;
        Trail.LookAtFiles(Path);
        using (Trail.Record.Do(HostStep.Remove, Number))
        {
            Plugin.Dispose();
            _module.Dispose();
        }
        Trail.Record.Gone(Number);
        Trail.LookAtFiles(Path);
    }
}
