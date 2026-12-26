using Mapping_Tools.Core.BeatmapHelper;

namespace HSAssist.Osu;

/// <summary>
/// Empty sliderslide files: with one for a sample set and custom index, the sliders there make no slide sound (without one
/// osu! plays the skin's). Only those a slider of the mapset plays get one: Mapset Cleaner takes the others out as unused. A
/// hitsound difficulty has no sliders, so its own come once its hitsounds are in a difficulty that does.
/// </summary>
internal static class SilentSlides
{
    private const string Slide = "-sliderslide", Normal = "-hitnormal";
    private static readonly string[] Sets = ["normal", "soft", "drum"];

    /// <summary>A WAV file with a header and no sound (44 bytes: what the ranking criteria ask of a silent hitsound).</summary>
    private static readonly byte[] Empty =
    [
        .. "RIFF"u8, 36, 0, 0, 0, .. "WAVEfmt "u8, 16, 0, 0, 0, 1, 0, 2, 0, 0x44, 0xAC, 0, 0, 0x10, 0xB1, 2, 0, 4, 0, 16, 0, .. "data"u8, 0, 0, 0, 0,
    ];

    /// <summary>The slides of every sample set and custom index a difficulty uses, as file names without extensions (one that cannot be read, or of another mode: none).</summary>
    public static HashSet<string> NamesFor(string osuFile)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var (map, _, _) = OsuFiles.Decode(File.ReadAllText(osuFile));
        if (map is null || SampleUse.ModeOf(map) != 0) return names;
        string own = SetOf(map);
        try
        {
            foreach (string name in SampleUse.Played(map))
                if (name.Contains(Slide, StringComparison.OrdinalIgnoreCase)) names.Add(name);
                else if (name.Contains(Normal, StringComparison.OrdinalIgnoreCase)) names.Add(name.Replace(Normal, Slide, StringComparison.OrdinalIgnoreCase));
            // The line's own set too: a slider's body plays that one when its object has none.
            foreach (var o in map.GetTimeline().TimelineObjects)
                if (map.BeatmapTiming.GetTimingPointAtTime(o.Time + 5) is { SampleIndex: > 0 } line)
                    names.Add($"{SetOf(line, own)}{Slide}{(line.SampleIndex == 1 ? "" : line.SampleIndex)}");
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return []; }
        return names;
    }

    /// <summary>The slides the sliders of these difficulties play, as file names without extensions (one that cannot be read, or of another mode: none).</summary>
    public static HashSet<string> PlayedIn(IEnumerable<string> osuFiles)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in osuFiles)
        {
            var (map, _, _) = OsuFiles.Decode(File.ReadAllText(file));
            if (map is null || SampleUse.ModeOf(map) != 0) continue;
            try { names.UnionWith(SampleUse.Played(map).Where(n => n.Contains(Slide, StringComparison.OrdinalIgnoreCase))); }
            catch (Exception e) when (e is not OutOfMemoryException) { /* an object it has no answer for */ }
        }
        return names;
    }

    /// <summary>The difficulty's own sample set, in small letters.</summary>
    public static string SetOf(Beatmap map) =>
        map.General.TryGetValue("SampleSet", out var set) && Sets.Contains(set.Value.Trim().ToLowerInvariant()) ? set.Value.Trim().ToLowerInvariant() : Sets[0];

    /// <summary>A line's sample set: the difficulty's when it has none of its own.</summary>
    public static string SetOf(TimingPoint line, string own) => line.SampleSet.ToString().ToLowerInvariant() is var set && Sets.Contains(set) ? set : own;

    public static void Write(string path) => File.WriteAllBytes(path, Empty);

    /// <summary>A slide with nothing in it, ours or anyone's.</summary>
    public static bool Is(string path) =>
        Path.GetFileName(path).Contains(Slide, StringComparison.OrdinalIgnoreCase) && new FileInfo(path) is { Exists: true, Length: <= 44 };
}
