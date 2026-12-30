using System.Collections.Concurrent;
using NAudio.Vst3;

namespace HSAssist.PluginHost;

/// <summary>
/// The values a plug-in has when it is newly loaded, noted once per plug-in from an instance that is made anyway, before its
/// state goes in. Some start away from the defaults they report (a start-up preset of their own): there this is what
/// "not changed" means.
/// </summary>
internal static class FreshValues
{
    private static readonly ConcurrentDictionary<string, Dictionary<uint, double>> Known = new(StringComparer.OrdinalIgnoreCase);

    private static string Key(string path, string classId) => $"{path}|{classId}";

    /// <summary>Right after an instance is made, before its state is loaded.</summary>
    public static void Note(Vst3Plugin plugin, string path, string classId)
    {
        string key = Key(path, classId);
        if (Known.ContainsKey(key)) return;
        try
        {
            var values = new Dictionary<uint, double>();
            foreach (var p in plugin.Parameters) values[p.Id] = p.NormalizedValue;
            Known.TryAdd(key, values);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { HostLog.Line($"the first values of {path} could not be read: {e.Message}"); }
    }

    /// <summary>A parameter's default: the one reported, or the value a new instance has instead.</summary>
    public static double Of(string path, string classId, uint id, double reported) => Of(Known.GetValueOrDefault(Key(path, classId)), id, reported);

    internal static double Of(IReadOnlyDictionary<uint, double>? fresh, uint id, double reported) =>
        fresh is not null && fresh.TryGetValue(id, out double value) && Math.Abs(value - reported) > 1e-4 ? value : reported;
}
