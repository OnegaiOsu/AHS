using AHS.Plugins;
using NAudio.Vst3;

namespace AHS.PluginHost;

/// <summary>A plug-in failed as it was loaded: which one and at what, in words for the user ("Serum 2 did not take its settings: …").</summary>
internal sealed class PluginFailedException(string name, string what, Exception why) : Exception($"{name} {what}: {why.Message}", why)
{
    /// <summary>The same without the name.</summary>
    public string What => $"{what}: {InnerException!.Message}";
}

/// <summary>
/// A plug-in in this host: its file and the instance made from it. Plug-ins are loaded, given their settings, asked for them and let go
/// here only, each step marked in the record (<see cref="Trail"/>): if it takes the process down, the app can say which plug-in it was.
/// </summary>
internal sealed class LoadedPlugin : IDisposable
{
    private readonly Vst3Module _module;
    private bool _gone;
    /// <summary>Those that never ended their last block: nothing of them is cleared away.</summary>
    private static readonly List<LoadedPlugin> Staying = [];

    public string Path { get; }
    public Vst3ClassInfo Class { get; }
    public Vst3Plugin Plugin { get; }
    /// <summary>What it calls itself, or its file.</summary>
    private string Name => string.IsNullOrEmpty(Class?.Name) ? System.IO.Path.GetFileNameWithoutExtension(Path) : Class.Name;
    /// <summary>Its number in the record.</summary>
    public int Number { get; }
    /// <summary>Its maker (the file's, for a plug-in that leaves its own empty).</summary>
    public string Vendor => string.IsNullOrWhiteSpace(Class.Vendor) ? Plugins.FactoryVendor(_module) : Class.Vendor;

    /// <param name="path">Its file, one of those installed (<see cref="PluginList"/>): another one is not loaded.</param>
    /// <param name="lane">The track it is on, and <paramref name="device"/> its place there ("": it is loaded for something else).</param>
    public LoadedPlugin(string path, string classId, int rate, int block, Vst3PluginOptions options, string lane = "", string device = "")
    {
        if (!PluginList.Installed.Has(path)) throw new InvalidOperationException($"{System.IO.Path.GetFileNameWithoutExtension(path)} is not an installed plug-in.");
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
        catch (Exception e)
        {
            module?.Dispose();
            Trail.Record.Gone(Number);
            if (e is OutOfMemoryException) throw;
            throw new PluginFailedException(Name, "could not be loaded", e);
        }
        Trail.Loaded(path, Number);
    }

    /// <summary>Gives it saved settings.</summary>
    public void LoadState(string state)
    {
        try { using (Trail.Record.Do(HostStep.SettingsIn, Number)) Plugin.LoadState(StateStore.Bytes(state)); }
        catch (Exception e) when (e is not OutOfMemoryException) { throw new PluginFailedException(Name, "did not take its settings", e); }
        if (StateStore.IsKept(state)) Tidy();
    }

    /// <summary>
    /// Its first blocks of sound, when it often sets things up (allocates, builds tables). Silence only: a signal would leave a tail
    /// (a reverb's) that is heard when the device is added.
    /// </summary>
    public void WarmUp(int frames)
    {
        var left = new float[frames];
        var right = new float[frames];
        try
        {
            using (Trail.Record.Do(HostStep.WarmUp, Number))
                for (int i = 0; i < 16; i++) Plugin.ProcessStereo(left, right, frames, silentInput: true);
            if (Plugin.IsInstrument) Plugin.ResetEventSchedule();
        }
        catch (Exception e) when (e is not OutOfMemoryException) { throw new PluginFailedException(Name, "failed at its first sound", e); }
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
            // It is still in a block and never came back: its file stays in use, and is not told of the end.
            if (Plugin.StillRunning)
            {
                lock (Staying) Staying.Add(this);
                HostLog.Line($"{Name} was let go of while it was still making sound, and stays until the host ends");
                return;
            }
            _module.Dispose();
        }
        Trail.Record.Gone(Number);
        Trail.LookAtFiles(Path);
    }
}
