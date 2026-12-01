using HSAssist.Core.Drums;

namespace HSAssist.Core.Audio;

/// <summary>
/// Renders drum hits with simple synthesized sounds, so a transcription can be checked by ear
/// against the song without a DAW. The sounds are deliberately plain and distinct per lane.
/// </summary>
public static class DrumPreviewSynth
{
    public static AudioBuffer Render(IEnumerable<DrumHit> hits, int sampleRate, int length)
    {
        var output = new float[length];
        var random = new Random(7);
        foreach (var hit in hits)
        {
            int start = (int)Math.Round(hit.OutputTime * sampleRate);
            float gain = (float)(0.15 + 0.6 * hit.Velocity);
            var sound = Sound(hit.Lane, sampleRate, random);
            for (int i = 0; i < sound.Length && start + i < length; i++)
                if (start + i >= 0) output[start + i] += gain * sound[i];
        }
        return new AudioBuffer(sampleRate, [output, (float[])output.Clone()]);
    }

    /// <summary>The song quieter on the left-right centre with the preview on top.</summary>
    public static AudioBuffer OverSong(AudioBuffer song, IEnumerable<DrumHit> hits, float songGain = 0.5f)
    {
        var stereo = song.ToStereo();
        var preview = Render(hits, stereo.SampleRate, stereo.Length);
        var channels = new float[2][];
        for (int c = 0; c < 2; c++)
        {
            channels[c] = new float[stereo.Length];
            for (int i = 0; i < stereo.Length; i++)
                channels[c][i] = songGain * stereo.Channels[c][i] + preview.Channels[c][i];
        }
        return new AudioBuffer(stereo.SampleRate, channels);
    }

    private static float[] Sound(DrumLane lane, int rate, Random random) => lane switch
    {
        DrumLane.Kick => Tone(rate, 0.15, 110, 45, 0.04),
        DrumLane.Snare => Mix(Noise(rate, 0.12, random, 0.03, highPass: 0.6), Tone(rate, 0.08, 220, 180, 0.03)),
        DrumLane.Clap => Noise(rate, 0.10, random, 0.02, highPass: 0.7),
        DrumLane.ClosedHat => Noise(rate, 0.04, random, 0.008, highPass: 0.95),
        DrumLane.OpenHat => Noise(rate, 0.25, random, 0.08, highPass: 0.95),
        DrumLane.LowTom => Tone(rate, 0.25, 110, 90, 0.08),
        DrumLane.MidTom => Tone(rate, 0.22, 160, 130, 0.07),
        DrumLane.HighTom => Tone(rate, 0.20, 220, 180, 0.06),
        DrumLane.Crash => Noise(rate, 0.8, random, 0.3, highPass: 0.9),
        DrumLane.Ride => Mix(Noise(rate, 0.35, random, 0.12, highPass: 0.97), Tone(rate, 0.35, 3200, 3200, 0.12, 0.2)),
        _ => [],
    };

    private static float[] Tone(int rate, double seconds, double startHz, double endHz, double decay, double level = 1)
    {
        int n = (int)(seconds * rate);
        var s = new float[n];
        double phase = 0;
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / rate;
            double hz = endHz + (startHz - endHz) * Math.Exp(-t / 0.03);
            phase += 2 * Math.PI * hz / rate;
            s[i] = (float)(level * Math.Sin(phase) * Math.Exp(-t / decay));
        }
        return s;
    }

    private static float[] Noise(int rate, double seconds, Random random, double decay, double highPass)
    {
        int n = (int)(seconds * rate);
        var s = new float[n];
        double previous = 0;
        for (int i = 0; i < n; i++)
        {
            double white = random.NextDouble() * 2 - 1;
            double high = white - highPass * previous;     // simple first-difference high-pass
            previous = white;
            s[i] = (float)(0.6 * high * Math.Exp(-(double)i / rate / decay));
        }
        return s;
    }

    private static float[] Mix(float[] a, float[] b)
    {
        var s = new float[Math.Max(a.Length, b.Length)];
        for (int i = 0; i < s.Length; i++)
            s[i] = (i < a.Length ? a[i] : 0) + (i < b.Length ? b[i] : 0);
        return s;
    }
}
