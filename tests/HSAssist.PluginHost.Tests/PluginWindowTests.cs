using System.Runtime.InteropServices;
using System.Text;
using HSAssist.Plugins;

namespace HSAssist.PluginHost.Tests;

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

    private static StandInView MenuOpens(int number)
    {
        var view = One(number).View!;
        Rig.Message(view.Handle, StandInView.Menu);
        Rig.Until(() => view.MenuOpen, "the menu");
        return view;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_window_is_taken_apart_from_the_inside(bool byItsX)
    {
        Window("a", live: false);
        if (byItsX) Rig.PressX(One(1)); else _rig.Get(Ops.CloseEditor, new EditorKey("key/a"));
        Rig.Until(() => _rig.Told(Ops.EditorClosed) == 1 && Log.Contains("gone"), "the window closes");
        Assert.Equal("1 window taken; 1 window through; 1 gone", After("1 window opened"));
        Assert.False(IsWindow(One(1).Holder));
        Window("a", live: false);                       // and it opens again
        Assert.True(Said("2 window opened"));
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
    [InlineData(true)]
    [InlineData(false)]
    public void A_window_closed_while_its_menu_is_open_goes_once_that_is_closed(bool byItsX)
    {
        Live(_rig.Device("a", ""));
        Window("a");
        var view = MenuOpens(1);
        if (byItsX) Rig.PressX(One(1)); else _rig.Get(Ops.CloseEditor, new EditorKey("key/a"));      // the app does not wait for the menu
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
        Assert.ThrowsAny<Exception>(() => Rig.Done(_rig.Load(_rig.Device("a", "bm90IGEgYnVuZGxl")), "the arrangement"));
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
        Assert.Contains("0.25", Settings(0));
        One(1).View!.Clicked = () => One(1).Turn(0.75);
        Rig.Message(One(1).View!.Handle, StandInView.Click, 1);
        Rig.PressX(One(1));
        Rig.Until(() => _rig.Told(Ops.EditorClosed) == 1, "it closes");
        Assert.Contains("0.75", Settings(1));
        // Told before the window is said to be closed: the app knows whose they are.
        Assert.True(_rig.Events.ToList().FindLastIndex(e => (string?)e["event"] == Ops.SettingsChanged) < _rig.Events.ToList().FindIndex(e => (string?)e["event"] == Ops.EditorClosed));

        string Settings(int which) => Encoding.ASCII.GetString(Convert.FromBase64String((string)_rig.Events.Where(e => (string?)e["event"] == Ops.SettingsChanged).ElementAt(which)["state"]!));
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
