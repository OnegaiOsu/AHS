using HSAssist.Core.Audio;
using HSAssist.Core.Effects;
using HSAssist.Osu.Effects;

namespace HSAssist.Tests.Effects;

/// <summary>Drums made of sines and noise, and how the tests run them through the built-in effects.</summary>
internal static class EffectSounds
{
    public static double Db(double linear) => 20 * Math.Log10(Math.Max(linear, 1e-12));

    /// <summary>A snare: a falling tone under a longer burst of noise, a little louder on the left.</summary>
    public static float[][] Snare(int rate, double peak = 0.7, double seconds = 0.35)
    {
        var random = new Random(7);
        int n = (int)(seconds * rate);
        var left = new float[n]; var right = new float[n];
        for (int i = 0; i < n; i++)
        {
            double t = i / (double)rate, tone = Math.Sin(2 * Math.PI * 190 * t) * Math.Exp(-t * 22), noise = (random.NextDouble() * 2 - 1) * Math.Exp(-t * 15);
            // The sample's own end is a fade, as a real one's is.
            double fade = Math.Min(1, (n - i) / (0.01 * rate));
            left[i] = (float)(peak * (0.55 * tone + 0.45 * noise) * fade);
            right[i] = left[i] * 0.8f;
        }
        return [left, right];
    }

    public static float[][] Sine(int rate, double hz, double level, double seconds = 1)
    {
        float[] one = [.. Enumerable.Range(0, (int)(seconds * rate)).Select(i => (float)(level * Math.Sin(2 * Math.PI * hz * i / rate)))];
        return [one, [.. one]];
    }

    /// <summary>The settings with these controls (by key) at these values.</summary>
    public static string State(BuiltInEffect kind, params (string Key, double Value)[] set)
    {
        double[] values = kind.Settings("");
        foreach (var (key, value) in set) values[(int)kind.Parameters.Single(x => x.Key == key).Id] = value;
        return kind.State(values);
    }

    /// <summary>A sound streamed in blocks as playback does it, with moves of its controls (0..1) at frames.</summary>
    public static float[][] Stream(StreamEffect effect, float[][] sound, Func<int> block, params (int Frame, uint Id, double Value)[] moves)
    {
        float[] left = [.. sound[0]], right = [.. sound[1]];
        int next = 0;
        for (int at = 0; at < left.Length;)
        {
            for (; next < moves.Length && moves[next].Frame <= at; next++) effect.Set(moves[next].Id, moves[next].Value);
            int n = Math.Min(block(), left.Length - at);
            if (next < moves.Length) n = Math.Min(n, moves[next].Frame - at);
            effect.Process(left.AsSpan(at, n), right.AsSpan(at, n));
            at += n;
        }
        return [left, right];
    }

    /// <summary>A sound through the effect as the export has it.</summary>
    public static float[][] Export(BuiltInEffect kind, string state, float[][] sound, int rate) =>
        new StreamedEffect(kind, state).Process(new AudioBuffer(rate, sound)).Channels;

    /// <summary>How much louder a sine comes out than it goes in, once the effect has settled, dB.</summary>
    public static double GainAt(BuiltInEffect kind, string state, double hz, int rate, double level = 0.1)
    {
        float[] output = Stream(kind.Create(state, rate), Sine(rate, hz, level), () => 512)[0];
        // The part of it at this frequency, over the second half.
        double sin = 0, cos = 0;
        int from = output.Length / 2, n = (int)(Math.Floor(from * hz / rate) * rate / hz);
        for (int i = from; i < from + n; i++) { double a = 2 * Math.PI * hz * i / rate; sin += output[i] * Math.Sin(a); cos += output[i] * Math.Cos(a); }
        return Db(2 * Math.Sqrt(sin * sin + cos * cos) / n / level);
    }

    public static double Peak(params float[][] sound) => sound.Max(c => c.Max(x => (double)Math.Abs(x)));
    public static double Rms(ReadOnlySpan<float> x) { double sum = 0; foreach (float v in x) sum += (double)v * v; return Math.Sqrt(sum / Math.Max(1, x.Length)); }
}
