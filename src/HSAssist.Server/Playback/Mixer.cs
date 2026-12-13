using NAudio.Wave;

namespace HSAssist.Server.Playback;

/// <summary>
/// The native engine's audio thread: reads the song and stems at the transport position, starts
/// each hit as a voice on its frame, clicks the metronome on each beat, limits the mix and applies
/// the master level. Commands from other threads swap whole objects, which the audio thread reads
/// once per block.
/// </summary>
internal sealed class Mixer(int rate) : ISampleProvider
{
    /// <summary>A sound being played: its data, where it starts and ends, its gain per side, its speed and lane (-1: none).</summary>
    internal sealed record Voice(float[][] Data, int Start, int End, float Left, float Right, double Step, int Lane, int Delay,
                                 bool Direct = false, int FadeFrames = 0)
    {
        public double Position;
        public int Waited;
    }

    private sealed class Transport
    {
        public required Arrangement Arrangement;
        public long Position;
        public int HitCursor;
        public int ClickCursor;
    }

    private volatile Transport? _transport;
    private volatile List<Voice> _voices = [];
    private volatile List<Voice>? _pendingOneShots;
    private volatile bool _stopAll;
    private volatile string? _now;
    private volatile string? _nowTag;
    private Gains _gains = new(1, 1, 1, [], [], null, false);
    private float _limit = 1;
    private readonly float[][] _clickHigh = Click(rate, 1760), _clickLow = Click(rate, 1320);

    private sealed record Gains(float Master, float Song, float Pattern, Dictionary<string, float> Stems, float[] Lanes, long[]? Loop, bool Metronome);

    public int Rate { get; } = rate;
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
    public MixState? Mix { get; private set; }
    public bool Playing => _transport is not null;
    public bool Busy => _transport is not null || _voices.Count > 0 || _pendingOneShots is not null;
    public string? Now => _now;
    public string? NowTag => _nowTag;

    public double PositionSeconds(int latencyFrames)
    {
        var t = _transport;
        if (t is null) return _stoppedAt;
        long frame = Interlocked.Read(ref t.Position);
        // The next frame to play wraps at the loop's end, as the audio thread will wrap it.
        if (_gains.Loop is [var start, var end] && frame >= end) frame = start + (frame - end);
        frame = Math.Max(0, frame - latencyFrames);
        return frame / (double)Rate;
    }

    private double _stoppedAt;

    public void SetMix(MixState mix, Arrangement? arrangement)
    {
        Mix = mix;
        var names = (arrangement ?? _transport?.Arrangement)?.LaneNames ?? [];
        var lanes = names.Select(n => (float)(mix.Lanes.TryGetValue(n, out double g) ? g : 1)).ToArray();
        long[]? loop = mix.Loop is [var a, var b] && b > a ? [(long)(a * Rate), (long)(b * Rate)] : null;
        _gains = new((float)mix.Master, (float)mix.Song, (float)mix.Pattern,
                     mix.Stems.ToDictionary(kv => kv.Key, kv => (float)kv.Value), lanes, loop, mix.Metronome);
        if (arrangement is not null && _transport is { } playing)
        {
            // Same position, new hits (a trial sample swapped in).
            long position = Interlocked.Read(ref playing.Position);
            _transport = new Transport { Arrangement = arrangement, Position = position, HitCursor = FirstAtOrAfter(arrangement.Hits, position), ClickCursor = FirstClick(arrangement.Clicks, position) };
        }
    }

    public void Start(Arrangement arrangement, double from, MixState mix)
    {
        long position = (long)(Math.Max(0, from) * Rate);
        _transport = new Transport { Arrangement = arrangement, Position = position, HitCursor = FirstAtOrAfter(arrangement.Hits, position), ClickCursor = FirstClick(arrangement.Clicks, position) };
        SetMix(mix, null);
        _now = "song";
        _nowTag = null;
    }

    public void StopAll()
    {
        if (_transport is { } t) _stoppedAt = Interlocked.Read(ref t.Position) / (double)Rate;
        _transport = null;
        _stopAll = true;
        _now = null;
        _nowTag = null;
    }

    public void OneShots(List<Voice> voices, string kind, string tag)
    {
        _pendingOneShots = voices;
        _now = kind;
        _nowTag = tag;
    }

    private static int FirstAtOrAfter(HitEvent[] hits, long frame)
    {
        int lo = 0, hi = hits.Length;
        while (lo < hi) { int mid = (lo + hi) / 2; if (hits[mid].Frame < frame) lo = mid + 1; else hi = mid; }
        return lo;
    }

    private static int FirstClick((long Frame, bool Downbeat)[] clicks, long frame)
    {
        int lo = 0, hi = clicks.Length;
        while (lo < hi) { int mid = (lo + hi) / 2; if (clicks[mid].Frame < frame) lo = mid + 1; else hi = mid; }
        return lo;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        Array.Clear(buffer, offset, count);
        int frames = count / 2;
        var voices = _voices;
        if (_stopAll) { voices = []; _stopAll = false; }
        if (_pendingOneShots is { } shots) { voices = [.. voices, .. shots]; _pendingOneShots = null; }
        var gains = _gains;
        var t = _transport;
        var a = t?.Arrangement;
        float master = gains.Master;
        const float threshold = 0.891f;              // -1 dBFS
        float release = 1f / (0.08f * Rate);
        for (int i = 0; i < frames; i++)
        {
            float busL = 0, busR = 0, directL = 0, directR = 0;
            if (t is not null && a is not null)
            {
                long p = t.Position;
                if (gains.Loop is [var ls, var le] && p >= le)
                {
                    p = ls;
                    t.HitCursor = FirstAtOrAfter(a.Hits, p);
                    t.ClickCursor = FirstClick(a.Clicks, p);
                }
                var hits = a.Hits;
                while (t.HitCursor < hits.Length && hits[t.HitCursor].Frame <= p)
                {
                    var h = hits[t.HitCursor++];
                    if (h.Frame < p - Rate / 20) continue;        // long past (a jump): skip
                    if (gains.Loop is [var s0, var e0] && (h.Frame < s0 || h.Frame >= e0)) continue;
                    voices = [.. voices, new Voice(h.Data, h.Start, h.End, h.Left, h.Right, h.Step, h.Lane, 0)];
                }
                var clicks = a.Clicks;
                while (t.ClickCursor < clicks.Length && clicks[t.ClickCursor].Frame <= p)
                {
                    var c = clicks[t.ClickCursor++];
                    if (gains.Metronome && c.Frame >= p - Rate / 20)
                        voices = [.. voices, new Voice(c.Downbeat ? _clickHigh : _clickLow, 0, _clickHigh[0].Length, 0.35f, 0.35f, 1, -1, 0, Direct: true)];
                }
                if (a.Song is { } song && p < song[0].Length) { busL += song[0][p] * gains.Song; busR += song[1][p] * gains.Song; }
                foreach (var (name, stem) in a.Stems)
                    if (p < stem[0].Length && gains.Stems.TryGetValue(name, out float g) && g > 0) { busL += stem[0][p] * g; busR += stem[1][p] * g; }
                t.Position = p + 1;
                if (gains.Loop is null && p > a.SongFrames + 2L * Rate) { _stoppedAt = a.SongFrames / (double)Rate; _transport = null; t = null; _now = null; }
            }
            for (int v = voices.Count - 1; v >= 0; v--)
            {
                var voice = voices[v];
                if (voice.Waited < voice.Delay) { voice.Waited++; continue; }
                double at = voice.Start + voice.Position;
                int index = (int)at;
                if (index >= voice.End - 1 || index >= voice.Data[0].Length - 1)
                {
                    voices = [.. voices.Where(x => !ReferenceEquals(x, voice))];
                    continue;
                }
                float frac = (float)(at - index);
                float l = voice.Data[0][index] + (voice.Data[0][index + 1] - voice.Data[0][index]) * frac;
                float r = voice.Data[1][index] + (voice.Data[1][index + 1] - voice.Data[1][index]) * frac;
                if (voice.FadeFrames > 0)
                {
                    double left = voice.End - at;
                    if (left < voice.FadeFrames) { float f = (float)(left / voice.FadeFrames); l *= f; r *= f; }
                }
                voice.Position += voice.Step;
                if (voice.Direct) { directL += l * voice.Left; directR += r * voice.Right; }
                else
                {
                    float lane = voice.Lane >= 0 && voice.Lane < gains.Lanes.Length ? gains.Lanes[voice.Lane] : 1;
                    float g = lane * gains.Pattern;
                    busL += l * voice.Left * g; busR += r * voice.Right * g;
                }
            }
            // Peak limiter on song, stems and pattern: instant attack, 80 ms release.
            float peak = Math.Max(Math.Abs(busL), Math.Abs(busR));
            float want = peak > threshold ? threshold / peak : 1;
            _limit = want < _limit ? want : Math.Min(want, _limit + release);
            buffer[offset + 2 * i] = (busL * _limit + directL) * master;
            buffer[offset + 2 * i + 1] = (busR * _limit + directR) * master;
        }
        _voices = voices;
        if (_transport is null && _now is "sample" or "clips" && voices.Count == 0 && _pendingOneShots is null) { _now = null; _nowTag = null; }
        return count;
    }

    /// <summary>A short sine blip (60 ms, falling 50 dB), higher on the bar line.</summary>
    private static float[][] Click(int rate, double frequency)
    {
        int n = (int)(0.06 * rate);
        var data = new float[n];
        for (int i = 0; i < n; i++)
        {
            double t = i / (double)rate;
            data[i] = (float)(Math.Sin(2 * Math.PI * frequency * t) * Math.Pow(0.001, t / 0.05));
        }
        return [data, data];
    }
}
