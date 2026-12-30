using HSAssist.Core.Audio;
using HSAssist.Core.Effects;

namespace HSAssist.Osu.Effects;

/// <summary>
/// How long a sound may go on ringing in an effect after its own end: until it stays below <paramref name="ThresholdDb"/> for
/// <paramref name="HoldMs"/> (cut where that quiet began), <paramref name="CapSeconds"/> at most. Plug-ins follow the same (RenderRules).
/// </summary>
public sealed record Tail(double ThresholdDb = -80, double HoldMs = 250, double CapSeconds = 5);

/// <summary>An effect of playback's (<see cref="StreamEffect"/>) on a whole sound, for the export: the same samples, and what rings on after it.</summary>
public sealed class StreamedEffect(BuiltInEffect kind, string state, Tail? tail = null) : ISampleEffect
{
    private readonly Tail _tail = tail ?? new();

    public string Name => kind.Name;
    public string Key => FormattableString.Invariant($"{kind.Path}|{kind.State(kind.Settings(state))}|{_tail.ThresholdDb}/{_tail.HoldMs}/{_tail.CapSeconds}");
    public bool Neutral => kind.Create(state, 48000).Neutral;
    /// <summary>The last sound still rang when its time was up.</summary>
    public bool Cut { get; private set; }

    public AudioBuffer Process(AudioBuffer audio) => Process(audio, new Dictionary<uint, double>(), []);

    /// <summary>
    /// With automated controls (0..1 of their range): their values as the sound starts, and those from later frames on. One that
    /// leaves the sound as it is gives back the very same.
    /// </summary>
    public AudioBuffer Process(AudioBuffer audio, IReadOnlyDictionary<uint, double> start, IReadOnlyList<(int Frame, uint Id, double Value)> moves)
    {
        const int block = 256;
        int rate = audio.SampleRate;
        var effect = kind.Create(state, rate);
        foreach (var (id, value) in start) effect.Set(id, value);
        Cut = false;
        if (effect.Neutral && moves.Count == 0) return audio;
        bool mono = audio.ChannelCount == 1;
        float[] inL = audio.Channels[0], inR = mono ? inL : audio.Channels[1];
        // The sound comes out so much later: that start is left out.
        int length = audio.Length, late = effect.Latency, end = length + late;
        int hold = Math.Max(1, (int)(_tail.HoldMs / 1000 * rate)), cap = Math.Max(0, (int)(_tail.CapSeconds * rate));
        float threshold = (float)Math.Pow(10, _tail.ThresholdDb / 20);
        var outL = new float[end + hold]; var outR = new float[end + hold];
        int at = 0, next = 0, quiet = 0;
        while (at < end || quiet < hold && at < end + cap)
        {
            for (; next < moves.Count && moves[next].Frame <= at; next++) effect.Set(moves[next].Id, moves[next].Value);
            int n = Math.Min(block, (at < end ? end : end + cap) - at);
            if (next < moves.Count) n = Math.Min(n, moves[next].Frame - at);
            if (at + n > outL.Length) { Array.Resize(ref outL, Math.Min(end + cap, outL.Length * 2)); Array.Resize(ref outR, outL.Length); }
            if (at < length)
            {
                int from = Math.Min(n, length - at);
                inL.AsSpan(at, from).CopyTo(outL.AsSpan(at));
                inR.AsSpan(at, from).CopyTo(outR.AsSpan(at));
            }
            effect.Process(outL.AsSpan(at, n), outR.AsSpan(at, n));
            for (int i = Math.Max(at, end); i < at + n; i++) quiet = Math.Max(Math.Abs(outL[i]), Math.Abs(outR[i])) < threshold ? quiet + 1 : 0;
            at += n;
        }
        Cut = quiet < hold && at > end;
        int last = Cut ? at : at - quiet;
        // Not from full ringing to nothing in one sample.
        int fade = Cut ? Math.Min(rate / 20, cap / 4) : 0;
        for (int i = 1; i <= fade; i++)
        {
            float level = (i - 0.5f) / fade;
            outL[last - i] *= level;
            outR[last - i] *= level;
        }
        float[] left = outL[late..last];
        return new AudioBuffer(rate, mono && !kind.Widens ? [left] : [left, outR[late..last]]);
    }
}
