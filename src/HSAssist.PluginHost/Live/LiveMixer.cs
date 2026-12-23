using System.Diagnostics;
using NAudio.Vst3;
using NAudio.Wave;

namespace HSAssist.PluginHost.Live;

/// <summary>One device of a lane's live chain: a plug-in, or a built-in.</summary>
internal sealed class LiveChainDevice
{
    public required string Id { get; init; }
    public Vst3Plugin? Plugin { get; init; }
    /// <summary>A built-in device (Utility, Limiter) instead of a plug-in.</summary>
    public NativeProcessor? Native { get; init; }
    public required bool Bypass { get; init; }
    public int Latency => Bypass ? 0 : Native?.Latency ?? (int)Math.Max(0, Plugin!.LatencySamples);
    /// <summary>Stopwatch ticks spent in this device's process() since the last read.</summary>
    public long Ticks;
    /// <summary>
    /// The instrument's own sample clock (NAudio schedules notes on it). Held in a cell that a re-wrapped device
    /// (bypass changed) shares with the one before, so the clock the audio thread moves is never copied stale.
    /// </summary>
    public long[] ClockCell { get; init; } = new long[1];
    public long Clock { get => ClockCell[0]; set => ClockCell[0] = value; }
}

/// <summary>
/// What a lane or group carries from one arrangement to the next (an edit while playing): its glides and its
/// delay line with what is in it. The new arrangement's lane shares the old one's (the audio thread moves one,
/// then the other, never both at once), so an edit does not click, jump in level or cut a tail in the delay.
/// </summary>
internal sealed class LaneCarry
{
    public float PostGain = 1, PostTarget = 1, PanL = 1, PanR = 1, PanTargetL = 1, PanTargetR = 1;
    public float[] DelayLine = [];
    public int DelayAt;
}

/// <summary>A lane on the audio thread: its chain, its buffers and the delay that lines it up with the slowest lane.</summary>
internal sealed class LiveLaneState
{
    /// <summary>The level, pan and delay line, shared with the lane of the arrangement before when it lines up.</summary>
    public LaneCarry Carry = new();
    public required string Id { get; init; }
    public required LiveChainDevice[] Devices { get; init; }
    public LiveChainDevice? Instrument { get; init; }
    public int Note { get; init; }
    public int NoteFrames { get; init; }
    public float[] L = [], R = [];
    /// <summary>The lane's group (index in <see cref="LivePrepared.Groups"/>), or -1.</summary>
    public int Group = -1;
    /// <summary>The level after the chain: the latest hit's (osu! volume), glided to over 2 ms.</summary>
    public float PostGain { get => Carry.PostGain; set => Carry.PostGain = value; }
    public float PostTarget { get => Carry.PostTarget; set => Carry.PostTarget = value; }
    /// <summary>The lane's pan after its chain (left and right gains, from its latest hit or note), glided to as the level is.</summary>
    public (float L, float R) PanTarget { set { Carry.PanTargetL = value.L; Carry.PanTargetR = value.R; } }
    /// <summary>The lane's sound as one long file (a frozen MIDI track), played at the transport in place of an instrument.</summary>
    public float[][]? Source { get; init; }
    /// <summary>The lane's loudest sample since the status last read it (its meter), linear.</summary>
    public float Meter;
    /// <summary>Delay line (stereo, interleaved) of <see cref="Delay"/> frames.</summary>
    public float[] DelayLine { get => Carry.DelayLine; set => Carry.DelayLine = value; }
    public int Delay;
    public int DelayAt { get => Carry.DelayAt; set => Carry.DelayAt = value; }

    public int Latency => (Instrument?.Latency ?? 0) + Devices.Sum(d => d.Latency);
}

/// <summary>
/// A group of lanes on the audio thread. With devices it is a bus: its lanes' output is summed here, the
/// devices run on the sum, then the group's level (and Main's), a delay that lines it up with the slowest
/// path, and it joins the mix. Without devices it only carries the group's level over its lanes.
/// </summary>
internal sealed class LiveGroupState
{
    public required string Id { get; init; }
    public required LiveChainDevice[] Devices { get; init; }
    public bool Bus => Devices.Length > 0;
    public float[] L = [], R = [];
    public float Meter;
    /// <summary>The delay line and its place, shared with the group of the arrangement before when it lines up.</summary>
    public LaneCarry Carry = new();
    public float[] DelayLine { get => Carry.DelayLine; set => Carry.DelayLine = value; }
    public int Delay;
    public int DelayAt { get => Carry.DelayAt; set => Carry.DelayAt = value; }
    public int Latency => Devices.Sum(d => d.Latency);
}

/// <summary>A hit ready for the audio thread: frame, lane, data and how it plays, and the automated parameters it sets.</summary>
internal sealed record LiveHitState(long Frame, int Lane, float[][]? Data, int Start, int End, float Left, float Right, double Step, float Velocity,
                                    (Vst3Plugin Plugin, uint Id, double Value)[] Parameters, int Note = -1, int NoteFrames = 0, float PostGain = 1,
                                    (NativeProcessor Device, uint Id, double Value)[]? Native = null, float PanL = 1, float PanR = 1, int FadeIn = 0, int FadeOut = 0);

/// <summary>A plug-in parameter value on its way ahead of its hit: when it goes out, and the hit (its frame and lane) it is for.</summary>
internal readonly record struct LiveParamState(long At, long Hit, int Lane, Vst3Plugin Plugin, uint Id, double Value);

/// <summary>Everything one play needs, prepared on the UI thread and handed to the audio thread whole.</summary>
internal sealed class LivePrepared
{
    public required int Rate { get; init; }
    public float[][]? Song { get; init; }
    public (string Name, float[][] Data)[] Stems { get; init; } = [];
    /// <summary>The song's and each stem's loudest sample (at its level) since the status last read them.</summary>
    public float SongMeter;
    private float[]? _stemMeters;
    /// <summary>One per stem, made before the audio thread sees the arrangement.</summary>
    public float[] StemMeters => _stemMeters ??= new float[Stems.Length];
    /// <summary>The hits' plug-in parameter values in the order they go out (set when the mixer loads the arrangement).</summary>
    public LiveParamState[] Params = [];
    public LiveLaneState[] Lanes { get; init; } = [];
    public LiveGroupState[] Groups { get; init; } = [];
    /// <summary>Main: the devices on every lane and group summed (the pattern), then its level; its meter is the sum's.</summary>
    public LiveGroupState? Main { get; init; }
    public LiveHitState[] Hits { get; init; } = [];
    public (long Frame, bool Downbeat)[] Clicks { get; init; } = [];
    public long SongFrames => Song?[0].Length ?? (long)(SongSeconds * Rate);
    public double SongSeconds { get; init; }
    /// <summary>The song's tempo for the plug-ins (null: no beat grid).</summary>
    public LiveTempo? Tempo { get; init; }
    /// <summary>The slowest lane's plug-in latency: everything else is delayed to meet it.</summary>
    public int MaxLatency { get; init; }
}

/// <summary>
/// The live engine's audio thread. Each callback, in chunks of <see cref="Chunk"/> frames: hits start
/// as voices into their lane (or as notes on the lane's instrument), each lane runs through its live
/// chain, is delayed to line up with the slowest chain, and joins the song, the stems and the click;
/// a peak limiter and the master level finish the mix. Nothing here allocates in the steady state:
/// buffers come with the prepared arrangement, voices from a fixed pool, and commands arrive as whole
/// objects swapped in by reference.
/// </summary>
internal sealed class LiveMixer : ISampleProvider
{
    public const int Chunk = 256;
    private const int MaxVoices = 512;

    private sealed class Voice
    {
        public float[][] Data = [];
        public int Start, End, Lane, Delay;
        public float Left, Right;
        public double Step, Position;
        public int FadeIn, FadeOut;
        public bool Direct, Active;

        public void Set(float[][] data, int start, int end, float left, float right, double step, int lane, int delay, bool direct, int fadeIn = 0, int fadeOut = 0)
        {
            Data = data; Start = start; End = end; Left = left; Right = right; Step = step; Lane = lane; Delay = delay;
            Direct = direct; FadeIn = fadeIn; FadeOut = fadeOut; Position = 0; Active = true;
        }

        public void CopyFrom(Voice v) => Set(v.Data, v.Start, v.End, v.Left, v.Right, v.Step, v.Lane, v.Delay, v.Direct, v.FadeIn, v.FadeOut);
    }

    private sealed record Gains(float Master, float Song, float Pattern, float[] Stems, float[] Lanes, bool[] Muted, long[]? Loop, bool Metronome)
    {
        /// <summary>Each group's level (its box), by the prepared groups.</summary>
        public float[] Groups = [];
        /// <summary>The song's and each stem's pan as left and right gains (1, 1: centre).</summary>
        public float SongL = 1, SongR = 1;
        public float[] StemL = [], StemR = [];
        /// <summary>The output's safety limiters (off for a render that is limited once, later, by whoever asked for it).</summary>
        public bool Limit = true;
    }

    /// <summary>
    /// The arrangement and the levels for exactly its lanes, swapped in together: levels made for the lanes of
    /// another arrangement (a lane moved, added or frozen while playing) muted or turned the wrong one.
    /// </summary>
    private sealed record Playing(LivePrepared? Prepared, Gains Gains);

    private static (float L, float R) Balance(double pan) => ((float)Math.Min(1, 1 - Math.Clamp(pan, -1, 1)), (float)Math.Min(1, 1 + Math.Clamp(pan, -1, 1)));

    private readonly Voice[] _voices = Enumerable.Range(0, MaxVoices).Select(_ => new Voice()).ToArray();
    private readonly float[] _patL = new float[Chunk], _patR = new float[Chunk], _busL = new float[Chunk], _busR = new float[Chunk], _directL = new float[Chunk], _directR = new float[Chunk];
    private readonly float[][] _clickHigh, _clickLow;
    private volatile Playing _now;
    // The mix as it was last asked for, by names: every new arrangement gets its levels from it. Writers only (never the audio thread).
    private readonly object _writers = new();
    private HSAssist.Plugins.LiveMix? _mix;
    // Playing (odd) or stopped (even), and how often it changed: the audio thread stopping at the song's end must not
    // stop a Play that came while it was getting there.
    private int _transport;
    private int _stopVoices;
    private long _position;          // transport frame (before plug-in latency)
    // What is heard now: the song, stems and click, and the lanes after their delay compensation. It runs
    // MaxLatency behind the transport, and wraps at the loop's end by itself: wrapping it with the transport cut
    // the loop's last MaxLatency frames of the song and played the ones before the loop's start instead.
    private long _heard;
    private LivePrepared? _cursorsFor;
    // Frames since the transport stopped: plug-ins' musical time goes on, or a note tried out while stopped had its LFO standing still.
    private long _idle;
    private Vst3MusicalContext? _context;
    /// <summary>The musical time the plug-ins got with the last chunk (null: their default).</summary>
    internal Vst3MusicalContext? Context => _context;
    private int _hitCursor, _clickCursor, _paramCursor;
    /// <summary>
    /// How far ahead of a hit its plug-in parameter values are sent: plug-ins glide to a new value
    /// (Serum over about half a second), so a value sent with the note is only part way when it sounds.
    /// </summary>
    public const double ParameterLead = 0.3;
    /// <summary>Where to go at the next block, frames (-1: nowhere), taken in one step.</summary>
    private long _seekTo = -1;
    private float _limit = 1, _limitOut = 1;
    private int _voiceTop;               // voices in use are all below this
    private volatile bool _previewing;
    // Commands from other threads, taken whole by the audio thread. A new one is added to what is waiting
    // (two quick taps both sound), never written over it, and the audio thread takes the lot in one exchange.
    private Voice[]? _pendingPreview;
    private Tuple<string, int[], float, double>[]? _pendingNotes;

    private static void Append<T>(ref T[]? slot, T item)
    {
        while (true)
        {
            var before = Volatile.Read(ref slot);
            T[] after = before is null ? [item] : [.. before, item];
            if (ReferenceEquals(Interlocked.CompareExchange(ref slot, after, before), before)) return;
        }
    }

    /// <summary>Notes on a lane's instrument at the next block, for a time (heard stopped or over playback).</summary>
    public void PreviewNotes(string lane, int[] pitches, float velocity, double seconds) =>
        Append(ref _pendingNotes, Tuple.Create(lane, pitches, velocity, seconds));

    private long _epoch;
    private int _inCallback;

    /// <summary>Callbacks finished so far: something swapped out of the arrangement is unreachable once this moves past its swap.</summary>
    public long Epoch => Interlocked.Read(ref _epoch);

    /// <summary>A callback is running now.</summary>
    public bool InCallback => Volatile.Read(ref _inCallback) != 0;
    private long _cpuTicks, _cpuFrames;
    private double _peakCpu;

    public LiveMixer(int rate)
    {
        Rate = rate;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
        _clickHigh = Click(rate, 1760);
        _clickLow = Click(rate, 1320);
        _now = new Playing(null, GainsFor(null, null));
    }

    public int Rate { get; }
    public WaveFormat WaveFormat { get; }
    public bool IsPlaying => (Volatile.Read(ref _transport) & 1) != 0;
    public LivePrepared? Prepared => _now.Prepared;
    /// <summary>A preview sounds, or is about to (asked for and not taken yet).</summary>
    public bool Previewing => _previewing || Volatile.Read(ref _pendingPreview) is not null;
    /// <summary>Hits that took a sounding voice's place because every voice was in use.</summary>
    public int Stolen;

    private void SetTransport(bool playing)
    {
        while (true)
        {
            int now = Volatile.Read(ref _transport);
            int next = unchecked((now & ~1) + 2) | (playing ? 1 : 0);
            if (Interlocked.CompareExchange(ref _transport, next, now) == now) return;
        }
    }

    /// <summary>A meter raised to a level: the status takes and resets it from its own thread, so it is never written over.</summary>
    internal static void Raise(ref float meter, float level)
    {
        float now = Volatile.Read(ref meter);
        while (level > now)
        {
            float seen = Interlocked.CompareExchange(ref meter, level, now);
            if (seen == now) return;
            now = seen;
        }
    }

    /// <summary>As <see cref="Raise"/>, downwards (the lowest gain of a limiter).</summary>
    internal static void Lower(ref float low, float level)
    {
        float now = Volatile.Read(ref low);
        while (level < now)
        {
            float seen = Interlocked.CompareExchange(ref low, level, now);
            if (seen == now) return;
            now = seen;
        }
    }

    /// <summary>The transport position, seconds (plug-in latency taken off, so it is what is heard minus the output's own latency).</summary>
    public double Position(int outputLatency)
    {
        long frame = Interlocked.Read(ref _heard) - outputLatency;
        // Just after the loop wrapped, what the speakers play is still the loop's end.
        if (_now.Gains.Loop is [var start, var end] && end > start && frame < start && frame + outputLatency >= start) frame = end - (start - frame);
        return Math.Max(0, frame) / (double)Rate;
    }

    /// <summary>The share of the buffer's time the callbacks took since the last call, and the worst so far.</summary>
    public (double Cpu, double Peak) TakeCpu()
    {
        long ticks = Interlocked.Exchange(ref _cpuTicks, 0), frames = Interlocked.Exchange(ref _cpuFrames, 0);
        double cpu = frames == 0 ? 0 : ticks / (double)Stopwatch.Frequency / (frames / (double)Rate) * 100;
        return (cpu, _peakCpu);
    }

    /// <summary>
    /// A new arrangement; keeps the transport where it is (an edit while playing). The audio thread finds its
    /// place in the new hits itself, at the frame it has reached: a seek to the position read here put it back
    /// by up to a block, and the hits in that block sounded twice.
    /// </summary>
    public void Load(LivePrepared prepared)
    {
        prepared.Params = ParamsOf(prepared.Hits, (long)(ParameterLead * Rate));
        _ = prepared.StemMeters;
        lock (_writers) _now = new Playing(prepared, GainsFor(prepared, _mix));
    }

    public void SetMix(HSAssist.Plugins.LiveMix mix)
    {
        lock (_writers)
        {
            _mix = mix;
            var p = _now.Prepared;
            _now = new Playing(p, GainsFor(p, mix));
        }
    }

    private Gains GainsFor(LivePrepared? p, HSAssist.Plugins.LiveMix? mix)
    {
        if (mix is null) return new Gains(1, 1, 1, [], [], [], null, false);
        var lanes = p?.Lanes ?? [];
        return new Gains((float)mix.Master, (float)mix.Song, (float)mix.Pattern,
            (p?.Stems ?? []).Select(s => (float)(mix.Stems.TryGetValue(s.Name, out double g) ? g : 0)).ToArray(),
            lanes.Select(l => (float)(mix.Lanes.TryGetValue(l.Id, out double g) ? g : 1)).ToArray(),
            lanes.Select(l => mix.MutedLanes.Contains(l.Id, StringComparer.OrdinalIgnoreCase)).ToArray(),
            mix.Loop is [var a, var b] && b > a ? [(long)(a * Rate), (long)(b * Rate)] : null, mix.Metronome)
        {
            Groups = (p?.Groups ?? []).Select(grp => (float)(mix.Lanes.TryGetValue(grp.Id, out double g) ? g : 1)).ToArray(),
            SongL = Balance(mix.Pans?.GetValueOrDefault("song") ?? 0).L,
            SongR = Balance(mix.Pans?.GetValueOrDefault("song") ?? 0).R,
            StemL = (p?.Stems ?? []).Select(s => Balance(mix.Pans?.GetValueOrDefault($"stem:{s.Name}") ?? 0).L).ToArray(),
            StemR = (p?.Stems ?? []).Select(s => Balance(mix.Pans?.GetValueOrDefault($"stem:{s.Name}") ?? 0).R).ToArray(),
            Limit = mix.Limit,
        };
    }

    private static LiveParamState[] ParamsOf(LiveHitState[] hits, long lead)
    {
        var times = LeadTimes(hits, h => h.Frame, h => h.Parameters.Select(x => (object)(x.Plugin, x.Id)), lead);
        return [.. times.Select(t => (t.At, Hit: hits[t.Hit], t.Key))
                        .Select(t => new LiveParamState(t.At, t.Hit.Frame, t.Hit.Lane, t.Hit.Parameters[t.Key].Plugin, t.Hit.Parameters[t.Key].Id, t.Hit.Parameters[t.Key].Value))];
    }

    /// <summary>
    /// When each hit's values go out: <paramref name="lead"/> before the hit, but never before an earlier hit that sets the
    /// same parameter has started (closer hits than the lead changed the sound of the one before). Hits in time order.
    /// </summary>
    internal static List<(long At, int Hit, int Key)> LeadTimes<T>(IReadOnlyList<T> hits, Func<T, long> frame, Func<T, IEnumerable<object>> keys, long lead)
    {
        var last = new Dictionary<object, long>();
        var times = new List<(long At, int Hit, int Key)>();
        for (int i = 0; i < hits.Count; i++)
        {
            long at = frame(hits[i]);
            int k = 0;
            foreach (object key in keys(hits[i]))
            {
                long send = at - lead;
                if (last.TryGetValue(key, out long before) && before < at) send = Math.Max(send, before + 1);
                times.Add((send, i, k++));
                last[key] = at;
            }
        }
        return [.. times.OrderBy(t => t.At).ThenBy(t => t.Hit).ThenBy(t => t.Key)];
    }

    public void Play(double from)
    {
        Interlocked.Exchange(ref _seekTo, (long)(Math.Max(0, from) * Rate));
        Volatile.Write(ref _stopVoices, 1);
        _peakCpu = 0;
        SetTransport(true);
    }

    public void Stop()
    {
        SetTransport(false);
        Volatile.Write(ref _stopVoices, 1);
    }

    /// <summary>A sample once; <paramref name="over"/>: on top of what plays (a recorded tap), else playback stops for it.</summary>
    public void Preview(float[][] data, int start, int end, float gain, bool over = false)
    {
        if (!over) Stop();
        var voice = new Voice { Data = data, Start = start, End = end, Left = gain, Right = gain, Step = 1, Lane = over ? -3 : -2, Direct = true, Active = true };
        // A preview that stops playback replaces whatever was waiting; a tap over playback joins it.
        if (over) Append(ref _pendingPreview, voice);
        else Interlocked.Exchange(ref _pendingPreview, [voice]);
    }

    private long _lastRead;
    /// <summary>Stopwatch time of the latest callback (0: none yet): the output watchdog's heartbeat.</summary>
    public long LastReadTimestamp => Volatile.Read(ref _lastRead);
    /// <summary>Callbacks that came late (a gap of about two buffers or more: the device ran dry) and the longest gap, ms; callbacks that took longer than their buffer.</summary>
    public int Late, Overrun;
    public double MaxGapMs;
    /// <summary>Only a real device's callbacks count (an offline bounce reads in bursts).</summary>
    public bool CountDropouts;

    public int Read(Span<float> buffer)
    {
        Interlocked.Increment(ref _inCallback);
        try { return ReadCore(buffer); }
        finally
        {
            Interlocked.Increment(ref _epoch);
            Interlocked.Decrement(ref _inCallback);
        }
    }

    private int ReadCore(Span<float> buffer)
    {
        long started = Stopwatch.GetTimestamp();
        bool playing = IsPlaying;
        int frames = buffer.Length / 2;
        double period = frames / (double)Rate;
        if (CountDropouts && playing && _lastRead != 0)
        {
            double gap = (started - _lastRead) / (double)Stopwatch.Frequency;
            if (gap > period * 1.8 + 0.003) { Late++; if (gap * 1000 > MaxGapMs) MaxGapMs = gap * 1000; }
        }
        Volatile.Write(ref _lastRead, started);
        for (int at = 0; at < frames; at += Chunk)
            Mix(buffer.Slice(at * 2, Math.Min(Chunk, frames - at) * 2), Math.Min(Chunk, frames - at));
        long spent = Stopwatch.GetTimestamp() - started;
        Interlocked.Add(ref _cpuTicks, spent);
        Interlocked.Add(ref _cpuFrames, frames);
        double cpu = spent / (double)Stopwatch.Frequency / (frames / (double)Rate) * 100;
        if (cpu > _peakCpu) _peakCpu = cpu;
        if (CountDropouts && playing && cpu > 100) Overrun++;
        return buffer.Length;
    }

    private void Mix(Span<float> output, int n)
    {
        // Read before the seek is taken: a Play that comes after this is seen whole at the next block.
        int transport = Volatile.Read(ref _transport);
        bool playing = (transport & 1) != 0;
        var now = _now;
        var p = now.Prepared;
        var g = now.Gains;
        Array.Clear(_patL, 0, n); Array.Clear(_patR, 0, n); Array.Clear(_busL, 0, n); Array.Clear(_busR, 0, n); Array.Clear(_directL, 0, n); Array.Clear(_directR, 0, n);
        if (Interlocked.Exchange(ref _stopVoices, 0) != 0)
        {
            for (int i = 0; i < _voiceTop; i++) _voices[i].Active = false;
            _voiceTop = 0;
            // Notes still held (a long MIDI note) end now, each with its own note-off and note id; notes still to come are dropped.
            if (p is not null)
                foreach (var lane in p.Lanes)
                    if (lane.Instrument is { Plugin: { } synth } instrument) synth.StopScheduledNotes(instrument.Clock);
        }
        if (Interlocked.Exchange(ref _pendingPreview, null) is { } preview) foreach (var v in preview) Take().CopyFrom(v);
        if (p is not null && Interlocked.Exchange(ref _pendingNotes, null) is { } allAsked)
        {
            foreach (var asked in allAsked)
            foreach (var lane in p.Lanes)
                if (lane.Id == asked.Item1 && lane.Instrument is { Bypass: false } instrument)
                {
                    long on = instrument.Clock, off = on + (long)(Math.Clamp(asked.Item4, 0.05, 4) * Rate);
                    lane.PanTarget = (1, 1);
                    if (!playing) lane.PostTarget = 1;
                    // Each pitch once: 128 pitches fit in two words.
                    ulong low = 0, high = 0;
                    foreach (int note in asked.Item2)
                    {
                        if (note is < 0 or > 127) continue;
                        ref ulong word = ref (note < 64 ? ref low : ref high);
                        ulong bit = 1UL << (note & 63);
                        if ((word & bit) != 0) continue;
                        word |= bit;
                        instrument.Plugin!.ScheduleNoteOn(on, note, Math.Clamp(asked.Item3, 0.01f, 1f), 0);
                        instrument.Plugin.ScheduleNoteOff(off, note, 0f, 0);
                    }
                }
        }
        if (p is null)
        {
            // Nothing loaded yet: a preview still sounds.
            RenderVoices(null, n);
            Finish(output, n, g);
            return;
        }
        foreach (var lane in p.Lanes) { Array.Clear(lane.L, 0, n); Array.Clear(lane.R, 0, n); }
        foreach (var group in p.Groups) if (group.Bus) { Array.Clear(group.L, 0, n); Array.Clear(group.R, 0, n); }

        // Sounds still ringing stay with their lane when the lanes changed places; a removed lane's end.
        if (!ReferenceEquals(p, _cursorsFor) && _cursorsFor is { } last)
            for (int i = 0; i < _voiceTop; i++)
            {
                var v = _voices[i];
                if (!v.Active || v.Direct || v.Lane < 0) continue;
                int to = v.Lane < last.Lanes.Length ? LaneIndex(p, last.Lanes[v.Lane].Id, v.Lane) : -1;
                if (to < 0) v.Active = false; else v.Lane = to;
            }

        long seek = Interlocked.Exchange(ref _seekTo, -1);
        if (seek >= 0)
        {
            Interlocked.Exchange(ref _position, seek);
            Interlocked.Exchange(ref _heard, seek - p.MaxLatency);
            _hitCursor = FirstHit(p.Hits, seek);
            _paramCursor = FirstParam(p.Params, seek - (long)(ParameterLead * Rate));
            _clickCursor = FirstClick(p.Clicks, seek - p.MaxLatency);
            _cursorsFor = p;
            // What waits in the delays belongs to the place left.
            foreach (var lane in p.Lanes)
            {
                Array.Clear(lane.DelayLine);
                foreach (var d in lane.Devices) d.Native?.Reset();
            }
            foreach (var group in p.Groups)
            {
                Array.Clear(group.DelayLine);
                foreach (var d in group.Devices) d.Native?.Reset();
            }
            if (p.Main is { } mainNow) foreach (var d in mainNow.Devices) d.Native?.Reset();
        }
        else if (!ReferenceEquals(p, _cursorsFor))
        {
            // A new arrangement while playing: its hits from the frame reached (none again, none skipped), and the
            // heard position follows a change in the slowest chain's latency.
            var before = _cursorsFor;
            _hitCursor = FirstHit(p.Hits, _position);
            _paramCursor = FirstParam(p.Params, _position - (long)(ParameterLead * Rate));
            if (before is null || before.MaxLatency != p.MaxLatency)
                Interlocked.Exchange(ref _heard, HeardFor(_position, p.MaxLatency, g.Loop));
            _clickCursor = FirstClick(p.Clicks, _heard);
            _cursorsFor = p;
        }

        if (playing) _idle = 0;
        _context = p.Tempo?.At(_position + _idle, Rate);
        if (!playing) _idle += n;
        if (playing)
        {
            float songMeter = 0;
            long position = _position, heard = _heard;
            for (int i = 0; i < n; i++)
            {
                if (g.Loop is [var loopStart, var loopEnd] && position >= loopEnd)
                {
                    // Looping steadily, the heard frame is the loop's end minus the latency here and wraps by itself
                    // later; coming into the loop from outside it (a loop set past the playhead), it starts there now.
                    if (heard != position - p.MaxLatency || heard >= loopEnd)
                    {
                        heard = HeardFor(loopStart, p.MaxLatency, g.Loop);
                        _clickCursor = FirstClick(p.Clicks, heard);
                    }
                    position = loopStart;
                    _hitCursor = FirstHit(p.Hits, position);
                    _paramCursor = FirstParam(p.Params, position - (long)(ParameterLead * Rate));
                }
                if (g.Loop is [var hs, var he] && heard >= he)
                {
                    heard = hs;
                    _clickCursor = FirstClick(p.Clicks, heard);
                }
                var hits = p.Hits;
                // Plug-in parameter values go out ahead of their hits (none for a hit past the loop's end, or on a muted lane).
                var values = p.Params;
                while (_paramCursor < values.Length && values[_paramCursor].At <= position)
                {
                    ref readonly var v = ref values[_paramCursor++];
                    if (v.Hit < position || (g.Loop is [_, var le] && v.Hit >= le)) continue;
                    if (v.Lane < g.Muted.Length && g.Muted[v.Lane]) continue;
                    v.Plugin.QueueProcessorParameter(v.Id, v.Value);
                }
                while (_hitCursor < hits.Length && hits[_hitCursor].Frame <= position)
                {
                    var h = hits[_hitCursor++];
                    if (h.Frame < position - Rate / 20) continue;                    // long past (a jump)
                    if (g.Loop is [var s0, var e0] && (h.Frame < s0 || h.Frame >= e0)) continue;
                    if (h.Lane < g.Muted.Length && g.Muted[h.Lane]) continue;
                    Trigger(p, h, i);
                }
                // Song, stems and click are delayed by the slowest chain's latency, to meet the lanes.
                var clicks = p.Clicks;
                while (_clickCursor < clicks.Length && clicks[_clickCursor].Frame <= heard)
                {
                    var c = clicks[_clickCursor++];
                    if (g.Metronome && c.Frame >= heard - Rate / 20)
                        Take().Set(c.Downbeat ? _clickHigh : _clickLow, 0, _clickHigh[0].Length, 0.35f, 0.35f, 1, -1, i, direct: true);
                }
                if (heard >= 0)
                {
                    if (p.Song is { } song && heard < song[0].Length)
                    {
                        float l = song[0][heard] * g.Song * g.SongL, r = song[1][heard] * g.Song * g.SongR;
                        _busL[i] += l; _busR[i] += r;
                        float level = Math.Max(Math.Abs(l), Math.Abs(r));
                        if (level > songMeter) songMeter = level;
                    }
                    var stemMeters = p.StemMeters;
                    for (int s = 0; s < p.Stems.Length; s++)
                    {
                        float gain = s < g.Stems.Length ? g.Stems[s] : 0;
                        var stem = p.Stems[s].Data;
                        if (gain > 0 && heard < stem[0].Length)
                        {
                            float l = stem[0][heard] * gain * (s < g.StemL.Length ? g.StemL[s] : 1), r = stem[1][heard] * gain * (s < g.StemR.Length ? g.StemR[s] : 1);
                            _busL[i] += l; _busR[i] += r;
                            float level = Math.Max(Math.Abs(l), Math.Abs(r));
                            if (level > stemMeters[s]) Raise(ref stemMeters[s], level);
                        }
                    }
                }
                // A frozen track's audio goes into its lane, at the transport: the lane's delay lines it up as it does the others.
                for (int l = 0; l < p.Lanes.Length; l++)
                    if (p.Lanes[l].Source is { } source && position < source[0].Length && !(l < g.Muted.Length && g.Muted[l]))
                    {
                        p.Lanes[l].L[i] += source[0][position];
                        p.Lanes[l].R[i] += source[1][position];
                    }
                position++;
                heard++;
                if (g.Loop is null && heard > p.SongFrames + 2L * Rate)
                {
                    // The end: stopped, unless Play was pressed since this block began.
                    Interlocked.CompareExchange(ref _transport, transport & ~1, transport);
                    break;
                }
            }
            Raise(ref p.SongMeter, songMeter);
            Interlocked.Exchange(ref _position, position);
            Interlocked.Exchange(ref _heard, heard);
        }

        // An instrument fills its lane; samples (also on that lane) join it before the lane's devices.
        foreach (var lane in p.Lanes)
            if (lane.Instrument is { Bypass: false } instrument) RunDevice(instrument, lane.L, lane.R, n, instrumentOnly: true);
        RenderVoices(p, n);

        // Each lane through its chain, at its level, delayed to the slowest lane.
        for (int l = 0; l < p.Lanes.Length; l++)
        {
            var lane = p.Lanes[l];
            foreach (var device in lane.Devices)
                if (!device.Bypass) RunDevice(device, lane.L, lane.R, n, instrumentOnly: false);
            // A lane in a group: into the group's bus when it has devices (its level follows the bus's
            // devices); else its group's level is over its own. All of it then goes to Main's sum.
            var group = lane.Group >= 0 && lane.Group < p.Groups.Length ? p.Groups[lane.Group] : null;
            float groupGain = group is not null && lane.Group < g.Groups.Length ? g.Groups[lane.Group] : 1;
            float gain = (l < g.Lanes.Length ? g.Lanes[l] : 1) * (group is { Bus: true } ? 1 : groupGain);
            var toL = group is { Bus: true } ? group.L : _patL;
            var toR = group is { Bus: true } ? group.R : _patR;
            float glide = 1f / (0.002f * Rate);
            float meter = 0;
            var carry = lane.Carry;
            float post = carry.PostGain, panL = carry.PanL, panR = carry.PanR;
            float[] delayLine = carry.DelayLine, laneL = lane.L, laneR = lane.R;
            int delay = lane.Delay, delayAt = carry.DelayAt;
            for (int i = 0; i < n; i++)
            {
                post += Math.Clamp(carry.PostTarget - post, -glide, glide);
                panL += Math.Clamp(carry.PanTargetL - panL, -glide, glide);
                panR += Math.Clamp(carry.PanTargetR - panR, -glide, glide);
                float left = laneL[i] * gain * post * panL, right = laneR[i] * gain * post * panR;
                if (delay > 0)
                {
                    int at = delayAt * 2;
                    float dl = delayLine[at], dr = delayLine[at + 1];
                    delayLine[at] = left; delayLine[at + 1] = right;
                    if (++delayAt == delay) delayAt = 0;
                    left = dl; right = dr;
                }
                toL[i] += left; toR[i] += right;
                float level = Math.Max(Math.Abs(left), Math.Abs(right));
                if (level > meter) meter = level;
            }
            carry.PostGain = post; carry.PanL = panL; carry.PanR = panR; carry.DelayAt = delayAt;
            Raise(ref lane.Meter, meter);
            if (group is { Bus: false }) Raise(ref group.Meter, meter);      // a group without devices shows its loudest lane
        }
        // Group buses, after every lane: the devices on the sum, then the group's level and Main's, delayed to meet the slowest path.
        for (int b = 0; b < p.Groups.Length; b++)
        {
            var group = p.Groups[b];
            if (!group.Bus) continue;
            foreach (var device in group.Devices)
                if (!device.Bypass) RunDevice(device, group.L, group.R, n, instrumentOnly: false);
            float gain = b < g.Groups.Length ? g.Groups[b] : 1;
            float meter = 0;
            for (int i = 0; i < n; i++)
            {
                float left = group.L[i] * gain, right = group.R[i] * gain;
                if (group.Delay > 0)
                {
                    int at = group.DelayAt * 2;
                    float dl = group.DelayLine[at], dr = group.DelayLine[at + 1];
                    group.DelayLine[at] = left; group.DelayLine[at + 1] = right;
                    group.DelayAt = group.DelayAt + 1 == group.Delay ? 0 : group.DelayAt + 1;
                    left = dl; right = dr;
                }
                _patL[i] += left; _patR[i] += right;
                float level = Math.Max(Math.Abs(left), Math.Abs(right));
                if (level > meter) meter = level;
            }
            Raise(ref group.Meter, meter);
        }
        // Main, as in a DAW: its devices on everything summed, then its level (the pattern bus), into the mix.
        if (p.Main is { } main)
            foreach (var device in main.Devices)
                if (!device.Bypass) RunDevice(device, _patL, _patR, n, instrumentOnly: false);
        float mainMeter = 0;
        for (int i = 0; i < n; i++)
        {
            float left = _patL[i] * g.Pattern, right = _patR[i] * g.Pattern;
            _busL[i] += left; _busR[i] += right;
            float level = Math.Max(Math.Abs(left), Math.Abs(right));
            if (level > mainMeter) mainMeter = level;
        }
        if (p.Main is { } m) Raise(ref m.Meter, mainMeter);
        Finish(output, n, g);
    }

    private void Finish(Span<float> output, int n, Gains g)
    {
        if (!g.Limit)
        {
            for (int i = 0; i < n; i++)
            {
                output[2 * i] = (_busL[i] + _directL[i]) * g.Master;
                output[2 * i + 1] = (_busR[i] + _directR[i]) * g.Master;
            }
            return;
        }
        const float threshold = 0.891f;            // -1 dBFS
        float release = 1f / (0.08f * Rate);
        for (int i = 0; i < n; i++)
        {
            float peak = Math.Max(Math.Abs(_busL[i]), Math.Abs(_busR[i]));
            float want = peak > threshold ? threshold / peak : 1;
            _limit = want < _limit ? want : Math.Min(want, _limit + release);
            float left = (_busL[i] * _limit + _directL[i]) * g.Master, right = (_busR[i] * _limit + _directR[i]) * g.Master;
            // The global box above 0 dB, or a click or preview on a loud mix, comes after that limiter: held at full scale, not clipped.
            float over = Math.Max(Math.Abs(left), Math.Abs(right));
            float hold = over > 1 ? 1 / over : 1;
            _limitOut = hold < _limitOut ? hold : Math.Min(hold, _limitOut + release);
            output[2 * i] = left * _limitOut;
            output[2 * i + 1] = right * _limitOut;
        }
    }

    private void Trigger(LivePrepared p, LiveHitState h, int offset)
    {
        foreach (var (plugin, id, value) in h.Parameters) plugin.QueueProcessorParameter(id, value);
        if (h.Native is { } native) foreach (var (device, id, value) in native) device.Set(id, value);
        var lane = p.Lanes[h.Lane];
        lane.PostTarget = h.PostGain;
        lane.PanTarget = (h.PanL, h.PanR);
        if (h.Data is not null)
        {
            Take().Set(h.Data, h.Start, h.End, h.Left, h.Right, h.Step, h.Lane, offset, direct: false, h.FadeIn, h.FadeOut);
            return;
        }
        if (lane.Instrument is { Bypass: false } instrument)
        {
            int note = h.Note >= 0 ? h.Note : lane.Note, frames = h.NoteFrames > 0 ? h.NoteFrames : lane.NoteFrames;
            long on = instrument.Clock + offset, off = on + frames;
            instrument.Plugin!.ScheduleNoteOn(on, note, Math.Clamp(h.Velocity, 0.01f, 1f), 0);
            instrument.Plugin.ScheduleNoteOff(off, note, 0f, 0);
        }
    }

    private void RenderVoices(LivePrepared? p, int n)
    {
        int top = 0;
        bool previewing = false;
        for (int k = 0; k < _voiceTop; k++)
        {
            var v = _voices[k];
            if (!v.Active) continue;
            Render(v, p, n);
            if (!v.Active) continue;
            top = k + 1;
            if (v.Lane == -2) previewing = true;
        }
        _voiceTop = top;
        _previewing = previewing;
    }

    private void Render(Voice v, LivePrepared? p, int n)
    {
        int i = Math.Min(n, v.Delay);
        v.Delay -= i;
        bool direct = p is null || v.Direct || v.Lane < 0 || v.Lane >= p.Lanes.Length;
        float[] targetL = direct ? _directL : p!.Lanes[v.Lane].L;
        float[] targetR = direct ? _directR : p!.Lanes[v.Lane].R;
        var l = v.Data[0]; var r = v.Data[1];
        int end = Math.Min(v.End, l.Length);
        if (v.Step == 1)
        {
            // At its own speed (nearly every hit): straight from the file.
            int from = v.Start + (int)v.Position, count = Math.Min(n - i, end - from);
            if (count > 0)
            {
                if (from >= v.Start + v.FadeIn && from + count <= end - v.FadeOut)
                    for (int k = 0; k < count; k++)
                    {
                        targetL[i + k] += l[from + k] * v.Left;
                        targetR[i + k] += r[from + k] * v.Right;
                    }
                else
                    for (int k = 0; k < count; k++)
                    {
                        float fade = Fade(v, from + k, end);
                        targetL[i + k] += l[from + k] * v.Left * fade;
                        targetR[i + k] += r[from + k] * v.Right * fade;
                    }
                v.Position += count;
            }
            if (v.Start + (int)v.Position >= end) v.Active = false;
            return;
        }
        for (; i < n; i++)
        {
            double at = v.Start + v.Position;
            int index = (int)at;
            if (index >= end) { v.Active = false; break; }
            float frac = (float)(at - index), fade = Fade(v, index, end);
            float nextL = index + 1 < end ? l[index + 1] : 0, nextR = index + 1 < end ? r[index + 1] : 0;
            targetL[i] += (l[index] + (nextL - l[index]) * frac) * v.Left * fade;
            targetR[i] += (r[index] + (nextR - r[index]) * frac) * v.Right * fade;
            v.Position += v.Step;
        }
    }

    /// <summary>The short fades at a cut start and a cut end, as the export makes them.</summary>
    private static float Fade(Voice v, int index, int end)
    {
        float fade = 1;
        if (index - v.Start < v.FadeIn) fade = (float)(index - v.Start) / v.FadeIn;
        if (end - 1 - index < v.FadeOut) fade *= (float)(end - 1 - index) / v.FadeOut;
        return fade;
    }

    /// <summary>Runs one device over the lane's chunk, in place (an instrument replaces the lane's sound with its own).</summary>
    private void RunDevice(LiveChainDevice d, float[] laneL, float[] laneR, int n, bool instrumentOnly)
    {
        long started = Stopwatch.GetTimestamp();
        if (d.Native is { } native) native.Process(laneL, laneR, n);
        else
        {
            if (_context is { } context) d.Plugin!.SetMusicalContext(in context);
            // A plug-in that refuses the block leaves silence rather than stopping the audio.
            try { d.Plugin!.ProcessStereo(laneL.AsSpan(0, n), laneR.AsSpan(0, n), n, silentInput: instrumentOnly); }
            catch (InvalidOperationException) { Array.Clear(laneL, 0, n); Array.Clear(laneR, 0, n); }
            d.Clock += n;
        }
        Interlocked.Add(ref d.Ticks, Stopwatch.GetTimestamp() - started);
    }

    /// <summary>A free voice; with all in use, the one that has played longest gives way (its tail is the least missed).</summary>
    private Voice Take()
    {
        for (int i = 0; i < _voices.Length; i++)
            if (!_voices[i].Active)
            {
                if (i >= _voiceTop) _voiceTop = i + 1;
                return _voices[i];
            }
        var oldest = _voices[0];
        foreach (var v in _voices) if (v.Position > oldest.Position) oldest = v;
        Stolen++;
        return oldest;
    }

    /// <summary>A lane's place in an arrangement by its id (usually where it was), or -1.</summary>
    private static int LaneIndex(LivePrepared p, string id, int usual)
    {
        if (usual < p.Lanes.Length && p.Lanes[usual].Id == id) return usual;
        for (int i = 0; i < p.Lanes.Length; i++) if (p.Lanes[i].Id == id) return i;
        return -1;
    }

    /// <summary>The heard frame for a transport frame: <paramref name="maxLatency"/> behind it, and inside the loop just after it wrapped.</summary>
    internal static long HeardFor(long position, int maxLatency, long[]? loop)
    {
        long heard = position - maxLatency;
        if (loop is [var start, var end] && end > start && position >= start && position < end && heard < start)
            heard = Math.Max(start, end - (start - heard));
        return heard;
    }

    private static int FirstHit(LiveHitState[] hits, long frame)
    {
        int lo = 0, hi = hits.Length;
        while (lo < hi) { int mid = (lo + hi) / 2; if (hits[mid].Frame < frame) lo = mid + 1; else hi = mid; }
        return lo;
    }

    private static int FirstParam(LiveParamState[] values, long frame)
    {
        int lo = 0, hi = values.Length;
        while (lo < hi) { int mid = (lo + hi) / 2; if (values[mid].At < frame) lo = mid + 1; else hi = mid; }
        return lo;
    }

    private static int FirstClick((long Frame, bool Downbeat)[] clicks, long frame)
    {
        int lo = 0, hi = clicks.Length;
        while (lo < hi) { int mid = (lo + hi) / 2; if (clicks[mid].Frame < frame) lo = mid + 1; else hi = mid; }
        return lo;
    }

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
