using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;
using HSAssist.Core.Audio;
using HSAssist.Core.Automation;
using HSAssist.Core.Effects;
using HSAssist.Core.Inference;
using HSAssist.Desktop.Timeline;
using HSAssist.Osu;
using HSAssist.Osu.Effects;
using HSAssist.Plugins;
using HSAssist.Server;

namespace HSAssist.Desktop.Tests;

file static class Sequences
{
    /// <summary>The first ones, up to and with the one that is so.</summary>
    public static IEnumerable<T> TakeUntil<T>(this IEnumerable<T> all, Func<T, bool> so)
    {
        foreach (var x in all) { yield return x; if (so(x)) yield break; }
    }
}

/// <summary>How the texts on the screen look: their sizes, fonts and colours, that none is cut off, and that none is there twice.</summary>
public sealed class TextTests
{
    /// <summary>What is wrong with the texts that show in a window: another size than the four, cut off with the rest nowhere, or hard to read on what is behind.</summary>
    private static void Look_at(Hand h, string window)
    {
        Ui.Pump(100);
        var texts = h.Seen<TextBlock>().Where(t => t.Text is { Length: > 0 } || t.Inlines is { Count: > 0 }).ToList();
        Assert.True(texts.Count > 3, $"{window}: only {texts.Count} texts");
        var wrong = texts.Select(t => (Text: t, What: Wrong(t) ?? Faint(t))).Where(x => x.What is not null).Select(x => $"\"{x.Text.Text}\": {x.What}")
            .Concat(h.Seen<TextPresenter>().Where(t => !Named(t.FontSize)).Select(t => $"the field with \"{t.Text}\": size {t.FontSize}")).ToList();
        Assert.True(wrong.Count == 0, $"{window}:\n" + string.Join("\n", wrong));
    }

    private static bool Named(double size) => size is TextSize.Title or TextSize.Body or TextSize.Text or TextSize.Small;

    private static string? Wrong(TextBlock t)
    {
        if (!Named(t.FontSize)) return $"size {t.FontSize}";
        if (t.FontSize == TextSize.Title && t.FontWeight < FontWeight.SemiBold) return "a title that is not semibold";
        if (t.Text is not { Length: > 0 } text || t.GetVisualAncestors().OfType<Control>().Prepend(t).Any(c => ToolTip.GetTip(c) is not null)) return null;
        var whole = new TextBlock { Text = text, FontSize = t.FontSize, FontFamily = t.FontFamily, FontWeight = t.FontWeight, TextWrapping = t.TextWrapping };
        whole.Measure(new(t.TextWrapping == TextWrapping.NoWrap ? double.PositiveInfinity : t.Bounds.Width + 1, double.PositiveInfinity));
        return whole.DesiredSize.Width > t.Bounds.Width + 1.5 ? $"cut off at {t.Bounds.Width:0} of {whole.DesiredSize.Width:0} px" : null;
    }

    /// <summary>What a text's colour makes with the fills behind it, if that is less than 4.5 to 1. What can't be used now may be fainter.</summary>
    private static string? Faint(TextBlock t)
    {
        if (!t.IsEffectivelyEnabled || t.Foreground is not ISolidColorBrush ink) return null;
        // Everything behind the middle of it, from the front: also a fill that only lies under it.
        var top = TopLevel.GetTopLevel(t)!;
        double middle = Math.Min(t.Bounds.Width, t.TextLayout.WidthIncludingTrailingWhitespace) / 2;
        if (t.TextAlignment is TextAlignment.Center) middle = t.Bounds.Width / 2; else if (t.TextAlignment is TextAlignment.Right) middle = t.Bounds.Width - middle;
        var behind = top.GetVisualsAt(t.TranslatePoint(new(middle, t.Bounds.Height / 2), top)!.Value).ToList();
        if (behind.IndexOf(t) < 0) return null;
        behind.RemoveRange(0, behind.IndexOf(t) + 1);
        var ground = Look.Bg;
        foreach (var fill in behind.Select(Fill).OfType<ISolidColorBrush>().TakeUntil(b => b.Color.A * b.Opacity >= 255).Reverse()) ground = Over(ground, fill);
        double contrast = Shades.Contrast(Over(ground, ink), ground);
        return contrast < 4.5 ? $"{contrast:0.0} to 1: {Over(ground, ink)} on {ground}" : null;
    }

    private static IBrush? Fill(Visual v) => v switch { Border b => b.Background, Panel p => p.Background, ContentPresenter c => c.Background, TextBlock t => t.Background, Window w => w.Background, _ => null };

    private static Color Over(Color ground, ISolidColorBrush fill)
    {
        double a = fill.Color.A / 255.0 * fill.Opacity;
        byte Mixed(byte under, byte over) => (byte)Math.Round(under + (over - under) * a);
        return Color.FromRgb(Mixed(ground.R, fill.Color.R), Mixed(ground.G, fill.Color.G), Mixed(ground.B, fill.Color.B));
    }

    [Fact]
    public void A_text_that_is_cut_off_or_has_another_size_is_found() => Ui.Run(() =>
    {
        static string? Said(TextBlock t) { t.Measure(new(60, 20)); t.Arrange(new(0, 0, 60, 20)); return Wrong(t); }
        const string text = "Hits off objects play on slider ticks";
        Assert.StartsWith("cut off", Said(new TextBlock { Text = text, FontSize = TextSize.Text, TextTrimming = TextTrimming.CharacterEllipsis }));
        Assert.Null(Said(new TextBlock { Text = text, FontSize = TextSize.Text, [ToolTip.TipProperty] = text }));
        Assert.Null(Said(new TextBlock { Text = "Hits", FontSize = TextSize.Text }));
        Assert.Equal("size 14", Said(new TextBlock { Text = "Hits", FontSize = 14 }));
        Assert.NotNull(Said(new TextBlock { Text = "Hits", FontSize = TextSize.Title }));
    });

    private static readonly Avalonia.Interactivity.RoutedEventArgs Click = new(Button.ClickEvent);

    [Fact]
    public void Every_text_in_the_main_window_has_one_of_the_four_sizes_and_is_whole() => Ui.Run(() =>
    {
        using var d = new Desk(midiTracks: 1);
        d.PutChain("kick", new LaneChain([d.Plugin("d1", "Saturn 2"), new ChainDevice("d2", NativeDevices.LimiterPath, "", "Limiter", "AHS", NativeDevices.DefaultState(NativeDevices.LimiterPath)),
            .. BuiltInEffect.All.Select((x, i) => new ChainDevice($"e{i}", x.Path, "", x.Name, "AHS", x.DefaultState))]));
        d.PutCurve("kick", "Volume", new AutomationPoint(0, 0.5), new AutomationPoint(8, 1));
        d.Editing.AutomationShown.Add("kick");
        d.Studio.Changed();
        d.Timeline.Rebuild();
        string midi = d.Studio.Midi.Tracks[0].Id;
        d.Studio.Midi.SetClips(midi, [new MidiClip("c1", 0, 16, [new MidiNote(1, 0.9, 60, 0.5)])]);
        d.Studio.Midi.Selected = (midi, "c1");
        var detail = d.Window.ProjectView!.Detail;
        foreach (var (width, height) in new[] { (1500.0, 900.0), (d.Window.MinWidth, d.Window.MinHeight) })
        {
            (d.Window.Width, d.Window.Height) = (width, height);
            foreach (string track in new[] { "kick", "midi:" + midi })
                foreach (bool device in new[] { false, true })
                {
                    d.Timeline.SelectTrack(track);
                    detail.Show(device);
                    Look_at(d, $"{track}, {(device ? "devices" : "clip")}, {width} wide");
                }
            detail.ShowTiming();
            Look_at(d, $"timing, {width} wide");
        }
        // The number font is for numbers: "Step Smooth" and "Off" are words.
        var boxes = d.Seen<DragBox>().Select(b => b.Face).ToList();
        Assert.Contains(boxes, b => b.Text.Any(char.IsAsciiDigit));
        Assert.Contains(boxes, b => b.Text.Contains("Smooth"));
        Assert.All(boxes, b => Assert.Equal(b.Text.Length > 1 && !b.Text.Any(char.IsAsciiDigit) ? Look.Ui : Look.Mono, b.Font));
    });

    [Fact]
    public void Every_text_in_the_other_windows_has_one_of_the_four_sizes_and_is_whole() => Ui.Run(() =>
    {
        using var d = new Desk();
        var settings = new SettingsDialog(d.Studio);
        settings.Show(d.Window);
        foreach (string page in settings.PageNames) { settings.ShowPage(page); Look_at(new Hand(settings), "settings, " + page); }
        settings.Close();
        var first = new FirstStart(d.Studio, Gpu.Fit.OldDriver, null);
        first.Show(d.Window);
        Look_at(new Hand(first), "first start");
        first.Close();
        var keys = Shortcuts.Build();
        keys.Show();
        Look_at(new Hand(keys), "shortcuts");
        keys.Close();
        _ = NewLaneDialog.Ask(d.Window, d.Project);
        Ui.Pump(100);
        var lane = Assert.Single(d.Window.OwnedWindows);
        Look_at(new Hand(lane), "a new Sample lane");
        lane.Close();
        d.Window.Content = new OpenScreen(d.Studio, _ => { }, () => { }, () => { });
        Look_at(d, "the open screen");
    });

    [Fact]
    public void In_the_export_window_only_losses_are_orange_and_dropped_hits_are_counted_once() => Ui.Run(() =>
    {
        using var d = new Desk(midiTracks: 1);
        string mapset = Path.Combine(d.Project.OutDir, "mapset");
        Directory.CreateDirectory(mapset);
        // No ApproachRate, as old maps: a note. Two objects for 60 kicks: the others are dropped.
        File.WriteAllText(Path.Combine(mapset, "a.osu"), "osu file format v14\r\n\r\n[General]\r\nAudioFilename: a.mp3\r\nMode: 0\r\n\r\n[Metadata]\r\nVersion:hs\r\n\r\n[Difficulty]\r\nOverallDifficulty:5\r\nSliderMultiplier:1.4\r\nSliderTickRate:1\r\n\r\n"
            + "[TimingPoints]\r\n0,500,4,3,1,100,1,0\r\n\r\n[HitObjects]\r\n256,192,1000,1,0,0:0:0:0:\r\n256,192,2000,1,0,0:0:0:0:\r\n");
        OsuEndpoints.SetSettings(d.Project, OsuEndpoints.SettingsOf(d.Project) with { MapsetFolder = mapset, Difficulties = ["a.osu"] });
        var dialog = new ExportDialog(d.Studio) { Height = 1700 };
        dialog.Show();
        var h = new Hand(dialog);
        Look_at(h, "export");
        h.Seen<Button>().Single(b => b.Content as string == "Dry run").RaiseEvent(Click);
        Ui.Until(() => h.Seen<TextBlock>().Any(t => t.Text == "Dry run done"), "the dry run's result", 30);
        foreach (var fold in h.Seen<Expander>()) fold.IsExpanded = true;
        Look_at(h, "export with a result");
        TextBlock Line(string part) => h.Seen<TextBlock>().Single(t => t.Text?.Contains(part, StringComparison.Ordinal) == true);
        Assert.Same(Look.FlagBrush, Line("dropped").Foreground);
        Assert.Same(Look.InkBrush, Line("No ApproachRate line").Foreground);
        Assert.Equal("1 note", Line("1 note").Text);
        (dialog.Width, dialog.Height) = (dialog.MinWidth, dialog.MinHeight);
        Look_at(h, "export at its smallest");
        dialog.Close();
    });

    [Fact]
    public void A_head_names_its_file_only_when_that_says_more_than_the_tracks_name() => Ui.Run(() =>
    {
        using var d = new Desk(midiTracks: 1);
        List<string?> Heads() => [.. d.Seen<TextBlock>().Where(t => t.FindAncestorOfType<TimelinePanel>() is not null).Select(t => t.Text)];
        Assert.Contains("Kick", Heads());
        Assert.DoesNotContain("kick", Heads());          // kick.wav
        Assert.Contains("hat", Heads());                 // hat.wav on "Closed hat"
        var none = d.Seen<TextBlock>().Single(t => t.Text == "no instrument" && t.FindAncestorOfType<TimelinePanel>() is not null);
        Assert.Contains("Double-click", (string)ToolTip.GetTip(none)!);
    });

    [Fact]
    public void Matching_is_said_once() => Ui.Run(() =>
    {
        using var d = new Desk();
        d.Timeline.SelectTrack("kick");
        d.Seen<ToggleButton>().Single(t => t.Content as string == "Closest").RaiseEvent(Click);
        int Said() => d.Seen<TextBlock>().Count(t => t.Text?.StartsWith("Matching", StringComparison.Ordinal) == true);
        int most = 0;
        Ui.Until(() => { most = Math.Max(most, Said()); return most > 0 && Said() == 0; }, "the matches");
        Assert.Equal(1, most);
    });

    [Fact]
    public void Red_in_the_status_bar_is_for_what_failed() => Ui.Run(() =>
    {
        using var d = new Desk();
        IBrush? Shown(string text) { Ui.Pump(); return d.Seen<TextBlock>().Single(t => t.Text == text).Foreground; }
        d.Studio.Background(() => throw new IOException("the disk is full"), "Saving");
        Ui.Until(() => d.Said.Count > 0, "the message");
        Assert.Same(Look.ErrorBrush, Shown("Saving: the disk is full"));
        d.Studio.Say("Saved.", info: true);
        Assert.Same(Look.MutedBrush, Shown("Saved."));
    });

    [Theory]
    [InlineData("Ctrl+Shift+S", true)]
    [InlineData("(Ctrl+Shift+Z)", true)]
    [InlineData("F2", true)]
    [InlineData("?", true)]
    [InlineData("/", true)]
    [InlineData("(in", false)]
    [InlineData("projects)", false)]
    [InlineData("Rec,", false)]
    [InlineData("a", false)]
    public void Only_keys_have_the_number_font_in_the_shortcuts(string word, bool key) => Assert.Equal(key, Shortcuts.IsKey(word));
}
