using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using HSAssist.Desktop.Timeline;
using HSAssist.Server;

namespace HSAssist.Desktop.Tests;

/// <summary>
/// Windows can take the mouse away in the middle of a drag (another window comes up, Alt+Tab, the lock screen): the release never
/// comes. The drag is over then, and the pointer passing by later moves nothing.
/// </summary>
public sealed class LostMouseTests
{
    /// <summary>Drags from one place to another, has the mouse taken away there, and passes by with it.</summary>
    private static void Lose(Desk d, Point from, Point to)
    {
        IPointer? pointer = null;
        void Seen(object? _, PointerEventArgs e) => pointer = e.Pointer;
        d.Window.AddHandler(InputElement.PointerMovedEvent, Seen, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        d.Drag(from, to, letGo: false);
        d.Window.RemoveHandler(InputElement.PointerMovedEvent, Seen);
        pointer!.Capture(null);
        Ui.Pump();
        d.Move(to + new Vector(60, 3));
        d.Move(to + new Vector(90, 0));
        d.Up(to + new Vector(90, 0));
        Desk.Apart();
    }

    [Fact]
    public void A_hit_that_was_being_moved_stays_where_it_was() => Ui.Run(() =>
    {
        using var d = new Desk();
        d.Timeline.View.Set(0, 100);
        Ui.Pump();
        var lane = d.Row("kick").Track;
        double[] Times() => [.. d.Project.Hits.Where(h => h.Instrument == "kick").Select(h => h.OutputTime)];
        var before = Times();
        var at = d.At(lane, d.Timeline.View.X(3) + 3, 30);
        Lose(d, at, at + new Vector(40, 0));
        Assert.Equal(before, Times());
        Assert.Null(d.Editing.MovingHit);
        // The same drag, let go: it is the drag that would have moved it.
        d.Drag(at, at + new Vector(40, 0));
        Assert.NotEqual(before, Times());
    });

    [Fact]
    public void Hits_that_were_being_drawn_are_not_added() => Ui.Run(() =>
    {
        using var d = new Desk();
        d.Timeline.View.Set(0, 100);
        d.Editing.DrawMode = true;
        Ui.Pump();
        var lane = d.Row("kick").Track;
        int before = d.Project.Hits.Count;
        var at = d.At(lane, d.Timeline.View.X(3.4), 30);
        Lose(d, at, at + new Vector(200, 0));
        Assert.Equal(before, d.Project.Hits.Count);
        Assert.Null(d.Editing.Drawing);
        d.Drag(at, at + new Vector(200, 0));
        Assert.True(d.Project.Hits.Count > before);
    });

    [Fact]
    public void A_clip_that_was_being_moved_stays_where_it_was() => Ui.Run(() =>
    {
        using var d = new Desk(midiTracks: 1);
        d.Timeline.View.Set(0, 100);
        var track = d.Studio.Midi.Tracks[0];
        d.Studio.Midi.SetClips(track.Id, [new MidiClip("c1", 2, 2, [new MidiNote(0, 0.5, 60, 0.8)])]);
        d.Timeline.Rebuild();
        Ui.Pump();
        double Start() => d.Studio.Midi.Tracks[0].Clips![0].Start;
        var lane = d.Row(Midi.MidiStore.LaneOf(track.Id)).Track;
        var at = d.At(lane, d.Timeline.View.X(3), 30);
        Lose(d, at, at + new Vector(200, 0));
        Assert.Equal(2, Start());
        d.Drag(at, at + new Vector(200, 0));
        Assert.Equal(4, Start(), 3);
    });

    [Fact]
    public void The_loop_and_the_overview_stop_following() => Ui.Run(() =>
    {
        using var d = new Desk();
        d.Timeline.View.Set(0, 60);
        d.Editing.SetLoop(new Span(2, 4), on: true);
        Ui.Pump();
        var ruler = d.Seen<Ruler>().Single();
        var at = d.At(ruler, d.Timeline.View.X(3), Ruler.BraceTop + Ruler.BraceHeight / 2);
        Lose(d, at, at + new Vector(120, 0));
        Assert.Equal(new Span(4, 6), d.Editing.Loop);

        var strip = d.Seen<Overview>().Single();
        at = d.At(strip, strip.Bounds.Width * 0.3, 8);
        double shown = 0;
        d.Timeline.View.Changed += () => shown = d.Timeline.View.Start;
        Lose(d, at, at + new Vector(200, 0));
        double middle = (strip.Bounds.Width * 0.3 + 200) / strip.Bounds.Width * d.Timeline.View.Duration;
        Assert.Equal(middle, d.Timeline.View.Start + d.Timeline.View.Visible / 2, 1);
        Assert.Equal(d.Timeline.View.Start, shown);
    });
}
