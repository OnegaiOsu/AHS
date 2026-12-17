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
}
