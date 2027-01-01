using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.VisualTree;
using AHS.Core.Audio;
using AHS.Core.Automation;
using AHS.Core.Effects;
using AHS.Core.IO;
using AHS.Desktop.Timeline;
using AHS.Osu;
using AHS.Plugins;
using AHS.Server;
using ParameterInfo = AHS.Plugins.ParameterInfo;

namespace AHS.Desktop.Tests;

/// <summary>What the window's own thread does not do: look at files and work out curves again and again while the song plays, and read big files.</summary>
public sealed class QuietWindowTests
{
    private static string PathOf(Desk d, string name) => Path.Combine(d.Folder, name);

    /// <summary>What this thread has made meanwhile, bytes.</summary>
    private static long Made(Action work)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        work();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    // ---- A plug-in's open knob list ------------------------------------------------------------------

    /// <summary>The list of a plug-in with so many knobs, all shown, in a window of its own.</summary>
    private static ParameterPanel Knobs(Desk d, int count)
    {
        d.AddEffect("kick", "Pro-Q 3");
        var shelf = d.Studio.Parameters.Of("kick", "d1");
        (shelf.Open, shelf.All) = (true, true);
        // By the name of one of the app's own: no plug-in is asked for its knobs.
        var panel = new ParameterPanel(d.Studio, "kick", Chains.Load(d.Project).Of("kick").Devices[0] with { Path = "native:test" }, () => d.Timeline, () => 1500);
        shelf.List = [.. Enumerable.Range(0, count).Select(i => new ParameterInfo((uint)i, $"Knob {i}", "", 0, 0.5, 0.5, true, "50 %"))];
        new Window { Width = 1100, Height = 400, Content = panel }.Show();
        panel.Fill();
        Ui.Pump(50);
        Assert.Equal(count, panel.Rows.Items.Count);
        return panel;
    }

    /// <summary>What the list shows of the curves now.</summary>
    private static Dictionary<uint, double> Playing(ParameterPanel panel, double time)
    {
        panel.Rows.Follow(time);
        return (Dictionary<uint, double>)typeof(ParameterRows).GetField("_playing", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel.Rows)!;
    }

    private static void Close(ParameterPanel panel) { ((Window)TopLevel.GetTopLevel(panel)!).Close(); Ui.Pump(); }

    [Fact]
    public void An_open_knob_list_looks_at_no_file_while_the_song_plays() => Ui.Run(() =>
    {
        using var d = new Desk();
        var panel = Knobs(d, 50);
        d.Studio.History.Stop();
        d.PutCurve("kick", "d1:3", new AutomationPoint(0, 0), new AutomationPoint(10, 1));
        Assert.Equal(0.5, Playing(panel, 5)[3]);
        // Out of its sight: whoever looks finds no automation.
        string file = PathOf(d, AutomationFile.DefaultName);
        File.Move(file, file + ".away");
        try { Assert.Equal(0.6, Playing(panel, 6).GetValueOrDefault(3u)); }
        finally { File.Move(file + ".away", file); }
        Close(panel);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_frame_costs_next_to_nothing_with_thousands_of_knobs(bool automated) => Ui.Run(() =>
    {
        using var d = new Desk();
        var panel = Knobs(d, 3000);
        if (automated) d.PutCurve("kick", "d1:3", new AutomationPoint(0, 0), new AutomationPoint(100, 1));
        Playing(panel, 0);
        var clock = Stopwatch.StartNew();
        long each = Made(() => { for (int i = 1; i <= 50; i++) panel.Rows.Follow(i * 0.016); }) / 50;
        Console.WriteLine($"knob list, 3000 knobs, {(automated ? "one" : "none")} automated: {each} bytes and {clock.Elapsed.TotalMilliseconds / 50:0.000} ms a frame");
        Assert.InRange(each, 0, 2000);
        Close(panel);
    });

    [Fact]
    public void Whatever_happens_to_a_curve_shows_in_the_list_at_once() => Ui.Run(() =>
    {
        using var d = new Desk();
        var panel = Knobs(d, 50);
        var history = d.Studio.History;
        history.Reset();
        Assert.Empty(Playing(panel, 5));
        void Put(string knob, params AutomationPoint[] points) { history.Commit(); d.PutCurve("kick", knob, points); d.Studio.Changed(); }
        Put("d1:3", new AutomationPoint(0, 0), new AutomationPoint(10, 1));
        Assert.Equal(0.5, Playing(panel, 5)[3]);
        Put("d1:3", new AutomationPoint(0, 1), new AutomationPoint(10, 0));
        Assert.Equal(0.8, Playing(panel, 2)[3]);
        Put("d1:7", new AutomationPoint(0, 0.25));
        Assert.Equal((0.8, 0.25), (Playing(panel, 2)[3], Playing(panel, 2)[7]));
        // By hand: the curve does not play.
        AutomationEndpoints.SetOverride(d.Project, AutomationFile.DeviceKeyOf("kick", "d1:7"), true);
        Assert.Equal([3u], Playing(panel, 2).Keys);
        AutomationEndpoints.SetOverride(d.Project, AutomationFile.DeviceKeyOf("kick", "d1:7"), false);
        Put("d1:3");
        Assert.Equal([7u], Playing(panel, 2).Keys);
        Assert.True(history.Undo());
        Assert.Equal(0.8, Playing(panel, 2)[3]);
        // Back to before the first: there is no file any more.
        while (history.Undo()) { }
        Assert.Empty(Playing(panel, 2));
        while (history.Redo()) { }
        Assert.Equal([7u], Playing(panel, 2).Keys);
        Close(panel);
    });

    // ---- The boxes of automated controls --------------------------------------------------------------

    [Fact]
    public void A_box_is_drawn_again_only_when_its_value_is_another() => Ui.Run(() =>
    {
        int drawn = 0;          // its text is asked for at each drawing
        var box = new DragBox(0.5, 0, 1, 0, 0.01, v => { drawn++; return v.ToString("0.00"); }, DragBox.PanFill, "A knob");
        var window = new Window { Width = 200, Height = 100, Content = box };
        window.Show();
        Ui.Pump(50);
        int before = drawn;
        Assert.True(before > 0);
        for (int i = 0; i < 20; i++) { box.Show(0.5); Ui.Pump(); }
        Assert.Equal(before, drawn);
        for (int i = 1; i <= 20; i++) { box.Show(0.5 + i * 0.01); Ui.Pump(); }
        Assert.Equal(before + 20, drawn);
        // The dot of its automation is part of the picture.
        box.Automation = DragBox.Automated.On;
        Ui.Pump();
        Assert.Equal(before + 21, drawn);
        window.Close();
    });

    /// <summary>A curve's points that count how often they are asked for.</summary>
    private sealed class Counted(IReadOnlyList<AutomationPoint> points) : IReadOnlyList<AutomationPoint>
    {
        public int Asked;
        public AutomationPoint this[int i] { get { Asked++; return points[i]; } }
        public int Count => points.Count;
        public IEnumerator<AutomationPoint> GetEnumerator() => points.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void Each_curve_is_worked_out_once_a_frame() => Ui.Run(() =>
    {
        using var d = new Desk();
        d.PutChain("kick", new LaneChain([new ChainDevice("d1", "native:filter", "", "Filter", "AHS", BuiltInEffect.Of("native:filter")!.DefaultState)]));
        for (int i = 0; i < 3; i++) d.PutCurve("kick", $"d1:{i}", [.. Enumerable.Range(0, 40).Select(t => new AutomationPoint(t, t % 2))]);
        d.Timeline.SelectTrack("kick");
        d.Window.ProjectView!.Detail.Show(device: true);
        Ui.Pump(300);
        var links = d.Seen<DeviceView>().Single().Links!;
        Assert.Equal(3, links.Controls.Count);
        var curves = AutomationFile.Shared(PathOf(d, AutomationFile.DefaultName)).Devices["kick"];
        var counted = new List<Counted>();
        foreach (string key in curves.Keys.ToList()) { counted.Add(new(curves[key].Points)); curves[key] = curves[key] with { Points = counted[^1] }; }
        foreach (var curve in curves.Values) curve.Curve.DeviceAt(12.25, curve.Default);
        int once = counted.Sum(c => c.Asked);
        links.Follow(12.25);
        Assert.Equal(2 * once, counted.Sum(c => c.Asked));
    });

    // ---- The watch for undo ----------------------------------------------------------------------------

    /// <summary>A text that is as long as it says, with nothing in it twice.</summary>
    private static string Filler(int length) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(length * 3 / 4));

    [Fact]
    public void The_window_goes_on_while_the_watch_waits_for_a_file() => Ui.Run(() =>
    {
        using var d = new Desk();
        string path = PathOf(d, "clips.json"), made = path + ".made";
        AtomicFile.WriteAllText(path, "{}");
        d.Studio.History.Reset();
        File.Copy(path, made);
        // A save that takes its time in the instant the old file is gone.
        using var gone = new ManualResetEventSlim();
        var replace = typeof(AtomicFile).GetMethod("Replace", BindingFlags.Static | BindingFlags.NonPublic, [typeof(string), typeof(string), typeof(Action<string, string>)])!;
        var save = Task.Run(() => replace.Invoke(null, [made, path, (Action<string, string>)((from, to) => { File.Delete(to); gone.Set(); Thread.Sleep(4000); File.Move(from, to); })]));
        Assert.True(gone.Wait(TimeSpan.FromSeconds(10)));
        double longest = 0;
        for (var all = Stopwatch.StartNew(); all.ElapsedMilliseconds < 1500;)
        {
            var one = Stopwatch.StartNew();
            Ui.Pump();
            longest = Math.Max(longest, one.Elapsed.TotalMilliseconds);
            Thread.Sleep(5);
        }
        Console.WriteLine($"undo watch, a file held for 4 s: the window stood still for {longest:0} ms at most");
        Assert.InRange(longest, 0, 1500);
        Ui.Until(() => save.IsCompletedSuccessfully, "the save");
        d.Studio.History.Commit();
        Assert.False(d.Studio.History.CanUndo);
    });

    [Fact]
    public void A_big_file_that_changed_is_not_read_on_the_windows_thread() => Ui.Run(() =>
    {
        using var d = new Desk();
        var history = d.Studio.History;
        history.Reset();
        const int size = 30 << 20;
        AtomicFile.WriteAllText(PathOf(d, "automation.json"), $"{{\"filler\":\"{Filler(size)}\"}}");
        double longest = 0;
        long made = Made(() => Ui.Until(() =>
        {
            var one = Stopwatch.StartNew();
            Ui.Pump();
            longest = Math.Max(longest, one.Elapsed.TotalMilliseconds);
            return history.Taken.Memory > size / 2;
        }, "the step with the big file", 60));
        Console.WriteLine($"undo watch, a changed file of 30 MB: the window's thread made {made >> 20} MB and stood still for {longest:0} ms at most");
        Assert.InRange(made, 0, size / 2);
        Assert.True(history.Undo());
        Assert.False(File.Exists(PathOf(d, "automation.json")));
    });

    /// <summary>An edit of two files, one after the other, by its number.</summary>
    private static void Edit(Desk d, int number, int size = 1000, int between = 0)
    {
        AtomicFile.WriteAllText(PathOf(d, "automation.json"), FormattableString.Invariant($"{{\"pans\":{{\"kick\":{number / 1000.0}}},\"filler\":\"{Filler(size)}\"}}"));
        if (between > 0) Thread.Sleep(between);
        AtomicFile.WriteAllText(PathOf(d, "clips.json"), $"{{\"kick\":{{\"gainDb\":{number}}}}}");
    }

    /// <summary>Which edit each of the two files is from (0: from before the first).</summary>
    private static (int Automation, int Clips) There(Desk d) =>
        ((int)Math.Round(AutomationFile.Load(PathOf(d, "automation.json")).Pans.GetValueOrDefault("kick") * 1000), (int)(ClipEndpoints.Load(d.Project).GetValueOrDefault("kick")?.GainDb ?? 0));

    private static Desk ReadyForEdits()
    {
        var d = new Desk();
        Edit(d, 0);
        d.Studio.History.Reset();
        return d;
    }

    [Fact]
    public void Edits_right_after_one_another_are_each_a_step_whatever_the_watch_does_meanwhile() => Ui.Run(() =>
    {
        using var d = ReadyForEdits();
        var (history, random) = (d.Studio.History, new Random(1));
        const int edits = 60;
        for (int i = 1; i <= edits; i++)
        {
            history.Commit();           // as every edit of the project begins
            Edit(d, i, size: 300_000);
            Ui.Pump(i % 7 == 0 ? random.Next(350, 600) : random.Next(0, 40));
        }
        for (int i = edits - 1; i >= 0; i--) { Assert.True(history.Undo()); Assert.Equal((i, i), There(d)); }
        Assert.False(history.Undo());
        for (int i = 1; i <= edits; i++) { Assert.True(history.Redo()); Assert.Equal((i, i), There(d)); }
        Assert.False(history.Redo());
    });

    /// <summary>The window's thread is busy between the two files, for longer than an edit has to be still to count.</summary>
    [Fact]
    public void An_edit_that_takes_long_is_one_step() => Ui.Run(() =>
    {
        using var d = ReadyForEdits();
        var (history, random) = (d.Studio.History, new Random(2));
        const int edits = 5;
        for (int i = 1; i <= edits; i++)
        {
            Edit(d, i, size: 3_000_000, between: 900);
            Ui.Pump(1500 + random.Next(0, 200));
        }
        for (int i = edits - 1; i >= 0; i--) { Assert.True(history.Undo()); Assert.Equal((i, i), There(d)); }
        Assert.False(history.Undo());
    });

    /// <summary>Edits that say nothing to the history, at any time, also as it reads the one before: two may be one step, half of one never.</summary>
    [Fact]
    public void No_step_has_half_an_edit_in_it() => Ui.Run(() =>
    {
        using var d = ReadyForEdits();
        var (history, random) = (d.Studio.History, new Random(3));
        const int edits = 40;
        for (int i = 1; i <= edits; i++)
        {
            Edit(d, i, size: 4_000_000, between: i % 3 == 0 ? random.Next(0, 30) : 0);
            Ui.Pump(random.Next(300, 620));
        }
        int last = edits, steps = 0;
        while (history.Undo())
        {
            var (automation, clips) = There(d);
            Assert.Equal(automation, clips);
            Assert.InRange(automation, 0, last - 1);
            (last, steps) = (automation, steps + 1);
        }
        Console.WriteLine($"{edits} edits, 300 to 620 ms apart: {steps} steps");
        Assert.Equal(0, last);
    });

    [Theory]
    [InlineData(0)]
    [InlineData(350)]
    [InlineData(420)]
    [InlineData(470)]
    [InlineData(520)]
    [InlineData(600)]
    public void Undo_right_after_an_edit_takes_that_edit_back_also_while_it_is_read(int later) => Ui.Run(() =>
    {
        using var d = ReadyForEdits();
        var history = d.Studio.History;
        for (int i = 1; i <= 3; i++)
        {
            Edit(d, i, size: 10_000_000);
            Ui.Pump(later);
            Assert.True(history.Undo());
            Assert.Equal((0, 0), There(d));
            Assert.False(history.CanUndo);
            Assert.True(history.CanRedo);
        }
    });

    [Theory]
    [InlineData(0)]
    [InlineData(400)]
    [InlineData(500)]
    public void Another_project_opened_right_after_an_edit_has_no_step_of_it(int later) => Ui.Run(() =>
    {
        using var d = ReadyForEdits();
        using var other = ReadyForEdits();
        other.Studio.History.Stop();
        var history = d.Studio.History;
        string first = d.Folder;
        Edit(d, 1, size: 10_000_000);
        byte[] edited = File.ReadAllBytes(Path.Combine(first, "automation.json"));
        Ui.Pump(later);
        d.Studio.State.Session = other.Project;
        d.Studio.Show(new OpenJob(other.Project.AudioPath) { Finished = true });
        Ui.Pump(800);
        Assert.False(history.CanUndo);
        Edit(other, 5);
        Ui.Until(() => history.CanUndo, "the edit of the other project");
        Ui.Pump(800);
        Assert.True(history.Undo());
        Assert.Equal((0, 0), There(other));
        Assert.False(history.Undo());
        Assert.Equal(edited, File.ReadAllBytes(Path.Combine(first, "automation.json")));
    });

    // ---- The clip view's sample ------------------------------------------------------------------------

    private static string Sound(string name, int seconds, float level)
    {
        string file = Path.Combine(Ui.Root, name);
        AudioFile.WriteWav(file, new AudioBuffer(44100, [[.. Enumerable.Range(0, seconds * 44100).Select(i => i % 100 == 0 ? level : 0)]]));
        return file;
    }

    [Fact]
    public void A_big_sample_is_not_read_on_the_windows_thread() => Ui.Run(() =>
    {
        string file = Sound("quiet big.wav", 120, 0.5f);
        var clock = Stopwatch.StartNew();
        long made = Made(() => new SampleBox(file, new SampleTrim()));
        Console.WriteLine($"a sample of 120 s: the window's thread made {made >> 10} KB in {clock.Elapsed.TotalMilliseconds:0.0} ms");
        Assert.InRange(made, 0, 1 << 20);
    });

    [Fact]
    public void The_sample_of_the_track_clicked_last_shows_also_when_an_earlier_one_is_read_later() => Ui.Run(() =>
    {
        string big = Sound("quiet last big.wav", 200, 0.5f), other = Sound("quiet last other.wav", 100, 0.5f), small = Sound("quiet last small.wav", 1, 0.5f);
        using var d = new Desk(project: r => { r.LaneSamples["kick"] = [big]; r.LaneSamples["snare"] = [other]; r.LaneSamples["hat"] = [small]; });
        d.Window.ProjectView!.Detail.Show(device: false);
        SampleBox Box() => d.Seen<SampleBox>().Single();
        foreach (var (clicks, ms) in new (string[] Clicks, int Ms)[] { (["kick", "snare", "hat"], 1000), (["hat", "kick", "snare"], 100_000), (["snare", "hat", "kick"], 200_000), (["kick", "snare", "kick", "snare", "hat"], 1000) })
        {
            foreach (string lane in clicks) { d.Timeline.SelectTrack(lane); Ui.Pump(); }
            Ui.Until(() => Box().Measured, "the sample clicked last");
            Assert.Equal(ms, Box().Readout().EndMs, 3);
            Ui.Pump(600);           // the others are read by now
            Assert.Equal(ms, Box().Readout().EndMs, 3);
        }
    });

    [Fact]
    public void A_sample_that_changed_on_the_disk_shows_its_new_wave_and_one_that_is_gone_none() => Ui.Run(() =>
    {
        static string Says(SampleBox box) => (string)typeof(SampleBox).GetField("_nothing", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(box)!;
        string file = Sound("quiet changes.wav", 1, 0.5f);
        var box = new SampleBox(file, new SampleTrim());
        Ui.Until(() => box.Measured, "the sample");
        Assert.Equal(1000, box.Readout().EndMs, 3);
        // Looked at again: there at once.
        Assert.Equal(1000, new SampleBox(file, new SampleTrim()).Readout().EndMs, 3);
        Sound("quiet changes.wav", 2, 0.5f);
        box = new SampleBox(file, new SampleTrim());
        Ui.Until(() => Math.Abs(box.Readout().EndMs - 2000) < 0.01, "the sample as it is now");
        File.WriteAllText(file, "no sound");
        box = new SampleBox(file, new SampleTrim());
        Ui.Until(() => Says(box) == "Can't be read", "the word that it can't be read");
        File.Delete(file);
        box = new SampleBox(file, new SampleTrim());
        Ui.Until(() => Says(box) == "No sample", "the word that there is none");
        Assert.Equal((0, 0, 0), box.Readout());
        Assert.Equal("No sample", Says(new SampleBox(null, new SampleTrim())));
    });
}
