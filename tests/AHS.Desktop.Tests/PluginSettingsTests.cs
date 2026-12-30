using AHS.Core.Automation;
using AHS.Plugins;
using AHS.Server;

namespace AHS.Desktop.Tests;

/// <summary>What is changed in a plug-in's own window: saved while the window is open, and a step to undo like any other edit.</summary>
public sealed class PluginSettingsTests
{
    // Settings to tell apart.
    private const string S0 = "UzA=", S1 = "UzE=", S2 = "UzI=", S3 = "UzM=";

    /// <summary>A project with an effect on the snare and one on the kick, the snare's window open.</summary>
    private static Desk Open()
    {
        var desk = new Desk();
        desk.AddEffect("kick", "Saturn 2", S0);
        desk.AddEffect("snare", "Pro-Q 3", S0);
        desk.OpenWindow("snare");
        desk.Studio.History.Reset();
        return desk;
    }

    /// <summary>Turned and saved.</summary>
    private static void Turn(Desk desk, string lane, string state)
    {
        desk.Turn(lane, state);
        Ui.Until(() => desk.Saved(lane) == state, "the saved settings");
        Assert.True(desk.Studio.Plugins.Settings.Flush(TimeSpan.FromSeconds(5)));
    }

    private static string LastLoad(Desk desk) => desk.HostLog().LastOrDefault(l => l.StartsWith("load", StringComparison.Ordinal)) ?? "";

    private const double Song = 4.0;
    private static KnobMove Move(string lane, bool began, bool ended, double value, double? time) =>
        new(lane, "d1", 7, "Drive", 0, true, began, ended, true, 0.2, [new(time, value)]);
    private static DeviceCurve? Curve(Desk desk, string lane) => AutomationEndpoints.Read(desk.Project).Devices.GetValueOrDefault(lane)?.GetValueOrDefault("d1:7");

    [Fact]
    public void Each_change_is_saved_at_once_and_is_a_step() => Ui.Run(() =>
    {
        using var desk = Open();
        Assert.False(desk.Studio.History.CanUndo);
        Turn(desk, "snare", S1);
        Turn(desk, "snare", S2);
        Assert.True(desk.Studio.Undo());
        Assert.Equal(S1, desk.Saved("snare"));
        Assert.True(desk.Studio.Undo());
        Assert.Equal(S0, desk.Saved("snare"));
        Assert.False(desk.Studio.Undo());
        Assert.True(desk.Studio.Redo());
        Assert.True(desk.Studio.Redo());
        Assert.Equal(S2, desk.Saved("snare"));
        Ui.Pump(600);                           // the watch finds nothing it does not know
        Assert.True(desk.Studio.Undo());
        Assert.Equal(S1, desk.Saved("snare"));
        // A change after an undo is a new end.
        Turn(desk, "snare", S3);
        Assert.False(desk.Studio.History.CanRedo);
    });

    [Fact]
    public void Undo_right_after_a_turn_takes_that_turn_back() => Ui.Run(() =>
    {
        using var desk = Open();
        desk.Studio.SetLevel("kick", 0.5);
        Ui.Pump(600);
        desk.Turn("snare", S1, asked: "tell");
        Assert.Equal(S0, desk.Saved("snare"));
        Assert.True(desk.Studio.Undo());
        Assert.Equal((S0, 0.5), (desk.Saved("snare"), desk.Studio.LevelOf("kick")));
        Assert.True(desk.Studio.Redo());
        Assert.Equal(S1, desk.Saved("snare"));
        desk.Studio.Undo();
        desk.Studio.Undo();
        Assert.Equal((S0, 1.0), (desk.Saved("snare"), desk.Studio.LevelOf("kick")));
    });

    [Fact]
    public void An_older_edit_is_not_undone_in_place_of_a_turn_that_is_not_there_yet() => Ui.Run(() =>
    {
        using var desk = Open();
        desk.Studio.SetLevel("kick", 0.5);
        Ui.Pump(600);
        desk.Turn("snare", S1, asked: "slow");
        Assert.False(desk.Studio.Undo());
        Ui.Pump();
        Assert.StartsWith("A plug-in is busy", desk.Said[^1]);
        Assert.Equal(0.5, desk.Studio.LevelOf("kick"));
        Assert.True(desk.Studio.Undo());                // asked for again: that one then
        Assert.Equal(1.0, desk.Studio.LevelOf("kick"));
        desk.Studio.Plugins.Host.Terminate();           // it would take its 20 s
    });

    [Fact]
    public void In_the_middle_of_another_edit_both_stay_whole() => Ui.Run(() =>
    {
        using var desk = Open();
        // A level is dragged (a few writes close together), and meanwhile the settings come.
        desk.Studio.SetLevel("kick", 0.9);
        Ui.Pump(160);
        Turn(desk, "snare", S1);
        desk.Studio.SetLevel("kick", 0.6);
        Ui.Pump(160);
        Turn(desk, "snare", S2);
        desk.Studio.SetLevel("kick", 0.4);
        Ui.Pump(800);
        Assert.True(desk.Studio.Undo());
        Assert.Equal((S2, 1.0), (desk.Saved("snare"), desk.Studio.LevelOf("kick")));
        Assert.True(desk.Studio.Undo());
        Assert.Equal((S1, 1.0), (desk.Saved("snare"), desk.Studio.LevelOf("kick")));
        Assert.True(desk.Studio.Undo());
        Assert.Equal((S0, 1.0), (desk.Saved("snare"), desk.Studio.LevelOf("kick")));
        Assert.False(desk.Studio.Undo());
    });

    [Fact]
    public void A_device_added_just_before_is_a_step_of_its_own() => Ui.Run(() =>
    {
        using var desk = Open();
        desk.AddEffect("hat", "Decapitator", S0);
        Turn(desk, "snare", S1);
        Assert.True(desk.Studio.Undo());
        Assert.Equal((S0, 1), (desk.Saved("snare"), Chains.Read(desk.Project).Of("hat").Devices.Count));
        Assert.True(desk.Studio.Undo());
        Assert.Empty(Chains.Read(desk.Project).Of("hat").Devices);
    });

    [Fact]
    public void A_recorded_turn_and_its_settings_are_one_step_whichever_comes_first() => Ui.Run(() =>
    {
        using var desk = Open();
        desk.Editing.AutomationShown.Add("snare");
        desk.Timeline.Rebuild();
        Ui.Pump();
        var knobs = desk.Timeline.Knobs;
        void Record(double value)
        {
            knobs.Moved(Move("snare", true, false, value, Song));
            knobs.Moved(Move("snare", false, true, value, Song + 0.5));
        }
        Record(0.8);
        Assert.NotNull(Curve(desk, "snare"));
        Turn(desk, "snare", S1);
        Assert.True(desk.Studio.Undo());
        Assert.Equal((S0, null), (desk.Saved("snare"), Curve(desk, "snare")));
        Assert.False(desk.Studio.History.CanUndo);
        Assert.True(desk.Studio.Redo());
        Assert.Equal(S1, desk.Saved("snare"));
        Assert.NotNull(Curve(desk, "snare"));
        desk.Studio.Undo();

        Turn(desk, "snare", S2);
        Record(0.7);
        Assert.True(desk.Studio.Undo());
        Assert.Equal((S0, null), (desk.Saved("snare"), Curve(desk, "snare")));
        Assert.False(desk.Studio.History.CanUndo);

        // Another device's settings, or a second change, are steps of their own.
        Record(0.6);
        Turn(desk, "snare", S1);
        Turn(desk, "snare", S2);
        Assert.True(desk.Studio.Undo());
        Assert.Equal(S1, desk.Saved("snare"));
        Assert.NotNull(Curve(desk, "snare"));
        Assert.True(desk.Studio.Undo());
        Assert.Equal((S0, null), (desk.Saved("snare"), Curve(desk, "snare")));
        desk.OpenWindow("kick");
        Record(0.5);
        Turn(desk, "kick", S1);
        Assert.True(desk.Studio.Undo());
        Assert.Equal(S0, desk.Saved("kick"));
        Assert.NotNull(Curve(desk, "snare"));
    });

    [Fact]
    public void A_knob_taken_from_its_curve_and_its_settings_are_one_step() => Ui.Run(() =>
    {
        using var desk = Open();
        AutomationEndpoints.Change(desk.Project, file => { file.SetDevice("snare", "d1:7", new DeviceCurve([new(0, 0.1), new(8, 0.9)], 0.05, "Pro-Q 3: Drive", 0.2)); return true; });
        desk.Studio.History.Reset();
        bool Overridden() => AutomationEndpoints.Read(desk.Project).Overridden.Contains(AutomationFile.DeviceKeyOf("snare", "d1:7"));
        desk.Timeline.Knobs.Moved(Move("snare", true, false, 0.5, null));
        Assert.True(Overridden());
        Ui.Pump(600);
        desk.Timeline.Knobs.Moved(Move("snare", false, true, 0.6, null));
        Turn(desk, "snare", S1);
        Assert.True(desk.Studio.Undo());
        Assert.Equal((S0, false), (desk.Saved("snare"), Overridden()));
        Assert.False(desk.Studio.History.CanUndo);
    });

    [Fact]
    public void Values_set_in_the_app_are_a_step_once_they_stay_still() => Ui.Run(() =>
    {
        using var desk = Open();
        var device = Chains.Read(desk.Project).Of("snare").Devices[0];
        foreach (double value in new[] { 0.1, 0.2, 0.3 })
        {
            Desk.Done(desk.Studio.Parameters.Set("snare", device, 7, value), "the value");
            Assert.Equal(Convert.ToBase64String(BitConverter.GetBytes(value)), desk.Saved("snare"));       // there when it returns
        }
        Ui.Pump(800);
        Assert.True(desk.Studio.Undo());
        Assert.Equal(S0, desk.Saved("snare"));
        Assert.False(desk.Studio.History.CanUndo);
    });

    [Fact]
    public void Playback_is_told_which_settings_an_arrangement_has() => Ui.Run(() =>
    {
        using var desk = Open();
        Turn(desk, "snare", S1);
        Ui.Until(() => LastLoad(desk).Contains($"snare/d1={S1}"), "the arrangement with them");
        var log = desk.HostLog();
        // From before it was changed they would put the plug-in back.
        Assert.Equal($"settings {desk.Studio.Plugins.Settings.Taken}", log[log.LastIndexOf(LastLoad(desk)) - 1]);
        desk.Studio.Undo();
        Ui.Until(() => LastLoad(desk).Contains($"snare/d1={S0}"), "the arrangement after the undo");
    });

    [Fact]
    public void Ctrl_S_saves_what_was_just_turned() => Ui.Run(() =>
    {
        using var desk = Open();
        desk.Turn("snare", S1, asked: "tell");
        desk.Studio.Save();
        Ui.Until(() => desk.Said.Contains("Project saved."), "the message");
        Assert.Equal(S1, desk.Saved("snare"));
    });

    [Fact]
    public void Closing_AHS_saves_what_was_just_turned() => Ui.Run(() =>
    {
        SaidAtTheNextStart();                   // of another test
        var desk = Open();
        desk.OpenWindow("kick");
        desk.Turn("snare", S1, asked: "tell");
        desk.Turn("kick", S2, asked: "tell");
        desk.Dispose();
        Assert.Empty(SaidAtTheNextStart());
        Assert.Equal((S1, S2), (desk.Saved("snare"), desk.Saved("kick")));
        Assert.DoesNotContain(desk.Said, s => s.Contains("crashed") || s.Contains("stopped responding"));
    });

    [Fact]
    public void Closing_AHS_does_not_wait_long_for_a_plugin_that_does_not_answer() => Ui.Run(() =>
    {
        var desk = Open();
        desk.Turn("snare", S1, asked: "slow");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        desk.Dispose();
        Assert.InRange(clock.Elapsed.TotalSeconds, 2, 10);
        Assert.Equal(S0, desk.Saved("snare"));
    });

    /// <summary>What the next start says of what this one could not save; once.</summary>
    private static List<string> SaidAtTheNextStart()
    {
        using var next = new Desk();
        App.SayLost(next.Studio);
        App.SayLost(next.Studio);
        Ui.Pump();
        return [.. next.Said.Where(s => s.Contains("when AHS closed"))];
    }

    [Theory]
    [InlineData("slow")]
    [InlineData("crash")]
    public void Settings_that_did_not_come_as_AHS_closed_are_named_at_the_next_start(string asked) => Ui.Run(() =>
    {
        SaidAtTheNextStart();
        var desk = Open();
        desk.OpenWindow("kick");                // nothing was done in that one
        desk.Turn("snare", S1, asked: asked);
        desk.Dispose();
        Assert.Equal(["Plug-in settings not saved when AHS closed: Pro-Q 3 (Snare) in Song."], SaidAtTheNextStart());
        Assert.Equal(S0, desk.Saved("snare"));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]                          // their file is written on a thread of its own
    public void Settings_that_could_not_be_written_as_AHS_closed_are_named_at_the_next_start(bool large) => Ui.Run(() =>
    {
        SaidAtTheNextStart();
        var desk = Open();
        desk.OpenWindow("kick");
        byte[] all = new byte[StateStore.Large];
        new Random(11).NextBytes(all);
        var clock = new System.Diagnostics.Stopwatch();
        // Another program has the file open.
        using (new FileStream(Path.Combine(desk.Folder, ChainFile.DefaultName), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            desk.Turn("snare", large ? StateStore.Keep(all) : S1, asked: "tell");
            desk.Turn("kick", S2, asked: "tell");
            clock.Start();
            desk.Dispose();
            clock.Stop();
        }
        Assert.Equal(["Plug-in settings not saved when AHS closed: Saturn 2 (Kick), Pro-Q 3 (Snare) in Song."], SaidAtTheNextStart());
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 10);
    });

    [Fact]
    public void Settings_that_are_in_the_file_are_not_named_with_others_that_could_not_be_written() => Ui.Run(() =>
    {
        SaidAtTheNextStart();
        var desk = Open();
        desk.OpenWindow("kick");
        Turn(desk, "kick", S2);
        byte[] all = new byte[StateStore.Large];
        new Random(12).NextBytes(all);
        using (new FileStream(Path.Combine(desk.Folder, ChainFile.DefaultName), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            desk.Turn("snare", StateStore.Keep(all), asked: "tell");
            desk.Dispose();
        }
        Assert.Equal(["Plug-in settings not saved when AHS closed: Pro-Q 3 (Snare) in Song."], SaidAtTheNextStart());
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]                          // deleted, not moved
    public void Settings_for_a_project_whose_folder_is_gone_are_named_at_the_next_start(bool deleted) => Ui.Run(() =>
    {
        SaidAtTheNextStart();
        var desk = Open();
        desk.OpenWindow("kick");
        Turn(desk, "kick", S2);                 // these went with the folder
        desk.Turn("snare", S1, asked: "tell");
        string moved = desk.Folder + " moved";
        desk.MoveFolder(moved);
        if (deleted) Directory.Delete(moved, recursive: true);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        desk.Dispose();
        double took = clock.Elapsed.TotalSeconds;
        Assert.Equal(["Plug-in settings not saved when AHS closed: A plug-in (Snare) in Song."], SaidAtTheNextStart());
        Assert.False(Directory.Exists(desk.Folder));
        Assert.InRange(took, 0, 10);
    });

    // For measuring only, until the cause is known.
    public static IEnumerable<object[]> Tries() => Enumerable.Range(1, int.TryParse(Environment.GetEnvironmentVariable("AHS_TRIES"), out int n) ? n : 1).Select(i => new object[] { i });

    [Theory, MemberData(nameof(Tries))]
    public void Measured_folder(int number) => Ui.Run(() =>
    {
        var log = new List<string>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Log(string text) => log.Add($"{number,3} {clock.ElapsedMilliseconds,6} ms  {text}");
        SaidAtTheNextStart();
        using var desk = Open();
        desk.Studio.ProjectChanged += () => Log("changed");
        desk.OpenWindow("kick");
        Turn(desk, "kick", S2);
        desk.Turn("snare", S1, asked: "tell");
        bool plain = number % 2 == 0;
        int moves = 0, refused = 0;
        long until = clock.ElapsedMilliseconds + 400;
        try
        {
            while (clock.ElapsedMilliseconds < until)
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                moves++;
                try { if (plain) Directory.Move(desk.Folder, desk.Folder + " moved"); else desk.MoveFolder(desk.Folder + " moved"); }
                catch (IOException) { var who = Holders.In(desk.Folder); refused++; Log($"refused {clock.ElapsedMilliseconds - (until - 400)} ms after the turn: {string.Join(", ", who)}"); continue; }
                Directory.Move(desk.Folder + " moved", desk.Folder);
                Thread.Sleep(2);
            }
            // The same files, that nobody but this has to do with.
            string alone = desk.Folder + " alone";
            Directory.CreateDirectory(alone);
            foreach (string f in Directory.GetFiles(desk.Folder)) try { File.Copy(f, Path.Combine(alone, Path.GetFileName(f))); } catch (IOException) { }
            int others = 0, othersRefused = 0;
            until = clock.ElapsedMilliseconds + 400;
            while (clock.ElapsedMilliseconds < until)
            {
                others++;
                try { Directory.Move(alone, alone + " moved"); } catch (IOException) { var who = Holders.In(alone); othersRefused++; Log($"copy refused: {string.Join(", ", who)}"); continue; }
                Directory.Move(alone + " moved", alone);
                Thread.Sleep(2);
            }
            Log($"copy: {others} moves, {othersRefused} refused");
            Log($"{(plain ? "plain" : "while no stand-in writes")}: {moves} moves, {refused} refused");
        }
        finally { if (Environment.GetEnvironmentVariable("AHS_MEASURED") is { Length: > 0 } file) File.AppendAllLines(file + ".folder.txt", log); }
    });

    [Fact]
    public void Nothing_is_named_for_a_project_without_plugins_or_one_that_was_saved_as_another() => Ui.Run(() =>
    {
        SaidAtTheNextStart();
        // Its only plug-in was taken out again, and the file of the devices with it.
        var desk = new Desk();
        desk.AddEffect("snare", "Pro-Q 3", S0);
        desk.OpenWindow("snare");
        desk.Turn("snare", S1, asked: "tell");
        File.Delete(Path.Combine(desk.Folder, ChainFile.DefaultName));
        desk.Dispose();
        Assert.Empty(SaidAtTheNextStart());
        // One that never had any, and whose folder goes.
        desk = new Desk();
        Directory.Move(desk.Folder, desk.Folder + " moved");
        desk.Dispose();
        Assert.Empty(SaidAtTheNextStart());
        Assert.False(Directory.Exists(desk.Folder));
        // The copy has them, and the first one too.
        desk = Open();
        desk.Turn("snare", S1, asked: "tell");
        var job = desk.Studio.SaveAs("Copy");
        Ui.Until(() => job.Finished, "the copy", 60);
        desk.Dispose();
        Assert.Empty(SaidAtTheNextStart());
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]                          // the message about the crash was there to be read
    public void Settings_that_went_with_the_plugin_process_are_named_at_the_next_start_unless_that_was_said(bool said) => Ui.Run(() =>
    {
        SaidAtTheNextStart();
        var desk = Open();
        desk.Turn("snare", S1, asked: "tell");
        _ = desk.Studio.Plugins.Host.CallAsync(Ops.DebugCrash, null, TimeSpan.FromSeconds(10)).ContinueWith(t => t.Exception);
        if (said) Ui.Until(() => desk.Said.Any(s => s.EndsWith("Settings restored: Pro-Q 3 (Snare) as it was opened.")), "the message about the crash");
        else Assert.True(SpinWait.SpinUntil(() => !desk.Studio.Plugins.JustTouched(desk.Folder), TimeSpan.FromSeconds(10)));      // and nothing is shown meanwhile
        desk.Dispose();
        Assert.Equal(said ? [] : ["Plug-in settings not saved when AHS closed: Pro-Q 3 (Snare) in Song."], SaidAtTheNextStart());
        Assert.Equal(S0, desk.Saved("snare"));
    });

    [Fact]
    public void Another_project_opens_and_the_one_before_has_what_was_just_turned() => Ui.Run(() =>
    {
        using var desk = Open();
        using var other = new Desk();
        desk.Turn("snare", S1, asked: "tell");
        var next = other.Project;
        desk.Studio.State.Session = next;
        desk.Studio.Watch(new OpenJob(next.AudioPath) { Finished = true });
        Ui.Until(() => desk.HostLog().Contains("closed snare/d1"), "the closed window");
        Ui.Until(() => desk.Saved("snare") == S1, "the settings");
        Assert.False(desk.Studio.Plugins.HasWindows(desk.Folder));
        Ui.Pump(400);
        Assert.False(desk.Studio.History.CanUndo);          // that was the other one's
    });

    [Fact]
    public void Save_as_copies_what_was_just_turned() => Ui.Run(() =>
    {
        using var desk = Open();
        desk.Turn("snare", S1, asked: "tell");
        var job = desk.Studio.SaveAs("Copy");
        string copy = Path.Combine(desk.Studio.State.ProjectsRoot, "Copy", ChainFile.DefaultName);
        Assert.Equal(S1, ChainFile.Load(copy).Of("snare").Devices[0].State);
        Ui.Until(() => job.Finished, "the copy to open", 60);
    });

    [Fact]
    public void One_that_keeps_its_settings_to_itself_is_named_and_the_last_ones_stay() => Ui.Run(() =>
    {
        using var desk = Open();
        Turn(desk, "snare", S1);
        desk.Turn("snare", null);
        Ui.Until(() => desk.Said.Contains("Pro-Q 3 (Snare) gives no settings. The last saved ones stay."), "the message");
        Assert.Equal(S1, desk.Saved("snare"));
    });
}

/// <summary>For measuring only: which processes have something open in a folder.</summary>
internal static class Holders
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern nint CreateFileW(string name, uint access, uint share, nint security, uint how, uint flags, nint template);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [System.Runtime.InteropServices.DllImport("ntdll.dll")] private static extern int NtQueryInformationFile(nint file, nint[] status, nint[] information, int length, int what);

    public static List<string> In(string folder)
    {
        var found = new List<string>();
        foreach (string path in Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories).Prepend(folder))
        {
            nint file = CreateFileW(path, 0x80, 7, 0, 3, 0x02000000, 0);
            if (file == -1) continue;
            var ids = new nint[64];
            int status = NtQueryInformationFile(file, new nint[2], ids, ids.Length * nint.Size, 47);      // the processes that use it
            CloseHandle(file);
            int count = (int)ids[0];
            for (int i = 1; status == 0 && i <= count && i < ids.Length; i++)
                if (ids[i] != Environment.ProcessId || count > 1)
                    try { using var p = System.Diagnostics.Process.GetProcessById((int)ids[i]); found.Add($"{Path.GetFileName(path)} by {p.ProcessName}"); } catch (ArgumentException) { found.Add($"{Path.GetFileName(path)} by one that ended"); }
        }
        return found;
    }
}
