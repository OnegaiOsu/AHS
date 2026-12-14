using HSAssist.Core.Audio;
using HSAssist.Core.Refinement;

namespace HSAssist.Core.Sounds;

/// <summary>How a clip's sound is described: mel bands pooled to <see cref="Bands"/>, the head frame by
/// frame, the tail in steps of several frames, log-compressed over <see cref="RangeDb"/>. The defaults
/// gave the fewest, purest groups on four real songs (of six settings tried).</summary>
public sealed record ShapeSettings(int Bands = 24, int HeadFrames = 3, int TailSteps = 3, int TailStepFrames = 4, double RangeDb = 40)
{
    public int Length => Bands * (HeadFrames + TailSteps);
}

/// <summary>
/// Cuts the drum stem into short clips at its attacks and describes each one's sound.
/// <para>
/// The description uses the mel features of the sample fit (11.6 ms frames, 96 bands, pooled to 24 by
/// default). Only what the attack adds counts: the spectrum just before it is subtracted, so a hi-hat
/// over a ringing kick is described as a hi-hat. The head (first 35 ms, frame by frame) carries the
/// attack, the tail (the next 140 ms in three steps) the decay. The values are divided by the clip's
/// own peak and log-compressed, which removes loudness but keeps how the sound decays.
/// </para>
/// </summary>
/// <summary>
/// A sound's description for "closest sound" ranking (restored from the Sounds view's clip code):
/// what an attack adds over the spectrum just before it, head frame by frame and tail in steps,
/// with loudness taken out. A lane's typical hit and a library one-shot described the same way
/// can be compared by <see cref="Distance"/>.
/// </summary>
public static class ClipExtractor
{
    /// <summary>The loudness-free description of the sound starting at <paramref name="time"/>.</summary>
    public static float[] Shape(MelSpectrogram mel, double time, ShapeSettings? settings = null)
    {
        settings ??= new ShapeSettings();
        int PooledBands = settings.Bands, HeadFrames = settings.HeadFrames, TailSteps = settings.TailSteps, TailStepFrames = settings.TailStepFrames;
        int frames = mel.Frames;
        int f = MelFeatures.FrameOf(time);
        // Frames start at t * hop and span 46 ms, so frames f-5 and f-4 end before the attack.
        var before = new double[PooledBands];
        var current = new double[PooledBands];
        void Pool(int frame, double[] target)
        {
            Array.Clear(target);
            if (frame < 0 || frame >= frames) return;
            for (int b = 0; b < MelFeatures.Bands; b++)
                target[b * PooledBands / MelFeatures.Bands] += mel.Data[b * frames + frame];
        }
        Pool(f - 5, before);
        Pool(f - 4, current);
        for (int p = 0; p < PooledBands; p++) before[p] = Math.Min(before[p], current[p]);

        var shape = new float[settings.Length];
        int index = 0;
        for (int h = 0; h < HeadFrames; h++)
        {
            Pool(f + h, current);
            for (int p = 0; p < PooledBands; p++) shape[index++] = (float)Math.Max(0, current[p] - before[p]);
        }
        var sum = new double[PooledBands];
        for (int s = 0; s < TailSteps; s++)
        {
            Array.Clear(sum);
            for (int k = 0; k < TailStepFrames; k++)
            {
                Pool(f + HeadFrames + s * TailStepFrames + k, current);
                for (int p = 0; p < PooledBands; p++) sum[p] += current[p];
            }
            for (int p = 0; p < PooledBands; p++) shape[index++] = (float)Math.Max(0, sum[p] / TailStepFrames - before[p]);
        }

        float peak = shape.Max();
        if (peak <= 0) return shape;
        double range = Math.Pow(10, settings.RangeDb / 20);     // this far below the clip's peak maps to 0
        for (int i = 0; i < shape.Length; i++)
            shape[i] = (float)(Math.Log(1 + range * shape[i] / peak) / Math.Log(1 + range));
        return shape;
    }

    /// <summary>Root-mean-square difference between two shapes (0 = identical, 1 = opposite extremes).</summary>
    public static float Distance(float[] a, float[] b)
    {
        double sum = 0;
        for (int i = 0; i < a.Length; i++)
        {
            double d = a[i] - b[i];
            sum += d * d;
        }
        return (float)Math.Sqrt(sum / a.Length);
    }

    /// <summary>The most typical of several shapes: the one with the smallest summed distance to the others.</summary>
    public static float[]? Medoid(IReadOnlyList<float[]> shapes)
    {
        if (shapes.Count == 0) return null;
        int best = 0;
        double bestSum = double.MaxValue;
        for (int i = 0; i < shapes.Count; i++)
        {
            double sum = 0;
            for (int j = 0; j < shapes.Count && sum < bestSum; j++) if (i != j) sum += Distance(shapes[i], shapes[j]);
            if (sum < bestSum) { bestSum = sum; best = i; }
        }
        return shapes[best];
    }
}
