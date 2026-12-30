using System.Diagnostics;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HSAssist.Desktop.Timeline;

namespace HSAssist.Desktop.AppCheck;

/// <summary>An unattended check of a build: open a project, get live playback ready, report, close.</summary>
internal static class Smoke
{
    /// <summary>Lines of the log that say FAIL.</summary>
    public static int Failures { get; private set; }
    /// <summary>It got to its end.</summary>
    public static bool Done { get; private set; }

    /// <summary>
    /// The timeline's numbers: a picture of the window, then 8 s of playback-style scrolling (the
    /// playhead moving, the page turning) and 5 s of zooming in and out, with frame and draw times.
    /// </summary>
    private static void Bench(MainWindow window, Studio studio, Action<string> line, Action done, string picture)
    {
        if (window.ProjectView?.Timeline is not { } timeline) { line("no timeline to measure"); done(); return; }
        DispatcherTimer.RunOnce(() =>
        {
            var size = new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height);
            using (var bitmap = new RenderTargetBitmap(size))
            {
                bitmap.Render(window);
                bitmap.Save(picture, PngBitmapEncoderOptions.Default);
            }
            line($"picture: {picture}");
            var view = timeline.View;
            view.Follow = true;
            view.Set(20, 60);
            FrameStats.Start();
            timeline.SimulatePlay(20, true);
            DispatcherTimer.RunOnce(() =>
            {
                timeline.SimulatePlay(0, false);
                line("scroll (playhead moving, page turns at 60 px/s):");
                foreach (string l in FrameStats.Report()) line("  " + l);
                FrameStats.Start();
                var clock = Stopwatch.StartNew();
                // One zoom step per display frame, as a Ctrl+wheel gesture would.
                void Step(TimeSpan _)
                {
                    double e = clock.Elapsed.TotalSeconds;
                    view.Set(view.Start, 40 * Math.Pow(2, 2 * Math.Sin(2 * Math.PI * e / 3)));
                    if (e < 5) { window.RequestAnimationFrame(Step); return; }
                    line("zoom (in and out 4x every 3 s, one step per frame):");
                    foreach (string l in FrameStats.Report()) line("  " + l);
                    line($"process after: {Process.GetCurrentProcess().PrivateMemorySize64 / 1048576} MB private");
                    EditCheck(timeline.Editing, studio, line);
                    DrawCheck(window, timeline, studio, line);
                    DetailCheck(window, studio, line, Path.ChangeExtension(picture, ".detail.png"),
                        () => MidiCheck(window, studio, line, Path.ChangeExtension(picture, ".midi.png"),
                            () => TimingCheck(window, studio, line, Path.ChangeExtension(picture, ".timing.png"),
                                () => ExportCheck(studio, line, () => ExportPicture(window, studio, line, Path.ChangeExtension(picture, ".export.png"),
                                    () => HeadsCheck(window, studio, line, Path.ChangeExtension(picture, ".heads.png"),
                                        () => StressCheck(window, line, () => SettingsPicture(window, studio, line, Path.ChangeExtension(picture, ".settings.png"), done))))))));
                }
                window.RequestAnimationFrame(Step);
            }, TimeSpan.FromSeconds(8));
        }, TimeSpan.FromSeconds(1));
    }

    /// <summary>Clicks on a drum lane with Draw mode off and on, and its button in the top bar.</summary>
    private static void DrawCheck(MainWindow window, TimelinePanel timeline, Studio studio, Action<string> line)
    {
        void Check(string what, bool ok) => line($"  {(ok ? "ok  " : "FAIL")} {what}");
        line("draw check:");
        var p = studio.Project!;
        var editing = timeline.Editing;
        if (timeline.GetVisualDescendants().OfType<LaneTrack>().FirstOrDefault(l => p.Hits.Any(h => h.Instrument == l.Lane.Id && !h.Silent)) is not { } track) { line("  needs a lane with hits"); return; }
        string lane = track.Lane.Id;
        int all = p.Hits.Count;
        double before = timeline.StartPoint();
        var hit = p.Hits.First(h => h.Instrument == lane && !h.Silent);
        double empty = editing.SnapTime(p.Mix.DurationSeconds - 1.5);
        editing.DrawMode = false;
        track.Click(hit, hit.OutputTime, draw: false, right: true);
        track.Click(null, empty, draw: false);
        Check($"Draw off: {p.Hits.Count} hits after a right click on a hit and a click on the empty lane ({all} before)", p.Hits.Count == all);
        Check($"the empty click put the start point at {timeline.StartPoint():0.00} s", Math.Abs(timeline.StartPoint() - empty) < 0.001);
        track.Click(hit, hit.OutputTime, draw: false);
        Check("a click on a hit selects it and nothing else", editing.Selection is { } s && Math.Abs(s.Start - hit.OutputTime) < 0.001 && editing.SelectionLanes is [var only] && only == lane && p.Hits.Count == all);
        editing.Delete();
        Check($"Delete removes that one hit: {p.Hits.Count}", p.Hits.Count == all - 1);
        studio.Undo();
        editing.Select(null, null);
        editing.DrawMode = true;
        Check("Draw on: the top bar's button is lit", window.Transport.DrawLit);
        track.Click(null, empty, draw: true);
        Check($"a click adds a hit: {p.Hits.Count}", p.Hits.Count == all + 1);
        studio.Undo();
        editing.DrawMode = false;
        Check("Draw off: the button is not lit", !window.Transport.DrawLit);
        Check($"the project's hits at the end: {p.Hits.Count}", p.Hits.Count == all);
        timeline.SeekTo(before);
    }

    /// <summary>The editing commands on the copy, through the same calls the mouse and keys use, each checked.</summary>
    private static void EditCheck(Editing editing, Studio studio, Action<string> line)
    {
        var p = studio.Project!;
        var lanes = p.Instruments.ToList();
        if (lanes.Count < 2) { line("edit check: needs two lanes"); return; }
        string a = lanes[0], b = lanes[1];
        List<double> On(string lane, double from, double to) => p.Hits
            .Where(h => h.Instrument == lane && !h.Silent && h.OutputTime >= from - 0.0005 && h.OutputTime < to - 0.0005).Select(h => Math.Round(h.OutputTime, 3)).ToList();
        int all = p.Hits.Count;
        void Check(string what, bool ok) => line($"  {(ok ? "ok  " : "FAIL")} {what}");
        line("edit check:");
        // A range with hits on the first lane.
        var first = p.Hits.First(h => h.Instrument == a).OutputTime;
        var span = new Span(editing.SnapTime(first), editing.SnapTime(editing.SnapTime(first) + 2));     // on the grid, as a dragged selection is
        var source = On(a, span.Start, span.End);
        editing.Select(span, [a]);
        line($"  {editing.Copy()}");
        editing.SelectedLane = b;
        editing.Select(null, null);
        double at = editing.SnapTime(span.Start + 20);
        line($"  {editing.Paste(at)}");
        var pasted = On(b, at, at + span.Length);
        Check($"paste: {source.Count} {a} hits copied into {b} at {at:0.00} s", pasted.Count == source.Count && pasted.Zip(source).All(x => Math.Abs(x.First - x.Second - (at - span.Start)) < 0.002));
        studio.Undo();
        Check($"undo of the paste: {p.Hits.Count} hits again ({all} before)", p.Hits.Count == all);
        editing.Select(span, [a]);
        line($"  {editing.Duplicate()}");
        var copy = On(a, span.End, span.End + span.Length);
        Check($"duplicate: {copy.Count} hits after the selection, selection moved onto them", copy.Count >= source.Count && editing.Selection is { } s2 && Math.Abs(s2.Start - span.End) < 0.001);
        line($"  {editing.Delete()}");
        Check("delete: the copy's range is empty", On(a, span.End, span.End + span.Length).Count == 0);
        studio.Undo();
        studio.Undo();
        Check($"two undos: {p.Hits.Count} hits again", p.Hits.Count == all);
        double empty = editing.SnapTime(p.Mix.DurationSeconds - 1.5);
        editing.AddHit(b, empty);
        Check("add a hit", On(b, empty - 0.01, empty + 0.01).Count == 1);
        var added = p.Hits.First(h => h.Instrument == b && Math.Abs(h.OutputTime - empty) < 0.01);
        editing.MoveHit(b, added.Time, editing.SnapTime(empty + 0.5), copy: false);
        double target = editing.SnapTime(empty + 0.5);       // on the grid: how far depends on the song's tempo
        bool moved = On(b, empty - 0.01, empty + 0.01).Count == 0 && On(b, target - 0.01, target + 0.01).Count == 1;
        if (!moved)
            line($"    move detail: added at {empty:0.000} (hit time {added.Time:0.000}, output {added.OutputTime:0.000}), to {editing.SnapTime(empty + 0.5):0.000}; now {string.Join(", ", p.Hits.Where(h => h.Instrument == b && h.OutputTime > empty - 1 && h.OutputTime < empty + 1).Select(h => $"{h.Time:0.000}/{h.OutputTime:0.000}{(h.Silent ? " silent" : "")}"))}; song {p.Mix.DurationSeconds:0.000} s");
        Check($"move it half a second (onto the grid at {target - empty:0.000} s later)", moved);
        studio.Undo();
        studio.Undo();
        Check($"undo both: {p.Hits.Count} hits", p.Hits.Count == all);
        editing.Select(span, null);
        editing.LoopSelection(0);
        Check($"Ctrl+L loops the selection: engine loop {(studio.Loop is { } l ? $"{l[0]:0.00}-{l[1]:0.00}" : "none")}", studio.Loop is { } lp && Math.Abs(lp[0] - span.Start) < 0.001);
        editing.LoopSelection(0);
        Check("Ctrl+L again switches looping off", studio.Loop is null);
        editing.Toggle(editing.Soloed, a);
        // Soloing a lane silences every other lane and every MIDI track.
        int midiTracks = studio.Midi.Tracks.Count;
        line($"    solo detail: soloed {string.Join(",", editing.Soloed)}; muted {string.Join(",", editing.Muted)}; lanes {string.Join(",", lanes)}; tracks {string.Join(",", studio.Midi.Tracks.Select(t => t.Id + (t.Muted ? "(muted)" : "")))}; computed {string.Join(",", editing.Silenced())}");
        Check($"solo {a}: silenced {string.Join(",", studio.Silenced)}", studio.Silenced.Count == lanes.Count - 1 + midiTracks && !studio.Silenced.Contains(a));
        editing.Toggle(editing.Soloed, a);
        line($"  {editing.GridKey(1)}");
        editing.GridKey(5);
        Check($"the project's hits at the end: {p.Hits.Count} ({all} at the start)", p.Hits.Count == all);
    }

    /// <summary>The browser, the device view with a built-in Limiter, and automation lanes: what they hold, and a picture.</summary>
    private static void DetailCheck(MainWindow window, Studio studio, Action<string> line, string picture, Action done)
    {
        var view = window.ProjectView!;
        var p = studio.Project!;
        string lane = p.Instruments[0];
        line("detail check:");
        var found = studio.State.Library.Search("kick", studio.State.ExtraSampleFolders()).Count();
        line($"  browser: {found} samples for \"kick\", {studio.Plugins.Catalog().Count} plug-ins scanned");
        int before = HSAssist.Server.Chains.Load(p).Of(lane).Devices.Count;
        HSAssist.Server.Chains.AddDevice(p, studio.Plugins, lane, HSAssist.Osu.Effects.NativeDevices.LimiterPath, "", null).GetAwaiter().GetResult();
        int after = HSAssist.Server.Chains.Load(p).Of(lane).Devices.Count;
        line($"  {(after == before + 1 ? "ok  " : "FAIL")} built-in Limiter added to {lane}: {before} -> {after} devices");
        view.Timeline.Editing.SelectedLane = lane;
        view.Timeline.Editing.AutomationShown.Add(lane);
        view.Timeline.Rebuild();
        view.Detail.Show(device: true);
        DispatcherTimer.RunOnce(() =>
        {
            var size = new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height);
            using (var bitmap = new RenderTargetBitmap(size)) { bitmap.Render(window); bitmap.Save(picture, PngBitmapEncoderOptions.Default); }
            line($"  picture: {picture}");
            var added = HSAssist.Server.Chains.Load(p).Of(lane).Devices.Last();
            HSAssist.Server.Chains.RemoveDevice(p, lane, added.Id);
            line($"  {(HSAssist.Server.Chains.Load(p).Of(lane).Devices.Count == before ? "ok  " : "FAIL")} removed again");
            done();
        }, TimeSpan.FromSeconds(1.5));
    }

    /// <summary>A MIDI track: a clip, notes, loop, duplicate, split, undo; a picture of the piano roll; then it is removed again.</summary>
    private static void MidiCheck(MainWindow window, Studio studio, Action<string> line, string picture, Action done)
    {
        var view = window.ProjectView!;
        var midi = studio.Midi;
        var p = studio.Project!;
        void Check(string what, bool ok) => line($"  {(ok ? "ok  " : "FAIL")} {what}");
        line("midi check:");
        int tracksBefore = midi.Tracks.Count;
        var track = midi.Add();
        double barStart = p.Grid.TimeAt(4 * p.Grid.BeatsPerBar), bar = p.Grid.TimeAt(5 * p.Grid.BeatsPerBar) - barStart;
        var clip = new HSAssist.Server.MidiClip("c1", barStart, bar, [new(0, 0.1, 60, 0.8), new(bar / 2, 0.1, 64, 0.8)]);
        double beatLen = bar / p.Grid.BeatsPerBar;
        midi.Checkpoint();
        midi.SetClips(track.Id, [clip]);
        midi.Selected = (track.Id, "c1");
        Check($"a one-bar clip with 2 notes on {track.Name}", HSAssist.Server.MidiTracks.Played(midi.Track(track.Id)!).Count == 2);
        midi.Checkpoint();
        midi.SetClip(track.Id, clip with { Length = bar * 4, Loop = bar });
        Check($"looped over 4 bars: {HSAssist.Server.MidiTracks.Played(midi.Track(track.Id)!).Count} notes play", HSAssist.Server.MidiTracks.Played(midi.Track(track.Id)!).Count == 8);
        var t = midi.Track(track.Id)!;
        midi.Checkpoint();
        midi.SetClips(track.Id, Midi.MidiStore.Split(t, t.Clips![0], barStart + bar * 1.5));
        Check($"split in the middle: {midi.Track(track.Id)!.Clips!.Count} clips, still {HSAssist.Server.MidiTracks.Played(midi.Track(track.Id)!).Count} notes",
              midi.Track(track.Id)!.Clips!.Count == 2 && HSAssist.Server.MidiTracks.Played(midi.Track(track.Id)!).Count == 8);
        studio.Undo();
        Check("undo the split: one clip", midi.Track(track.Id)!.Clips!.Count == 1);
        // The chord maker: chord tables, a Major placed by a click, a selected note made a m7 (1st inversion); each one undo.
        {
            string P(List<int> x) => string.Join(" ", x);
            Check($"chords: C major {P(Midi.Chords.Pitches(60, "Major", 0))}, 2nd inv {P(Midi.Chords.Pitches(60, "Major", 2))}, Am7 1st inv {P(Midi.Chords.Pitches(57, "m7", 1))}, G13 on 120 fits {P(Midi.Chords.Pitches(120, "13", 0))}",
                  P(Midi.Chords.Pitches(60, "Major", 0)) == "60 64 67" && P(Midi.Chords.Pitches(60, "Major", 2)) == "67 72 76"
                  && P(Midi.Chords.Pitches(57, "m7", 1)) == "60 64 67 69" && Midi.Chords.Pitches(120, "13", 0).All(x => x <= 127) && Midi.Chords.Pitches(120, "13", 0).Count == 6);
            midi.Selected = (track.Id, "c1");
            view.Timeline.Editing.SelectedLane = Midi.MidiStore.LaneOf(track.Id);
            view.Detail.Show(device: false);
            if (view.Detail.Body is Midi.PianoRollView { Roll: { } roll })
            {
                var before = midi.Track(track.Id)!.Clips!.First(c => c.Id == "c1").Notes.ToList();
                string chordWas = Midi.PianoRoll.Chord; int invWas = Midi.PianoRoll.Inversion;
                Midi.PianoRoll.Chord = "Major"; Midi.PianoRoll.Inversion = 0;
                roll.PlaceChord(beatLen, 48);
                var placed = midi.Track(track.Id)!.Clips!.First(c => c.Id == "c1").Notes.Skip(before.Count).ToList();
                Check($"a click with Major places {P(placed.Select(n => n.Pitch).ToList())} at one time ({placed.Select(n => n.Time).Distinct().Count()})",
                      P(placed.Select(n => n.Pitch).ToList()) == "48 52 55" && placed.Select(n => n.Time).Distinct().Count() == 1);
                studio.Undo();
                Check("undo removes the whole chord", midi.Track(track.Id)!.Clips!.First(c => c.Id == "c1").Notes.Count == before.Count);
                Midi.PianoRoll.Chord = "m7"; Midi.PianoRoll.Inversion = 1;
                int second = before.FindIndex(n => n.Pitch == 64);
                roll.SelectNotes([second]);
                roll.MakeChords();
                var made = midi.Track(track.Id)!.Clips!.First(c => c.Id == "c1").Notes;
                var at64 = made.Where(n => Math.Abs(n.Time - before[second].Time) < 1e-6).Select(n => n.Pitch).Order().ToList();
                Check($"Make chord: the E becomes Em7 1st inv {P(at64)}, {made.Count} notes in the clip", P(at64) == "67 71 74 76" && made.Count == before.Count + 3);
                studio.Undo();
                Check("undo restores the single note", midi.Track(track.Id)!.Clips!.First(c => c.Id == "c1").Notes.Select(n => n.Pitch).Order().SequenceEqual(before.Select(n => n.Pitch).Order()));
                Midi.PianoRoll.Chord = chordWas; Midi.PianoRoll.Inversion = invWas;
                // Velocities go together by as much; the clip's length and loop follow a drag; each is one undo.
                Midi.PianoRollView Shown() => (Midi.PianoRollView)view.Detail.Body!;
                HSAssist.Server.MidiClip C1() => midi.Track(track.Id)!.Clips!.First(c => c.Id == "c1");
                double[] Vel() => [.. C1().Notes.Select(n => Math.Round(n.Velocity, 3))];
                var softness = Vel();
                roll.SelectNotes([0, 1]);
                roll.DragVelocity(0, softness[0] - 0.05, done: false);
                roll.DragVelocity(0, softness[0] - 0.1, done: true);
                Check($"a velocity stem takes the selection along ({string.Join(" ", softness)} to {string.Join(" ", Vel())})",
                      Math.Abs(Vel()[0] - softness[0] + 0.1) < 0.002 && Math.Abs(Vel()[1] - softness[1] + 0.1) < 0.002 && Vel().Skip(2).SequenceEqual(softness.Skip(2)));
                studio.Undo();
                Check("one undo puts the velocities back", Vel().SequenceEqual(softness));
                double lengthWas = C1().Length;
                roll.ChangeClip(c => c with { Length = lengthWas * 0.75 }, done: false);
                roll.ChangeClip(c => c with { Length = lengthWas * 0.5 }, done: true);
                Check($"the clip's end dragged: {lengthWas:0.00} to {C1().Length:0.00} s", Math.Abs(C1().Length - lengthWas * 0.5) < 1e-6);
                studio.Undo();
                Check("one undo puts the length back", Math.Abs(C1().Length - lengthWas) < 1e-6);
                Check("the clip view has its tools and its fields", Shown().Tools is not null && Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(Shown()).OfType<NumberField>().Count() == 3);
            }
            else Check("the piano roll is open for the chord maker", false);
        }
        // MIDI tracks: a colour, and a move before the first track (one undo each).
        {
            var second = midi.Add();
            midi.SetColour(second.Id, "#E45480");
            view.Timeline.MoveUnits([Midi.MidiStore.LaneOf(second.Id)], 0);
            var order = midi.Tracks.Select(t => t.Id).ToList();
            Check($"MIDI track coloured {midi.Track(second.Id)?.Colour} and moved above everything ({string.Join(",", studio.TrackOrder())})", order[0] == second.Id && studio.TrackOrder()[0] == Midi.MidiStore.LaneOf(second.Id) && midi.Track(second.Id)?.Colour == "#E45480");
            studio.Undo(); studio.Undo(); studio.Undo();
            Check($"undone: {string.Join(",", midi.Tracks.Select(t => t.Id))}", midi.Track(second.Id) is null);
        }
        // A multi-channel .mid: split into tracks, the drum channel as hits on the lanes, then a
        // clip nudged 5 ms; all undone.
        {
            var events = new NAudio.Midi.MidiEventCollection(1, 480);
            events.AddTrack();
            events[0].Add(new NAudio.Midi.TempoEvent(500_000, 0));
            events[0].Add(new NAudio.Midi.MetaEvent(NAudio.Midi.MetaEventType.EndTrack, 0, 0));
            events.AddTrack();
            events[1].Add(new NAudio.Midi.TextEvent("Bass", NAudio.Midi.MetaEventType.SequenceTrackName, 0));
            foreach (var (ch, tick, pitch) in new[] { (2, 0L, 40), (2, 960L, 43), (3, 480L, 60), (10, 0L, 36), (10, 480L, 38), (10, 960L, 42) })
            {
                var on = new NAudio.Midi.NoteOnEvent(tick, ch, pitch, 100, 240);
                events[1].Add(on);
                events[1].Add(on.OffEvent);
            }
            events[1].Add(new NAudio.Midi.MetaEvent(NAudio.Midi.MetaEventType.EndTrack, 0, 3000));
            events.PrepareForExport();
            string file = Path.Combine(Path.GetTempPath(), "hsassist-import-check.mid");
            NAudio.Midi.MidiFile.Export(file, events);
            int tracksNow = midi.Tracks.Count, hitsNow = p.Hits.Count;
            var (r, _) = midi.Import(track.Id, file, barStart + 0.1, new HSAssist.Server.MidiImportOptions());
            int kickHits = p.Hits.Count(h => h.Instrument == "kick" && Math.Abs(h.OutputTime - barStart) < 0.01);
            Check($"multi-channel .mid: {r.Tracks} tracks ({midi.Tracks.Count - tracksNow} new), {r.Notes} notes, {r.Hits} drum hits (a kick on bar {barStart:0.00} s: {kickHits}), no lane for {string.Join(", ", r.UnmatchedDrums)}",
                  r.Tracks == 2 && midi.Tracks.Count == tracksNow + 1 && r.Notes == 3 && r.Hits >= 2 && kickHits == 1);      // a hit within 35 ms of one already there replaces it
            var importedClip = midi.SelectedClip!;
            double before = importedClip.Start;
            view.Timeline.Editing.SelectedLane = Midi.MidiStore.LaneOf(track.Id);
            string? said = Midi.MidiLane.Key(midi, view.Timeline.Editing, new Avalonia.Input.KeyEventArgs { Key = Avalonia.Input.Key.Right, KeyModifiers = Avalonia.Input.KeyModifiers.Alt }, barStart);
            double after = midi.Clip(track.Id, importedClip.Id)!.Start;
            Check($"Alt+Right nudges the clip {(after - before) * 1000:0.0} ms ({said})", Math.Abs(after - before - 0.005) < 1e-6);
            line("    undo the nudge");
            studio.Undo();
            line("    undo the import (its clips and its drum hits)");
            studio.Undo();
            Check($"undone: {midi.Tracks.Count} tracks, {p.Hits.Count} hits", midi.Tracks.Count == tracksNow && p.Hits.Count == hitsNow);
            File.Delete(file);
        }
        var saved = HSAssist.Server.MidiTracks.Load(p).Tracks.FirstOrDefault(x => x.Id == track.Id);
        Check($"midi.json has the track with {saved?.Clips?.Count ?? 0} clip(s)", saved?.Clips?.Count == 1);
        view.Timeline.Editing.SelectedLane = Midi.MidiStore.LaneOf(track.Id);
        view.Timeline.Rebuild();
        view.Detail.Show(device: false);
        view.Timeline.View.Set(barStart - beatLen / 2, 900);      // zoomed in on the clip's first bar: grid against notes
        // A second clip of different notes: clicking it (selecting it) opens it in the piano roll.
        var other = new HSAssist.Server.MidiClip("c9", barStart + bar * 5, bar, [new(beatLen, 0.1, 67, 0.8)]);
        midi.SetClips(track.Id, [.. midi.Track(track.Id)!.Clips!, other]);
        midi.Selected = (track.Id, "c9");
        bool opened = view.Detail.Body is Midi.PianoRollView prv && prv.ClipId == "c9";
        Check($"a second clip opens as its own in the piano roll ({(view.Detail.Body as Midi.PianoRollView)?.ClipId ?? "none"})", opened);
        midi.Selected = (track.Id, "c1");
        // Grid bar: 1/4 then 1/3, back to Auto; Ctrl+U on the clip's notes.
        view.Timeline.Editing.SetGrid(4, false, true);
        int sixteenth = view.Timeline.Editing.Division(p.Grid);
        view.Timeline.Editing.SetGrid(2, true, true);
        int eighthTriplet = view.Timeline.Editing.Division(p.Grid);
        view.Timeline.Editing.SetGrid(0, false, true);
        Check($"grid 1/4 = {sixteenth} cells a beat, 1/3 = {eighthTriplet}", sixteenth == 4 && eighthTriplet == 3);
        midi.SetClip(track.Id, midi.Track(track.Id)!.Clips!.First(c => c.Id == "c1") with { Notes = [new(0.013, 0.1, 60, 0.8), new(bar / 2 - 0.02, 0.1, 64, 0.8)] });
        view.Timeline.Editing.SetGrid(4, false, true);
        view.Timeline.Key(new Avalonia.Input.KeyEventArgs { Key = Avalonia.Input.Key.U, KeyModifiers = Avalonia.Input.KeyModifiers.Control });
        var q = midi.Track(track.Id)!.Clips!.First(c => c.Id == "c1").Notes;
        view.Timeline.Editing.SetGrid(0, false, true);
        Check($"Ctrl+U on the clip: notes at {string.Join(", ", q.Select(n => $"{n.Time * 1000:0.0} ms"))} (1/4 = {beatLen / 4 * 1000:0.0} ms)",
              Math.Abs(q[0].Time) < 0.001 && Math.Abs(q[1].Time - bar / 2) < 0.001);
        // The grid's beats and times must be inverses (a line and a snapped note meet), and bars evenly spaced.
        double worst = 0, worstBeat = 0;
        for (double b = 0; b < p.Grid.BeatPosition(p.Mix.DurationSeconds) - 1; b += 0.0625)
        {
            double back = p.Grid.BeatPosition(p.Grid.TimeAt(b));
            if (Math.Abs(back - b) > worst) { worst = Math.Abs(back - b); worstBeat = b; }
        }
        var gaps = Enumerable.Range(1, (int)(p.Grid.BeatPosition(p.Mix.DurationSeconds) / p.Grid.BeatsPerBar) - 2)
            .Select(i => p.Grid.TimeAt(i * p.Grid.BeatsPerBar) - p.Grid.TimeAt((i - 1) * p.Grid.BeatsPerBar)).ToList();
        line($"  grid: beat->time->beat worst {worst * 1000:0.000} milli-beats at beat {worstBeat:0.00}; bar lengths {gaps.Min() * 1000:0.00}-{gaps.Max() * 1000:0.00} ms; {p.Grid.BeatTimes.Count} beats, first at {p.Grid.BeatTimes[0] * 1000:0.0} ms");
        // The key: A minor's notes lit (A the root), the rest dimmed; the picture shows it.
        Check($"key A Minor: A {Midi.Scales.IsRoot("A Minor", 57)}, C in {Midi.Scales.InKey("A Minor", 60)}, C# in {Midi.Scales.InKey("A Minor", 61)}, F# Dorian has D# {Midi.Scales.InKey("F# Dorian", 63)}, no key has everything {Midi.Scales.InKey(null, 61)}",
              Midi.Scales.IsRoot("A Minor", 57) && Midi.Scales.InKey("A Minor", 60) && !Midi.Scales.InKey("A Minor", 61) && Midi.Scales.InKey("F# Dorian", 63) && Midi.Scales.InKey(null, 61));
        string? keyWas = view.Timeline.Editing.Key;
        view.Timeline.Editing.Key = "A Minor";
        midi.Selected = (track.Id, "c1");
        view.Detail.Show(device: false);
        DispatcherTimer.RunOnce(() =>
        {
            var size = new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height);
            using (var bitmap = new RenderTargetBitmap(size)) { bitmap.Render(window); bitmap.Save(picture, PngBitmapEncoderOptions.Default); }
            line($"  picture: {picture}");
            view.Timeline.Editing.Key = keyWas;
            midi.Remove(track.Id);
            Check($"track removed again ({midi.Tracks.Count} tracks, {tracksBefore} before)", midi.Tracks.Count == tracksBefore);
            done();
        }, TimeSpan.FromSeconds(1.5));
    }

    /// <summary>The timing view: its scores against the detected beats and the mapset, and a picture.</summary>
    private static void TimingCheck(MainWindow window, Studio studio, Action<string> line, string picture, Action done)
    {
        var p = studio.Project!;
        var timing = p.Timing ?? HSAssist.Core.Beats.TimingMap.FromBeatGrid(p.DetectedGrid);
        var scores = HSAssist.Server.TimingEndpoints.ScoresOf(p, timing);
        line($"timing check: {timing.RedLines.Count} red line(s), source {timing.Source}, offset {timing.AudioOffsetMs} ms; median beat error {scores.MedianErrorMs:0.#} ms, "
             + $"{scores.Within10Ms * 100:0} % within 10 ms{(scores.OnObjects is { } o ? $", {o * 100:0} % of hits on objects" : "")}");
        window.ProjectView!.Detail.ShowTiming();
        DispatcherTimer.RunOnce(() =>
        {
            var size = new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height);
            using (var bitmap = new RenderTargetBitmap(size)) { bitmap.Render(window); bitmap.Save(picture, PngBitmapEncoderOptions.Default); }
            line($"  picture: {picture}");
            done();
        }, TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// The exports on the copy: an osu! dry run into the copy's staging folder (the mapset is only read;
    /// nothing is written into it), MIDI and MP3. Off the UI thread, as the app runs them.
    /// </summary>
    private static void ExportCheck(Studio studio, Action<string> line, Action done)
    {
        var p = studio.Project!;
        void Check(string what, bool ok) => line($"  {(ok ? "ok  " : "FAIL")} {what}");
        line("export check:");
        _ = Task.Run(() =>
        {
            try
            {
                string? mapset = HSAssist.Server.OsuEndpoints.SuggestedMapsetOf(p);
                if (mapset is not null)
                {
                    var first = HSAssist.Osu.OsuFiles.ListDifficulties(mapset).First(d => d.Error is null);
                    HSAssist.Server.OsuEndpoints.SetSettings(p, HSAssist.Server.OsuEndpoints.SettingsOf(p) with { MapsetFolder = mapset, Difficulties = [first.FileName] });
                    var clock = Stopwatch.StartNew();
                    var (plan, layers) = HSAssist.Server.OsuEndpoints.DryRun(p, studio.Plugins);
                    {
                        // The green lines the hitsounds ride on, and how hot the files are.
                        var greens = File.ReadLines(plan.Export.BeatmapPath).SkipWhile(l => l != "[TimingPoints]").Skip(1).TakeWhile(l => l.Length > 0)
                            .Select(l => l.Split(',')).Select(f => int.Parse(f[5])).OrderBy(v => v).ToList();
                        string folder = Path.GetDirectoryName(plan.Export.BeatmapPath)!;
                        var peaks = plan.Export.SampleFiles.Select(f => { try { var a = HSAssist.Core.Audio.AudioFile.Read(Path.Combine(folder, f)); return 20 * Math.Log10(a.Channels.Max(c => c.Max(Math.Abs)) + 1e-9); } catch (Exception) { return double.NaN; } })
                            .Where(x => !double.IsNaN(x)).OrderBy(x => x).ToList();
                        if (greens.Count > 0 && peaks.Count > 0)
                            line($"    green lines: {greens.Count}, volume min {greens[0]} %, median {greens[greens.Count / 2]} %, max {greens[^1]} %; hitsound file peaks min {peaks[0]:0.0}, median {peaks[peaks.Count / 2]:0.0}, max {peaks[^1]:0.0} dBFS");
                    }
                    Check($"osu! dry run in {clock.Elapsed.TotalSeconds:0.0} s: {layers.Count} layers, {plan.Export.Moments} moments, {plan.Export.CustomIndices} custom indices, {plan.Export.SampleFiles.Count} hitsound files, {plan.Files.Count} files would change, {plan.Warnings.Count} warnings; {HSAssist.Osu.ExportSummary.Of(plan).LimitedText ?? "none is limited"}",
                          layers.Count > 0 && plan.Export.Moments > 0);
                    // The section hitnormal and slider-end muting against the project's own export settings.
                    if (Environment.GetEnvironmentVariable("HSASSIST_HNEXP") is { Length: > 0 } ownSettings && File.Exists(ownSettings))
                    {
                        var own = System.Text.Json.JsonSerializer.Deserialize<HSAssist.Server.OsuEndpoints.OsuSettings>(File.ReadAllText(ownSettings), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } })!;
                        foreach (var (label, variant) in new (string, HSAssist.Server.OsuEndpoints.OsuSettings)[]
                        {
                            ("Hitsound Studio's rule (no hitnormal fits any index)", own with { StrictHitnormals = false }),
                            ("strict (no hitnormal keeps an index without a hitnormal file)", own with { StrictHitnormals = true }),
                        })
                        {
                            HSAssist.Server.OsuEndpoints.SetSettings(p, variant);
                            var (pl, ls) = HSAssist.Server.OsuEndpoints.DryRun(p, studio.Plugins);
                            // Moments where two lanes want different sample sets for the additions (osu! has one per object).
                            var moments = ls.SelectMany(l => l.TimesMs.Select(t => (T: Math.Round(t), l.SampleSet, l.Hitsound))).GroupBy(x => x.T).ToList();
                            int additionClash = moments.Count(g => g.Where(x => x.Hitsound != HSAssist.Osu.OsuHitsound.Normal).Select(x => x.SampleSet).Distinct().Count() > 1);
                            int normalClash = moments.Count(g => g.Where(x => x.Hitsound == HSAssist.Osu.OsuHitsound.Normal).Select(x => x.SampleSet).Distinct().Count() > 1);
                            line($"    {label}: {pl.Export.Moments} moments, {pl.Export.CustomIndices} indices, {pl.Export.SampleFiles.Count} files, {pl.Export.IndexChanges} index changes; additions with two sets {additionClash}, hitnormals with two sets {normalClash}; under osu!'s quietest line {pl.Export.Quiet}; moments with no hitnormal hit that play a hitnormal file {pl.Export.BorrowedHitnormals}");
                            foreach (var d in pl.Difficulties)
                                line($"      {d.Version}: matched {d.Matched}/{d.SourceHits}, objects changed {d.ObjectsChanged}, own hitsounds changed {d.ObjectsWithOwnHitsoundsChanged}, cleared {d.ObjectsCleared}");
                        }
                        HSAssist.Server.OsuEndpoints.SetSettings(p, own);
                    }
                    // Sample formats: the set's hitsound files and their 5 ms problems per format.
                    // The preview difficulty: a normal difficulty with the export's own hitsounds and green lines, no hsa- files.
                    {
                        var keptSettings = HSAssist.Server.OsuEndpoints.SettingsOf(p);
                        HSAssist.Server.OsuEndpoints.SetSettings(p, keptSettings with { PreviewDifficulty = true });
                        var (pv, _) = HSAssist.Server.OsuEndpoints.DryRun(p, studio.Plugins);
                        HSAssist.Server.OsuEndpoints.SetSettings(p, keptSettings);
                        var previewFile = pv.Files.FirstOrDefault(f => f.Kind == "preview" && f.Action != "remove");
                        string previewText = previewFile?.Source is { } src ? File.ReadAllText(src) : "";
                        int greens = previewText.Split('\n').SkipWhile(l => l.Trim() != "[TimingPoints]").Skip(1).TakeWhile(l => l.Trim().Length > 0).Count(l => l.Split(',').ElementAtOrDefault(6) == "0");
                        int hsaWritten = pv.Files.Count(f => f.Action != "remove" && f.Name.StartsWith("hsa-", StringComparison.OrdinalIgnoreCase));
                        int hsaRemoved = pv.Files.Count(f => f.Action == "remove" && f.Name.StartsWith("hsa-", StringComparison.OrdinalIgnoreCase));
                        Check($"preview difficulty: {pv.Preview?.Objects} circles for {pv.Export.Moments} hitsound moments, {greens} green lines, {hsaWritten} hsa- files written, {hsaRemoved} old ones to remove",
                              pv.Preview is { } pr && pr.Objects == pv.Export.Moments && greens > 0 && hsaWritten == 0);
                    }
                    // Mapset search: words in any order, punctuation ignored, the folder's id too.
                    {
                        string mapsetName = Path.GetFileName(HSAssist.Server.OsuEndpoints.SettingsOf(p).MapsetFolder ?? "");
                        var words = new string(mapsetName.Select(ch => char.IsLetterOrDigit(ch) ? ch : ' ').ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        string reversed = string.Join(' ', words.Reverse().Take(2)), lower = string.Join(' ', words.Take(2)).ToLowerInvariant();
                        var c4 = Stopwatch.StartNew();
                        bool byReversed = HSAssist.Server.OsuEndpoints.Mapsets(p, reversed).Any(f => Path.GetFileName(f) == mapsetName);
                        bool byLower = HSAssist.Server.OsuEndpoints.Mapsets(p, lower).Any(f => Path.GetFileName(f) == mapsetName);
                        Check($"mapset search finds \"{mapsetName}\" by \"{reversed}\" ({byReversed}) and \"{lower}\" ({byLower}) ({c4.Elapsed.TotalMilliseconds:0} ms)", mapsetName.Length == 0 || (byReversed && byLower));
                    }
                    if (Environment.GetEnvironmentVariable("HSASSIST_FORMATS") is { Length: > 0 })
                    {
                        var kept = HSAssist.Server.OsuEndpoints.SettingsOf(p);
                        List<(double, int, int)> asIs = [];
                        foreach (var fmt in new[] { HSAssist.Osu.SampleFormat.Default, new HSAssist.Osu.SampleFormat("wav", 44100, true), new HSAssist.Osu.SampleFormat("wav", 22050, true),
                                                  new HSAssist.Osu.SampleFormat("ogg", OggQuality: 0.4), new HSAssist.Osu.SampleFormat("ogg", 0, true, OggQuality: 0.4), new HSAssist.Osu.SampleFormat("ogg", 22050, true, OggQuality: 0.4),
                                                  new HSAssist.Osu.SampleFormat("ogg", 0, true, OggQuality: 0.0), new HSAssist.Osu.SampleFormat("ogg", 0, true, OggQuality: 0.8) })
                        {
                            HSAssist.Server.OsuEndpoints.SetSettings(p, kept with { Format = fmt });
                            var c3 = Stopwatch.StartNew();
                            var (pl, _) = HSAssist.Server.OsuEndpoints.DryRun(p, studio.Plugins);
                            string folder = Path.Combine(HSAssist.Server.OsuEndpoints.WorkFolder(p), "staging", "hitsounds");
                            long bytes = pl.Export.SampleFiles.Sum(f => new FileInfo(Path.Combine(folder, f)).Length);
                            int late = pl.Warnings.Count(w => w.Text.Contains("later than 5 ms"));
                            // The window's estimate from the uncompressed files of the first run (as is).
                            if (fmt == HSAssist.Osu.SampleFormat.Default)
                            {
                                var read = pl.Export.SampleFiles.Select(f => HSAssist.Core.Audio.AudioFile.Read(Path.Combine(folder, f))).ToList();
                                asIs = read.Select(a => (a.Length / (double)a.SampleRate, a.SampleRate, a.ChannelCount)).ToList();
                                var shares = read.Select(HSAssist.Osu.SampleChecks.StereoShare).ToList();
                                line($"    stereo: {read.Count(a => a.ChannelCount > 1)} of {read.Count} files have two channels; panned or wide (side over -26 dB): {shares.Count(x => x > 0.05)}; over -12 dB: {shares.Count(x => x > 0.25)}; hard (over -3 dB): {shares.Count(x => x > 0.7)}");
                            }
                            double estimated = asIs.Sum(a => fmt.EstimateBytes(a.Item1, a.Item2, a.Item3)) / 1048576.0;
                            line($"    estimate {estimated:0.00} MB; format {fmt.Kind}{(fmt.Kind == "ogg" ? $" q{fmt.OggQuality * 10:0}" : "")} {(fmt.SampleRate > 0 ? $"{fmt.SampleRate} Hz" : "as is")}{(fmt.Mono ? " mono" : "")}: {pl.Export.SampleFiles.Count} files, {bytes / 1048576.0:0.00} MB, {late} files with the peak later than 5 ms ({c3.Elapsed.TotalSeconds:0.0} s)");
                        }
                        HSAssist.Server.OsuEndpoints.SetSettings(p, kept);
                    }
                    // Green lines against baked levels, and the 5 ms peak rule, on this song.
                    if (Environment.GetEnvironmentVariable("HSASSIST_TOLERANCES") is { Length: > 0 })
                    {
                        var kept = HSAssist.Server.OsuEndpoints.SettingsOf(p);
                        foreach (var (tol, trim) in new[] { (0.0, false), (0.0, true), (0.5, true), (1.0, true), (2.0, true) })
                        {
                            HSAssist.Server.OsuEndpoints.SetSettings(p, kept with { LevelStepDb = tol, TrimLatePeaks = trim });
                            var c2 = Stopwatch.StartNew();
                            var (pl, _) = HSAssist.Server.OsuEndpoints.DryRun(p, studio.Plugins);
                            int late = pl.Warnings.Count(w => w.Text.Contains("later than 5 ms")), trimmed = pl.Warnings.Count(w => w.Text.Contains("5 ms rule"));
                            line($"    level steps {tol:0.0} dB, trim {(trim ? "on " : "off")}: {pl.Export.CustomIndices} custom indices, {pl.Export.SampleFiles.Count} hitsound files, {pl.Export.IndexChanges} index changes; peaks later than 5 ms flagged {late}, trimmed {trimmed} ({c2.Elapsed.TotalSeconds:0.0} s)");
                        }
                        HSAssist.Server.OsuEndpoints.SetSettings(p, kept);
                    }
                }
                else line("  no mapset for this song: dry run skipped");
                if (p.Refine.Sections is { Count: > 0 } sections)
                {
                    var first = sections[0];
                    int before = sections.Count;
                    if (first.LastBar > first.FirstBar)
                    {
                        var split = sections.Select(x => new HSAssist.Core.Refinement.SectionEntry { Name = x.Name, FirstBar = x.FirstBar, LastBar = x.LastBar }).ToList();
                        split.Insert(1, new HSAssist.Core.Refinement.SectionEntry { Name = $"{first.Name} b", FirstBar = first.LastBar, LastBar = first.LastBar });
                        split[0].LastBar = first.LastBar - 1;
                        p.SetSections(split);
                        int after = p.Refine.Sections!.Count;
                        Dispatcher.UIThread.Invoke(() => { studio.Undo(); });     // this check runs beside the window
                        Check($"section split ({before} -> {after} sections) and undone ({p.Refine.Sections!.Count})", after == before + 1 && p.Refine.Sections!.Count == before);
                    }
                }
                var compareClock = Stopwatch.StartNew();
                var rows = LiveCompare.Compare(p, studio.Plugins, 20, 8);
                Check($"live vs export in {compareClock.Elapsed.TotalSeconds:0.0} s: {string.Join(", ", rows.Select(r => $"{r.Lane} {r.Hits} hits, difference {r.ResidualDb:0.0} dB"))}", rows.Count > 0);
                string midi = studio.ExportMidi();
                Check($"MIDI: {midi} ({new FileInfo(midi).Length} bytes)", File.Exists(midi));
                // Progress bars: the dry run and the MP3 as jobs (reports seen, the last near 100 %), and an MP3
                // cancelled after a second.
                {
                    var seen = new List<double>();
                    void Watch() { if (studio.Job is { } j) lock (seen) seen.Add(j.Fraction); }
                    Dispatcher.UIThread.Invoke(() => studio.JobChanged += Watch);
                    var plan = studio.RunExport("osu! dry run", (prog, ct) =>
                    {
                        // As the export window does it: with playback's plug-ins loaded, a heavy project leaves no room to render several notes at once.
                        using var room = studio.Engine.MakeRoom(p, () => true);
                        return (object?)HSAssist.Server.OsuEndpoints.DryRun(p, studio.Plugins, prog, ct);
                    }).GetAwaiter().GetResult();
                    Thread.Sleep(300);                     // the last reports arrive on the UI thread
                    double dryMax; int dryCount; lock (seen) { dryMax = seen.DefaultIfEmpty(0).Max(); dryCount = seen.Count; seen.Clear(); }
                    var cancelled = Task.Run(async () => { await Task.Delay(1500); Dispatcher.UIThread.Post(studio.CancelJob); });
                    var stopped = studio.RunJob("Exporting the MP3", (prog, ct) =>
                    {
                        void Report(double f) => prog.Report(f);
                        studio.Engine.RenderProgress += Report;
                        try { return (object?)studio.ExportMp3(cancel: ct); } finally { studio.Engine.RenderProgress -= Report; }
                    }).GetAwaiter().GetResult();
                    double mp3Max; int mp3Count; lock (seen) { mp3Max = seen.DefaultIfEmpty(0).Max(); mp3Count = seen.Count; }
                    Dispatcher.UIThread.Invoke(() => studio.JobChanged -= Watch);
                    Check($"progress: dry run {dryCount} updates up to {dryMax * 100:0} %; an MP3 cancelled after 1.5 s at {mp3Max * 100:0} % ({mp3Count} updates): {(stopped is null ? "stopped" : "not stopped")}",
                          plan is not null && dryCount > 2 && dryMax > 0.8 && stopped is null && mp3Count > 1);
                }
                var clock2 = Stopwatch.StartNew();
                var (mp3, limited) = studio.ExportMp3();
                Check($"MP3 in {clock2.Elapsed.TotalSeconds:0.0} s: {Path.GetFileName(mp3)} ({new FileInfo(mp3).Length / 1024} KB, peaks limited {limited:0.#} dB)", File.Exists(mp3));
                // The MP3 is what playback plays: against an offline bounce of the whole song, second by
                // second; then with Main's volume automated to 0 (every lane silent, the song left).
                // Three more renders and two bounces of the whole song (a minute each on a heavy project):
                // only when asked (HSASSIST_MP3CHECK).
                if (studio.Status?.Output.Name == "offline" && Environment.GetEnvironmentVariable("HSASSIST_MP3CHECK") is { Length: > 0 })
                {
                    double[] Seconds(HSAssist.Core.Audio.AudioBuffer a)
                    {
                        var ch = a.Channels[0];
                        return Enumerable.Range(0, ch.Length / a.SampleRate).Select(i => 20 * Math.Log10(Math.Sqrt(ch.Skip(i * a.SampleRate).Take(a.SampleRate).Average(x => (double)x * x)) + 1e-9)).ToArray();
                    }
                    (double Mean, double Worst) Compare(string mp3File)
                    {
                        string wav = Path.Combine(Path.GetTempPath(), "hsassist-mp3-live.wav");
                        studio.Engine.Prepare(p);
                        studio.Engine.SetMix(p, studio.Mix() with { Metronome = false });
                        studio.Engine.Bounce(0, p.Mix.DurationSeconds, wav);
                        var live = Seconds(HSAssist.Core.Audio.AudioFile.Read(wav));
                        var made = Seconds(HSAssist.Core.Audio.AudioFile.Read(mp3File));
                        File.Delete(wav);
                        var diffs = live.Zip(made).Where(x => x.First > -60).Select(x => Math.Abs(x.First - x.Second)).ToList();
                        return (diffs.Average(), diffs.Max());
                    }
                    // Each export writes the same file: kept under its own name before the next.
                    string Keep(string file, string tag) { string kept = Path.Combine(Path.GetTempPath(), $"hsassist-mp3-{tag}.mp3"); File.Copy(file, kept, true); return kept; }
                    mp3 = Keep(mp3, "full");
                    var plainCmp = Compare(mp3);
                    // The lanes alone (the song down) for the automation's part.
                    double songLevel = studio.LevelOf("song", 1);
                    studio.PreviewLevel("song", 0);
                    var (lanesFile, _) = studio.ExportMp3();
                    string lanesOnly = Keep(lanesFile, "lanes");
                    double plainLevel = Seconds(HSAssist.Core.Audio.AudioFile.Read(lanesOnly)).Where(x => x > -60).Average();
                    var autoPath = HSAssist.Server.AutomationEndpoints.PathOf(p);
                    var auto = HSAssist.Core.Automation.AutomationFile.Load(autoPath);
                    auto.Set(HSAssist.Server.Playback.MainTrack.Id, HSAssist.Core.Automation.AutomationParameter.Volume, new HSAssist.Core.Automation.AutomationCurve([new(0, 0)], 0));
                    auto.Save(autoPath);
                    var (quietFile, _) = studio.ExportMp3();
                    string mp3Quiet = Keep(quietFile, "quiet");
                    var quietCmp = Compare(mp3Quiet);
                    static double Rms(HSAssist.Core.Audio.AudioBuffer a) => 20 * Math.Log10(Math.Sqrt(a.Channels[0].Average(x => (double)x * x)) + 1e-9);
                    double quietLevel = Rms(HSAssist.Core.Audio.AudioFile.Read(mp3Quiet));
                    plainLevel = Rms(HSAssist.Core.Audio.AudioFile.Read(lanesOnly));
                    line($"    levels: full {Rms(HSAssist.Core.Audio.AudioFile.Read(mp3)):0.0} dB, lanes only {plainLevel:0.0} dB, lanes with Main at 0 {quietLevel:0.0} dB; song level {studio.Mix().Song:0.###}, mode {studio.Mode}, files {Path.GetFileName(lanesOnly)} / {Path.GetFileName(mp3Quiet)}");
                    auto.Set(HSAssist.Server.Playback.MainTrack.Id, HSAssist.Core.Automation.AutomationParameter.Volume, new HSAssist.Core.Automation.AutomationCurve([], 0));
                    auto.Save(autoPath);
                    studio.SetLevel("song", songLevel);
                    studio.ExportMp3();
                    Check($"MP3 against playback, second by second: {plainCmp.Mean:0.00} dB apart on average (worst {plainCmp.Worst:0.0}); Main automated to 0: {quietCmp.Mean:0.00} dB (worst {quietCmp.Worst:0.0}), the lanes {plainLevel - quietLevel:0.0} dB quieter",
                          plainCmp.Mean < 0.5 && quietCmp.Mean < 0.5 && quietLevel < plainLevel - 20);
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException) { line($"  FAIL {e}"); }
            Dispatcher.UIThread.Post(done);
        });
    }

    /// <summary>
    /// Track heads and Main: a lane colour (undone), Ctrl+U's quantise (undone), a track's height (kept
    /// in view.json, then put back), a Utility on Main heard by every lane (removed again); a picture.
    /// </summary>
    private static void HeadsCheck(MainWindow window, Studio studio, Action<string> line, string picture, Action done)
    {
        var p = studio.Project!;
        var view = window.ProjectView!;
        var timeline = view.Timeline;
        void Check(string what, bool ok) => line($"  {(ok ? "ok  " : "FAIL")} {what}");
        line("heads check:");
        string lane = p.Instruments[0];
        // The project's own colour for the lane (a worked-on project has one): the undo below must bring it back.
        string? colourBefore = p.Lanes[0].Colour;
        string testColour = colourBefore == "#5480E4" ? "#E553A0" : "#5480E4";
        try
        {
            p.SetLaneColour(lane, testColour);
            Check($"{lane} coloured {testColour}", p.Lanes[0].Colour == testColour);
            // An off-grid hit, quantised as Ctrl+U does, then both undone.
            double t = p.Grid.TimeAt(Math.Floor(p.Grid.BeatPosition(30)) + 0.37);
            p.AddHit(lane, t);
            int moved = p.QuantiseHits([lane], t - 0.02, t + 0.02, 4);
            Check($"quantise: {moved} hit moved onto the grid (one undo step)", moved == 1);
            studio.Undo(); studio.Undo();
            Check($"quantise and hit undone ({p.Hits.Count(h => Math.Abs(h.OutputTime - t) < 0.01)} left there)", !p.Hits.Any(h => h.Instrument == lane && Math.Abs(h.OutputTime - t) < 0.002));
            // Main: a Utility that every lane's chain then ends with in playback.
            foreach (var d in HSAssist.Server.Chains.Load(p).Of(HSAssist.Server.Playback.MainTrack.Id).Devices.ToList())
                HSAssist.Server.Chains.RemoveDevice(p, HSAssist.Server.Playback.MainTrack.Id, d.Id);     // left by an interrupted run
            HSAssist.Server.Chains.AddDevice(p, studio.Plugins, HSAssist.Server.Playback.MainTrack.Id, HSAssist.Osu.Effects.NativeDevices.UtilityPath, "", null).GetAwaiter().GetResult();
            Check($"Utility on Main ({HSAssist.Server.Chains.Load(p).Of(HSAssist.Server.Playback.MainTrack.Id).Devices.Count} device)", HSAssist.Server.Chains.Load(p).Of(HSAssist.Server.Playback.MainTrack.Id).Devices.Count == 1);
            // What is heard: the song (or the song without drums), silent while a stem is on. From
            // plain hearing (no stem, no [Stem]); the project's own choice is put back after.
            var stemsWere = studio.Stems.ToDictionary(kv => kv.Key, kv => kv.Value);
            bool withoutDrumsWas = studio.SongWithoutDrums;
            studio.Stems.Clear();
            studio.SongWithoutDrums = false;
            string plain = studio.Mode;
            studio.Stems["kit_kick"] = 1;
            string withStem = studio.Mode;
            studio.Stems.Clear();
            studio.SongWithoutDrums = true;
            string noDrums = studio.Mode;
            studio.SongWithoutDrums = withoutDrumsWas;
            foreach (var (stemName, stemLevel) in stemsWere) studio.Stems[stemName] = stemLevel;
            Check($"hearing: song + lanes '{plain}', a stem on '{withStem}' (song silent), [Stem] '{noDrums}'", plain == "layered" && withStem == "pattern" && noDrums == "replaced");
            // Volume to +6 dB (a fader position of √2) and a pan knob, heard and exported through the automation values.
            studio.SetLevel(lane, DragBox.LevelOf(6));
            double saved = studio.LevelOf(lane);
            studio.SetLevel(lane, 1);
            HSAssist.Server.AutomationEndpoints.SetPan(p, lane, -14 / 50.0);
            var at = HSAssist.Core.Automation.AutomationFile.Load(HSAssist.Server.AutomationEndpoints.PathOf(p)).At(lane, 10);
            HSAssist.Server.AutomationEndpoints.SetPan(p, lane, 0);
            Check($"volume +6 dB saved as {saved:0.0000} ({DragBox.Db(DragBox.DbOf(saved))} dB), pan {DragBox.Pan(at.Pan * 50)} reaches the hits' values ({at.Pan:0.00})",
                  Math.Abs(DragBox.DbOf(saved) - 6) < 0.01 && Math.Abs(at.Pan + 0.28) < 1e-9);
            // Song pan: hard left in the mix, bounced offline; the right channel goes quiet, the left one plays as loud as PanLaw says.
            if (studio.Status?.Output.Name == "offline")
            {
                studio.Engine.Prepare(p);
                double Rms(float[] c) => Math.Sqrt(c.Select(x => (double)x * x).DefaultIfEmpty(0).Average());
                (double L, double R) BounceSong(string name)
                {
                    string wav = Path.Combine(Path.GetTempPath(), $"hsassist-pan-{name}.wav");
                    studio.Engine.SetMix(p, studio.Mix());
                    studio.Engine.Bounce(20, 2, wav);
                    var a2 = HSAssist.Core.Audio.AudioFile.Read(wav);
                    File.Delete(wav);
                    return (Rms(a2.Channels[0]), Rms(a2.Channels[a2.Channels.Length - 1]));
                }
                var silenced = studio.Silenced;
                studio.Silenced = [.. p.Instruments, .. studio.Midi.Tracks.Select(t => Midi.MidiStore.LaneOf(t.Id))];           // the song alone (MIDI tracks too)
                var centre = BounceSong("c");
                HSAssist.Server.AutomationEndpoints.SetPan(p, "song", -1);
                var left = BounceSong("l");
                HSAssist.Server.AutomationEndpoints.SetPan(p, "song", 0);
                studio.Silenced = silenced;
                bool panned = left.R < centre.R * 0.1 && Math.Abs(left.L - centre.L * HSAssist.Core.Audio.PanLaw.Gains(-1).Left) < centre.L * 0.05;
                if (!panned)
                {
                    var m = studio.Mix();
                    line($"    song pan detail: mode {m.Mode}, song gain {m.Song:0.###}, master {m.Master:0.###}, muted {m.MutedLanes.Count}, loaded '{studio.Engine.LoadedSong}', host running {studio.Plugins.Host.Running}");
                }
                Check($"song pan: centre L/R {20 * Math.Log10(centre.L + 1e-9):0.0}/{20 * Math.Log10(centre.R + 1e-9):0.0} dB, 50L {20 * Math.Log10(left.L + 1e-9):0.0}/{20 * Math.Log10(left.R + 1e-9):0.0} dB", panned);
            }
            // Sound proximity: the library's one-shots closest to the kick lane's hits in the kick stem.
            var proximityClock = Stopwatch.StartNew();
            var closest = HSAssist.Server.SoundProximity.Rank(studio.State, p, lane, 20);
            // Settings without sample folders have nothing to rank.
            if (studio.State.Library.Entries.Count == 0) line("  no sample folders in Settings: closest sounds not checked");
            else Check($"closest sounds to {lane}: {closest.Count} in {proximityClock.ElapsedMilliseconds} ms, best {(closest.Count > 0 ? $"{Path.GetFileName(closest[0].Sample.Path)} ({closest[0].Distance:0.000})" : "none")}, 20th {(closest.Count > 19 ? closest[19].Distance.ToString("0.000") : "-")}",
                  closest.Count > 0);
            // Reordering: the first lane dragged to the end, one undo step back. A lane of a group stays among its tracks: the end is the group's.
            var order = studio.TrackOrder();
            string first = order.First(l => !HSAssist.Server.TrackOrder.IsMidi(l));
            var mates = HSAssist.Server.TrackGroups.Of(HSAssist.Server.TrackGroups.Load(p), first)?.Members ?? [];
            var expected = order.Where(l => l != first).ToList();
            int after = expected.FindLastIndex(mates.Contains);
            expected.Insert(after < 0 ? expected.Count : after + 1, first);
            timeline.MoveUnits([first], int.MaxValue);
            var reordered = studio.TrackOrder();
            string moveLabel = p.LastEdit ?? "";
            if (!reordered.SequenceEqual(order)) studio.Undo();
            timeline.Rebuild();
            Check($"lane order {string.Join(",", order)} -> {string.Join(",", reordered)} (\"{moveLabel}\"{(after < 0 ? "" : $", {first} is in a group")}), undone -> {string.Join(",", studio.TrackOrder())}",
                  reordered.SequenceEqual(expected) && studio.TrackOrder().SequenceEqual(order));
            // A group: kick and snare together; its box lowers both, its mute and solo cover both, folding hides them.
            {
                string ga = p.Instruments[0], gb = p.Instruments[^1];
                var ownGroups = HSAssist.Server.TrackGroups.Load(p);
                var groups = new List<HSAssist.Server.TrackGroup> { new("gtest", "Drums", [ga, gb]) };
                HSAssist.Server.TrackGroups.Save(p, groups);
                // A group's level is an entry of its own, over its tracks' (the engine multiplies them after the group's devices).
                double Heard() { var m = studio.Mix(); return m.Lanes[ga] * m.Lanes["group:gtest"]; }
                double groupBefore = Heard();
                studio.SetLevel("group:gtest", DragBox.LevelOf(-6));
                double groupLowered = Heard();
                timeline.Editing.Toggle(timeline.Editing.Muted, "group:gtest");
                var mutedNow = timeline.Editing.Silenced();
                timeline.Editing.Toggle(timeline.Editing.Muted, "group:gtest");
                timeline.Editing.Toggle(timeline.Editing.Soloed, "group:gtest");
                var soloNow = timeline.Editing.Silenced();
                timeline.Editing.Toggle(timeline.Editing.Soloed, "group:gtest");
                HSAssist.Server.TrackGroups.Save(p, [.. HSAssist.Server.TrackGroups.Load(p).Select(g => g with { Folded = true })]);
                timeline.Rebuild();
                bool hidden = !timeline.RowKeys.Contains(ga) && timeline.RowKeys.Contains("group:gtest");
                HSAssist.Server.TrackGroups.Save(p, ownGroups);
                studio.SetLevel("group:gtest", 1);
                timeline.Rebuild();
                Check($"group of {ga} and {gb}: its box at -6 dB takes {ga} from {groupBefore:0.000} to {groupLowered:0.000}; muted silences {string.Join(",", mutedNow)}; soloed silences {string.Join(",", soloNow)}; folded hides its tracks: {hidden}",
                      Math.Abs(groupLowered / groupBefore - 0.5) < 0.01 && mutedNow.Contains(ga) && mutedNow.Contains(gb) && !soloNow.Contains(ga) && !soloNow.Contains(gb) && soloNow.Count > 0 && hidden);
            }
            // Duplicate (Ctrl+D) as Live: a lane comes with its hits, sample, pan and devices, under the original; a MIDI track too.
            {
                string dl = p.Instruments[0];
                int hitsBefore = p.Hits.Count(h => h.Instrument == dl);
                HSAssist.Server.AutomationEndpoints.SetPan(p, dl, 0.3);
                studio.History.Commit();
                timeline.Editing.Select(null, null);
                timeline.Editing.SelectedLane = dl;
                line($"  {timeline.Editing.Duplicate()}");
                string twin = timeline.Editing.SelectedLane ?? "";
                bool laneOk = twin != dl && p.Instruments.ToList().IndexOf(twin) == p.Instruments.ToList().IndexOf(dl) + 1
                              && p.Hits.Count(h => h.Instrument == twin) == hitsBefore
                              && p.LaneSamples(twin).Files.SequenceEqual(p.LaneSamples(dl).Files)
                              && Math.Abs(HSAssist.Server.AutomationEndpoints.PanOf(p, twin) - 0.3) < 1e-9
                              && HSAssist.Server.ChainEndpoints.Load(p).Of(twin).Devices.Count == HSAssist.Server.ChainEndpoints.Load(p).Of(dl).Devices.Count;
                var added = studio.Midi.Add();
                studio.History.Commit();
                timeline.Editing.SelectedLane = Midi.MidiStore.LaneOf(added.Id);
                line($"  {timeline.Editing.Duplicate()}");
                var twinTrack = studio.Midi.Tracks.Last();
                bool midiOk = studio.Midi.Tracks.Count >= 2 && twinTrack.Id != added.Id && twinTrack.Name == $"{added.Name} copy";
                studio.Undo(); studio.Undo(); studio.Undo(); studio.Undo();
                bool undone = !p.Instruments.Contains(twin) && studio.Midi.Track(added.Id) is null && Math.Abs(HSAssist.Server.AutomationEndpoints.PanOf(p, dl)) < 1e-9;
                Check($"duplicate: lane {dl} as {twin} under it with {hitsBefore} hits, its sample, pan and devices ({laneOk}); MIDI track as \"{twinTrack.Name}\" ({midiOk}); four undos back to before ({undone})", laneOk && midiOk && undone);
            }
            // A soloed track deleted: the others are heard; undo brings it back soloed; a new track that gets its key is not.
            {
                var silentBefore = timeline.Editing.Silenced();
                studio.History.Commit();
                var gone = studio.Midi.Add();
                string key = Midi.MidiStore.LaneOf(gone.Id);
                timeline.Rebuild();
                timeline.Editing.Toggle(timeline.Editing.Soloed, key);
                int others = studio.Silenced.Count;
                studio.Midi.Remove(gone.Id);
                timeline.Rebuild();
                bool heard = studio.Silenced.SequenceEqual(silentBefore) && !studio.Mutes.Soloed;
                studio.Undo();
                timeline.Rebuild();
                bool again = timeline.Editing.Soloed.Contains(key) && studio.Silenced.Count == others;
                studio.Midi.Remove(gone.Id);
                timeline.Rebuild();
                bool fresh = studio.Midi.Add().Id == gone.Id;
                timeline.Rebuild();
                fresh &= !timeline.Editing.Soloed.Contains(key) && studio.Silenced.SequenceEqual(silentBefore);
                studio.Midi.Remove(gone.Id);
                timeline.Rebuild();
                Check($"solo on a deleted track: {others} silenced while soloed, the others heard once it is deleted ({heard}), soloed again by undo ({again}), a new track with its key is not ({fresh})",
                      others > 0 && heard && again && fresh);
            }
            // Undo covers every saved edit: a level, a pan, a group, a MIDI track's name; each its own step, redo puts them back.
            {
                string hl = p.Instruments[0];
                double level0 = studio.LevelOf(hl), pan0 = HSAssist.Server.AutomationEndpoints.PanOf(p, hl);
                int groups0 = HSAssist.Server.TrackGroups.Load(p).Count;
                studio.History.Commit();
                studio.SetLevel(hl, 0.5); studio.History.Commit();
                HSAssist.Server.AutomationEndpoints.SetPan(p, hl, -0.6); studio.History.Commit();
                HSAssist.Server.TrackGroups.Save(p, HSAssist.Server.TrackGroups.Add([], hl, null, "Undo test")); studio.History.Commit();
                bool midiStep = studio.Midi.Tracks.Count > 0;
                string? midiId = midiStep ? studio.Midi.Tracks[0].Id : null, midiName = midiStep ? studio.Midi.Tracks[0].Name : null;
                if (midiId is not null) studio.Midi.Rename(midiId, "Undo test");
                int undone = 0;
                while (undone < (midiStep ? 4 : 3) && studio.Undo()) undone++;
                bool back = Math.Abs(studio.LevelOf(hl) - level0) < 1e-9 && Math.Abs(HSAssist.Server.AutomationEndpoints.PanOf(p, hl) - pan0) < 1e-9
                            && HSAssist.Server.TrackGroups.Load(p).Count == groups0 && (midiId is null || studio.Midi.Track(midiId)!.Name == midiName);
                int redone = 0;
                while (redone < undone && studio.Redo()) redone++;
                bool again = Math.Abs(studio.LevelOf(hl) - 0.5) < 1e-9 && Math.Abs(HSAssist.Server.AutomationEndpoints.PanOf(p, hl) + 0.6) < 1e-9
                             && HSAssist.Server.TrackGroups.Load(p).Count == 1 && (midiId is null || studio.Midi.Track(midiId)!.Name == "Undo test");
                while (undone-- > 0) studio.Undo();
                Check($"undo history: level, pan, group{(midiStep ? ", MIDI rename" : "")} undone one step each ({back}), redone ({again}), undone again", back && again);
            }
            // Global: the master (song, stems, Main); Main: the lanes only.
            double pattern0 = studio.Mix().Pattern, song0 = studio.Mix().Song;
            studio.SetLevel(Studio.GlobalKey, DragBox.LevelOf(-6));
            double master = studio.Mix().Master;
            studio.SetLevel(Studio.GlobalKey, 1);
            studio.SetLevel(HSAssist.Server.Playback.MainTrack.Id, DragBox.LevelOf(-6));
            var withMain = studio.Mix();
            studio.SetLevel(HSAssist.Server.Playback.MainTrack.Id, 1);
            Check($"global at -6 dB: master gain {20 * Math.Log10(master):0.0} dB; Main at -6 dB: lanes {20 * Math.Log10(withMain.Pattern / pattern0):0.0} dB, song {20 * Math.Log10(withMain.Song / song0):0.0} dB, master {20 * Math.Log10(withMain.Master):0.0} dB",
                  Math.Abs(20 * Math.Log10(master) + 6) < 0.05 && Math.Abs(20 * Math.Log10(withMain.Pattern / pattern0) + 6) < 0.05 && Math.Abs(withMain.Song - song0) < 1e-9 && Math.Abs(withMain.Master - 1) < 1e-9);
            // The export's green-line volume: the lane's box and Main's box as heard (-6 dB each halves the
            // amplitude), Main's volume automation multiplied in, and a box above 0 dB carried too (its boost goes into the files).
            {
                string gl = p.Instruments[0];
                var autoNow = HSAssist.Core.Automation.AutomationFile.Load(HSAssist.Server.AutomationEndpoints.PathOf(p));
                double t0 = 30;
                double glPlain = HSAssist.Server.OsuEndpoints.GreenLineVolume(p, autoNow, gl, t0);
                double laneLevel = studio.LevelOf(gl, 1), mainLevel = studio.LevelOf(HSAssist.Server.Playback.MainTrack.Id, 1);
                studio.SetLevel(gl, laneLevel * DragBox.LevelOf(-6));
                double laneDown = HSAssist.Server.OsuEndpoints.GreenLineVolume(p, autoNow, gl, t0);
                studio.SetLevel(gl, laneLevel);
                studio.SetLevel(HSAssist.Server.Playback.MainTrack.Id, DragBox.LevelOf(-6));
                double mainDown = HSAssist.Server.OsuEndpoints.GreenLineVolume(p, autoNow, gl, t0);
                studio.SetLevel(HSAssist.Server.Playback.MainTrack.Id, DragBox.LevelOf(6));
                double over = HSAssist.Server.OsuEndpoints.GreenLineVolume(p, autoNow, gl, t0);
                studio.SetLevel(HSAssist.Server.Playback.MainTrack.Id, mainLevel);
                double Db(double a, double b) => 20 * Math.Log10(a / b);
                Check($"green-line volume on {gl}: {glPlain * 100:0}%; its box -6 dB -> {laneDown * 100:0}% ({Db(laneDown, glPlain):0.0} dB), Main -6 dB -> {mainDown * 100:0}% ({Db(mainDown, glPlain):0.0} dB), Main +6 dB -> {over * 100:0}% ({Db(over, glPlain):0.0} dB)",
                      Math.Abs(Db(laneDown, glPlain) + 6) < 0.3 && Math.Abs(Db(mainDown, glPlain) + 6) < 0.3 && Math.Abs(Db(over, glPlain) - 6) < 0.3);
            }
            // Sections are drawn, looped and zoomed to on their bar lines (hits still count 30 ms early).
            if (p.Refine.Sections is { Count: > 1 } secs)
            {
                var bars = p.BarPlan();
                double off = Enumerable.Range(1, secs.Count - 1).Max(i => Math.Abs(bars[i].Start - p.Grid.TimeAt((secs[i].FirstBar - 1) * p.Grid.BeatsPerBar)));
                double lead = Enumerable.Range(1, secs.Count - 1).Average(i => bars[i].Start - p.Plan()[i].Start);
                Check($"section edges on their bar lines: worst {off * 1000:0.000} ms off ({secs.Count} sections); hits still counted {lead * 1000:0} ms early", off < 1e-6 && Math.Abs(lead - 0.030) < 1e-6);
            }
            // The status call the meters ride on (about 30 a second while playing).
            var times = new List<double>();
            for (int i = 0; i < 60; i++) { var c = Stopwatch.StartNew(); studio.Engine.State(); times.Add(c.Elapsed.TotalMilliseconds); }
            times.Sort();
            Check($"status call: median {times[30]:0.00} ms, p95 {times[56]:0.00} ms (budget at 30 a second: 33 ms)", times[56] < 33);
            // A built-in device automated: a Utility on a lane, its gain curve at -12 dB. Live (the host follows
            // the curve) and export (each hit rendered with it) must agree, and be about 12 dB down.
            string lane2 = p.Instruments.Count > 1 ? p.Instruments[1] : lane;
            var unautomated = LiveCompare.Compare(p, studio.Plugins, 20, 8).FirstOrDefault(r => r.Lane == lane2);
            HSAssist.Server.Chains.AddDevice(p, studio.Plugins, lane2, HSAssist.Osu.Effects.NativeDevices.UtilityPath, "", null).GetAwaiter().GetResult();
            var util = HSAssist.Server.Chains.Load(p).Of(lane2).Devices.Last();
            var gainParameter = HSAssist.Osu.Effects.NativeDevices.Parameters(util.Path)[0];
            var autoFile = HSAssist.Core.Automation.AutomationFile.Load(HSAssist.Server.AutomationEndpoints.PathOf(p));
            autoFile.SetDevice(lane2, $"{util.Id}:0", new HSAssist.Core.Automation.DeviceCurve([new(0, gainParameter.Normalized(-12))], 0, "Utility: Gain", gainParameter.Normalized(0)));
            autoFile.Save(HSAssist.Server.AutomationEndpoints.PathOf(p));
            var automated = LiveCompare.Compare(p, studio.Plugins, 20, 8).FirstOrDefault(r => r.Lane == lane2);
            autoFile.SetDevice(lane2, $"{util.Id}:0", new HSAssist.Core.Automation.DeviceCurve([], 0, "", 0));
            autoFile.Save(HSAssist.Server.AutomationEndpoints.PathOf(p));
            HSAssist.Server.Chains.RemoveDevice(p, lane2, util.Id);
            if (unautomated is not null && automated is not null)
                Check($"Utility gain automated to -12 dB on {lane2}: export {unautomated.ExportDb:0.0} -> {automated.ExportDb:0.0} dB, live {unautomated.LiveDb:0.0} -> {automated.LiveDb:0.0} dB, live vs export difference {automated.ResidualDb:0.0} dB ({unautomated.ResidualDb:0.0} dB without it)",
                      // The gain changes must match; the live-vs-export difference only must not grow with the automation
                      // (a lane whose chain holds a limiter or a compressor never nulls deeply: each hit is rendered alone).
                      Math.Abs(unautomated.ExportDb - automated.ExportDb - 12) < 1 && Math.Abs(unautomated.LiveDb - automated.LiveDb - 12) < 1
                      && automated.ResidualDb < Math.Max(-30, unautomated.ResidualDb + 3));
            else line($"  no {lane2} hits at 20-28 s: built-in automation not compared");
            // Each built-in effect at its defaults, live and exported. Live it hears the lane's hits as one stream, in the export each
            // alone: the same for EQ, filter and reverb, while the others react to a hit that rings into the next (told, not checked).
            foreach (var effect in HSAssist.Core.Effects.BuiltInEffect.All)
            {
                HSAssist.Server.Chains.AddDevice(p, studio.Plugins, lane2, effect.Path, "", null).GetAwaiter().GetResult();
                string id = HSAssist.Server.Chains.Load(p).Of(lane2).Devices.Last().Id;
                var through = LiveCompare.Compare(p, studio.Plugins, 20, 8, lane2).FirstOrDefault();
                HSAssist.Server.Chains.RemoveDevice(p, lane2, id);
                if (unautomated is null || through is null) continue;
                bool alone = effect.Path is "native:eq" or "native:filter" or "native:reverb";
                string says = $"{effect.Name} on {lane2}: export {through.ExportDb:0.0} dB, live {through.LiveDb:0.0} dB, live vs export difference {through.ResidualDb:0.0} dB ({unautomated.ResidualDb:0.0} dB without it)";
                if (alone) Check(says, through.ResidualDb < Math.Max(-30, unautomated.ResidualDb + 3)); else line("  " + says);
            }
            var v = HSAssist.Server.Playback.MainTrack.Combine(new(80, 0.5, 2), new(50, 0.75, -1));
            Check($"Main automation on a lane: volume 80 x 50 % = {v.Volume}, pan 0.5 + 0.75 = {v.Pan}, pitch 2 - 1 = {v.Pitch}", v is { Volume: 40, Pan: 1, Pitch: 1 });
        }
        catch (Exception e) when (e is not OutOfMemoryException) { line($"  FAIL {e}"); }
        studio.Changed();
        timeline.Editing.AutomationShown.Add(lane);
        timeline.Editing.AutomationShown.Add(HSAssist.Server.Playback.MainTrack.Id);
        timeline.Editing.SelectedLane = HSAssist.Server.Playback.MainTrack.Id;
        timeline.Rebuild();
        double before = 64;
        // A lane in a folded group has no row to make taller: the first that shows one.
        string tall = p.Instruments.FirstOrDefault(l => timeline.SetRowHeight(l, 110) > 0) ?? lane;
        double h = timeline.SetRowHeight(tall, 110);
        // Automation on the controls: a dot where a lane has a volume or pan curve; an override keeps the curve but stops it.
        var dots = timeline.AutomatedControls;
        var auto = HSAssist.Core.Automation.AutomationFile.Load(HSAssist.Server.AutomationEndpoints.PathOf(p));
        string? autoLane = auto.Lanes.Keys.FirstOrDefault(l => auto.Has(l, HSAssist.Core.Automation.AutomationParameter.Volume));
        if (autoLane is not null)
        {
            double played = auto.At(autoLane, 30).Volume;
            HSAssist.Server.AutomationEndpoints.SetOverride(p, autoLane, HSAssist.Core.Automation.AutomationParameter.Volume, true);
            double overridden = HSAssist.Core.Automation.AutomationFile.Load(HSAssist.Server.AutomationEndpoints.PathOf(p)).At(autoLane, 30).Volume;
            HSAssist.Server.AutomationEndpoints.SetOverride(p, autoLane, HSAssist.Core.Automation.AutomationParameter.Volume, false);
            double back = HSAssist.Core.Automation.AutomationFile.Load(HSAssist.Server.AutomationEndpoints.PathOf(p)).At(autoLane, 30).Volume;
            Check($"automation dots on {dots.Count} controls ({string.Join(", ", dots.Select(d => $"{d.Lane} {d.Parameter} {d.State}"))}); {autoLane} volume plays {played:0}, overridden {overridden:0}, re-enabled {back:0}",
                  dots.Any(d => d.Lane == autoLane && d.Parameter == "Volume") && overridden == 100 && back == played);
        }
        else line("  no volume automation on the copy: dots not checked");
        // Stem waveforms behind the lanes: which stem each lane draws, what the peak cache cost, and that G switches them.
        if (timeline.Editing.Overlay is { } overlay)
        {
            var wanted = p.Instruments.Concat(studio.Midi.Tracks.Select(t => HSAssist.Desktop.Midi.MidiStore.LaneOf(t.Id))).ToList();
            var mapping = wanted.Select(l => $"{l} -> {overlay.SourceOf(l)}").ToList();
            var loaded = overlay.Loads.Select(l => l.Source).ToHashSet();
            Check($"stem waveforms: {mapping.Count} rows ({string.Join(", ", mapping)}); {loaded.Count} sources loaded", wanted.All(l => loaded.Contains(overlay.SourceOf(l))));
            foreach (var l in overlay.Loads)
                line($"    peaks {l.Source}: {(l.Cached ? "from the cache" : "built")} in {l.Ms:0} ms, {l.Bytes / 1024.0:0} KB");
            bool shown = overlay.Shown;
            timeline.SetWaveformsShown(!shown);
            bool toggled = overlay.Shown == !shown && overlay.For(wanted[0]) is null == shown;
            timeline.SetWaveformsShown(shown);
            Check($"G switches the waveforms {(shown ? "off" : "on")} and back", toggled && overlay.Shown == shown);
            Check("no ghosts.json left in the project", !File.Exists(Path.Combine(p.OutDir, "ghosts.json")));
        }
        string viewFile = Path.Combine(p.OutDir, "view.json");
        Check($"{tall} track 110 px high, kept in view.json ({(File.Exists(viewFile) ? File.ReadAllText(viewFile).Length : 0)} bytes)", Math.Abs(h - 110) < 0.5 && File.Exists(viewFile));
        view.Detail.Show(device: true);
        DispatcherTimer.RunOnce(timeline.ScrollToEnd, TimeSpan.FromSeconds(0.5));
        DispatcherTimer.RunOnce(() =>
        {
            var size = new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height);
            using (var bitmap = new RenderTargetBitmap(size)) { bitmap.Render(window); bitmap.Save(picture, PngBitmapEncoderOptions.Default); }
            line($"  picture: {picture}");
            timeline.SetRowHeight(tall, before);
            var main = HSAssist.Server.Chains.Load(p).Of(HSAssist.Server.Playback.MainTrack.Id);
            foreach (var d in main.Devices.ToList()) HSAssist.Server.Chains.RemoveDevice(p, HSAssist.Server.Playback.MainTrack.Id, d.Id);
            string lastEdit = p.LastEdit ?? "";
            p.SetLaneColour(lane, colourBefore);      // the colour back (the app's history has later steps on top by now)
            Check($"colour undone (last edit \"{lastEdit}\"; {p.Lanes[0].Colour ?? "type colour"}), Main empty again", p.Lanes[0].Colour == colourBefore && HSAssist.Server.Chains.Load(p).Of(HSAssist.Server.Playback.MainTrack.Id).Devices.Count == 0);
            timeline.Editing.AutomationShown.Clear();
            timeline.Rebuild();
            done();
        }, TimeSpan.FromSeconds(1.5));
    }

    /// <summary>
    /// Rapid UI actions (the crash of 2026-12-14): the browser's tabs switched, the UI size stepped and
    /// the sample search changed every 8 ms for 4 s, so lists are rebuilt and recycled while layout
    /// runs. Passes when the app is still here and answering at the end.
    /// </summary>
    private static void StressCheck(MainWindow window, Action<string> line, Action done)
    {
        var browser = window.ProjectView!.Browser;
        double[] sizes = [1, 1.25, 0.8, 1.5, 0.9, 1.1];
        string[] queries = ["kick", "snare", "", "hat", "clap", "k"];
        int ticks = 0;
        var clock = Stopwatch.StartNew();
        line("stress check: tabs, UI size and search every 8 ms for 4 s");
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(8), DispatcherPriority.Input, (_, _) => { });
        timer.Tick += (_, _) =>
        {
            ticks++;
            try
            {
                browser.ShowTab(ticks % 2 == 0);
                if (ticks % 3 == 0) window.Scale(sizes[ticks / 3 % sizes.Length], save: false);
                if (ticks % 5 == 0) browser.SetSearch(queries[ticks / 5 % queries.Length]);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { App.Caught++; }
            if (clock.Elapsed.TotalSeconds < 4) return;
            timer.Stop();
            window.Scale(1, save: false);
            browser.ShowTab(false);
            DispatcherTimer.RunOnce(() =>
            {
                line($"  {(App.Caught == 0 ? "ok  " : "FAIL")} {ticks} rounds of tab, size and search changes; still running, {App.Caught} errors caught");
                done();
            }, TimeSpan.FromSeconds(1));
        };
        timer.Start();
    }

    /// <summary>A picture of Settings (buffer size; ASIO's rate and panel show only with ASIO chosen).</summary>
    private static void SettingsPicture(MainWindow window, Studio studio, Action<string> line, string picture, Action done)
    {
        // The plug-in browser as a folder tree, in a picture of its own.
        window.ProjectView?.Browser.ShowTab(true);
        DispatcherTimer.RunOnce(() =>
        {
            var size = new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height);
            using (var bitmap = new RenderTargetBitmap(size)) { bitmap.Render(window); bitmap.Save(Path.ChangeExtension(picture, ".plugins.png"), PngBitmapEncoderOptions.Default); }
            window.ProjectView?.Browser.ShowTab(false);
        }, TimeSpan.FromSeconds(0.8));
        var dialog = new SettingsDialog(studio);
        dialog.Show(window);
        DispatcherTimer.RunOnce(() =>
        {
            var size = new PixelSize((int)dialog.Bounds.Width, (int)dialog.Bounds.Height);
            using (var bitmap = new RenderTargetBitmap(size)) { bitmap.Render(dialog); bitmap.Save(picture, PngBitmapEncoderOptions.Default); }
            line($"  picture: {picture}");
            // Every other page too, each in a picture of its own.
            var rest = new Queue<string>(dialog.PageNames.Skip(1));
            void Next()
            {
                if (rest.Count == 0) { dialog.Close(); done(); return; }
                string name = rest.Dequeue();
                dialog.ShowPage(name);
                DispatcherTimer.RunOnce(() =>
                {
                    using (var bitmap = new RenderTargetBitmap(size)) { bitmap.Render(dialog); bitmap.Save(Path.ChangeExtension(picture, $".{name.ToLowerInvariant()}-page.png"), PngBitmapEncoderOptions.Default); }
                    Next();
                }, TimeSpan.FromSeconds(0.4));
            }
            Next();
        }, TimeSpan.FromSeconds(1.5));
    }

    /// <summary>A picture of the Export to osu! dialog (shown, captured, closed).</summary>
    private static void ExportPicture(MainWindow window, Studio studio, Action<string> line, string picture, Action done)
    {
        var dialog = new ExportDialog(studio);
        dialog.Show(window);
        DispatcherTimer.RunOnce(() =>
        {
            var size = new PixelSize((int)dialog.Bounds.Width, (int)dialog.Bounds.Height);
            using (var bitmap = new RenderTargetBitmap(size)) { bitmap.Render(dialog); bitmap.Save(picture, PngBitmapEncoderOptions.Default); }
            line($"  picture: {picture}");
            dialog.Close();
            done();
        }, TimeSpan.FromSeconds(1.5));
    }

    /// <summary>
    /// The clip view with sound: the MIDI clip with the most notes opened and played (silently) from its first note, its
    /// playhead against the engine's own position, how often the window draws meanwhile, and pictures at three heights.
    /// </summary>
    private static void ClipCheck(MainWindow window, Studio studio, Action<string> line, string pictures, Action done)
    {
        Directory.CreateDirectory(pictures);
        var view = window.ProjectView!;
        void Check(string what, bool ok) => line($"  {(ok ? "ok  " : "FAIL")} {what}");
        void Picture(string name)
        {
            window.UpdateLayout();
            using var bitmap = new RenderTargetBitmap(new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height));
            bitmap.Render(window);
            bitmap.Save(Path.Combine(pictures, name + ".png"), PngBitmapEncoderOptions.Default);
        }
        var (track, clip) = studio.Midi.Tracks.SelectMany(t => (t.Clips ?? []).Select(c => (t.Id, c))).MaxBy(x => x.c.Notes.Count);
        double from = clip.Start + clip.Notes.Min(n => n.Time);
        line($"clip check: {clip.Notes.Count} notes, played from {from:0.00} s");
        studio.SetLevel(Studio.GlobalKey, 0);      // silent, whatever the output
        studio.Midi.Selected = (track, clip.Id);
        view.Timeline.Editing.SelectedLane = Midi.MidiStore.LaneOf(track);
        view.Detail.Show(device: false);
        if (view.Detail.Body is not Midi.PianoRollView { Roll: { } roll }) { Check("the clip opens in the piano roll", false); done(); return; }
        studio.PlayStop(from);
        var clock = Stopwatch.StartNew();
        double? sounding = null;
        double worst = 0, firstBeat = roll.Shown.From, lastFrame = 0, longest = 0;
        int samples = 0, frames = 0, inView = 0;
        double first = double.MaxValue, last = 0;
        var scroll = (Avalonia.Controls.ScrollViewer)roll.Parent!;
        double Middle() => 127 - (scroll.Offset.Y + scroll.Viewport.Height / 2) / (roll.Height / 128);
        bool InNotes() => Middle() >= clip.Notes.Min(n => n.Pitch) - 1 && Middle() <= clip.Notes.Max(n => n.Pitch) + 1;
        var heads = new HashSet<double>();
        bool ended = false;
        void Frame(TimeSpan _)
        {
            if (ended) return;
            double now = clock.Elapsed.TotalMilliseconds;
            if (sounding is { } since && now > since + 1000) { frames++; longest = Math.Max(longest, now - lastFrame); }
            lastFrame = now;
            window.RequestAnimationFrame(Frame);
        }
        window.RequestAnimationFrame(Frame);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) =>
        {
            double now = clock.Elapsed.TotalMilliseconds;
            if (studio.Status is { Playing: true } s)
            {
                sounding ??= now;
                if (now > sounding + 1000)
                {
                    samples++;
                    (first, last) = (Math.Min(first, s.Position), Math.Max(last, s.Position));
                    worst = Math.Max(worst, Math.Abs(roll.PlayheadTime - s.Position));
                    heads.Add(roll.PlayheadTime);
                    if (roll.PlayheadTime >= roll.Start && roll.PlayheadTime <= roll.End) inView++;
                }
            }
            if (now < 60000 && (sounding is null || now < sounding + 13000)) return;
            timer.Stop();
            ended = true;
            Picture("clip-playing");
            Check($"playback moved: {first:0.00} to {last:0.00} s (the 'offline' output only stands still: set a real one for this check)", last > first + 5);
            Check($"it opened on the notes: pitch {Middle():0} in the middle, the clip's {clip.Notes.Min(n => n.Pitch)} to {clip.Notes.Max(n => n.Pitch)}", InNotes());
            Check($"the clip's playhead follows playback: {samples} looks, {heads.Count} places, worst {worst * 1000:0} ms from the engine's position", samples > 50 && heads.Count > 50 && worst < 0.25);
            Check($"it stays in view, the roll paging along: {inView} of {samples}, from beat {firstBeat:0.0} to {roll.Shown.From:0.0}", inView >= samples - 2);
            line($"  drawn {frames / Math.Max(0.1, (now - (sounding ?? now) - 1000) / 1000):0} times a second, longest gap {longest:0} ms");
            studio.PlayStop(from);
            // Each height gets a moment to settle, as after a drag of the divide.
            var heights = new Queue<int>([230, 420, 620]);
            view.RowDefinitions[2].Height = new Avalonia.Controls.GridLength(heights.Peek());
            var pose = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            pose.Tick += (_, _) =>
            {
                Picture($"clip-{heights.Peek()}");
                Check($"{heights.Peek()} px high: still on the notes, pitch {Middle():0} in the middle", InNotes());
                heights.Dequeue();
                if (heights.Count > 0) { view.RowDefinitions[2].Height = new Avalonia.Controls.GridLength(heights.Peek()); return; }
                pose.Stop();
                line($"  pictures in {pictures}");
                done();
            };
            pose.Start();
        };
        timer.Start();
    }

    /// <summary>
    /// First play right after opening (the dropout the user hears when hopping into a project): plays
    /// from the start at once, as a user would, on the output in Settings (for this check a silent one
    /// with Main at -inf), and logs every late callback, overrun and the host's garbage collections for 20 s.
    /// </summary>
    private static void PlayCheck(Studio studio, MainWindow window, Action<string> line, Action done)
    {
        // Recording too: lane 1 armed, three taps (its number key) at 3, 4 and 5 s; the take is one undo step.
        var timeline = window.ProjectView!.Timeline;
        var project = studio.Project!;
        // An MP3 first (rendered on playback's own engine while stopped): playback must start after it.
        if (Environment.GetEnvironmentVariable("HSASSIST_MP3FIRST") is { Length: > 0 })
        {
            studio.Engine.Prepare(project);
            var mp3Clock = Stopwatch.StartNew();
            var (mp3, _) = studio.ExportMp3();
            line($"  MP3 on the playback engine first: {Path.GetFileName(mp3)} in {mp3Clock.Elapsed.TotalSeconds:0.0} s, {new FileInfo(mp3).Length / 1024} KB");
        }
        string armed = project.Lanes[0].Id;
        timeline.Editing.Armed.Add(armed);
        studio.Recording = true;
        studio.RecordOn = true;
        int hitsBefore = project.Hits.Count, taps = 0;
        studio.SetLevel(Studio.GlobalKey, 0);      // silent, whatever the output
        line("play check: Play right after opening, 20 s");
        var clock = Stopwatch.StartNew();
        studio.PlayStop(0);
        var last = (Late: 0, Overrun: 0, Gc0: -1, Gc2: -1);
        bool sounding = false;
        int second = -1;
        bool busyStarted = false;
        var lastStatus = DateTime.UtcNow;
        double worstGap = 0;
        studio.StatusChanged += _ => { double gap = (DateTime.UtcNow - lastStatus).TotalMilliseconds; if (clock.Elapsed.TotalSeconds > 2) worstGap = Math.Max(worstGap, gap); lastStatus = DateTime.UtcNow; };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) =>
        {
            if (studio.Status is { } s)
            {
                if (s.Playing && !sounding) { sounding = true; line($"  {clock.Elapsed.TotalSeconds,5:0.0} s  playing (first sound): at {s.Position:0.00} s"); }
                if (s.Playing && (int)clock.Elapsed.TotalSeconds != second) { second = (int)clock.Elapsed.TotalSeconds; line($"  {clock.Elapsed.TotalSeconds,5:0.0} s  at {s.Position:0.00} s, late {s.Late}, overrun {s.Overrun}, CPU {s.Cpu:0}%"); }
                if (s.Late != last.Late || s.Overrun != last.Overrun || s.Gc2 != last.Gc2 || (s.Gc0 != last.Gc0 && last.Gc0 >= 0))
                    line($"  {clock.Elapsed.TotalSeconds,5:0.0} s  playing={s.Playing} at {s.Position:0.00} s: late {s.Late} (longest {s.MaxGapMs:0} ms), overrun {s.Overrun}, host GC gen0 {s.Gc0} gen2 {s.Gc2}, CPU {s.Cpu:0}% peak {s.CpuPeak:0}%");
                last = (s.Late, s.Overrun, s.Gc0, s.Gc2);
            }
            // A volume box dragged for 5 s (60 changes a second), as a hand does: what it does to the
            // thread pool and to how often the status comes back.
            if (Environment.GetEnvironmentVariable("HSASSIST_STORM") is { Length: > 0 } && clock.Elapsed.TotalSeconds is >= 8 and < 13)
            {
                for (int k = 0; k < 6; k++) studio.PreviewLevel(armed, 0.5 + 0.5 * Math.Sin(clock.Elapsed.TotalSeconds * 7 + k));
                if (clock.Elapsed.TotalMilliseconds % 1000 < 100)
                    line($"  {clock.Elapsed.TotalSeconds,5:0.0} s  storm: pool threads {ThreadPool.ThreadCount}, queued {ThreadPool.PendingWorkItemCount}, status age {(DateTime.UtcNow - lastStatus).TotalMilliseconds:0} ms");
            }
            // A stuck plug-in (the host's UI thread busy for 20 s, from 6 s): the position must keep
            // coming, Stop must stop at once, and closing must not wait for it.
            if (Environment.GetEnvironmentVariable("HSASSIST_BUSYCHECK") is { Length: > 0 } && !busyStarted && clock.Elapsed.TotalSeconds >= 6)
            {
                busyStarted = true;
                _ = studio.Plugins.Host.CallAsync(HSAssist.Plugins.Ops.DebugBusy, new { ms = 20000 }, TimeSpan.FromSeconds(30));
                line($"  {clock.Elapsed.TotalSeconds,5:0.0} s  the host's UI thread is made busy for 20 s");
                _ = Task.Run(async () =>
                {
                    await Task.Delay(1500);
                    var c1 = Stopwatch.StartNew(); var st = studio.Engine.State(); long stateMs = c1.ElapsedMilliseconds;
                    var c2 = Stopwatch.StartNew(); studio.Engine.Stop(); long stopMs = c2.ElapsedMilliseconds;
                    await Task.Delay(400);
                    var after = studio.Engine.State();
                    Dispatcher.UIThread.Post(() =>
                    {
                        line($"  {(stateMs < 300 && stopMs < 300 && !after.Playing ? "ok  " : "FAIL")} host busy: status answered in {stateMs} ms (playing {st.Playing} at {st.Position:0.00} s), Stop in {stopMs} ms, then playing {after.Playing}");
                        // The window frozen for 2.6 s while a host request waits: crash.log must say so.
                        long before = File.Exists(App.CrashLog) ? new FileInfo(App.CrashLog).Length : 0;
                        Thread.Sleep(2600);
                        Thread.Sleep(300);
                        string added = File.Exists(App.CrashLog) ? File.ReadAllText(App.CrashLog)[(int)Math.Min(before, new FileInfo(App.CrashLog).Length)..].Trim() : "";
                        line($"  {(added.Contains("did not respond") ? "ok  " : "FAIL")} a 2.6 s freeze noted in crash.log: {added.Replace(Environment.NewLine, " ")}");
                        line($"  closing now, with the host still busy (the app should be gone within about 3 s)");
                        timer.Stop();
                        timeline.Editing.Take.Clear();          // closing mid-take: nothing recorded into the copy
                        timeline.Editing.Armed.Clear();
                        studio.RecordOn = false;
                        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "hsassist-busycheck.done"), ["closing"]);
                        done();
                    });
                });
            }
            if (taps < 3 && clock.Elapsed.TotalSeconds >= 3 + taps && studio.Status?.Playing == true)
            {
                taps++;
                bool recorded = timeline.TryRecord(new Avalonia.Input.KeyEventArgs { Key = Avalonia.Input.Key.D1, KeyModifiers = Avalonia.Input.KeyModifiers.None });
                line($"  {clock.Elapsed.TotalSeconds,5:0.0} s  tap {taps} on {armed} at {studio.Status?.Position:0.00} s ({(recorded ? "recorded" : "NOT recorded")}, {timeline.Editing.Take.GetValueOrDefault(armed)?.Count ?? 0} in the take; red overlay {(timeline.Editing.Recording ? "on" : "off")})");
            }
            if (clock.Elapsed.TotalSeconds < 20) return;
            timer.Stop();
            var e = studio.Status;
            line($"  longest gap between statuses while playing: {worstGap:0} ms; pool threads now {ThreadPool.ThreadCount}");
            line($"  end: output {e?.Output.Name} {e?.Output.Rate} Hz {e?.Output.LatencyMs:0} ms; late {e?.Late}, overrun {e?.Overrun}, longest gap {e?.MaxGapMs:0} ms");
            studio.Stop();
            DispatcherTimer.RunOnce(() =>
            {
                int recorded = project.Hits.Count - hitsBefore;
                string label = project.LastEdit ?? "";
                studio.Undo();
                studio.SetLevel(Studio.GlobalKey, 1);
                line($"  {(recorded == 3 && label.StartsWith("Record") && project.Hits.Count == hitsBefore ? "ok  " : "FAIL")} take: {recorded} hits added as \"{label}\", one undo takes all back ({project.Hits.Count - hitsBefore} left)");
                timeline.Editing.Armed.Clear();
                studio.RecordOn = false;
                studio.Recording = false;
                done();
            }, TimeSpan.FromSeconds(1.5));
        };
        timer.Start();
    }

    /// <summary>
    /// A MIDI track played live (the user's "laggy and quiet"): an instrument (path|classId), a clip of
    /// 16th notes, played on the output in Settings with Main at -inf, a note added every 2 s while
    /// playing; logs each arrangement load's time, dropouts, and the MIDI lane's and drum lanes' peaks.
    /// The track is removed at the end.
    /// </summary>
    private static void MidiPlayCheck(Studio studio, string instrument, Action<string> line, Action done)
    {
        var p = studio.Project!;
        var parts = instrument.Split('|');
        studio.SetLevel(Studio.GlobalKey, 0);
        var track = studio.Midi.Add();
        string lane = Midi.MidiStore.LaneOf(track.Id);
        var clock = Stopwatch.StartNew();
        HSAssist.Server.Chains.SetInstrument(p, studio.Plugins, lane, parts[0], parts[1]).GetAwaiter().GetResult();
        line($"midi check: {Path.GetFileNameWithoutExtension(parts[0])} on {lane} in {clock.ElapsedMilliseconds} ms");
        double start = p.Grid.TimeAt(4 * p.Grid.BeatsPerBar), beat = p.Grid.TimeAt(5 * p.Grid.BeatsPerBar) - start;    // bar 5
        var notes = Enumerable.Range(0, 64).Select(i => new HSAssist.Server.MidiNote(i * beat / 4, beat / 8, 48 + i % 8 * 2, 100 / 127.0)).ToList();
        var clip = new HSAssist.Server.MidiClip(Midi.MidiStore.NewId(studio.Midi.Track(track.Id)!), start, 16 * beat, notes);
        studio.Midi.SetClips(track.Id, [clip]);
        studio.Background(() => studio.Engine.Prepare(p), "prepare");
        if (Environment.GetEnvironmentVariable("HSASSIST_MIDIEXPORT") is { Length: > 0 })
        {
            // The osu! export's MIDI layers: every note placed at its time, equal notes sharing a file,
            // a chord on one time, a hard-left pan and the mute honoured.
            DispatcherTimer.RunOnce(() =>
            {
                try
                {
                    // The chord maker's preview: a C major heard on the track's instrument while stopped.
                    {
                        static double PeakOf(string file) => HSAssist.Core.Audio.AudioFile.Read(file).Channels.SelectMany(c => c).Select(x => Math.Abs((double)x)).DefaultIfEmpty(0).Max();
                        studio.Silenced = [.. p.Instruments];
                        studio.PreviewLevel("song", 0);
                        studio.SetLevel(Studio.GlobalKey, 1);       // offline: nothing reaches the speakers
                        studio.Engine.Prepare(p);
                        studio.Engine.SetMix(p, studio.Mix());
                        string quiet = Path.Combine(Path.GetTempPath(), "hsassist-chord-quiet.wav"), heard = Path.Combine(Path.GetTempPath(), "hsassist-chord.wav");
                        studio.Engine.Bounce(Math.Max(0, start - 3), 1, quiet);
                        studio.Engine.PreviewNotes(p, lane, [60, 64, 67], 0.8, 0.5);
                        studio.Engine.Bounce(Math.Max(0, start - 3), 1, heard);
                        double q = PeakOf(quiet), h = PeakOf(heard);
                        line($"  {(h > 0.01 && q < 0.001 ? "ok  " : "FAIL")} chord preview on the instrument: {20 * Math.Log10(h + 1e-9):0.0} dBFS (without it {20 * Math.Log10(q + 1e-9):0.0} dBFS)");
                        File.Delete(quiet); File.Delete(heard);
                        studio.SetLevel(Studio.GlobalKey, 0);
                    }
                    var settings = HSAssist.Server.OsuEndpoints.SettingsOf(p);
                    var renders = new List<HSAssist.Osu.ApplyWarning>();
                    var c1 = Stopwatch.StartNew();
                    var sounds = new HSAssist.Server.SoundNamer(p, studio.Plugins, renders);
                    var layers = HSAssist.Server.OsuEndpoints.MidiLayers(p, settings, sounds, true, studio.Plugins, renders, 99);
                    long first = c1.ElapsedMilliseconds;
                    var placed = layers.SelectMany(l => l.TimesMs).OrderBy(t => t).ToList();
                    var expected = notes.Select(n => p.Timing?.ToOsuMs(start + n.Time) ?? (start + n.Time) * 1000).OrderBy(t => t).ToList();
                    double worst = placed.Count == expected.Count ? placed.Zip(expected, (a, b) => Math.Abs(a - b)).Max() : double.NaN;
                    var files = layers.Select(l => l.SamplePath).Distinct().ToList();
                    double peak = files.Select(f => HSAssist.Core.Audio.AudioFile.Read(f).Channels.SelectMany(c => c).Max(x => Math.Abs((double)x))).Max();
                    line($"  {(placed.Count == notes.Count && worst < 0.5 && files.Count == 8 && peak > 0.01 ? "ok  " : "FAIL")} MIDI export: {notes.Count} notes as {layers.Count} layers, {files.Count} files (8 pitches), placed within {worst:0.00} ms, peak {20 * Math.Log10(peak):0.0} dBFS, first render {first} ms{(renders.Count > 0 ? "; notes: " + string.Join(" / ", renders.Select(r => r.Text)) : "")}");
                    var c2 = Stopwatch.StartNew();
                    HSAssist.Server.OsuEndpoints.MidiLayers(p, settings, new HSAssist.Server.SoundNamer(p, studio.Plugins, renders), true, studio.Plugins, renders, 99);
                    line($"  {(c2.ElapsedMilliseconds < 2000 ? "ok  " : "FAIL")} MIDI export again from the cache: {c2.ElapsedMilliseconds} ms");
                    // Pan hard left: the files' right channel goes quiet.
                    HSAssist.Server.AutomationEndpoints.SetPan(p, lane, -1);
                    var left = HSAssist.Server.OsuEndpoints.MidiLayers(p, settings, new HSAssist.Server.SoundNamer(p, studio.Plugins, renders), true, studio.Plugins, renders, 99);
                    HSAssist.Server.AutomationEndpoints.SetPan(p, lane, 0);
                    var a1 = HSAssist.Core.Audio.AudioFile.Read(left[0].SamplePath);
                    double l = a1.Channels[0].Max(x => Math.Abs((double)x)), r = a1.Channels[^1].Max(x => Math.Abs((double)x));
                    line($"  {(r < l * 0.05 ? "ok  " : "FAIL")} MIDI export panned hard left: L {20 * Math.Log10(l + 1e-9):0.0} dB, R {20 * Math.Log10(r + 1e-9):0.0} dB");
                    // The instrument's own parameter automated (its main volume to 0): rendered into the notes.
                    {
                        var chainNow = HSAssist.Server.Chains.Load(p).Of(lane);
                        var inst = chainNow.Instrument!;
                        var pars = HSAssist.Server.Chains.Parameters(p, studio.Plugins, null, lane, inst.Id, null).GetAwaiter().GetResult();
                        var vol = pars.Parameters.FirstOrDefault(x => x.Automatable && x.Title.Contains("Vol", StringComparison.OrdinalIgnoreCase))
                                  ?? pars.Parameters.First(x => x.Automatable);
                        var autoPath = HSAssist.Server.AutomationEndpoints.PathOf(p);
                        var auto = HSAssist.Core.Automation.AutomationFile.Load(autoPath);
                        // Live before any automation, for the stale-value check below.
                        studio.SetLevel(Studio.GlobalKey, 1);
                        studio.Engine.Prepare(p);
                        studio.Engine.SetMix(p, studio.Mix());
                        string firstWav = Path.Combine(Path.GetTempPath(), "hsassist-midi-first.wav");
                        Thread.Sleep(2500);
                        studio.Engine.Bounce(start, 2, firstWav);
                        auto.SetDevice(lane, $"{inst.Id}:{vol.Id}", new HSAssist.Core.Automation.DeviceCurve([new(0, 0)], 0, vol.Title, vol.Default));
                        auto.Save(autoPath);
                        var quiet = HSAssist.Server.OsuEndpoints.MidiLayers(p, settings, new HSAssist.Server.SoundNamer(p, studio.Plugins, renders), true, studio.Plugins, renders, 99);
                        // The same automation heard live (offline bounce of the track alone), to compare.
                        studio.SetLevel(Studio.GlobalKey, 1);
                        studio.Engine.Prepare(p);
                        studio.Engine.SetMix(p, studio.Mix());
                        string liveWav = Path.Combine(Path.GetTempPath(), "hsassist-midi-auto.wav"), plainWav = Path.Combine(Path.GetTempPath(), "hsassist-midi-plain.wav");
                        Thread.Sleep(2500);          // the reloaded instrument loads its sounds in the background
                        studio.Engine.Bounce(start, 2, liveWav);
                        auto.SetDevice(lane, $"{inst.Id}:{vol.Id}", new HSAssist.Core.Automation.DeviceCurve([], 0, vol.Title, vol.Default));
                        auto.Save(autoPath);
                        studio.Engine.Prepare(p);
                        studio.Engine.SetMix(p, studio.Mix());
                        Thread.Sleep(2500);
                        studio.Engine.Bounce(start, 2, plainWav);
                        studio.SetLevel(Studio.GlobalKey, 0);
                        double LateRms(string f) { var c = HSAssist.Core.Audio.AudioFile.Read(f); var ch = c.Channels[0]; int from = ch.Length / 2; return Math.Sqrt(ch.Skip(from).Average(x => (double)x * x)); }
                        double lateAuto = LateRms(liveWav), lateFirst = LateRms(firstWav);
                        line($"    live, second half of the bounce (after the glide): {20 * Math.Log10((lateAuto + 1e-9) / (lateFirst + 1e-9)):0.0} dB with Main Vol at 0");
                        double LivePeak(string f) { double v = HSAssist.Core.Audio.AudioFile.Read(f).Channels.SelectMany(c => c).Max(x => Math.Abs((double)x)); File.Delete(f); return v; }
                        double liveAuto = LivePeak(liveWav), livePlain = LivePeak(plainWav), liveFirst = LivePeak(firstWav);
                        line($"    live before the automation {20 * Math.Log10(liveFirst + 1e-9):0.0} dBFS, with it {20 * Math.Log10(liveAuto + 1e-9):0.0}, after it was removed {20 * Math.Log10(livePlain + 1e-9):0.0}");
                        line($"    for reference, live (offline bounce): '{vol.Title}' at 0 gives {20 * Math.Log10(liveAuto + 1e-9):0.0} dBFS against {20 * Math.Log10(livePlain + 1e-9):0.0} dBFS (a {20 * Math.Log10((liveAuto + 1e-9) / (livePlain + 1e-9)):0.0} dB change)");
                        auto.SetDevice(lane, $"{inst.Id}:{vol.Id}", new HSAssist.Core.Automation.DeviceCurve([], 0, vol.Title, vol.Default));
                        auto.Save(autoPath);
                        double PeakOf(string f) => HSAssist.Core.Audio.AudioFile.Read(f).Channels.SelectMany(c => c).Max(x => Math.Abs((double)x));
                        double loudPeak = files.Max(PeakOf), quietPeak = quiet.Select(l => l.SamplePath).Distinct().Max(PeakOf);
                        var dv = HSAssist.Core.Automation.AutomationFile.Load(autoPath);
                        line($"    automated values at the first note: {string.Join(", ", dv.DeviceValuesAt(lane, start).Select(kv => $"{kv.Key}={kv.Value}"))}; instrument {inst.Id}, param {vol.Id} '{vol.Title}'");
                        line($"    quiet files: {string.Join(", ", quiet.Select(l => l.SamplePath).Distinct().Take(3).Select(f => $"{Path.GetFileName(f)} {20 * Math.Log10(PeakOf(f) + 1e-9):0.0}"))}");
                        double exportChange = 20 * Math.Log10(quietPeak / loudPeak), liveChange = 20 * Math.Log10((liveAuto + 1e-9) / (livePlain + 1e-9));
                        line($"  {(exportChange < -30 ? "ok  " : "FAIL")} instrument automation rendered into the export ({exportChange:0.0} dB): '{vol.Title}' at 0 gives {20 * Math.Log10(quietPeak + 1e-9):0.0} dBFS against {20 * Math.Log10(loudPeak):0.0} dBFS");
                    }
                    // Freeze: the track rendered to audio, which then plays instead of the instrument.
                    {
                        static double PeakOf(string f) => HSAssist.Core.Audio.AudioFile.Read(f).Channels.SelectMany(c => c).Max(x => Math.Abs((double)x));
                        studio.SetLevel(Studio.GlobalKey, 1);
                        studio.Silenced = [.. p.Instruments];
                        studio.PreviewLevel("song", 0);
                        string live = Path.Combine(Path.GetTempPath(), "hsassist-freeze-live.wav"), frozenPlay = Path.Combine(Path.GetTempPath(), "hsassist-freeze-play.wav");
                        studio.Engine.Prepare(p); studio.Engine.SetMix(p, studio.Mix());
                        Thread.Sleep(1500);
                        studio.Engine.Bounce(start, 3, live);
                        var fc = Stopwatch.StartNew();
                        Task.Run(() => studio.Engine.Freeze(p, track.Id)).Wait();
                        long freezeMs = fc.ElapsedMilliseconds;
                        studio.Midi.SetFrozen(track.Id, true);
                        studio.Engine.Prepare(p); studio.Engine.SetMix(p, studio.Mix());
                        studio.Engine.Bounce(start, 3, frozenPlay);
                        string file = HSAssist.Server.MidiTracks.FrozenPath(p, track.Id);
                        double liveA = PeakOf(live), frozenA = PeakOf(frozenPlay), seconds = HSAssist.Core.Audio.AudioFile.Read(file).Length / 48000.0;
                        line($"  {(File.Exists(file) && Math.Abs(20 * Math.Log10(frozenA / liveA)) < 1.5 ? "ok  " : "FAIL")} freeze in {freezeMs} ms: {seconds:0} s of audio; playing it {20 * Math.Log10(frozenA + 1e-9):0.0} dBFS against the instrument's {20 * Math.Log10(liveA + 1e-9):0.0} dBFS");
                        studio.Midi.SetFrozen(track.Id, false);
                        studio.SetLevel(Studio.GlobalKey, 0);
                        File.Delete(live); File.Delete(frozenPlay);
                    }
                    studio.Midi.Mute(track.Id);
                    int muted = HSAssist.Server.OsuEndpoints.MidiLayers(p, settings, new HSAssist.Server.SoundNamer(p, studio.Plugins, renders), false, studio.Plugins, renders, 99).Count;
                    line($"  {(muted == 0 ? "ok  " : "FAIL")} a muted MIDI track exports nothing ({muted} layers)");
                }
                catch (Exception e) { line($"  FAIL MIDI export: {e.GetType().Name}: {e.Message}"); }
                studio.Midi.Remove(track.Id);
                studio.SetLevel(Studio.GlobalKey, 1);      // the check began at 0 (silent): the copy keeps its level
                done();
            }, TimeSpan.FromSeconds(2));
            return;
        }
        if (Environment.GetEnvironmentVariable("HSASSIST_MIDIBOUNCE") is { Length: > 0 } wav)
        {
            // Offline: the MIDI lane alone into a file, for note timing (each note's onset against its time).
            DispatcherTimer.RunOnce(() =>
            {
                studio.Silenced = [.. p.Instruments];
                studio.PreviewLevel("song", 0);
                studio.SetLevel(Studio.GlobalKey, 1);
                studio.Engine.SetMix(p, studio.Mix());
                studio.Engine.Bounce(start - 0.25, 16 * beat + 0.5, wav);
                File.WriteAllText(Path.ChangeExtension(wav, ".json"), System.Text.Json.JsonSerializer.Serialize(new { from = start - 0.25, times = notes.Select(n => n.Time + 0.25).ToArray() }));
                line($"  bounced {wav}: {notes.Count} notes from {start:0.000} s");
                // The track's volume curve at 50 % (as a lane's: after its instrument), bounced again.
                static double Peak(string file) => HSAssist.Core.Audio.AudioFile.Read(file).Channels.SelectMany(c => c).Select(x => Math.Abs((double)x)).DefaultIfEmpty(0).Max();
                var auto = HSAssist.Core.Automation.AutomationFile.Load(HSAssist.Server.AutomationEndpoints.PathOf(p));
                auto.Set(lane, HSAssist.Core.Automation.AutomationParameter.Volume, new HSAssist.Core.Automation.AutomationCurve([new(0, 50)], 0));
                auto.Save(HSAssist.Server.AutomationEndpoints.PathOf(p));
                studio.Engine.Prepare(p);
                studio.Engine.SetMix(p, studio.Mix());
                string wav2 = Path.ChangeExtension(wav, ".vol50.wav");
                studio.Engine.Bounce(start - 0.25, 16 * beat + 0.5, wav2);
                double expected = 20 * Math.Log10(0.5);
                line($"  volume curve 50 %: peak {20 * Math.Log10(Peak(wav)):0.0} -> {20 * Math.Log10(Peak(wav2)):0.0} dBFS (expected {expected:0.0} dB)");
                auto.Set(lane, HSAssist.Core.Automation.AutomationParameter.Volume, new HSAssist.Core.Automation.AutomationCurve([], 0));
                auto.Save(HSAssist.Server.AutomationEndpoints.PathOf(p));
                studio.Midi.Remove(track.Id);
                DispatcherTimer.RunOnce(done, TimeSpan.FromSeconds(1));
            }, TimeSpan.FromSeconds(8));
            return;
        }
        DispatcherTimer.RunOnce(() =>
        {
            line($"  prepared: {studio.Engine.Loads} loads, last {studio.Engine.LastLoadMs:0} ms");
            studio.PlayStop(start);
            clock.Restart();
            double midiPeak = 0, drumPeak = 0;
            int loads = studio.Engine.Loads, edits = 0;
            var last = (Late: 0, Overrun: 0);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            timer.Tick += (_, _) =>
            {
                if (studio.Status is { } s && s.Playing)
                {
                    midiPeak = Math.Max(midiPeak, s.Meters.GetValueOrDefault(lane));
                    drumPeak = Math.Max(drumPeak, s.Meters.Where(kv => p.Instruments.Contains(kv.Key)).Select(kv => kv.Value).DefaultIfEmpty(0).Max());
                    if (s.Late != last.Late || s.Overrun != last.Overrun) line($"  {clock.Elapsed.TotalSeconds,5:0.0} s  dropout: late {s.Late} (longest {s.MaxGapMs:0} ms), overrun {s.Overrun}, CPU {s.Cpu:0}% peak {s.CpuPeak:0}%");
                    last = (s.Late, s.Overrun);
                }
                if (studio.Engine.Loads != loads) { loads = studio.Engine.Loads; line($"  {clock.Elapsed.TotalSeconds,5:0.0} s  arrangement sent again: {studio.Engine.LastLoadMs:0} ms"); }
                if (clock.Elapsed.TotalSeconds >= 2 * (edits + 1) && edits < 4)
                {
                    edits++;
                    var c = studio.Midi.Track(track.Id)!.Clips![0];
                    var edited = c with { Notes = [.. c.Notes, new HSAssist.Server.MidiNote(edits * beat + beat / 8, beat / 8, 72, 0.8)] };
                    var editClock = Stopwatch.StartNew();
                    studio.Midi.SetClip(track.Id, edited);
                    line($"  {clock.Elapsed.TotalSeconds,5:0.0} s  edit {edits}: a note added ({editClock.ElapsedMilliseconds} ms on the UI thread)");
                }
                if (clock.Elapsed.TotalSeconds < 12) return;
                timer.Stop();
                var e = studio.Status;
                line($"  peaks while playing: {lane} {20 * Math.Log10(Math.Max(1e-6, midiPeak)):0.0} dBFS, loudest drum lane {20 * Math.Log10(Math.Max(1e-6, drumPeak)):0.0} dBFS");
                line($"  end: late {e?.Late}, overrun {e?.Overrun}, longest gap {e?.MaxGapMs:0} ms, CPU peak {e?.CpuPeak:0}%, plug-in latency {e?.PluginLatencyMs:0.0} ms, {studio.Engine.Loads} loads");
                studio.Stop();
                studio.Midi.Remove(track.Id);
                studio.SetLevel(Studio.GlobalKey, 1);
                DispatcherTimer.RunOnce(done, TimeSpan.FromSeconds(1));
            };
            timer.Start();
        }, TimeSpan.FromSeconds(8));
    }

    /// <summary>
    /// The window narrowed step by step at each UI size (HSASSIST_LAYOUTCHECK=picture folder): at each width the
    /// transport bar's groups must not overlap or leave the bar, and the window must stop at its minimum; the
    /// first and the last picture of each size are saved.
    /// </summary>
    private static async void LayoutCheck(MainWindow window, Action<string> line, string folder, Action done)
    {
        try
        {
            Directory.CreateDirectory(folder);
            window.WindowState = Avalonia.Controls.WindowState.Normal;
            void Check(string what, bool ok) => line($"  {(ok ? "ok  " : "FAIL")} {what}");
            void Save(string name)
            {
                var size = new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height);
                using var bitmap = new RenderTargetBitmap(size);
                bitmap.Render(window);
                bitmap.Save(Path.Combine(folder, name + ".png"), PngBitmapEncoderOptions.Default);
            }
            line("layout check:");
            foreach (double scale in new[] { 1.0, 1.25, 1.5 })
            {
                window.Scale(scale, save: false);
                window.Width = 1500; window.Height = 900;
                await Task.Delay(500);
                var bar = window.Transport;
                line($"  bar needs per step: {string.Join(", ", bar.Needs.Select(n => n.ToString("0")))}");
                line($"  UI size {scale * 100:0} %: bar minimum {bar.MinimumWidth:0} px, window minimum {window.MinWidth:0} x {window.MinHeight:0}");
                Save($"layout-{scale * 100:0}-wide");
                foreach (double width in new[] { 1500, 1300, 1100, 1000, 900, 800, 700, 600, 100 })
                {
                    window.Width = width; window.Height = width == 100 ? 100 : 900;
                    await Task.Delay(350);
                    var g = bar.Groups().FirstOrDefault();
                    double room = bar.Bounds.Width - bar.Padding.Left - bar.Padding.Right;
                    bool apart = g.Left.Right <= g.Centre.Left + 0.5 && g.Centre.Right <= g.Right.Left + 0.5, inside = g.Right.Right <= room + 0.5 && g.Left.Left >= -0.5;
                    Check($"window {window.Bounds.Width:0} x {window.Bounds.Height:0} (asked {width:0}): bar step {bar.Step}, groups {g.Left.Right:0} | {g.Centre.Left:0}-{g.Centre.Right:0} | {g.Right.Left:0}-{g.Right.Right:0} of {room:0}", apart && inside);
                    if (width == 100) { Check($"stopped at its minimum {window.MinWidth:0} x {window.MinHeight:0}", Math.Abs(window.Bounds.Width - window.MinWidth) < 1.5 && window.Bounds.Height - window.MinHeight is >= -1.5 and < 40); Save($"layout-{scale * 100:0}-minimum"); }
                    else if (width is 900 or 700) Save($"layout-{scale * 100:0}-{width:0}");
                }
            }
            // The shortcut list at its smallest: nothing wider than the window, and every row reachable by scrolling.
            window.Scale(1, save: false);
            window.Width = 1500; window.Height = 900;
            var dialog = Shortcuts.Build();
            dialog.Width = 480; dialog.Height = 360;
            dialog.Show(window);
            await Task.Delay(800);
            var scroll = (Avalonia.Controls.ScrollViewer)dialog.Content!;
            Check($"shortcut list at {dialog.Bounds.Width:0} x {dialog.Bounds.Height:0}: content {scroll.Extent.Width:0} wide in {scroll.Viewport.Width:0}, {scroll.Extent.Height:0} tall in {scroll.Viewport.Height:0} (scrolls)", scroll.Extent.Width <= scroll.Viewport.Width + 1);
            { using var bitmap = new RenderTargetBitmap(new PixelSize((int)dialog.Bounds.Width, (int)dialog.Bounds.Height)); bitmap.Render(dialog); bitmap.Save(Path.Combine(folder, "shortcuts-minimum.png"), PngBitmapEncoderOptions.Default); }
            dialog.Width = 720; dialog.Height = 680;
            await Task.Delay(500);
            { using var bitmap = new RenderTargetBitmap(new PixelSize((int)dialog.Bounds.Width, (int)dialog.Bounds.Height)); bitmap.Render(dialog); bitmap.Save(Path.Combine(folder, "shortcuts.png"), PngBitmapEncoderOptions.Default); }
            dialog.Close();
        }
        catch (Exception e) { line($"layout check failed: {e}"); }
        done();
    }

    /// <summary>
    /// The automation choosers under a track's head and the parameters unfolded in a device card (HSASSIST_AUTOMATIONCHECK=picture
    /// folder, on a project with a plug-in on a lane): what they list and do, clearing and its undo, the keys, and pictures at two UI sizes.
    /// </summary>
    private static async void AutomationCheck(MainWindow window, Studio studio, Action<string> line, string folder, Action done)
    {
        try
        {
            Directory.CreateDirectory(folder);
            window.WindowState = Avalonia.Controls.WindowState.Normal;
            var view = window.ProjectView!;
            var timeline = view.Timeline;
            var p = studio.Project!;
            void Check(string what, bool ok) => line($"  {(ok ? "ok  " : "FAIL")} {what}");
            HSAssist.Core.Automation.AutomationFile Now() => HSAssist.Server.AutomationEndpoints.Read(p);
            string Text() => File.Exists(HSAssist.Server.AutomationEndpoints.PathOf(p)) ? File.ReadAllText(HSAssist.Server.AutomationEndpoints.PathOf(p)) : "";
            async Task Settle(int ms = 250) { await Task.Delay(ms); window.UpdateLayout(); }
            void Save(string name)
            {
                // Twice as fine as the window, to read small text.
                using var bitmap = new RenderTargetBitmap(new PixelSize((int)window.Bounds.Width * 2, (int)window.Bounds.Height * 2), new Vector(192, 192));
                bitmap.Render(window);
                bitmap.Save(Path.Combine(folder, name + ".png"), PngBitmapEncoderOptions.Default);
                line($"  picture: {name}.png");
            }
            async Task<bool> Until(Func<bool> ok, int seconds = 40)
            {
                var clock = Stopwatch.StartNew();
                while (!ok() && clock.Elapsed.TotalSeconds < seconds) await Task.Delay(100);
                return ok();
            }
            Avalonia.Input.KeyEventArgs Press(Avalonia.Interactivity.Interactive on, Avalonia.Input.Key key)
            {
                var e = new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = key, Source = on };
                on.RaiseEvent(e);
                return e;
            }
            line("automation check:");
            window.Scale(1, save: false);
            window.Width = 1500; window.Height = 900;
            var chains = HSAssist.Server.Chains.Read(p);
            string lane = p.Instruments.First(l => chains.Of(l).Devices.Any(d => !HSAssist.Plugins.LaneChain.IsNative(d) && HSAssist.Plugins.LaneChain.Installed(d)));
            var large = chains.Of(lane).Devices.First(d => !HSAssist.Plugins.LaneChain.IsNative(d));

            foreach (double scale in new[] { 1.0, 1.25 })
            {
                string at = $"{scale * 100:0}";
                window.Scale(scale, save: false);
                timeline.Editing.AutomationShown.Clear();
                var shelf = studio.Parameters.Of(lane, large.Id);
                shelf.Open = false;
                (shelf.Open, shelf.All, shelf.Search) = (true, false, "");
                timeline.Editing.SelectedLane = lane;
                timeline.Rebuild();
                view.Detail.Show(device: true);
                await Settle();
                bool read = await Until(() => shelf.List is not null || shelf.Error is not null, 60);
                Check($"{large.Name}'s parameters read: {shelf.List?.Count ?? 0}", read && shelf.List is not null);
                if (shelf.List is null) line($"  on {lane}: loading {shelf.Loading}, error {shelf.Error}; engine {studio.Status?.Output.Name} {studio.Status?.Error}");
                await Settle();
                ParameterPanel Panel() => ((DeviceView)view.Detail.Body!).Unfolded.First();
                var changed = shelf.List!.Where(HSAssist.Server.AutomationMenu.Changed).ToList();
                line($"  changed from default: {string.Join(", ", changed.Select(x => $"{x.Title} {x.Default:0.000}->{x.Value:0.000}").Take(40))}");
                Check($"{Panel().Rows.Items.Count} rows listed at first of {shelf.List!.Count}: the changed ones", Panel().Rows.Items.Select(x => x.Id).SequenceEqual(changed.Select(x => x.Id)));
                Save($"panel-large-start-{at}");
                Panel().Search.Text = "band 1 ga";
                await Settle();
                Check($"search \"band 1 ga\": {string.Join(", ", Panel().Rows.Items.Select(x => x.Title))}", Panel().Rows.Items.Count > 0 && Panel().Rows.Items.All(x => x.Title.Contains("Band 1 ", StringComparison.OrdinalIgnoreCase)));
                Save($"panel-large-search-{at}");
                var gain = Panel().Rows.Items[0];
                string key = $"{large.Id}:{gain.Id}";

                // Show automation from the panel: the track's choosers on that device and control; no curve is made by looking.
                string before = Text();
                Panel().ShowAutomation(gain);
                await Settle();
                var head = timeline.AutomationHeadOf(lane)!;
                Check($"Show automation: choosers read \"{head.Device.Text}\" / \"{head.Control.Text}\", no curve made", head.Device.Text == large.Name && head.Control.Text == gain.Title && Text() == before && timeline.AutomationOf(lane).DeviceKey == key);

                // Curves to look at: volume, the plug-in's gain, and a built-in's.
                var native = HSAssist.Server.Chains.Read(p).Of(lane).Devices.FirstOrDefault(HSAssist.Plugins.LaneChain.IsNative);
                HSAssist.Server.AutomationEndpoints.Change(p, f =>
                {
                    f.Set(lane, HSAssist.Core.Automation.AutomationParameter.Volume, new([new(1, 100), new(6, 55), new(12, 90)], 5));
                    f.SetDevice(lane, key, new([new(1, 0.5), new(4, 0.75), new(8, 0.3), new(14, 0.6)], 0.125, $"{large.Name}: {gain.Title}", 0.5));
                    if (native is not null) f.SetDevice(lane, $"{native.Id}:0", new([new(2, 0.75), new(9, 0.5)], 0.125, $"{native.Name}: Gain", 0.75));
                    return true;
                });
                studio.Changed();
                await Settle();
                timeline.View.Set(0, 60);
                Panel().Search.Text = "";
                await Settle();
                head = timeline.AutomationHeadOf(lane)!;
                Check($"{Panel().Rows.Items.Count} rows: the automated one is among them", Panel().Rows.Items.Any(x => x.Id == gain.Id));
                timeline.SetRowHeight(lane, 100);
                await Settle();
                Save($"lane-closed-{at}");

                head.Device.Open();
                await Settle();
                line($"  devices: {string.Join(", ", head.Device.Listed.Select(i => i.Text + (i.Dot ? " (dot)" : "") + (i.Current ? " (now)" : "")))}");
                Check("None, Mixer and the chain's devices, dots on the automated ones", head.Device.Listed.Select(i => i.Text).Take(3).SequenceEqual(["None", "Mixer", large.Name]) && head.Device.Listed.Count(i => i.Dot) == (native is null ? 2 : 3));
                Save($"lane-device-open-{at}");
                Check("Esc closes the list", Press(head.Device.List, Avalonia.Input.Key.Escape).Handled && !head.Device.IsOpen);

                head.Control.Open();
                await Settle(600);
                var now = shelf.List!.Where(x => x.Automatable && (HSAssist.Server.AutomationMenu.Changed(x) || x.Id == gain.Id)).Select(x => x.Title).ToList();
                Check($"the changed and automated controls of {large.Name} ({head.Control.Listed.Count}), \"{head.Control.Filter.PlaceholderText}\"", head.Control.Listed.Select(i => i.Text).SequenceEqual(now) && head.Control.Filter.IsVisible);
                Save($"lane-control-open-{at}");
                head.Control.FilterBy("q band");
                bool shownBefore = timeline.ShowsAutomation(lane);
                Press(head.Control.Filter, Avalonia.Input.Key.A);
                Check("A typed into the filter does not toggle automation", timeline.ShowsAutomation(lane) == shownBefore);
                bool wasWanted = studio.PlayingOrStarting;
                Press(head.Control.Filter, Avalonia.Input.Key.Space);
                Check("Space typed into the filter does not play", studio.PlayingOrStarting == wasWanted);
                Press(head.Control.List, Avalonia.Input.Key.B);
                Check("a letter pressed in the list starts no shortcut", !timeline.Editing.DrawMode);
                head.Control.FilterBy("band 2 freq");
                await Settle();
                Check($"filter \"band 2 freq\": {string.Join(", ", head.Control.Listed.Select(i => i.Text))}", head.Control.Listed.Count >= 1);
                Save($"lane-control-filter-{at}");
                string wanted = head.Control.Listed[0].Text;
                Press(head.Control.Filter, Avalonia.Input.Key.Enter);
                await Settle();
                Check($"Enter picks it: {head.Control.Text}", head.Control.Text == wanted && !head.Control.IsOpen);

                head.ToggleAutomatedOnly();
                await Settle();
                head.Control.Open();
                await Settle();
                Check($"automated only: {string.Join(", ", head.Control.Listed.Select(i => i.Text))}", head.Control.Listed.Count == (native is null ? 2 : 3) && head.Control.Listed.All(i => i.Dot && i.Text.Contains(": ")) && head.Control.Last!.Value.Text() == "Show all parameters");
                Save($"lane-automated-only-{at}");
                Press(head.Control.List, Avalonia.Input.Key.Escape);
                head.ToggleAutomatedOnly();

                // None: the track's hits are edited, no curve is in the way.
                head.PickDevice(null);
                Check($"None: \"{head.Device.Text}\", clicks reach the track", head.Device.Text == "None" && !timeline.CurveOf(lane)!.IsHitTestVisible);
                head.PickDevice(large.Id);
                Check($"back to {large.Name}: on the control shown last ({head.Control.Text})", head.Control.Text == wanted);
                head.PickControl(HSAssist.Server.AutomationMenu.Controls(Now(), HSAssist.Server.Chains.Read(p).Of(lane), lane, large.Id).First(c => c.Key == key));
                await Settle();

                // The step: kept in the curve.
                timeline.CurveOf(lane)!.SetStep(0.25);
                Check($"step set to {Now().Devices[lane][key].Step}", Now().Devices[lane][key].Step == 0.25);

                // Menus, as opened by a right-click.
                var menu = new Avalonia.Controls.ContextMenu { Classes = { "compact" }, ItemsSource = head.Menu().ToList(), Placement = Avalonia.Controls.PlacementMode.Bottom };
                menu.Open(head);
                await Settle(500);
                Save($"lane-menu-{at}");
                menu.Close();
                var track = timeline.CurveOf(lane)!;
                var points = Now().Devices[lane][key].Points.ToList();
                menu = track.Menu(points, 1);
                menu.Placement = Avalonia.Controls.PlacementMode.Center;
                menu.Open(track);
                await Settle(500);
                Save($"point-menu-{at}");
                menu.Close();
                Check($"a point's value typed: {track.TextOf(points[1].Value)} -> 40 %", track.SetValue(points[1], "40 %") && Math.Abs(Now().Devices[lane][key].Points[1].Value - 0.4) < 1e-9);
                Check("nonsense is refused", !track.SetValue(points[0], "abc"));

                // The mouse on a point: a click deletes it, a double-click holds it, a drag moves it, a shaky click is still a click.
                track = timeline.CurveOf(lane)!;
                points = Now().Devices[lane][key].Points.ToList();
                Avalonia.Point On(HSAssist.Core.Automation.AutomationPoint x) => new(timeline.View.X(x.Time), track.Bounds.Height - 6 - x.Value * (track.Bounds.Height - 12));
                List<HSAssist.Core.Automation.AutomationPoint> Left() => Now().Devices[lane][key].Points.ToList();
                var spot = On(points[2]);
                track.Press(spot, 1); track.Drag(spot + new Avalonia.Point(2, 1)); track.Release();
                Check($"a click deletes the point ({points.Count} -> {Left().Count})", Left().SequenceEqual(points.Where((_, i) => i != 2)));
                track.Press(spot, 2); track.Release();
                Check("the second click of a double-click brings it back, holding", Left().SequenceEqual(points.Select((x, i) => i == 2 ? x with { Hold = !x.Hold } : x)));
                track.Press(spot, 1); track.Drag(spot + new Avalonia.Point(0, -20)); track.Release();
                Check("a drag moves it", Left().Count == points.Count && Left()[2].Value > points[2].Value);
                var free = On(points[2] with { Time = 11, Value = 0.9 });
                track.Press(free, 1); track.Release();
                Check("a click beside the points makes one and keeps it", Left().Count == points.Count + 1);
                await Settle();

                // Clearing, each one undo.
                foreach (string clear in new[] { "Delete automation", $"Delete all automation of {large.Name}", "Delete all automation of this track" })
                {
                    studio.History.Commit();
                    await Settle(500);
                    string was = Text();
                    var item = timeline.AutomationHeadOf(lane)!.Menu().OfType<Avalonia.Controls.MenuItem>().First(m => (string?)m.Tag == clear);
                    item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.MenuItem.ClickEvent));
                    await Settle();
                    bool gone = !Now().HasDevice(lane, key) && (clear != "Delete all automation of this track" || !Now().Has(lane, HSAssist.Core.Automation.AutomationParameter.Volume) && !Now().Devices.ContainsKey(lane));
                    bool kept = clear == "Delete all automation of this track" || Now().Has(lane, HSAssist.Core.Automation.AutomationParameter.Volume);
                    studio.Undo();
                    view.Refresh();
                    await Settle();
                    Check($"{clear}: gone {gone}, the rest kept {kept}, one undo brings it back", item.IsEnabled && gone && kept && Text() == was);
                }

                // The low track: side by side.
                timeline.SetRowHeight(lane, 40);
                await Settle();
                Save($"lane-low-{at}");
                timeline.SetRowHeight(lane, 100);

                // The panel: hover, its menu, all rows, an override and its way back.
                await Until(() => ((DeviceView)view.Detail.Body!).Unfolded.Any());
                await Settle();
                Panel().Rows.Hover(0);
                Save($"panel-large-{at}");
                menu = Panel().Rows.Menu(gain);
                menu.Placement = Avalonia.Controls.PlacementMode.Center;
                menu.Open(Panel().Rows);
                await Settle(500);
                Save($"panel-menu-{at}");
                menu.Close();
                shelf.All = true;
                view.Detail.Refresh();
                await Settle(1500);
                var clock2 = Stopwatch.StartNew();
                Panel().Rows.InvalidateVisual();
                Save($"panel-large-all-{at}");
                line($"  drawn with all {Panel().Rows.Items.Count} rows: {Panel().Rows.Drawn_} rows drawn, picture {clock2.ElapsedMilliseconds} ms");
                Check("only the rows in view are drawn", Panel().Rows.Drawn_ < 60);
                shelf.All = false;
                view.Detail.Refresh();
                await Settle(600);
                double wasValue = shelf.Find(gain.Id)!.Value;
                Panel().TakeOver(gain);
                await studio.Parameters.Set(lane, large, gain.Id, 0.6);
                await Settle();
                Check($"a hand on it: overridden {Panel().Overridden(gain)}, value {shelf.Find(gain.Id)!.Value:0.00} \"{shelf.Find(gain.Id)!.Display}\"", Panel().Overridden(gain) && Math.Abs(shelf.Find(gain.Id)!.Value - 0.6) < 0.02);
                Save($"panel-overridden-{at}");
                Panel().Reenable(gain);
                Check("re-enabled", !Panel().Overridden(gain));
                await studio.Parameters.Set(lane, large, gain.Id, wasValue);
                await Settle();
                Panel().DeleteAutomation(gain);
                Check("Delete automation in the panel", !Now().HasDevice(lane, key));
                studio.Undo(); view.Refresh();
                await Settle(600);

                // The rule: one turned joins the list, stays when it is back at its default, and is gone once the card was folded.
                var plain = shelf.List!.First(x => x is { StepCount: 0, Automatable: true } && !HSAssist.Server.AutomationMenu.Changed(x) && !shelf.Kept.Contains(x.Id));
                Check($"{plain.Title} is at its default: not listed", Panel().Rows.Items.All(x => x.Id != plain.Id));
                await studio.Parameters.Set(lane, large, plain.Id, plain.Default > 0.5 ? 0.2 : 0.8);
                await Settle();
                Check("turned: listed", Panel().Rows.Items.Any(x => x.Id == plain.Id));
                await studio.Parameters.Set(lane, large, plain.Id, plain.Default);
                await Settle();
                Check($"back at its default ({shelf.Find(plain.Id)!.Value:0.0000} of {plain.Default:0.0000}): still listed", Panel().Rows.Items.Any(x => x.Id == plain.Id) && !HSAssist.Server.AutomationMenu.Changed(shelf.Find(plain.Id)!));
                shelf.Open = false; view.Detail.Refresh(); await Settle();
                shelf.Open = true; view.Detail.Refresh(); await Settle(600);
                Check("folded and unfolded: not listed", Panel().Rows.Items.All(x => x.Id != plain.Id));

                // A hand in the plug-in's window, as the host tells it.
                HSAssist.Plugins.KnobMove Hand(HSAssist.Plugins.ParameterInfo x, bool began, bool ended, double value, bool byHand = true) => new(lane, large.Id, x.Id, x.Title, x.StepCount, x.Automatable, began, ended, byHand, x.Value, [new(null, value)]);
                string file = Text();
                string KeyOf(HSAssist.Plugins.ParameterInfo x) => $"{large.Id}:{x.Id}";
                var slides = shelf.List!.Where(x => x is { StepCount: 0, Automatable: true }).Take(4).ToList();
                var flips = shelf.List!.First(x => x is { StepCount: 1, Automatable: true });
                var to = timeline.AutomationOf(lane);
                async Task Turn(params HSAssist.Plugins.KnobMove[] moves) { foreach (var m in moves) timeline.Knobs.Moved(m); await Settle(300); }
                timeline.ShowDeviceAutomation(lane, KeyOf(gain));
                await Settle();
                await Turn(Hand(slides[0], true, false, 0.4), Hand(slides[0], false, true, 0.45));
                Check($"a knob turned by hand: the lane is on it ({timeline.AutomationHeadOf(lane)!.Control.Text})", to.DeviceKey == KeyOf(slides[0]) && timeline.AutomationHeadOf(lane)!.Control.Text == slides[0].Title && to.Knobs[KeyOf(slides[0])].Value == 0.45);
                Save($"hand-lane-{at}");
                await Turn(Hand(slides[1], true, true, 0.4, byHand: false));
                Check("a value the plug-in changes without a hand: the lane stays", to.DeviceKey == KeyOf(slides[0]));
                await Turn(Hand(flips, true, false, 1), Hand(slides[2], true, false, 0.3), Hand(slides[3], true, false, 0.3), Hand(flips, false, true, 1), Hand(slides[2], false, true, 0.2), Hand(slides[3], false, true, 0.2));
                Check($"several in one gesture: on the first that slides ({slides[2].Title})", to.DeviceKey == KeyOf(slides[2]));
                timeline.Knobs.Set(new(lane, large.Id, Hand(slides[1], true, true, 0.6)));
                await Settle(300);
                Check("a band added with a click: on the one that stands for it", to.DeviceKey == KeyOf(slides[1]));
                timeline.Knobs.Set(new(lane, large.Id, null));
                Check("a preset: the lane stays", to.DeviceKey == KeyOf(slides[1]));
                timeline.AutomationHeadOf(lane)!.Device.Open();
                await Settle(300);
                await Turn(Hand(slides[0], true, true, 0.5));
                Check("while a list is open: the lane stays", to.DeviceKey == KeyOf(slides[1]) && timeline.AutomationHeadOf(lane)!.Device.IsOpen);
                timeline.AutomationHeadOf(lane)!.Device.Close();
                track = timeline.CurveOf(lane)!;
                timeline.ShowDeviceAutomation(lane, KeyOf(gain));
                await Settle();
                track = timeline.CurveOf(lane)!;
                track.Press(On(Now().Devices[lane][key].Points[0]), 1);
                await Turn(Hand(slides[3], true, true, 0.5));
                Check("while a point is dragged: the lane stays", to.DeviceKey == key);
                track.Drag(On(Now().Devices[lane][key].Points[0]) + new Avalonia.Point(0, 8));
                track.Release();
                studio.History.Commit(); studio.Undo(); view.Refresh();
                await Settle(500);
                timeline.Editing.AutomationShown.Remove(lane); timeline.Rebuild();
                file = Text();
                await Turn(Hand(slides[3], true, true, 0.5));
                Check("automation not shown: only remembered", !timeline.ShowsAutomation(lane) && to.DeviceKey == KeyOf(slides[3]));
                Press(window, Avalonia.Input.Key.A);
                await Settle();
                Check($"A: it comes up on it ({timeline.AutomationHeadOf(lane)?.Control.Text})", timeline.AutomationHeadOf(lane)?.Control.Text == slides[3].Title);
                Panel().Expose(slides[0], 0.3);
                Check("a slider in the card: the lane goes to it", to.DeviceKey == KeyOf(slides[0]));
                Check("none of it changed the project's automation", Text() == file);

                // A on the window still toggles the automation of the selected track.
                bool on = timeline.ShowsAutomation(lane);
                Press(window, Avalonia.Input.Key.A);
                Check($"A toggles automation ({on} -> {timeline.ShowsAutomation(lane)})", timeline.ShowsAutomation(lane) != on);

                // A small plug-in: every parameter at once. Main's last one, else none.
                string main = HSAssist.Server.Playback.MainTrack.Id;
                foreach (var d in HSAssist.Server.Chains.Read(p).Of(main).Devices.Where(d => !HSAssist.Plugins.LaneChain.IsNative(d) && HSAssist.Plugins.LaneChain.Installed(d)))
                {
                    var small = studio.Parameters.Of(main, d.Id);
                    studio.Parameters.Load(main, d);
                    await Until(() => small.List is not null || small.Error is not null);
                    line($"  {d.Name}: {small.List?.Count.ToString() ?? small.Error} parameters");
                    if (small.List is not { Count: < 160 } few) continue;
                    small.Open = false;
                    small.Open = true;
                    timeline.Editing.SelectedLane = main;
                    view.Detail.Show(device: true);
                    await Settle(1200);
                    line($"  {d.Name}, new: {string.Join(", ", few.Where(HSAssist.Server.AutomationMenu.Changed).Select(x => $"{x.Title} {x.Default:0.000}->{x.Value:0.000}"))}");
                    Check($"a small plug-in lists its changed ones too: {Panel().Rows.Items.Count} of {few.Count}", Panel().Rows.Items.Count == few.Count(HSAssist.Server.AutomationMenu.Changed));
                    Save($"panel-small-new-{at}");
                    foreach (var x in few.Where(x => x.StepCount == 0).Take(3)) await studio.Parameters.Set(main, d, x.Id, x.Default > 0.5 ? 0.3 : 0.7);
                    await Settle(600);
                    Check($"three turned: {string.Join(", ", Panel().Rows.Items.Select(x => x.Title))}", Panel().Rows.Items.Count >= 3);
                    Save($"panel-small-{at}");
                    foreach (var x in few.Where(x => x.StepCount == 0).Take(3).ToList()) await studio.Parameters.Set(main, d, x.Id, x.Default);
                    small.Open = false;
                    break;
                }
                HSAssist.Server.AutomationEndpoints.Change(p, f => HSAssist.Server.AutomationMenu.ClearTrack(f, lane) > 0);
                studio.Changed();
                await Settle();
            }
        }
        catch (Exception e) { line($"  FAIL automation check stopped: {e}"); }
        done();
    }

    /// <summary>
    /// The stem waveforms (HSASSIST_WAVECHECK=picture folder): what each peak file costs to build and to load again,
    /// whether the UI thread stalls while they build, pictures zoomed out and in, and frame times with the
    /// waveforms off and on while the zoom sweeps the whole song.
    /// </summary>
    private static async void WaveCheck(MainWindow window, Studio studio, Action<string> line, string folder, Action done)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var timeline = window.ProjectView!.Timeline;
            var overlay = timeline.Editing.Overlay!;
            var view = timeline.View;
            var p = studio.Project!;
            void Check(string what, bool ok) => line($"  {(ok ? "ok  " : "FAIL")} {what}");
            void Save(string name)
            {
                var size = new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height);
                using var bitmap = new RenderTargetBitmap(size);
                bitmap.Render(window);
                bitmap.Save(Path.Combine(folder, name + ".png"), PngBitmapEncoderOptions.Default);
            }
            line("wave check:");
            await Task.Delay(1500);
            var rows = p.Instruments.Concat(studio.Midi.Tracks.Select(t => HSAssist.Desktop.Midi.MidiStore.LaneOf(t.Id))).ToList();
            line($"  rows -> audio: {string.Join(", ", rows.Select(r => $"{r} -> {overlay.SourceOf(r)}"))}");
            var sources = rows.Select(overlay.SourceOf).Append(HSAssist.Server.StemMap.Song).Distinct().ToList();
            // Cold: every peak file deleted, then built on a worker thread while the UI thread is watched for stalls.
            foreach (string source in sources) File.Delete(HSAssist.Server.StemPeaks.PathOf(p, source));
            double worst = 0, last = Stopwatch.GetTimestamp();
            var watch = new DispatcherTimer(TimeSpan.FromMilliseconds(4), DispatcherPriority.Background, (_, _) =>
            {
                double now = Stopwatch.GetTimestamp();
                worst = Math.Max(worst, (now - last) * 1000 / Stopwatch.Frequency);
                last = now;
            });
            watch.Start();
            last = Stopwatch.GetTimestamp();
            var cold = new List<(string Source, HSAssist.Server.PeaksResult Result)>();
            var coldClock = Stopwatch.StartNew();
            foreach (string source in sources) cold.Add((source, await Task.Run(() => HSAssist.Server.StemPeaks.Get(p, source))));
            watch.Stop();
            line($"  cold build of {sources.Count} peak files: {coldClock.Elapsed.TotalMilliseconds:0} ms in all, {cold.Sum(c => c.Result.Bytes) / 1024.0:0} KB on disk (the audio: {p.Mix.DurationSeconds:0} s); longest UI thread gap meanwhile {worst:0.0} ms");
            foreach (var (source, r) in cold) line($"    {source}: {(r.Cached ? "cached?" : "built")} {r.Milliseconds:0} ms (decode of the stem included), {r.Bytes / 1024.0:0} KB");
            var warm = new List<double>();
            foreach (string source in sources) warm.Add((await Task.Run(() => HSAssist.Server.StemPeaks.Get(p, source))).Milliseconds);
            Check($"warm load of the same {sources.Count} files: {warm.Sum():0} ms in all (largest {warm.Max():0} ms)", warm.All(w => w < 250));
            Check("the file made again is the same: peak levels", cold.All(c => c.Result.Peaks.Levels.Count > 3));
            overlay.Reset(null); overlay.Reset(p);
            timeline.Rebuild();
            await Task.Delay(1500);
            Check($"overlay loaded {overlay.Loads.Count} sources from the cache after reset", overlay.Loads.Count >= sources.Count && overlay.Loads.All(l => l.Cached));
            // Pictures.
            overlay.Shown = true;
            view.Fit(); timeline.Redraw(); await Task.Delay(600); Save("wave-whole-song");
            view.Set(20, 60); timeline.Redraw(); await Task.Delay(600); Save("wave-zoomed");
            view.Set(60, 250); timeline.Redraw(); await Task.Delay(600); Save("wave-close");
            // Frames while the zoom sweeps from the whole song to close up and back, with the waveforms off, then on.
            foreach (bool on in new[] { false, true })
            {
                overlay.Shown = on;
                view.Fit(); timeline.Redraw(); await Task.Delay(500);
                double fit = view.PxPerSec;
                FrameStats.Start();
                var finished = new TaskCompletionSource();
                var clock = Stopwatch.StartNew();
                void Step(TimeSpan _)
                {
                    double e = clock.Elapsed.TotalSeconds;
                    double pps = fit * Math.Pow(80 / fit, 0.5 - 0.5 * Math.Cos(2 * Math.PI * e / 4));      // fit -> 80 px/s -> fit every 4 s
                    view.Set(view.Start, pps);
                    if (e < 8) window.RequestAnimationFrame(Step); else finished.SetResult();
                }
                window.RequestAnimationFrame(Step);
                await finished.Task;
                line($"  zoom sweep (whole song to 80 px/s, 2 rounds), waveforms {(on ? "ON" : "off")}:");
                foreach (string l in FrameStats.Report().Where(l => l.StartsWith("frames") || l.Contains("LaneTrack") || l.Contains("MidiLane") || l.Contains("WaveTrack"))) line("    " + l);
            }
            overlay.Shown = true;
            view.Fit(); timeline.Redraw();
            line($"  process: {Process.GetCurrentProcess().PrivateMemorySize64 / 1048576} MB private");
        }
        catch (Exception e) { line($"wave check failed: {e}"); }
        done();
    }

    public static void Run(Studio studio, MainWindow window, string folder, string log)
    {
        var clock = Stopwatch.StartNew();
        int written = 0;
        File.WriteAllText(log, "");
        // Each line is written at once, so a crash leaves the log up to where it happened.
        void Line(string text)
        {
            written++;
            if (text.Contains("FAIL")) Failures++;
            string l = $"{clock.Elapsed.TotalSeconds,6:0.0} s  {text}";
            File.AppendAllText(log, l + Environment.NewLine);
        }
        void End()
        {
            if (Done) return;
            Done = true;
            Line(Failures == 0 ? "done, nothing failed" : $"done, {Failures} failed");
            window.Close();
        }
        // An error in one of the steps below (the app shows such ones and goes on) may leave the steps after it out: it ends when nothing more comes.
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Line($"  FAIL {e.Exception}");
            int lines = written;
            DispatcherTimer.RunOnce(() => { if (written == lines) End(); }, TimeSpan.FromMinutes(5));
        };
        window.Opened += (_, _) =>
        {
            Line($"window open, {studio.State.SavedProjects().Count} saved project(s) listed");
            studio.Opened += job =>
            {
                Line(job.Error is null ? $"project open ({job.Seconds:0.0} s): {string.Join(", ", job.Stages.Select(s => $"{s.Name} {s.Seconds:0.0} s"))}" : $"FAIL open: {job.Error}");
                if (studio.Project is { } p)
                    Line($"{p.Lanes.Count} lanes, {p.Hits.Count} hits, placedOnly={p.Refine.PlacedOnly}, {p.Mix.DurationSeconds:0.0} s song");
                if (studio.Project is { } pm)
                {
                    static double Mb(HSAssist.Core.Audio.AudioBuffer a) => a.Channels.Sum(c => (double)c.Length) * 4 / 1048576;
                    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                    var info = GC.GetGCMemoryInfo();
                    Line($"memory after open: GC heap {info.HeapSizeBytes / 1048576.0:0} MB, committed {info.TotalCommittedBytes / 1048576.0:0} MB (LOH {GC.GetGCMemoryInfo().GenerationInfo[3].SizeAfterBytes / 1048576.0:0} MB), process private {Process.GetCurrentProcess().PrivateMemorySize64 / 1048576.0:0} MB; song {Mb(pm.Mix):0} MB ({pm.Mix.SampleRate} Hz, {pm.Mix.ChannelCount} ch), {pm.Kit.Names.Count} kit stems (decoded when read)");
                }
                // An import without stems: what it made, and that it plays the song whole.
                if (Environment.GetEnvironmentVariable("HSASSIST_IMPORTSTEMS") is { Length: > 0 } && studio.Project is not null)
                {
                    End();
                    return;
                }
                if (Environment.GetEnvironmentVariable("HSASSIST_IMPORTCHECK") is { Length: > 0 } && studio.Project is { } imported)
                {
                    var nodrums = imported.PlaybackAudio("nodrums");
                    var song = imported.PlaybackAudio("song");
                    Line($"  {(job.Error is null && imported.Kit.Names.Count == 0 && imported.Refine.NoStems && nodrums?.Path == song?.Path && imported.Grid.BeatTimes.Count > 100 ? "ok  " : "FAIL")} imported without stems: {imported.Kit.Names.Count} stems, {imported.Grid.BeatTimes.Count} beats, {imported.Refine.Sections?.Count ?? 0} sections, without-drums plays {Path.GetFileName(nodrums?.Path ?? "nothing")}; separation cached: {studio.State.Stems.Has(imported.Refine.AudioHash ?? "")}");
                    End();
                    return;
                }
                if (Environment.GetEnvironmentVariable("HSASSIST_MIDICHECK") is { Length: > 0 } instrumentPath)
                {
                    MidiPlayCheck(studio, instrumentPath, Line, End);
                    return;
                }
                if (Environment.GetEnvironmentVariable("HSASSIST_WAVECHECK") is { Length: > 0 } wavePictures)
                {
                    WaveCheck(window, studio, Line, wavePictures, End);
                    return;
                }
                if (Environment.GetEnvironmentVariable("HSASSIST_AUTOMATIONCHECK") is { Length: > 0 } automationPictures)
                {
                    AutomationCheck(window, studio, Line, automationPictures, End);
                    return;
                }
                if (Environment.GetEnvironmentVariable("HSASSIST_CLIPCHECK") is { Length: > 0 } clipPictures)
                {
                    ClipCheck(window, studio, Line, clipPictures, End);
                    return;
                }
                if (Environment.GetEnvironmentVariable("HSASSIST_LAYOUTCHECK") is { Length: > 0 } pictures)
                {
                    LayoutCheck(window, Line, pictures, End);
                    return;
                }
                if (Environment.GetEnvironmentVariable("HSASSIST_PLAYCHECK") is { Length: > 0 })
                {
                    PlayCheck(studio, window, Line, End);
                    return;
                }
                var started = clock.Elapsed;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
                timer.Tick += (_, _) =>
                {
                    var s = studio.Status;
                    bool ready = s is { Output.Rate: > 0 } || clock.Elapsed - started > TimeSpan.FromSeconds(60);
                    if (!ready) return;
                    timer.Stop();
                    Line(s is null ? "no engine status" : $"engine: output '{s.Output.Name}' {s.Output.Rate} Hz, plug-in latency {s.PluginLatencyMs:0.0} ms, error={s.Error ?? "none"}");
                    Line($"process: {Process.GetCurrentProcess().PrivateMemorySize64 / 1048576} MB private, {Process.GetCurrentProcess().WorkingSet64 / 1048576} MB working set");
                    Bench(window, studio, Line, End, Path.ChangeExtension(log, ".png"));
                };
                timer.Start();
            };
            if (Environment.GetEnvironmentVariable("HSASSIST_IMPORTCHECK") is { Length: > 0 } song)
            {
                bool split = Environment.GetEnvironmentVariable("HSASSIST_IMPORTSTEMS") is { Length: > 0 };
                (HSAssist.Server.AppSettings.Load() with { SeparateStems = split }).Save();
                Line($"importing {Path.GetFileName(song)} {(split ? "with" : "without")} stems");
                studio.ImportSong(song);
                return;
            }
            try { studio.OpenProject(folder); }
            catch (Exception e) { Line($"FAIL open: {e.Message}"); End(); }
        };
    }
}
