using Avalonia.Input;
using AHS.Desktop.Timeline;

namespace AHS.Desktop.Tests;

/// <summary>The playhead moves with the song, also in a view that opens while the song plays.</summary>
public sealed class PlayheadTests
{
    private static Desk Playing()
    {
        var desk = new Desk(project: p => p.NoStems = true);
        desk.Studio.State.Stems.SaveGrid("test", desk.Project.Grid);         // a copy opens as a song that was open before: nothing to work out
        desk.Studio.Play(0);
        Ui.Until(() => desk.Studio.Status?.Playing == true, "playback");
        return desk;
    }

    /// <summary>The playhead is drawn again and again, each time further on.</summary>
    private static void Moves(TimelinePanel timeline)
    {
        var at = new List<double>();
        void Drawn(double time) => at.Add(time);
        timeline.PlayFrame += Drawn;
        Ui.Pump(500);
        timeline.PlayFrame -= Drawn;
        Assert.True(at.Count >= 5, $"drawn {at.Count} times in half a second");
        Assert.True(at[^1] > at[0] + 0.2, $"from {at[0]:0.00} to {at[^1]:0.00} s");
    }

    [Fact]
    public void It_moves_in_a_copy_that_was_saved_while_the_song_played() => Ui.Run(() =>
    {
        using var desk = Playing();
        var before = desk.Timeline;
        Moves(before);
        desk.Press(Key.S, RawInputModifiers.Control | RawInputModifiers.Shift);
        Ui.Until(() => desk.Window.OwnedWindows.Count == 1, "the question for its name");
        new Hand(desk.Window.OwnedWindows[0]).Press(Key.Enter);
        Ui.Until(() => desk.Window.ProjectView is { } view && view.Timeline != before || desk.Said.Count > 0, "the copy", 60);
        Assert.Empty(desk.Said);
        Assert.EndsWith("copy", desk.Project.OutDir);
        // The first song's end has to be known, or its playing is taken for the copy's.
        Ui.Until(() => desk.Studio.Status?.Playing == false, "the end of the first song");
        desk.Studio.Play(0);
        Ui.Until(() => desk.Studio.Status?.Playing == true, "playback of the copy");
        Moves(desk.Timeline);
    });

    /// <summary>Regression: told that the song plays before it was in the window, the view took the frame it could not ask for as one to come.</summary>
    [Fact]
    public void It_moves_in_a_view_that_heard_of_the_playing_before_it_was_in_the_window() => Ui.Run(() =>
    {
        using var desk = Playing();
        using var early = new TimelinePanel(desk.Studio, () => 0, _ => { });
        Ui.Pump(200);
        desk.Window.Content = early;
        Moves(early);
    });

    /// <summary>Out of the window and in again, as a view that is put elsewhere.</summary>
    [Fact]
    public void It_moves_again_in_a_view_that_was_out_of_the_window() => Ui.Run(() =>
    {
        using var desk = Playing();
        using var moved = new TimelinePanel(desk.Studio, () => 0, _ => { });
        desk.Window.Content = moved;
        Moves(moved);
        desk.Window.Content = null;
        Ui.Pump(200);
        desk.Window.Content = moved;
        Moves(moved);
    });
}
