using System.Runtime.InteropServices;
using AHS.Plugins;
using NAudio.Vst3;

namespace AHS.PluginHost;

/// <summary>
/// A chain device's editor: a live instance of the plug-in with the device's state, its own view in
/// a small window that floats over the app (owned by the app's main window, so it stays in front of
/// it and minimises with it). What is changed in it becomes the device's settings (<see cref="SettingsWatch"/>).
/// </summary>
internal sealed class EditorWindow : Form, SettingsWatch.IPlugin
{
    /// <summary>The window edits the live engine's instance (heard at once); it is not the window's to dispose.</summary>
    public bool Shared { get; }
    private readonly Panel _host = new() { Margin = Padding.Empty };
    private Vst3PluginView? _view;
    private readonly long _owner;
    private bool _resizing;

    public string Key { get; }
    /// <summary>What it was opened with.</summary>
    public OpenEditorArgs Args { get; }
    private readonly string _lane, _device;
    public LoadedPlugin Loaded { get; }
    public Vst3Plugin Plugin => Loaded.Plugin;
    /// <summary>The plug-in's number in the record.</summary>
    public int Number => Loaded.Number;
    /// <summary>Tells its settings as they change. Null for a check, and when the window closes because its live instance went with its device: they are nobody's then.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public SettingsWatch? Settings { get; set; }
    /// <summary>The automation of a live window's knobs (null: the window is not on a live instance).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public IDisposable? Knobs { get; set; }
    /// <summary>Playback, for a live instance: it is what brings the last edits into the plug-in's processor.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Live.LiveEngine? Playback { get; set; }
    /// <summary>For the probe: Windows draws the window but shows it to nobody (cloaked), and it never comes to the front.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Hidden { get; init; }
    /// <summary>It was open before: it comes back at its place and leaves the keyboard where it is.</summary>
    private readonly EditorPlace? _back;
    protected override bool ShowWithoutActivation => Hidden || _back is not null;
    /// <summary>It has other settings (byApp: the app set a value).</summary>
    public event Action<EditorWindow, string, bool>? Changed;
    /// <summary>It does not hand its settings over (why, if it said).</summary>
    public event Action<EditorWindow, string>? Refuses;
    /// <summary>Something was done in it, or what that changed is told.</summary>
    public event Action<EditorWindow, bool>? HandOn;
    /// <summary>The user closes it: <see cref="Shut"/> takes it apart, once nothing of the plug-in is under way.</summary>
    public event Action<EditorWindow>? Asked;
    /// <summary>It is about to go; its settings were told.</summary>
    public event Action<EditorWindow>? Leaving;
    /// <summary>It is to be closed as soon as that can be done.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Going { get; set; }
    /// <summary>Another one for the same device takes its place at once.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool GoesOver { get; set; }
    /// <summary>It was put somewhere else on the screen.</summary>
    public event Action<EditorWindow>? Placed;

    public EditorWindow(OpenEditorArgs args, LoadedPlugin? live = null)
    {
        Args = args;
        Key = args.Key;
        (_lane, _device) = (args.Lane ?? "", args.Device ?? "");
        _owner = args.Owner;
        if (live is not null)
        {
            Loaded = live;
            Shared = true;
            live.Plugin.Watched = true;         // its meters and analyser move while the song is stopped
        }
        else
        {
            Loaded = new LoadedPlugin(args.Path, args.ClassId, 44100, 512, HostOptions.Offline, _lane, _device);
            try
            {
                FreshValues.Note(Plugin, args.Path, args.ClassId);
                if (args.State.Length > 0) Loaded.LoadState(args.State);
                else if (_device.Length > 0) Initial = First(Loaded);
            }
            catch
            {
                Loaded.Dispose();
                throw;
            }
        }
        Text = args.Title;
        ShowInTaskbar = false;
        MaximizeBox = false;
        _back = args.Back;
        StartPosition = _back is null ? FormStartPosition.CenterScreen : FormStartPosition.Manual;
        if (_back is not null) Location = new Point(_back.X, _back.Y);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        Controls.Add(_host);
    }

    /// <summary>The theme's colours for its title bar and the text on it, once Windows took them (null: it is as Windows draws it).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal (Color Bar, Color Text)? TitleBar { get; private set; }

    /// <summary>What the app says for it (Palette.TitleBar): "#ababab #0c0c0c", or nothing.</summary>
    internal static (Color Bar, Color Text)? TitleBarOf(string? said)
    {
        if (said?.Split(' ') is not [var bar, var text]) return null;
        try { return (ColorTranslator.FromHtml(bar), ColorTranslator.FromHtml(text)); }
        catch (Exception e) when (e is ArgumentException or FormatException) { return null; }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        TitleBar = null;
        if (TitleBarOf(Environment.GetEnvironmentVariable("AHS_TITLE_BAR")) is not { } wanted) return;
        int bar = ColorTranslator.ToWin32(wanted.Bar), text = ColorTranslator.ToWin32(wanted.Text);
        // DWMWA_CAPTION_COLOR, DWMWA_TEXT_COLOR. Windows 10 does not know them: its own title bar stays, with its own text.
        if (DwmSetWindowAttribute(Handle, 35, ref bar, sizeof(int)) == 0 && DwmSetWindowAttribute(Handle, 36, ref text, sizeof(int)) == 0) TitleBar = wanted;
    }

    /// <summary>For one of its own with no settings saved: those it had at first (null: it does not hand them over).</summary>
    public string? Initial { get; }

    private static string? First(LoadedPlugin loaded)
    {
        try { return loaded.SaveState(); }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    /// <summary>Shows the window with the plug-in's view attached at its own size; false if it has no editor.</summary>
    public bool Open()
    {
        using var opening = Trail.Record.Do(HostStep.OpenWindow, Number);
        _view = Plugin.CreateView();
        if (_view is null) return false;
        Trail.Record.Window(Number, true);
        _resizing = true;                   // until it has the plug-in's size, what changes its own is not the user
        if (Hidden)
        {
            StartPosition = FormStartPosition.Manual;
            Location = Screen.PrimaryScreen!.WorkingArea.Location;
        }
        // Before the plug-in's window comes into it, which so far came into one of WinForms' own and moved over: a plug-in may take note of
        // the window around its own as it is attached (to handle its messages as well), and WinForms' goes as soon as it is empty.
        CreateHandle();
        int on = 1;
        // DWMWA_CLOAK
        if (Hidden && DwmSetWindowAttribute(Handle, 13, ref on, sizeof(int)) != 0) throw new InvalidOperationException("The window can't be hidden.");
        // Not owned by the app's window: an owner in another process ties the two windows' input
        // together, so the plug-in's window stuttered whenever the app's (a busy web view) was busy.
        // Instead it stays on top while the app or one of the plug-in windows is in front.
        if (_owner != 0) StartFloating();
        var before = _view.GetSize();
        HostLog.Line($"editor '{Text}': getSize before attach {before.Width}x{before.Height}, DeviceDpi {DeviceDpi}, canResize {_view.CanResize()}");
        // Before attaching: a plug-in may ask for its real size (IPlugFrame::resizeView) while it attaches
        // or later (Roland Zenology reports 400x100 until it is attached, then asks for its own size).
        _view.SizeWanted = OnSizeWanted;
        _view.AttachTo(_host.Handle, DeviceDpi / 96f);
        if (_view.CanResize()) { FormBorderStyle = FormBorderStyle.Sizable; MaximizeBox = true; }
        FitToView();
        if (StartPosition == FormStartPosition.CenterScreen)
        {
            var area = WorkAreaOf(this);
            Location = new Point(area.Left + Math.Max(0, (area.Width - Width) / 2), area.Top + Math.Max(0, (area.Height - Height) / 2));
        }
        else KeepOnScreen(WorkAreaOf(this));
        _resizing = false;
        HostLog.Line($"editor '{Text}': after attach getSize {ViewSize.Width}x{ViewSize.Height}, client {ClientSize.Width}x{ClientSize.Height}");
        Show();
        // Under every other window as well, so it takes no click. One that comes back by itself does not cover the program worked in meanwhile.
        if (Hidden) SetWindowPos(Handle, 1, 0, 0, 0, 0, 0x0013);
        else if (_back is null) Activate();
        else if (!InFront) SetWindowPos(Handle, (IntPtr)_owner, 0, 0, 0, 0, 0x0013);
        WindowInput.Add(this);
        SetTimer(Handle, Watching, 100, 0);
        // Some plug-ins settle their size a moment after they are shown: once more when the window has run.
        BeginInvoke(() =>
        {
            Trail.LookAtFiles(Loaded.Path);
            if (IsDisposed || _view is null) return;
            using var settling = Trail.Record.In(HostStep.OpenWindow, Number);
            FitToView();
            HostLog.Line($"editor '{Text}': settled getSize {ViewSize.Width}x{ViewSize.Height}, client {ClientSize.Width}x{ClientSize.Height}");
        });
        return true;
    }

    /// <summary>For the probe: the sizes now.</summary>
    public string Describe() => $"client {ClientSize.Width}x{ClientSize.Height}, window {Width}x{Height}, view {(_view?.GetSize() is { } s ? $"{s.Width}x{s.Height}" : "none")}, DeviceDpi {DeviceDpi}, screen work area {Screen.FromControl(this).WorkingArea}, plug-in's own window {ChildSize()}";

    /// <summary>The size of the plug-in's own child window inside the host panel (what it actually draws at), for the probe.</summary>
    private string ChildSize()
    {
        if (!_host.IsHandleCreated) return "none";
        var list = new List<string>();
        EnumChildWindows(_host.Handle, (child, _) =>
        {
            if (GetParent(child) == _host.Handle && GetWindowRect(child, out var r)) list.Add($"{r.Right - r.Left}x{r.Bottom - r.Top}");
            return true;
        }, IntPtr.Zero);
        return list.Count == 0 ? "none" : string.Join(", ", list);
    }

    private delegate bool EnumChildProc(IntPtr window, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumChildProc callback, IntPtr data);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    /// <summary>For the probe: the plug-in's own window inside this one.</summary>
    public IntPtr PluginHandle
    {
        get
        {
            IntPtr target = IntPtr.Zero;
            EnumChildWindows(_host.Handle, (child, _) => { if (target == IntPtr.Zero && GetParent(child) == _host.Handle) target = child; return true; }, IntPtr.Zero);
            return target;
        }
    }

    /// <summary>For the probe: a left click at a point of the plug-in's own window (client coordinates of the editor area).</summary>
    public void ClickPlugin(int x, int y)
    {
        IntPtr target = IntPtr.Zero;
        EnumChildWindows(_host.Handle, (child, _) => { if (target == IntPtr.Zero && GetParent(child) == _host.Handle) target = child; return true; }, IntPtr.Zero);
        if (target == IntPtr.Zero) return;
        IntPtr point = (IntPtr)((y << 16) | (x & 0xFFFF));
        PostMessage(target, 0x0200, IntPtr.Zero, point);      // WM_MOUSEMOVE
        PostMessage(target, 0x0201, (IntPtr)1, point);        // WM_LBUTTONDOWN
        PostMessage(target, 0x0202, IntPtr.Zero, point);      // WM_LBUTTONUP
    }

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    /// <summary>For the probe: the window's pixels on screen, saved as a PNG.</summary>
    public void Snapshot(string file)
    {
        using var bitmap = new Bitmap(Width, Height);
        using (var g = Graphics.FromImage(bitmap)) g.CopyFromScreen(Location, Point.Empty, Size);
        bitmap.Save(file, System.Drawing.Imaging.ImageFormat.Png);
    }

    public (int Width, int Height) ViewSize => _view?.GetSize() is { } s ? (s.Width, s.Height) : (ClientSize.Width, ClientSize.Height);

    // ---- Its size -----------------------------------------------------------------------------------

    /// <summary>
    /// The plug-in's size where the window is too small for it: the window shows a part, and its scroll bars bring the rest into it.
    /// Empty: all of it is there. The window itself is never larger than the screen, so its title bar and its edges are in reach.
    /// </summary>
    private Size _whole;
    /// <summary>The top left corner of the part that shows.</summary>
    private Point _from;
    /// <summary>The scroll bars there are.</summary>
    private bool _across, _down;
    /// <summary>The size the plug-in has here.</summary>
    private Size _has;
    /// <summary>The last size that was too big, and how often it came in a row.</summary>
    private (Size Size, int Times) _tooBig;
    /// <summary>A plug-in that wants a size so often, although it was given one that fits, gets it, with scroll bars.</summary>
    private const int Insists = 3;
    /// <summary>How often it was made smaller within <see cref="Soon"/>, since when, and how often in a row it was too big again afterwards.</summary>
    private int _cuts, _again;
    private long _cutsFrom;
    /// <summary>One that is made smaller so often in so short a time (ms) keeps its size from then on, whatever that is.</summary>
    private const int MostCuts = 10, Soon = 1000;

    /// <summary>A hand or another screen gave it a size: what it wanted before no longer counts.</summary>
    private void Afresh() => (_tooBig, _cuts, _again) = (default, 0, 0);

    /// <summary>The part of the screen it is on that is free for windows.</summary>
    internal static Func<EditorWindow, Rectangle> WorkAreaOf = window => Screen.FromControl(window).WorkingArea;

    /// <summary>What the scroll bars take from the room in the window.</summary>
    private Size Bars(bool across, bool down) =>
        new(down ? SystemInformation.GetVerticalScrollBarWidthForDpi(DeviceDpi) : 0, across ? SystemInformation.GetHorizontalScrollBarHeightForDpi(DeviceDpi) : 0);

    /// <summary>The room there would be without scroll bars.</summary>
    private Size Room => ClientSize + Bars(_across, _down);

    /// <summary>The most room the window can have there.</summary>
    private Size Most(Rectangle area)
    {
        if (WindowState == FormWindowState.Maximized) return Room;
        var frame = SizeFromClientSize(Size.Empty);
        return new(Math.Max(120, area.Width - frame.Width), Math.Max(60, area.Height - frame.Height));
    }

    private static bool Within(Size size, Size room) => size.Width <= room.Width && size.Height <= room.Height;

    /// <summary>The plug-in asks to be this size: the window follows, and it is told the size it got.</summary>
    private Vst3ViewSize OnSizeWanted(Vst3ViewSize size)
    {
        HostLog.Line($"editor '{Text}': plug-in asked for {size.Width}x{size.Height} (client now {ClientSize.Width}x{ClientSize.Height}, DeviceDpi {DeviceDpi})");
        if (IsDisposed || _view is null) return size;
        var got = Fit(new(size.Width, size.Height));
        return new(got.Width, got.Height);
    }

    /// <summary>The window follows the size the plug-in says it has.</summary>
    private void FitToView()
    {
        if (_view is null) return;
        var size = _view.GetSize();
        var got = Fit(new(size.Width, size.Height));
        if (got.Width != size.Width || got.Height != size.Height) _view.SetSize(got.Width, got.Height);
    }

    /// <summary>
    /// Makes the window as big as the plug-in wants to be. Where the screen is too small for that, one that can be smaller is made
    /// smaller; the others keep their size, and get scroll bars. The size the plug-in has then.
    /// </summary>
    private Size Fit(Size wanted)
    {
        if (wanted.Width <= 0 || wanted.Height <= 0) return wanted;
        var area = WorkAreaOf(this);
        var most = Most(area);
        if (Within(wanted, most)) { if (wanted != _has) _tooBig = default; }
        else
        {
            HostLog.Line($"editor '{Text}': {wanted.Width}x{wanted.Height} does not fit the screen's work area {area.Width}x{area.Height}");
            if (_view!.CanResize())
            {
                _tooBig = (wanted, _tooBig.Size == wanted ? _tooBig.Times + 1 : 1);
                if (_cuts < MostCuts && Now - _cutsFrom > Soon) (_cuts, _cutsFrom) = (0, Now);
                if (_tooBig.Times < Insists && _cuts < MostCuts && Allowed(Least(most, wanted)) is { } smaller && smaller != wanted && Within(smaller, wanted))
                {
                    // Too big one way only: the scroll bar for that takes some of the other.
                    if (!Within(smaller, most) && Allowed(Least(most - Bars(smaller.Width > most.Width, smaller.Height > most.Height), wanted)) is { } less && Within(less, smaller)) smaller = less;
                    wanted = smaller;
                    _cuts++;
                    BeginInvoke(Content);
                }
            }
        }
        _has = wanted;
        Show(wanted, most);
        KeepOnScreen(area);
        return wanted;
    }

    /// <summary>A moment after it was made smaller: some say they can be, and stay as they are or take yet another size.</summary>
    private void Content()
    {
        if (IsDisposed || _view is null) return;
        var now = _view.GetSize();
        if (Within(new(now.Width, now.Height), _has)) { _again = 0; return; }
        if (++_again >= Insists) _cuts = MostCuts;
        FitToView();
    }

    private static Size Least(Size a, Size b) => new(Math.Min(a.Width, b.Width), Math.Min(a.Height, b.Height));

    /// <summary>What a plug-in that can be resized makes of this much room (null: it does not say).</summary>
    private Size? Allowed(Size room) =>
        _view!.CheckSizeConstraint(room.Width, room.Height) is { Width: > 0, Height: > 0 } size ? new(size.Width, size.Height) : null;

    /// <summary>The window around a plug-in of this size, with this much room at the most.</summary>
    private void Show(Size plugin, Size most)
    {
        bool was = _resizing;
        _resizing = true;
        try
        {
            bool down = plugin.Height > most.Height, across = plugin.Width > most.Width - Bars(false, down).Width;
            down |= plugin.Height > most.Height - Bars(across, false).Height;
            _whole = across || down ? plugin : Size.Empty;
            if (_whole.IsEmpty) _from = Point.Empty;
            if ((across, down) != (_across, _down))
            {
                (_across, _down) = (across, down);
                UpdateStyles();
            }
            var bars = Bars(across, down);
            var room = new Size(Math.Clamp(plugin.Width, Math.Min(120, most.Width - bars.Width), most.Width - bars.Width), Math.Clamp(plugin.Height, Math.Min(60, most.Height - bars.Height), most.Height - bars.Height));
            // Maximised it is as big as it gets. WinForms would keep a size set now for when it no longer is.
            if (WindowState == FormWindowState.Maximized) { }
            else if (_whole.IsEmpty) { if (ClientSize != room) ClientSize = room; }
            else if (WindowState == FormWindowState.Normal) Size = SizeFromClientSize(room + bars);
            Arrange();
        }
        finally { _resizing = was; }
    }

    /// <summary>Puts the part of the plug-in that is to show into the window, and the scroll bars to it.</summary>
    private void Arrange()
    {
        if (_whole.IsEmpty) { _host.Bounds = ClientRectangle; return; }
        if (WindowState == FormWindowState.Minimized) return;
        var room = ClientSize;
        _from = new(Math.Clamp(_from.X, 0, Math.Max(0, _whole.Width - room.Width)), Math.Clamp(_from.Y, 0, Math.Max(0, _whole.Height - room.Height)));
        _host.Bounds = new(-_from.X, -_from.Y, Math.Max(_whole.Width, room.Width), Math.Max(_whole.Height, room.Height));
        if (_across) Set(0, _whole.Width, room.Width, _from.X);
        if (_down) Set(1, _whole.Height, room.Height, _from.Y);

        void Set(int bar, int all, int page, int at)
        {
            // SIF_RANGE | SIF_PAGE | SIF_POS | SIF_DISABLENOSCROLL
            var info = new ScrollInfo { Size = Marshal.SizeOf<ScrollInfo>(), Mask = 0xF, Most = all - 1, Page = page, At = at };
            SetScrollInfo(Handle, bar, in info, true);
        }
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        Arrange();
    }

    /// <summary>A scroll bar was used (WM_HSCROLL, WM_VSCROLL).</summary>
    private void OnScrolled(bool down, int how)
    {
        int page = down ? ClientSize.Height : ClientSize.Width, line = DeviceDpi / 2, at = down ? _from.Y : _from.X;
        var info = new ScrollInfo { Size = Marshal.SizeOf<ScrollInfo>(), Mask = 0x10 };         // SIF_TRACKPOS
        int to = how switch
        {
            0 => at - line,
            1 => at + line,
            2 => at - Math.Max(line, page - line),
            3 => at + Math.Max(line, page - line),
            4 or 5 when GetScrollInfo(Handle, down ? 1 : 0, ref info) => info.Track,
            6 => 0,
            7 => int.MaxValue,
            _ => at,
        };
        ScrollTo(down, to);
    }

    private void ScrollTo(bool down, int to)
    {
        _from = down ? _from with { Y = to } : _from with { X = to };
        Arrange();
    }

    /// <summary>The wheel over a scroll bar moves it. Over the plug-in it is the plug-in's, also what that has no use for.</summary>
    private bool Wheel(in Message m)
    {
        var at = PointToClient(new((short)(m.LParam & 0xFFFF), (short)(m.LParam >> 16 & 0xFFFF)));
        bool onDown = _down && at.X >= ClientSize.Width, onAcross = _across && at.Y >= ClientSize.Height;
        if (!onDown && !onAcross) return false;
        int turned = (short)(m.WParam >> 16 & 0xFFFF);
        if (m.Msg == 0x020E) turned = -turned;                  // to the right is more
        ScrollTo(onDown, (onDown ? _from.Y : _from.X) - turned * DeviceDpi / 120);
        return true;
    }

    private void KeepOnScreen(Rectangle area)
    {
        if (!IsHandleCreated || WindowState != FormWindowState.Normal) return;
        int x = Math.Clamp(Left, area.Left, Math.Max(area.Left, area.Right - Width)), y = Math.Clamp(Top, area.Top, Math.Max(area.Top, area.Bottom - Height));
        if (x != Left || y != Top) Location = new Point(x, y);
    }

    protected override void OnClientSizeChanged(EventArgs e)
    {
        base.OnClientSizeChanged(e);
        // Minimised it has no size: the plug-in keeps its own.
        if (_resizing || _view is null || !IsHandleCreated || WindowState == FormWindowState.Minimized) return;
        if (!_view.CanResize())
        {
            // Back from being minimised: it may have asked for another size meanwhile.
            Arrange();
            if (!_whole.IsEmpty) BeginInvoke(OtherScreen);
            return;
        }
        // The user resized the window: the plug-in may round it to a size it can show.
        var room = Room;
        var size = Allowed(room) ?? room;
        Afresh();
        if (size != room || !_whole.IsEmpty) size = Fit(size);
        _has = size;
        _view.SetSize(size.Width, size.Height);
    }

    private Rectangle _screenBefore;

    protected override void OnResizeBegin(EventArgs e)
    {
        base.OnResizeBegin(e);
        _screenBefore = WorkAreaOf(this);
    }

    /// <summary>It is on another screen, or that has another size: it is made to fit, if it does not or has scroll bars.</summary>
    private void OtherScreen()
    {
        if (IsDisposed || _view is null || WindowState != FormWindowState.Normal) return;
        if (_whole.IsEmpty && Within(Size, WorkAreaOf(this).Size)) return;
        Afresh();
        FitToView();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        // The window is scaled in here. A plug-in that is told the scale makes itself bigger: it would do so twice.
        bool was = _resizing;
        _resizing |= _view?.TakesContentScale ?? false;
        try { base.OnDpiChanged(e); }
        finally { _resizing = was; }
        HostLog.Line($"editor '{Text}': DPI {e.DeviceDpiOld} -> {e.DeviceDpiNew}");
        ApplyDpi(e.DeviceDpiNew);
    }

    /// <summary>Tells the plug-in the new content scale (the window moved to another monitor, or the scale changed) and follows its size.</summary>
    public void ApplyDpi(int dpi)
    {
        if (_view is null) return;
        Afresh();
        _view.SetContentScaleFactor(dpi / 96f);
        // WinForms has scaled the window; the plug-in's own size at the new scale decides.
        FitToView();
        BeginInvoke(() => { if (!IsDisposed) FitToView(); });
    }

    // ---- Its settings -------------------------------------------------------------------------------

    private Func<bool>? _settling;
    private long _asked;
    private bool _inside, _watching;

    /// <summary>What the plug-in's own window is in (0: none yet).</summary>
    public nint Area => _host.IsHandleCreated ? _host.Handle : 0;

    public long Now => Environment.TickCount64;
    public bool Busy => _inside || WindowInput.Pressed || WindowInput.InMenu;
    public bool Pressed => WindowInput.Pressed && !_inside && !WindowInput.InMenu;
    public bool Automated => Shared && Playback?.CurvesOf(_lane, _device).Count > 0;
    public string CurvesAt => Shared && Playback?.CurvesOf(_lane, _device) is { Count: > 0 } curves ? string.Join('|', curves.Select(c => $"{c.Id} {BitConverter.DoubleToInt64Bits(c.Now)}")) : "";
    public int ReportsShown => Plugin.ReportsShown;

    /// <summary>Edits reach the processor with a process call: a live instance's is playback's to make, another one gets a few short blocks of silence here.</summary>
    public bool Settled(bool wait)
    {
        if (!Shared) HostOptions.TakeValues(Loaded);
        else if (wait) Playback?.Settle(Plugin, wait: true);
        else if (Playback is not null)
        {
            // Asked a while ago and not again since: that was for what was changed then.
            if (_settling is null || Now - _asked > 500) _settling = Playback.Settling(Plugin);
            _asked = Now;
            if (!_settling()) return false;
        }
        _settling = null;
        return true;
    }

    public string Read() => Loaded.SaveState();
    public void Touched(bool on) => HandOn?.Invoke(this, on);
    public void Tell(string state, bool byApp) => Changed?.Invoke(this, state, byApp);
    public void Refused(string why) => Refuses?.Invoke(this, why);

    /// <summary>The plug-in's state now, with the last edits.</summary>
    public string StateNow()
    {
        Settled(wait: true);
        return Loaded.SaveState();
    }

    private const int Watching = 1;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0113 && m.WParam == Watching) Watch(m);          // WM_TIMER
        else if (m.Msg is 0x0114 or 0x0115 && m.LParam == 0 && !_whole.IsEmpty) OnScrolled(down: m.Msg == 0x0115, (int)(m.WParam & 0xFFFF));
        else if (m.Msg is 0x020A or 0x020E && !_whole.IsEmpty && Wheel(m)) m.Result = 0;        // WM_MOUSEWHEEL, WM_MOUSEHWHEEL
        else base.WndProc(ref m);
        // WM_DISPLAYCHANGE, or SPI_SETWORKAREA: the taskbar.
        if ((m.Msg == 0x007E || m.Msg == 0x001A && m.WParam == 0x2F) && _view is not null) BeginInvoke(OtherScreen);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var of = base.CreateParams;
            of.Style |= (_across ? 0x100000 : 0) | (_down ? 0x200000 : 0);          // WS_HSCROLL, WS_VSCROLL
            return of;
        }
    }

    private void Watch(in Message timer)
    {
        // Again before it is through: the plug-in lets messages in while it hands its settings over.
        if (_watching || Settings is not { } settings) return;
        _watching = true;
        try
        {
            _inside = !WindowInput.Ours(timer.HWnd, timer.Msg);
            WindowInput.LookAtMouse();
            settings.Tick();
        }
        catch (Exception e) when (e is not OutOfMemoryException) { HostLog.Line($"watching the settings of '{Text}' failed: {e.Message}"); }
        finally { _watching = false; }
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        Unseen();
        Settings?.Left();
    }

    /// <summary>What was done in a window on another thread or of another program went by unseen: it counts as something done.</summary>
    private void Unseen()
    {
        if (Settings is not null && Area is not 0 and var area && WindowInput.Elsewhere(area)) Settings.Done(before: false);
    }

    protected override void OnResizeEnd(EventArgs e)
    {
        base.OnResizeEnd(e);
        if (WorkAreaOf(this) != _screenBefore) OtherScreen();
        Placed?.Invoke(this);
    }

    // ---- Its end ------------------------------------------------------------------------------------

    private bool _apart;

    /// <summary>
    /// The plug-in's view goes out of the window first, then the window, and at last the plug-in, if it was loaded for this window alone.
    /// Only while nothing of the plug-in is under way (<see cref="HostThread.WhenFree"/>): it may have changed how this window handles its
    /// messages, or have a menu open, and would go on in what was taken from it.
    /// </summary>
    public void Shut()
    {
        TakeApart();
        Close();
        if (!Shared) Loaded.Dispose();
    }

    /// <summary>Its top left corner on the screen, also while it is minimised.</summary>
    public EditorPlace Place => WindowState == FormWindowState.Normal ? new(Key, Left, Top) : new(Key, RestoreBounds.Left, RestoreBounds.Top);

    private void TakeApart()
    {
        // Again before it is through: a plug-in lets messages in meanwhile.
        if (_apart) return;
        _apart = true;
        _float?.Stop();
        Knobs?.Dispose();
        Knobs = null;
        TellLast();
        Settings = null;
        WindowInput.Remove(this);
        Leaving?.Invoke(this);
        // The files that came since it opened (the graphics driver's) stay, whatever the plug-in lets go now.
        Trail.LookAtFiles(Loaded.Path);
        if (_view is { } view)
        {
            _view = null;
            view.SizeWanted = null;
            using (Trail.Record.Do(HostStep.CloseWindow, Number))
            {
                view.Detach();
                view.Dispose();
            }
            Trail.Record.Window(Number, false);
        }
        if (Shared) Plugin.Watched = false;
        Trail.LookAtFiles(Loaded.Path);
    }

    private void TellLast()
    {
        try { Unseen(); Settings?.Now(); }
        catch (Exception x) when (x is not OutOfMemoryException) { HostLog.Line($"the last settings of '{Text}' were not told: {x.Message}"); }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Its X or Alt+F4, or another program asks for it (which WinForms takes for the Task Manager).
        if (!_apart && e.CloseReason != CloseReason.WindowsShutDown && Asked is { } asked)
        {
            e.Cancel = true;
            asked(this);
        }
        // Windows shuts down: that may still be called off.
        else if (e.CloseReason == CloseReason.WindowsShutDown) TellLast();
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        TakeApart();
        base.OnFormClosed(e);
    }

    private System.Windows.Forms.Timer? _float;

    private void StartFloating()
    {
        _float = new System.Windows.Forms.Timer { Interval = 200 };
        _float.Tick += (_, _) => { bool ours = InFront; if (TopMost != ours) TopMost = ours; };
        _float.Start();
    }

    /// <summary>The app, or one of the plug-in windows, is the window in front.</summary>
    private bool InFront
    {
        get
        {
            IntPtr front = GetForegroundWindow();
            GetWindowThreadProcessId(front, out uint pid);
            return front == (IntPtr)_owner || pid == (uint)Environment.ProcessId;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _float?.Dispose();
        base.Dispose(disposing);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScrollInfo { public int Size, Mask, Least, Most, Page, At, Track; }

    [DllImport("user32.dll")]
    private static extern int SetScrollInfo(IntPtr window, int bar, in ScrollInfo info, bool draw);

    [DllImport("user32.dll")]
    private static extern bool GetScrollInfo(IntPtr window, int bar, ref ScrollInfo info);

    [DllImport("user32.dll")]
    private static extern nint SetTimer(IntPtr window, nint id, uint interval, nint call);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}
