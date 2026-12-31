using System.Collections.Concurrent;

namespace AHS.Osu;

/// <summary>What an export is at, in the order it comes to it: a dry run up to the check, then a write, or a restore.</summary>
public enum ExportStage
{
    /// <summary>It works out what there is to do.</summary>
    Preparing,
    /// <summary>Sounds that are not there yet are made.</summary>
    Rendering,
    /// <summary>All sounds are there, and the hits get theirs.</summary>
    Collecting,
    /// <summary>The hitsound files are made of them.</summary>
    Mixing,
    /// <summary>The difficulties get the hitsounds, and what came out is looked at.</summary>
    Checking,
    BackingUp,
    Writing,
    Restoring,
}

/// <summary>
/// How far a dry run, a write or a restore is. The work itself only counts, without a lock and without telling anyone; whoever shows
/// it looks a few times a second (<see cref="Now"/>). What is left only goes down, to nothing at the end of its stage. The time left
/// is worked out from what each kind of work took so far in this run, and is there only once that says enough.
/// </summary>
/// <param name="time">The clock (null: the computer's).</param>
public sealed class ExportProgress(TimeProvider? time = null)
{
    /// <summary>One look at it.</summary>
    /// <param name="Track">The track it is at (null: none, or it was only there for a moment).</param>
    /// <param name="Left">Pieces of the stage still to do: sounds, hits or files (null: they are not counted).</param>
    /// <param name="SecondsLeft">Until all of it is done, about (null: not known yet).</param>
    /// <param name="Fraction">0 to 1, only up.</param>
    public sealed record Reading(ExportStage Stage, string? Track, int? Left, double? SecondsLeft, double Fraction);

    // What a piece is taken to need until one was measured, in seconds. Only the bar goes by these: the time left waits.
    private const double NoteGuess = 2, SoundGuess = 0.3, PlainGuess = 0.02, HitGuess = 1e-4, TakeGuess = 0.01, FileGuess = 0.012, CheckGuess = 0.005;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly long _start = (time ?? TimeProvider.System).GetTimestamp();

    private double Since(long then) => _time.GetElapsedTime(then).TotalSeconds;

    // ---- The export of this thread ---------------------------------------------------------------

    [ThreadStatic] private static ExportProgress? _current;

    /// <summary>The one the export on this thread is told to, however deep in it (null: this thread runs none. Playback makes sounds too, on threads of its own).</summary>
    public static ExportProgress? Current => _current;

    /// <summary>Until it is disposed, what this thread does is told here.</summary>
    public IDisposable OnThisThread() => new Here(this);

    private sealed class Here : IDisposable
    {
        private readonly ExportProgress? _before = _current;
        public Here(ExportProgress progress) => _current = progress;
        public void Dispose() => _current = _before;
    }

    // ---- Stages that go through pieces of one kind ------------------------------------------------

    private sealed class Part(ExportStage stage, int? pieces, int later, long began)
    {
        public ExportStage Stage => stage;
        public int? Pieces => pieces;
        /// <summary>Pieces of the same kind in the stages after it.</summary>
        public int Later => later;
        public long Began => began;
        public int Done;
    }

    private volatile Part _part = new(ExportStage.Preparing, null, 0, 0);
    private volatile bool _finished;

    /// <summary>The next stage begins.</summary>
    /// <param name="pieces">What it goes through (null: it is not counted).</param>
    /// <param name="later">How many pieces that take as long come in the stages after it.</param>
    public void Begin(ExportStage stage, int? pieces = null, int later = 0)
    {
        _part = new(stage, pieces, later, _time.GetTimestamp());
        Moved?.Invoke();
    }

    /// <summary>One piece of the stage is done (from any thread).</summary>
    public void Step()
    {
        Interlocked.Increment(ref _part.Done);
        Moved?.Invoke();
    }

    /// <summary>All of it is done.</summary>
    public void Finish()
    {
        _finished = true;
        Moved?.Invoke();
    }

    /// <summary>For tests: called at every change, on the thread that made it.</summary>
    internal Action? Moved { get; set; }

    // ---- Rendering ---------------------------------------------------------------------------------

    /// <summary>Sounds that take about as long as each other to make, and what one of them took so far.</summary>
    /// <param name="family">Others that are much like it: the same plug-ins with other settings (empty: no plug-in).</param>
    /// <param name="left">How many there are to make.</param>
    /// <param name="after">They are made when all others are there.</param>
    public sealed class Work(string family, int left, bool after = false)
    {
        private int _left = left, _done, _cold;
        private double _mean, _coldMean;

        public string Family => family;
        /// <summary>How many there were to make, as far as was known before.</summary>
        public int Planned { get; } = left;
        /// <summary>The export is through with them.</summary>
        internal bool Over;
        /// <summary>How many hits the export had gone through when it came to them (-1: not yet).</summary>
        internal int From { get => Volatile.Read(ref _from); set => Volatile.Write(ref _from, value); }
        private int _from = -1;
        public bool After => after;
        public int Left => Math.Max(0, Volatile.Read(ref _left));
        public int Done => Volatile.Read(ref _done) + Volatile.Read(ref _cold);
        /// <summary>Some are done that say what the others take.</summary>
        public bool Measured => Volatile.Read(ref _done) > 0;
        /// <summary>The export makes them itself, one after the other, not several at once beside it.</summary>
        public bool ByExport { get => Volatile.Read(ref _byExport); set => Volatile.Write(ref _byExport, value); }
        private bool _byExport;

        /// <summary>What one takes, in seconds, the latest ones counting most (0: none is done). The first one of a plug-in in a process counts only until there is another: loading takes longer.</summary>
        public double Seconds => Volatile.Read(ref _done) > 0 ? Volatile.Read(ref _mean) : Volatile.Read(ref _coldMean);

        /// <summary>What one took in all, in seconds: for sounds that differ in length, where the latest ones say little about the next.</summary>
        internal double Average => Done == 0 ? 0 : Volatile.Read(ref _all) / Done;
        private double _all;

        /// <summary>One more is made.</summary>
        /// <param name="cold">The plug-in was not loaded in this process before.</param>
        public void Made(double seconds, bool cold = false)
        {
            Interlocked.Decrement(ref _left);
            for (double all = Volatile.Read(ref _all); ;)
            {
                double was = Interlocked.CompareExchange(ref _all, all + seconds, all);
                if (was == all) break;
                all = was;
            }
            if (cold) Mean(ref _coldMean, seconds, Interlocked.Increment(ref _cold)); else Mean(ref _mean, seconds, Interlocked.Increment(ref _done));
        }

        private static void Mean(ref double mean, double seconds, int count)
        {
            while (true)
            {
                double before = Volatile.Read(ref mean);
                if (Interlocked.CompareExchange(ref mean, count == 1 ? seconds : before + (seconds - before) * Math.Max(1.0 / count, 0.15), before) == before) return;
            }
        }

        /// <summary>One less is left.</summary>
        internal void Less() => Interlocked.Decrement(ref _left);

        /// <summary>No more than so many are left: some were not needed after all.</summary>
        public void AtMost(int most)
        {
            for (int now = Volatile.Read(ref _left); now > most;)
            {
                int was = Interlocked.CompareExchange(ref _left, most, now);
                if (was == now) return;
                now = was;
            }
        }
    }

    /// <summary>A note being rendered beside the export.</summary>
    public sealed class Running(Work work, long began)
    {
        public Work Work => work;
        internal long Began => began;
    }

    private sealed class Renders(int hits, int files, IReadOnlyDictionary<string, Work> sounds, IReadOnlyList<Work> notes, long began)
    {
        public int Hits = hits;
        public int Files => files;
        public IReadOnlyDictionary<string, Work> Sounds => sounds;
        public IReadOnlyList<Work> Notes => notes;
        public long Began => began;
        public int Passed;
        /// <summary>Taking over a note that was rendered beside the export.</summary>
        public readonly Work Taken = new("", 0);
        /// <summary>A sound nobody expected.</summary>
        public readonly Work More = new("", 0);
        /// <summary>What the export's own thread has spent on what is timed (<see cref="Time"/>), and when that which it is at began (0: none).</summary>
        public long Timed, At;
        /// <summary>What of it was spent waiting for notes, and when the wait it is in began (0: none).</summary>
        public long Waited, WaitAt;
        /// <summary>Of the tracks it is through with: the sounds expected, and those that had to be made. Different notes can come out as one sound.</summary>
        public int Expected, Needed;
    }

    private volatile Renders? _renders;
    private readonly ConcurrentDictionary<Running, bool> _running = new();

    /// <summary>The sounds of the hits are made from here on.</summary>
    /// <param name="hits">How many hits there are to go through.</param>
    /// <param name="files">About how many hitsound files they make.</param>
    /// <param name="sounds">Sounds the export makes itself, by the track they are of.</param>
    /// <param name="notes">The synths' notes that are rendered for it.</param>
    public void Render(int hits, int files, IReadOnlyDictionary<string, Work> sounds, IReadOnlyList<Work> notes)
    {
        _renders = new(hits, files, sounds, notes, _time.GetTimestamp());
        (_key, _track) = (null, null);          // the tracks were gone through before, to see what there is to make
        Begin(ExportStage.Rendering);
    }

    /// <summary>A hit has its sound (on the export's thread).</summary>
    public void Hit()
    {
        if (_renders is not { } r) return;
        Volatile.Write(ref r.Passed, r.Passed + 1);
        Moved?.Invoke();
    }

    /// <summary>There turn out to be fewer hits to go through.</summary>
    public void Fewer(int hits) { if (_renders is { } r && hits > 0) Volatile.Write(ref r.Hits, r.Hits - hits); }

    /// <summary>A note is being rendered beside the export; until it is told to have ended (<see cref="Ended"/>).</summary>
    public Running Began(Work work)
    {
        var running = new Running(work, _time.GetTimestamp());
        _running[running] = true;
        return running;
    }

    /// <summary>It is rendered, or was given up.</summary>
    public void Ended(Running note, bool made, bool cold = false)
    {
        if (!_running.TryRemove(note, out _) || !made) return;
        note.Work.Made(Since(note.Began), cold);
        Moved?.Invoke();
    }

    private volatile string? _track;
    private string? _key;

    /// <summary>The key of a track's sounds with only its own devices, which are made after its whole ones and take a different time.</summary>
    public static string OwnKey(string track) => track + "|own";

    /// <summary>The export is through with these sounds: what was expected and not needed is not left.</summary>
    private static void Close(Renders r, string key)
    {
        if (r.Sounds.GetValueOrDefault(key) is not { Over: false } work) return;
        work.Over = true;
        work.AtMost(0);
        if (work.After) return;
        Volatile.Write(ref r.Needed, r.Needed + work.Done);
        Volatile.Write(ref r.Expected, r.Expected + work.Planned);
    }

    /// <summary>The export comes to a track; what was expected of the one before and was not needed is not left.</summary>
    /// <param name="key">As in <see cref="Render"/> (null: it is through with all of them).</param>
    public void Track(string? key, string? name)
    {
        if (_renders is { } r)
        {
            if (_key is { } before) { Close(r, before); Close(r, OwnKey(before)); }
            if (key is null) foreach (var note in r.Notes) note.AtMost(0);
            else if (r.Sounds.GetValueOrDefault(key) is { } work) work.From = r.Passed;
        }
        (_key, _track) = (key, name);
        Moved?.Invoke();
    }

    /// <summary>Times one of the sounds the export makes itself for a track.</summary>
    public IDisposable? Making(string key)
    {
        if (_renders is not { } r) return null;
        if (_key is { } track && key.Equals(OwnKey(track), StringComparison.OrdinalIgnoreCase)) Close(r, track);
        return new Timed(this, r, r.Sounds.GetValueOrDefault(key) ?? r.More);
    }
    /// <summary>One of them is made, from any thread and not timed.</summary>
    public void Made(string key)
    {
        if (_renders?.Sounds.GetValueOrDefault(key) is not { } work) return;
        work.Less();
        Moved?.Invoke();
    }
    /// <summary>Times the taking over of a note.</summary>
    public IDisposable? Taking() => _renders is { } r ? new Timed(this, r, r.Taken) : null;
    /// <summary>The export waits for a note: that is nobody's time.</summary>
    public IDisposable? Waiting() => _renders is { } r ? new Timed(this, r, null) : null;
    /// <summary>A note the export renders itself.</summary>
    public IDisposable? Rendering(Work note) => _renders is { } r ? new Timed(this, r, note) : null;

    /// <summary>What the export's thread does until this is disposed, less what is timed inside it.</summary>
    private sealed class Timed : IDisposable
    {
        [ThreadStatic] private static Timed? _outer;
        private readonly ExportProgress _progress;
        private readonly Renders _renders;
        private readonly Work? _work;
        private readonly Timed? _around = _outer;
        private readonly long _began;
        private double _inside;

        public Timed(ExportProgress progress, Renders renders, Work? work)
        {
            (_progress, _renders, _work, _began) = (progress, renders, work, progress._time.GetTimestamp());
            if (_around is null) Volatile.Write(ref renders.At, _began);
            if (work is null) Volatile.Write(ref renders.WaitAt, _began);
            _outer = this;
        }

        public void Dispose()
        {
            _outer = _around;
            double all = _progress.Since(_began);
            if (_around is not null) _around._inside += all;
            else
            {
                Volatile.Write(ref _renders.Timed, _renders.Timed + (long)(all * TimeSpan.TicksPerSecond));
                Volatile.Write(ref _renders.At, 0);
            }
            if (_work is null)
            {
                Volatile.Write(ref _renders.Waited, _renders.Waited + (long)(all * TimeSpan.TicksPerSecond));
                Volatile.Write(ref _renders.WaitAt, 0);
            }
            _work?.Made(all - _inside);
            _progress.Moved?.Invoke();
        }
    }

    // ---- A look at it --------------------------------------------------------------------------------

    /// <summary>The time left follows a new estimate within some seconds, more of them the longer it is, so that it does not jump with every sound.</summary>
    private static double Smooth(double seconds) => Math.Clamp(seconds / 10, 1.5, 8);
    /// <summary>How many notes are rendered at once changes as they begin and end: taken over as many seconds.</summary>
    private const double SmoothRunning = 5;

    private Part? _seen;
    private long _looked;
    private int? _left;
    private string? _named, _next;
    private double _fraction, _atOnce, _ran, _ranOver;
    private double? _seconds;

    /// <summary>Where it is now. For one that asks again and again: what is shown follows from what was before.</summary>
    public Reading Now()
    {
        var part = _part;
        var renders = _renders;
        long now = _time.GetTimestamp();
        double passed = _looked == 0 ? 0 : _time.GetElapsedTime(_looked, now).TotalSeconds;
        _looked = now;
        if (!ReferenceEquals(part, _seen)) (_seen, _left) = (part, null);
        if (_finished)
        {
            _fraction = 1;
            return new(part.Stage, null, part.Pieces is null ? null : 0, null, 1);
        }

        var stage = part.Stage;
        int? left = part.Pieces - Volatile.Read(ref part.Done);
        double known = 0, unknown = 0;
        bool measured = false;
        if (stage == ExportStage.Rendering && renders is not null)
        {
            int make = renders.Notes.Sum(w => w.Left) + renders.Sounds.Values.Sum(w => w.Left);
            if (make == 0) stage = ExportStage.Collecting;
            left = make > 0 ? make : renders.Hits - Volatile.Read(ref renders.Passed);
            (known, unknown, measured) = Rest(renders, passed);
        }
        else if (part.Pieces is { } pieces && pieces > 0)
        {
            int done = Volatile.Read(ref part.Done);
            double spent = Since(part.Began), all = (Math.Max(0, pieces - done) + part.Later) * (done > 0 ? spent / done : FileGuess);
            measured = done >= 5 && spent >= 2;
            if (measured) known = all; else unknown = all;
            if (stage == ExportStage.Mixing) unknown += pieces * CheckGuess;
        }
        // From one stage of the rendering to the next the count is of something else.
        if (left is { } count) left = _counted == stage && _left is { } before ? Math.Min(before, Math.Max(0, count)) : Math.Max(0, count);
        (_counted, _left) = (stage, left);

        // A track that is only there for a moment is not named: they would fly by.
        string? track = stage is ExportStage.Rendering or ExportStage.Collecting ? _track : null;
        if (track is null || track == _next || _named is null) _named = track;
        _next = track;

        // Half of it may be a guess once it has gone on for a while.
        double since = renders is null || part.Stage != ExportStage.Rendering ? Since(part.Began) : Since(renders.Began);
        double? seconds = measured && known > 0 && unknown <= known * (since < 30 ? 1 / 3.0 : 1) ? known + unknown : null;
        if (seconds is not { } estimate) _seconds = stage == ExportStage.Checking || _seconds is null ? null : Math.Max(0, _seconds.Value - passed);
        else if (_seconds is not { } last) _seconds = estimate;
        else
        {
            double due = Math.Max(0, last - passed);
            _seconds = due + (estimate - due) * (1 - Math.Exp(-passed / Smooth(estimate)));
        }

        double gone = Since(_start), rest = known + unknown + (stage == ExportStage.Checking ? gone * 0.05 : 0);
        if (stage != ExportStage.Preparing && gone + rest > 0) _fraction = Math.Max(_fraction, Math.Min(0.99, gone / (gone + rest)));
        return new(stage, _named, left, _seconds, _fraction);
    }

    private ExportStage _counted;

    /// <summary>What one piece takes: as those done, else as others that are much like it; else a guess, by all others, which is not known.</summary>
    private static (double Seconds, bool Known) Of(Work work, IReadOnlyCollection<Work> all, double guess)
    {
        if (work.Measured) return (work.Seconds, true);
        var like = all.Where(w => w.Measured && w.Family == work.Family).ToList();
        if (like.Count > 0) return (like.Average(w => w.Seconds), true);
        if (work.Done > 0) return (work.Seconds, false);
        var done = all.Where(w => w.Done > 0).ToList();
        return (done.Count > 0 ? done.Average(w => w.Seconds) : guess, false);
    }

    /// <summary>
    /// What one of the sounds the export makes itself takes. Each track's differ, so its first ones count together with those of the
    /// other tracks through the same plug-ins.
    /// </summary>
    private static (double Seconds, bool Known) OfSounds(Work work, IReadOnlyCollection<Work> all)
    {
        var others = all.Where(w => w != work && w.Done > 0 && w.Family == work.Family).ToList();
        // A bus's plug-ins are the last ones of the sounds that go through it.
        if (others.Count == 0 && work.Family.Length > 0) others = [.. all.Where(w => w != work && w.Done > 0 && w.Family.EndsWith("|" + work.Family, StringComparison.OrdinalIgnoreCase))];
        int made = others.Sum(w => w.Done);
        // A track's very first sound can take many times as long as those after it: among few, a quick one counts.
        double like = made == 0 ? 0 : made >= Few ? others.Sum(w => w.Average * w.Done) / made : Quick([.. others.Select(w => w.Average).Order()]);
        if (made > 0) return ((work.Average * work.Done + like * Few) / (work.Done + Few), true);
        if (work.Done > 0) return (work.Average, true);
        // Without a plug-in it takes next to nothing: those with one say nothing about it, nor it about them.
        if (work.Family.Length == 0) return (PlainGuess, false);
        var done = all.Where(w => w.Done > 0 && w.Family.Length > 0).Select(w => w.Average).Order().ToList();
        return (done.Count > 0 ? Quick(done) : SoundGuess, false);
    }

    /// <summary>So many sounds say what the others take.</summary>
    private const int Few = 20;

    /// <summary>A quarter of them take less.</summary>
    private static double Quick(IReadOnlyList<double> sorted)
    {
        double at = (sorted.Count - 1) / 4.0;
        int i = (int)at;
        return sorted[i] + (sorted[Math.Min(i + 1, sorted.Count - 1)] - sorted[i]) * (at - i);
    }

    /// <summary>The seconds from here to the end of a dry run while its sounds are made: what goes by measured pieces, and what is a guess.</summary>
    private (double Known, double Unknown, bool Measured) Rest(Renders r, double passed)
    {
        var running = _running.Keys.Select(x => (x.Work, Ran: Since(x.Began))).ToList();
        _atOnce = _atOnce == 0 ? running.Count : _atOnce + (running.Count - _atOnce) * (1 - Math.Exp(-passed / SmoothRunning));

        if (running.Count > 0) (_ranOver, _ran) = (_ranOver + passed, _ran + passed * running.Count);

        // The notes rendered beside the export, several at once; the ones it renders itself. Some sounds need so much memory that few
        // of their notes run at once: that says nothing about those that come after them, which go by how many ran on average.
        double usual = Math.Max(_atOnce, _ranOver > 0 ? _ran / _ranOver : 0);
        double beside = 0, later = 0, besideGuessed = 0, longest = 0, own = 0, ownGuessed = 0, last = 0, lastGuessed = 0;
        var notes = r.Notes;
        foreach (var work in notes)
        {
            if (work.Left == 0) continue;
            var (seconds, sure) = Of(work, notes, NoteGuess);
            var mine = running.Where(x => x.Work == work).ToList();
            // One that runs longer than expected shows what the others may take, and is not done any moment.
            if (!sure && mine.Count > 0) seconds = Math.Max(seconds, mine.Max(x => x.Ran));
            double all = Math.Max(0, work.Left - mine.Count) * seconds;
            foreach (var (_, ran) in mine)
            {
                double more = Math.Max(seconds - ran, ran / 4);
                all += more;
                longest = Math.Max(longest, more);
            }
            if (work.ByExport) { own += all; if (!sure) ownGuessed += all; }
            else
            {
                if (mine.Count > 0) beside += all; else later += all;
                if (!sure) besideGuessed += all;
            }
        }
        if (beside + later > 0)
        {
            double share = besideGuessed / (beside + later);
            beside = Math.Max(beside / Math.Max(1, _atOnce) + later / Math.Max(1, usual), longest);
            besideGuessed = beside * share;
        }

        // The export's own thread, one sound after the other.
        var sounds = r.Sounds.Values.ToList();
        int gone = Volatile.Read(ref r.Passed);
        // Some of the sounds expected are not needed: as many as in the tracks before, as far as there were any.
        double needed = Math.Min(1, (1 + (Volatile.Read(ref r.Needed) + 0.7 * Few) / (Volatile.Read(ref r.Expected) + Few)) / 2);
        foreach (var work in sounds)
        {
            if (work.Left == 0) continue;
            var (seconds, sure) = OfSounds(work, sounds);
            double all = work.Left * seconds * needed;
            // A bus goes through its moments one by one: the further it is, the more those say how many it has yet to make.
            if (work.After && work.From >= 0 && gone > work.From)
            {
                double steps = Math.Max(0, r.Hits - gone), through = Math.Sqrt((gone - work.From) / (gone - work.From + steps));
                double expected = Math.Clamp(work.Planned * needed - work.Done, 0, work.Left), going = Math.Min(work.Left, (double)work.Done / (gone - work.From) * steps);
                all = seconds * (expected * (1 - through) + going * through);
            }
            if (work.After) { last += all; if (!sure) lastGuessed += all; }
            else { own += all; if (!sure) ownGuessed += all; }
        }
        own += notes.Sum(w => w.Left) * (r.Taken.Done > 0 ? r.Taken.Seconds : TakeGuess);
        long at = Volatile.Read(ref r.At);
        double busy = Since(r.Began) - Volatile.Read(ref r.Timed) / (double)TimeSpan.TicksPerSecond - (at == 0 ? 0 : Since(at));
        double hits = Math.Max(0, r.Hits - gone) * (gone >= 50 ? Math.Max(0, busy) / gone : HitGuess);
        own += hits;
        if (gone < 50) ownGuessed += hits;

        double files = r.Files * (FileGuess + CheckGuess);
        // Beside the notes it gets on with its own as far as it did until now: not while it waits for them. What is left of its own then comes after them.
        long waitAt = Volatile.Read(ref r.WaitAt);
        double since = Since(r.Began), waited = since <= 0 ? 0 : Math.Clamp((Volatile.Read(ref r.Waited) / (double)TimeSpan.TicksPerSecond + (waitAt == 0 ? 0 : Since(waitAt))) / since, 0, 1);
        double then = Math.Max(0, own - beside * (1 - waited));
        double total = beside + then + last, guessed = besideGuessed + (own > 0 ? ownGuessed * then / own : 0) + lastGuessed;
        bool measured = since >= 3 && (notes.Sum(w => w.Done) + sounds.Sum(w => w.Done) >= 3 || notes.All(w => w.Left == 0) && sounds.All(w => w.Left == 0) && gone >= 50);
        return (total - guessed, guessed + files, measured);
    }
}
