using Avalonia.Controls;
using Avalonia.Input;
using HSAssist.Core.Pipeline;
using HSAssist.Server;
using HSAssist.Server.Playback;

namespace HSAssist.Desktop.Tests;

/// <summary>A project with damaged files, as the user meets it: a window says what is not there, and the project goes on.</summary>
public sealed class DamagedProjectTests
{
    private static List<string> Texts(Window window) => [.. new Hand(window).Seen<TextBlock>().Select(t => t.Text ?? "").Where(t => t.Length > 0)];

    [Fact]
    public void A_window_says_what_is_missing_and_where_the_files_are() => Ui.Run(() =>
    {
        using var desk = new Desk(midiTracks: 1);
        desk.AddEffect("snare", "Pro-Q 3", "AAAA");
        Assert.Empty(desk.Window.OwnedWindows);
        File.WriteAllText(Path.Combine(desk.Folder, "chains.json"), "");
        File.WriteAllText(Path.Combine(desk.Folder, "midi.json"), "{ \"tracks\": [ {");
        desk.Reopen();
        var notice = Assert.Single(desk.Window.OwnedWindows);
        var texts = Texts(notice);
        Assert.Contains("Part of this project is damaged", texts);
        Assert.Contains("It opened without its plug-ins and MIDI tracks. The damaged files are kept in its folder as chains.json.damaged and midi.json.damaged.", texts);
        Assert.Contains("Show in folder", texts);
        if (Environment.GetEnvironmentVariable("HSASSIST_PICTURES") is { Length: > 0 } pictures) new Hand(notice).Picture(Path.Combine(pictures, "damaged.png"));
        new Hand(notice).Press(Key.Enter);
        Ui.Pump(50);
        Assert.Empty(desk.Window.OwnedWindows);
        // The project is there and takes edits.
        Assert.Empty(desk.Studio.Midi.Tracks);
        desk.Studio.Midi.Add();
        desk.AddEffect("kick", "Pro-Q 3", "BBBB");
        Ui.Pump(50);
        Assert.Equal("", File.ReadAllText(Path.Combine(desk.Folder, "chains.json.damaged")));
        Assert.Equal("{ \"tracks\": [ {", File.ReadAllText(Path.Combine(desk.Folder, "midi.json.damaged")));
        desk.Reopen();
        Assert.Empty(desk.Window.OwnedWindows);
        Assert.Single(desk.Studio.Midi.Tracks);
    });

    [Fact]
    public void What_there_is_to_know_is_one_message() => Ui.Run(() =>
    {
        using var desk = new Desk();
        desk.AddEffect(MainTrack.Id, "Pro-L 2");
        File.Delete(Path.Combine(desk.Folder, "main-bus.noted"));
        desk.Said.Clear();
        desk.Studio.Show(new OpenJob(desk.Project.AudioPath) { Finished = true, RanOnCpu = true });
        Ui.Pump(50);
        string said = Assert.Single(desk.Said);
        Assert.StartsWith("This song was separated on the CPU.", said);
        Assert.Contains("Main's devices now run once on the whole mix", said);
    });
}
