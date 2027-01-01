using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using AHS.Core.Automation;
using AHS.Core.Drums;
using AHS.Core.Refinement;
using AHS.Desktop.Midi;
using AHS.Desktop.Timeline;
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
        d.PutCurve("kick", "Volume", [.. Enumerable.Range(0, points).Select(i => new AutomationPoint(i * 60.0 / points, 0.5 + 0.4 * Math.Sin(i * 0.05)))]);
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

    // ---- Pictures ----------------------------------------------------------------------------------------

    /// <summary>What a control shows now, as the window has it: its pixels.</summary>
    internal static byte[] Shot(Desk d, Control of, string? name = null)
    {
        Ui.Pump();
        using var frame = d.Window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was drawn.");
        using var stream = new MemoryStream();
        frame.Save(stream, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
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
            foreach (double at in new[] { -1, 0.1, 0.33, 0.71 })
            {
                if (at >= 0) roll.ShowPlayhead(roll.Start + at * (roll.End - roll.Start));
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
        d.PutCurve("kick", "Volume", [.. Enumerable.Range(0, 30).Select(i => new AutomationPoint(i * 0.7, i % 5 / 5.0, Hold: i % 4 == 0))]);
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
    });
}
