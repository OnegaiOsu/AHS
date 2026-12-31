using System.Runtime.InteropServices;
using System.Text;
using AHS.Plugins;

namespace AHS.PluginHost.Tests;

/// <summary>
/// Plug-ins and their windows in the host, from being opened to being taken away: the plug-in's part of a window goes before the window,
/// that before the plug-in, and none of it while something of the plug-in is under way.
/// </summary>
[Collection("NativeSeams")]
public sealed class PluginWindowTests : IDisposable
{
    private readonly Rig _rig = new();
    public void Dispose() => _rig.Dispose();

    private static StandInComponent One(int number) => StandIn.All[number];
    private static string Log => string.Join("; ", StandIn.Log);
    private static bool Said(string what) => StandIn.Log.Contains(what);

    /// <summary>What was done after this, without the files.</summary>
    private static string After(string what) => string.Join("; ", StandIn.Log.SkipWhile(l => l != what).Skip(1).Where(l => !l.StartsWith("file", StringComparison.Ordinal)));

    private void Live(params LiveDevice[] devices)
    {
        _rig.Get(Ops.LiveOpen, new LiveOutput("offline"));
        Rig.Done(_rig.Load(devices), "the arrangement");
    }

    private void Window(string device, bool live = true) => Rig.Done(_rig.Open(device, live: live), "the window");

    /// <summary>What a window can be closed by.</summary>
    public enum By { ItsX, TheApp, AnotherProgram }

    private void Close(string device, int number, By by)
    {
        if (by == By.TheApp) _rig.Get(Ops.CloseEditor, new EditorKey($"key/{device}"));
        else if (by == By.ItsX) Rig.PressX(One(number));
        else Rig.Message(One(number).Holder, 0x0010);               // WM_CLOSE
    }

    /// <summary>The settings told, in order.</summary>
    private List<string> Settings() =>
        [.. _rig.Events.Where(e => (string?)e["event"] == Ops.SettingsChanged).Select(e => Encoding.ASCII.GetString(Convert.FromBase64String((string)e["state"]!)))];

    private static StandInView MenuOpens(int number)
    {
        var view = One(number).View!;
        Rig.Message(view.Handle, StandInView.Menu);
        Rig.Until(() => view.MenuOpen, "the menu");
        return view;
    }

    [Theory]
    [InlineData(By.ItsX)]
    [InlineData(By.TheApp)]
    [InlineData(By.AnotherProgram)]
    public void A_window_is_taken_apart_from_the_inside(By by)
    {
        Window("a", live: false);
        Close("a", 1, by);
        Rig.Until(() => _rig.Told(Ops.EditorClosed) == 1 && Log.Contains("gone"), "the window closes");
        Assert.Equal("1 window taken; 1 window through; 1 gone", After("1 window opened"));
        Assert.False(IsWindow(One(1).Holder));
        Window("a", live: false);                       // and it opens again
        Assert.True(Said("2 window opened"));
    }

    [Theory]
    [InlineData("#ababab #0c0c0c", "#ABABAB")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("grey", null)]
    [InlineData("#xyzxyz #0c0c0c", null)]
    public void Its_title_bar_has_the_themes_colours_when_the_theme_has_some(string? said, string? bar)
    {
        string? before = Environment.GetEnvironmentVariable("AHS_TITLE_BAR");
        Environment.SetEnvironmentVariable("AHS_TITLE_BAR", said);
        try
        {
            Window("a", live: false);
            (Color Bar, Color Text)? shown = null;
            using var looked = new ManualResetEventSlim();
            _rig.Thread.Post(() => { shown = Application.OpenForms.OfType<EditorWindow>().Single().TitleBar; looked.Set(); });
            Assert.True(looked.Wait(10_000));
            // Windows 10 has no colours for it.
            Assert.Equal(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? bar : null, shown is { } s ? ColorTranslator.ToHtml(s.Bar) : null);
        }
        finally { Environment.SetEnvironmentVariable("AHS_TITLE_BAR", before); }
    }

    [Fact]
    public void Playbacks_plug_in_stays_when_its_window_closes()
    {
        Live(_rig.Device("a"));
        Window("a");
        Rig.PressX(One(1));
        Rig.Until(() => !IsWindow(One(1).Holder), "the window closes");
        Window("a");
        Assert.Equal("1 window taken; 1 window through; 1 asked for a window; 1 window opened", After("1 window opened"));
        Rig.Done(_rig.Load(), "its device is removed");             // with the window open
        Rig.Until(() => Said("1 gone"), "it goes");
        Assert.EndsWith("1 window taken; 1 window through; 1 gone", Log);
        Assert.Equal(2, _rig.Told(Ops.EditorClosed));
    }

    [Fact]
    public void A_device_removed_while_its_plug_in_has_a_menu_open_goes_once_that_is_closed()
    {
        Live(_rig.Device("a"));
        Window("a");
        var view = MenuOpens(1);
        Rig.Done(_rig.Load(_rig.Device("b")), "the arrangement, whatever the menu does");
        Assert.True(Said("2 created"));
        Thread.Sleep(300);
        Assert.DoesNotContain("gone", Log);
        Assert.DoesNotContain("taken", Log);
        view.MenuClosed = true;
        Rig.Until(() => Log.Contains("gone"), "it goes");
        Assert.Equal("1 window taken; 1 window through; 1 gone", After("1 menu closes INSIDE"));
        Assert.False(IsWindow(One(1).Holder));
    }

    [Theory]
    [InlineData(By.ItsX)]
    [InlineData(By.TheApp)]
    [InlineData(By.AnotherProgram)]
    public void A_window_closed_while_its_menu_is_open_goes_once_that_is_closed(By by)
    {
        Live(_rig.Device("a", ""));
        Window("a");
        var view = MenuOpens(1);
        Close("a", 1, by);                          // the app does not wait for the menu
        Thread.Sleep(300);
        Assert.DoesNotContain("taken", Log);
        Assert.Equal(0, _rig.Told(Ops.EditorClosed));
        view.MenuClosed = true;
        Rig.Until(() => _rig.Told(Ops.EditorClosed) == 1, "it closes");
        Rig.Until(() => Said("1 window through"), "it closes");
        Assert.Equal("1 window taken; 1 window through", After("1 menu closes INSIDE"));
    }

    [Fact]
    public void A_window_asked_for_again_while_it_waits_to_close_stays()
    {
        Live(_rig.Device("a"));
        Window("a");
        var view = MenuOpens(1);
        _rig.Get(Ops.CloseEditor, new EditorKey("key/a"));
        Window("a");
        view.MenuClosed = true;
        Rig.Until(() => !view.MenuOpen, "the menu closes");
        Thread.Sleep(300);
        Assert.DoesNotContain("taken", Log);
    }

    [Fact]
    public void A_window_is_not_opened_again_in_the_middle_of_its_closing()
    {
        Live(_rig.Device("a"));
        Window("a");
        StandIn.OnRemove = _ => StandIn.Loop(300);
        Rig.PressX(One(1));
        Rig.Until(() => Log.Contains("window taken"), "it closes");
        Window("a");
        Assert.Equal("1 window taken; 1 window through; 1 asked for a window; 1 window opened", After("1 window opened"));
    }

    [Fact]
    public void An_arrangement_is_not_lined_up_again_in_the_middle_of_loading_the_next()
    {
        Live(_rig.Device("a"));
        // The third one lets messages in as it is made, and the first has a new latency just then.
        StandIn.OnCreate = plugin => { if (plugin.Number != 3) return; One(1).NewLatency(100); StandIn.Loop(200); };
        Rig.Done(_rig.Load(_rig.Device("a"), _rig.Device("b"), _rig.Device("c")), "the arrangement");
        Rig.Until(() => _rig.Plugins.Live.State().PluginLatencyFrames == 100, "it is lined up afterwards");
        Thread.Sleep(100);
        Assert.DoesNotContain("gone", Log);
        Assert.NotNull(_rig.Plugins.Live.InstanceOf("lane", "b"));
    }

    [Fact]
    public void A_dialog_as_a_window_opens_does_not_stop_the_app()
    {
        Live(_rig.Device("a"));
        using var answered = new ManualResetEventSlim();
        StandIn.OnAttach = _ => StandIn.Loop(() => answered.IsSet);
        var opening = _rig.Open("a");
        Rig.Until(() => Said("1 window opened"), "it opens");
        // The app plays on, and a second click on the device does not open a second window on the same plug-in.
        Rig.Done(_rig.Load(_rig.Device("a"), _rig.Device("b")), "the arrangement, whatever the dialog does");
        Assert.True((bool)Rig.Done(_rig.Open("a"), "the second click")!["reused"]!);
        Assert.False(opening.IsCompleted);
        answered.Set();
        Rig.Done(opening, "the window");
        Assert.Equal(1, StandIn.Log.Count(l => l.Contains("asked for a window")));
    }

    /// <summary>A plug-in that asks something as it is made, in the middle of an arrangement. It is answered as this is disposed.</summary>
    private ManualResetEventSlim Asks(int number)
    {
        var answered = new ManualResetEventSlim();
        StandIn.OnCreate = plugin => { if (plugin.Number == number) { StandIn.Loop(() => answered.IsSet); plugin.Say("answered"); } };
        return answered;
    }

    [Fact]
    public void A_dialog_while_an_arrangement_loads_lets_no_other_one_begin()
    {
        Live(_rig.Device("a"));
        Window("a");
        using var answered = Asks(2);
        var first = _rig.Load(_rig.Device("a"), _rig.Device("b"));
        Rig.Until(() => Said("2 created"), "the dialog");
        var second = _rig.Load(_rig.Device("c"));
        var window = _rig.Open("c");
        // What does not touch playback's plug-ins does not wait for the answer: its settings are kept, a window closes, the state is there.
        _rig.Get(Ops.KeepSettings, new KeepSettingsArgs());
        _rig.Get(Ops.CloseEditor, new EditorKey("key/a"));
        _rig.Get(Ops.Hello);
        Thread.Sleep(1500);
        Assert.False(first.IsCompleted || second.IsCompleted || window.IsCompleted);
        Assert.False(Said("3 created"));
        answered.Set();
        Rig.Done(first, "the first");
        Rig.Done(second, "the second");
        Rig.Done(window, "the window");
        Assert.Equal((null, null), (_rig.Plugins.Live.InstanceOf("lane", "a"), _rig.Plugins.Live.InstanceOf("lane", "b")));
        Assert.NotNull(_rig.Plugins.Live.InstanceOf("lane", "c"));
        Assert.True(Said("3 window opened"));
        Rig.Until(() => Said("1 gone") && Said("2 gone"), "the others go");
        Assert.DoesNotContain("BEFORE", Log);
    }

    [Fact]
    public void The_app_can_end_with_a_dialog_open_while_an_arrangement_loads()
    {
        _rig.Get(Ops.LiveOpen, new LiveOutput("offline"));
        using var answered = Asks(1);
        var load = _rig.Load(_rig.Device("a"));
        Rig.Until(() => Said("1 created"), "the dialog");
        _rig.Get(Ops.LiveClose);
        Assert.False(load.IsCompleted);
        Assert.True(_rig.Plugins.Live.State().Open);             // it closes after the load, not under it
        answered.Set();
        Rig.Done(load, "the arrangement");
        Rig.Until(() => Said("1 gone"), "it closes");
        Assert.False(_rig.Plugins.Live.State().Open);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_plug_in_without_a_window_is_let_go_again(bool live)
    {
        if (live) Live(_rig.Device("a"));
        StandIn.HasWindow = false;
        Assert.Contains("has no editor window", Assert.ThrowsAny<Exception>(() => Window("a", live)).Message);
        if (live) Assert.False(_rig.Plugins.Live.InstanceOf("lane", "a")!.Plugin.Watched); else Assert.True(Said("1 gone"));
        StandIn.HasWindow = true;
        Window("a", live);
    }

    [Fact]
    public void At_the_end_the_windows_go_first_then_the_plug_ins_and_their_files_are_told()
    {
        Live(_rig.Device("a"));
        Window("a");
        Window("b", live: false);
        _rig.End();
        var last = StandIn.Log.SkipWhile(l => l != "2 window opened").Skip(1).ToList();
        Assert.Equal(["1 window taken", "1 window through", "2 window taken", "2 window through", "2 gone", "1 gone", "file told of the end", "file told of the end"], last);
    }

    [Fact]
    public void A_plug_in_that_refuses_its_settings_is_let_go_again()
    {
        _rig.Get(Ops.LiveOpen, new LiveOutput("offline"));
        Rig.Done(_rig.Load(_rig.Device("a", LeftOutTests.NoSettings)), "the arrangement");
        Assert.Equal("file a; 1 created; 1 gone", Log);
    }

    [Fact]
    public void A_knob_turned_in_a_plug_ins_window_is_told_a_moment_later_and_again_as_it_closes()
    {
        Live(_rig.Device("a"));
        Window("a");
        One(1).View!.Clicked = () => One(1).Turn(0.25);
        Rig.Message(One(1).View!.Handle, StandInView.Click, 1);
        Rig.Until(() => _rig.Told(Ops.SettingsChanged) == 1, "its settings");
        Assert.Contains("0.25", Settings()[0]);
        One(1).View!.Clicked = () => One(1).Turn(0.75);
        Rig.Message(One(1).View!.Handle, StandInView.Click, 1);
        Rig.PressX(One(1));
        Rig.Until(() => _rig.Told(Ops.EditorClosed) == 1, "it closes");
        Assert.Contains("0.75", Settings()[1]);
        // Told before the window is said to be closed: the app knows whose they are.
        Assert.True(_rig.Events.ToList().FindLastIndex(e => (string?)e["event"] == Ops.SettingsChanged) < _rig.Events.ToList().FindIndex(e => (string?)e["event"] == Ops.EditorClosed));
    }

    [Fact]
    public void A_window_opened_before_playback_has_its_device_goes_over_to_playbacks_plug_in()
    {
        Live();
        Window("a");                                        // on a plug-in of its own
        One(1).View!.Clicked = () => One(1).Turn(0.25);
        Rig.Message(One(1).View!.Handle, StandInView.Click, 1);
        Rig.Until(() => One(1).Value == 0.25, "the click");
        Rig.Done(_rig.Load(_rig.Device("b")), "an arrangement without it");
        Assert.False(Said("1 gone"));
        Rig.Done(_rig.Load(_rig.Device("a"), _rig.Device("b")), "one that has it");
        Rig.Until(() => Said("3 window opened"), "the window on playback's");
        Assert.Equal("1 window taken; 1 window through; 1 gone; 3 asked for a window; 3 window opened", After("3 created"));
        Assert.Equal(["0.25"], Settings().Select(s => s[^8..^4]));      // turned a moment before: the app gives it to playback's
        Assert.Equal(0, _rig.Told(Ops.EditorClosed));               // for the app it stayed open
        Rig.Done(_rig.Load(_rig.Device("a"), _rig.Device("b")), "the next one");
        Assert.Equal(1, StandIn.Log.Count(l => l == "3 window opened"));
        Rig.Done(_rig.Load(_rig.Device("b")), "the device is removed");
        Rig.Until(() => Said("3 gone"), "it goes, with its window");
        Assert.Equal(1, _rig.Told(Ops.EditorClosed));
    }

    [Fact]
    public void A_window_that_does_not_open_again_on_playbacks_plug_in_is_told_to_be_closed()
    {
        Live();
        Window("a");
        StandIn.HasWindow = false;
        Rig.Done(_rig.Load(_rig.Device("a")), "the arrangement comes all the same");
        Rig.Until(() => _rig.Told(Ops.EditorClosed) > 0, "the app is told");
        Assert.False(_rig.Plugins.Live.InstanceOf("lane", "a")!.Plugin.Watched);
        StandIn.HasWindow = true;
        Window("a");
        Assert.True(Said("2 window opened"));
    }

    [Fact]
    public void A_window_that_is_about_to_close_does_not_go_over()
    {
        Live();
        Window("a");
        var view = MenuOpens(1);
        _rig.Get(Ops.CloseEditor, new EditorKey("key/a"));
        Rig.Done(_rig.Load(_rig.Device("a")), "the arrangement, whatever the menu does");
        view.MenuClosed = true;
        Rig.Until(() => _rig.Told(Ops.EditorClosed) == 1 && Said("1 gone"), "it closes");
        Thread.Sleep(200);
        Assert.False(Said("2 asked for a window"));
    }

    /// <summary>What is done to an automated knob before its curve is deleted.</summary>
    public enum Before { Nothing, AHand, TheApp, AFailedLoad }

    [Theory]
    [InlineData(Before.Nothing, 0.3)]
    [InlineData(Before.AHand, 0.25)]
    [InlineData(Before.TheApp, 0.6)]
    [InlineData(Before.AFailedLoad, 0.3)]
    public void Deleting_a_curve_puts_the_knob_back_with_its_window_open(Before what, double value)
    {
        var device = _rig.Device("a", StandIn.Settings(0.3));
        void Load(params LiveCurve[] curves) => _rig.Get(Ops.LiveLoad, new LiveArrangement(null, [], [new LiveLane("lane", [device], Curves: [.. curves])], [], [], 4, 10));
        _rig.Get(Ops.LiveOpen, new LiveOutput("offline"));
        var curve = new LiveCurve("a", 1, [0], [0.8], [], 0);
        Load(curve);
        Window("a");
        Rig.Until(() => One(1).Value == 0.8, "the window follows the curve");
        if (what == Before.AHand)
        {
            One(1).View!.Clicked = () => One(1).Turn(0.25);
            Rig.Message(One(1).View!.Handle, StandInView.Click, 1);
            Rig.Until(() => _rig.Told(Ops.KnobMoved) > 0, "the hand");
        }
        else if (what == Before.TheApp)
            _rig.Get(Ops.SetDeviceParameters, new DeviceParametersArgs(device.Path, device.ClassId, device.State, "key/a", new() { [1] = 0.6 }, "lane", "a"));
        else if (what == Before.AFailedLoad)
        {
            int asked = 0;
            _rig.Plugins.Live.Stopped = () => ++asked == 2;         // once its plug-ins are there
            Assert.ThrowsAny<Exception>(() => Load());
            _rig.Plugins.Live.Stopped = null;
            Assert.Equal(0.8, One(1).Value);
        }
        int given = StandIn.Log.Count(l => l.Contains(" has "));
        Load();
        Assert.Equal(value, One(1).Value);
        Thread.Sleep(150);                                          // its window looks at the curves a few times
        Assert.Equal(value, One(1).Value);
        // Only that knob: its settings as a whole would take back what else was turned in the window.
        Assert.Equal(given, StandIn.Log.Count(l => l.Contains(" has ")));
        if (what == Before.AHand) return;                           // told to the app any moment now, with whatever the knob has then
        // Drawn again and deleted again.
        Load(curve);
        Rig.Until(() => One(1).Value == 0.8, "the window follows the curve");
        Load();
        Assert.Equal(value, One(1).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_curve_deleted_together_with_other_settings_says_nothing_after_them(bool window)
    {
        LiveArrangement With(string a, string b, params LiveCurve[] curves) =>
            new(null, [], [new LiveLane("lane", [_rig.Device("a", a), _rig.Device("b", b)], Curves: [.. curves])], [], [], 4, 1000);
        var curve = new LiveCurve("a", 1, [0, 1000], [0, 1], [], 0);        // another value in every block
        var live = _rig.Plugins.Live;
        _rig.Get(Ops.LiveOpen, new LiveOutput("offline"));
        _rig.Get(Ops.LiveLoad, With(StandIn.Settings(0.3), StandIn.Settings(0.1), curve));
        if (window) Window("a");
        _rig.Get(Ops.LivePlay, new LivePlayArgs(1));
        bool over = false;
        var audio = new Thread(() =>
        {
            var block = new float[512];
            while (!Volatile.Read(ref over)) { live.MixerForProbe.Read(block); Thread.Sleep(1); }
        }) { IsBackground = true };
        audio.Start();
        try
        {
            // The second takes its time, while the arrangement that has the curve goes on playing.
            StandIn.OnSettings = p => { if (p.Number == 2) Thread.Sleep(20); };
            bool Follows() => Volatile.Read(ref One(1).Sound) is > 0 and < 0.1;
            for (int round = 1; round <= 10; round++)
            {
                Rig.Until(Follows, "the sound follows the curve");
                if (round % 2 == 0)
                {
                    // One that fails at the second has the first back at its old settings, and its curve goes on.
                    Exception? failed = null;
                    using var tried = new ManualResetEventSlim();
                    _rig.Thread.Post(() =>
                    {
                        try { live.Load(With(StandIn.Settings(0.6), LeftOutTests.NoSettings), strict: true); }
                        catch (Exception e) { failed = e; }
                        tried.Set();
                    }, Touches.Changes);
                    Assert.True(tried.Wait(10_000));
                    Assert.NotNull(failed);
                    Rig.Until(Follows, "the curve goes on after a load that failed");
                    double then = Volatile.Read(ref One(1).Sound);
                    Rig.Until(() => Volatile.Read(ref One(1).Sound) > then, "the curve moves on");
                }
                _rig.Get(Ops.LiveLoad, With(StandIn.Settings(0.6), StandIn.Settings(0.1 + round * 0.01)));
                int blocks = One(1).Blocks;
                Rig.Until(() => One(1).Blocks > blocks + 3, "some more blocks");
                if (window) Thread.Sleep(80);                               // it looks at the curves a few times
                Assert.Equal((0.6, 0.6), (Volatile.Read(ref One(1).Sound), One(1).Value));
                _rig.Get(Ops.LiveLoad, With(StandIn.Settings(0.3), StandIn.Settings(0.1), curve));
            }
        }
        finally { Volatile.Write(ref over, true); audio.Join(); }
    }

    [Fact]
    public void What_was_turned_a_moment_ago_is_done_with_before_other_settings_come()
    {
        Live(_rig.Device("a", StandIn.Settings(0.1)));
        Window("a");
        _rig.Thread.Post(() => One(1).Turn(0.25));
        Rig.Done(_rig.Load(_rig.Device("a", StandIn.Settings(0.5))), "an undo right after it");
        string sound = Path.GetTempFileName();
        try { _rig.Get(Ops.LiveBounce, new LiveBounceArgs(0, 0.05, sound)); }
        finally { File.Delete(sound); }
        Assert.True(Said("1 has 0.5"));
        Assert.DoesNotContain("GONE", Log);
        // Its first settings came before it ran at all.
        Assert.Equal((0, true), (One(1).BlocksAtSettings[0], One(1).BlocksAtSettings[^1] > 0));
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint window);
}
