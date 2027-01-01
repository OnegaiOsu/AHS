using AHS.Osu;

namespace AHS.Tests.Osu;

/// <summary>What an export's progress says, on a clock the tests move.</summary>
public sealed class ExportProgressTests
{
    private sealed class Clock : TimeProvider
    {
        private long _now;
        public double Seconds => _now / 1000.0;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _now;
        public void Pass(double seconds) => _now += (long)Math.Round(seconds * 1000);
    }

    private readonly Clock _clock = new();
    private readonly ExportProgress _progress;
    private readonly List<(double At, ExportProgress.Reading Now)> _looks = [];

    public ExportProgressTests() => _progress = new(_clock);

    private static readonly Dictionary<string, ExportProgress.Work> NoSounds = [];

    /// <summary>Time passes, and someone looks four times a second.</summary>
    private void Pass(double seconds)
    {
        for (double end = _clock.Seconds + seconds - 1e-9; _clock.Seconds < end;)
        {
            _clock.Pass(Math.Min(0.25, end - _clock.Seconds + 1e-9));
            _looks.Add((_clock.Seconds, _progress.Now()));
        }
    }

    /// <summary>Renders notes beside the export, so many at once, and says when it is done with them.</summary>
    /// <param name="notes">What each takes.</param>
    private void Render(int atOnce, IEnumerable<(ExportProgress.Work Work, double Seconds, bool Cold)> notes)
    {
        var waiting = new Queue<(ExportProgress.Work Work, double Seconds, bool Cold)>(notes);
        var running = new List<(ExportProgress.Running Note, double End, bool Cold)>();
        while (waiting.Count > 0 || running.Count > 0)
        {
            while (running.Count < atOnce && waiting.TryDequeue(out var next)) running.Add((_progress.Began(next.Work), _clock.Seconds + next.Seconds, next.Cold));
            Pass(running.Min(r => r.End) - _clock.Seconds);
            foreach (var done in running.Where(r => r.End <= _clock.Seconds + 1e-6).ToList())
            {
                running.Remove(done);
                _progress.Ended(done.Note, made: true, done.Cold);
            }
        }
    }

    /// <summary>What it said was left, over what was left, at every look that said something.</summary>
    private List<(double At, double Said, double Is)> Said(double end) => [.. _looks.Where(l => l.Now.SecondsLeft is not null).Select(l => (l.At, l.Now.SecondsLeft!.Value, end - l.At))];

    [Fact]
    public void The_time_left_of_a_slow_plugin_is_about_right_and_does_not_jump()
    {
        var work = new ExportProgress.Work("synth", 60);
        _progress.Render(60, 60, NoSounds, [work]);
        // Loading takes 25 s, then a note between 2 and 4 s, four at once.
        Render(4, Enumerable.Range(0, 60).Select(i => (work, i < 4 ? 25.0 : 2 + i % 3, i < 4)));
        double end = _clock.Seconds;
        var said = Said(end);
        Assert.True(said[0].At < 35, $"first said at {said[0].At} s");
        Assert.All(said.Where(s => s.At > said[0].At + 5 && s.Is > 6), s => Assert.InRange(s.Said, s.Is * 0.7, s.Is * 1.4 + 3));
        // From one look to the next it hardly moves.
        Assert.All(said.Zip(said.Skip(1)), x => Assert.InRange(x.Second.Said - x.First.Said, -2, 1));
        Assert.Equal(60, _looks[0].Now.Left);
        Assert.Equal(0, work.Left);
    }

    [Fact]
    public void While_the_plugins_load_and_nothing_is_done_there_is_no_time_left()
    {
        var work = new ExportProgress.Work("synth", 8);
        _progress.Render(8, 8, NoSounds, [work]);
        _progress.Began(work);
        Pass(40);
        Assert.All(_looks, l => Assert.Null(l.Now.SecondsLeft));
        Assert.All(_looks, l => Assert.Equal((ExportStage.Rendering, (int?)8), (l.Now.Stage, l.Now.Left)));
        Assert.True(_looks[^1].Now.Fraction < 0.8);
    }

    [Fact]
    public void A_slow_first_load_is_not_taken_for_what_every_note_takes()
    {
        var work = new ExportProgress.Work("synth", 41);
        _progress.Render(41, 41, NoSounds, [work]);
        Render(1, [(work, 60, true), .. Enumerable.Repeat((work, 0.5, false), 40)]);
        var said = Said(_clock.Seconds);
        Assert.NotEmpty(said);
        Assert.All(said, s => Assert.True(s.Said < 45, $"{s.Said:0} s left said at {s.At}, where it was {s.Is:0}"));
    }

    [Fact]
    public void Each_plugin_counts_with_its_own_time()
    {
        ExportProgress.Work quick = new("quick", 100), slow = new("slow", 10);
        _progress.Render(110, 110, NoSounds, [quick, slow]);
        // Of the slow one only its first note is known; the quick one is halfway.
        Render(1, [(slow, 10, false), .. Enumerable.Repeat((quick, 0.1, false), 50)]);
        Pass(1);
        Render(1, [(slow, 10, false)]);
        double left = 50 * 0.1 + 8 * 10;
        Assert.InRange(_looks[^1].Now.SecondsLeft!.Value, left * 0.8, left * 1.2 + 10);
    }

    [Fact]
    public void As_long_as_much_of_it_is_a_guess_no_time_is_said()
    {
        ExportProgress.Work quick = new("quick", 20), unknown = new("unknown", 200);
        _progress.Render(220, 220, NoSounds, [quick, unknown]);
        Render(1, Enumerable.Repeat((quick, 0.5, false), 20));
        Assert.All(_looks, l => Assert.Null(l.Now.SecondsLeft));
    }

    [Fact]
    public void The_sounds_the_export_makes_itself_count_one_after_the_other()
    {
        var sounds = new Dictionary<string, ExportProgress.Work> { ["kick"] = new("fx", 30), ["snare"] = new("fx", 10), ["main"] = new("", 8, after: true) };
        _progress.Render(44, 44, sounds, []);
        foreach (var (track, n, seconds) in new[] { ("kick", 30, 1.0), ("snare", 6, 1.0), ("main", 8, 0.5) })
        {
            _progress.Track(track, track);
            for (int i = 0; i < n; i++)
            {
                using (_progress.Making(track)) Pass(seconds);
                _progress.Hit();
            }
        }
        double end = _clock.Seconds;
        // Another lane's sounds go by those of the same plug-ins; what was expected of the snare and not needed does not stay.
        Assert.InRange(_looks.First(l => l.At >= 20).Now.SecondsLeft!.Value, 18, 32);
        Assert.Equal(48, _looks[0].Now.Left);
        Assert.Equal(8, _looks.First(l => l.Now.Track == "main").Now.Left);
        Assert.InRange(_looks.Last(l => l.At <= end - 2).Now.SecondsLeft!.Value, 1.5, 8);
    }

    /// <summary>A song whose sounds go through plug-ins on Main: each track's whole sounds, then its own ones, which take next to nothing, then Main's sums.</summary>
    /// <param name="needed">How many of the sounds expected have to be made.</param>
    private void Song(double needed, double whole, double own, double sum, params int[] tracks)
    {
        bool Needed(int i) => (int)((i + 1) * needed) > (int)(i * needed);
        int hits = tracks.Sum(), sums = hits / 2;
        var sounds = new Dictionary<string, ExportProgress.Work> { ["main"] = new("eq|limiter", sums, after: true) };
        for (int i = 0; i < tracks.Length; i++) (sounds[$"t{i}"], sounds[ExportProgress.OwnKey($"t{i}")]) = (new("eq|limiter", tracks[i]), new("", tracks[i]));
        _progress.Render(hits + sums, 100, sounds, []);
        for (int i = 0; i < tracks.Length; i++)
        {
            _progress.Track($"t{i}", $"t{i}");
            foreach (var (key, seconds) in new[] { ($"t{i}", whole), (ExportProgress.OwnKey($"t{i}"), own) })
                for (int hit = 0; hit < tracks[i]; hit++)
                {
                    if (Needed(hit)) using (_progress.Making(key)) Pass(seconds);
                    if (key == $"t{i}") _progress.Hit();
                }
        }
        _progress.Track("main", "Main");
        for (int i = 0; i < sums; i++)
        {
            if (Needed(i)) using (_progress.Making("main")) Pass(sum);
            _progress.Hit();
        }
        _progress.Track(null, null);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0.65)]
    public void Halfway_the_time_left_is_right_when_cheap_sounds_come_before_Mains(double needed)
    {
        Song(needed, whole: 0.2, own: 0.01, sum: 0.25, 50, 300, 400, 250);
        double end = _clock.Seconds;
        Assert.All(Said(end).Where(s => s.At > end * 0.3 && s.Is > 5), s => Assert.InRange(s.Said, s.Is * 0.7, s.Is * 1.33 + 1));
        Assert.Contains(_looks, l => l.At < end * 0.5 && l.Now.SecondsLeft is not null);
        Assert.Equal(_looks.Select(l => l.Now.Left).OrderDescending(), _looks.Select(l => l.Now.Left));
    }

    [Fact]
    public void An_export_that_waits_for_all_notes_has_its_own_sounds_still_to_make()
    {
        ExportProgress.Work first = new("fx", 20), rest = new("fx", 200, after: true), notes = new("synth", 100);
        _progress.Render(220, 100, new Dictionary<string, ExportProgress.Work> { ["kick"] = first, ["main"] = rest }, [notes]);
        _progress.Track("kick", "Kick");
        for (int i = 0; i < 20; i++) using (_progress.Making("kick")) Pass(0.25);
        _progress.Track("synth", "Synth");
        using (_progress.Waiting()) Render(4, Enumerable.Repeat((notes, 4.0, false), 100));
        _progress.Track("main", "Main");
        for (int i = 0; i < 200; i++) { using (_progress.Making("main")) Pass(0.25); _progress.Hit(); }
        double end = _clock.Seconds;
        Assert.All(Said(end).Where(s => s.At > 30 && s.Is > 5), s => Assert.InRange(s.Said, s.Is * 0.7, s.Is * 1.33 + 1));
    }

    /// <summary>
    /// A big song as three exports of it were measured: the export waits for all notes, those of one sound two at a time for the memory
    /// they need. Then come the tracks, each with sounds that take their own time and fewer of them than expected, then Main's.
    /// </summary>
    /// <param name="first">What the first sound of each drum lane took.</param>
    [Theory]
    [InlineData(1.07, 0.16, 0.17, 0.29, 1.11)]
    [InlineData(0.21, 0.19, 0.24, 0.23, 0.58)]
    [InlineData(0.33, 0.17, 0.29, 1.14, 0.15)]
    public void From_40_to_60_percent_of_a_big_export_the_time_left_is_right(params double[] first)
    {
        (string Key, int Planned, int Made, double Seconds)[] tracks =
        [
            ("m11", 49, 27, 0.255), ("m12", 21, 12, 0.119), ("m2", 26, 26, 0.118), ("m3", 167, 101, 0.27), ("m4", 217, 100, 0.132), ("m5", 207, 132, 0.323),
            ("m1", 235, 182, 0.223), ("m7", 113, 82, 0.144), ("m8", 57, 24, 0.109), ("m10", 371, 362, 0.347), ("main", 797, 659, 0.256),
        ];
        var sounds = new Dictionary<string, ExportProgress.Work>();
        for (int i = 0; i < first.Length; i++) sounds[$"drum{i}"] = new(i < 2 ? "band|eq|limiter" : "eq|limiter", 1);
        foreach (var (key, planned, _, _) in tracks) sounds[key] = new("eq|limiter", planned, after: key == "main");
        ExportProgress.Work many = new("synth", 844), heavy = new("synth", 230), late = new("synth", 51);
        _progress.Render(first.Length + tracks.Sum(t => t.Planned), 797, sounds, [many, heavy, late]);
        for (int i = 0; i < first.Length; i++)
        {
            _progress.Track($"drum{i}", "Drum");
            using (_progress.Making($"drum{i}")) Pass(first[i]);
            _progress.Hit();
        }
        _progress.Track("m11", "m11");
        using (_progress.Waiting())
        {
            Render(8, Enumerable.Range(0, 844).Select(i => (many, 1.85, i < 8)));
            Render(2, Enumerable.Repeat((heavy, 2.45, false), 115));
            Render(8, Enumerable.Repeat((heavy, 2.45, false), 115).Concat(Enumerable.Repeat((late, 1.65, false), 51)));
        }
        foreach (var (key, planned, made, seconds) in tracks)
        {
            if (key != "m11") _progress.Track(key, key);
            for (int i = 0; i < planned; i++)
            {
                if ((i + 1) * made / planned > i * made / planned) using (_progress.Making(key)) Pass(seconds);
                _progress.Hit();
            }
        }
        double end = _clock.Seconds;
        var said = Said(end);
        Assert.All(said.Where(s => s.At > end * 0.4 && s.At < end * 0.6), s => Assert.InRange(s.Said, s.Is * 0.7, s.Is * 1.33));
        Assert.True(said.Count(s => s.At > end * 0.4 && s.At < end * 0.6) > end * 0.2 * 4 - 3, "it says nothing for a while");
    }

    [Fact]
    public void Sounds_made_while_the_notes_render_are_not_added_to_them()
    {
        ExportProgress.Work sounds = new("fx", 100), notes = new("synth", 100);
        _progress.Render(100, 100, new Dictionary<string, ExportProgress.Work> { ["synth"] = sounds }, [notes]);
        _progress.Track("synth", "Synth");
        // One note a second; the export takes each as it comes and is done with it in half of that.
        for (int i = 0; i < 100; i++)
        {
            var note = _progress.Began(notes);
            if (i > 0) using (_progress.Making("synth")) Pass(0.5);
            using (_progress.Waiting()) Pass(i > 0 ? 0.5 : 1);
            _progress.Ended(note, made: true);
        }
        using (_progress.Making("synth")) Pass(0.5);
        double end = _clock.Seconds;
        Assert.All(Said(end).Where(s => s.At > 15 && s.Is > 10), s => Assert.InRange(s.Said, s.Is * 0.7, s.Is * 1.33 + 1));
    }

    [Fact]
    public void Files_are_counted_and_timed_by_those_before()
    {
        _progress.Begin(ExportStage.BackingUp, 100, later: 300);
        for (int i = 0; i < 100; i++) { Pass(0.1); _progress.Step(); }
        Assert.InRange(_looks[^1].Now.SecondsLeft!.Value, 27, 33);
        Assert.InRange(_looks[^1].Now.Fraction, 0.2, 0.3);
        _progress.Begin(ExportStage.Writing, 300);
        Pass(0.25);
        Assert.Equal((ExportStage.Writing, (int?)300), (_looks[^1].Now.Stage, _looks[^1].Now.Left));
        for (int i = 0; i < 300; i++) { Pass(0.1); _progress.Step(); }
        _progress.Finish();
        Assert.Equal(new(ExportStage.Writing, null, 0, null, 1), _progress.Now());
        Assert.Equal(_looks.Select(l => l.Now.Fraction).Order(), _looks.Select(l => l.Now.Fraction));
        Assert.All(Said(_clock.Seconds).Where(s => s.Is > 2), s => Assert.InRange(s.Said, s.Is * 0.8 - 1, s.Is * 1.2 + 1));
    }

    [Fact]
    public void A_short_job_says_no_time()
    {
        _progress.Begin(ExportStage.BackingUp, 10, later: 10);
        for (int i = 0; i < 10; i++) { Pass(0.05); _progress.Step(); }
        _progress.Begin(ExportStage.Writing, 10);
        for (int i = 0; i < 10; i++) { Pass(0.05); _progress.Step(); }
        Assert.All(_looks, l => Assert.Null(l.Now.SecondsLeft));
    }

    [Fact]
    public void Tracks_that_are_there_for_a_moment_only_are_not_named()
    {
        _progress.Render(1000, 10, NoSounds, []);
        _progress.Track("kick", "Kick");
        Pass(1);
        for (int i = 0; i < 6; i++) { _progress.Track($"t{i}", $"Track {i}"); Pass(0.25); }
        Pass(0.5);
        Assert.Equal(["Kick", "Track 5"], _looks.Select(l => l.Now.Track).Distinct());
    }

    [Fact]
    public void A_note_that_was_given_up_is_still_left()
    {
        var work = new ExportProgress.Work("synth", 3);
        _progress.Render(3, 3, NoSounds, [work]);
        var note = _progress.Began(work);
        Pass(2);
        _progress.Ended(note, made: false);
        Pass(1);
        Assert.Equal((3, 0), (_looks[^1].Now.Left!.Value, work.Done));
    }

    [Fact]
    public void Nothing_is_told_to_another_threads_export()
    {
        Assert.Null(ExportProgress.Current);
        using (_progress.OnThisThread())
        {
            Assert.Same(_progress, ExportProgress.Current);
            ExportProgress? other = _progress;
            var thread = new Thread(() => other = ExportProgress.Current);
            thread.Start();
            thread.Join();
            Assert.Null(other);
        }
        Assert.Null(ExportProgress.Current);
    }
}
