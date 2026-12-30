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
    private readonly Panel _host = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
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
        _view.Resized += OnViewResized;
        _view.AttachTo(_host.Handle, DeviceDpi / 96f);
        if (_view.CanResize()) { FormBorderStyle = FormBorderStyle.Sizable; MaximizeBox = true; }
        FitToView();
        if (StartPosition == FormStartPosition.CenterScreen)
        {
            var area = Screen.FromControl(this).WorkingArea;
            Location = new Point(area.Left + Math.Max(0, (area.Width - Width) / 2), area.Top + Math.Max(0, (area.Height - Height) / 2));
        }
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

    /// <summary>The plug-in asked to be this size: the window follows (on the UI thread, within the screen).</summary>
    private void OnViewResized(object? sender, Vst3ViewSize size)
    {
        HostLog.Line($"editor '{Text}': plug-in asked for {size.Width}x{size.Height} (client now {ClientSize.Width}x{ClientSize.Height}, DeviceDpi {DeviceDpi})");
        if (InvokeRequired) { BeginInvoke(() => { if (!IsDisposed && _view is not null) SetClient(size.Width, size.Height); }); return; }
        SetClient(size.Width, size.Height);
    }

    private void FitToView()
    {
        if (_view is null) return;
        var size = _view.GetSize();
        SetClient(size.Width, size.Height);
    }

    /// <summary>Sets the client area to a view size, within the screen's work area, and keeps the window on screen.</summary>
    private void SetClient(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        var area = Screen.FromControl(this).WorkingArea;
        int frameW = Width - ClientSize.Width, frameH = Height - ClientSize.Height;
        int w = Math.Clamp(width, 120, Math.Max(120, area.Width - frameW)), h = Math.Clamp(height, 60, Math.Max(60, area.Height - frameH));
        bool was = _resizing;
        _resizing = true;
        try
        {
            if (ClientSize.Width != w || ClientSize.Height != h) ClientSize = new Size(w, h);
        }
        finally { _resizing = was; }
        KeepOnScreen(area);
        if (w != width || h != height)
            HostLog.Line($"editor '{Text}': {width}x{height} does not fit the screen's work area {area.Width}x{area.Height}; client limited to {w}x{h}");
    }

    private void KeepOnScreen(Rectangle area)
    {
        if (!IsHandleCreated || !Visible) return;
        int x = Math.Clamp(Left, area.Left, Math.Max(area.Left, area.Right - Width)), y = Math.Clamp(Top, area.Top, Math.Max(area.Top, area.Bottom - Height));
        if (x != Left || y != Top) Location = new Point(x, y);
    }

    protected override void OnClientSizeChanged(EventArgs e)
    {
        base.OnClientSizeChanged(e);
        if (_resizing || _view is null || !IsHandleCreated || !_view.CanResize()) return;
        // The user resized the window: the plug-in may round it to a size it can show.
        int w = _host.ClientSize.Width, h = _host.ClientSize.Height;
        var allowed = _view.CheckSizeConstraint(w, h);
        if (allowed.Width > 0 && allowed.Height > 0 && (allowed.Width != w || allowed.Height != h))
        {
            SetClient(allowed.Width, allowed.Height);
            w = allowed.Width; h = allowed.Height;
        }
        _view.SetSize(w, h);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        HostLog.Line($"editor '{Text}': DPI {e.DeviceDpiOld} -> {e.DeviceDpiNew}");
        ApplyDpi(e.DeviceDpiNew);
    }

    /// <summary>Tells the plug-in the new content scale (the window moved to another monitor, or the scale changed) and follows its size.</summary>
    public void ApplyDpi(int dpi)
    {
        if (_view is null) return;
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
        return Read();
    }

    private const int Watching = 1;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0113 && m.WParam == Watching) Watch(m);          // WM_TIMER
        else base.WndProc(ref m);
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
            view.Resized -= OnViewResized;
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
