using NAudio.Wave;

namespace HSAssist.Core.Audio;

/// <summary>
/// A recording's waveform for drawing at any zoom: min/max peaks of the channels' mean, level 0 one pair
/// per <see cref="BaseBin"/> samples and every level above half as many, up to a level of at most
/// <see cref="TopBins"/> pairs. Built once (one pass over the audio) and kept on disk, so showing a
/// waveform never decodes the audio again; a file is about a quarter of a percent of the audio's size.
/// </summary>
public sealed class PeakPyramid
{
    public const int BaseBin = 128, TopBins = 256;
    private const int Magic = 0x4B505348;      // "HSPK"
    private const int Version = 1;

    private PeakPyramid(int sampleRate, long frames, float peak, long stamp, List<(float[] Min, float[] Max)> levels)
    {
        SampleRate = sampleRate;
        Frames = frames;
        Peak = peak;
        Stamp = stamp;
        Levels = levels;
    }

    public int SampleRate { get; }
    /// <summary>The audio's length in samples.</summary>
    public long Frames { get; }
    /// <summary>The loudest sample (absolute value of the mean of the channels): what a normalised view scales to.</summary>
    public float Peak { get; }
    /// <summary>What the audio was made from when this was built (a file's size and time): a different one rebuilds it.</summary>
    public long Stamp { get; }
    /// <summary>Level 0 first; level n has one pair per <c>BaseBin * 2^n</c> samples.</summary>
    public IReadOnlyList<(float[] Min, float[] Max)> Levels { get; }
    public double BinSeconds => (double)BaseBin / SampleRate;

    /// <summary>
    /// The peaks of <paramref name="audio"/>, or of <paramref name="audio"/> minus <paramref name="remove"/>
    /// (the song without its drums), without making that difference as audio.
    /// </summary>
    public static PeakPyramid Build(AudioBuffer audio, AudioBuffer? remove = null, long stamp = 0)
    {
        // Sample by sample: a stem at another rate (44.1 kHz stems of a 48 kHz song) is brought to the audio's first.
        if (remove is not null) remove = Resampler.Resample(remove, audio.SampleRate);
        int length = audio.Length;
        int bins = Math.Max(1, (length + BaseBin - 1) / BaseBin);
        var min = new float[bins];
        var max = new float[bins];
        var channels = audio.Channels;
        var removed = remove?.Channels;
        int removedLength = remove?.Length ?? 0;
        float inverse = 1f / channels.Length, peak = 0;
        for (int b = 0; b < bins; b++)
        {
            float lo = 0, hi = 0;
            int from = b * BaseBin, to = Math.Min(length, from + BaseBin);
            for (int i = from; i < to; i++)
            {
                float v = 0;
                for (int c = 0; c < channels.Length; c++)
                {
                    float x = channels[c][i];
                    if (removed is not null && i < removedLength) x -= removed[Math.Min(c, removed.Length - 1)][i];
                    v += x;
                }
                v *= inverse;
                if (v < lo) lo = v;
                if (v > hi) hi = v;
            }
            min[b] = lo;
            max[b] = hi;
            peak = Math.Max(peak, Math.Max(hi, -lo));
        }
        return new PeakPyramid(audio.SampleRate, length, peak, stamp, Above(min, max));
    }

    /// <summary>
    /// The peaks of an audio file (FLAC, WAV...) read in small blocks, so no whole copy of the audio is made (a stem decoded
    /// whole is 50 MB or more of arrays for the collector to clear): <paramref name="gain"/> restores its level. With
    /// <paramref name="from"/> the peaks are of that audio minus the file's (the song minus its drum stem).
    /// </summary>
    public static PeakPyramid BuildFromFile(string path, double gain, AudioBuffer? from = null, long stamp = 0)
    {
        using var reader = new MediaFoundationReader(path, new MediaFoundationReader.MediaFoundationReaderSettings { RequestFloatOutput = true });
        var source = reader.ToSampleProvider();
        if (from is not null && from.SampleRate != source.WaveFormat.SampleRate)
            throw new ArgumentException($"The audio is at {from.SampleRate} Hz, the file at {source.WaveFormat.SampleRate} Hz.", nameof(from));
        int channels = source.WaveFormat.Channels, rate = source.WaveFormat.SampleRate;
        var min = new List<float>();
        var max = new List<float>();
        var block = new float[channels * 8192];
        float lo = 0, hi = 0, peak = 0, inverse = 1f / channels, g = (float)gain;
        int inBin = 0;
        long frame = 0;
        int read;
        var minuend = from?.Channels;
        while ((read = source.Read(block, 0, block.Length)) > 0)
        {
            for (int i = 0; i + channels <= read; i += channels, frame++)
            {
                float v = 0;
                for (int c = 0; c < channels; c++)
                {
                    float x = block[i + c] * g;
                    if (minuend is not null) x = (frame < from!.Length ? minuend[Math.Min(c, minuend.Length - 1)][frame] : 0f) - x;
                    v += x;
                }
                v *= inverse;
                if (v < lo) lo = v;
                if (v > hi) hi = v;
                if (++inBin == BaseBin)
                {
                    min.Add(lo); max.Add(hi);
                    peak = Math.Max(peak, Math.Max(hi, -lo));
                    lo = hi = 0; inBin = 0;
                }
            }
        }
        if (inBin > 0 || min.Count == 0) { min.Add(lo); max.Add(hi); peak = Math.Max(peak, Math.Max(hi, -lo)); }
        return new PeakPyramid(rate, frame, peak, stamp, Above(min.ToArray(), max.ToArray()));
    }

    private static List<(float[] Min, float[] Max)> Above(float[] min, float[] max)
    {
        var levels = new List<(float[] Min, float[] Max)> { (min, max) };
        while (levels[^1].Min.Length > TopBins)
        {
            var (pMin, pMax) = levels[^1];
            int n = (pMin.Length + 1) / 2;
            var nMin = new float[n];
            var nMax = new float[n];
            for (int i = 0; i < n; i++)
            {
                int j = 2 * i, k = Math.Min(pMin.Length - 1, j + 1);
                nMin[i] = Math.Min(pMin[j], pMin[k]);
                nMax[i] = Math.Max(pMax[j], pMax[k]);
            }
            levels.Add((nMin, nMax));
        }
        return levels;
    }

    /// <summary>Writes the pyramid (all its levels, 16 bits a peak), whole or not at all.</summary>
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        float scale = Math.Max(1f, Peak) / short.MaxValue;
        using (var stream = File.Create(temp))
        using (var w = new BinaryWriter(stream))
        {
            w.Write(Magic); w.Write(Version); w.Write(SampleRate); w.Write(Frames); w.Write(Peak); w.Write(Stamp); w.Write(scale);
            w.Write(Levels.Count);
            foreach (var (min, max) in Levels)
            {
                w.Write(min.Length);
                for (int i = 0; i < min.Length; i++) { w.Write((short)Math.Round(min[i] / scale)); w.Write((short)Math.Round(max[i] / scale)); }
            }
        }
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>The saved pyramid, or null when the file is missing, damaged or from another version.</summary>
    public static PeakPyramid? TryLoad(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = new BufferedStream(File.OpenRead(path), 1 << 16);
            using var r = new BinaryReader(stream);
            if (r.ReadInt32() != Magic || r.ReadInt32() != Version) return null;
            int rate = r.ReadInt32();
            long frames = r.ReadInt64();
            float peak = r.ReadSingle();
            long stamp = r.ReadInt64();
            float scale = r.ReadSingle();
            int count = r.ReadInt32();
            if (rate <= 0 || count is < 1 or > 40) return null;
            var levels = new List<(float[] Min, float[] Max)>();
            for (int l = 0; l < count; l++)
            {
                int n = r.ReadInt32();
                if (n < 1 || n > frames / BaseBin + 2) return null;
                var min = new float[n];
                var max = new float[n];
                for (int i = 0; i < n; i++) { min[i] = r.ReadInt16() * scale; max[i] = r.ReadInt16() * scale; }
                levels.Add((min, max));
            }
            return new PeakPyramid(rate, frames, peak, stamp, levels);
        }
        catch (Exception e) when (e is IOException or EndOfStreamException or UnauthorizedAccessException) { return null; }
    }
}
