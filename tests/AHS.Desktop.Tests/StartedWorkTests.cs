using HSAssist.Desktop.Midi;

namespace HSAssist.Desktop.Tests;

/// <summary>What nobody waits for says what went wrong in it.</summary>
public sealed class StartedWorkTests
{
    [Fact]
    public void An_error_in_it_is_said_whether_it_comes_at_once_or_later() => Ui.Run(() =>
    {
        using var desk = new Desk();
        void Says(string what, Action start) { desk.Said.Clear(); start(); Ui.Until(() => desk.Said.Count > 0, what); Assert.Equal(what, desk.Said[0]); }
        Says("No such track.", () => desk.Studio.Start(() => throw new InvalidOperationException("No such track.")));
        Says("The disk is full.", () => desk.Studio.Start(async () => { await Task.Delay(20); throw new IOException("The disk is full."); }));
        Says("Save: No permission.", () => desk.Studio.Background(() => throw new UnauthorizedAccessException("No permission."), "Save"));
        desk.Said.Clear();
        desk.Studio.Start(() => Task.FromCanceled(new CancellationToken(true)));
        Ui.Pump(50);
        Assert.Empty(desk.Said);
    });

    /// <summary>A fault of the app: it is in crash.log as well, and the app's check counts it.</summary>
    [Fact]
    public void One_that_nothing_expected_is_noted() => Ui.Run(() =>
    {
        using var desk = new Desk();
        int before = App.Caught;
        desk.Studio.Start(async () => { await Task.Yield(); throw new KeyNotFoundException("started-work-test"); });
        Ui.Until(() => desk.Said.Any(s => s.StartsWith("Something went wrong: started-work-test (details in ", StringComparison.Ordinal)), "the message");
        Assert.Equal(before + 1, App.Caught);
        Assert.Contains("KeyNotFoundException: started-work-test", File.ReadAllText(App.CrashLog));
    });

    [Fact]
    public void A_damaged_midi_file_says_so_and_changes_nothing() => Ui.Run(() =>
    {
        using var desk = new Desk();
        string file = Path.Combine(Ui.Root, "broken.mid");
        File.WriteAllBytes(file, [.. "MThd"u8, 0, 0, 0, 6, 0, 1, 0, 1, 1, 0xE0, .. "MTrk"u8, 0x7F, 0xFF, 0xFF, 0xFF, 0, 0x90]);
        int tracks = desk.Studio.Midi.Tracks.Count;
        const string said = "broken.mid can't be read. It is damaged or not a MIDI file.";
        void Read(string why)
        {
            bool came = false;
            desk.Studio.Start(async () => came = await MidiImportDialog.Read(desk.Studio, file) is not null);
            Ui.Until(() => desk.Said.Contains(why), "the reason");
            Assert.False(came);
        }
        Read(said);
        // Damaged between the question and the import.
        desk.Said.Clear();
        MidiImportDialog.Put(desk.Studio, null, file, 0, new(), desk.Timeline);
        Ui.Pump();
        Assert.Equal([said], desk.Said);
        Assert.Equal(tracks, desk.Studio.Midi.Tracks.Count);
        // One in frames, as some video programs write them.
        File.WriteAllBytes(file, [.. "MThd"u8, 0, 0, 0, 6, 0, 0, 0, 1, 0xE7, 0x28, .. "MTrk"u8, 0, 0, 0, 4, 0, 0xFF, 0x2F, 0]);
        Read("broken.mid can't be read. It counts video frames, not beats.");
    });
}
