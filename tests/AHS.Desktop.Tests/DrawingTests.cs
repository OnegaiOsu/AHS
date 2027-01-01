using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using AHS.Core.Automation;
using AHS.Core.Drums;
using AHS.Core.Refinement;
using AHS.Desktop.Midi;
using AHS.Desktop.Timeline;
using AHS.Osu;
using AHS.Server;
using SkiaSharp;

namespace AHS.Desktop.Tests;

/// <summary>The timeline and the piano roll draw only what changed, and always what is there now.</summary>
public sealed class DrawingTests
{
    /// <summary>What this thread has made meanwhile, bytes.</summary>
    private static long Made(Action work)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        work();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    /// <summary>How often each kind of control made its drawing anew meanwhile.</summary>
    private static Dictionary<string, int> Painted(Action work)
    {
        var times = new Dictionary<string, int>();
        SkiaControl.Painted = c => times[c.GetType().Name] = times.GetValueOrDefault(c.GetType().Name) + 1;
        try { work(); } finally { SkiaControl.Painted = null; }
        return times;
    }

    private static string Said(Dictionary<string, int> times) => string.Join(", ", times.OrderBy(t => t.Key).Select(t => $"{t.Key} {t.Value}"));

    /// <summary>Many short notes: a scale up and down, so many a second.</summary>
    private static List<MidiNote> Scale(int count, double apart = 0.1) =>
        [.. Enumerable.Range(0, count).Select(i => new MidiNote(i * apart, apart * 1.6, 48 + Math.Abs(i % 24 - 12), 0.3 + 0.1 * (i % 7)))];

    /// <summary>A window with a clip open in the piano roll.</summary>
    private static Desk Open(MidiClip clip, double scale = 1)
    {
        PianoRoll.Hearing = false;
        PianoRoll.Chord = Chords.Single;
        var d = new Desk(height: 1300, midiTracks: 1);
        d.Window.SetRenderScaling(scale);
        d.Editing.SetGrid(4, triplets: false, snap: true);
        string track = d.Studio.Midi.Tracks[0].Id;
        d.Studio.Midi.SetClips(track, [clip]);
        d.Timeline.SelectTrack(MidiStore.LaneOf(track));
        d.Studio.Midi.Selected = (track, clip.Id);
        d.Window.ProjectView!.Detail.Show(device: false);
        Ui.Pump(300);
        return d;
    }

    private static PianoRoll Roll(Desk d) => d.Seen<PianoRoll>().Single();

    // ---- The piano roll while the song plays -------------------------------------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public void While_it_plays_the_piano_roll_draws_only_the_playhead(double loop) => Ui.Run(() =>
    {
        using var d = Open(new MidiClip("c1", 0, 60, Scale(loop > 0 ? 80 : 600), loop));
        d.Timeline.View.Follow = false;
        var roll = Roll(d);
        double from = roll.Start + 0.5, step = (roll.End - roll.Start - 1) / 60;
        roll.ShowPlayhead(from);
        Ui.Pump();
        var painted = Painted(() => { for (int i = 1; i <= 30; i++) { roll.ShowPlayhead(from + i * step); Ui.Pump(); } });
        long made = Made(() => { for (int i = 31; i <= 60; i++) { roll.ShowPlayhead(from + i * step); Ui.Pump(); } }) / 30;
        Console.WriteLine($"piano roll, {(loop > 0 ? "a clip that loops" : "600 notes")}, 30 frames: drawn anew {Said(painted)}; {made >> 10} KB a frame");
        foreach (string still in new[] { nameof(PianoRoll), nameof(ClipRuler), nameof(ClipOverview), nameof(VelocityLane) })
            Assert.Equal(0, painted.GetValueOrDefault(still));
        Assert.InRange(made, 0, 60 << 10);
    });

    // ---- The timeline ------------------------------------------------------------------------------------

    /// <summary>A lane with very many hits, and a MIDI track with very many notes.</summary>
    private static Desk Full()
    {
        var d = new Desk(height: 1100, midiTracks: 1, project: r => r.Corrections["kick"] = new LaneCorrections { Hits = [.. Enumerable.Range(0, 20_000).Select(i => new PlacedHit(i * 0.003, 0.8))] });
        d.Studio.Midi.SetClips(d.Studio.Midi.Tracks[0].Id, [new MidiClip("c1", 0, 60, Scale(20_000, 0.003))]);
        d.Timeline.View.Set(10, 400);
        Ui.Pump(300);
        return d;
    }

    [Fact]
    public void A_timeline_drawn_again_as_it_was_works_nothing_out_anew() => Ui.Run(() =>
    {
        using var d = Full();
        d.Timeline.Redraw();
        Ui.Pump();
        var clock = Stopwatch.StartNew();
        long made = Made(() => { for (int i = 0; i < 20; i++) { d.Timeline.Redraw(); Ui.Pump(); } }) / 20;
        Console.WriteLine($"timeline, 20000 hits and 20000 notes, drawn again as it was: {made >> 10} KB and {clock.Elapsed.TotalMilliseconds / 20:0.0} ms each");
        Assert.InRange(made, 0, 400 << 10);
    });

    [Fact]
    public void A_drag_over_the_timeline_looks_at_no_file() => Ui.Run(() =>
    {
        using var d = new Desk();
        TrackGroups.Save(d.Project, [new TrackGroup("g1", "Drums", ["kick", "snare"])]);
        d.Editing.Muted.Add("group:g1");
        d.Editing.Toggle(d.Editing.Muted, "hat");
        d.Studio.Changed();
        Ui.Pump(600);
        var track = d.Row("kick").Track;
        var before = Shot(d, track);
        // Out of its sight: whoever looks finds no groups, and the kick is not muted any more.
        string file = Path.Combine(d.Folder, TrackGroups.FileName);
        File.Move(file, file + ".away");
        try
        {
            d.Editing.Dragging = (0.01, false);
            d.Editing.Dragging = null;
            d.Timeline.Redraw();
            Assert.Equal(before, Shot(d, track));
        }
        finally { File.Move(file + ".away", file); }
    });

    // ---- A long curve ------------------------------------------------------------------------------------

    /// <summary>A lane with a curve of so many points, zoomed in on.</summary>
    private static (Desk Desk, AutomationTrack Curve) Curve(int points)
    {
        var d = new Desk();
        d.PutCurve("kick", "Volume", [.. Enumerable.Range(0, points).Select(i => new AutomationPoint(i * 60.0 / points, 50 + 40 * Math.Sin(i * 0.05)))]);
        d.Editing.AutomationShown.Add("kick");
        d.Timeline.Rebuild();
        d.Timeline.View.Set(20, 400);
        Ui.Pump(300);
        return (d, d.Timeline.CurveOf("kick")!);
    }

    [Fact]
    public void Pointing_at_a_long_curve_copies_nothing() => Ui.Run(() =>
    {
        var (d, curve) = Curve(50_000);
        using var _ = d;
        void Point() { for (int i = 0; i < 100; i++) curve.Drag(new Point(100 + i * 5, 2)); }
        Point();
        var clock = Stopwatch.StartNew();
        long made = Made(Point) / 100;
        Console.WriteLine($"a curve of 50000 points, each move over it: {made} bytes and {clock.Elapsed.TotalMilliseconds / 100:0.000} ms");
        Assert.InRange(made, 0, 2000);
    });

    [Fact]
    public void Drawing_a_long_curve_makes_only_what_shows() => Ui.Run(() =>
    {
        var (d, curve) = Curve(50_000);
        using var _ = d;
        curve.InvalidateVisual();
        Ui.Pump();
        var clock = Stopwatch.StartNew();
        long made = Made(() => { for (int i = 0; i < 20; i++) { d.Timeline.View.Set(20 + i * 0.1, 400); Ui.Pump(); } }) / 20;
        Console.WriteLine($"a curve of 50000 points scrolled over: {made >> 10} KB and {clock.Elapsed.TotalMilliseconds / 20:0.0} ms each");
        Assert.InRange(made, 0, 700 << 10);
    });

    [Fact]
    public void Pointing_at_a_curve_looks_at_no_file() => Ui.Run(() =>
    {
        var (d, curve) = Curve(4);
        using var _ = d;
        d.Studio.History.Stop();
        Ui.Pump(100);
        var at = new Point(d.Timeline.View.X(30), 0);
        for (double y = 0; y < curve.Bounds.Height && curve.Label is null; y++) curve.Drag(at = at.WithY(y));
        string? says = curve.Label;
        Assert.NotNull(says);
        curve.Drag(new Point(5, 5));
        Assert.Null(curve.Label);
        string file = Path.Combine(d.Folder, AutomationFile.DefaultName);
        File.Move(file, file + ".away");
        try { curve.Drag(at); Assert.Equal(says, curve.Label); }
        finally { File.Move(file + ".away", file); }
    });

    // ---- What is kept is never an old one ------------------------------------------------------------------

    /// <summary>The window shows what it would show if nothing were kept. Returns what it shows.</summary>
    private static byte[] Fresh(Desk d, Control of, string after)
    {
        var shown = Shot(d, of);
        void All() { foreach (var c in d.Seen<SkiaControl>().ToList()) c.InvalidateVisual(); }
        SkiaControl.Afresh = true;
        try
        {
            All();
            var fresh = Shot(d, of);
            // Where only a strip of the window is drawn again, the smoothed edge of a note cut by the strip comes out a few steps lighter or darker.
            Assert.Equal(shown.Length, fresh.Length);
            int[] off = [.. shown.Zip(fresh, (a, b) => Math.Abs(a - b)).Where(x => x > 2)];
            Assert.True(off.Length <= 200 && off.All(x => x <= 16), $"An old drawing shows after: {after} ({off.Length} values, off by up to {off.DefaultIfEmpty().Max()})");
        }
        finally { SkiaControl.Afresh = false; All(); }
        return shown;
    }

    /// <summary>Each of these changes shows at once, and nothing of before is left.</summary>
    private static void Each(Desk d, Func<Control> of, params (string What, Action Change)[] changes)
    {
        var before = Fresh(d, of(), "nothing");
        foreach (var (what, change) in changes)
        {
            change();
            Ui.Pump(30);
            var now = Fresh(d, of(), what);
            Assert.False(before.AsSpan().SequenceEqual(now), $"Nothing shows of: {what}");
            before = now;
        }
    }

    [Fact]
    public void Every_change_shows_in_the_timeline_at_once() => Ui.Run(() =>
    {
        using var d = new Desk(height: 1100, midiTracks: 2, project: p => p.NoStems = true);
        var (midi, editing, view, history) = (d.Studio.Midi, d.Editing, d.Timeline.View, d.Studio.History);
        var (one, two) = (midi.Tracks[0].Id, midi.Tracks[1].Id);
        midi.SetClips(one, [new MidiClip("c1", 2, 8, Scale(80)), new MidiClip("c2", 12, 9, Scale(30), 2.5)]);
        midi.SetClips(two, [new MidiClip("c1", 1.3, 20, Scale(300, 0.06))]);
        view.Set(1.9, 90);
        Ui.Pump(1500);
        history.Reset();
        Each(d, () => d.Timeline,
            ("a scroll", () => view.Set(2.4, 90)),
            ("a zoom", () => view.Set(2.4, 120)),
            ("another grid", () => editing.SetGrid(3, triplets: true, snap: true)),
            ("a hit added", () => editing.AddHit("kick", 3.3)),
            ("a hit moved", () => editing.MoveHit("snare", 4.5, 4.75, false)),
            ("a hit in the hand", () => { editing.MovingHit = ("kick", 4, 4.3); d.Timeline.Redraw(); }),
            ("a hit let go", () => { editing.MovingHit = null; d.Timeline.Redraw(); }),
            ("a selection", () => editing.Select(new Span(4, 7), ["kick", "snare", MidiStore.LaneOf(one)])),
            ("a selection dragged", () => editing.Dragging = (0.6, false)),
            ("a selection dragged on", () => editing.Dragging = (0.9, false)),
            ("a selection dropped", () => { editing.Dragging = null; editing.Drop(1, false); }),
            ("undo", () => Assert.True(history.Undo())),
            ("no selection", () => editing.Select(null, null)),
            ("a track off", () => editing.Toggle(editing.Muted, "hat")),
            ("a track solo", () => editing.Toggle(editing.Soloed, "kick")),
            ("no track solo", () => editing.Toggle(editing.Soloed, "kick")),
            ("a clip selected", () => midi.Selected = (one, "c1")),
            ("two clips selected", () => midi.Pick([(one, "c1"), (two, "c1")], (one, "c1"))),
            ("clips dragged", () => midi.Dragging = (0.7, false)),
            ("clips copied", () => midi.Dragging = (0.7, true)),
            ("clips let go", () => midi.Dragging = null),
            ("a clip's note", () => midi.SetClip(one, midi.Clip(one, "c1")! with { Notes = [new(0.5, 2, 70, 1)] })),
            ("a clip's name", () => midi.SetClip(one, midi.Clip(one, "c1")! with { Name = "Lead" })),
            ("a MIDI track's colour", () => { midi.SetColour(one, "#3070F0"); d.Timeline.Rebuild(); }),
            ("a MIDI track off", () => { midi.Mute(two); d.Timeline.Rebuild(); }),
            ("a loop", () => editing.SetLoop(new Span(4, 6))),
            ("the start elsewhere", () => d.StartAt(5)),
            ("no waveforms", () => d.Timeline.SetWaveformsShown(false)),
            ("waveforms", () => d.Timeline.SetWaveformsShown(true)),
            ("a taller window", () => { d.Window.Height += 60; d.Window.Width -= 90; Ui.Pump(50); }),
            ("a folded group", () => { TrackGroups.Save(d.Project, [new TrackGroup("g1", "Group", ["kick", "hat"], Folded: true)]); d.Studio.Changed(); d.Timeline.Rebuild(); }),
            ("the group off", () => editing.Toggle(editing.Muted, "group:g1")),
            ("a hit in the folded group", () => editing.AddHit("kick", 5.55)),
            ("its automation", () => { editing.AutomationShown.Add("group:g1"); d.Timeline.Rebuild(); }),
            ("its curve", () => { d.PutCurve("group:g1", "Volume", new(3, 30), new(5, 90), new(5, 40)); d.Studio.Changed(); }),
            ("a hit under its curve", () => editing.AddHit("kick", 6.55)),
            ("its curve further on", () => { d.PutCurve("group:g1", "Volume", new(3, 30), new(6, 90)); d.Studio.Changed(); }),
            ("the group open", () => { TrackGroups.Save(d.Project, [new TrackGroup("g1", "Group", ["kick", "hat"])]); d.Studio.Changed(); d.Timeline.Rebuild(); }));
    });

    [Fact]
    public void Every_change_of_a_curve_shows_at_once() => Ui.Run(() =>
    {
        var (d, curve) = Curve(2000);
        using var _ = d;
        var history = d.Studio.History;
        history.Reset();
        AutomationTrack Now() => d.Timeline.CurveOf("kick")!;
        void Put(params AutomationPoint[] points) { history.Commit(); d.PutCurve("kick", "Volume", points); d.Studio.Changed(); }
        Each(d, Now,
            ("a scroll", () => d.Timeline.View.Set(21.03, 400)),
            ("another curve", () => Put(new(20, 20), new(22, 90), new(22, 40), new(60, 100))),
            ("a zoom", () => d.Timeline.View.Set(21.03, 300)),
            ("a point pointed at", () => Point(d, Now(), 22)),
            ("a point pressed and moved", () => { var at = Spot(d, Now(), 22); Now().Press(at, 1); Now().Drag(at + new Point(40, 9)); }),
            ("a point let go", () => { Now().Release(); Now().Drag(new Point(3, 3)); }),
            ("undo", () => Assert.True(history.Undo())),
            ("no curve", () => Put()),
            ("undo of that", () => Assert.True(history.Undo())));
    });

    /// <summary>Where the curve's point at a time is drawn: found by pointing at it.</summary>
    private static Point Spot(Desk d, AutomationTrack curve, double time)
    {
        double x = d.Timeline.View.X(time);
        curve.Drag(new Point(-50, 0));
        for (double y = 0; y < curve.Bounds.Height; y++) { curve.Drag(new Point(x, y)); if (curve.Label is not null) return new Point(x, y + 4); }
        throw new InvalidOperationException($"No point at {time}.");
    }
    private static void Point(Desk d, AutomationTrack curve, double time) => curve.Drag(Spot(d, curve, time));

    /// <summary>The playhead goes over the notes and back, leaves nothing behind, and lights what sounds; so after each change too.</summary>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(1.25, 0)]
    [InlineData(1, 2.5)]
    public void The_piano_roll_shows_what_sounds_and_every_change_at_once(double scale, double loop) => Ui.Run(() =>
    {
        using var d = Open(new MidiClip("c1", 4, 8, [.. Scale(40), new(1, 5, 52, 0.9), new(2, 3, 53, 0.4)], loop), scale);
        d.Timeline.View.Follow = false;
        PianoRoll Now() => Roll(d);
        string track = d.Studio.Midi.Tracks[0].Id;
        Control All() => d.Seen<PianoRollView>().Single();
        var playhead = Held(d, Now());
        void Notes(Func<List<MidiNote>, List<MidiNote>> change) { var c = d.Studio.Midi.Clip(track, "c1")!; d.Studio.Midi.SetClip(track, c with { Notes = change([.. c.Notes]) }); }
        for (double t = 3.9; t < 12.2; t += 0.27) { playhead(t); Fresh(d, All(), $"the playhead at {t:0.00}"); }
        var changes = new (string, Action)[]
        {
            ("a jump back", () => playhead(5.33)),
            ("a step", () => playhead(5.36)),
            ("a note under the playhead", () => Notes(n => [.. n, new(0.5, 6, 56, 1)])),
            ("that note gone", () => Notes(n => n[..^1])),
            ("a selection", () => Now().SelectNotes([3, 40])),
            ("a scroll", () => Now().ScrollBy(40)),
            ("a zoom", () => Now().ZoomBy(0.7, 300)),
            ("a grid", () => d.Editing.SetGrid(1, triplets: false, snap: true)),
            ("a key", () => { d.Editing.Key = "D Minor"; Now().InvalidateVisual(); }),
            ("a colour", () => d.Studio.Midi.SetColour(track, "#E05030")),
            ("the pointer on a key", () => d.Move(d.At(Now(), 10, (127 - 55 + 0.5) * Now().Bounds.Height / 128))),
            ("the pointer elsewhere", () => d.Move(d.At(Now(), 300, (127 - 50 + 0.5) * Now().Bounds.Height / 128))),
            ("a longer clip", () => Now().ChangeClip(c => c with { Length = 9 }, done: true)),
            ("a narrower window", () => { d.Window.Width -= 120; Ui.Pump(50); }),
            ("a fold", () => Now().Fold = true),
            ("no fold", () => Now().Fold = false),
            ("the end of the song", () => { playhead(null); Ui.Until(() => !Now().Playing, "the end"); }),
        };
        try { Each(d, All, changes); } finally { Now().Fold = false; }
    });

    // ---- What is not shown any more goes ---------------------------------------------------------------------

    [Fact]
    public void Old_drawings_and_waveforms_go() => Ui.Run(() =>
    {
        int drawings = KeptDrawing.Recorded, tiles = Waveform.Tiles;
        var d = Full();
        Ui.Pump(1000);
        Assert.True(KeptDrawing.Recorded > drawings);
        int shown = KeptDrawing.Recorded;
        for (int i = 0; i < 40; i++) { d.Timeline.View.Set(10 + i, 400 - i); Ui.Pump(); if (i % 8 == 0) { d.Timeline.Rebuild(); Ui.Pump(); } }
        Console.WriteLine($"after 40 views and 5 rebuilds: {KeptDrawing.Recorded - drawings} drawings kept ({shown - drawings} before), {Waveform.Tiles - tiles} waveform tiles");
        Assert.InRange(KeptDrawing.Recorded, 0, shown + 8);
        Assert.True(Waveform.Tiles > tiles);
        // Another project in its place: nothing of the first is left.
        var view = d.Window.ProjectView!;
        d.Window.Content = null;
        view.Dispose();
        Ui.Pump(100);
        Assert.Equal((drawings, tiles), (KeptDrawing.Recorded, Waveform.Tiles));
        d.Dispose();
    });

    [Fact]
    public void A_waveform_let_go_of_in_the_middle_of_a_drawing_is_still_drawn_whole() => Ui.Run(() =>
    {
        int tiles = Waveform.Tiles;
        var wave = new Waveform(new AHS.Core.Audio.AudioBuffer(8000, [[.. Enumerable.Range(0, 80_000).Select(i => (float)Math.Sin(i * 0.01))]]));
        byte[] Draw(Action<SKCanvas> draw)
        {
            using var bitmap = new SKBitmap(400, 60);
            using (var canvas = new SKCanvas(bitmap)) { canvas.Clear(SKColors.Black); draw(canvas); }
            return bitmap.GetPixelSpan().ToArray();
        }
        void Wave(SKCanvas c) => wave.Draw(c, 0, 40, 400, 60, SKColors.White);
        using var recorder = new SKPictureRecorder();
        Wave(recorder.BeginRecording(new SKRect(0, 0, 400, 60), useRTree: true));
        using var kept = recorder.EndRecording();
        var before = Draw(Wave);
        Assert.True(Waveform.Tiles > tiles);
        wave.Dispose();
        Assert.Equal(tiles, Waveform.Tiles);
        Assert.Equal(before, Draw(c => c.DrawPicture(kept)));
        Assert.Equal(before, Draw(Wave));
        Assert.Equal(tiles, Waveform.Tiles);
    });

    /// <summary>A control that does not ask for it is drawn as ever: nothing of it is kept.</summary>
    [Fact]
    public void Nothing_is_kept_of_a_sample_in_the_clip_view() => Ui.Run(() =>
    {
        string file = Path.Combine(Ui.Root, "drawing sample.wav");
        AHS.Core.Audio.AudioFile.WriteWav(file, new AHS.Core.Audio.AudioBuffer(44100, [[.. Enumerable.Range(0, 44100).Select(i => (float)Math.Sin(i * 0.02))]]));
        int drawings = KeptDrawing.Recorded;
        var box = new SampleBox(file, new SampleTrim());
        var window = new Window { Width = 400, Height = 100, Content = box };
        window.Show();
        Ui.Until(() => box.Measured, "the sample");
        int drawn = 0;
        SkiaControl.DrawTimed = (name, _) => { if (name == nameof(SampleBox)) drawn++; };
        try { for (int i = 0; i < 5; i++) { box.InvalidateVisual(); Ui.Pump(); } } finally { SkiaControl.DrawTimed = null; }
        Assert.True(drawn >= 5, $"drawn {drawn} times");
        Assert.Equal(drawings, KeptDrawing.Recorded);
        window.Close();
        Ui.Pump();
    });

    // ---- Pictures ----------------------------------------------------------------------------------------

    /// <summary>
    /// Puts the playhead somewhere as if the song played there (null: it stopped). The app asks the engine again and again whether it
    /// plays, and would take the playhead away: here it is put back at once.
    /// </summary>
    private static Action<double?> Held(Desk d, PianoRoll roll)
    {
        double? held = null;
        d.Studio.StatusChanged += _ => { if (held is { } t) roll.ShowPlayhead(t); };
        return time => { held = time; if (time is { } t) roll.ShowPlayhead(t); };
    }

    /// <summary>What a control shows now, as the window has it: its pixels.</summary>
    internal static byte[] Shot(Desk d, Control of, string? name = null)
    {
        Ui.Pump();
        // Taken again if the window was laid out anew meanwhile: the picture would be of the place before.
        (Point, Point) Place() => (d.At(of, 0, 0), d.At(of, of.Bounds.Width, of.Bounds.Height));
        var place = Place();
        var frame = d.Window.CaptureRenderedFrame();
        for (int i = 0; i < 20 && place != Place(); i++) { frame?.Dispose(); place = Place(); frame = d.Window.CaptureRenderedFrame(); }
        using var taken = frame ?? throw new InvalidOperationException("Nothing was drawn.");
        using var stream = new MemoryStream();
        taken.Save(stream, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        using var whole = SKBitmap.Decode(stream.ToArray());
        double scale = d.Window.RenderScaling;
        var (from, to) = (d.At(of, 0, 0) * scale, d.At(of, of.Bounds.Width, of.Bounds.Height) * scale);
        var box = SKRectI.Intersect(new((int)from.X, (int)from.Y, (int)to.X, (int)to.Y), new(0, 0, whole.Width, whole.Height));
        using var part = new SKBitmap(box.Width, box.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(part)) canvas.DrawBitmap(whole, -box.Left, -box.Top);
        if (name is not null && Folder is { } folder)
        {
            using var png = part.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(folder).FullName, name + ".png"), png.ToArray());
        }
        return part.GetPixelSpan().ToArray();
    }

    /// <summary>On GitHub the pictures go with the results: those of two versions can be compared.</summary>
    private static string? Folder => Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") is { Length: > 0 } root ? Path.Combine(root, "results", "pictures") : null;

    [Theory]
    [InlineData(1)]
    [InlineData(1.25)]
    public void Pictures_of_the_piano_roll(double scale) => Ui.Run(() =>
    {
        void Take(string name, MidiClip clip, Action<Desk, PianoRoll>? with = null)
        {
            using var d = Open(clip, scale);
            d.Timeline.View.Follow = false;
            var roll = Roll(d);
            with?.Invoke(d, roll);
            var playhead = Held(d, roll);
            foreach (double at in new[] { -1, 0.1, 0.33, 0.71 })
            {
                if (at >= 0) playhead(roll.Start + at * (roll.End - roll.Start));
                string state = $"roll {name} {(at < 0 ? "stopped" : $"playing {at:0.00}")} x{scale}";
                Shot(d, d.Seen<PianoRollView>().Single(), state);
            }
        }
        try
        {
            Take("notes", new MidiClip("c1", 4, 8, Scale(80)));
            Take("wide", new MidiClip("c1", 4, 8, [new(0, 3, 60, 0.9), new(1, 4, 62, 0.4), new(2, 3, 61, 0.7), new(2, 3, 60, 0.2), new(-1, 2, 64, 0.5), new(7, 4, 65, 0.5)]), (_, roll) => roll.SelectNotes([1, 3]));
            Take("loop", new MidiClip("c1", 4, 8, Scale(30), 2.5));
            Take("key", new MidiClip("c1", 4, 8, Scale(80)), (d, roll) => { d.Editing.Key = "D Minor"; roll.InvalidateVisual(); });
            Take("folded", new MidiClip("c1", 4, 8, Scale(80, 0.15)), (_, roll) => { roll.Fold = true; roll.Show(8, 6); });
        }
        finally { using var d = Open(new MidiClip("c1", 4, 8, [])); Roll(d).Fold = false; }
    });

    [Theory]
    [InlineData(1)]
    [InlineData(1.25)]
    public void Pictures_of_the_timeline(double scale) => Ui.Run(() =>
    {
        using var d = new Desk(height: 1100, midiTracks: 2, project: p => p.NoStems = true);
        d.Window.SetRenderScaling(scale);
        void Take(string name) { Ui.Pump(100); Shot(d, d.Timeline, $"timeline {name} x{scale}"); }
        var (one, two) = (d.Studio.Midi.Tracks[0].Id, d.Studio.Midi.Tracks[1].Id);
        d.Studio.Midi.SetClips(one, [new MidiClip("c1", 2, 8, Scale(80), 0, "Lead"), new MidiClip("c2", 12, 9, Scale(30), 2.5)]);
        d.Studio.Midi.SetClips(two, [new MidiClip("c1", 1.3, 20, Scale(300, 0.06))]);
        d.StartAt(3.5);
        Ui.Pump(1500);          // the waveforms come
        Take("whole");
        d.Timeline.View.Set(1.9, 90);
        Take("zoomed");
        d.Timeline.View.Set(2.03, 333);
        Take("near");
        d.Timeline.View.Set(1.9, 90);
        d.Editing.Select(new Span(3, 6), ["kick", "snare", MidiStore.LaneOf(one)]);
        Take("selection");
        d.Editing.Dragging = (1.5, true);
        Take("selection dragged");
        d.Editing.Dragging = null;
        d.Editing.Select(null, null);
        d.Studio.Midi.Pick([(one, "c1"), (two, "c1")], (one, "c1"));
        d.Studio.Midi.Dragging = (0.75, false);
        Take("clips dragged");
        d.Studio.Midi.Dragging = (0.75, true);
        Take("clips copied");
        d.Studio.Midi.Dragging = null;
        d.Editing.Toggle(d.Editing.Muted, "kick");
        d.Studio.Midi.Mute(two);
        Take("muted");
        d.Editing.Toggle(d.Editing.Soloed, "snare");
        Take("solo");
        d.Editing.Toggle(d.Editing.Soloed, "snare");
        d.PutCurve("kick", "Volume", [.. Enumerable.Range(0, 30).Select(i => new AutomationPoint(i * 0.7, 10 + i % 5 * 20, Hold: i % 4 == 0))]);
        d.PutCurve(MidiStore.LaneOf(one), "Pan", new AutomationPoint(0, -0.5), new AutomationPoint(15, 0.5), new AutomationPoint(15, -1), new AutomationPoint(50, 1));
        d.Editing.AutomationShown.UnionWith(["kick", "snare", MidiStore.LaneOf(one)]);
        d.Studio.Changed();
        d.Timeline.Rebuild();
        Take("automation");
        d.Timeline.View.Set(14.6, 500);
        Take("automation near");
        TrackGroups.Save(d.Project, [new TrackGroup("g1", "Group", ["kick", "hat", MidiStore.LaneOf(two)], Folded: true)]);
        d.Timeline.Rebuild();
        d.Timeline.View.Set(1.9, 90);
        Take("folded group");
        d.Timeline.SetWaveformsShown(false);
        Take("no waveforms");
        d.Timeline.SetWaveformsShown(true);
        d.PutChain("group:g1", new AHS.Plugins.LaneChain([new("d1", AHS.Osu.Effects.NativeDevices.UtilityPath, "", "Utility", "AHS", AHS.Osu.Effects.NativeDevices.DefaultState(AHS.Osu.Effects.NativeDevices.UtilityPath))]));
        d.PutCurve("group:g1", "Volume", new AutomationPoint(2, 100), new AutomationPoint(6, 35), new AutomationPoint(9, 80));
        d.Editing.AutomationShown.Add("group:g1");
        d.Timeline.Rebuild();
        Take("folded group automation");
        TrackGroups.Save(d.Project, [new TrackGroup("g1", "Group", ["kick", "hat", MidiStore.LaneOf(two)])]);
        d.Timeline.Rebuild();
        Take("group automation");
        d.Timeline.SetRowHeight("group:g1", 28);
        Take("low group automation");
    });
}
