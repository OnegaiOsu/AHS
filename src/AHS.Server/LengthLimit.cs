using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HSAssist.Core.Audio;
using HSAssist.Osu;

namespace HSAssist.Server;

/// <summary>
/// The longest a track's sounds may be in the export, for a mapset that has to get smaller (<see cref="OsuEndpoints.OsuSettings.Limits"/>):
/// a longer one ends there with a short fade. Nothing is cut that the user set no limit for, and playback has every sound whole.
/// </summary>
internal static class LengthLimit
{
    /// <summary>A sound this little (seconds) over its limit stays whole: cutting it saves nothing.</summary>
    internal const double Slack = 0.01;

    /// <summary>How long the fade before the cut is, in seconds.</summary>
    internal static double FadeFor(double limit) => Math.Min(0.08, limit / 5);

    /// <summary>The placed sounds with the long ones cut (without <paramref name="render"/>, the cut files are only named).</summary>
    public static List<OsuEndpoints.LanePlaced> Apply(ProjectSession p, IReadOnlyDictionary<string, double> limits, List<OsuEndpoints.LanePlaced> placed, bool render)
    {
        if (limits.Count == 0) return placed;
        string folder = Path.GetFullPath(Path.Combine(OsuEndpoints.WorkFolder(p), SampleBouncer.Folder));
        var most = placed.Select(x => x.Limit(limits)).ToList();
        var lengths = new ConcurrentDictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        Parallel.ForEach(placed.Where((_, i) => most[i] is not null).Select(x => x.File).Distinct(StringComparer.OrdinalIgnoreCase),
                         file => lengths[file] = SoundHeader.Of(file)?.Seconds ?? 0);
        var cuts = new Dictionary<(string File, int Ms), string>();
        var result = new List<OsuEndpoints.LanePlaced>(placed.Count);
        for (int i = 0; i < placed.Count; i++)
        {
            var x = placed[i];
            // One that is not rendered yet is taken for a long one.
            if (most[i] is { } limit && (lengths[x.File] > limit + Slack || !PackedSound.Exists(x.File)))
            {
                int ms = (int)Math.Round(limit * 1000);
                if (!cuts.TryGetValue((x.File, ms), out string? cut)) cuts[(x.File, ms)] = cut = RenderCache.Ask(PathOf(folder, x.File, ms));
                x = x with { File = cut, Uncut = x.File };
            }
            result.Add(x);
        }
        var missing = cuts.Where(c => !PackedSound.Exists(c.Value)).ToList();
        RenderAhead.Want(RenderAhead.Cuts, count: missing.Count);
        if (render && missing.Count > 0)
        {
            var progress = ExportProgress.Current;
            progress?.Track(RenderAhead.Cuts, null);
            Parallel.ForEach(missing, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) }, c =>
            {
                Directory.CreateDirectory(folder);
                SampleBouncer.Save(c.Value, Cut(AudioFile.Read(c.Key.File), c.Key.Ms / 1000.0));
                progress?.Made(RenderAhead.Cuts);
            });
        }
        return result;
    }

    /// <summary>The sound up to its limit, with a fade before it.</summary>
    internal static AudioBuffer Cut(AudioBuffer audio, double seconds)
    {
        int length = Math.Min(audio.Length, (int)Math.Round(seconds * audio.SampleRate)), fade = Math.Min(length, (int)(FadeFor(seconds) * audio.SampleRate));
        return new AudioBuffer(audio.SampleRate, [.. audio.Channels.Select(channel =>
        {
            float[] part = channel[..length];
            for (int i = 0; i < fade; i++) part[length - 1 - i] *= (float)(0.5 - 0.5 * Math.Cos(Math.PI * i / fade));
            return part;
        })]);
    }

    /// <summary>
    /// The cut file, always among the project's rendered sounds. Those are named by what is in them; a file of the user's by
    /// its place, size and time, as another one may take its name.
    /// </summary>
    private static string PathOf(string folder, string file, int ms)
    {
        string full = Path.GetFullPath(file), name = Path.GetFileNameWithoutExtension(file);
        if (full.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return Path.Combine(folder, $"{name}-max{ms}.wav");
        var info = new FileInfo(full);
        string key = string.Create(CultureInfo.InvariantCulture, $"max1|{full.ToLowerInvariant()}|{(info.Exists ? info.Length : -1)}|{(info.Exists ? info.LastWriteTimeUtc.Ticks : 0)}");
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
        return Path.Combine(folder, $"{string.Concat(name.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').Take(24))}-{hash}-max{ms}.wav");
    }
}
