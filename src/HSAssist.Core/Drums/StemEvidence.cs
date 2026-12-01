using HSAssist.Core.Audio;

namespace HSAssist.Core.Drums;

/// <summary>
/// Answers "is there a real attack in this kit stem at time t?". Used to confirm hits the drum
/// transcriber reports, so a hi-hat is only written where the hi-hat stem actually jumps.
/// Leaks from vocals or guitars (sibilants, pick noise) that reach the drum stem mostly do not
/// make the separated hat and cymbal stems jump at that moment.
/// </summary>
public sealed class StemEvidence
{
    private readonly float[] _envelope;
    private readonly int _sampleRate;
    private readonly double _referenceDb;

    public StemEvidence(AudioBuffer stem)
    {
        _sampleRate = stem.SampleRate;
        _envelope = OnsetDetector.Envelope(stem.ToMono(), stem.SampleRate);
        // The stem's loud level: 99.5th percentile of a 1 ms-decimated envelope.
        var decimated = new List<float>(_envelope.Length / 44 + 1);
        for (int i = 0; i < _envelope.Length; i += _sampleRate / 1000) decimated.Add(_envelope[i]);
        _referenceDb = ToDb(OnsetDetector.Percentile(decimated, 0.995));
    }

    /// <summary>Attack strength at <paramref name="time"/>, allowing for a ±20 ms error in that time.</summary>
    /// <returns>RiseDb: peak just after versus the quietest point just before.
    /// LevelDb: that peak relative to the stem's loud level (0 dB = as loud as its loud hits).</returns>
    public (double RiseDb, double LevelDb) At(double time)
    {
        int Sample(double t) => Math.Clamp((int)Math.Round(t * _sampleRate), 0, _envelope.Length - 1);

        int peakFrom = Sample(time - 0.020), peakTo = Sample(time + 0.040);
        int peakAt = peakFrom;
        for (int s = peakFrom; s <= peakTo; s++)
            if (_envelope[s] > _envelope[peakAt]) peakAt = s;

        // Quietest point in the 40 ms before the peak, excluding the attack itself (last 2 ms).
        int beforeFrom = Sample(peakAt / (double)_sampleRate - 0.040), beforeTo = Sample(peakAt / (double)_sampleRate - 0.002);
        float before = _envelope[peakAt];
        for (int s = beforeFrom; s <= beforeTo; s++) before = Math.Min(before, _envelope[s]);

        double peakDb = ToDb(_envelope[peakAt]);
        return (peakDb - ToDb(before), peakDb - _referenceDb);
    }

    /// <summary>
    /// The start of the attack nearest <paramref name="time"/>: the envelope peak within
    /// -12..+30 ms, walked back to where it was a quarter of that peak (as v1's onset detector).
    /// </summary>
    public double AttackStart(double time)
    {
        int from = Math.Clamp((int)Math.Round((time - 0.012) * _sampleRate), 0, _envelope.Length - 1);
        int to = Math.Clamp((int)Math.Round((time + 0.030) * _sampleRate), 0, _envelope.Length - 1);
        int peakAt = from;
        for (int s = from; s <= to; s++)
            if (_envelope[s] > _envelope[peakAt]) peakAt = s;
        int start = peakAt, limit = Math.Max(1, peakAt - _sampleRate * 30 / 1000);
        while (start > limit && _envelope[start] > 0.25f * _envelope[peakAt] && _envelope[start - 1] <= _envelope[start]) start--;
        return (double)start / _sampleRate;
    }

    private static double ToDb(double amplitude) => 20 * Math.Log10(Math.Max(amplitude, 1e-9));
}
