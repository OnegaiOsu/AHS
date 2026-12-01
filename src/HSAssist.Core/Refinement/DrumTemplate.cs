using HSAssist.Core.Audio;

namespace HSAssist.Core.Refinement;

/// <summary>
/// One sound a lane looks for: a time-frequency patch of <see cref="MelFeatures.Bands"/> mel bands by
/// <see cref="Length"/> frames, normalised to sum to one. A lane may hold several (the layers of a
/// layered kick, or pitch-shifted copies of an 808).
/// </summary>
public sealed class DrumTemplate
{
    /// <summary>About 0.28 s, the prototype's template length.</summary>
    public const int DefaultLength = 24;

    public DrumTemplate(string name, float[] patch, int length)
    {
        if (patch.Length != MelFeatures.Bands * length)
            throw new ArgumentException("Patch size does not match bands x length.", nameof(patch));
        Name = name;
        Length = length;
        Prior = Normalised(patch);
        Current = (float[])Prior.Clone();
    }

    public string Name { get; }
    public int Length { get; }

    /// <summary>The patch as built from the sample: what a semi-adaptive fit is pulled back toward.</summary>
    public float[] Prior { get; }

    /// <summary>The patch after fitting (equal to <see cref="Prior"/> until a fit adapts it). <c>[band * Length + lag]</c>.</summary>
    public float[] Current { get; set; }

    /// <summary>
    /// Builds a template from a one-shot: the sample is trimmed to just before its attack
    /// (first point above 5 % of its peak, minus 32 samples at 22.05 kHz) and its first frames are kept.
    /// </summary>
    public static DrumTemplate FromSample(string name, AudioBuffer sample, int length = DefaultLength, double semitones = 0)
    {
        var mono = Resampler.Resample(sample.ToMono(), sample.SampleRate, MelFeatures.SampleRate);
        if (semitones != 0)
            mono = PitchShift(mono, semitones);

        float peak = mono.Length == 0 ? 0 : mono.Max(Math.Abs);
        int start = 0;
        if (peak > 0)
        {
            while (start < mono.Length && Math.Abs(mono[start]) <= 0.05f * peak) start++;
            start = Math.Max(0, start - 32);
        }
        var trimmed = mono.AsSpan(start).ToArray();

        var mel = MelFeatures.Compute(trimmed);
        var patch = new float[MelFeatures.Bands * length];
        for (int b = 0; b < MelFeatures.Bands; b++)
            for (int l = 0; l < Math.Min(length, mel.Frames); l++)
                patch[b * length + l] = mel[b, l];
        return new DrumTemplate(name, patch, length);
    }

    /// <summary>
    /// Pitch shift by resampling (changes duration too, as a sampler's pitch knob does): the
    /// shape of an 808 played at another note.
    /// </summary>
    private static float[] PitchShift(float[] mono, double semitones)
    {
        double ratio = Math.Pow(2, semitones / 12);
        int fakeRate = (int)Math.Round(MelFeatures.SampleRate * ratio);
        return Resampler.Resample(mono, fakeRate, MelFeatures.SampleRate);
    }

    internal static float[] Normalised(float[] patch)
    {
        double sum = patch.Sum(v => (double)v);
        if (sum <= 0) return (float[])patch.Clone();
        return patch.Select(v => (float)(v / sum)).ToArray();
    }
}
