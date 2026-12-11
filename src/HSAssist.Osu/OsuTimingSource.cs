using System.Globalization;
using HSAssist.Core.Beats;

namespace HSAssist.Osu;

/// <summary>A difficulty whose timing can be lifted for a song.</summary>
/// <param name="Path">The .osu file.</param>
/// <param name="Version">Its difficulty name.</param>
/// <param name="Mode">0 standard, 1 taiko, 2 catch, 3 mania.</param>
/// <param name="Objects">Hit objects.</param>
/// <param name="RedLines">Uninherited timing points.</param>
/// <param name="Bpm">Tempo of the first red line.</param>
/// <param name="FirstOffsetMs">Where the first red line sits.</param>
/// <param name="AudioLeadInMs">Silence osu! plays before the song; it does not move any time in the file.</param>
public sealed record OsuTimingCandidate(string Path, string Version, int Mode, int Objects, int RedLines, double Bpm,
    double FirstOffsetMs, int AudioLeadInMs);

/// <summary>
/// Lifts timing from a song's osu! mapset. A difficulty counts only when its AudioFilename names
/// the song's own file, so a mapset folder with several songs, or a renamed copy, is not mixed up.
/// Plain text parsing: it also works on files Mapping Tools cannot read.
/// </summary>
public static class OsuTimingSource
{
    /// <summary>Difficulties next to <paramref name="audioPath"/> that play it, most objects first.</summary>
    public static IReadOnlyList<OsuTimingCandidate> Find(string audioPath)
    {
        string? folder = System.IO.Path.GetDirectoryName(audioPath);
        if (folder is null || !Directory.Exists(folder)) return [];
        string audioName = System.IO.Path.GetFileName(audioPath);
        var list = new List<OsuTimingCandidate>();
        foreach (string file in Directory.EnumerateFiles(folder, "*.osu"))
        {
            var parsed = Parse(File.ReadAllLines(file));
            if (!string.Equals(parsed.AudioFilename, audioName, StringComparison.OrdinalIgnoreCase)) continue;
            if (parsed.RedLines.Count == 0) continue;
            list.Add(new OsuTimingCandidate(file, parsed.Version ?? System.IO.Path.GetFileNameWithoutExtension(file), parsed.Mode,
                parsed.ObjectTimes.Count, parsed.RedLines.Count, Math.Round(parsed.RedLines[0].Bpm, 3),
                parsed.RedLines[0].OffsetMs, parsed.AudioLeadIn));
        }
        return list.OrderByDescending(c => c.Objects).ThenBy(c => c.Version, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The difficulty's red lines as a timing map (audio offset as given).</summary>
    public static TimingMap Lift(string osuPath, double audioOffsetMs = 0) =>
        new(Parse(File.ReadAllLines(osuPath)).RedLines, audioOffsetMs, TimingSources.Osu, osuPath);

    /// <summary>Hit object start times in milliseconds.</summary>
    public static IReadOnlyList<double> ObjectTimes(string osuPath) => Parse(File.ReadAllLines(osuPath)).ObjectTimes;

    private sealed record Parsed(string? AudioFilename, string? Version, int Mode, int AudioLeadIn, List<RedLine> RedLines, List<double> ObjectTimes);

    private static Parsed Parse(string[] lines)
    {
        string section = "";
        string? audio = null, version = null;
        int mode = 0, leadIn = 0;
        var red = new List<RedLine>();
        var objects = new List<double>();
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal)) continue;
            if (line.StartsWith('[') && line.EndsWith(']')) { section = line; continue; }
            switch (section)
            {
                case "[General]" or "[Metadata]":
                    int colon = line.IndexOf(':');
                    if (colon < 0) break;
                    string key = line[..colon].Trim(), value = line[(colon + 1)..].Trim();
                    if (key == "AudioFilename") audio = value;
                    else if (key == "Mode") int.TryParse(value, CultureInfo.InvariantCulture, out mode);
                    else if (key == "AudioLeadIn") int.TryParse(value, CultureInfo.InvariantCulture, out leadIn);
                    else if (key == "Version") version = value;
                    break;
                case "[TimingPoints]":
                    var f = line.Split(',');
                    if (f.Length < 2 || !TryDouble(f[0], out double offset) || !TryDouble(f[1], out double beatLength)) break;
                    // Old files have no "uninherited" field: a positive beat length is a red line.
                    bool uninherited = f.Length > 6 ? f[6].Trim() == "1" : beatLength > 0;
                    if (!uninherited || beatLength <= 0) break;
                    int meter = f.Length > 2 && int.TryParse(f[2], CultureInfo.InvariantCulture, out int m) && m > 0 ? m : 4;
                    red.Add(new RedLine(offset, beatLength, meter));
                    break;
                case "[HitObjects]":
                    var o = line.Split(',');
                    if (o.Length > 2 && TryDouble(o[2], out double time)) objects.Add(time);
                    break;
            }
        }
        return new Parsed(audio, version, mode, leadIn, red.OrderBy(r => r.OffsetMs).ToList(), objects);
    }

    private static bool TryDouble(string text, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
}
