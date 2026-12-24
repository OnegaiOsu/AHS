using NAudio.Vst3;

namespace HSAssist.PluginHost;

/// <summary>
/// How the host presents itself to plug-ins: playback on a device runs them in real time, bounces and renders in
/// kOffline, and both offer the same services (note ids, a transport context for effects too, output lists).
/// Setting HSASSIST_PLUGIN_COMPAT turns the extras off (the NAudio.Vst3 3.3.0 way: kOffline everywhere, no ids,
/// no context for effects, no output lists) for finding out whether one of them is what a plug-in dislikes.
/// </summary>
internal static class HostOptions
{
    private static bool Compat => Environment.GetEnvironmentVariable("HSASSIST_PLUGIN_COMPAT") is { Length: > 0 };

    /// <summary>For plug-ins on a real audio device.</summary>
    public static Vst3PluginOptions Live => Compat ? new Vst3PluginOptions() : Vst3PluginOptions.Live;

    /// <summary>For bounces, renders, parameter lists and editors' own instances.</summary>
    public static Vst3PluginOptions Offline => Compat ? new Vst3PluginOptions() : Vst3PluginOptions.Offline;

    /// <summary>
    /// Blocks a changed parameter gets before the plug-in's state is read. Pro-Q 3 has it in its state after the block
    /// that brought it (measured with <c>--probe --window</c>); the others are room for plug-ins that take longer.
    /// </summary>
    public const int TakeBlocks = 3;

    /// <summary>Runs an instance nobody plays over a little silence, so what was set on it is in its state.</summary>
    public static void TakeValues(LoadedPlugin loaded)
    {
        using var warming = Trail.Record.In(HSAssist.Plugins.HostStep.WarmUp, loaded.Number);
        var plugin = loaded.Plugin;
        const int frames = 256;
        var input = new float[frames * Math.Max(1, plugin.InputChannelCount)];
        var output = new float[frames * Math.Max(1, plugin.OutputChannelCount)];
        for (int i = 0; i < TakeBlocks; i++) plugin.Process(input, output, frames);
    }
}
