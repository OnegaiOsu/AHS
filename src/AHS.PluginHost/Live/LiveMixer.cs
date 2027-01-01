using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using AHS.Core.Effects;
using NAudio.Vst3;
using NAudio.Wave;

namespace AHS.PluginHost.Live;

/// <summary>One device of a lane's live chain: a plug-in, or a built-in.</summary>
internal sealed class LiveChainDevice
{
    public required string Id { get; init; }
    public Vst3Plugin? Plugin { get; init; }
    /// <summary>The plug-in's number in the process's record.</summary>
    public int Number { get; init; } = -1;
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
    /// <summary>Blocks it still gets for the values it was given while it is not being run (<see cref="HostOptions.TakeBlocks"/>).</summary>
    public int Owed;
    /// <summary>How long it has been silent with nothing to do while stopped (shared with a re-wrapped device, as the clock).</summary>
    public DeviceRest Rest { get; init; } = new();
}

/// <summary>
/// A plug-in rests while nothing goes into it and its tail has died away: synths and effects calculate their silence at full
/// cost otherwise. Anything that arrives (a note, a sound, a parameter, a new arrangement, Play, another place in the song) runs
/// it again with that very block. Audio thread only.
/// </summary>
internal sealed class DeviceRest
{
    /// <summary>Under -100 dB is silence.</summary>
    private const float Silence = 1e-5f;
    private long _quiet;

    /// <summary>How long it must have been silent, frames: longer than its reported tail (an echo may still come), 5 to 30 s; 10 s for "endless".</summary>
    public long After { get; init; } = long.MaxValue;

    public static long AfterFor(uint tailSamples, int latency, int rate) =>
        tailSamples == uint.MaxValue ? 10L * rate : Math.Clamp((long)tailSamples + latency, 5L * rate, 30L * rate);

    /// <summary>Whether the block can be left out; <paramref name="busy"/>: something is going on, so the wait starts again.</summary>
    public bool Skip(bool busy)
    {
        _playing = false;
        if (busy) _quiet = 0;
        return !busy && _quiet >= After;
    }

    private bool _playing;

    /// <summary>As <see cref="Skip"/> while the song plays: silent before it did says nothing, and an echo cut off would be heard, so it waits for <see cref="Longest"/> at least.</summary>
    public bool SkipPlaying(bool busy, uint tailSamples, int rate)
    {
        if (busy || !_playing) _quiet = 0;
        _playing = true;
        return !busy && _quiet >= Math.Max(After, Math.Max((long)Longest * rate, tailSamples));
    }

    /// <summary>After a block that ran while nothing was going on: what came out.</summary>
    public void Ran(ReadOnlySpan<float> left, ReadOnlySpan<float> right) => _quiet = IsSilent(left) && IsSilent(right) ? _quiet + left.Length : 0;

    public void Wake() => _quiet = 0;

    /// <summary>The longest wait, seconds. A plug-in that never goes quiet (noise, a feedback without end, a pattern of its own) is told of the stop after this long.</summary>
    internal const int Longest = 30;
    // What it was told last, and since when (frames) it has had nothing to do and made no sound, and has been told that the song goes on after Stop.
    private bool _plays;
    private long _silent, _late;

    /// <summary>
    /// Whether the next block tells it that the song plays. Of a stop it hears only once it has gone quiet: some plug-ins cut their echo
    /// off with it. <paramref name="queued"/>: a note or a value waits for it; <paramref name="sound"/>: something goes into it.
    /// </summary>
    public bool Plays(bool playing, bool queued, bool sound, int rate)
    {
        if (playing) (_plays, _silent, _late) = (true, 0, 0);
        else if (_plays)
        {
            if (queued || sound) _silent = 0;
            if (queued) _late = 0;
            _plays = _silent < After && _late < (long)Longest * rate;
        }
        return _plays;
    }

    /// <summary>After a block with the song stopped: what came out.</summary>
    public void Sounded(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        if (!_plays) return;
        _late += left.Length;
        _silent = IsSilent(left) && IsSilent(right) ? _silent + left.Length : 0;
    }

    /// <summary>It is switched off, or nobody listens: it can be told at once.</summary>
    public void Tell(bool playing) => (_plays, _silent, _late) = (playing, 0, 0);

    /// <summary>It still has to hear of the stop before it rests.</summary>
    public bool Late => _plays;

    public static bool IsSilent(ReadOnlySpan<float> samples)
    {
        ref float first = ref MemoryMarshal.GetReference(samples);
        var (most, least) = (new Vector<float>(Silence), new Vector<float>(-Silence));
        int i = 0;
        for (; i <= samples.Length - Vector<float>.Count; i += Vector<float>.Count)
            if (Vector.LoadUnsafe(ref first, (nuint)i) is var x && (Vector.GreaterThanAny(x, most) || Vector.LessThanAny(x, least))) return false;
        for (; i < samples.Length; i++) if (samples[i] is > Silence or < -Silence) return false;
        return true;
    }
}

/// <summary>The mixer's sums over a chunk, several samples at once, each worked out as it is alone: the same to the last bit.</summary>
internal static class MixMath
{
    public static bool IsEmpty(ReadOnlySpan<float> sound) => !sound.ContainsAnyExcept(0f);

    /// <summary>A sound at a level, added to what is there.</summary>
    public static void Add(ReadOnlySpan<float> sound, float gain, Span<float> to)
    {
        to = to[..sound.Length];
        ref float a = ref MemoryMarshal.GetReference(sound), b = ref MemoryMarshal.GetReference(to);
        var gains = new Vector<float>(gain);
        int i = 0;
        for (; i <= sound.Length - Vector<float>.Count; i += Vector<float>.Count)
            (Vector.LoadUnsafe(ref b, (nuint)i) + Vector.LoadUnsafe(ref a, (nuint)i) * gains).StoreUnsafe(ref b, (nuint)i);
        for (; i < sound.Length; i++) to[i] += sound[i] * gain;
    }

    /// <summary>The same at two levels, one on the other, and how loud the loudest of it is.</summary>
    public static float Add(ReadOnlySpan<float> sound, float gain, float pan, Span<float> to)
    {
        to = to[..sound.Length];
        ref float a = ref MemoryMarshal.GetReference(sound), b = ref MemoryMarshal.GetReference(to);
        Vector<float> gains = new(gain), pans = new(pan), most = Vector<float>.Zero;
        float loudest = 0;
        int i = 0;
        for (; i <= sound.Length - Vector<float>.Count; i += Vector<float>.Count)
        {
            var x = Vector.LoadUnsafe(ref a, (nuint)i) * gains * pans;
            (Vector.LoadUnsafe(ref b, (nuint)i) + x).StoreUnsafe(ref b, (nuint)i);
            var level = Vector.Abs(x);
            // What is no number is not louder.
            most = Vector.ConditionalSelect(Vector.GreaterThan(level, most), level, most);
        }
        for (int k = 0; k < Vector<float>.Count; k++) if (most[k] > loudest) loudest = most[k];
        for (; i < sound.Length; i++)
        {
            float x = sound[i] * gain * pan;
            to[i] += x;
            if (Math.Abs(x) > loudest) loudest = Math.Abs(x);
        }
        return loudest;
    }

    /// <summary>A sound at three levels, one on the other, in place.</summary>
    public static void Scale(Span<float> sound, float gain, float post, float pan)
    {
        ref float a = ref MemoryMarshal.GetReference(sound);
        Vector<float> gains = new(gain), posts = new(post), pans = new(pan);
        int i = 0;
        for (; i <= sound.Length - Vector<float>.Count; i += Vector<float>.Count)
            (Vector.LoadUnsafe(ref a, (nuint)i) * gains * posts * pans).StoreUnsafe(ref a, (nuint)i);
        for (; i < sound.Length; i++) sound[i] = sound[i] * gain * post * pan;
    }
}

/// <summary>
/// What a lane or group carries from one arrangement to the next (an edit while playing): its level and pan, those of the hits still
/// to come out of its chain, and its delay line with what is in it. The new arrangement's lane shares the old one's (the audio thread moves one,
/// then the other, never both at once), so an edit does not click, jump in level or cut a tail in the delay.
/// </summary>
internal sealed class LaneCarry
{
    /// <summary>The level and pan after the chain now.</summary>
    public float PostGain = 1, PanL = 1, PanR = 1;
    public float[] DelayLine = [];
    public int DelayAt;
    /// <summary>For how many frames nothing has gone into a lane's delay line.</summary>
    public long Empty;
    public MuteLog Mutes { get; private init; } = new();
    /// <summary>The chain's latency the levels to come count with, frames.</summary>
    private int _behind;

    /// <summary>A hit's level and pan, and the mix's frame its sound comes out of the chain at.</summary>
    private readonly record struct Level(long At, float Gain, float L, float R);
    /// <summary>In order, the first <see cref="_count"/> of them. With more hits than this in the chain's latency the last ones give way.</summary>
    private readonly Level[] _levels = new Level[512];
    private int _count;

    /// <summary>The chain's latency now: what is still in it comes out by so much later or earlier.</summary>
    public void Behind(int frames)
    {
        for (int i = 0; i < _count && frames != _behind; i++) _levels[i] = _levels[i] with { At = _levels[i].At + frames - _behind };
        _behind = frames;
    }

    /// <summary>Forgets the levels from a frame on: the hits they are for have not begun.</summary>
    public void Forget(long from) { while (_count > 0 && _levels[_count - 1].At >= from) _count--; }

    /// <summary>A level and pan from a frame on (a gain below 0: the one there is by then). Of two at one frame the last counts.</summary>
    public void Put(long at, float gain, float l, float r)
    {
        int i = _count;
        while (i > 0 && _levels[i - 1].At > at) i--;
        if (gain < 0) gain = i > 0 ? _levels[i - 1].Gain : PostGain;
        if (i > 0 && _levels[i - 1].At == at) i--;
        else if (_count == _levels.Length) i = Math.Min(i, _count - 1);
        else { Array.Copy(_levels, i, _levels, i + 1, _count - i); _count++; }
        _levels[i] = new(at, gain, l, r);
    }

    /// <summary>
    /// The level and pan at a frame. Over the last <paramref name="glide"/> frames before a hit they go to the hit's own and are there with
    /// its first sample: what rings from the one before does not click, and the start is not softened. Gives the frame they move at next.
    /// </summary>
    public long Move(long frame, int glide)
    {
        int past = 0;
        while (past < _count && _levels[past].At <= frame) past++;
        if (past > 0)
        {
            (_, PostGain, PanL, PanR) = _levels[past - 1];
            Array.Copy(_levels, past, _levels, 0, _count -= past);
        }
        if (_count == 0) return long.MaxValue;
        var next = _levels[0];
        long left = next.At - frame;
        if (left > glide) return next.At - glide;
        if (past > 0) return frame + 1;                 // a first sample is at its own, however near the next hit is
        float step = 1f / (left + 1);
        PostGain += (next.Gain - PostGain) * step;
        PanL += (next.L - PanL) * step;
        PanR += (next.R - PanR) * step;
        return frame + 1;
    }

    /// <summary>The one it goes on from when the delay is another length now, with both lengths in frames.</summary>
    private (LaneCarry Carry, int Delay, int Now)? _from;

    /// <summary>A delay line of another length that goes on with what is in this one, once the audio thread takes it over.</summary>
    public LaneCarry Resized(int delay, int now) => new()
    {
        DelayLine = new float[Math.Max(1, now) * 2], _from = (this, delay, now),
        PostGain = PostGain, PanL = PanL, PanR = PanR, Mutes = Mutes,
    };

    /// <summary>
    /// On the audio thread, as the new arrangement starts: the levels and the sound still in the old line, the newest of it
    /// at the end of this one (a longer delay starts with a gap of the difference, a shorter one skips it).
    /// </summary>
    public void TakeOver()
    {
        if (_from is not var (old, delay, now)) return;
        _from = null;
        old.TakeOver();
        (PostGain, PanL, PanR, _behind, _count) = (old.PostGain, old.PanL, old.PanR, old._behind, old._count);
        Array.Copy(old._levels, _levels, _count);
        DelayAt = 0;
        for (int back = 1; back <= Math.Min(delay, now); back++)
        {
            int from = (old.DelayAt - back + delay) % delay * 2, to = (now - back) * 2;
            DelayLine[to] = old.DelayLine[from];
            DelayLine[to + 1] = old.DelayLine[from + 1];
        }
    }
}

/// <summary>
/// When a lane was muted, as far back as the song was last sent somewhere: a note that started before goes on sounding, and one
/// that was passed over is not heard afterwards. Audio thread.
/// </summary>
internal sealed class MuteLog
{
    // The frames it was switched at, in order. With more than this since the song was sent somewhere the oldest give way.
    private readonly long[] _switched = new long[32];
    private int _count;

    public bool Now { get; private set; }

    /// <summary>How the lane is from a frame on.</summary>
    public void Say(bool muted, long frame)
    {
        if (muted == Now) return;
        Now = muted;
        if (_count == _switched.Length) Array.Copy(_switched, 1, _switched, 0, --_count);
        _switched[_count++] = frame;
    }

    /// <summary>The song is sent somewhere: nothing from before is heard there.</summary>
    public void Forget() => _count = 0;

    public bool At(long frame)
    {
        bool muted = Now;
        for (int i = _count - 1; i >= 0 && frame < _switched[i]; i--) muted = !muted;
        return muted;
    }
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
    /// <summary>How loud osu! plays its kind of sound against a hitnormal, over the level its fader has.</summary>
    public float Level { get; init; } = 1;
    /// <summary>The lane's sound as one long file (a frozen MIDI track), played at the transport in place of an instrument.</summary>
    public float[][]? Source { get; init; }
    /// <summary>Whether what starts at a frame is not heard. A note goes on when its lane is muted under it, a file is silent at once.</summary>
    public bool MutedAt(long frame) => Source is null ? Carry.Mutes.At(frame) : Carry.Mutes.Now;
    /// <summary>The lane's loudest sample since the status last read it (its meter), linear.</summary>
    public float Meter;
    /// <summary>Delay line (stereo, interleaved) of <see cref="Delay"/> frames.</summary>
    public float[] DelayLine { get => Carry.DelayLine; set => Carry.DelayLine = value; }
    public int Delay;
    public int DelayAt { get => Carry.DelayAt; set => Carry.DelayAt = value; }

    public int Latency => (Instrument?.Latency ?? 0) + Devices.Sum(d => d.Latency);
    /// <summary><see cref="Latency"/> as the arrangement was loaded, for the audio thread.</summary>
    public int Behind;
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

/// <summary>A hit ready for the audio thread: frame, lane, data and how it plays.</summary>
internal sealed record LiveHitState(long Frame, int Lane, float[][]? Data, int Start, int End, float Left, float Right, double Step, float Velocity,
                                    int Note = -1, int NoteFrames = 0, float PostGain = 1, float PanL = 1, float PanR = 1, int FadeIn = 0, int FadeOut = 0);

internal sealed record LiveFillSource(float[][] Data, int Start = 0, int FadeIn = 0);

/// <summary>The hitnormals added where a moment has none (<see cref="AHS.Plugins.LiveFill"/>), ready for the audio thread.</summary>
internal sealed class LiveFillState
{
    public required LiveFillSource[] Sounds { get; init; }
    /// <summary>For each moment its sound.</summary>
    public required int[] Which { get; init; }
    /// <summary>The skin's: no quieter than osu!'s quietest line.</summary>
    public bool Skin { get; init; }
    public float Level { get; init; } = 1;
    public float UnderSynths { get; init; }
    /// <summary>By lane: it plays as the hitnormal, it is a synth.</summary>
    public required bool[] Normal { get; init; }
    public required bool[] Synth { get; init; }
    /// <summary>The moments in order, and for each the lanes that sound there and how loud.</summary>
    public required long[] Frames { get; init; }
    public required int[][] Lanes { get; init; }
    public required float[][] Levels { get; init; }

    public int First(long frame)
    {
        int at = Array.BinarySearch(Frames, frame);
        if (at < 0) return ~at;
        while (at > 0 && Frames[at - 1] == frame) at--;
        return at;
    }
}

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
    /// <summary>The automated parameters of the devices below.</summary>
    public LiveCurveState[] Curves { get; init; } = [];
    public LiveLaneState[] Lanes { get; init; } = [];
    public LiveGroupState[] Groups { get; init; } = [];
    /// <summary>Main: the devices on every lane and group summed (the pattern), then its level; its meter is the sum's.</summary>
    public LiveGroupState? Main { get; init; }
    public LiveHitState[] Hits { get; init; } = [];
    public LiveFillState? Fill { get; init; }
    /// <summary>What the lanes' sum is turned down to after Main: how loud osu! plays a hitnormal.</summary>
    public float Level { get; init; } = 1;
    public (long Frame, bool Downbeat)[] Clicks { get; init; } = [];
    public long SongFrames => Song?[0].Length ?? (long)(SongSeconds * Rate);
    public double SongSeconds { get; init; }
    /// <summary>The song's tempo for the plug-ins (null: they keep their default).</summary>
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
    /// <summary>As many more places in which voices that gave way fade out.</summary>
    private const int Places = 2 * MaxVoices;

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

        /// <summary>It ends <paramref name="after"/> frames from now, faded out over the last <paramref name="fade"/>.</summary>
        public void FadeAway(int after, int fade)
        {
            // Not begun yet.
            if (Delay > 0) { Active = false; return; }
            int end = Math.Min(End, Data[0].Length), over = Math.Max(1, (int)(fade * Step));
            double from = Start + Position + after * Step;
            // It ends by itself as soon, or fades out already.
            if (from + over + 1 >= end - FadeOut) return;
            (End, FadeOut) = ((int)Math.Ceiling(from) + over + 1, over);
        }
    }

    /// <summary>
    /// The end of what is left behind by a jump: the frames that were to come out next, faded out. It goes over the output while the
    /// limiter's look-ahead is still silent, so the new place is neither late nor touched. Audio thread.
    /// </summary>
    private sealed class Leaving(int frames)
    {
        private float[] _now = new float[2 * frames], _next = new float[2 * frames];
        private int _at = frames;

        public int Frames { get; } = frames;
        /// <summary>Where the frames to fade go, left and right in turn, before <see cref="Begin"/>.</summary>
        public Span<float> Next => _next;

        /// <summary>Starts with what <see cref="Next"/> has, and with what is still to come of the one before.</summary>
        public void Begin()
        {
            for (int i = 0; i < Frames; i++)
            {
                float gain = 1 - (i + 1f) / (Frames + 1);
                bool more = _at + i < Frames;
                for (int side = 0; side < 2; side++) _next[2 * i + side] = (_next[2 * i + side] + (more ? _now[2 * (_at + i) + side] : 0)) * gain;
            }
            (_now, _next, _at) = (_next, _now, 0);
        }

        public void Drop() => _at = Frames;

        public void AddTo(Span<float> output)
        {
            int n = Math.Min(Frames - _at, output.Length / 2);
            if (n <= 0) return;
            for (int i = 0; i < 2 * n; i++) output[i] += _now[2 * _at + i];
            _at += n;
        }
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
        /// <summary>Whether hitnormals are added where a moment has none.</summary>
        public bool Fill = true;
        /// <summary>How fast the song plays (1: as it is).</summary>
        public double Speed = 1;
    }

    /// <summary>
    /// The arrangement and the levels for exactly its lanes, swapped in together: levels made for the lanes of
    /// another arrangement (a lane moved, added or frozen while playing) muted or turned the wrong one.
    /// </summary>
    private sealed record Playing(LivePrepared? Prepared, Gains Gains);

    private readonly Voice[] _voices = Enumerable.Range(0, Places).Select(_ => new Voice()).ToArray();
    private readonly float[] _patL = new float[Chunk], _patR = new float[Chunk], _busL = new float[Chunk], _busR = new float[Chunk], _directL = new float[Chunk], _directR = new float[Chunk];
    private readonly float[][] _clickHigh, _clickLow;
    private volatile Playing _now;
    // The mix as it was last asked for, by names: every new arrangement gets its levels from it. Writers only (never the audio thread).
    private readonly object _writers = new();
    private AHS.Plugins.LiveMix? _mix;
    // Playing (odd) or stopped (even), and how often it changed: the audio thread stopping at the song's end must not
    // stop a Play that came while it was getting there.
    private int _transport;
    private int _stopVoices;
    private long _position;          // transport frame (before plug-in latency)
    /// <summary>The frame that is heard next if nothing jumps: the song, stems and click, and the lanes after their delay compensation.</summary>
    private long _heard;
    /// <summary>
    /// The transport's frame each frame of the mix was made at. What is heard is the one <see cref="LivePrepared.MaxLatency"/> before: so
    /// the song goes round a loop, and through a change of it, just when the lanes do, however short the loop is.
    /// </summary>
    private readonly long[] _sent;
    /// <summary>The song's frame each frame of the mix was made of, some seconds back: whatever still waits for it (the master limiter, the
    /// slowing down, the output) looks up here where it is, through loops, seeks and new arrangements alike.</summary>
    private readonly long[] _places;
    /// <summary>How many frames were mixed while playing, and the one of them that leaves the mix, or the slowing down, next.</summary>
    private long _made, _next;
    /// <summary>The first frame mixed since the song was last sent somewhere: until it is heard, the playhead waits at its place and the song is silent, as the lanes are.</summary>
    private long _sentAt;
    /// <summary>The song's frame it was last sent to, by Play or a loop: no hit from before it sounds.</summary>
    private long _since;
    private LivePrepared? _cursorsFor;
    // Frames since the transport stopped: plug-ins' musical time goes on, or a note tried out while stopped had its LFO standing still.
    private long _idle;
    private Vst3MusicalContext? _context;
    // With it: the loop in beats (0, 0: none), and the frames mixed before this chunk and with it, playing or not, which no seek or loop turns back.
    private double _loopFrom, _loopTo;
    private long _before, _ran;
    private bool _stopped;
    /// <summary>The loop it went round last without being sent anywhere since (0, 0: none).</summary>
    private (long From, long To) _round;
    /// <summary>Blocks silent plug-ins were not asked for (the checks).</summary>
    public long Rested;
    /// <summary>The musical time the plug-ins got with the last chunk (null: their default).</summary>
    internal Vst3MusicalContext? Context => _context;
    private int _hitCursor, _clickCursor, _fillCursor;
    /// <summary>The lane of the voices of <see cref="LivePrepared.Fill"/>: they join the mix past every lane and device.</summary>
    private const int Filled = -4;
    /// <summary>The lane of a sample heard over playback.</summary>
    private const int Tap = -3;
    /// <summary>How far ahead of a hit a plug-in parameter that jumps there is sent, seconds (<see cref="LiveCurveState"/>).</summary>
    public const double ParameterLead = 0.3;
    /// <summary>Where to go at the next block, frames (-1: nowhere), taken in one step.</summary>
    private long _seekTo = -1;
    /// <summary>Where the playhead was put since the song last played, frames (-1: it is where the song stopped).</summary>
    private long _restAt = -1;
    private readonly float[] _asideL = new float[Chunk], _asideR = new float[Chunk];
    private readonly MasterLimiter _master;
    private readonly Leaving _leaving;
    /// <summary>What the last chunk played, at which levels (null: the transport stood still).</summary>
    private Playing? _played;
    /// <summary>The song was heard in it (it comes later than the lanes start, by the slowest chain).</summary>
    private bool _sang;
    /// <summary>It was stopped while slowed down: what sounds in the mix is ahead of what is heard, and just ends.</summary>
    private bool _cut;
    /// <summary>Frames since the jump, while what rings on in the plug-ins comes back in over the first 2 ms (<see cref="ComeBack"/>).</summary>
    private int _back = int.MaxValue;
    /// <summary>The frame of this chunk the first hit of the new place may sound at.</summary>
    private int _firstHit;
    /// <summary>A file is made of it: it starts from nothing, and no fade goes into it.</summary>
    private bool Exact => Offline || _rendering;
    /// <summary>So long before a hit its lane's level and pan go to the hit's, frames (2 ms).</summary>
    private readonly int _glide;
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
        (_master, _slowMaster) = (new(rate), new(rate));
        _places = new long[System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(4 * rate, 1 << 18))];
        _sent = new long[_places.Length];
        _leaving = new(_master.Ahead);
        _glide = Math.Max(1, rate / 500);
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

    /// <summary>The transport position, seconds (the latency of plug-ins and of the master limiter taken off, so it is what is heard minus the output's own latency).</summary>
    public double Position(int outputLatency) => Frame(outputLatency) / (double)Rate;

    private long Frame(int outputLatency) => Volatile.Read(ref _places[HeardAt(outputLatency) & (_places.Length - 1)]);

    /// <summary>Which frame of the mix is heard now (<see cref="_places"/>).</summary>
    private long HeardAt(int outputLatency)
    {
        // What the output and the limiter still hold is less of the song when it plays slower; what is slowed down went through a limiter before that too.
        double speed = Volatile.Read(ref _speed);
        long late = (long)((outputLatency + Lookahead) * speed) + (speed < 1 ? Lookahead : 0);
        long at = Math.Max(Interlocked.Read(ref _next) - late, Interlocked.Read(ref _made) - _places.Length + Chunk);
        return Math.Max(at, Interlocked.Read(ref _sentAt));
    }

    /// <summary>
    /// How much later everything comes out for the master limiter's look-ahead, frames. The same whether the limiter is on, so that turning it
    /// on and off is not heard; only a render that is limited later by whoever asked for it goes without.
    /// </summary>
    public int Lookahead => Offline && !_now.Gains.Limit ? 0 : _master.Ahead;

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
        _ = prepared.StemMeters;
        foreach (var lane in prepared.Lanes) lane.Behind = lane.Latency;
        lock (_writers) _now = new Playing(prepared, GainsFor(prepared, _mix));
    }

    public void SetMix(AHS.Plugins.LiveMix mix)
    {
        lock (_writers)
        {
            _mix = mix;
            var p = _now.Prepared;
            _now = new Playing(p, GainsFor(p, mix));
        }
    }

    private Gains GainsFor(LivePrepared? p, AHS.Plugins.LiveMix? mix)
    {
        if (mix is null) return new Gains(1, 1, 1, [], [], [], null, false);
        double speed = Offline ? 1 : Math.Clamp(mix.Speed, AHS.Core.Audio.TimeStretch.Slowest, 1);
        // Made here, not in the callback that needs it first.
        if (speed < 1) _stretch ??= new AHS.Core.Audio.TimeStretch(Rate);
        var lanes = p?.Lanes ?? [];
        return new Gains((float)mix.Master, (float)mix.Song, (float)mix.Pattern,
            (p?.Stems ?? []).Select(s => (float)(mix.Stems.TryGetValue(s.Name, out double g) ? g : 0)).ToArray(),
            lanes.Select(l => (float)(mix.Lanes.TryGetValue(l.Id, out double g) ? g : 1)).ToArray(),
            lanes.Select(l => mix.MutedLanes.Contains(l.Id, StringComparer.OrdinalIgnoreCase)).ToArray(),
            mix.Loop is [var a, var b] && b > a ? [(long)(a * Rate), (long)(b * Rate)] : null, mix.Metronome)
        {
            Groups = (p?.Groups ?? []).Select(grp => (float)(mix.Lanes.TryGetValue(grp.Id, out double g) ? g : 1)).ToArray(),
            SongL = AHS.Core.Audio.PanLaw.Gains(mix.Pans?.GetValueOrDefault("song") ?? 0).Left,
            SongR = AHS.Core.Audio.PanLaw.Gains(mix.Pans?.GetValueOrDefault("song") ?? 0).Right,
            StemL = (p?.Stems ?? []).Select(s => AHS.Core.Audio.PanLaw.Gains(mix.Pans?.GetValueOrDefault($"stem:{s.Name}") ?? 0).Left).ToArray(),
            StemR = (p?.Stems ?? []).Select(s => AHS.Core.Audio.PanLaw.Gains(mix.Pans?.GetValueOrDefault($"stem:{s.Name}") ?? 0).Right).ToArray(),
            Limit = mix.Limit, Fill = mix.Fill, Speed = speed,
        };
    }

    /// <summary>The playhead stands here while nothing plays, seconds: automated parameters are as they are at this place.</summary>
    public void RestAt(double seconds)
    {
        if (!IsPlaying) Interlocked.Exchange(ref _restAt, (long)Math.Round(Math.Max(0, seconds) * Rate));
    }

    private void RestCurves(LivePrepared p, Vst3Plugin? only = null)
    {
        long at = Interlocked.Read(ref _restAt), frame = at >= 0 ? at : Math.Max(0, _heard);
        foreach (var curve in p.Curves) if (only is null || ReferenceEquals(curve.Plugin, only)) curve.Rest(frame);
    }

    /// <summary>
    /// While no audio thread runs this mixer (the output is let go): a plug-in's automated knobs as they are at the playhead,
    /// and every value that waits for it (its window's too) into its processor, with a short silent block. UI thread.
    /// </summary>
    public void Settle(LiveChainDevice device)
    {
        if (IsPlaying || Prepared is not { } p || device.Plugin is not { } plugin) return;
        TakeCurves(p);
        RestCurves(p, plugin);
        do { SetPlace(p, _now.Gains.Loop, false, Chunk); RunQueued(device, Chunk); } while (device.Owed > 0);
    }

    /// <summary>What the plug-ins are told of the song with the next chunk (of a stop each at its own time: <see cref="DeviceRest.Plays"/>). Stopped, its time goes on from where it was: see <see cref="_idle"/>.</summary>
    private void SetPlace(LivePrepared p, long[]? loop, bool playing, int n)
    {
        (_before, _ran) = (_ran, _ran + n);
        if (playing) _idle = 0;
        long frame = _position + _idle;
        if (!playing) _idle += n;
        (_loopFrom, _loopTo) = (0, 0);
        if (loop is [var start, var end] && p.Tempo is { } tempo)
        {
            (_loopFrom, _loopTo) = (tempo.Beats(start, Rate, out _), tempo.Beats(end, Rate, out _));
            // It goes back there with this chunk's first frame.
            if (playing && frame >= end) frame = start;
        }
        _context = p.Tempo?.At(frame, Rate, playing);
    }

    private void TellPlace(Vst3Plugin plugin, bool playing)
    {
        if (_context is not { } context) return;
        context = context with { IsPlaying = playing };
        plugin.SetMusicalContext(in context, _before, _loopFrom, _loopTo);
    }

    /// <summary>The curves go on from the arrangement before (the audio thread, or whoever stands in for it).</summary>
    private static void TakeCurves(LivePrepared p) { foreach (var curve in p.Curves) curve.TakeOver(); }

    /// <summary>A plug-in that is not being run, but whose parameters were changed: a few blocks of silence take them into its processor (its state is read from there).</summary>
    private void RunQueued(LiveChainDevice d, int n)
    {
        if (d.Plugin is not { } plugin) return;
        if (plugin.HasQueuedValues) { plugin.HurryValues(); d.Owed = HostOptions.TakeBlocks; }
        if (d.Owed == 0) return;
        d.Owed--;
        bool plays = _context is { IsPlaying: true };
        d.Rest.Tell(plays);
        TellPlace(plugin, plays);
        Running(d.Number);
        try { plugin.ProcessStereo(_asideL.AsSpan(0, n), _asideR.AsSpan(0, n), n, silentInput: true); }
        catch (InvalidOperationException) { /* as in RunDevice */ }
        Running(-1);
        d.Clock += n;
    }

    /// <summary>
    /// The output is about to start again (no audio thread runs yet): the time since its last callback is no gap, and nothing that was
    /// on its way when it was let go is heard, nor the end of a file rendered since.
    /// </summary>
    public void Reopened()
    {
        Volatile.Write(ref _lastRead, 0);
        for (int i = 0; i < _voiceTop; i++) _voices[i].Active = false;
        _voiceTop = 0;
        (_played, _sang, _back) = (null, false, int.MaxValue);
        _leaving.Drop();
        _master.Reset();
        _slowMaster.Reset();
        if (_speed < 1) { _stretch!.Start(_speed); _putIn = 0; _began = _made; }
        Empty(_cursorsFor);
        if (!ReferenceEquals(Prepared, _cursorsFor)) Empty(Prepared);

        static void Empty(LivePrepared? p)
        {
            if (p is null) return;
            foreach (var lane in p.Lanes) { Array.Clear(lane.Carry.DelayLine); foreach (var d in lane.Devices) d.Native?.Reset(); }
            foreach (var group in p.Groups) { Array.Clear(group.Carry.DelayLine); foreach (var d in group.Devices) d.Native?.Reset(); }
            if (p.Main is { } main) foreach (var d in main.Devices) d.Native?.Reset();
        }
    }

    public void Play(double from)
    {
        // In this order: a block that runs in between must not stop the sounds of the new place.
        Volatile.Write(ref _stopVoices, 1);
        Interlocked.Exchange(ref _seekTo, (long)(Math.Max(0, from) * Rate));
        _peakCpu = 0;
        SetTransport(true);
        Interlocked.Exchange(ref _restAt, -1);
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
        int length = data[0].Length, stop = Math.Min(end, length);
        var voice = new Voice
        {
            Data = data, Start = start, End = end, Left = gain, Right = gain, Step = 1, Lane = over ? Tap : -2, Direct = true, Active = true,
            FadeIn = start > 0 && start < stop ? AHS.Core.Audio.CutFade.In(data, start, stop, Rate) : 0, FadeOut = stop < length ? Math.Clamp(stop - start, 0, Rate / 500) : 0,
        };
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

    private volatile bool _rendering;
    /// <summary>A file is rendered on playback's own mixer: its plug-ins have the time a render gives them, and nothing counts as a dropout.</summary>
    public bool Rendering { get => _rendering; set => _rendering = value; }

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
        bool playing = IsPlaying, counts = CountDropouts && !_rendering;
        int frames = buffer.Length / 2;
        double period = frames / (double)Rate;
        if (counts && playing && _lastRead != 0)
        {
            double gap = (started - _lastRead) / (double)Stopwatch.Frequency;
            if (gap > period * 1.8 + 0.003) { Late++; if (gap * 1000 > MaxGapMs) MaxGapMs = gap * 1000; }
        }
        Volatile.Write(ref _lastRead, started);
        double speed = playing && _stretch is not null ? _now.Gains.Speed : 1;
        if (speed != _speed) ChangeSpeed(speed, playing);
        bool ahead = true;
        if (speed < 1) ahead = Slowly(buffer, frames, _stretch!);
        else
        {
            for (int at = 0; at < frames; at += Chunk)
            {
                var piece = buffer.Slice(at * 2, Math.Min(Chunk, frames - at) * 2);
                Mix(piece, piece.Length / 2);
                _leaving.AddTo(piece);
            }
            Interlocked.Exchange(ref _next, _made);
        }
        long spent = Stopwatch.GetTimestamp() - started;
        Interlocked.Add(ref _cpuTicks, spent);
        Interlocked.Add(ref _cpuFrames, frames);
        double cpu = spent / (double)Stopwatch.Frequency / (frames / (double)Rate) * 100;
        if (cpu > _peakCpu && !_rendering) _peakCpu = cpu;
        if (counts && playing && ahead && cpu > 100) Overrun++;
        return buffer.Length;
    }

    // ---- Slowed down ---------------------------------------------------------------------

    /// <summary>
    /// Makes the finished mix longer (null until that was wanted once). Tracks and plug-ins run as always, in the song's own time, only
    /// not as often: none of them notices.
    /// </summary>
    private volatile AHS.Core.Audio.TimeStretch? _stretch;
    private readonly float[] _mixed = new float[2 * Chunk];
    /// <summary>The speed of the last callback.</summary>
    private double _speed = 1;
    /// <summary>The mix goes into <see cref="_stretch"/> now, not to the output.</summary>
    private bool _slowly;
    /// <summary>The last chunk (or part of one) began at another place.</summary>
    private bool _jumped;
    /// <summary>The least that is mixed at a time.</summary>
    private const int Least = 64;
    /// <summary>How much was put in since the slowing down began, and the mix's frame it began with.</summary>
    private long _putIn, _began;
    private readonly MasterLimiter _slowMaster;

    /// <summary>Another speed, or playback at one begins or ends: while playing the song goes on from the place that is heard.</summary>
    private void ChangeSpeed(double speed, bool playing)
    {
        if (playing)
        {
            // Unless it was just sent somewhere.
            if (Interlocked.CompareExchange(ref _seekTo, Frame(0), -1) == -1) Volatile.Write(ref _stopVoices, 1);
        }
        // It stopped where it was heard, and not as far ahead as it was mixed.
        else
        {
            Interlocked.Exchange(ref _heard, Frame(0));
            Interlocked.Exchange(ref _made, HeardAt(0) + Lookahead);
        }
        Leave(_speed < 1);
        if (!playing) (_cut, _played) = (true, null);            // the mix was ahead of what is heard
        _master.Reset();
        _slowMaster.Reset();
        if (speed < 1) { _stretch!.Start(speed); _putIn = 0; _began = _made; _jumped = false; }
        Volatile.Write(ref _speed, speed);
    }

    /// <summary>
    /// A buffer of the song slowed down. What is heard needs about a tenth of a second of the mix after it: at the start a few buffers stay
    /// silent until that is there (false), each with no more than four times its own length mixed for it.
    /// </summary>
    private bool Slowly(Span<float> output, int frames, AHS.Core.Audio.TimeStretch stretch)
    {
        // A tap is heard at once.
        if (Volatile.Read(ref _stopVoices) == 0 && Interlocked.Exchange(ref _pendingPreview, null) is { } taps) foreach (var v in taps) Take().CopyFrom(v);
        bool all = true;
        // With a buffer shorter than a chunk only as much at a time, or every second or fourth one would have the work of all.
        int part = Chunk;
        while (part > frames && part > Least) part /= 2;
        int left = Math.Max(1, 4 * frames / part);
        for (int at = 0; at < frames; at += Chunk)
        {
            int n = Math.Min(Chunk, frames - at);
            // As much each time, not in bursts of a few chunks: a song that takes half the time there is would come late in every one of them.
            for (; _putIn < stretch.Wants(n) && left > 0; left--)
            {
                long from = _made;
                _slowly = true;
                Mix(_mixed.AsSpan(0, 2 * part), part);
                _slowly = false;
                if (_jumped) { _jumped = false; Leave(slow: true); _slowMaster.Reset(); stretch.Start(stretch.Speed); _putIn = 0; _began = from; }
                _putIn += part;
                stretch.Write(_mixed.AsSpan(0, 2 * part));
            }
            var piece = output.Slice(2 * at, 2 * n);
            if (!stretch.Has(n)) all = false;
            stretch.Read(piece);
            Taps(piece, n);
            _leaving.AddTo(piece);
        }
        Interlocked.Exchange(ref _next, Math.Min(_began + (long)stretch.At, _made));
        return all;
    }

    /// <summary>What was to come out next fades out over the look-ahead, before the limiter that holds it is reset (<paramref name="slow"/>: and the slowing down with it).</summary>
    private void Leave(bool slow)
    {
        if (Exact) { _leaving.Drop(); return; }
        var next = _leaving.Next;
        if (slow)
        {
            _stretch!.Read(next);
            for (int at = 0; at < _leaving.Frames; at += Chunk)
            {
                int n = Math.Min(Chunk, _leaving.Frames - at);
                Taps(next.Slice(2 * at, 2 * n), n);
            }
        }
        else
        {
            bool limit = _now.Gains.Limit;
            for (int i = 0; i < _leaving.Frames; i++) _master.Next(0, 0, 0, 0, 1, limit, out next[2 * i], out next[2 * i + 1]);
        }
        _leaving.Begin();
    }

    /// <summary>A sound that goes on from a frame of it, and is gone after 2 ms. Without a place for it, it ends at once.</summary>
    private void End(float[][] sound, long from, float left, float right, int lane)
    {
        int length = sound[0].Length;
        if (from < 0 || from >= length || left == 0 && right == 0) return;
        for (int i = MaxVoices; i < Places; i++)
            if (!_voices[i].Active)
            {
                _voices[i].Set(sound, (int)from, (int)Math.Min(length, from + _glide + 1), left, right, 1, lane, 0, direct: false, 0, _glide);
                if (i >= _voiceTop) _voiceTop = i + 1;
                return;
            }
    }

    /// <summary>Stopped: the song, its stems and the frozen tracks end as the voices do.</summary>
    private void EndSong(LivePrepared p, Gains g)
    {
        if (p.Song is { } song) End(song, _heard, g.Song * g.SongL, g.Song * g.SongR, Filled);
        for (int s = 0; s < p.Stems.Length; s++)
            if (s < g.Stems.Length && g.Stems[s] > 0)
                End(p.Stems[s].Data, _heard, g.Stems[s] * (s < g.StemL.Length ? g.StemL[s] : 1), g.Stems[s] * (s < g.StemR.Length ? g.StemR[s] : 1), Filled);
    }

    /// <summary>After a jump what a lane's or a bus's plug-ins still ring with comes back in over 2 ms, up to the first hit of the new place: that is as it is.</summary>
    private void ComeBack(float[] l, float[] r)
    {
        for (int i = 0; i < _firstHit && _back + i < _glide; i++)
        {
            float gain = (float)(_back + i) / _glide;
            l[i] *= gain; r[i] *= gain;
        }
    }

    /// <summary>A lane's sound goes through a plug-in, its own, its group's or Main's.</summary>
    private static bool ThroughPlugin(LivePrepared p, int lane)
    {
        static bool Any(LiveChainDevice[] devices) { foreach (var d in devices) if (d is { Plugin: not null, Bypass: false }) return true; return false; }
        if (lane < 0 || lane >= p.Lanes.Length) return false;
        int group = p.Lanes[lane].Group;
        return Any(p.Lanes[lane].Devices) || group >= 0 && group < p.Groups.Length && Any(p.Groups[group].Devices) || p.Main is { } main && Any(main.Devices);
    }

    /// <summary>Recorded taps over it, as they are, then the global volume, held under full scale: what is made longer can come out louder.</summary>
    private void Taps(Span<float> output, int n)
    {
        Array.Clear(_directL, 0, n); Array.Clear(_directR, 0, n);
        for (int k = 0; k < _voiceTop; k++) if (_voices[k] is { Active: true, Lane: Tap } v) Render(v, null, n);
        BrokenSound.Silence(_directL.AsSpan(0, n), _directR.AsSpan(0, n));
        float master = _now.Gains.Master;
        for (int i = 0; i < n; i++)
            _slowMaster.Next(0, 0, (output[2 * i] + _directL[i]) * master, (output[2 * i + 1] + _directR[i]) * master, 1, true, out output[2 * i], out output[2 * i + 1]);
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
        // Without an arrangement it waits for one.
        long seek = p is null ? -1 : Interlocked.Exchange(ref _seekTo, -1);
        if (Interlocked.Exchange(ref _stopVoices, 0) != 0 || seek >= 0)
        {
            // Stopped, they fade out. Left for another place they end here (the output fades: see Leave), but a plug-in that is late
            // would have that end come out of it in the middle of its sound.
            bool all = Exact || _cut;
            _cut = false;
            for (int i = 0; i < _voiceTop; i++)
                if (_voices[i] is { Active: true } v)
                {
                    if (all || seek >= 0 && !(p is { MaxLatency: > 0 } && !v.Direct && ThroughPlugin(p, v.Lane))) v.Active = false;
                    else v.FadeAway(0, _glide);
                }
            // Notes still held (a long MIDI note) end now, each with its own note-off and note id; notes still to come are dropped.
            if (p is not null)
                foreach (var lane in p.Lanes)
                    if (lane.Instrument is { Plugin: { } synth } instrument) synth.StopScheduledNotes(instrument.Clock);
        }
        if (Interlocked.Exchange(ref _pendingPreview, null) is { } preview) foreach (var v in preview) Take().CopyFrom(v);
        if (p is null)
        {
            // Nothing loaded yet: a preview still sounds.
            RenderVoices(null, n);
            Finish(output, n, g);
            return;
        }
        foreach (var lane in p.Lanes) { Array.Clear(lane.L, 0, n); Array.Clear(lane.R, 0, n); }
        foreach (var group in p.Groups) if (group.Bus) { Array.Clear(group.L, 0, n); Array.Clear(group.R, 0, n); }

        // What waits in a delay goes on when its length changed.
        if (!ReferenceEquals(p, _cursorsFor))
        {
            foreach (var lane in p.Lanes) { lane.Carry.TakeOver(); lane.Carry.Behind(lane.Behind); }
            foreach (var group in p.Groups) group.Carry.TakeOver();
            TakeCurves(p);
        }
        // Sounds still ringing stay with their lane when the lanes changed places; a removed lane's end.
        if (!ReferenceEquals(p, _cursorsFor) && _cursorsFor is { } last)
            for (int i = 0; i < _voiceTop; i++)
            {
                var v = _voices[i];
                if (!v.Active || v.Direct || v.Lane < 0) continue;
                int to = v.Lane < last.Lanes.Length ? LaneIndex(p, last.Lanes[v.Lane].Id, v.Lane) : -1;
                if (to < 0) v.Active = false; else v.Lane = to;
            }

        if (seek >= 0)
        {
            _jumped = true;
            _since = seek;
            foreach (var lane in p.Lanes) lane.Carry.Mutes.Forget();
            if (!_slowly) Leave(slow: false);
            _back = Exact ? int.MaxValue : 0;
            _master.Reset();
            _sent[_made & (_sent.Length - 1)] = seek;
            Volatile.Write(ref _places[_made & (_places.Length - 1)], seek);
            Interlocked.Exchange(ref _sentAt, _made);
            Interlocked.Exchange(ref _position, seek);
            Interlocked.Exchange(ref _heard, seek);
            _hitCursor = FirstHit(p.Hits, seek);
            foreach (var curve in p.Curves) curve.Again();
            SetHeard(p, seek);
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
            // A plug-in that plays by itself may do so there.
            WakeAll(p);
            _round = default;
        }
        else if (!ReferenceEquals(p, _cursorsFor))
        {
            // A new arrangement while playing: its hits from the frame reached (none again, none skipped).
            _hitCursor = FirstHit(p.Hits, _position);
            SetHeard(p, _heard);
            _cursorsFor = p;
            // New settings may have come with it.
            WakeAll(p);
        }

        if (!playing && !Exact && _played is { Prepared: { } old } was)
        {
            if (_sang) EndSong(old, was.Gains);
            for (int l = 0; l < old.Lanes.Length; l++)
                if (old.Lanes[l].Source is { } source && !(l < was.Gains.Muted.Length && was.Gains.Muted[l]) && LaneIndex(p, old.Lanes[l].Id, l) is >= 0 and var at) End(source, _position, 1, 1, at);
        }
        (_played, _sang) = (playing ? now : null, false);
        _firstHit = n;
        _stopped = !playing;
        SetPlace(p, g.Loop, playing, n);
        // Only the levels of hits that have begun stay: the others are said anew with every chunk, as the loop, the mutes and the hits are now.
        foreach (var lane in p.Lanes) lane.Carry.Forget(_before + lane.Behind);
        if (playing)
        {
            long position = _position, next = _heard, made = _made, sentAt = _sentAt;
            int mask = _places.Length - 1, late = Math.Min(p.MaxLatency, _sent.Length - Chunk);
            for (int l = 0; l < p.Lanes.Length; l++) p.Lanes[l].Carry.Mutes.Say(l < g.Muted.Length && g.Muted[l], position);
            Announce(p, g, position, n);
            // Notes still held where the loop ends end there: after it, their note-offs cut the ones that start again.
            if (g.Loop is [_, var seam] && position + n > seam)
                foreach (var lane in p.Lanes)
                    if (lane.Instrument is { Plugin: { } synth } instrument) synth.StopScheduledNotes(instrument.Clock + Math.Max(0, seam - position));
            long runFrom = 0, sourceFrom = position;
            int runAt = 0, run = 0, sourceAt = 0, sent = 0;
            for (int i = 0; i < n; i++)
            {
                if (g.Loop is [var loopStart, var loopEnd] && position >= loopEnd)
                {
                    position = _since = loopStart;
                    // What rests has been silent for a whole round of a loop shorter than the wait. Of another place nobody knows.
                    if (_round != (loopStart, loopEnd) || loopEnd - loopStart > DeviceRest.Longest * (long)Rate) { WakeAll(p); _round = (loopStart, loopEnd); }
                    foreach (var lane in p.Lanes) lane.Carry.Mutes.Forget();
                    _hitCursor = FirstHit(p.Hits, position);
                }
                _sent[made & mask] = position;
                // Until the slowest chain's latency is over nothing of the place it was sent to comes out.
                bool sounds = made - late >= sentAt;
                long heard = _sent[Math.Max(made - late, sentAt) & mask];
                Volatile.Write(ref _places[made++ & mask], heard);
                _sang = sounds;
                if (sounds)
                {
                    if (heard != next) SetHeard(p, heard);
                    next = heard + 1;
                }
                var hits = p.Hits;
                while (_hitCursor < hits.Length && hits[_hitCursor].Frame <= position)
                {
                    var h = hits[_hitCursor++];
                    if (!Plays(p, g, h, position)) continue;
                    // A note as long as the loop has left, when that ends in this chunk; in a later one it is ended there.
                    _firstHit = Math.Min(_firstHit, i);
                    Trigger(p, h, i, g.Loop is [_, var to] && i + to - position < n ? to - position : long.MaxValue);
                }
                // Song, stems, click and added hitnormals are delayed by the slowest chain's latency, to meet the lanes.
                var clicks = p.Clicks;
                while (sounds && _clickCursor < clicks.Length && clicks[_clickCursor].Frame <= heard)
                {
                    var c = clicks[_clickCursor++];
                    if (g.Metronome && c.Frame >= heard - Rate / 20)
                        Take(i).Set(c.Downbeat ? _clickHigh : _clickLow, 0, _clickHigh[0].Length, 0.35f, 0.35f, 1, -1, i, direct: true);
                }
                if (p.Fill is { } fill)
                    while (sounds && _fillCursor < fill.Frames.Length && fill.Frames[_fillCursor] <= heard)
                    {
                        int at = _fillCursor++;
                        var sound = fill.Sounds[fill.Which[at]];
                        if (fill.Frames[at] >= heard - Rate / 20 && sound.Start < sound.Data[0].Length && FillLevel(p, g, fill, at) is > 0 and var level)
                            Take(i).Set(sound.Data, sound.Start, sound.Data[0].Length, level, level, 1, Filled, i, direct: false, sound.FadeIn);
                    }
                if (sounds)
                {
                    // The song and its stems join in runs of frames that follow one another.
                    if (run > 0 && heard != runFrom + run) { Song(p, g, runFrom, runAt, run); run = 0; }
                    if (run++ == 0) (runFrom, runAt) = (heard, i);
                }
                if (position != sourceFrom + (i - sourceAt)) { Sources(p, g, sourceFrom, sourceAt, i - sourceAt); (sourceFrom, sourceAt) = (position, i); }
                sent = i + 1;
                position++;
                if (g.Loop is null && heard >= p.SongFrames + 2L * Rate)
                {
                    // The end: stopped, unless Play was pressed since this block began.
                    Interlocked.CompareExchange(ref _transport, transport & ~1, transport);
                    break;
                }
            }
            if (run > 0) Song(p, g, runFrom, runAt, run);
            Sources(p, g, sourceFrom, sourceAt, sent - sourceAt);
            Interlocked.Exchange(ref _position, position);
            Interlocked.Exchange(ref _heard, next);
            // What comes next, for as long as nothing does.
            _sent[made & mask] = g.Loop is [var first, var past] && position >= past ? first : position;
            Volatile.Write(ref _places[made & mask], _sent[Math.Max(made - late, sentAt) & mask]);
            Interlocked.Exchange(ref _made, made);
            PlayCurves(p, g.Loop, made - 1);
            if (_back < _glide)
                foreach (var lane in p.Lanes) if (lane.Source is not null && !(MixMath.IsEmpty(lane.L.AsSpan(0, n)) && MixMath.IsEmpty(lane.R.AsSpan(0, n)))) _firstHit = 0;
        }
        else RestCurves(p);

        if (Interlocked.Exchange(ref _pendingNotes, null) is { } allAsked)
        {
            foreach (var asked in allAsked)
            foreach (var lane in p.Lanes)
                if (lane.Id == asked.Item1 && lane.Instrument is { Bypass: false } instrument)
                {
                    long on = instrument.Clock, off = on + (long)(Math.Clamp(asked.Item4, 0.05, 4) * Rate);
                    _firstHit = 0;
                    lane.Carry.Put(_before + lane.Behind + Math.Min(_glide, n - 1), playing ? -1 : 1, 1, 1);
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

        // An instrument fills its lane; samples (also on that lane) join it before the lane's devices.
        foreach (var lane in p.Lanes)
            if (lane.Instrument is { } instrument) RunDevice(instrument, lane.L, lane.R, n, instrumentOnly: true);
        RenderVoices(p, n);

        // Each lane through its chain, at its level, delayed to the slowest lane.
        for (int l = 0; l < p.Lanes.Length; l++)
        {
            var lane = p.Lanes[l];
            BrokenSound.Silence(lane.L.AsSpan(0, n), lane.R.AsSpan(0, n));             // a sample's file may be
            foreach (var device in lane.Devices) RunDevice(device, lane.L, lane.R, n, instrumentOnly: false);
            // A lane in a group: into the group's bus when it has devices (its level follows the bus's
            // devices); else its group's level is over its own. All of it then goes to Main's sum.
            var group = lane.Group >= 0 && lane.Group < p.Groups.Length ? p.Groups[lane.Group] : null;
            float groupGain = group is not null && lane.Group < g.Groups.Length ? g.Groups[lane.Group] : 1;
            float gain = (l < g.Lanes.Length ? g.Lanes[l] : 1) * lane.Level * (group is { Bus: true } ? 1 : groupGain);
            var toL = group is { Bus: true } ? group.L : _patL;
            var toR = group is { Bus: true } ? group.R : _patR;
            var carry = lane.Carry;
            Span<float> laneL = lane.L.AsSpan(0, n), laneR = lane.R.AsSpan(0, n);
            bool empty = MixMath.IsEmpty(laneL) && MixMath.IsEmpty(laneR);
            for (int i = 0; i < n;)
            {
                int to = (int)Math.Min(n, carry.Move(_before + i, _glide) - _before);
                if (!empty)
                {
                    MixMath.Scale(laneL[i..to], gain, carry.PostGain, carry.PanL);
                    MixMath.Scale(laneR[i..to], gain, carry.PostGain, carry.PanR);
                }
                i = to;
            }
            // Nothing in it and nothing left in its delay: there is nothing to add.
            if (empty && carry.Empty >= lane.Delay) continue;
            carry.Empty = empty ? carry.Empty + n : 0;
            if (_back < _glide) ComeBack(lane.L, lane.R);
            Delayed(carry, lane.Delay, lane.L, lane.R, n);
            float meter = Math.Max(MixMath.Add(laneL, 1, 1, toL), MixMath.Add(laneR, 1, 1, toR));
            Raise(ref lane.Meter, meter);
            if (group is { Bus: false }) Raise(ref group.Meter, meter);      // a group without devices shows its loudest lane
        }
        // Group buses, after every lane: the devices on the sum, then the group's level and Main's, delayed to meet the slowest path.
        for (int b = 0; b < p.Groups.Length; b++)
        {
            var group = p.Groups[b];
            if (!group.Bus) continue;
            foreach (var device in group.Devices) RunDevice(device, group.L, group.R, n, instrumentOnly: false);
            float gain = b < g.Groups.Length ? g.Groups[b] : 1;
            MixMath.Scale(group.L.AsSpan(0, n), gain, 1, 1);
            MixMath.Scale(group.R.AsSpan(0, n), gain, 1, 1);
            if (_back < _glide) ComeBack(group.L, group.R);
            Delayed(group.Carry, group.Delay, group.L, group.R, n);
            float meter = Math.Max(MixMath.Add(group.L.AsSpan(0, n), 1, 1, _patL), MixMath.Add(group.R.AsSpan(0, n), 1, 1, _patR));
            Raise(ref group.Meter, meter);
        }
        // Main, as in a DAW: its devices on everything summed, then its level (the pattern bus), into the mix.
        if (p.Main is { } main)
            foreach (var device in main.Devices) RunDevice(device, _patL, _patR, n, instrumentOnly: false);
        if (_back < _glide)
        {
            ComeBack(_patL, _patR);
            _back = _firstHit < n ? int.MaxValue : _back + n;
        }
        float pattern = g.Pattern * p.Level;
        float mainMeter = Math.Max(MixMath.Add(_patL.AsSpan(0, n), pattern, 1, _busL), MixMath.Add(_patR.AsSpan(0, n), pattern, 1, _busR));
        if (p.Main is { } m) Raise(ref m.Meter, mainMeter);
        Finish(output, n, g);
    }

    /// <summary>A run of the song and its stems, from a frame of theirs on, into the mix. Their meters get its loudest sample.</summary>
    private void Song(LivePrepared p, Gains g, long from, int at, int n)
    {
        if (p.Song is { } song) Raise(ref p.SongMeter, Join(song, from, at, n, g.Song, g.SongL, g.SongR));
        var meters = p.StemMeters;
        for (int s = 0; s < p.Stems.Length; s++)
            if (s < g.Stems.Length && g.Stems[s] > 0)
                Raise(ref meters[s], Join(p.Stems[s].Data, from, at, n, g.Stems[s], s < g.StemL.Length ? g.StemL[s] : 1, s < g.StemR.Length ? g.StemR[s] : 1));
    }

    private float Join(float[][] sound, long from, int at, int n, float gain, float left, float right)
    {
        n = (int)Math.Min(n, sound[0].Length - from);
        if (n <= 0) return 0;
        return Math.Max(MixMath.Add(sound[0].AsSpan((int)from, n), gain, left, _busL.AsSpan(at, n)), MixMath.Add(sound[1].AsSpan((int)from, n), gain, right, _busR.AsSpan(at, n)));
    }

    /// <summary>A frozen track's audio goes into its lane, at the transport: the lane's delay lines it up as it does the others.</summary>
    private static void Sources(LivePrepared p, Gains g, long from, int at, int n)
    {
        for (int l = 0; l < p.Lanes.Length; l++)
            if (p.Lanes[l] is { Source: { } source } lane && !(l < g.Muted.Length && g.Muted[l]) && (int)Math.Min(n, source[0].Length - from) is > 0 and var count)
            {
                MixMath.Add(source[0].AsSpan((int)from, count), 1, lane.L.AsSpan(at, count));
                MixMath.Add(source[1].AsSpan((int)from, count), 1, lane.R.AsSpan(at, count));
            }
    }

    private static void WakeAll(LivePrepared p)
    {
        foreach (var lane in p.Lanes)
        {
            lane.Instrument?.Rest.Wake();
            foreach (var d in lane.Devices) d.Rest.Wake();
        }
        foreach (var group in p.Groups) foreach (var d in group.Devices) d.Rest.Wake();
        if (p.Main is { } main) foreach (var d in main.Devices) d.Rest.Wake();
    }

    /// <summary>A chunk goes into a delay line, and what comes out of that takes its place.</summary>
    private static void Delayed(LaneCarry carry, int delay, float[] l, float[] r, int n)
    {
        if (delay <= 0) return;
        float[] line = carry.DelayLine;
        int at = carry.DelayAt;
        for (int i = 0; i < n; i++)
        {
            (line[2 * at], l[i]) = (l[i], line[2 * at]);
            (line[2 * at + 1], r[i]) = (r[i], line[2 * at + 1]);
            if (++at == delay) at = 0;
        }
        carry.DelayAt = at;
    }

    private void Finish(Span<float> output, int n, Gains g)
    {
        // The song's own file may be broken, and what is previewed: the limiter would not get over it.
        BrokenSound.Silence(_busL.AsSpan(0, n), _busR.AsSpan(0, n));
        BrokenSound.Silence(_directL.AsSpan(0, n), _directR.AsSpan(0, n));
        // Slowed down it comes last, and is heard at once.
        float master = _slowly ? 1 : g.Master;
        if (Offline && !g.Limit)
        {
            for (int i = 0; i < n; i++)
            {
                output[2 * i] = (_busL[i] + _directL[i]) * master;
                output[2 * i + 1] = (_busR[i] + _directR[i]) * master;
            }
            return;
        }
        for (int i = 0; i < n; i++) _master.Next(_busL[i], _busR[i], _directL[i], _directR[i], master, g.Limit, out output[2 * i], out output[2 * i + 1]);
    }

    /// <summary>
    /// The end of the output, held under full scale: the mix at -1 dBFS, then what a click or a preview adds to it and the global box
    /// above 0 dB at full scale. Everything is delayed by the look-ahead, over which the gains come down before a peak. Audio thread only.
    /// </summary>
    private sealed class MasterLimiter
    {
        private const float Threshold = 0.891f;            // -1 dBFS
        private readonly LimiterGain _mix, _all;
        private readonly double _release;
        private readonly float[] _held;
        private int _at;

        public MasterLimiter(int rate)
        {
            Ahead = LimiterGain.Samples(1.5, rate);
            _release = LimiterGain.Release(80, rate);
            (_mix, _all, _held) = (new(Ahead), new(Ahead), new float[4 * Ahead]);
        }

        public int Ahead { get; }

        public void Reset()
        {
            Array.Clear(_held);
            _mix.Reset();
            _all.Reset();
        }

        /// <summary>Takes a frame of the mix and of what sounds over it, and gives the one <see cref="Ahead"/> before. Not limiting: its gains let go, and it comes out as it is.</summary>
        public void Next(float mixL, float mixR, float overL, float overR, float master, bool limit, out float left, out float right)
        {
            float need = 1, needAll = 1;
            if (limit)
            {
                need = LimiterGain.Need(Math.Max(Math.Abs(mixL), Math.Abs(mixR)), Threshold);
                // At most this much is left of it by then.
                needAll = LimiterGain.Need(Math.Max(Math.Abs(mixL) * need + Math.Abs(overL), Math.Abs(mixR) * need + Math.Abs(overR)) * master, 1);
            }
            float gain = _mix.Next(need, _release), all = _all.Next(needAll, _release);
            var held = _held.AsSpan(4 * _at, 4);
            left = (held[0] * gain + held[2]) * all;
            right = (held[1] * gain + held[3]) * all;
            (held[0], held[1], held[2], held[3]) = (mixL * master, mixR * master, overL * master, overR * master);
            if (++_at == Ahead) _at = 0;
        }
    }

    /// <summary>The automated parameters go to their devices, as they are at the chunk's <paramref name="last"/> frame (a jump in it is there for the hit it is for).</summary>
    private void PlayCurves(LivePrepared p, long[]? loop, long last)
    {
        long end = loop is [_, var stop] ? stop : long.MaxValue;
        foreach (var curve in p.Curves)
            curve.Play(_sent[Math.Max(last - Math.Min(curve.Behind, _sent.Length - Chunk), _sentAt) & (_sent.Length - 1)], end, _since, p.Lanes);
    }

    /// <summary>Whether a hit the transport comes to is played: not one long past (a jump), outside the loop, on a muted lane or on none.</summary>
    private bool Plays(LivePrepared p, Gains g, LiveHitState h, long position) =>
        h.Lane >= 0 && h.Lane < p.Lanes.Length && !(h.Lane < g.Muted.Length && g.Muted[h.Lane]) && h.Frame >= position - Rate / 20
        && !(g.Loop is [var start, var end] && (h.Frame < start || h.Frame >= end));

    /// <summary>
    /// The lanes are told the level and pan of each hit in this chunk, and in the <see cref="_glide"/> after it, at the frame its sound
    /// comes out of their chain. Goes the way the transport will go with the chunk, through the loop's end too.
    /// </summary>
    private void Announce(LivePrepared p, Gains g, long position, int n)
    {
        int cursor = _hitCursor;
        for (long at = 0, end = n + _glide; at < end;)
        {
            long span = end - at;
            if (g.Loop is [var start, var stop])
            {
                if (position >= stop) (position, cursor) = (start, FirstHit(p.Hits, start));
                span = Math.Clamp(stop - position, 1, span);
            }
            for (; cursor < p.Hits.Length && p.Hits[cursor].Frame < position + span; cursor++)
            {
                var h = p.Hits[cursor];
                if (!Plays(p, g, h, position)) continue;
                var lane = p.Lanes[h.Lane];
                lane.Carry.Put(_before + at + Math.Max(0, h.Frame - position) + lane.Behind, h.PostGain, h.PanL, h.PanR);
            }
            position += span;
            at += span;
        }
    }

    /// <param name="longest">The most frames a note of it is held.</param>
    private void Trigger(LivePrepared p, LiveHitState h, int offset, long longest)
    {
        var lane = p.Lanes[h.Lane];
        if (h.Data is not null)
        {
            // On an instrument's lane as late as the instrument's own notes.
            Take(offset).Set(h.Data, h.Start, h.End, h.Left, h.Right, h.Step, h.Lane, offset + (lane.Instrument?.Latency ?? 0), direct: false, h.FadeIn, h.FadeOut);
            return;
        }
        if (lane.Instrument is { Bypass: false } instrument)
        {
            int note = h.Note >= 0 ? h.Note : lane.Note, frames = h.NoteFrames > 0 ? h.NoteFrames : lane.NoteFrames;
            long on = instrument.Clock + offset, off = on + Math.Min(frames, longest);
            instrument.Plugin!.ScheduleNoteOn(on, note, Math.Clamp(h.Velocity, 0.01f, 1f), 0);
            instrument.Plugin.ScheduleNoteOff(off, note, 0f, 0);
        }
    }

    /// <summary>How loud the added hitnormal is at a moment, by what is heard there now (0: it has one, or nothing is heard).</summary>
    private static float FillLevel(LivePrepared p, Gains g, LiveFillState fill, int at)
    {
        if (!g.Fill) return 0;
        bool heard = false, normal = false, synths = true;
        float loudest = 0;
        for (int k = 0; k < fill.Lanes[at].Length; k++)
        {
            int l = fill.Lanes[at][k];
            if (l < 0 || l >= p.Lanes.Length || (l < g.Muted.Length && g.Muted[l])) continue;
            heard = true;
            normal |= fill.Normal[l];
            synths &= fill.Synth[l];
            int group = p.Lanes[l].Group;
            float level = fill.Levels[at][k] * (l < g.Lanes.Length ? g.Lanes[l] : 1) * (group >= 0 && group < g.Groups.Length ? g.Groups[group] : 1);
            if (level > loudest) loudest = level;
        }
        float share = !heard ? 0 : !normal ? fill.Level : synths ? fill.UnderSynths : 0;
        if (share <= 0) return 0;
        // Under the quietest line the export makes the project's own one quieter in its file; the skin's stays at the line.
        double played = loudest * g.Pattern, line = AHS.Core.Audio.LineBoost.Line(played);
        return share * (float)(fill.Skin ? line : Math.Min(played, line));
    }

    /// <summary>The next click and added hitnormal, from the frame that is heard.</summary>
    private void SetHeard(LivePrepared p, long heard)
    {
        _clickCursor = FirstClick(p.Clicks, heard);
        _fillCursor = p.Fill?.First(heard) ?? 0;
    }

    private void RenderVoices(LivePrepared? p, int n)
    {
        int top = 0;
        bool previewing = false;
        for (int k = 0; k < _voiceTop; k++)
        {
            var v = _voices[k];
            if (!v.Active) continue;
            if (!_slowly || v.Lane != Tap) Render(v, p, n);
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
        float[] targetL = v.Lane == Filled ? _busL : direct ? _directL : p!.Lanes[v.Lane].L;
        float[] targetR = v.Lane == Filled ? _busR : direct ? _directR : p!.Lanes[v.Lane].R;
        var l = v.Data[0]; var r = v.Data[1];
        int end = Math.Min(v.End, l.Length);
        if (v.Step == 1)
        {
            // At its own speed (nearly every hit): straight from the file.
            int from = v.Start + (int)v.Position, count = Math.Min(n - i, end - from);
            if (count > 0)
            {
                if (from >= v.Start + v.FadeIn && from + count <= end - v.FadeOut)
                {
                    MixMath.Add(l.AsSpan(from, count), v.Left, targetL.AsSpan(i, count));
                    MixMath.Add(r.AsSpan(from, count), v.Right, targetR.AsSpan(i, count));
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
        i += Inside(v, l, r, end, targetL.AsSpan(i, n - i), targetR.AsSpan(i, n - i));
        for (; i < n; i++)
        {
            double at = v.Start + v.Position;
            int index = (int)at;
            if (index >= end) { v.Active = false; break; }
            float frac = (float)(at - index), fade = Fade(v, at, end);
            targetL[i] += Between(l, index, frac, v.Start, end) * v.Left * fade;
            targetR[i] += Between(r, index, frac, v.Start, end) * v.Right * fade;
            v.Position += v.Step;
        }
    }

    /// <summary>
    /// The part of a voice at another speed that is clear of its ends and fades, four frames at once, each worked out as in
    /// <see cref="Between"/>: the sound is the same to the last bit. Gives how many frames it did.
    /// </summary>
    private static int Inside(Voice v, float[] l, float[] r, int end, Span<float> targetL, Span<float> targetR)
    {
        double at = v.Start + v.Position, last = end - 4 - v.FadeOut;
        if (at < v.Start + Math.Max(1, v.FadeIn) || at >= last) return 0;
        int count = (int)Math.Min(targetL.Length, (last - at) / v.Step) & ~3;
        var (left, right) = (Vector128.Create(v.Left), Vector128.Create(v.Right));
        Span<int> index = stackalloc int[4];
        Span<float> frac = stackalloc float[4];
        for (int i = 0; i < count; i += 4)
        {
            for (int k = 0; k < 4; k++)
            {
                at = v.Start + v.Position;
                index[k] = (int)at - 1;
                frac[k] = (float)(at - (int)at);
                v.Position += v.Step;
            }
            var part = Vector128.Create<float>(frac);
            Span<float> outL = targetL.Slice(i, 4), outR = targetR.Slice(i, 4);
            (Vector128.Create<float>(outL) + Four(l, index, part) * left).CopyTo(outL);
            (Vector128.Create<float>(outR) + Four(r, index, part) * right).CopyTo(outR);
        }
        return count;
    }

    /// <summary><see cref="Between"/> for four places, each given by the frame before it.</summary>
    private static Vector128<float> Four(float[] data, ReadOnlySpan<int> index, Vector128<float> frac)
    {
        Vector128<float> a0 = Vector128.Create<float>(data.AsSpan(index[0], 4)), a1 = Vector128.Create<float>(data.AsSpan(index[1], 4)),
            a2 = Vector128.Create<float>(data.AsSpan(index[2], 4)), a3 = Vector128.Create<float>(data.AsSpan(index[3], 4));
        Vector128<float> low = Sse.UnpackLow(a0, a1), low2 = Sse.UnpackLow(a2, a3), high = Sse.UnpackHigh(a0, a1), high2 = Sse.UnpackHigh(a2, a3);
        Vector128<float> before = Sse.MoveLowToHigh(low, low2), from = Sse.MoveHighToLow(low2, low), to = Sse.MoveLowToHigh(high, high2), after = Sse.MoveHighToLow(high2, high);
        var a = 1.5f * (from - to) + 0.5f * (after - before);
        var b = before - 2.5f * from + 2f * to - 0.5f * after;
        var c = 0.5f * (to - before);
        return ((a * frac + b) * frac + c) * frac + from;
    }

    /// <summary>The short fades at a cut start and a cut end, as the export makes them.</summary>
    private static float Fade(Voice v, double at, int end)
    {
        float fade = 1;
        if (at - v.Start < v.FadeIn) fade = (float)(at - v.Start) / v.FadeIn;
        if (end - 1 - at < v.FadeOut) fade *= Math.Max(0, (float)(end - 1 - at) / v.FadeOut);
        return fade;
    }

    /// <summary>A sample's value between two of its frames, on a smooth curve through the four around it (nothing before its start and after its end).</summary>
    private static float Between(float[] data, int index, float frac, int start, int end)
    {
        float before = index > start ? data[index - 1] : 0, from = data[index], to = index + 1 < end ? data[index + 1] : 0, after = index + 2 < end ? data[index + 2] : 0;
        float a = 1.5f * (from - to) + 0.5f * (after - before), b = before - 2.5f * from + 2 * to - 0.5f * after, c = 0.5f * (to - before);
        return ((a * frac + b) * frac + c) * frac + from;
    }

    /// <summary>An offline engine's: it is run on the UI thread, while playback may go on.</summary>
    public bool Offline { get; init; }

    /// <summary>Marks the plug-in that runs now in the process's record (-1: none any more), or a crash in it could not name it.</summary>
    private void Running(int plugin)
    {
        if (Offline || _rendering) Trail.Record.Rendering(plugin); else Trail.Record.Playing(plugin);
    }

    /// <summary>Runs one device over the lane's chunk, in place (an instrument replaces the lane's sound with its own). One that is off lets the sound be.</summary>
    private void RunDevice(LiveChainDevice d, float[] laneL, float[] laneR, int n, bool instrumentOnly)
    {
        if (d.Bypass) { RunQueued(d, n); return; }
        long started = Stopwatch.GetTimestamp();
        if (d.Native is { } native) native.Process(laneL, laneR, n);
        else
        {
            var plugin = d.Plugin!;
            bool queued = plugin.HasQueued;
            bool sound = !(instrumentOnly || DeviceRest.IsSilent(laneL.AsSpan(0, n)) && DeviceRest.IsSilent(laneR.AsSpan(0, n)));
            // A file that is made of it has every block. One whose tail never ends may sound again at any time.
            bool busy = queued || plugin.Watched || sound || !_stopped && (Offline || _rendering || plugin.TailSamples == uint.MaxValue);
            bool late = d.Rest.Late;
            bool plays = d.Rest.Plays(!_stopped, queued, sound, Rate);
            // While the song plays, a sound too quiet to count may be growing.
            if (_stopped ? d.Rest.Skip(busy) && !late : d.Rest.SkipPlaying(busy, plugin.TailSamples, Rate) && (instrumentOnly || MixMath.IsEmpty(laneL.AsSpan(0, n)) && MixMath.IsEmpty(laneR.AsSpan(0, n))))
            {
                plugin.RestBlock(n);
                d.Clock += n;
                Rested++;
                Array.Clear(laneL, 0, n); Array.Clear(laneR, 0, n);
                return;
            }
            TellPlace(plugin, plays);
            // A plug-in that refuses the block leaves silence rather than stopping the audio.
            Running(d.Number);
            try { plugin.ProcessStereo(laneL.AsSpan(0, n), laneR.AsSpan(0, n), n, silentInput: instrumentOnly); }
            catch (InvalidOperationException) { Array.Clear(laneL, 0, n); Array.Clear(laneR, 0, n); }
            Running(-1);
            d.Clock += n;
            if (!busy) d.Rest.Ran(laneL.AsSpan(0, n), laneR.AsSpan(0, n));
            if (_stopped) d.Rest.Sounded(laneL.AsSpan(0, n), laneR.AsSpan(0, n));
        }
        BrokenSound.Silence(laneL.AsSpan(0, n), laneR.AsSpan(0, n));
        Interlocked.Add(ref d.Ticks, Stopwatch.GetTimestamp() - started);
    }

    /// <summary>
    /// A free voice; with all in use, the hit that has played longest gives way (its tail is the least missed) and fades out over 2 ms.
    /// Clicks, previews, taps and added hitnormals stay.
    /// </summary>
    /// <param name="offset">Where in the chunk the new sound starts.</param>
    private Voice Take(int offset = 0)
    {
        for (int i = 0; i < MaxVoices; i++)
            if (!_voices[i].Active)
            {
                if (i >= _voiceTop) _voiceTop = i + 1;
                return _voices[i];
            }
        int oldest = -1;
        double longest = -1;
        for (int i = 0; i < MaxVoices; i++)
            if (_voices[i] is { Lane: >= 0 } v && v.Position / v.Step is var played && played > longest) (oldest, longest) = (i, played);
        // No hit among them.
        if (oldest < 0) oldest = 0;
        Stolen++;
        for (int i = MaxVoices; i < Places; i++)
            if (!_voices[i].Active)
            {
                (_voices[oldest], _voices[i]) = (_voices[i], _voices[oldest]);
                _voices[i].FadeAway(offset, _glide);
                if (i >= _voiceTop) _voiceTop = i + 1;
                break;
            }
        return _voices[oldest];
    }

    /// <summary>A lane's place in an arrangement by its id (usually where it was), or -1.</summary>
    private static int LaneIndex(LivePrepared p, string id, int usual)
    {
        if (usual < p.Lanes.Length && p.Lanes[usual].Id == id) return usual;
        for (int i = 0; i < p.Lanes.Length; i++) if (p.Lanes[i].Id == id) return i;
        return -1;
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
