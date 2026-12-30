using System.Globalization;

namespace HSAssist.Core.Evaluation;

/// <summary>
/// Reference beats taken from an osu! beatmap's uninherited ("red") timing points. Mappers
/// time these by hand against the same audio file, usually to a few milliseconds, which makes
/// them a practical ground truth for the beat grid on the user's own songs.
/// </summary>
public sealed record OsuTimingReference(string BeatmapPath, double[] Beats, double[] Downbeats, int TimingPointCount)
{
    /// <summary>Finds a .osu file in the audio file's folder that uses that audio, or null.</summary>
    public static OsuTimingReference? FindFor(string audioPath, double durationSeconds)
    {
        string? folder = Path.GetDirectoryName(Path.GetFullPath(audioPath));
        if (folder is null) return null;
        string audioName = Path.GetFileName(audioPath);
        foreach (string osu in Directory.EnumerateFiles(folder, "*.osu").Order())
        {
            var lines = File.ReadAllLines(osu);
            string? audio = lines.FirstOrDefault(l => l.StartsWith("AudioFilename:", StringComparison.Ordinal))?["AudioFilename:".Length..].Trim();
            if (string.Equals(audio, audioName, StringComparison.OrdinalIgnoreCase))
                return Parse(osu, lines, durationSeconds);
        }
        return null;
    }

    private static OsuTimingReference? Parse(string path, string[] lines, double durationSeconds)
    {
        var points = new List<(double TimeMs, double BeatLengthMs, int Meter)>();
        bool inTiming = false;
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.StartsWith('['))
            {
                inTiming = line == "[TimingPoints]";
                continue;
            }
            if (!inTiming || line.Length == 0) continue;

            var f = line.Split(',');
            if (f.Length < 2) continue;
            double time = double.Parse(f[0], CultureInfo.InvariantCulture);
            double beatLength = double.Parse(f[1], CultureInfo.InvariantCulture);
            bool uninherited = f.Length < 7 || f[6].Trim() == "1";
            if (uninherited && beatLength > 0)
                points.Add((time, beatLength, f.Length > 2 ? int.Parse(f[2], CultureInfo.InvariantCulture) : 4));
        }
        if (points.Count == 0) return null;

        var beats = new List<double>();
        var downbeats = new List<double>();
        for (int p = 0; p < points.Count; p++)
        {
            var (start, length, meter) = points[p];
            double end = p + 1 < points.Count ? points[p + 1].TimeMs : durationSeconds * 1000;
            for (int k = 0; start + k * length < end - 1e-6; k++)
            {
                double t = (start + k * length) / 1000;
                beats.Add(t);
                if (k % meter == 0) downbeats.Add(t);
            }
        }
        return new OsuTimingReference(path, beats.ToArray(), downbeats.ToArray(), points.Count);
    }
}
