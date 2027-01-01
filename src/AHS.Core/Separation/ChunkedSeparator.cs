using System.Numerics;
using AHS.Core.Audio;
using AHS.Core.Models;

namespace AHS.Core.Separation;

/// <param name="Overlap">Fraction of each segment shared with the next one.</param>
/// <param name="Shifts">Number of passes. 1 is a single unshifted pass; above 1, each pass is
/// offset by a random amount up to half a second and the passes are averaged (Demucs "shifts").</param>
/// <param name="NormalizeTrack">Normalize the whole track by its mean and standard deviation first
/// and undo it afterwards, as Demucs' own separate script does.</param>
/// <param name="Seed">Seed for the shift offsets, so runs are repeatable.</param>
public sealed record ChunkingOptions(double Overlap = 0.25, int Shifts = 1, bool NormalizeTrack = false, int Seed = 0);

/// <summary>
/// Runs a fixed-length <see cref="ISegmentModel"/> over a whole track with overlapping chunks,
/// a triangular cross-fade and optional random shifts. This mirrors <c>demucs.apply.apply_model</c>,
/// which is also what the BS-RoFormer and DrumSep exports were validated against.
/// </summary>
public sealed class ChunkedSeparator : IStemSeparator
{
    private readonly ISegmentModel _model;
    private readonly ChunkingOptions _options;
    private readonly float[] _weights;

    public ChunkedSeparator(ModelInfo info, ISegmentModel model, ChunkingOptions? options = null)
    {
        Info = info;
        _model = model;
        _options = options ?? new ChunkingOptions();
        if (_options.Overlap is < 0 or >= 1)
            throw new ArgumentOutOfRangeException(nameof(options), "Overlap must be in [0, 1).");
        if (_options.Shifts < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "Shifts must be at least 1.");
        _weights = TriangularWindow(model.SegmentLength);
    }

    public ModelInfo Info { get; }
    public int SampleRate => _model.SampleRate;
    public IReadOnlyList<string> Stems => _model.Stems;

    public StemSet Separate(AudioBuffer mix, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var track = Resampler.Resample(PrepareChannels(mix), SampleRate);
        int length = track.Length;

        (float mean, float std) = (0f, 1f);
        if (_options.NormalizeTrack)
        {
            (mean, std) = MeanAndStd(track.ToMono());
            track = Map(track, s => (s - mean) / (1e-5f + std));
        }

        float[][][]? sum = null;
        var random = new Random(_options.Seed);
        int maxShift = SampleRate / 2;

        for (int pass = 0; pass < _options.Shifts; pass++)
        {
            int passIndex = pass;
            var passProgress = progress is null ? null
                : new SyncProgress<double>(p => progress.Report((passIndex + p) / _options.Shifts));

            if (_options.Shifts == 1)
            {
                sum = Process(track, 0, length, passProgress, cancellationToken);   // a second output as long as the song isn't needed
                continue;
            }

            // Shift the chunk grid by a random offset: process from (offset - maxShift) so the
            // first output sample of interest lands at index (maxShift - offset).
            int offset = random.Next(0, maxShift + 1);
            var shifted = Process(track, offset - maxShift, length + maxShift - offset, passProgress, cancellationToken);
            Accumulate(sum ??= NewOutput(length), shifted, maxShift - offset);
        }

        float scale = 1f / _options.Shifts;
        var stems = new Dictionary<string, AudioBuffer>();
        for (int s = 0; s < Stems.Count; s++)
        {
            var channels = sum![s];
            foreach (var channel in channels)
                for (int i = 0; i < channel.Length; i++)
                    channel[i] = _options.NormalizeTrack ? channel[i] * scale * std + mean : channel[i] * scale;
            stems[Stems[s]] = new AudioBuffer(SampleRate, channels);
        }
        progress?.Report(1);
        return new StemSet(stems);
    }

    public void Dispose() => _model.Dispose();

    /// <summary>Separates <paramref name="length"/> samples of <paramref name="track"/> starting at <paramref name="start"/>
    /// (which may be negative; audio outside the track is silence).</summary>
    private float[][][] Process(AudioBuffer track, long start, int length, IProgress<double>? progress, CancellationToken ct)
    {
        int segment = _model.SegmentLength;
        int stride = Math.Max(1, (int)(segment * (1 - _options.Overlap)));
        int chunkCount = (length + stride - 1) / stride;

        var output = NewOutput(length);
        var weightSum = new float[length];

        for (int chunk = 0; chunk < chunkCount; chunk++)
        {
            ct.ThrowIfCancellationRequested();
            int offset = chunk * stride;
            int chunkLength = Math.Min(segment, length - offset);

            // A short last chunk is centred inside a full segment, using real audio around it.
            int delta = segment - chunkLength;
            var input = track.CopyRegion(start + offset - delta / 2, segment);
            var result = _model.Run(input);

            for (int s = 0; s < result.Length; s++)
                for (int c = 0; c < result[s].Length; c++)
                {
                    var src = result[s][c];
                    var dst = output[s][c];
                    AddWeighted(dst.AsSpan(offset, chunkLength), src.AsSpan(delta / 2, chunkLength), _weights);
                }
            for (int i = 0; i < chunkLength; i++)
                weightSum[offset + i] += _weights[i];

            progress?.Report((chunk + 1.0) / chunkCount);
        }

        foreach (var stem in output)
            foreach (var channel in stem)
                for (int i = 0; i < length; i++)
                    channel[i] /= weightSum[i];
        return output;
    }

    private static void AddWeighted(Span<float> to, ReadOnlySpan<float> from, ReadOnlySpan<float> weights)
    {
        int i = 0, wide = Vector<float>.Count;
        for (; i + wide <= to.Length; i += wide)
            (new Vector<float>(to[i..]) + new Vector<float>(from[i..]) * new Vector<float>(weights[i..])).CopyTo(to[i..]);
        for (; i < to.Length; i++)
            to[i] += from[i] * weights[i];
    }

    private float[][][] NewOutput(int length)
    {
        var output = new float[Stems.Count][][];
        for (int s = 0; s < output.Length; s++)
        {
            output[s] = new float[_model.Channels][];
            for (int c = 0; c < _model.Channels; c++)
                output[s][c] = new float[length];
        }
        return output;
    }

    private static void Accumulate(float[][][] sum, float[][][] part, int from)
    {
        for (int s = 0; s < sum.Length; s++)
            for (int c = 0; c < sum[s].Length; c++)
            {
                var dst = sum[s][c];
                var src = part[s][c];
                for (int i = 0; i < dst.Length; i++)
                    dst[i] += src[from + i];
            }
    }

    private AudioBuffer PrepareChannels(AudioBuffer mix) => _model.Channels switch
    {
        2 => mix.ToStereo(),
        1 => new AudioBuffer(mix.SampleRate, [mix.ToMono()]),
        _ => throw new NotSupportedException($"Models with {_model.Channels} channels are not supported."),
    };

    /// <summary>Demucs' cross-fade weight: rises 1..L/2, falls back to 1, scaled to a peak of 1.</summary>
    private static float[] TriangularWindow(int length)
    {
        var w = new float[length];
        int half = length / 2;
        for (int i = 0; i < half; i++)
            w[i] = i + 1;
        for (int i = half; i < length; i++)
            w[i] = length - i;
        float max = w.Max();
        for (int i = 0; i < length; i++)
            w[i] /= max;
        return w;
    }

    private static (float Mean, float Std) MeanAndStd(float[] x)
    {
        double sum = 0, squares = 0;
        foreach (float v in x) sum += v;
        double mean = sum / x.Length;
        foreach (float v in x) squares += (v - mean) * (v - mean);
        return ((float)mean, (float)Math.Sqrt(squares / Math.Max(1, x.Length - 1)));
    }

    private static AudioBuffer Map(AudioBuffer audio, Func<float, float> f) =>
        new(audio.SampleRate, [.. audio.Channels.Select(ch => Array.ConvertAll(ch, v => f(v)))]);
}
