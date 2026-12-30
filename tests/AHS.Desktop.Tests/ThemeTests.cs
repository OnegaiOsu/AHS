using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Media;

namespace AHS.Desktop.Tests;

/// <summary>Every theme's colours: texts can be read, track colours are seen and told apart, and all of them can be picked.</summary>
public sealed class ThemeTests
{
    public static TheoryData<string> Ids { get { var ids = new TheoryData<string>(); foreach (var p in Palette.All) ids.Add(p.Id); return ids; } }
    public static TheoryData<string> LightIds { get { var ids = new TheoryData<string>(); foreach (var p in Palette.All.Where(p => p.Light)) ids.Add(p.Id); return ids; } }

    private static readonly Color[] Tracks = [.. Look.LaneDefaults.Values, Look.MidiDefault];

    /// <summary>The colours a text has, each with the grounds it is used on.</summary>
    private static IEnumerable<(string Text, Color Ink, string Ground, Color On)> Texts(Palette p)
    {
        (string, string)[] panels = [("Bg", p.Bg), ("Surface", p.Surface), ("SurfaceRaised", p.SurfaceRaised)];
        (string, string)[] boxes = [("Field", p.Field), ("Button", p.Button)];
        (string, string)[] wells = [("Sunken", p.Sunken), ("PadOff", p.PadOff), ("PadOffAlt", p.PadOffAlt)];
        (string, string)[] hovered = [("SurfaceHover", p.SurfaceHover), ("ButtonHover", p.ButtonHover)];
        (string Text, string Ink, (string Name, string Colour)[] On)[] all =
        [
            ("Ink", p.Ink, [.. panels, .. boxes, .. wells, .. hovered, ("AccentSoft", p.AccentSoft), ("FlagSoft", p.FlagSoft), ("ErrorSoft", p.ErrorSoft), ("PositiveSoft", p.PositiveSoft)]),
            ("InkMuted", p.InkMuted, [.. panels, .. boxes, .. wells, .. hovered, ("AccentSoft", p.AccentSoft)]),
            ("InkFaint", p.InkFaint, [.. panels, .. boxes]),
            ("Flag", p.Flag, panels), ("Error", p.Error, panels), ("Positive", p.Positive, panels),
            ("OnAccent", p.OnAccent, [("Accent", p.Accent), ("AccentHover", p.AccentHover), ("Selected", p.Selected)]),
            ("OnLane", p.OnLane, [.. p.Groups.Select((g, i) => ($"Groups {i}", g))]),
        ];
        foreach (var (text, ink, on) in all)
            foreach (var (ground, colour) in on) yield return (text, Color.Parse(ink), ground, Color.Parse(colour));
        foreach (var (text, hex) in new[] { ("the highlight as a text", p.Accent), ("the recording red as a text", p.Record), ("the violet as a text", Look.MidiDefault.ToString()) })
            foreach (var (ground, colour) in panels.Concat([("Sunken", p.Sunken), ("Field", p.Field)])) yield return (text, p.AsText(hex), ground, Color.Parse(colour));
        var record = Color.Parse(p.Record);
        yield return ("on what records", Look.TextOn(record), "Record", record);
        foreach (var track in Tracks)
        {
            yield return ("a track's name", Look.TextOn(track), $"the track colour {track}", track);
            yield return ("a note's name", Look.TextOn(p.Mark(track)), $"the mark {p.Mark(track)}", p.Mark(track));
        }
    }

    [Theory, MemberData(nameof(Ids))]
    public void Every_text_colour_reads_on_every_ground_it_is_used_on(string id)
    {
        var faint = Texts(Palette.Of(id)).Select(x => (x.Text, x.Ground, To1: Shades.Contrast(x.Ink, x.On))).Where(x => x.To1 < 4.5).ToList();
        Assert.True(faint.Count == 0, string.Join("\n", faint.Select(x => $"{x.Text} on {x.Ground}: {x.To1:0.00} to 1")));
    }

    /// <summary>Plug-in windows have Concrete's title bar in Concrete, and in every other theme the one Windows gives them.</summary>
    [Theory, MemberData(nameof(Ids))]
    public void Only_concrete_has_a_title_bar_of_its_own_for_plug_in_windows(string id)
    {
        var p = Palette.Of(id);
        Assert.Equal(id == "concrete" ? "#ababab #0c0c0c" : null, p.TitleBar);
        if (p.TitleBar?.Split(' ') is [var bar, var text]) Assert.True(Shades.Contrast(Color.Parse(bar), Color.Parse(text)) >= 4.5);
    }

    [Fact]
    public void The_plug_in_host_is_told_of_it_as_it_starts() => Ui.Run(() => Assert.Equal(Look.Theme.TitleBar, Environment.GetEnvironmentVariable("AHS_TITLE_BAR")));

    /// <summary>The track colours are light, for black text on them: drawn as they are, a hit or a note would be lost on a light ground.</summary>
    [Theory, MemberData(nameof(LightIds))]
    public void On_a_light_theme_what_is_drawn_in_a_tracks_colour_is_seen_and_told_apart(string id)
    {
        var p = Palette.Of(id);
        foreach (var track in Look.TrackColours.SelectMany(row => row).Select(Color.Parse).Concat(Tracks))
            foreach (string ground in new[] { p.Sunken, p.PadOff, p.PadOffAlt, p.KeyIn, p.KeyInBlack })
                Assert.True(Shades.Contrast(p.Mark(track), Color.Parse(ground)) >= 2.4, $"{track} as {p.Mark(track)} on {ground}: {Shades.Contrast(p.Mark(track), Color.Parse(ground)):0.00} to 1");
        foreach (var (a, b) in Tracks.SelectMany((a, i) => Tracks.Skip(i + 1).Select(b => (a, b))))
            Assert.True(Shades.Distance(p.Mark(a), p.Mark(b)) >= 0.022, $"{a} and {b}: {Shades.Distance(p.Mark(a), p.Mark(b)):0.000}, as picked {Shades.Distance(a, b):0.000}");
    }

    [Theory, MemberData(nameof(Ids))]
    public void On_a_dark_theme_a_tracks_colour_stays_as_it_was_picked(string id)
    {
        var p = Palette.Of(id);
        Assert.All(Tracks, t => Assert.Equal(!p.Light, p.Mark(t) == t));
    }

    [Theory]
    [InlineData("plum", "plum")]
    [InlineData("MONO-OLED", "mono-oled")]
    [InlineData("a theme of a later version", "graphite")]
    [InlineData("", "graphite")]
    [InlineData(null, "graphite")]
    public void A_theme_this_version_does_not_know_is_the_default(string? saved, string shown) => Assert.Equal(shown, Palette.Of(saved).Id);

    [Fact]
    public void The_settings_offer_all_eight_and_keep_the_default_for_one_they_do_not_know() => Ui.Run(() =>
    {
        using var d = new Desk();
        var before = AHS.Server.AppSettings.Load();
        try
        {
            (before with { Theme = "a theme of a later version" }).Save();
            var settings = new SettingsDialog(d.Studio);
            settings.Show(d.Window);
            settings.ShowPage("Look");
            Ui.Pump(50);
            var themes = new Hand(settings).Seen<ComboBox>().Single(c => c.Items.Contains("Graphite"));
            Assert.Equal(["Dark", "Graphite", "Plum", "Slate", "Mono", "Mono OLED", "Concrete", "Daylight"], themes.Items.Cast<string>());
            Assert.Equal("Graphite", themes.SelectedItem);
            settings.Close();
        }
        finally { before.Save(); }
    });

    /// <summary>A process has one theme, from its start to its end: the windows are looked at in another one by a run of their tests of its own.</summary>
    [Theory]
    [InlineData("concrete")]
    [InlineData("slate")]
    public async Task Every_text_in_the_windows_reads_and_is_whole_in_a_light_and_a_dark_theme_too(string id)
    {
        string temp = Path.Combine(Path.GetTempPath(), $"theme-{id}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            ["test", typeof(ThemeTests).Assembly.Location, "--filter", $"FullyQualifiedName~{nameof(TextTests)}|FullyQualifiedName~{nameof(OpenScreenTests)}|FullyQualifiedName~{nameof(The_plug_in_host_is_told_of_it_as_it_starts)}"])
        {
            RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory,
        };
        start.Environment["AHS_THEME"] = id;
        foreach (string name in new[] { "TMP", "TEMP", "TMPDIR" }) start.Environment[name] = temp;
        using var run = Process.Start(start)!;
        var said = run.StandardOutput.ReadToEndAsync();
        using var end = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try { await run.WaitForExitAsync(end.Token); }
        catch (OperationCanceledException) { run.Kill(entireProcessTree: true); }
        string all = await said;
        Assert.True(!end.IsCancellationRequested && run.ExitCode == 0 && all.Contains("Passed!"), $"{id}:\n{all}");
        try { Directory.Delete(temp, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* goes with the run's own folder */ }
    }
}
