namespace HSAssist.Core.Audio;

/// <summary>Mixes short clicks into audio, for checking a beat grid or hits by ear.</summary>
public static class ClickTrack
{
    /// <param name="clicks">Click times in seconds, with true for an accented (higher) click.</param>
    public static AudioBuffer Overlay(AudioBuffer audio, IEnumerable<(double Time, bool Accent)> clicks, float mixGain = 0.6f, float clickGain = 0.5f)
    {
        var output = audio.Channels.Select(ch => ch.Select(s => s * mixGain).ToArray()).ToArray();
        int rate = audio.SampleRate;
        int clickLength = rate / 25;                         // 40 ms
        foreach (var (time, accent) in clicks)
        {
            int start = (int)Math.Round(time * rate);
            double freq = accent ? 1760 : 1320;
            for (int i = 0; i < clickLength; i++)
            {
                int at = start + i;
                if (at < 0 || at >= audio.Length) continue;
                float s = clickGain * (float)(Math.Sin(2 * Math.PI * freq * i / rate) * Math.Exp(-i / (0.006 * rate)));
                foreach (var channel in output)
                    channel[at] += s;
            }
        }
        return new AudioBuffer(rate, output);
    }
}
