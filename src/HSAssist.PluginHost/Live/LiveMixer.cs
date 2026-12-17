using System.Diagnostics;
using NAudio.Vst3;
using NAudio.Wave;

namespace HSAssist.PluginHost.Live;

/// <summary>One device of a lane's live chain (a plug-in, or a built-in), with its own buffers (made off the audio thread).</summary>
internal sealed class LiveChainDevice
{
    public required string Id { get; init; }
    public Vst3Plugin? Plugin { get; init; }
    /// <summary>A built-in device (Utility, Limiter) instead of a plug-in.</summary>
    public NativeProcessor? Native { get; init; }
    public required bool Bypass { get; init; }
    public int Latency => Bypass ? 0 : Native?.Latency ?? (int)Math.Max(0, Plugin!.LatencySamples);
    public int InChannels => Plugin is null ? 2 : Math.Max(1, Plugin.InputChannelCount);
    public int OutChannels => Plugin is null ? 2 : Math.Max(1, Plugin.OutputChannelCount);
    public float[] In = [];
    public float[] Out = [];
    /// <summary>Stopwatch ticks spent in this device's process() since the last read.</summary>
    public long Ticks;
    /// <summary>The instrument's own sample clock (NAudio schedules notes on it).</summary>
    public long Clock;

    public void Allocate(int chunk)
    {
        In = new float[chunk * InChannels];
        Out = new float[chunk * OutChannels];
    }
}

/// <summary>A lane on the audio thread: its chain, its buffers and the delay that lines it up with the slowest lane.</summary>
internal sealed class LiveLaneState
{
    public required string Id { get; init; }
    public required LiveChainDevice[] Devices { get; init; }
    public LiveChainDevice? Instrument { get; init; }
    public int Note { get; init; }
    public int NoteFrames { get; init; }
    public float[] L = [], R = [];
    /// <summary>The lane's group (index in <see cref="LivePrepared.Groups"/>), or -1.</summary>
    public int Group = -1;
    /// <summary>The level after the chain: the latest hit's (osu! volume), glided to over 2 ms.</summary>
    public float PostGain = 1, PostTarget = 1;
    /// <summary>An instrument lane's pan (left and right gains, from its latest note), applied after its chain.</summary>
    public float PanL = 1, PanR = 1;
    /// <summary>The lane's loudest sample since the status last read it (its meter), linear.</summary>
    public float Meter;
    /// <summary>For the instrument: the clock at which each pitch's latest note ends (so Stop can end it).</summary>
    public readonly long[] NoteEnds = new long[128];
    /// <summary>Delay line (stereo, interleaved) of <see cref="Delay"/> frames.</summary>
    public float[] DelayLine = [];
    public int Delay;
    public int DelayAt;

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
    public float[] DelayLine = [];
    public int Delay;
    public int DelayAt;
    public int Latency => Devices.Sum(d => d.Latency);
}

/// <summary>A hit ready for the audio thread: frame, lane, data and how it plays, and the automated parameters it sets.</summary>
internal sealed record LiveHitState(long Frame, int Lane, float[][]? Data, int Start, int End, float Left, float Right, double Step, float Velocity,
                                    (Vst3Plugin Plugin, uint Id, double Value)[] Parameters, int Note = -1, int NoteFrames = 0, float PostGain = 1,
                                    (NativeProcessor Device, uint Id, double Value)[]? Native = null);

/// <summary>Everything one play needs, prepared on the UI thread and handed to the audio thread whole.</summary>
internal sealed class LivePrepared
{
    public required int Rate { get; init; }
    public float[][]? Song { get; init; }
    public (string Name, float[][] Data)[] Stems { get; init; } = [];
    /// <summary>The song's and each stem's loudest sample (at its level) since the status last read them.</summary>
    public float SongMeter;
    public float[]? StemMeters;
    public LiveLaneState[] Lanes { get; init; } = [];
    public LiveGroupState[] Groups { get; init; } = [];
    /// <summary>Main: the devices on every lane and group summed (the pattern), then its level; its meter is the sum's.</summary>
    public LiveGroupState? Main { get; init; }
    public LiveHitState[] Hits { get; init; } = [];
    public (long Frame, bool Downbeat)[] Clicks { get; init; } = [];
    public long SongFrames => Song?[0].Length ?? (long)(SongSeconds * Rate);
    public double SongSeconds { get; init; }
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
        public bool Direct, Active;

        public void Set(float[][] data, int start, int end, float left, float right, double step, int lane, int delay, bool direct)
        {
            Data = data; Start = start; End = end; Left = left; Right = right; Step = step; Lane = lane; Delay = delay;
            Direct = direct; Position = 0; Active = true;
        }

        public void CopyFrom(Voice v) => Set(v.Data, v.Start, v.End, v.Left, v.Right, v.Step, v.Lane, v.Delay, v.Direct);
    }

    private sealed record Gains(float Master, float Song, float Pattern, float[] Stems, float[] Lanes, bool[] Muted, long[]? Loop, bool Metronome)
    {
        /// <summary>Each group's level (its box), by the prepared groups.</summary>
        public float[] Groups = [];
        /// <summary>The song's and each stem's pan as left and right gains (1, 1: centre).</summary>
        public float SongL = 1, SongR = 1;
        public float[] StemL = [], StemR = [];
    }

    private static (float L, float R) Balance(double pan) => ((float)Math.Min(1, 1 - Math.Clamp(pan, -1, 1)), (float)Math.Min(1, 1 + Math.Clamp(pan, -1, 1)));

    private readonly Voice[] _voices = Enumerable.Range(0, MaxVoices).Select(_ => new Voice()).ToArray();
    private readonly float[] _patL = new float[Chunk], _patR = new float[Chunk], _busL = new float[Chunk], _busR = new float[Chunk], _directL = new float[Chunk], _directR = new float[Chunk];
    private readonly float[][] _clickHigh, _clickLow;
    private volatile LivePrepared? _prepared;
    private volatile Gains _gains;
    private volatile bool _playing, _stopVoices;
    private long _position;          // transport frame (before plug-in latency)
    private int _hitCursor, _clickCursor, _paramCursor;
    /// <summary>
    /// How far ahead of a hit its plug-in parameter values are sent: plug-ins glide to a new value
    /// (Serum over about half a second), so a value sent with the note is only part way when it sounds.
    /// </summary>
    public const double ParameterLead = 0.3;
    private volatile bool _seek;
    private long _seekTo;
    private float _limit = 1;
    private volatile Voice[]? _pendingPreview;
    private volatile Tuple<string, int[], float, double>? _pendingNotes;

    /// <summary>Notes on a lane's instrument at the next block, for a time (heard stopped or over playback).</summary>
    public void PreviewNotes(string lane, int[] pitches, float velocity, double seconds) =>
        _pendingNotes = Tuple.Create(lane, pitches, velocity, seconds);
    private long _cpuTicks, _cpuFrames;
    private double _peakCpu;

    public LiveMixer(int rate)
    {
        Rate = rate;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
        _clickHigh = Click(rate, 1760);
        _clickLow = Click(rate, 1320);
        _gains = new Gains(1, 1, 1, [], [], [], null, false);
    }

    public int Rate { get; }
    public WaveFormat WaveFormat { get; }
    public bool Playing => _playing;
    public LivePrepared? Prepared => _prepared;
    public bool Previewing => _voices.Any(v => v.Active && v.Direct && v.Lane == -2);

    /// <summary>The transport position, seconds (plug-in latency taken off, so it is what is heard minus the output's own latency).</summary>
    public double Position(int outputLatency)
    {
        var p = _prepared;
        long frame = Interlocked.Read(ref _position) - (p?.MaxLatency ?? 0) - outputLatency;
        return Math.Max(0, frame) / (double)Rate;
    }

    /// <summary>The share of the buffer's time the callbacks took since the last call, and the worst so far.</summary>
    public (double Cpu, double Peak) TakeCpu()
    {
        long ticks = Interlocked.Exchange(ref _cpuTicks, 0), frames = Interlocked.Exchange(ref _cpuFrames, 0);
        double cpu = frames == 0 ? 0 : ticks / (double)Stopwatch.Frequency / (frames / (double)Rate) * 100;
        return (cpu, _peakCpu);
    }

    /// <summary>A new arrangement; keeps the transport where it is (an edit while playing).</summary>
    public void Load(LivePrepared prepared)
    {
        _prepared = prepared;
        Seek(Interlocked.Read(ref _position) / (double)Rate);
    }

    public void SetMix(HSAssist.Plugins.LiveMix mix)
    {
        var p = _prepared;
        var lanes = p?.Lanes ?? [];
        _gains = new Gains((float)mix.Master, (float)mix.Song, (float)mix.Pattern,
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
        };
    }

    public void Play(double from)
    {
        Seek(from);
        _stopVoices = true;
        _playing = true;
    }

    public void Stop()
    {
        _playing = false;
        _stopVoices = true;
    }

    private void Seek(double seconds)
    {
        _seekTo = (long)(Math.Max(0, seconds) * Rate);
        _seek = true;
    }

    /// <summary>A sample once; <paramref name="over"/>: on top of what plays (a recorded tap), else playback stops for it.</summary>
    public void Preview(float[][] data, int start, int end, float gain, bool over = false)
    {
        if (!over)
        {
            _playing = false;
            _stopVoices = true;
        }
        _pendingPreview = [new Voice { Data = data, Start = start, End = end, Left = gain, Right = gain, Step = 1, Lane = over ? -3 : -2, Direct = true, Active = true }];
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
        long started = Stopwatch.GetTimestamp();
        int frames = buffer.Length / 2;
        double period = frames / (double)Rate;
        if (CountDropouts && _playing && _lastRead != 0)
        {
            double gap = (started - _lastRead) / (double)Stopwatch.Frequency;
            if (gap > period * 1.8 + 0.003) { Late++; if (gap * 1000 > MaxGapMs) MaxGapMs = gap * 1000; }
        }
        _lastRead = started;
        buffer.Clear();
        for (int at = 0; at < frames; at += Chunk)
            Mix(buffer.Slice(at * 2, Math.Min(Chunk, frames - at) * 2), Math.Min(Chunk, frames - at));
        long spent = Stopwatch.GetTimestamp() - started;
        Interlocked.Add(ref _cpuTicks, spent);
        Interlocked.Add(ref _cpuFrames, frames);
        double cpu = spent / (double)Stopwatch.Frequency / (frames / (double)Rate) * 100;
        if (cpu > _peakCpu) _peakCpu = cpu;
        if (CountDropouts && _playing && cpu > 100) Overrun++;
        return buffer.Length;
    }

    private void Mix(Span<float> output, int n)
    {
        var p = _prepared;
        var g = _gains;
        Array.Clear(_patL, 0, n); Array.Clear(_patR, 0, n); Array.Clear(_busL, 0, n); Array.Clear(_busR, 0, n); Array.Clear(_directL, 0, n); Array.Clear(_directR, 0, n);
        if (_stopVoices)
        {
            foreach (var v in _voices) v.Active = false;
            _stopVoices = false;
            // Notes still held (a long MIDI note) end now rather than at their scheduled off.
            if (p is not null)
                foreach (var lane in p.Lanes)
                    if (lane.Instrument is { } instrument)
                        for (int note = 0; note < 128; note++)
                            if (lane.NoteEnds[note] > instrument.Clock) { instrument.Plugin!.ScheduleNoteOff(instrument.Clock, note, 0f, 0); lane.NoteEnds[note] = 0; }
        }
        if (_pendingPreview is { } preview) { _pendingPreview = null; foreach (var v in preview) Take()?.CopyFrom(v); }
        if (_pendingNotes is { } asked && p is not null)
        {
            _pendingNotes = null;
            foreach (var lane in p.Lanes)
                if (lane.Id == asked.Item1 && lane.Instrument is { Bypass: false } instrument)
                {
                    long on = instrument.Clock, off = on + (long)(Math.Clamp(asked.Item4, 0.05, 4) * Rate);
                    lane.PanL = lane.PanR = 1;
                    if (!_playing) lane.PostTarget = 1;
                    foreach (int note in asked.Item2.Where(n => n is >= 0 and < 128).Distinct())
                    {
                        instrument.Plugin!.ScheduleNoteOn(on, note, Math.Clamp(asked.Item3, 0.01f, 1f), 0);
                        instrument.Plugin.ScheduleNoteOff(off, note, 0f, 0);
                        lane.NoteEnds[note] = Math.Max(lane.NoteEnds[note], off);
                    }
                }
        }
        if (p is null) { Finish(output, n, g); return; }
        foreach (var lane in p.Lanes) { Array.Clear(lane.L, 0, n); Array.Clear(lane.R, 0, n); }
        foreach (var group in p.Groups) if (group.Bus) { Array.Clear(group.L, 0, n); Array.Clear(group.R, 0, n); }

        if (_seek)
        {
            _seek = false;
            Interlocked.Exchange(ref _position, _seekTo);
            _hitCursor = FirstHit(p.Hits, _seekTo);
            _paramCursor = _hitCursor;
            _clickCursor = FirstClick(p.Clicks, _seekTo - p.MaxLatency);
        }

        if (_playing)
        {
            long position = _position;
            for (int i = 0; i < n; i++)
            {
                if (g.Loop is [var loopStart, var loopEnd] && position >= loopEnd)
                {
                    position = loopStart;
                    _hitCursor = FirstHit(p.Hits, position);
                    _paramCursor = _hitCursor;
                    _clickCursor = FirstClick(p.Clicks, position - p.MaxLatency);
                }
                var hits = p.Hits;
                // Plug-in parameter values go out ahead of their hits (not past the loop's end).
                long lead = position + (long)(ParameterLead * Rate);
                if (g.Loop is [_, var le]) lead = Math.Min(lead, le - 1);
                while (_paramCursor < hits.Length && hits[_paramCursor].Frame <= lead)
                {
                    var h = hits[_paramCursor++];
                    if (h.Frame < position - Rate / 20) continue;
                    foreach (var (plugin, id, value) in h.Parameters) plugin.QueueProcessorParameter(id, value);
                }
                if (_paramCursor < _hitCursor) _paramCursor = _hitCursor;
                while (_hitCursor < hits.Length && hits[_hitCursor].Frame <= position)
                {
                    var h = hits[_hitCursor++];
                    if (h.Frame < position - Rate / 20) continue;                    // long past (a jump)
                    if (g.Loop is [var s0, var e0] && (h.Frame < s0 || h.Frame >= e0)) continue;
                    if (h.Lane < g.Muted.Length && g.Muted[h.Lane]) continue;
                    Trigger(p, h, i);
                }
                // Song, stems and click are delayed by the slowest chain's latency, to meet the lanes.
                long heard = position - p.MaxLatency;
                var clicks = p.Clicks;
                while (_clickCursor < clicks.Length && clicks[_clickCursor].Frame <= heard)
                {
                    var c = clicks[_clickCursor++];
                    if (g.Metronome && c.Frame >= heard - Rate / 20 && Take() is { } v)
                        v.Set(c.Downbeat ? _clickHigh : _clickLow, 0, _clickHigh[0].Length, 0.35f, 0.35f, 1, -1, i, direct: true);
                }
                if (heard >= 0)
                {
                    if (p.Song is { } song && heard < song[0].Length)
                    {
                        float l = song[0][heard] * g.Song * g.SongL, r = song[1][heard] * g.Song * g.SongR;
                        _busL[i] += l; _busR[i] += r;
                        float level = Math.Max(Math.Abs(l), Math.Abs(r));
                        if (level > p.SongMeter) p.SongMeter = level;
                    }
                    var stemMeters = p.StemMeters ??= new float[p.Stems.Length];
                    for (int s = 0; s < p.Stems.Length; s++)
                    {
                        float gain = s < g.Stems.Length ? g.Stems[s] : 0;
                        var stem = p.Stems[s].Data;
                        if (gain > 0 && heard < stem[0].Length)
                        {
                            float l = stem[0][heard] * gain * (s < g.StemL.Length ? g.StemL[s] : 1), r = stem[1][heard] * gain * (s < g.StemR.Length ? g.StemR[s] : 1);
                            _busL[i] += l; _busR[i] += r;
                            float level = Math.Max(Math.Abs(l), Math.Abs(r));
                            if (level > stemMeters[s]) stemMeters[s] = level;
                        }
                    }
                }
                position++;
                if (g.Loop is null && heard > p.SongFrames + 2L * Rate) { _playing = false; break; }
            }
            Interlocked.Exchange(ref _position, position);
        }

        RenderVoices(p, n);

        // Each lane through its chain, at its level, delayed to the slowest lane.
        for (int l = 0; l < p.Lanes.Length; l++)
        {
            var lane = p.Lanes[l];
            if (lane.Instrument is { Bypass: false } instrument) RunDevice(instrument, lane.L, lane.R, n, instrumentOnly: true);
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
            float meter = lane.Meter;
            for (int i = 0; i < n; i++)
            {
                lane.PostGain += Math.Clamp(lane.PostTarget - lane.PostGain, -glide, glide);
                float left = lane.L[i] * gain * lane.PostGain * lane.PanL, right = lane.R[i] * gain * lane.PostGain * lane.PanR;
                if (lane.Delay > 0)
                {
                    int at = lane.DelayAt * 2;
                    float dl = lane.DelayLine[at], dr = lane.DelayLine[at + 1];
                    lane.DelayLine[at] = left; lane.DelayLine[at + 1] = right;
                    lane.DelayAt = (lane.DelayAt + 1) % lane.Delay;
                    left = dl; right = dr;
                }
                toL[i] += left; toR[i] += right;
                float level = Math.Max(Math.Abs(left), Math.Abs(right));
                if (level > meter) meter = level;
                if (group is { Bus: false } plain && level > plain.Meter) plain.Meter = level;      // a group without devices shows its loudest lane
            }
            lane.Meter = meter;
        }
        // Group buses, after every lane: the devices on the sum, then the group's level and Main's, delayed to meet the slowest path.
        for (int b = 0; b < p.Groups.Length; b++)
        {
            var group = p.Groups[b];
            if (!group.Bus) continue;
            foreach (var device in group.Devices)
                if (!device.Bypass) RunDevice(device, group.L, group.R, n, instrumentOnly: false);
            float gain = b < g.Groups.Length ? g.Groups[b] : 1;
            float meter = group.Meter;
            for (int i = 0; i < n; i++)
            {
                float left = group.L[i] * gain, right = group.R[i] * gain;
                if (group.Delay > 0)
                {
                    int at = group.DelayAt * 2;
                    float dl = group.DelayLine[at], dr = group.DelayLine[at + 1];
                    group.DelayLine[at] = left; group.DelayLine[at + 1] = right;
                    group.DelayAt = (group.DelayAt + 1) % group.Delay;
                    left = dl; right = dr;
                }
                _patL[i] += left; _patR[i] += right;
                float level = Math.Max(Math.Abs(left), Math.Abs(right));
                if (level > meter) meter = level;
            }
            group.Meter = meter;
        }
        // Main, as in a DAW: its devices on everything summed, then its level (the pattern bus), into the mix.
        if (p.Main is { } main)
            foreach (var device in main.Devices)
                if (!device.Bypass) RunDevice(device, _patL, _patR, n, instrumentOnly: false);
        float mainMeter = p.Main?.Meter ?? 0;
        for (int i = 0; i < n; i++)
        {
            float left = _patL[i] * g.Pattern, right = _patR[i] * g.Pattern;
            _busL[i] += left; _busR[i] += right;
            float level = Math.Max(Math.Abs(left), Math.Abs(right));
            if (level > mainMeter) mainMeter = level;
        }
        if (p.Main is { } m) m.Meter = mainMeter;
        Finish(output, n, g);
    }

    private void Finish(Span<float> output, int n, Gains g)
    {
        const float threshold = 0.891f;            // -1 dBFS
        float release = 1f / (0.08f * Rate);
        for (int i = 0; i < n; i++)
        {
            float peak = Math.Max(Math.Abs(_busL[i]), Math.Abs(_busR[i]));
            float want = peak > threshold ? threshold / peak : 1;
            _limit = want < _limit ? want : Math.Min(want, _limit + release);
            output[2 * i] = (_busL[i] * _limit + _directL[i]) * g.Master;
            output[2 * i + 1] = (_busR[i] * _limit + _directR[i]) * g.Master;
        }
    }

    private void Trigger(LivePrepared p, LiveHitState h, int offset)
    {
        foreach (var (plugin, id, value) in h.Parameters) plugin.QueueProcessorParameter(id, value);
        if (h.Native is { } native) foreach (var (device, id, value) in native) device.Set(id, value);
        var lane = p.Lanes[h.Lane];
        lane.PostTarget = h.PostGain;
        if (lane.Instrument is { Bypass: false } instrument)
        {
            int note = h.Note >= 0 ? h.Note : lane.Note, frames = h.NoteFrames > 0 ? h.NoteFrames : lane.NoteFrames;
            if (h.Note >= 0) { lane.PanL = h.Left; lane.PanR = h.Right; }      // a MIDI track's note carries its pan
            long on = instrument.Clock + offset, off = on + frames;
            instrument.Plugin!.ScheduleNoteOn(on, note, Math.Clamp(h.Velocity, 0.01f, 1f), 0);
            instrument.Plugin.ScheduleNoteOff(off, note, 0f, 0);
            lane.NoteEnds[note] = Math.Max(lane.NoteEnds[note], off);
            return;
        }
        if (h.Data is not null && Take() is { } v) v.Set(h.Data, h.Start, h.End, h.Left, h.Right, h.Step, h.Lane, offset, direct: false);
    }

    private void RenderVoices(LivePrepared p, int n)
    {
        foreach (var v in _voices)
        {
            if (!v.Active) continue;
            int i = Math.Min(n, v.Delay);
            v.Delay -= i;
            float[] targetL = v.Direct || v.Lane < 0 || v.Lane >= p.Lanes.Length ? _directL : p.Lanes[v.Lane].L;
            float[] targetR = v.Direct || v.Lane < 0 || v.Lane >= p.Lanes.Length ? _directR : p.Lanes[v.Lane].R;
            var l = v.Data[0]; var r = v.Data[1];
            int last = Math.Min(v.End, l.Length) - 1;
            for (; i < n; i++)
            {
                double at = v.Start + v.Position;
                int index = (int)at;
                if (index >= last) { v.Active = false; break; }
                float frac = (float)(at - index);
                targetL[i] += (l[index] + (l[index + 1] - l[index]) * frac) * v.Left;
                targetR[i] += (r[index] + (r[index + 1] - r[index]) * frac) * v.Right;
                v.Position += v.Step;
            }
        }
    }

    /// <summary>Runs one device over the lane's chunk, in place (an instrument replaces the lane's sound with its own).</summary>
    private static void RunDevice(LiveChainDevice d, float[] laneL, float[] laneR, int n, bool instrumentOnly)
    {
        long started = Stopwatch.GetTimestamp();
        if (d.Native is { } native)
        {
            native.Process(laneL, laneR, n);
            d.Ticks += Stopwatch.GetTimestamp() - started;
            return;
        }
        int inCh = d.InChannels, outCh = d.OutChannels;
        if (instrumentOnly) Array.Clear(d.In, 0, n * inCh);
        else
            for (int i = 0; i < n; i++)
            {
                d.In[i * inCh] = laneL[i];
                if (inCh > 1) d.In[i * inCh + 1] = laneR[i];
            }
        try
        {
            d.Plugin!.Process(d.In.AsSpan(0, n * inCh), d.Out.AsSpan(0, n * outCh), n);
        }
        catch (InvalidOperationException)
        {
            Array.Clear(d.Out, 0, n * outCh);      // the plug-in refused this block: silence it rather than stop the audio
        }
        d.Clock += n;
        for (int i = 0; i < n; i++)
        {
            laneL[i] = d.Out[i * outCh];
            laneR[i] = d.Out[i * outCh + Math.Min(1, outCh - 1)];
        }
        d.Ticks += Stopwatch.GetTimestamp() - started;
    }

    private Voice? Take()
    {
        foreach (var v in _voices) if (!v.Active) return v;
        return null;       // pool full: the hit is dropped rather than allocate on the audio thread
    }

    private static int FirstHit(LiveHitState[] hits, long frame)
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
