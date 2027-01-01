using System.Text;
using AHS.Plugins;
using AHS.PluginHost.Live;

namespace AHS.PluginHost.Tests;

/// <summary>What is changed in a plug-in's window is told to the app a moment later, and what nobody changed never is.</summary>
public sealed class SettingsWatchTests
{
    /// <summary>A plug-in with a few numbers as its settings, on a clock of its own.</summary>
    private sealed class Plugin : SettingsWatch.IPlugin
    {
        public byte[] Values = [10, 20, 30, 40];
        /// <summary>What it does to its settings each time it is asked for them.</summary>
        public Action? OnRead;
        /// <summary>Its settings in place of the numbers.</summary>
        public Func<string>? Large;
        public int Reads, TakesMs, SettlesIn;
        public bool Hands = true;
        /// <summary>What it keeps in its controller's half, if anything.</summary>
        public byte[] Controller = [];
        public readonly List<(string State, bool ByApp)> Told = [];
        public readonly List<string> Refusals = [];
        /// <summary>What the app hears, in short: + something was done, ! new settings, - all is told.</summary>
        public string Heard = "";

        public long Now { get; set; } = 1000;
        public bool Busy { get => field || Pressed; set; }
        public bool Pressed { get; set; }
        public bool Automated;
        /// <summary>Its curve, if it has one, is on the last number.</summary>
        public IReadOnlyList<(uint Id, double Value)> Curves => Turned?.Invoke() ?? (Automated ? [(7, Values[3])] : []);
        /// <summary>Other curves in place of that.</summary>
        public Func<IReadOnlyList<(uint Id, double Value)>>? Turned;
        /// <summary>It reports values all the time, whether they are in its settings or not.</summary>
        public bool Reports;
        public int ReportsShown { get; set; }
        public bool Settled(bool wait) => wait || SettlesIn-- <= 0;
        public string Read()
        {
            Reads++;
            Now += TakesMs;
            OnRead?.Invoke();
            return Large?.Invoke() ?? Bundle(Hands ? Values : [], Controller);
        }
        public void Touched(bool on) => Heard += on ? '+' : '-';
        public void Tell(string state, bool byApp) { Told.Add((state, byApp)); Heard += '!'; }
        public void Refused(string why) => Refusals.Add(why);
    }

    /// <summary>Settings as the host saves them: the processor's half, and the controller's.</summary>
    private static string Bundle(byte[] processor, byte[] controller) =>
        Convert.ToBase64String([.. "V3ST"u8, .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(processor.Length), .. processor, .. BitConverter.GetBytes(controller.Length), .. controller]);
    private static string State(params byte[] values) => Bundle(values, []);

    private readonly Plugin _plugin = new();
    private SettingsWatch _watch;
    public SettingsWatchTests() => _watch = new(_plugin, State(10, 20, 30, 40));

    /// <summary>Time goes by, a look every 100 ms.</summary>
    private void Wait(int ms)
    {
        for (int i = 0; i < ms / 100; i++) { _plugin.Now += 100; if (_plugin.Reports) _plugin.ReportsShown++; _watch.Tick(); }
    }

    private void Click(Action? does = null) { _watch.Done(before: true); does?.Invoke(); }

    [Fact]
    public void A_window_that_is_only_looked_at_changes_nothing()
    {
        _plugin.OnRead = () => { _plugin.Values[0]++; _plugin.Values[2] ^= 0x55; };      // automation moves it, or it writes its settings another way each time
        Wait(10_000);
        _plugin.Values[1] = 99;
        Wait(10_000);
        _watch.Left();
        Wait(1000);
        Assert.Equal(1, _plugin.Reads);         // what it had at first; it is not asked for more
        _watch.Now();
        Assert.Empty(_plugin.Told);
        Assert.Equal(1, _plugin.Reads);
    }

    [Fact]
    public void A_change_is_told_once_a_moment_after_the_last_thing_done()
    {
        Wait(1000);
        Click(() => _plugin.Values[1] = 21);
        Wait(1500);
        Click(() => _plugin.Values[1] = 22);
        Wait(1900);
        Assert.Empty(_plugin.Told);
        Wait(200);
        Assert.Equal([(State(10, 22, 30, 40), false)], _plugin.Told);
        Wait(20_000);
        _watch.Now();
        Assert.Single(_plugin.Told);
        Click(() => _plugin.Values[1] = 23);
        Wait(2100);
        Assert.Equal(State(10, 23, 30, 40), _plugin.Told[^1].State);
        Assert.Equal(2, _plugin.Told.Count);
        Assert.Equal("+!-+!-", _plugin.Heard);
    }

    [Fact]
    public void Very_large_settings_are_asked_for_once_and_told_once()
    {
        // The read before it, then one for the click; told by the plug-in's own word that nothing was turned.
        string one = StateStore.Keep(new byte[StateStore.Large]), other = StateStore.Keep([.. new byte[StateStore.Large], 1]);
        string now = one;
        _plugin.Large = () => now;
        _watch = new(_plugin, one);
        Wait(1000);
        Click(() => now = other);
        Wait(3000);
        Assert.Equal(2, _plugin.Reads);
        Assert.Equal([(other, false)], _plugin.Told);
        Click();
        Wait(3000);
        Assert.Equal(3, _plugin.Reads);
        Assert.Single(_plugin.Told);
    }

    [Fact]
    public void A_click_that_changes_nothing_is_no_change()
    {
        Wait(1000);
        Click();
        Wait(3000);
        Assert.Equal(2, _plugin.Reads);
        // Nor is one in a plug-in with a number that moves by itself.
        _plugin.OnRead = () => _plugin.Values[3] += 7;
        for (int i = 0; i < 5; i++) { Click(); Wait(3000); }
        Click();
        _watch.Now();
        Assert.Empty(_plugin.Told);
        Assert.Equal("+-+-+-+-+-+-+-", _plugin.Heard);
        // Something else in it is one.
        Click(() => _plugin.Values[0] = 11);
        Wait(3000);
        Assert.Equal(11, Convert.FromBase64String(Assert.Single(_plugin.Told).State)[12]);
    }

    [Fact]
    public void A_knob_turned_by_hand_counts_also_where_automation_moves_it()
    {
        Wait(1000);
        _plugin.OnRead = () => _plugin.Values[3]++;
        Click(); Wait(3000);
        Assert.Empty(_plugin.Told);
        _plugin.OnRead = null;
        _watch.Done(before: true);
        _watch.Turned();
        _plugin.Values[3] = 200;
        Wait(3000);
        Assert.Equal([(State(10, 20, 30, 200), false)], _plugin.Told);
    }

    [Fact]
    public void It_is_told_at_once_when_another_window_comes_to_the_front()
    {
        Wait(1000);
        Click(() => _plugin.Values[0] = 11);
        _watch.Left();
        _plugin.Busy = true;                    // the button is still down
        Wait(500);
        Assert.Empty(_plugin.Told);
        _plugin.Busy = false;
        _plugin.SettlesIn = 2;                  // playback has not taken the last value yet
        Wait(200);
        Assert.Empty(_plugin.Told);
        Wait(100);
        Assert.Single(_plugin.Told);
        _watch.Left();
        Wait(5000);
        Assert.Single(_plugin.Told);
    }

    [Fact]
    public void Nothing_is_asked_in_the_middle_of_something()
    {
        Wait(1000);
        Click(() => _plugin.Values[0] = 11);
        _plugin.Busy = true;                    // a menu stays open
        Wait(30_000);
        Assert.Equal(1, _plugin.Reads);
        _plugin.Busy = false;
        Wait(1900);
        Assert.Empty(_plugin.Told);
        Wait(200);
        Assert.Single(_plugin.Told);
    }

    [Fact]
    public void Settings_loaded_by_the_app_are_what_a_change_is_measured_against()
    {
        Wait(1000);
        Click(() => _plugin.Values[0] = 11);
        Wait(2100);
        Assert.Single(_plugin.Told);
        // An undo: the plug-in takes them, and says what its knobs are now.
        _plugin.Values = [10, 20, 30, 40];
        _watch.Loaded(State(10, 20, 30, 40));
        _watch.Turned();
        _watch.Says(values: true);
        Wait(10_000);
        _watch.Now();
        Assert.Single(_plugin.Told);
        Click(() => _plugin.Values[0] = 12);
        Wait(2100);
        Assert.Equal(State(12, 20, 30, 40), _plugin.Told[^1].State);
    }

    [Fact]
    public void A_plugin_that_writes_its_settings_another_way_is_not_changed_and_goes_back_to_what_the_project_had()
    {
        _watch = new(_plugin, State(1, 2, 3));            // an older version of it saved these
        Wait(1000);
        Click(); Wait(3000);
        Assert.Empty(_plugin.Told);
        Click(() => _plugin.Values[0] = 11);
        Wait(3000);
        Assert.Equal(State(11, 20, 30, 40), _plugin.Told[^1].State);
        Click(() => _plugin.Values[0] = 10);
        Wait(3000);
        Assert.Equal(State(1, 2, 3), _plugin.Told[^1].State);
    }

    [Fact]
    public void One_that_keeps_its_settings_to_itself_is_told_once_and_asked_again_later()
    {
        Wait(1000);
        _plugin.Hands = false;
        Click(() => _plugin.Values[0] = 11);
        Wait(3000);
        Assert.Equal((0, 1), (_plugin.Told.Count, _plugin.Refusals.Count));
        int reads = _plugin.Reads;
        Wait(20_000);
        Assert.Equal(reads, _plugin.Reads);
        Wait(20_000);
        Assert.Equal(reads + 1, _plugin.Reads);
        _plugin.OnRead = () => throw new InvalidOperationException("no");
        _watch.Now();
        Assert.Equal((0, 1), (_plugin.Told.Count, _plugin.Refusals.Count));
        (_plugin.OnRead, _plugin.Hands) = (null, true);
        _watch.Now();
        Assert.Equal([(State(11, 20, 30, 40), false)], _plugin.Told);
        // And from the start.
        _plugin.OnRead = () => throw new InvalidOperationException("no");
        _watch = new(_plugin, State(11, 20, 30, 40));
        Wait(1000);
        Click(); Wait(3000);
        Assert.Equal(["", "no"], _plugin.Refusals);
        Assert.Single(_plugin.Told);
    }

    [Fact]
    public void A_plugin_without_any_settings_is_no_refusal_until_something_is_turned()
    {
        _plugin.Values = [];
        _watch = new(_plugin, "");
        Wait(1000);
        Click(); Wait(3000);
        Assert.Empty(_plugin.Refusals);
        _watch.Turned();
        Wait(3000);
        Assert.Single(_plugin.Refusals);
        Assert.Empty(_plugin.Told);
    }

    [Fact]
    public void One_that_keeps_everything_in_its_controllers_half_hands_it_over()
    {
        (_plugin.Values, _plugin.Controller) = ([], [1, 2]);
        _watch = new(_plugin, Bundle([], [1, 2]));
        Wait(1000);
        Click(() => _plugin.Controller = [1, 3]);
        _watch.Turned();
        Wait(2100);
        Assert.Equal([(Bundle([], [1, 3]), false)], _plugin.Told);
        Assert.Empty(_plugin.Refusals);
    }

    [Fact]
    public void A_change_that_ends_where_the_project_is_is_none()
    {
        Wait(1000);
        Click(() => _plugin.Values[0] = 11);
        Wait(500);
        Click(() => _plugin.Values[0] = 10);
        _watch.Turned();
        Wait(3000);
        Assert.Empty(_plugin.Told);
    }

    [Fact]
    public void A_preset_that_takes_long_to_load_is_told_when_it_is_there()
    {
        Wait(1000);
        Click();
        Wait(10_000);
        Assert.Empty(_plugin.Told);
        _plugin.Values = [1, 2, 3, 4, 5];
        _watch.Says(values: false);
        Wait(2100);
        Assert.Equal(State(1, 2, 3, 4, 5), Assert.Single(_plugin.Told).State);
        // Long after the last thing done it speaks for itself.
        Wait(SettingsWatch.Later);
        int reads = _plugin.Reads;
        _plugin.Values = [9];
        _watch.Says(values: true);
        Wait(5000);
        Assert.Equal((1, reads), (_plugin.Told.Count, _plugin.Reads));
    }

    [Fact]
    public void Work_without_a_pause_is_saved_all_the_same()
    {
        Wait(1000);
        // A click every second: never two seconds of quiet.
        for (int i = 0; i < 10; i++) { Click(() => _plugin.Values[1]++); Wait(1000); }
        Assert.Equal(State(10, 30, 30, 40), Assert.Single(_plugin.Told).State);
        // One long turn is not: it is told when the hand has let go.
        Turn(() => _plugin.Values[0]++, seconds: 30);
        Assert.Single(_plugin.Told);
        Wait(100);
        Assert.Equal(State(40, 30, 30, 40), _plugin.Told[^1].State);
        Assert.Equal(2, _plugin.Told.Count);
    }

    /// <summary>A knob is held and turned.</summary>
    private void Turn(Action does, int seconds = 1)
    {
        _watch.Done(before: true);
        _watch.Turned();
        _plugin.Pressed = true;
        for (int i = 0; i < seconds; i++) { does(); Wait(1000); }
        _plugin.Pressed = false;
    }

    [Fact]
    public void One_knob_after_the_other_without_a_pause_is_saved_every_15_seconds()
    {
        Wait(1000);
        // The hand is off for a tenth of a second each time, and playback needs that long to take the last value.
        for (int i = 0; i < 100; i++)
        {
            Turn(() => _plugin.Values[1]++);
            _plugin.SettlesIn = 1;
            Wait(100);
        }
        int[] told = [20, .. _plugin.Told.Select(t => (int)Convert.FromBase64String(t.State)[13])];
        Assert.InRange(told.Length, 7, 9);
        Assert.All(told.Zip(told.Skip(1)), next => Assert.InRange(next.Second - next.First, 12, 15));
    }

    [Fact]
    public void What_was_picked_in_a_menu_has_its_time_to_load()
    {
        Wait(1000);
        Click(() => _plugin.Values[0] = 11);
        _plugin.Busy = true;                    // a menu is open for long
        Wait(60_000);
        _plugin.Busy = false;
        Wait(1500);
        _plugin.Values[1] = 99;                 // what was picked is in
        Assert.Empty(_plugin.Told);
        Wait(600);
        Assert.Equal(State(11, 99, 30, 40), Assert.Single(_plugin.Told).State);
    }

    [Fact]
    public void One_that_never_stops_reporting_values_is_saved_all_the_same()
    {
        Wait(1000);
        Click(() => _plugin.Values[1] = 21);
        for (int i = 0; i < 120; i++) { _watch.Says(values: true); Wait(100); }
        Assert.Equal(State(10, 21, 30, 40), Assert.Single(_plugin.Told).State);
    }

    [Fact]
    public void What_automation_turns_is_no_change_and_what_is_done_beside_it_is_one()
    {
        _plugin.Automated = true;
        Wait(1000);
        for (int i = 0; i < 4; i++)
        {
            _plugin.Values[3] += 9;             // the song played on
            Wait(3000);
            Click();
            Wait(3000);
        }
        Assert.Empty(_plugin.Told);
        _plugin.Values[3] += 9;
        Click(() => _plugin.Values[0] = 11);
        Wait(3000);
        Assert.Equal((State(11, 20, 30, _plugin.Values[3]), false), Assert.Single(_plugin.Told));
        // The automated knob itself, by hand.
        Click(() => _plugin.Values[3] = 1);
        _watch.Turned();
        Wait(3000);
        Assert.Equal(State(11, 20, 30, 1), _plugin.Told[^1].State);
        // And a preset, of which the plug-in says only that its values are others.
        Click(() => _plugin.Values[3] = 2);
        _watch.Says(values: true);
        Wait(3000);
        Assert.Equal(State(11, 20, 30, 2), _plugin.Told[^1].State);
    }

    [Fact]
    public void What_a_plugin_turns_by_itself_is_no_change_and_what_a_hand_does_meanwhile_is_one()
    {
        // Its settings are text, and the number that moves is not always as long.
        string mode = "a";
        double own = 0.1, knob = 0.5;
        string Text() => Bundle(Encoding.ASCII.GetBytes(FormattableString.Invariant($"mode={mode} own={own} knob={knob}")), []);
        _plugin.Large = Text;
        _plugin.Reports = true;
        _watch = new(_plugin, Text());
        void Moves(int ms) { for (int i = 0; i < ms / 100; i++) { own = own > 0.9 ? 0.1 : own * 1.37; Wait(100); } }
        Moves(1000);
        for (int i = 0; i < 4; i++) { Click(); Moves(3000); }
        Assert.Empty(_plugin.Told);
        // A turn is saved as soon as ever, and so is what the plug-in says nothing of.
        Click(() => knob = 0.75);
        _watch.Turned();
        Moves(2100);
        Assert.Contains(" knob=0.75", Said());
        Click(() => knob = 0.25);
        Moves(2100);
        Assert.Contains(" knob=0.25", Said());
        Assert.Equal(2, _plugin.Told.Count);
        // Another preset, one of the same name but for its number, a file, a list that gets longer and shorter, and a number that is a word now.
        string[] modes = ["b", "Pad 2", "Pad 3", "C:\\kits\\808 v1\\kick 01.wav", "C:\\kits\\808 v1\\kick 02.wav", "1 2 3", "1 2 3 4", "1 2", "0.5", "off"];
        for (int i = 0; i < modes.Length; i++)
        {
            Click(() => mode = modes[i]);
            Moves(2100);
            Assert.StartsWith($"mode={modes[i]} own=", Said());
            Assert.Equal(3 + i, _plugin.Told.Count);
        }
        // With all that changed, it is still known what moves by itself.
        Click();
        Moves(3000);
        Assert.Equal(2 + modes.Length, _plugin.Told.Count);
        string Said() => Encoding.ASCII.GetString(Convert.FromBase64String(_plugin.Told[^1].State)[12..^4]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void What_comes_late_and_without_a_word_is_saved_with_the_next_click(bool reports)
    {
        _plugin.Reports = reports;
        Wait(1000);
        Click();
        Wait(3000);
        _plugin.Values[1] = 90;
        Wait(1000);
        Click();
        Wait(3000);
        Assert.Equal(State(10, 90, 30, 40), Assert.Single(_plugin.Told).State);
        // The next ones at the same place too, at once or late.
        foreach (byte value in new byte[] { 91, 92, 93 })
        {
            Click(() => _plugin.Values[1] = value);
            Wait(3000);
            Assert.Equal(State(10, value, 30, 40), _plugin.Told[^1].State);
        }
        // It says so, and the click comes before that was heard.
        _plugin.Values[1] = 99;
        _watch.Says(values: true);
        Click();
        Wait(3000);
        Assert.Equal(State(10, 99, 30, 40), _plugin.Told[^1].State);
        Assert.Equal(5, _plugin.Told.Count);
    }

    [Fact]
    public void What_comes_late_beside_a_curve_that_stands_still_is_saved_with_the_next_click()
    {
        _plugin.Automated = true;
        Wait(1000);
        Click();
        Wait(3000);
        foreach (byte value in new byte[] { 90, 91 })
        {
            _plugin.Values[1] = value;
            Wait(1000);
            Click();
            Wait(3000);
            Assert.Equal(State(10, value, 30, 40), _plugin.Told[^1].State);
        }
        Assert.Equal(2, _plugin.Told.Count);
        // The song played on: that is the curve's.
        _plugin.Values[3] = 70;
        Click();
        Wait(3000);
        _plugin.Values[3] = 71;
        Click();
        Wait(3000);
        Assert.Equal(2, _plugin.Told.Count);
        Click(() => _plugin.Values[1] = 92);
        Wait(3000);
        Assert.Equal(State(10, 92, 30, 71), _plugin.Told[^1].State);
    }

    /// <summary>The song plays, and the curve turns the last number.</summary>
    private void Plays(int ms) { for (int i = 0; i < ms / 100; i++) { _plugin.Values[3]++; Wait(100); } }
    private byte[] Saved() => Convert.FromBase64String(_plugin.Told[^1].State)[12..16];

    [Fact]
    public void What_comes_late_while_a_curve_moves_is_saved_with_the_next_click()
    {
        _plugin.Automated = true;
        Plays(1000);
        for (int i = 0; i < 3; i++) { Click(); Plays(5000); }
        Assert.Empty(_plugin.Told);
        // At the same place each time, and at the one beside the curve's.
        foreach (byte value in new byte[] { 90, 91, 92 })
        {
            Click();
            Plays(4000);
            (_plugin.Values[1], _plugin.Values[2]) = (value, (byte)(value + 50));
            Plays(1000);
            Assert.Equal(value - 90, _plugin.Told.Count);
            Click();
            Plays(3000);
            Assert.Equal(value - 89, _plugin.Told.Count);
            Assert.Equal([10, value, (byte)(value + 50)], Saved()[..3]);
        }
        // And the curve alone is no change after that.
        for (int i = 0; i < 5; i++) { Click(); Plays(4000); }
        Assert.Equal(3, _plugin.Told.Count);
    }

    /// <summary>Nothing more is clicked: the window closes long after a slow preset came.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void What_comes_late_while_a_curve_moves_is_saved_as_the_window_closes(bool learned)
    {
        _plugin.Automated = true;
        Plays(1000);
        if (learned) for (int i = 0; i < 3; i++) { Click(); Plays(5000); }
        Assert.Empty(_plugin.Told);
        Click();
        Plays(4000);
        _plugin.Values[1] = 90;
        Plays(30_000);
        _watch.Now();
        Assert.Equal(90, Saved()[1]);
    }

    /// <summary>It is known that it came late, and then a curve moves that was not seen before.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void What_came_late_is_not_forgotten_when_another_curve_begins_to_move(bool closes)
    {
        string preset = "Pad", other = "50";
        var plugin = new Plugin();
        long One() => 10 + plugin.Now / 100 % 79;
        plugin.Turned = () => [(1, One()), (2, int.Parse(other))];
        plugin.Large = () => Bundle(Encoding.ASCII.GetBytes($"preset={preset} own={One()} other={other}"), []);
        var watch = new SettingsWatch(plugin, plugin.Large());
        void Goes(int ms) { for (int i = 0; i < ms / 100; i++) { plugin.Now += 100; watch.Tick(); } }
        Goes(1000);
        watch.Done(before: true);
        Goes(3000);
        preset = "Lead";
        Goes(8000);
        other = "60";
        Goes(3000);
        if (closes) watch.Now(); else { watch.Done(before: true); Goes(3000); }
        Assert.Contains("preset=Lead", Encoding.ASCII.GetString(Convert.FromBase64String(Assert.Single(plugin.Told).State)), StringComparison.Ordinal);
    }

    [Fact]
    public void What_a_curve_turned_is_not_saved_as_the_window_closes()
    {
        _plugin.Automated = true;
        Plays(1000);
        Click();
        Plays(1000);
        _watch.Now();
        Plays(700);
        _watch.Now();
        Plays(20_000);
        _watch.Now();
        Assert.Empty(_plugin.Told);
    }

    [Fact]
    public void What_comes_late_after_the_playhead_was_put_elsewhere_is_saved_with_the_next_click()
    {
        _plugin.Automated = true;
        Wait(1000);
        Click();
        Wait(3000);
        _plugin.Values[3] = 70;
        Wait(1000);
        _plugin.Values[1] = 90;
        Wait(1000);
        Assert.Empty(_plugin.Told);
        Click();
        Wait(3000);
        Assert.Equal(State(10, 90, 30, 70), Assert.Single(_plugin.Told).State);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(300)]
    [InlineData(1000)]
    public void What_came_late_as_the_song_had_just_begun_is_saved_once_it_is_known_what_the_curve_turns(int click)
    {
        _plugin.Automated = true;
        Wait(1000);
        Click();
        Wait(3000);
        _plugin.Values[1] = 90;
        Plays(click);
        Click();
        Plays(8000);
        Assert.Equal(90, Saved()[1]);
        Assert.Single(_plugin.Told);
    }

    [Fact]
    public void A_curve_that_is_not_in_the_settings_hides_nothing()
    {
        double turned = 0;
        _plugin.Turned = () => [(7, turned)];
        void Goes(int ms) { for (int i = 0; i < ms / 100; i++) { turned += 0.001; Wait(100); } }
        Goes(1000);
        Click();
        Goes(12_000);
        _plugin.Values[1] = 90;
        Goes(1000);
        Click();
        Goes(3000);
        Assert.Equal(State(10, 90, 30, 40), Assert.Single(_plugin.Told).State);
    }

    [Fact]
    public void Settings_that_say_nothing_of_where_they_changed_are_not_asked_for_on_and_on()
    {
        // Packed: another curve's value makes all of it another.
        _plugin.Automated = true;
        _plugin.Large = () => { var all = new byte[600]; new Random(_plugin.Values[3] * 256 + _plugin.Values[1]).NextBytes(all); return Bundle(all, []); };
        _watch = new(_plugin, _plugin.Large());
        Wait(1000);
        Click();
        Wait(3000);
        int reads = _plugin.Reads;
        Plays(10_000);
        Assert.InRange(_plugin.Reads - reads, 1, CurvePlaces.Unread);
        // The song stopped: a click that changes nothing is none, and one that does is.
        Wait(1000);
        Click();
        Wait(3000);
        Assert.Empty(_plugin.Told);
        Click(() => _plugin.Values[1] = 90);
        Wait(3000);
        Assert.Single(_plugin.Told);
    }

    [Fact]
    public void A_preset_whose_text_is_as_long_as_the_last_ones_does_not_get_the_curve_saved()
    {
        string preset = "Pad", knob = "0.25";
        var plugin = new Plugin();
        long One() => 10 + plugin.Now / 100 % 79;
        plugin.Turned = () => [(1, One())];
        plugin.Large = () => Bundle(Encoding.ASCII.GetBytes($"preset={preset} own={One()} knob={knob}"), []);
        var watch = new SettingsWatch(plugin, plugin.Large());
        void Goes(int ms) { for (int i = 0; i < ms / 100; i++) { plugin.Now += 100; watch.Tick(); } }
        Goes(1000);
        watch.Done(before: true);
        Goes(8000);
        Assert.Empty(plugin.Told);
        watch.Done(before: true);
        (preset, knob) = ("Pads", "0.5");
        Goes(8000);
        Assert.Single(plugin.Told);
        // A click that changes nothing.
        watch.Done(before: true);
        Goes(8000);
        Assert.Single(plugin.Told);
    }

    [Fact]
    public void A_curve_that_moved_for_a_moment_only_does_not_keep_what_comes_late_from_being_saved()
    {
        string preset = "Pad", other = "50";
        var plugin = new Plugin();
        long One() => 10 + plugin.Now / 100 % 79;
        plugin.Turned = () => [(1, One()), (2, int.Parse(other))];
        plugin.Large = () => Bundle(Encoding.ASCII.GetBytes($"preset={preset} own={One()} other={other}"), []);
        var watch = new SettingsWatch(plugin, plugin.Large());
        void Goes(int ms) { for (int i = 0; i < ms / 100; i++) { plugin.Now += 100; watch.Tick(); } }
        Goes(1000);
        watch.Done(before: true);
        Goes(4000);
        other = "60";
        Goes(4000);
        Assert.Empty(plugin.Told);
        preset = "Lead";
        Goes(1000);
        watch.Done(before: true);
        Goes(8000);
        Assert.Contains("preset=Lead", Encoding.ASCII.GetString(Convert.FromBase64String(Assert.Single(plugin.Told).State)), StringComparison.Ordinal);
        // And its place is still not taken for a change.
        other = "70";
        watch.Done(before: true);
        Goes(8000);
        Assert.Single(plugin.Told);
    }

    /// <summary>
    /// Two curves turn knobs, something is clicked, then it may come late, or not, and the window closes a while after that: saved if it came, and
    /// nothing is if it did not. Also with a knob that is not written down where its curve is on its default.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_window_that_closes_saves_what_came_late_and_never_a_curves_own_move(bool leavesOut)
    {
        var wrong = new List<string>();
        for (int seed = 0; seed < 300; seed++)
        {
            var random = new Random(seed);
            bool text = leavesOut || seed % 2 == 0, two = seed % 4 < 2;
            double slow = 1 + random.NextDouble() * 9, slower = 1 + random.NextDouble() * 19;
            float knob = 0.5f;
            var plugin = new Plugin();
            double One() => 0.5 + (leavesOut ? Math.Max(0, 0.45 * Math.Sin(plugin.Now / 1000.0 / slow)) : 0.45 * Math.Sin(plugin.Now / 1000.0 / slow));
            double Two() => two ? 0.5 + 0.3 * Math.Cos(plugin.Now / 1000.0 / slower) : 0.25;
            plugin.Turned = () => two ? [(1, One()), (2, Two())] : [(1, One())];
            plugin.Large = () => text
                ? Bundle(Encoding.ASCII.GetBytes(FormattableString.Invariant($"{(leavesOut && One() == 0.5 ? "" : FormattableString.Invariant($"own={One()} "))}knob={knob} other={Two()}")), [])
                : Bundle([.. BitConverter.GetBytes((float)One()), .. BitConverter.GetBytes(knob), .. BitConverter.GetBytes((float)Two())], []);
            var watch = new SettingsWatch(plugin, plugin.Large());
            void Goes(int ms) { for (int i = 0; i < ms / 100; i++) { plugin.Now += 100; watch.Tick(); } }
            Goes(1000);
            for (int i = random.Next(1, 4); i > 0; i--) { watch.Done(before: true); Goes(5000 + random.Next(50) * 100); }
            int told = plugin.Told.Count;
            bool late = random.Next(2) == 0;
            if (late) knob = random.NextSingle();
            Goes(random.Next(5, 200) * 100);
            watch.Now();
            int more = plugin.Told.Count - told;
            string state = more == 0 ? "" : plugin.Told[^1].State;
            bool has = more > 0 && (text ? Encoding.ASCII.GetString(Convert.FromBase64String(state)).Contains(FormattableString.Invariant($"knob={knob} "), StringComparison.Ordinal) : BitConverter.ToSingle(Convert.FromBase64String(state), 16) == knob);
            if (told > 0) wrong.Add($"seed {seed}: a click saved the curve {told} times");
            if (late ? !has : more > 0) wrong.Add($"seed {seed}{(two ? ", two curves" : "")}: {(late ? "came late and was not saved" : "nothing came and it was saved")}");
        }
        Assert.True(wrong.Count == 0, $"{wrong.Count} wrong: {string.Join("; ", wrong.Take(14))}");
    }

    /// <summary>
    /// An effect's LFO stands elsewhere each time while notes sound, with a curve on another knob: that is never saved, and what comes late is,
    /// with the next click. The first notes sound for 6 s or more: an LFO that moved once after a click and then stood still looks like
    /// something that came late, and is saved as that.
    /// </summary>
    [Fact]
    public void What_a_plug_in_moves_by_itself_while_notes_sound_is_not_saved()
    {
        var wrong = new List<string>();
        for (int seed = 0; seed < 300; seed++)
        {
            var random = new Random(seed);
            float knob = 0.5f;
            long lfo = 0, sounds = random.Next(60, 240), quiet = 0;
            var plugin = new Plugin();
            double One() => 0.5 + 0.45 * Math.Sin(plugin.Now / 3000.0);
            plugin.Turned = () => [(1, One())];
            plugin.Large = () => Bundle(Encoding.ASCII.GetBytes(FormattableString.Invariant($"own={One()} knob={knob} lfo={lfo * 0.37 % 1}")), []);
            var watch = new SettingsWatch(plugin, plugin.Large());
            void Goes(int ms)
            {
                for (int i = 0; i < ms / 100; i++)
                {
                    plugin.Now += 100;
                    if (quiet > 0 && --quiet == 0) sounds = random.Next(40, 120);
                    else if (sounds > 0) { lfo++; if (--sounds == 0) quiet = random.Next(10, 120); }
                    watch.Tick();
                }
            }
            Goes(1000);
            bool late = false;
            for (int step = 0; step < 8; step++)
            {
                int told = plugin.Told.Count;
                watch.Done(before: true);
                Goes(random.Next(50, 100) * 100);
                int more = plugin.Told.Count - told;
                bool has = more > 0 && Encoding.ASCII.GetString(Convert.FromBase64String(plugin.Told[^1].State)).Contains(FormattableString.Invariant($"knob={knob} "), StringComparison.Ordinal);
                if (late ? !has : more > 0) wrong.Add($"seed {seed}, step {step}: {(late ? "late, " : "")}told {more} times");
                late = random.Next(3) == 0;
                if (late) knob = random.NextSingle();
                Goes(random.Next(1, 60) * 100);
            }
        }
        Assert.True(wrong.Count == 0, $"{wrong.Count} wrong: {string.Join("; ", wrong.Take(14))}");
    }

    /// <summary>Two curves turn knobs while hands do something now and then, or nothing, and it comes at once or late: all of it is saved, and the curves never are.</summary>
    [Fact]
    public void Whatever_comes_late_beside_moving_curves_is_saved_and_the_curves_are_not()
    {
        var wrong = new List<string>();
        for (int seed = 0; seed < 200; seed++)
        {
            var random = new Random(seed);
            bool text = seed % 2 == 0, two = seed % 4 < 2;
            double slow = 1 + random.NextDouble() * 9, slower = 1 + random.NextDouble() * 19;
            float knob = 0.5f;
            string preset = "Pad";
            var plugin = new Plugin();
            double One() => 0.5 + 0.45 * Math.Sin(plugin.Now / 1000.0 / slow);
            double Two() => two ? 0.5 + 0.3 * Math.Cos(plugin.Now / 1000.0 / slower) : 0.25;
            plugin.Turned = () => two ? [(1, One()), (2, Two())] : [(1, One())];
            plugin.Large = () => text
                ? Bundle(Encoding.ASCII.GetBytes(FormattableString.Invariant($"preset={preset} own={One()} knob={knob} other={Two()}")), [])
                : Bundle([.. BitConverter.GetBytes(preset.Length), .. BitConverter.GetBytes((float)One()), .. BitConverter.GetBytes(knob), .. BitConverter.GetBytes((float)Two())], []);
            var watch = new SettingsWatch(plugin, plugin.Large());
            void Goes(int ms) { for (int i = 0; i < ms / 100; i++) { plugin.Now += 100; watch.Tick(); } }
            bool Has() => text
                ? Encoding.ASCII.GetString(Convert.FromBase64String(plugin.Told[^1].State)) is var said && said.Contains($"preset={preset} ", StringComparison.Ordinal) && said.Contains(FormattableString.Invariant($" knob={knob} "), StringComparison.Ordinal)
                : Convert.FromBase64String(plugin.Told[^1].State) is var all && BitConverter.ToInt32(all, 12) == preset.Length && BitConverter.ToSingle(all, 20) == knob;
            void Change() { if (random.Next(3) == 0) preset += "s"; else knob = random.NextSingle(); }
            Goes(1000);
            bool late = false;
            for (int step = 0; step < 12; step++)
            {
                int told = plugin.Told.Count;
                watch.Done(before: true);
                bool now = random.Next(3) == 0;
                if (now) Change();
                Goes(8000);
                int more = plugin.Told.Count - told;
                if (late || now ? more == 0 || !Has() : more > 0) wrong.Add($"seed {seed}, step {step}: {(late ? "late, " : "")}{(now ? "now, " : "")}told {more} times");
                late = random.Next(2) == 0;
                if (late) Change();
                Goes(random.Next(1, 30) * 100);
            }
            // The window closes.
            int before = plugin.Told.Count;
            watch.Now();
            if (late ? plugin.Told.Count == before || !Has() : plugin.Told.Count > before) wrong.Add($"seed {seed}, closed: {(late ? "late, " : "")}told {plugin.Told.Count - before} times");
        }
        Assert.True(wrong.Count == 0, $"{wrong.Count} wrong: {string.Join("; ", wrong.Take(12))}");
    }

    [Theory]
    [InlineData(1950)]
    [InlineData(2050)]
    [InlineData(2150)]
    public void What_comes_while_it_is_found_out_what_moves_by_itself_is_saved(int after)
    {
        // The last value moves by itself, and what the click did is there only as it is looked at.
        _plugin.Reports = true;
        void Moves(int ms) { for (int i = 0; i < ms / 50; i++) { _plugin.Now += 50; _plugin.Values[3]++; _plugin.ReportsShown++; _watch.Tick(); } }
        Moves(1000);
        Click();
        Moves(after);
        _plugin.Values[1] = 99;
        Moves(3000);
        if (_plugin.Told.Count == 0) { Click(); Moves(3000); }
        Assert.Equal(99, Convert.FromBase64String(Assert.Single(_plugin.Told).State)[13]);
    }

    [Fact]
    public void What_moved_by_itself_and_stopped_is_saved_with_the_next_click()
    {
        // Whether it did, or a hand that nobody heard of, cannot be told then.
        _plugin.Reports = true;
        Wait(1000);
        Click();
        for (int i = 0; i < 30; i++) { _plugin.Values[3]++; Wait(100); }
        Assert.Empty(_plugin.Told);
        Assert.Equal("+-", _plugin.Heard);
        _plugin.Reports = false;
        Click();
        Wait(3000);
        Assert.Equal(State(10, 20, 30, 70), Assert.Single(_plugin.Told).State);
        Click();
        Wait(3000);
        Assert.Single(_plugin.Told);
    }

    [Fact]
    public void Whatever_hands_do_while_it_moves_by_itself_is_saved()
    {
        for (int seed = 0; seed < 300; seed++)
        {
            var random = new Random(seed);
            bool text = seed % 2 == 0;
            double own = 0.3, knob = 0.5;
            int preset = 1;
            var plugin = new Plugin();
            string Now() => text
                ? Bundle(Encoding.ASCII.GetBytes(FormattableString.Invariant($"preset={preset} own={own} knob={knob}")), [])
                : Bundle([(byte)preset, (byte)(own * 255), 7, (byte)(knob * 255)], []);
            plugin.Large = Now;
            var watch = new SettingsWatch(plugin, Now());
            (int, double) saved = (preset, knob);
            int told = 0;
            void Heard() { if (plugin.Told.Count > told) (told, saved) = (plugin.Told.Count, (preset, knob)); }
            void Goes(int ms) { for (int i = 0; i < ms / 100; i++) { own = random.NextDouble(); plugin.Now += 100; plugin.ReportsShown++; watch.Tick(); Heard(); } }
            void Same(string when)
            {
                bool same = saved.Item1 == preset && (text ? saved.Item2 == knob : (byte)(saved.Item2 * 255) == (byte)(knob * 255));
                Assert.True(same, $"seed {seed}, {when}: {saved} was saved, it has {(preset, knob)}");
            }
            Goes(1000);
            for (int step = 0; step < 30; step++)
            {
                watch.Done(before: true);
                int what = random.Next(4);
                if (what < 2) knob = Math.Round(random.NextDouble(), random.Next(1, 6));
                if (what == 0) watch.Turned();
                if (what == 2) preset = random.Next(1, 200);
                Goes(random.Next(3) == 0 ? random.Next(1, 25) * 100 : 3500);
                if (random.Next(6) == 0) { watch.Now(); Heard(); Same($"step {step}"); }
            }
            Goes(20_000);
            Same("at the end");
        }
    }

    [Fact]
    public void One_that_lets_messages_in_while_it_is_asked_is_not_asked_again_meanwhile()
    {
        Wait(1000);
        Click(() => _plugin.Values[0] = 11);
        bool once = false;
        _plugin.OnRead = () =>
        {
            int reads = _plugin.Reads;
            _watch.Tick();
            _watch.Now();
            if (!once) Click();
            once = true;
            Assert.Equal(reads, _plugin.Reads);
        };
        Wait(2100);
        Assert.Equal([(State(11, 20, 30, 40), false)], _plugin.Told);
        // That click came too late for the answer: it is looked at too.
        int asked = _plugin.Reads;
        _plugin.Values[0] = 12;
        Wait(2100);
        Assert.Equal(asked + 1, _plugin.Reads);
        Assert.Equal(State(12, 20, 30, 40), _plugin.Told[^1].State);
        Wait(10_000);
        Assert.Equal((asked + 1, 2), (_plugin.Reads, _plugin.Told.Count));
    }

    [Fact]
    public void One_that_takes_long_to_hand_them_over_is_asked_less_often()
    {
        _plugin.TakesMs = 800;
        Wait(1000);
        Click(() => _plugin.Values[0] = 11);
        Wait(7900);
        Assert.Empty(_plugin.Told);
        Wait(200);
        Assert.Single(_plugin.Told);
    }

    [Fact]
    public void One_that_went_down_as_it_was_asked_is_asked_only_at_the_end()
    {
        _watch = new(_plugin, State(10, 20, 30, 40)) { AtEnd = true };
        Wait(1000);
        Click(() => _plugin.Values[0] = 11);
        _watch.Left();
        Wait(60_000);
        _watch.Now(surely: false);              // an undo
        Assert.Empty(_plugin.Told);
        Assert.Equal(0, _plugin.Reads);
        _watch.Now();
        Assert.Single(_plugin.Told);
    }

    [Fact]
    public void A_value_the_app_sets_is_told_with_what_was_done_in_the_window()
    {
        Wait(1000);
        Click(() => _plugin.Values[0] = 11);
        _plugin.Values[3] = 41;
        _watch.Set();
        Assert.Equal([(State(11, 20, 30, 41), true)], _plugin.Told);
        Wait(10_000);
        _watch.Now();
        Assert.Single(_plugin.Told);
    }

    [Fact]
    public void The_first_click_is_measured_too()
    {
        Click(() => _plugin.Values[0] = 11);            // before it was ever read
        Wait(2100);
        Assert.Single(_plugin.Told);
        // One that was seen only afterwards counts as a change of what the project has.
        _watch = new(_plugin, State(10, 20, 30, 40));
        _watch.Done(before: false);
        _watch.Now();
        Assert.Equal(2, _plugin.Told.Count);
    }

    [Fact]
    public void One_that_locks_its_settings_anew_each_time_is_told_only_after_something_was_done()
    {
        var random = new Random(1);
        _plugin.Values = new byte[4000];
        _plugin.OnRead = () => random.NextBytes(_plugin.Values);
        Wait(60_000);
        _watch.Now();
        Assert.Empty(_plugin.Told);
        Click();
        Wait(3000);
        Assert.Single(_plugin.Told);
    }

    [Fact]
    public void An_arrangement_made_before_the_app_had_the_new_settings_does_not_put_the_plugin_back()
    {
        const long told = 500;
        Assert.Equal(LiveEngine.Brought.Nothing, LiveEngine.What("new", told, "old", told - 1));
        Assert.Equal(LiveEngine.Brought.Nothing, LiveEngine.What("new", told, "new", told));
        Assert.Equal(LiveEngine.Brought.Others, LiveEngine.What("new", told, "old", told));             // an undo
        Assert.Equal(LiveEngine.Brought.Others, LiveEngine.What("old", 0, "new", 0));
        Assert.Equal(LiveEngine.Brought.Nothing, LiveEngine.What("old", 0, "old", told));
    }

    [Theory]
    [InlineData(0x0200, 0, false)]          // the mouse moves
    [InlineData(0x0200, 1, true)]           // and drags
    [InlineData(0x0201, 1, true)]
    [InlineData(0x020A, 0, true)]           // the wheel
    [InlineData(0x0100, 0x20, true)]
    [InlineData(0x00A1, 2, false)]          // the title bar
    [InlineData(0x000F, 0, false)]          // drawing
    [InlineData(0x0113, 1, false)]          // a timer
    public void What_counts_as_something_done(int message, int with, bool counts) => Assert.Equal(counts, WindowInput.IsInput(message, with));
}
