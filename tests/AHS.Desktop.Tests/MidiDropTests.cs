using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using AHS.Desktop.Midi;
using AHS.Server;
using AHS.Tests;
using NAudio.Midi;

namespace AHS.Desktop.Tests;

/// <summary>
/// .mid files dropped on the app, as Explorer and the windows of plug-ins give them. A beat of the song is 0.5 s, a bar 2 s.
/// </summary>
public sealed class MidiDropTests
{
    /// <summary>
    /// A riff as a guitar plug-in may write it: one track, a channel for each of three strings, a tempo of its own (90), a note on each
    /// half beat and half of that long. The first is on beat 2.
    /// </summary>
    private static string Riff(string name)
    {
        var events = new MidiEventCollection(0, 960);
        events.AddTrack();
        events[0].Add(new TempoEvent(666_667, 0));
        for (int i = 0; i < 6; i++)
        {
            var on = new NoteOnEvent(960 + 480 * i, 1 + i % 3, 52 + i, 90, 240);
            events[0].Add(on);
            events[0].Add(on.OffEvent);
        }
        events[0].Add(new MetaEvent(MetaEventType.EndTrack, 0, 960 * 4));
        events.PrepareForExport();
        string path = Path.Combine(Ui.Root, name);
        MidiFile.Export(path, events);
        return path;
    }

    private static void IsTheRiff(MidiClip clip, double start)
    {
        Assert.Equal((start, 2.0), (Math.Round(clip.Start, 5), Math.Round(clip.Length, 5)));
        Assert.Equal(Enumerable.Range(0, 6).Select(i => (0.5 + 0.25 * i, 0.125, 52 + i)),
            clip.Notes.OrderBy(n => n.Time).Select(n => (Math.Round(n.Time, 5), Math.Round(n.Length, 5), n.Pitch)));
    }

    private static Desk Open()
    {
        PianoRoll.Hearing = false;
        var d = new Desk(height: 1300, midiTracks: 2);
        d.Timeline.View.Set(0, 60);
        Ui.Pump(50);
        d.Studio.History.Reset();
        return d;
    }

    private static List<MidiTrack> Tracks(Desk d) => d.Studio.Midi.Tracks;
    private static Control Track(Desk d, int i) => d.Row(MidiStore.LaneOf(Tracks(d)[i].Id)).Track;
    private static void Comes(Desk d, int clips) => Ui.Until(() => Tracks(d).Sum(t => t.Clips?.Count ?? 0) == clips, $"{clips} clips");

    /// <summary>Whether the app would take files at a place: what the program they come from shows by its pointer.</summary>
    private static bool Takes(Desk d, Point at, string file)
    {
        var last = DragDropEffects.None;
        void Look(object? _, DragEventArgs e) => last = e.DragEffects;
        d.Window.AddHandler(DragDrop.DragOverEvent, Look, handledEventsToo: true);
        d.Drop(at, file);
        d.Window.RemoveHandler(DragDrop.DragOverEvent, Look);
        return last != DragDropEffects.None;
    }

    [Fact]
    public void A_riff_dropped_on_a_MIDI_track_is_a_clip_at_that_bar_on_the_songs_beats() => Ui.Run(() =>
    {
        using var d = Open();
        string riff = Riff("riff.mid");
        Assert.True(Takes(d, d.At(Track(d, 1), d.Timeline.View.X(5.3), 20), riff));
        // A plug-in deletes its file as soon as it has been dropped.
        File.Delete(riff);
        Comes(d, 1);
        Assert.Equal(2, Tracks(d).Count);
        IsTheRiff(Assert.Single(Tracks(d)[1].Clips!), 4);
        Assert.Empty(d.Window.OwnedWindows);
        d.Press(Key.Z, RawInputModifiers.Control);
        Assert.Empty(Tracks(d)[1].Clips!);
    });

    [Fact]
    public void Dropped_anywhere_else_in_the_timeline_it_gets_a_track_of_its_own() => Ui.Run(() =>
    {
        using var d = Open();
        string riff = Riff("own track.mid");
        d.StartAt(9);
        Ui.Pump(50);
        var (head, track) = d.Row("kick");
        double x = d.Timeline.View.X(6.1);
        (Point At, double Start)[] places =
        [
            (d.At(track, x, 10), 6),                                                                             // a Sample lane
            (d.At(head, 60, 10), 8),                                                                             // its head: at the start point
            (new(d.At(track, x, 0).X, d.At(Track(d, 1), 0, Track(d, 1).Bounds.Height).Y + 250), 6),              // below the last track
        ];
        for (int i = 0; i < places.Length; i++)
        {
            Assert.True(Takes(d, places[i].At, riff), $"place {i}");
            Comes(d, i + 1);
            Assert.Equal(3 + i, Tracks(d).Count);
            IsTheRiff(Assert.Single(Tracks(d)[^1].Clips!), places[i].Start);
        }
        Assert.EndsWith("kick.wav", Assert.Single(d.Project.Refine.LaneSamples["kick"]));
    });

    [Fact]
    public void The_piano_roll_takes_it_too() => Ui.Run(() =>
    {
        using var d = Open();
        string track = Tracks(d)[0].Id;
        d.Timeline.SelectTrack(MidiStore.LaneOf(track));
        d.StartAt(3);
        d.Window.ProjectView!.Detail.Show(device: false);
        Ui.Pump(100);
        // No clip yet: at the start point.
        var empty = d.Seen<PianoRollView>().Single();
        Assert.True(Takes(d, d.At(empty, empty.Bounds.Width / 2, empty.Bounds.Height / 2), Riff("roll.mid")));
        Comes(d, 1);
        IsTheRiff(Assert.Single(Tracks(d)[0].Clips!), 2);

        // Over the second bar of the clip that shows: there, and the clip ends before it.
        d.Studio.Midi.SetClips(track, [new MidiClip("c1", 2, 4, [new MidiNote(0.5, 0.25, 60, 0.8)])]);
        d.Studio.Midi.Selected = (track, "c1");
        d.Window.ProjectView!.Detail.Show(device: false);
        Ui.Pump(100);
        var roll = d.Seen<PianoRoll>().Single();
        roll.Fit();         // it still shows the bar of the clip before
        Ui.Pump(50);
        // All pitches are taller than the view: the middle of what shows of them.
        var shows = d.Seen<ScrollViewer>().Single(v => v.Name == "PianoScroll");
        Assert.True(Takes(d, d.At(shows, roll.X(4.5), shows.Bounds.Height / 2), Riff("roll.mid")));
        Comes(d, 2);
        var clips = Tracks(d)[0].Clips!.OrderBy(c => c.Start).ToList();
        Assert.Equal((2, 2), (Math.Round(clips[0].Start, 5), Math.Round(clips[0].Length, 5)));
        IsTheRiff(clips[1], 4);
    });

    [Fact]
    public void A_file_with_several_tracks_asks_how_it_comes_in() => Ui.Run(() =>
    {
        using var d = Open();
        string file = MidiFiles.Write(Path.Combine(Ui.Root, "two tracks.mid"), 1, ("Lead", [(1, null, [60])]), ("Bass", [(2, null, [40])]));
        d.Drop(d.At(Track(d, 0), d.Timeline.View.X(4.5), 20), file);
        Ui.Until(() => d.Window.OwnedWindows.Count == 1, "the window that asks");
        var h = new Hand(d.Window.OwnedWindows[0]);
        Assert.Contains(h.Seen<RadioButton>(), b => b.Content as string == "First note at the drop point");
        h.Press(Key.Enter);
        Comes(d, 2);
        Assert.Equal((3, 4.0), (Tracks(d).Count, Tracks(d)[0].Clips![0].Start));
    });

    [Fact]
    public void Only_MIDI_files_are_taken_and_a_lanes_head_still_takes_samples() => Ui.Run(() =>
    {
        using var d = Open();
        string sample = d.Project.Refine.LaneSamples["snare"][0];
        Assert.False(Takes(d, d.At(Track(d, 0), 200, 20), sample));
        Assert.False(Takes(d, d.At(d.Row("kick").Track, 200, 10), sample));
        Assert.True(Takes(d, d.At(d.Row("kick").Head, 60, 10), sample));
        Assert.Equal("snare.wav", Path.GetFileName(Assert.Single(d.Project.Refine.LaneSamples["kick"])));

        string broken = Path.Combine(Ui.Root, "broken.mid");
        File.WriteAllText(broken, "no MIDI");
        d.Drop(d.At(Track(d, 0), 200, 20), broken);
        Ui.Until(() => d.Said.Any(s => s.StartsWith("broken.mid can't be read.", StringComparison.Ordinal)), "the word that it can't be read");
        Comes(d, 0);
    });
}
