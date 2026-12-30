using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HSAssist.Core.Audio;
using HSAssist.Core.Sounds;
using HSAssist.Osu;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// Export to osu! (Ctrl+Shift+R): pick the mapset and its difficulties, give each lane a sample set
/// and slot, set the options, then a dry run works everything out on copies in the project folder
/// (nothing in the mapset changes) and shows what would change in a strip over the settings; Write copies exactly that into the
/// mapset after backing up every file it replaces or removes; a backup can be restored.
/// </summary>
public sealed partial class ExportDialog : Window
{
    private readonly Studio _studio;
    private readonly StackPanel _root = new() { Spacing = 12, Margin = new Thickness(16) };
    private readonly StackPanel _report = new() { Spacing = 6 };
    /// <summary>The dry run's result, a strip over the settings.</summary>
    private readonly Border _reportCard;
    /// <summary>The bar under the sections: Dry run, and what it does.</summary>
    private readonly Border _footer = new() { Background = Look.SurfaceBrush, BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(16, 10) };
    /// <summary>A plug-in that takes long, over that bar: this window covers the main one's status bar, which says it too.</summary>
    private readonly SlowNotice _slow = new() { Margin = new Thickness(16, 8), Wrapping = TextWrapping.Wrap };
    /// <summary>The tag of the buttons that write to the mapset.</summary>
    private const string ChangesMapset = "changes the mapset";
    private bool _busy;
    private readonly ScrollViewer _scroll;
    private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 1, Height = 6, MinHeight = 6, HorizontalAlignment = HorizontalAlignment.Stretch };
    /// <summary>The line under that bar.</summary>
    private readonly ExportStatus _status = new();
    private readonly TimingFollower? _follower;
    /// <summary>The map's timing the user chose to export without: asked again only when the map changes once more.</summary>
    private string? _withoutTiming;

    /// <param name="follower">Compares the project's timing with the map's before a dry run and before writing.</param>
    public ExportDialog(Studio studio, TimingFollower? follower = null)
    {
        _studio = studio;
        _follower = follower;
        _reportCard = new Border { Background = Look.SurfaceBrush, BorderBrush = Look.LineBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 12), Child = _report };
        Title = "Export to osu!";
        Width = 900;
        Height = 820;
        MinWidth = 740;       // the lane columns and the footer need this much; narrower scrolls
        MinHeight = 480;
        Background = Look.BgBrush;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var layout = new DockPanel();
        DockPanel.SetDock(_footer, Dock.Bottom);
        layout.Children.Add(_footer);
        DockPanel.SetDock(_slow, Dock.Bottom);
        layout.Children.Add(_slow);
        void Slow() => _slow.Show(_studio.SlowPlugin is { } slow ? _studio.SlowText(slow) : null, _studio.StopsSlow);
        _studio.SlowChanged += Slow;
        _slow.StopClicked += _studio.StopSlow;
        Slow();
        layout.Children.Add(_scroll = new ScrollViewer { Content = _root });
        Content = layout;
        // Esc closes, but not under a running dry run. Enter presses nothing here, not even the focused Write or
        // Restore: those change the mapset, so they take a click (or Space).
        DialogKeys.Attach(this, stay: () => _busy);
        Closing += (_, e) => e.Cancel = _result == Result.Changing;       // half a mapset is written: it takes a moment
        AddHandler(Avalonia.Input.InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter && e.Source is Button { Tag: ChangesMapset }) e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Closed += (_, _) => { _closed = true; _readings++; _measures++; _studio.SlowChanged -= Slow; };       // one that is still going on stops
        _kept = _studio.DryRuns.GetValueOrDefault(P.OutDir);
        if (_kept?.Current(_studio, P) == true) (_result, _plan, _summary) = (Result.Ready, _kept.Plan, _kept.Summary);
        Build();
        LookAgain();
    }

    /// <summary>The project's last dry run, this window's or an earlier one's.</summary>
    private KeptDryRun? _kept;
    /// <summary>The time (seconds) the timeline is to show when the window has closed.</summary>
    public double? GoTo { get; private set; }
    /// <summary>The track the timeline is to select then.</summary>
    public string? SelectTrack { get; private set; }

    /// <summary>The project may have got hits since the dry run: which clicks still have none is looked up beside the window.</summary>
    private async void LookAgain()
    {
        try { if (_kept is { } kept && await kept.LookAgain(_studio, P) && !_busy && IsVisible) Build(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { /* the dry run's own list stays */ }
    }

    private ProjectSession P => _studio.Project!;
    private OsuEndpoints.OsuSettings Settings => OsuEndpoints.SettingsOf(P);

    private void Update(OsuEndpoints.OsuSettings next)
    {
        OsuEndpoints.SetSettings(P, next);
        Outdate();
        Build();
    }

    /// <summary>What still runs beside the window has nothing to show in it any more, and the project may be closed too.</summary>
    private bool _closed;

    private void Build()
    {
        if (_closed || _studio.Project is not { } p) return;
        var s = Settings;
        string? mapset = s.MapsetFolder ?? OsuEndpoints.SuggestedMapsetOf(p);
        _root.Children.Clear();
        foreach (var card in new[] { SilentCard(s), MapsetCard(p, s, mapset), TracksCard(p, s), OptionsCard(p, s), BackupsCard(p) })
            if (card is not null) _root.Children.Add(card);
        _footer.Child = Footer(s, mapset);
        BuildResult();
        Measure(p, s with { MapsetFolder = mapset });
    }

    /// <summary>There is something to write into: a difficulty, or the preview.</summary>
    private static bool Ticked(OsuEndpoints.OsuSettings s) => s.Difficulties.Count > 0 || s.PreviewDifficulty;

    /// <summary>The size bar, what is still missing, and Dry run.</summary>
    private DockPanel Footer(OsuEndpoints.OsuSettings s, string? mapset)
    {
        var dryRun = new Button { Content = _busy ? "Working…" : "Dry run", IsEnabled = !_busy && mapset is not null && Ticked(s), MinWidth = 96, HorizontalContentAlignment = HorizontalAlignment.Center };
        // One gold button at a time: Write, while there is a result to write.
        if (_result is not (Result.Ready or Result.Written or Result.Asking)) dryRun.Classes.Add("primary");
        ToolTip.SetTip(dryRun, "Changes nothing in the mapset");
        dryRun.Click += (_, _) => DryRun();
        dryRun.Margin = new Thickness(16, 0, 0, 0);
        var footer = new DockPanel();
        DockPanel.SetDock(dryRun, Dock.Right);
        footer.Children.Add(dryRun);
        if (mapset is null || !Ticked(s))
        {
            var missing = new TextBlock { Text = mapset is null ? "Pick a mapset" : "Tick a difficulty", FontSize = TextSize.Text, Foreground = Look.MutedBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };
            DockPanel.SetDock(missing, Dock.Right);
            footer.Children.Add(missing);
        }
        (_gauge.Parent as Panel)?.Children.Remove(_gauge);
        footer.Children.Add(_gauge);
        return footer;
    }

    // ---- The result: a strip over the settings ---------------------------------------------

    /// <summary>What the strip over the settings shows.</summary>
    private enum Result { None, Asking, Running, Ready, OutOfDate, Changing, Written, Stopped }
    private Result _result;
    private ApplyPlan? _plan;
    private ExportSummary? _summary;
    private WriteResult? _written;
    private string _stopped = "";
    private bool _allWarnings;

    /// <summary>A setting or the mapset changed: what the last dry run found no longer holds, and cannot be written.</summary>
    private void Outdate()
    {
        if (_result == Result.Ready) _result = Result.OutOfDate;
        else if (_result is Result.Written or Result.Stopped or Result.Asking) _result = Result.None;
    }

    private void ShowResult(Result result)
    {
        _result = result;
        Build();
        // The strip is over the settings: brought into view, wherever they were scrolled to.
        Dispatcher.UIThread.Post(() => _scroll.Offset = default, DispatcherPriority.Loaded);
    }

    private static TextBlock Line(string text, IBrush colour, double size = TextSize.Text) => new() { Text = text, Foreground = colour, FontSize = size, TextWrapping = TextWrapping.Wrap };

    /// <summary>A title with its buttons at the right end.</summary>
    private static DockPanel Head(string title, IBrush colour, params Control[] buttons)
    {
        var right = Row(buttons);
        DockPanel.SetDock(right, Dock.Right);
        return new DockPanel { Children = { right, new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, Foreground = colour, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap } } };
    }

    private void BuildResult()
    {
        _report.Children.Clear();
        _report.Opacity = 1;
        switch (_result)
        {
            case Result.Asking: Ask(); break;
            case Result.Running:
                // The window shows the job's bar too, with its own Cancel.
                var stop = new Button { Content = "Cancel" };
                stop.Click += (_, _) => _studio.CancelJob();
                _report.Children.Add(Head("Dry run…", Look.InkBrush, stop));
                _report.Children.AddRange([_bar, _status]);
                break;
            case Result.Changing:
                _report.Children.Add(Head(_changing, Look.InkBrush));
                _report.Children.AddRange([_bar, _status]);
                break;
            case Result.Stopped: _report.Children.Add(Head(_stopped, Look.ErrorBrush)); break;
            case Result.Ready or Result.OutOfDate when _summary is { } found: Found(found, _result == Result.Ready); break;
            case Result.Written when _written is { } done: Written(done); break;
        }
        if (_report.Children.Count > 0) _root.Children.Insert(0, _reportCard);
    }

    /// <summary>What the dry run found: the numbers, dropped hits, then the other warnings.</summary>
    private void Found(ExportSummary found, bool current)
    {
        if (!current) _report.Children.Add(Head("Out of date. Run it again", Look.InkBrush));
        else if (found.Files == 0) _report.Children.Add(Head("Dry run done. Nothing to change", Look.InkBrush));
        else
        {
            var write = new Button { Tag = ChangesMapset, Content = $"Write {ExportSummary.N(found.Files)} file{(found.Files == 1 ? "" : "s")} into the mapset", Classes = { "primary" } };
            write.Click += (_, _) => Write();
            ToolTip.SetTip(write, "Backs up what it changes. Close the map in the osu! editor first");
            _report.Children.Add(Head("Dry run done", Look.InkBrush, write));
        }
        var body = new StackPanel { Spacing = 6, Opacity = current ? 1 : 0.55 };
        _report.Children.Add(body);
        foreach (string dropped in found.DroppedLines) body.Children.Add(Line(dropped, Look.FlagBrush, TextSize.Body));
        if (_withoutTiming is not null) body.Children.Add(Line("Made with the project's old timing: hits off the map's new timing are dropped.", Look.FlagBrush));
        body.Children.Add(Line($"{found.FilesText}  ·  {(found.DroppedLines.Count > 0 ? found.LandedText : found.HitsText)}", Look.InkBrush, TextSize.Body));
        foreach (var d in _plan!.Difficulties.Where(d => d.Error is null))
            body.Children.Add(Look.Dim(d.WillWrite ? $"{d.Version}: {ExportSummary.N(d.ObjectsChanged)} objects change" : $"{d.Version}: not written ({(d.TimingSafe ? "nothing in it changes" : "its timing would change")})"));
        if (found.Preview is { Alone: false }) body.Children.Add(Look.Dim(found.PreviewText!));
        if (found.LimitedText is { } limited)
        {
            var line = Line(found.LimitedTracks.Count == 0 ? $"{limited}." : $"{limited}. Turn one of these down:", Look.FlagBrush);
            ToolTip.SetTip(line, "Sounds at one moment share a file. Too loud together, the file is held under full scale");
            var tracks = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 4, LineSpacing = 4 };
            foreach (var t in found.LimitedTracks)
            {
                var show = SmallButton($"{_studio.NameOf(t.Track)}  ·  {ExportSummary.Db(t.WorstDb)}");
                ToolTip.SetTip(show, $"{ExportSummary.N(t.Files)} limited file{(t.Files == 1 ? "" : "s")}, by up to {ExportSummary.Db(t.WorstDb)}. Click: select the track");
                show.Click += (_, _) => { SelectTrack = t.Track; Close(); };
                tracks.Children.Add(show);
            }
            body.Children.Add(line);
            body.Children.Add(tracks);
        }
        if (found.Warnings.Count == 0) return;
        const int few = 4;
        // Where none of them costs anything, there is nothing to warn of.
        body.Children.Add(Line($"{ExportSummary.N(found.Warnings.Count)} {(found.Warnings.All(w => w.Note) ? "note" : "warning")}{(found.Warnings.Count == 1 ? "" : "s")}", Look.InkBrush));
        foreach (var w in found.Warnings.Take(_allWarnings ? int.MaxValue : few)) body.Children.Add(Line(w.Text, w.Note ? Look.InkBrush : Look.FlagBrush));
        if (found.Warnings.Count <= few) return;
        var more = new Button { Content = _allWarnings ? "Show fewer" : $"Show all {ExportSummary.N(found.Warnings.Count)}" };
        more.Click += (_, _) => { _allWarnings = !_allWarnings; Build(); };
        body.Children.Add(Row(more));
    }

    private static string Counts(WriteResult done) => $"{ExportSummary.N(done.Created)} new, {ExportSummary.N(done.Replaced)} replaced, {ExportSummary.N(done.Removed)} removed";

    private void Written(WriteResult done)
    {
        var show = new Button { Content = "Show backup" };
        show.Click += (_, _) => Shell.Reveal(done.BackupFolder);
        var back = new Button { Tag = ChangesMapset, Content = "Restore the mapset" };
        ToolTip.SetTip(back, "Undoes this write");
        back.Click += (_, _) => Restore(done.BackupFolder);
        _report.Children.Add(Head("Written", Look.InkBrush, show, back));
        _report.Children.Add(Line($"{Counts(done)}{(_summary is { } s ? $"  ·  {s.HitsText}" : "")}", Look.InkBrush, TextSize.Body));
        _report.Children.Add(Look.Dim("Reload the map in the osu! editor."));
        if (_cleaned is not { } c) return;
        var went = new[] { (c.Sounds, "rendered sound"), (c.Backups, "older backup") }.Where(x => x.Item1 > 0).Select(x => $"{ExportSummary.N(x.Item1)} {x.Item2}{(x.Item1 == 1 ? "" : "s")}");
        _report.Children.Add(Look.Dim($"Removed {string.Join(" and ", went)} nothing uses ({ExportSummary.Size(c.Bytes)})."));
    }

    // ---- The map's timing --------------------------------------------------------------------

    /// <summary>
    /// Before a dry run or a write: true when the map's timing is the project's, or the user already chose to go on without it.
    /// Otherwise the strip asks, and nothing runs.
    /// </summary>
    private bool TimingIsSettled()
    {
        if (_follower is null) return true;
        var now = _follower.LookNow();
        if (now.State != TimingState.Changed) { _withoutTiming = null; return true; }
        if (_withoutTiming == now.What) return true;
        ShowResult(Result.Asking);
        return false;
    }

    private void Ask()
    {
        if (_follower is not { State: { State: TimingState.Changed } now }) { _result = Result.None; return; }
        var update = new Button { Content = "Update and dry run", Classes = { "primary" } };
        update.Click += (_, _) =>
        {
            _follower.Update();
            OsuEndpoints.SetSettings(P, Settings);      // a dry run from before no longer matches
            if (_follower.State.State != TimingState.Changed) DryRun(); else ShowResult(Result.None);
        };
        var skip = new Button { Content = "Keep the old timing" };
        skip.Click += (_, _) => { _withoutTiming = now.What; DryRun(); };
        _report.Children.Add(Head("The map's timing changed", Look.InkBrush, skip, update));
        _report.Children.Add(Line($"{now.What}: {_follower.Plan?.Moving}.", Look.InkBrush, TextSize.Body));
        _report.Children.Add(Look.Dim("Keeping the old timing drops the hits off the new one."));
    }

    // ---- Dry run and write ---------------------------------------------------------------------

    /// <summary>How far the job of this window is, in the bar and in the line under it.</summary>
    private void ShowJob()
    {
        if (_studio.Job is not { } job) return;
        _bar.Value = job.Fraction;
        _status.Show(job.Export, job.Memory, job.Cancelling, waits: _studio.SlowPlugin is not null);
    }

    private void DryRun()
    {
        if (!TimingIsSettled()) return;
        _busy = true;
        (_plan, _summary, _written, _allWarnings) = (null, null, null, false);       // nothing old stays to look current
        _bar.Value = 0;
        _status.Show(null);
        ShowResult(Result.Running);
        var p = P;
        bool cancelled = false;
        void Moved() { cancelled |= _studio.Job is { Cancelling: true }; ShowJob(); }
        _studio.JobChanged += Moved;
        _studio.Start(Run);
        async Task Run()
        {
            var mutes = _studio.Mutes;
            string? error = null;
            string state = "";
            var result = await _studio.RunExport("osu! dry run", (progress, cancel) =>
            {
                try
                {
                    using var room = _studio.Engine.MakeRoom(p, () => ReferenceEquals(_studio.Project, p), cancel);
                    _studio.Plugins.KeepSettings(cancel);         // what open plug-in windows show now belongs to it
                    state = KeptDryRun.StateOf(_studio, p);
                    var (plan, _) = OsuEndpoints.DryRun(p, _studio.Plugins, progress, cancel, mutes);
                    return ((ApplyPlan Plan, ExportSummary Summary)?)(plan, ExportSummary.Of(plan));
                }
                catch (Exception e) { error = e.Message; throw; }       // said in the strip too, where the user is looking
            });
            _studio.JobChanged -= Moved;
            _busy = false;
            if (result is { } r) (_plan, _summary, _kept) = (r.Plan, r.Summary, _studio.DryRuns[p.OutDir] = new KeptDryRun(r.Plan, r.Summary, state));
            else _stopped = cancelled ? "Dry run cancelled." : $"The dry run failed: {error ?? "try again"}";
            ShowResult(result is null ? Result.Stopped : Result.Ready);
            Shell.Flash(this);
        }
    }

    /// <summary>
    /// A change of the mapset as a job like the dry run, with its bar: it may be thousands of files, and a virus scanner looks into each.
    /// It cannot be cancelled halfway. Null: it failed, and the strip and the status bar say why.
    /// </summary>
    private async Task<T?> Change<T>(string what, string failed, Func<ExportProgress, T> work) where T : class
    {
        _busy = true;
        _bar.Value = 0;
        _status.Show(null);
        _changing = $"{what}…";
        ShowResult(Result.Changing);
        _studio.JobChanged += ShowJob;
        string? error = null;
        var result = await _studio.RunExport(what, (progress, _) =>
        {
            try { return work(progress); }
            catch (Exception e) { error = e.Message; throw; }
        }, canCancel: false);
        _studio.JobChanged -= ShowJob;
        _busy = false;
        _stopped = $"{failed}: {error ?? "something else is still running. Try again when it is done"}";
        if (result is null) ShowResult(Result.Stopped);
        return result;
    }
    private string _changing = "";

    private async void Write()
    {
        if (_busy || !TimingIsSettled()) return;
        var p = P;
        // What it changes in the project is changed on the window's thread, as every edit is.
        void Edit(Action change) => Dispatcher.UIThread.Invoke(() => _studio.History.Aside(() => { change(); return true; }));
        var written = await Change("Writing into the mapset", "Not written", progress => OsuEndpoints.Write(p, progress, Edit));
        _studio.Changed();      // lanes may play the project's own copies of their samples now
        if (written is not null)
        {
            _studio.Say($"Written: {Counts(written)}.", info: true, reveal: written.BackupFolder);
            (_written, _cleaned) = (written, null);
            ShowResult(Result.Written);
            CleanUp(p, _plan!.Options.MapsetFolder);
        }
        Shell.Flash(this);
    }

    private async void Restore(string backup)
    {
        if (_busy) return;
        var p = P;
        if (await Change("Putting the mapset back", "Not restored", progress => OsuEndpoints.Restore(p, backup, progress)) is null) return;
        _studio.Say("Mapset restored from the backup.", info: true);
        ShowResult(Result.None);
    }

    private OsuEndpoints.Cleaned? _cleaned;

    /// <summary>What the write left behind that nothing needs, beside the window; the strip says what went.</summary>
    private async void CleanUp(ProjectSession p, string mapset)
    {
        var cleaned = await Task.Run(() => OsuEndpoints.CleanUp(p, mapset));
        if (_closed || _result != Result.Written || cleaned is { Backups: 0, Sounds: 0 }) return;
        _cleaned = cleaned;
        Build();
    }
}
