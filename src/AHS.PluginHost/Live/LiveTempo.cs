using NAudio.Vst3;

namespace HSAssist.PluginHost.Live;

/// <summary>
/// The song's beat grid as plug-ins see it while it plays: the tempo, and where in its bar the transport is. Without it
/// every plug-in ran at NAudio's default 120 BPM, and a tempo-synced LFO or delay was slower or faster than in the export.
/// </summary>
internal sealed class LiveTempo
{
    private readonly double[] _beats;
    private readonly int _perBar;

    private LiveTempo(double[] beats, int perBar) => (_beats, _perBar) = (beats, perBar);

    /// <summary>Null without a grid: plug-ins keep the default (120 BPM), as the export's do.</summary>
    public static LiveTempo? From(IReadOnlyList<double> beats, int beatsPerBar) =>
        beats.Count < 2 ? null : new([.. beats], Math.Max(1, beatsPerBar));

    /// <summary>
    /// The transport at a frame of the song. Tempo and place in the bar are those the export gives a sound there; the bars
    /// are counted on from bar 64, so the time before the first beat is not below 0. Called on the audio thread: allocates nothing.
    /// </summary>
    public Vst3MusicalContext At(long frame, int rate)
    {
        double time = frame / (double)rate;
        int last = _beats.Length - 2;
        int found = Array.BinarySearch(_beats, time);
        int beat = Math.Clamp(found >= 0 ? found : ~found - 1, 0, last);
        double length = _beats[beat + 1] - _beats[beat];
        if (length <= 1e-3) length = 0.5;
        double bpm = Math.Round(60 / length, 2);
        const int leadBars = 64;
        double position = Math.Max(0, leadBars * _perBar + beat + (time - _beats[beat]) / length);
        double bar = Math.Floor(position / _perBar + 1e-9) * _perBar;
        return new Vst3MusicalContext(true, (long)leadBars * _perBar * rate / 2 + frame, position, bar, bpm, _perBar, 4);
    }
}
