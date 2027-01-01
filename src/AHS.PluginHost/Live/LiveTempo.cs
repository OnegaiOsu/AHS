using NAudio.Vst3;

namespace AHS.PluginHost.Live;

/// <summary>
/// The song's beat grid as plug-ins see it: the tempo, and where in its bar the transport is. Without it
/// every plug-in ran at NAudio's default 120 BPM, and a tempo-synced LFO or delay was slower or faster than in the export.
/// </summary>
internal sealed class LiveTempo
{
    /// <summary>The bars are counted on from here, so the time before the first beat is not below 0 (as in the export).</summary>
    private const int LeadBars = 64;
    private readonly double[] _beats;
    private readonly int _perBar;

    private LiveTempo(double[] beats, int perBar) => (_beats, _perBar) = (beats, perBar);

    /// <summary>Without a grid it is 120 BPM from the start on, as in the export.</summary>
    public static LiveTempo From(IReadOnlyList<double> beats, int beatsPerBar) =>
        new(beats.Count < 2 ? [0, 0.5] : [.. beats], Math.Max(1, beatsPerBar));

    /// <summary>
    /// The transport at a frame of the song. Tempo and place in the bar are those the export gives a sound there. The samples are the
    /// song's own, after as many as the bars before it have at its first tempo. Called on the audio thread: allocates nothing.
    /// </summary>
    public Vst3MusicalContext At(long frame, int rate, bool playing = true)
    {
        double position = Beats(frame, rate, out double length);
        double bar = Math.Floor(position / _perBar + 1e-9) * _perBar;
        long lead = (long)Math.Round((LeadBars * _perBar * Length(0) - _beats[0]) * rate);
        return new Vst3MusicalContext(playing, Math.Max(0, lead + frame), position, bar, Math.Round(60 / length, 2), _perBar, 4);
    }

    /// <summary>A frame of the song in beats, as <see cref="At"/> counts them, and how long the beat there is, seconds.</summary>
    public double Beats(long frame, int rate, out double length)
    {
        double time = frame / (double)rate;
        int last = _beats.Length - 2;
        int found = Array.BinarySearch(_beats, time);
        int beat = Math.Clamp(found >= 0 ? found : ~found - 1, 0, last);
        length = Length(beat);
        return Math.Max(0, LeadBars * _perBar + beat + (time - _beats[beat]) / length);
    }

    private double Length(int beat) => _beats[beat + 1] - _beats[beat] is > 1e-3 and var length ? length : 0.5;
}
