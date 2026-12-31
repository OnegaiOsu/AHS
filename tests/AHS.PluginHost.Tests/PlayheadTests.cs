using AHS.PluginHost.Live;
using AHS.Plugins;

namespace AHS.PluginHost.Tests;

/// <summary>The playhead is where the sound is that comes out, whatever is done meanwhile: in a loop, as it wraps, slowed down, sent elsewhere, paused.</summary>
public sealed class PlayheadTests
{
    private const int Rate = 48000, Block = 480;

    /// <summary>A song that says where it is: each sample is its own place. As a tone, for what is slowed down, it is the loudness.</summary>
    private sealed class Song
    {
        private readonly double _seconds;
        private readonly float[] _out = new float[2 * Block];
        public LiveMixer Mixer { get; } = new(Rate);
        public double[]? Loop;
        public bool Limit = true;
        public double Speed = 1;

        private readonly bool _tone;

        public Song(double seconds, int latency = 0, bool tone = false)
        {
            (_seconds, _tone) = (seconds, tone);
            Load(latency);
            Set();
        }

        public void Load(int latency)
        {
            float[] song = [.. Enumerable.Range(0, (int)(_seconds * Rate)).Select(i => (float)(i / (_seconds * Rate) * 0.8 * (_tone ? Math.Sin(2 * Math.PI * 1000 * i / Rate) : 1)))];
            Mixer.Load(new LivePrepared { Rate = Rate, Song = [song, song], SongSeconds = _seconds, MaxLatency = latency });
        }

        public void Set() => Mixer.SetMix(new(1, 1, 1, [], [], [], Loop, false, Limit: Limit, Speed: Speed));

        /// <summary>The last place heard after some blocks.</summary>
        public double Read(int blocks = 1) { for (int i = 0; i < blocks; i++) Mixer.Read(_out); return Heard; }
        public double Heard => (_tone ? _out.Max(Math.Abs) : _out[^2]) / 0.8 * _seconds;
        public double Shown => Mixer.Position(0);
        /// <summary>The block goes on evenly: no jump in it, and it is not silent.</summary>
        public bool Even => Enumerable.Range(1, Block - 1).All(k => Math.Abs(_out[2 * k] - _out[2 * k - 2]) < 0.5e-3 / _seconds) && _out[^2] > 0;
    }

    [Theory]
    [InlineData(0, 1), InlineData(960, 1), InlineData(0, 0.5), InlineData(960, 0.5)]
    public void In_a_loop_begun_in_its_middle_it_goes_round_with_the_sound(int latency, double speed)
    {
        var s = new Song(4, latency, tone: speed < 1) { Loop = [1, 2], Speed = speed };
        s.Set();
        s.Mixer.Play(1.6);
        double last = 0;
        int wraps = 0, seen = 0;
        for (int i = 0; i < 600; i++)
        {
            s.Read();
            double shown = s.Shown;
            Assert.InRange(shown, 1, 2);
            if (shown < last) { wraps++; Assert.True(last > 1.97 && shown < 1.03, $"back from {last} to {shown}"); }
            last = shown;
            // Slowed down the pieces the stretch puts together are not quite where they were.
            if (i < 40 || speed == 1 && !s.Even || speed < 1 && shown is < 1.1 or > 1.9) continue;
            seen++;
            Assert.InRange(s.Heard - shown, speed == 1 ? -1e-4 : -0.04, speed == 1 ? 1e-4 : 0.04);
        }
        Assert.Equal(speed == 1 ? 6 : 3, wraps);
        Assert.True(seen > 300);
    }

    [Theory]
    [InlineData("pause", 0), InlineData("speed", 0), InlineData("limiter", 0), InlineData("loop off", 0), InlineData("loop moved", 0), InlineData("latency", 0)]
    [InlineData("pause", 700), InlineData("speed", 700), InlineData("limiter", 700), InlineData("loop off", 700), InlineData("loop moved", 700)]
    public void After_a_wrap_it_goes_on_where_it_was(string what, int latency)
    {
        var s = new Song(4, latency) { Loop = [1, 2] };
        s.Set();
        s.Mixer.Play(1.6);
        double before = s.Read(60);
        Assert.InRange(before, 1.17, 1.21);
        switch (what)
        {
            case "pause":
                s.Mixer.Stop();
                s.Read(2);
                Assert.Equal(before, s.Shown, 1e-4);
                s.Mixer.Play(s.Shown);
                break;
            case "speed":
                s.Speed = 0.5; s.Set(); s.Read(20);
                Assert.InRange(s.Shown, before, before + 0.11);
                s.Speed = 1; s.Set();
                break;
            case "limiter": s.Limit = false; s.Set(); break;
            case "loop off": s.Loop = null; s.Set(); break;
            case "loop moved": s.Loop = [1.1, 1.5]; s.Set(); break;
            case "latency": s.Load(700); break;
        }
        double after = s.Read(6 + latency / Block);
        Assert.InRange(after - before, -0.02, 0.18);
        Assert.Equal(after, s.Shown, 1e-4);
    }

    [Fact]
    public void Paused_while_slowed_down_it_stays_and_goes_on_there()
    {
        // Every few blocks, so that some pauses come as the loop wraps.
        var s = new Song(4) { Loop = [1, 1.2], Speed = 0.5 };
        s.Set();
        s.Mixer.Play(1.1);
        s.Read(30);
        for (int i = 0; i < 60; i++)
        {
            s.Read(7);
            double at = s.Shown;
            s.Mixer.Stop();
            s.Read(3);
            Assert.Equal(at, s.Shown, 1e-4);
            Assert.InRange(at, 1, 1.2);
            s.Mixer.Play(s.Shown);
            s.Read();
            Assert.Equal(at, s.Shown, 0.006);
        }
    }

    [Fact]
    public void A_loop_switched_just_after_a_wrap_moves_nothing()
    {
        // The wrap is still in the look-ahead: what comes out is the old loop's end.
        foreach (double[]? to in new double[]?[] { null, [1.0005, 3], [0.5, 1.5] })
        {
            var s = new Song(4) { Loop = [1, 2] };
            s.Set();
            // The song goes back 30 samples before the block ends.
            s.Mixer.Play(2 - (10 * Block - 30) / (double)Rate);
            double heard = s.Read(10);
            Assert.InRange(heard, 1.99, 2);
            Assert.Equal(heard, s.Shown, 1e-4);
            s.Loop = to;
            s.Set();
            Assert.Equal(heard, s.Shown, 1e-4);
            heard = s.Read();
            Assert.InRange(heard, 1, 1.02);
            Assert.Equal(heard, s.Shown, 1e-4);
        }
    }

    [Fact]
    public void A_loop_set_around_it_or_behind_it_after_an_earlier_one_shows_no_other_place()
    {
        var s = new Song(8) { Loop = [1, 1.2] };
        s.Set();
        s.Mixer.Play(1);
        s.Read(50);                                             // wrapped
        s.Loop = null; s.Set();
        // It comes to a loop's start by itself: that is no wrap.
        double from = s.Read() + 0.0305;
        s.Loop = [from, from + 1]; s.Set();
        double last = s.Shown;
        for (int i = 0; i < 20; i++) { double heard = s.Read(); Assert.Equal(heard, s.Shown, 1e-4); Assert.InRange(s.Shown - last, 0, 0.011); last = s.Shown; }
        // Past its end already: to its start.
        s.Loop = [0.2, 0.4]; s.Set();
        for (int i = 0; i < 10; i++) { double heard = s.Read(); if (s.Even) Assert.Equal(heard, s.Shown, 1e-4); }
        Assert.InRange(s.Shown, 0.2, 0.4);
    }

    [Theory]
    [InlineData(1, 0), InlineData(1, 300), InlineData(0.5, 0)]
    public void A_loop_shorter_than_what_the_limiter_and_a_block_hold_stays_inside(double speed, int latency)
    {
        foreach (int length in new[] { 20, 50, 100, 300, 500 })
        {
            double start = 1, end = 1 + length / (double)Rate;
            var s = new Song(4, latency) { Loop = [start, end], Speed = speed };
            s.Set();
            s.Mixer.Play(start + length / 2 / (double)Rate);
            for (int i = 0; i < 100; i++)
            {
                s.Read();
                Assert.InRange(s.Shown, start - 1e-9, end);
                Assert.InRange(s.Mixer.Position(960), start - 1e-9, end);          // with a device's buffer too
                if (speed == 1 && latency == 0 && i > 2) Assert.Equal(s.Heard + 1.0 / Rate, s.Shown, 1.5 / Rate);
            }
        }
    }

    [Fact]
    public void Sent_to_a_place_it_waits_there_until_that_is_heard()
    {
        foreach (int latency in new[] { 0, 1500 })
        {
            var s = new Song(8, latency) { Loop = [1, 2] };
            s.Set();
            s.Mixer.Play(1.6);
            s.Read(70);
            foreach (double to in new[] { 1.5, 5, 0.3 })
            {
                s.Mixer.Play(to);
                double last = to;
                // After the loop it goes back to its start.
                for (int i = 0; i < 12; i++) { s.Read(); if (to < 2) { Assert.InRange(s.Shown, last, to + 0.13); last = s.Shown; } }
                Assert.Equal(s.Heard, s.Shown, 1e-4);
            }
        }
    }

    [Fact]
    public void Whatever_is_done_it_is_where_the_sound_is()
    {
        int seen = 0;
        for (int seed = 0; seed < 80; seed++)
        {
            var r = new Random(seed);
            int latency = r.Next(3) == 0 ? r.Next(2000) : 0, since = 0;
            var s = new Song(8, latency);
            var log = new List<string> { $"seed {seed}, latency {latency}" };
            s.Mixer.Play(0);
            for (int i = 0; i < 600; i++)
            {
                if (r.Next(50) == 0)
                {
                    since = 0;
                    double at = r.NextDouble() * 5;
                    switch (r.Next(5))
                    {
                        case 0: s.Mixer.Play(at); log.Add($"play {at:0.00}"); break;
                        case 1: s.Loop = r.Next(3) == 0 ? null : [at, at + 0.002 + r.NextDouble()]; s.Set(); log.Add($"loop {s.Loop?[0]:0.00} to {s.Loop?[1]:0.00}"); break;
                        case 2: s.Limit = !s.Limit; s.Set(); log.Add($"limit {s.Limit}"); break;
                        case 3: s.Mixer.Stop(); s.Read(2); s.Mixer.Play(s.Shown); log.Add("pause"); break;
                        case 4: s.Speed = 0.5; s.Set(); s.Read(r.Next(1, 30)); s.Speed = 1; s.Set(); log.Add("slower for a while"); break;
                    }
                }
                double heard = s.Read(), shown = s.Shown;
                if (!s.Mixer.IsPlaying) break;
                if (since++ < 5 || !s.Even) continue;
                seen++;
                // The last one heard may be the loop's end, and the next its start.
                double off = Math.Abs(heard - shown);
                if (s.Loop is [var from, var to]) off = Math.Min(off, Math.Abs(to - from - off));
                Assert.True(off < 1e-4, $"{string.Join(", ", log)}: heard {heard:0.0000}, shown {shown:0.0000}");
            }
        }
        Assert.True(seen > 20000, $"{seen}");
    }
}
