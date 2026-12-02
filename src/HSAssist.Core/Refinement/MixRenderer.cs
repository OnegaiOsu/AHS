using HSAssist.Core.Audio;
using HSAssist.Core.Drums;

namespace HSAssist.Core.Refinement;

/// <summary>What to hear, as in the editor's playback: the song, the sample pattern, or both.</summary>
public enum MixMode { Original, Pattern, Layered, Replaced }

/// <summary>Levels as linear gains: the song part, the pattern as a whole, and each sample lane.</summary>
public sealed record MixLevels(double Song = 1, double Drums = 1, IReadOnlyDictionary<string, double>? Lanes = null,
                               IReadOnlySet<string>? Muted = null)
{
    public double Lane(string lane) => Muted?.Contains(lane) == true ? 0 : Lanes?.GetValueOrDefault(lane, 1) ?? 1;
}

/// <summary>
/// Renders what the editor plays: each hit triggers its samples (the hit's own sample, else its
/// section's samples for the lane) at the hit's output time, louder with velocity, with the same
/// lane fallbacks and gains as playback. Sample files are only read.
/// </summary>
public static class MixRenderer
{
    public sealed record Result(AudioBuffer Audio, double LimitedDb);

    public static Result Render(MixMode mode, AudioBuffer mix, AudioBuffer drums, IReadOnlyList<DrumHit> hits,
                                IReadOnlyList<SectionPlan> plan, MixLevels levels)
    {
        var song = mix.ToStereo();
        int rate = song.SampleRate;
        double tail = mode == MixMode.Original ? 0 : 2.0;      // let the last samples ring out
        var output = new float[2][];
        for (int c = 0; c < 2; c++) output[c] = new float[song.Length + (int)(tail * rate)];

        if (mode != MixMode.Pattern)
        {
            var stem = mode == MixMode.Replaced ? drums.ToStereo() : null;
            float gain = (float)levels.Song;
            for (int c = 0; c < 2; c++)
                for (int i = 0; i < song.Length; i++)
                    output[c][i] = gain * (song.Channels[c][i] - (stem is not null && i < stem.Length ? stem.Channels[c][i] : 0));
        }

        if (mode != MixMode.Original && levels.Drums > 0)
        {
            var samples = new Dictionary<string, AudioBuffer?>(StringComparer.OrdinalIgnoreCase);
            foreach (var hit in hits)
            {
                string lane = SampleRefinement.SampleLaneOf(hit.Lane);
                double gain = levels.Drums * levels.Lane(lane) * (0.25 + 0.75 * hit.Velocity);
                if (gain <= 0) continue;
                long start = (long)Math.Round(hit.OutputTime * rate);
                if (start < 0 || start >= output[0].Length) continue;
                foreach (string file in SamplesFor(hit, lane, plan))
                {
                    if (!samples.TryGetValue(file, out var sample))
                        samples[file] = sample = Load(file, rate);
                    if (sample is null) continue;
                    int length = (int)Math.Min(sample.Length, output[0].Length - start);
                    for (int c = 0; c < 2; c++)
                    {
                        var source = sample.Channels[c];
                        var target = output[c];
                        for (int i = 0; i < length; i++) target[start + i] += (float)(gain * source[i]);
                    }
                }
            }
        }

        double limitedDb = Limit(output, rate);
        return new Result(new AudioBuffer(rate, output), limitedDb);
    }

    /// <summary>
    /// A look-ahead peak limiter at -0.3 dBFS, the same idea as playback's: the gain dips just before
    /// a peak (5 ms) and recovers over about 80 ms, so stacked samples never clip and the rest of the
    /// song keeps its level. Returns the largest reduction in dB.
    /// </summary>
    public static double Limit(float[][] channels, int rate, double ceiling = 0.966)
    {
        int length = channels[0].Length;
        int lookahead = Math.Max(1, rate / 200);
        var need = new float[length];
        bool any = false;
        for (int i = 0; i < length; i++)
        {
            float peak = 0;
            foreach (var channel in channels) peak = Math.Max(peak, Math.Abs(channel[i]));
            need[i] = peak > ceiling ? (float)(ceiling / peak) : 1f;
            any |= need[i] < 1f;
        }
        if (!any) return 0;

        // Lowest gain needed anywhere in the next `lookahead` samples (monotonic deque).
        var ahead = new float[length];
        var deque = new int[length];
        int head = 0, tail = 0;
        for (int i = length - 1; i >= 0; i--)
        {
            while (tail > head && need[deque[tail - 1]] >= need[i]) tail--;
            deque[tail++] = i;
            while (deque[head] > i + lookahead) head++;
            ahead[i] = need[deque[head]];
        }
        // Averaging that over the look-ahead turns each dip into a ramp that still reaches the needed
        // gain at the peak; the release then recovers smoothly.
        double sum = 0, gain = 1, release = 1 - Math.Exp(-1.0 / (0.08 * rate)), lowest = 1;
        for (int i = 0; i < length; i++)
        {
            sum += ahead[i];
            if (i >= lookahead) sum -= ahead[i - lookahead];
            double ramp = sum / Math.Min(i + 1, lookahead);
            gain = Math.Min(ramp, gain + (1 - gain) * release);
            lowest = Math.Min(lowest, gain);
            if (gain < 1)
                foreach (var channel in channels) channel[i] *= (float)gain;
        }
        return -20 * Math.Log10(lowest);
    }

    /// <summary>The hit's own sample, else the samples of its lane in its section (open hats fall back to hats, snares to claps).</summary>
    public static IReadOnlyList<string> SamplesFor(DrumHit hit, string lane, IReadOnlyList<SectionPlan> plan)
    {
        if (hit.Sample is { } own) return [own];
        if (plan.Count == 0) return [];
        var section = plan.FirstOrDefault(s => hit.Time >= s.Start && hit.Time < s.End) ?? plan[^1];
        string[] lanes = lane switch { "openhat" => ["openhat", "hat"], "snare" => ["snare", "clap"], _ => [lane] };
        foreach (string l in lanes)
            if (section.Samples.TryGetValue(l, out var files) && files.Count > 0) return files;
        return [];
    }

    private static AudioBuffer? Load(string path, int rate)
    {
        if (!File.Exists(path)) return null;
        var audio = AudioFile.Read(path);
        if (audio.SampleRate != rate) audio = Resampler.Resample(audio, rate);
        return audio.ToStereo();
    }
}
