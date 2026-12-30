using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.VisualTree;
using AHS.Core.Automation;
using AHS.Core.Effects;
using AHS.Desktop.Timeline;
using AHS.Plugins;
using AHS.Server;

namespace AHS.Desktop.Tests;

/// <summary>The built-in effects in the window: found in the browser, turned on their cards, automated on their track.</summary>
public sealed class BuiltInEffectsTests
{
    private static ChainDevice Effect(string id, string path, params double[] values)
    {
        var effect = BuiltInEffect.Of(path)!;
        return new ChainDevice(id, path, "", effect.Name, "AHS", values.Length == 0 ? effect.DefaultState : effect.State(values));
    }

    /// <summary>The kick's devices, on their cards.</summary>
    private static void Cards(Desk d, params ChainDevice[] devices)
    {
        d.PutChain("kick", new LaneChain([.. devices]));
        d.Timeline.SelectTrack("kick");
        d.Window.ProjectView!.Detail.Show(device: true);
        Ui.Pump(50);
        d.Studio.History.Reset();
    }

    private static DeviceView View(Desk d) => d.Seen<DeviceView>().Single();
    private static DragBox Box(Desk d, string tip) => d.Seen<DragBox>().First(b => ToolTip.GetTip(b) as string == tip);
    private static double[] Saved(Desk d, int device = 0) { var x = Chains.Load(d.Project).Of("kick").Devices[device]; return BuiltInEffect.Of(x.Path)!.Settings(x.State); }
    private static Point Middle(Desk d, DragBox box) => d.At(box, box.Bounds.Width / 2, box.Bounds.Height / 2);

    /// <summary>A change by hand: it is saved, the cards are built again, and the next one is another step to undo.</summary>
    private static void Change(Desk d, Action byHand)
    {
        var before = View(d);
        byHand();
        Ui.Until(() => d.Seen<DeviceView>().Any(v => v != before), "the cards after the change");
        d.Studio.History.Commit();
        Hand.Apart();
    }

    private static void DragUp(Desk d, DragBox box, double pixels) => Change(d, () =>
    {
        // In one move: on Windows the mouse is put back after each.
        var (from, to) = (Middle(d, box), Middle(d, box) - new Point(0, pixels));
        d.Down(from);
        d.Move(to, pressed: true);
        d.Up(to);
    });

    /// <summary>Two presses at one place that count as a double-click, however long the computer takes from one to the other.</summary>
    private static void DoubleClick(Desk d, DragBox box, int msBetween)
    {
        // As a hand has it: the mouse stays where it is, also when the box moves a little in between (the status bar gets
        // higher once it has counted what the export needs, and the cards go up by that).
        var at = Middle(d, box);
        // The first press is measured as ever: it must not count as the second of an earlier one at this place.
        d.Click(at);
        Ui.Pump(msBetween);
        var before = AvaloniaLocator.Current.GetService<IPlatformSettings>()!;
        AvaloniaLocator.CurrentMutable.Bind<IPlatformSettings>().ToConstant(new Patient());
        try { d.Click(at); }
        finally { AvaloniaLocator.CurrentMutable.Bind<IPlatformSettings>().ToConstant(before); }
    }

    private sealed class Patient : DefaultPlatformSettings
    {
        public override TimeSpan GetDoubleTapTime(PointerType type) => TimeSpan.FromMinutes(10);
    }

    [Fact]
    public void The_browser_lists_the_six_under_built_in_and_enter_adds_one() => Ui.Run(() =>
    {
        using var d = new Desk();
        int before = d.Project.Refine.FormatVersion;
        Assert.InRange(before, 0, ProjectFormat.Current);
        d.Timeline.SelectTrack("kick");
        var browser = d.Seen<BrowserPanel>().Single();
        browser.ShowTab(plugins: true);
        Ui.Pump(50);
        var builtIn = d.Seen<TreeViewItem>().First(i => (i.Header as TextBlock)?.Text == "Built-in").Items.OfType<TreeViewItem>().ToList();
        Assert.Equal(["Utility", "Limiter", "EQ", "Transient shaper", "Saturator", "Filter", "Bitcrusher", "Short reverb"], builtIn.Select(i => (i.Header as TextBlock)?.Text));

        builtIn[^1].IsSelected = true;
        builtIn[^1].Focus();
        d.Press(Key.Enter);
        Ui.Until(() => Chains.Load(d.Project).Of("kick").Devices.Count == 1 && d.Seen<DeviceView>().Any(), "the reverb on the kick");
        Assert.Equal(("native:reverb", BuiltInEffect.Of("native:reverb")!.DefaultState), (Chains.Load(d.Project).Of("kick").Devices[0].Path, Chains.Load(d.Project).Of("kick").Devices[0].State));
        Ui.Until(() => d.Seen<DragBox>().Any(b => ToolTip.GetTip(b) as string == "Decay (ms)"), "its card");
        Assert.Equal(ProjectFormat.WithEffects, d.Project.Refine.FormatVersion);

        Assert.True(d.Studio.Undo());
        Assert.Empty(Chains.Load(d.Project).Of("kick").Devices);
        Assert.Equal(before, d.Project.Refine.FormatVersion);
    });

    [Fact]
    public void Every_control_of_every_effect_is_on_its_card_and_says_its_value() => Ui.Run(() =>
    {
        using var d = new Desk(height: 700);        // the lowest the devices are by default
        foreach (var effect in BuiltInEffect.All)
        {
            Cards(d, Effect("d1", effect.Path));
            var boxes = View(d).GetVisualDescendants().OfType<DragBox>().ToList();
            Assert.Equal(effect.Parameters.Select(x => x.Short(x.Default)).Order(), boxes.Select(b => b.Face.Text).Order());
            double floor = d.At(View(d), 0, View(d).Bounds.Height).Y;
            Assert.All(boxes, b => Assert.True(b.Bounds.Width >= 38 && d.At(b, 0, b.Bounds.Height).Y < floor, $"{effect.Name}: {b.Face.Text}"));
        }
    });

    [Fact]
    public void A_drag_turns_a_frequency_by_octaves_and_a_double_click_puts_it_back() => Ui.Run(() =>
    {
        using var d = new Desk();
        Cards(d, Effect("d1", "native:filter", 0, 200, 10));
        DragUp(d, Box(d, "Cutoff (Hz)"), 40);
        double once = Saved(d)[PassFilter.Cutoff];
        Assert.InRange(once, 380, 420);          // a tenth of ten octaves
        DragUp(d, Box(d, "Cutoff (Hz)"), 40);
        Assert.InRange(Saved(d)[PassFilter.Cutoff] / once, 1.9, 2.1);
        Assert.Equal(10, Saved(d)[PassFilter.Resonance]);

        var box = Box(d, "Cutoff (Hz)");
        // Longer apart than a double-click may be (half a second), as a busy computer has them at times.
        Change(d, () => DoubleClick(d, box, msBetween: 600));
        Assert.Equal(4000, Saved(d)[PassFilter.Cutoff]);
        Assert.Equal("4k", Box(d, "Cutoff (Hz)").Face.Text);
    });

    // For measuring only, until the cause is known.
    public static IEnumerable<object[]> Tries() => Enumerable.Range(1, int.TryParse(Environment.GetEnvironmentVariable("AHS_TRIES"), out int n) ? n : 1).Select(i => new object[] { i });

    [Theory, MemberData(nameof(Tries))]
    public void Measured_double_click(int number) => Ui.Run(() =>
    {
        var log = new List<string>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Log(string text) => log.Add($"{number,3} {clock.ElapsedMilliseconds,6} ms  {text}");
        string outcome = "failed";
        try
        {
            using var d = new Desk();
            Cards(d, Effect("d1", "native:filter", 0, 200, 10));
            Dictionary<Visual, string> last = [];
            double y = double.NaN;
            Dictionary<Visual, string> All() => d.Window.GetVisualDescendants().ToDictionary(v => v, v => $"{v.IsEffectivelyVisible} {v.Bounds} {(v as TextBlock)?.Text}");
            void Look()
            {
                if (d.Seen<DragBox>().FirstOrDefault(b => ToolTip.GetTip(b) as string == "Cutoff (Hz)") is not { } box) return;
                double now = Middle(d, box).Y;
                var all = All();
                if (now != y)
                {
                    Log($"the box is at y {now} (was {y})");
                    if (!double.IsNaN(y))
                        foreach (var (v, text) in all.Where(x => !last.TryGetValue(x.Key, out string? was) || was != x.Value).Take(60))
                            Log($"    {v.GetType().Name} in {v.GetVisualParent()?.GetType().Name}: {(last.TryGetValue(v, out string? was) ? was : "new")} -> {text}");
                }
                (y, last) = (now, all);
            }
            d.Window.LayoutUpdated += (_, _) => Look();
            d.Window.AddHandler(InputElement.PointerPressedEvent, (_, e) => Log($"press {e.ClickCount} at {e.GetPosition(d.Window)}, stamp {e.Timestamp}"), Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
            Look();
            DragUp(d, Box(d, "Cutoff (Hz)"), 40);
            DragUp(d, Box(d, "Cutoff (Hz)"), 40);
            Log("both drags done");
            var box = Box(d, "Cutoff (Hz)");
            Change(d, () => DoubleClick(d, box, msBetween: 600));
            Assert.Equal(4000, Saved(d)[PassFilter.Cutoff]);
            outcome = "passed";
        }
        finally
        {
            Log(outcome);
            if (Environment.GetEnvironmentVariable("AHS_MEASURED") is { Length: > 0 } file) File.AppendAllLines(file, log);
        }
    });

    [Fact]
    public void A_click_on_a_choice_takes_it() => Ui.Run(() =>
    {
        using var d = new Desk();
        Cards(d, Effect("d1", "native:filter"));
        void Click(int choice) { var box = Box(d, "Type"); d.Click(box, (choice + 0.5) * box.Bounds.Width / 3, 8); }
        Change(d, () => Click(2));
        Assert.Equal(2, Saved(d)[PassFilter.Type]);
        Assert.Equal("High pass", Box(d, "Type").Face.Text);
        // Twice at once: a double-click on a number would be its default.
        Change(d, () => { Click(1); Click(1); });
        Assert.Equal(1, Saved(d)[PassFilter.Type]);
        Assert.True(d.Studio.Undo());
        Assert.Equal(2, Saved(d)[PassFilter.Type]);
    });

    [Fact]
    public void The_curve_of_a_filter_and_the_eq_follows_their_boxes() => Ui.Run(() =>
    {
        using var d = new Desk();
        Cards(d, Effect("d1", "native:filter", 0, 1000, 10));
        ResponseCurve Curve() => d.Seen<ResponseCurve>().Single();
        // Across: a third of the curve is a decade. 0 dB is where the low pass lets everything through.
        double At(double hz) => Curve().Points().ElementAt((int)Math.Round(Curve().Bounds.Width * Math.Log10(hz / 20) / 3)).Y;
        double flat = At(30);
        Assert.InRange(At(5000), flat + 10, double.MaxValue);
        // While the box is turned, not only when it is let go.
        var box = Box(d, "Cutoff (Hz)");
        Change(d, () =>
        {
            d.Down(Middle(d, box));
            d.Move(Middle(d, box) - new Point(0, 160), pressed: true);
            Assert.InRange(At(5000), flat - 6, flat + 1);
            d.Up(Middle(d, box) - new Point(0, 160));
        });
        Cards(d, Effect("d1", "native:eq", 10, 0, 100, 12, 1000, 1, 0, 8000));
        Assert.InRange(At(1000), 0, At(100) - 10);
        Assert.Equal(At(30), At(20), 0.2);
        Cards(d, Effect("d1", "native:saturator"));
        Assert.Empty(d.Seen<ResponseCurve>());
    });

    [Fact]
    public void An_automated_choice_shows_what_plays_and_a_click_overrides_it() => Ui.Run(() =>
    {
        using var d = new Desk();
        Cards(d, Effect("d1", "native:filter"));
        d.PutCurve("kick", "d1:0", new AutomationPoint(0, 0, Hold: true), new AutomationPoint(4, 1, Hold: true));
        d.PutCurve("kick", "d1:1", new AutomationPoint(0, 0), new AutomationPoint(4, 1));
        Cards(d, Effect("d1", "native:filter"));
        View(d).Links!.Follow(2);
        Assert.Equal(("Low pass", "632"), (Box(d, "Type").Face.Text, Box(d, "Cutoff (Hz)").Face.Text));        // half of the ten octaves from 20 Hz
        View(d).Links!.Follow(5);
        Assert.Equal(("High pass", "20k"), (Box(d, "Type").Face.Text, Box(d, "Cutoff (Hz)").Face.Text));
        Assert.Equal(DragBox.Automated.On, Box(d, "Type").Automation);

        Change(d, () => d.Click(Box(d, "Type"), 5, 8));
        Assert.Equal(0, Saved(d)[PassFilter.Type]);
        Assert.Equal((DragBox.Automated.Overridden, DragBox.Automated.On), (Box(d, "Type").Automation, Box(d, "Cutoff (Hz)").Automation));
    });

    [Fact]
    public void A_point_put_on_a_choices_lane_is_one_of_the_choices_and_holds() => Ui.Run(() =>
    {
        using var d = new Desk();
        Cards(d, Effect("d1", "native:filter"));
        d.Timeline.ShowDeviceAutomation("kick", "d1:0", new("Filter: Type", 0, 2) { Drawn = true });
        d.Timeline.SetRowHeight("kick", 120);
        Ui.Pump(50);
        var track = d.Seen<AutomationTrack>().First();
        d.Click(track, d.Timeline.View.X(2), track.Bounds.Height * 0.4);
        Ui.Pump(100);
        var point = Assert.Single(d.Curve("kick", "d1:0"));
        Assert.Equal((0.5, true), (point.Value, point.Hold));
    });

    [Fact]
    public void An_effect_is_switched_moved_and_deleted_as_any_device() => Ui.Run(() =>
    {
        using var d = new Desk();
        Cards(d, Effect("d1", "native:saturator"), Effect("d2", "native:reverb"));
        IReadOnlyList<ChainDevice> Chain() => Chains.Load(d.Project).Of("kick").Devices;
        void Press(string tip, int card) { var b = d.Seen<Button>().Where(x => (ToolTip.GetTip(x) as string)?.StartsWith(tip, StringComparison.Ordinal) == true).ElementAt(card); Change(d, () => d.Click(b, b.Bounds.Width / 2, b.Bounds.Height / 2)); }
        Press("Move right", 0);
        Assert.Equal(["d2", "d1"], Chain().Select(x => x.Id));
        Press("On: ", 0);
        Assert.Equal([true, false], Chain().Select(x => x.Bypass));
        Press("Delete", 0);
        Assert.Equal(["d1"], Chain().Select(x => x.Id));
        Assert.True(d.Studio.Undo());
        Assert.Equal(["d2", "d1"], Chain().Select(x => x.Id));
    });
}
