using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HSAssist.Core.Automation;
using HSAssist.Server;

namespace HSAssist.Desktop.Timeline;

/// <summary>
/// The choosers in a track's head while its automation shows, as Live's: under the name the device, under it the control; on
/// the right the volume and pan, under them the step the curve's values are rounded to. On a low track the two choosers are
/// side by side in the one line there is. A dot marks what is automated. "Show
/// automated parameters only" makes one list of both. Right-click clears envelopes.
/// </summary>
public sealed class AutomationHead : Panel
{
    private const double Gap = 2;
    private Control? _boxes;
    private readonly Studio _studio;
    private readonly TimelinePanel _timeline;
    private readonly string _lane;
    private readonly AutomationTarget _target;
    private readonly AutomationTrack _track;
    private readonly TextBlock _merged = new() { Text = "Automated only", FontSize = TextSize.Small, Foreground = Look.MutedBrush, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
    private DragBox _step = null!;
    private string? _stepFor;
    private readonly string _drawnWith;
    private bool _stacked = true;

    /// <summary>The device's chooser and its control's (the second alone lists the automated controls of all devices).</summary>
    public Chooser Device { get; } = new("Device") { FaceText = TextSize.Small };
    public Chooser Control { get; } = new("Control") { FaceText = TextSize.Small };
    internal DragBox StepBox => _step;

    public AutomationHead(Studio studio, TimelinePanel timeline, string lane, AutomationTarget target, AutomationTrack track)
    {
        (_studio, _timeline, _lane, _target, _track) = (studio, timeline, lane, target, track);
        Background = Brushes.Transparent;       // a right-click between the boxes counts too
        Device.Items = Devices;
        Device.Picked += i => PickDevice(i.Value as string);
        Control.Items = () => Controls(every: false);
        Control.Every = () => _target.AutomatedOnly ? null : Controls(every: true);
        Control.Opening += () => { if (Plugin() is { } d) _studio.Parameters.Load(_lane, d, again: true); };
        Control.Note = ControlsNote;
        Control.Picked += i => { if (i.Value is MenuControl c) PickControl(c); };
        (Func<string>, Action) last = (() => _target.AutomatedOnly ? "Show all parameters" : "Show automated parameters only", ToggleAutomatedOnly);
        Device.Last = Control.Last = last;
        Children.Add(Device);
        Children.Add(Control);
        Children.Add(_merged);
        track.More = Clears;
        _drawnWith = Automated();
        AddHandler(ContextRequestedEvent, (_, e) =>
        {
            // The volume and pan have the track's own menu.
            if (e.Source is Visual v && (v == _boxes || _boxes?.IsVisualAncestorOf(v) == true)) return;
            e.Handled = true;
            new ContextMenu { Classes = { "compact" }, ItemsSource = Menu().ToList() }.Open(this);
        }, RoutingStrategies.Bubble);
        Refresh();
    }

    /// <summary>The head's volume and pan boxes: on the right, on a track with room for them.</summary>
    public Control? Boxes
    {
        get => _boxes;
        set { if (_boxes is not null) Children.Remove(_boxes); _boxes = value; if (value is not null) Children.Add(value); InvalidateMeasure(); }
    }

    /// <summary>Device above control (true), or side by side.</summary>
    public bool Stacked { get => _stacked; set { if (_stacked == value) return; _stacked = value; InvalidateMeasure(); InvalidateArrange(); } }

    protected override Size MeasureOverride(Size available)
    {
        foreach (var child in Children) child.Measure(available);
        return new Size(0, _stacked ? 2 * Chooser.FaceHeight + Gap : Chooser.FaceHeight);
    }

    protected override Size ArrangeOverride(Size final)
    {
        double h = Chooser.FaceHeight, y = h + Gap, right = _stacked ? _boxes?.DesiredSize.Width ?? 0 : 0, w = final.Width - (right > 0 ? right + 4 : 0);
        // What has no room is laid out outside the head (which clips).
        var away = new Rect(0, -1000, right, h);
        Device.Arrange(new Rect(0, 0, _stacked ? w : (w - Gap) / 2, h));
        if (_target.AutomatedOnly) Control.Arrange(new Rect(0, 0, w, h));
        else if (_stacked) Control.Arrange(new Rect(0, y, w, h));
        else Control.Arrange(new Rect((w + Gap) / 2, 0, (w - Gap) / 2, h));
        _merged.Arrange(_target.AutomatedOnly && _stacked ? new Rect(1, y, w, h) : new Rect(0, -1000, w, h));
        _boxes?.Arrange(_stacked ? new Rect(final.Width - right, 0, right, h) : away);
        _step.Arrange(_stacked ? new Rect(final.Width - right, y, right, h) : away);
        return final;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _studio.ProjectChanged += OnChanged;
        _studio.Parameters.Changed += OnParameters;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _studio.ProjectChanged -= OnChanged;
        _studio.Parameters.Changed -= OnParameters;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnChanged()
    {
        if (_studio.Project is null) return;
        // A first curve, or one gone: the dots on the head's own boxes change too, which the heads are built with.
        if (Automated() != _drawnWith) Dispatcher.UIThread.Post(() => { if (_timeline.AutomationHeadOf(_lane) == this) _timeline.Rebuild(); });
        else Refresh();
    }

    private void OnParameters(string lane, string device)
    {
        if (!string.Equals(lane, _lane, StringComparison.OrdinalIgnoreCase)) return;
        if (Current().Device == device) Refresh();
        Control.Update();
    }

    // ---- What there is ----------------------------------------------------------------------------

    private AutomationFile File => AutomationEndpoints.Read(_studio.Project!);
    private HSAssist.Plugins.LaneChain Chain => Chains.Read(_studio.Project!).Of(_lane);
    private string Automated() => string.Join('|', AutomationMenu.Automated(File, Chain, _lane).Select(c => c.Id));

    private List<MenuControl> ControlsOf(string device, bool load = false)
    {
        var chain = Chain;
        var plugin = ChainEndpoints.Find(chain, device);
        if (load && plugin is not null) _studio.Parameters.Load(_lane, plugin);
        return AutomationMenu.Controls(File, chain, _lane, device, plugin is null ? null : _studio.Parameters.Known(plugin), _target.Knobs.Select(k => (k.Key, k.Value.Label)));
    }

    /// <summary>The device and control shown (no control: None, or a device whose control is still to be picked).</summary>
    private (string? Device, MenuControl? Control) Current()
    {
        if (_target.None) return (null, null);
        if (_target.Waiting is { } waiting) return (waiting, null);
        if (_target.DeviceKey is not { } key) return (AutomationMenu.Mixer, ControlsOf(AutomationMenu.Mixer).First(c => c.Mixer == _target.Parameter));
        string device = AutomationMenu.DeviceOf(key);
        return (device, ControlsOf(device).FirstOrDefault(c => c.Key == key));
    }

    private List<ChooserItem> Devices()
    {
        string? now = Current().Device;
        return [new("None", null, Current: now is null), .. AutomationMenu.Devices(File, Chain, _lane).Select(d => new ChooserItem(d.Name, d.Id, d.Automated, Current: d.Id == now))];
    }

    /// <summary>The plug-in whose controls are listed (null: the mixer, a built-in device, or none).</summary>
    private HSAssist.Plugins.ChainDevice? Plugin() =>
        !_target.AutomatedOnly && Current().Device is { } device && ChainEndpoints.Find(Chain, device) is { } d && !HSAssist.Plugins.LaneChain.IsNative(d) ? d : null;

    /// <summary>The mixer's and a built-in device's controls all; a plug-in's as in Live: the changed and automated ones, the rest by typing.</summary>
    private List<ChooserItem> Controls(bool every)
    {
        var (device, now) = Current();
        if (_target.AutomatedOnly) return [.. AutomationMenu.Automated(File, Chain, _lane).Select(c => new ChooserItem(c.FullName, c, true, c.Overridden, c.Id == now?.Id))];
        if (device is null) return [];
        var controls = ControlsOf(device, load: true);
        if (!every && Plugin() is not null) controls = AutomationMenu.Short(controls, _studio.Parameters.Of(_lane, device).List, now?.Id);
        return [.. controls.Select(c => new ChooserItem(c.Name, c, c.Automated, c.Overridden, c.Id == now?.Id))];
    }

    private string? ControlsNote()
    {
        if (_target.AutomatedOnly) return AutomationMenu.Automated(File, Chain, _lane).Count == 0 ? "Nothing automated yet" : null;
        if (Plugin() is not { } plugin) return null;
        var shelf = _studio.Parameters.Of(_lane, plugin.Id);
        if (shelf.List is not null) return Controls(every: false).Count == 0 ? "No changed parameters. Turn a knob in the plug-in or search." : null;
        return shelf.Error ?? "Reading the plug-in's controls…";
    }

    /// <summary>One of its lists is open.</summary>
    public bool Choosing => Device.IsOpen || Control.IsOpen;

    /// <summary>The boxes show what the target is now.</summary>
    public void Refresh()
    {
        if (_studio.Project is null) return;
        var devices = AutomationMenu.Devices(File, Chain, _lane);
        // Its device was removed, with nothing left of it on this track: back to the mixer.
        if ((_target.Waiting ?? (_target.DeviceKey is { } k ? AutomationMenu.DeviceOf(k) : null)) is { } gone && devices.All(d => d.Id != gone)) _target.DeviceKey = null;
        var (id, control) = Current();
        var device = devices.FirstOrDefault(d => d.Id == id);
        Device.IsVisible = !_target.AutomatedOnly;
        Device.Show(device?.Name ?? "None", device?.Automated == true, tip: device is null ? "Device: no automation shown" : null);
        Control.IsEnabled = _target.AutomatedOnly || device is not null;
        if (control is not null) Control.Show(_target.AutomatedOnly ? control.FullName : control.Name, control.Automated, control.Overridden, tip: control.FullName + (control.Overridden ? " (automation overridden)" : ""));
        else Control.Show(device is null && !_target.AutomatedOnly ? "" : "Choose a control", faint: true);
        ShowStep();
        _track.IsHitTestVisible = _target.Shows;       // nothing shown: the clicks are the track's own
        _track.InvalidateVisual();
        InvalidateArrange();
    }

    /// <summary>The step box, made anew for another control (its range and unit are the control's).</summary>
    private void ShowStep()
    {
        string id = _target.Id;
        double step = _track.Step;
        if (_stepFor != id)
        {
            bool device = _target.DeviceKey is not null;
            var mixer = _target.Parameter;
            var native = AutomationMenu.NativeOf(Chain, _target.DeviceKey);
            var (max, by) = native is { Switch: true } ? (1, 1) : AutomationMenu.StepRange(mixer, device);
            double Rounded(double v) => Math.Round(Math.Round(v / by) * by, 4);
            var box = new DragBox(step, 0, Math.Max(max, step), device ? AutomationFile.DefaultDeviceStep : AutomationFile.Range(mixer).Step, max / 100,
                                  v => StepLabel(AutomationMenu.StepText(mixer, native, device, Rounded(v))), DragBox.PanFill, "Step: values are rounded to it (drag; double-click: default)") { Height = Chooser.FaceHeight, Width = double.NaN, Words = true };
            box.Committed += v => _track.SetStep(Rounded(v));
            if (_step is not null) Children.Remove(_step);
            _step = box;
            Children.Add(box);
            _stepFor = id;
        }
        else _step.Show(step);
        _step.IsVisible = _target.Shows;
    }

    /// <summary>The box is under two others: its name is in it as long as there is room.</summary>
    private static string StepLabel(string value) => value.Length > 7 ? value : $"Step {value}";

    // ---- Picking ----------------------------------------------------------------------------------

    /// <summary>A device from the first chooser (null: None): on the control it showed last, else its first automated one.</summary>
    public void PickDevice(string? device)
    {
        if (device is null) { _target.None = true; Refresh(); return; }
        var controls = ControlsOf(device, load: true);
        bool plugin = ChainEndpoints.Find(Chain, device) is { } d && !HSAssist.Plugins.LaneChain.IsNative(d);
        if (AutomationMenu.First(controls, _target.Last.GetValueOrDefault(device), known: !plugin) is { } control) PickControl(control);
        else { _target.Waiting = device; Refresh(); }
    }

    /// <summary>A control from the second chooser (or the merged list).</summary>
    public void PickControl(MenuControl control)
    {
        if (control.Mixer is { } mixer)
        {
            _target.Parameter = mixer;
            _target.DeviceKey = null;
            _target.Last[AutomationMenu.Mixer] = mixer.ToString();
        }
        else if (control.Key is { } key)
        {
            if (!control.Automated) StandAt(control, key);
            _target.DeviceKey = key;
        }
        Refresh();
    }

    /// <summary>A control without a curve is shown as a line where it stands: read from the device's settings, or from the plug-in.</summary>
    private void StandAt(MenuControl control, string key)
    {
        if (AutomationMenu.NativeOf(Chain, key) is { } native && ChainEndpoints.Find(Chain, control.Device) is { } d)
        {
            _target.Knobs[key] = new($"{d.Name}: {native.Title}", native.Normalized(Osu.Effects.NativeDevices.ValueOf(d.Path, d.State, native.Id)), native.Switch ? 1 : 0) { Drawn = true };
            return;
        }
        if (ChainEndpoints.Find(Chain, control.Device) is not { } plugin || !uint.TryParse(key[(control.Device.Length + 1)..], out uint id)) return;
        void Put()
        {
            if (_studio.Parameters.Of(_lane, control.Device).Find(id) is { } x) _target.Knobs[key] = new($"{plugin.Name}: {x.Title}", x.Value, x.StepCount) { Drawn = true };
        }
        _target.Knobs.TryAdd(key, new($"{plugin.Name}: {control.Name}", _studio.Parameters.Known(plugin)?.FirstOrDefault(x => x.Id == id)?.Value ?? 0.5, 0) { Drawn = true });
        Put();
        // The list may be a while old: the value as it is now.
        _studio.Parameters.Load(_lane, plugin, again: true, then: () => { Put(); _track.InvalidateVisual(); });
    }

    public void ToggleAutomatedOnly()
    {
        _target.AutomatedOnly = !_target.AutomatedOnly;
        // On to something the list holds.
        if (_target.AutomatedOnly && Current().Control is not { Automated: true } && AutomationMenu.Automated(File, Chain, _lane).FirstOrDefault() is { } first) PickControl(first);
        else Refresh();
    }

    // ---- Clearing ---------------------------------------------------------------------------------

    /// <summary>The header's menu: clear what is shown, its device's, the track's; re-enable what a hand overrode.</summary>
    internal IEnumerable<Control> Menu()
    {
        foreach (var item in Clears()) yield return item;
        if (Current().Control is { Overridden: true } control)
        {
            yield return new Separator();
            yield return Item("Re-enable automation", true, () =>
            {
                AutomationEndpoints.SetOverride(_studio.Project!, control.Key is { } key ? AutomationFile.DeviceKeyOf(_lane, key) : AutomationFile.KeyOf(_lane, control.Mixer!.Value), false);
                _studio.Changed();
                _timeline.Rebuild();        // the head's own box follows again
            });
        }
    }

    private IEnumerable<Control> Clears()
    {
        var file = File;
        var (id, control) = Current();
        var device = AutomationMenu.Devices(file, Chain, _lane).FirstOrDefault(d => d.Id == id);
        yield return Item("Delete automation", control?.Automated == true, () => Clear(f => AutomationMenu.Clear(f, _lane, control!) ? 1 : 0, control!.FullName));
        if (device is not null)
            yield return Item($"Delete all automation of {device.Name}", device.Automated, () => Clear(f => AutomationMenu.ClearDevice(f, _lane, device.Id), device.Name));
        yield return Item("Delete all automation of this track", AutomationMenu.Devices(file, Chain, _lane).Any(d => d.Automated), () => Clear(f => AutomationMenu.ClearTrack(f, _lane), _studio.NameOf(_lane)));
    }

    private static MenuItem Item(string header, bool enabled, Action act)
    {
        // An underscore in a plug-in's name is no access key.
        var item = new MenuItem { Header = new TextBlock { Text = header, Foreground = enabled ? Look.InkBrush : Look.FaintBrush }, IsEnabled = enabled, Tag = header };
        item.Click += (_, _) => act();
        return item;
    }

    /// <summary>One change of the file, so one undo.</summary>
    private void Clear(Func<AutomationFile, int> clear, string what)
    {
        int n = 0;
        if (!AutomationEndpoints.Change(_studio.Project!, f => (n = clear(f)) > 0)) return;
        _studio.Changed();
        _studio.Say(n == 1 ? $"Deleted the automation of {what}." : $"Deleted {n} automation curves of {what}.", info: true);
    }
}
