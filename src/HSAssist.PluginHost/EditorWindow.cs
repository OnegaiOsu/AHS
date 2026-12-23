using System.Runtime.InteropServices;
using HSAssist.Plugins;
using NAudio.Vst3;

namespace HSAssist.PluginHost;

/// <summary>
/// A chain device's editor: a live instance of the plug-in with the device's state, its own view in
/// a small window that floats over the app (owned by the app's main window, so it stays in front of
/// it and minimises with it). Closing it reports the plug-in's state, which becomes the device's.
/// </summary>
internal sealed class EditorWindow : Form
{
    private readonly Vst3Module? _module;
    /// <summary>The window edits the live engine's instance (heard at once); it is not the window's to dispose.</summary>
    public bool Shared { get; }
    private readonly Panel _host = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
    private Vst3PluginView? _view;
    private readonly long _owner;
    private bool _resizing;

    public string Key { get; }
    public Vst3Plugin Plugin { get; }
    /// <summary>False when the window closes because its live instance went with its device (the state is not the device's any more).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool ReportState { get; set; } = true;
    /// <summary>The automation of a live window's knobs (null: the window is not on a live instance).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public IDisposable? Knobs { get; set; }
    /// <summary>Brings the last edits into a live plug-in's processor before its state is read.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Action? Settle { get; set; }
    /// <summary>For the probe: Windows draws the window but shows it to nobody (cloaked), and it never comes to the front.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Hidden { get; init; }
    protected override bool ShowWithoutActivation => Hidden;
    /// <summary>Set when the window closes, with the state at that moment ("" when <see cref="ReportState"/> is false).</summary>
    public event Action<EditorWindow, string>? ClosedWithState;

    public EditorWindow(OpenEditorArgs args, Vst3Plugin? live = null)
    {
        Key = args.Key;
        _owner = args.Owner;
        if (live is not null)
        {
            Plugin = live;
            Shared = true;
            live.Watched = true;                // its meters and analyser move while the song is stopped
            Text = args.Title;
            ShowInTaskbar = false;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            Controls.Add(_host);
            return;
        }
        _module = Vst3Module.Load(PluginScanner.Binary(args.Path));
        try
        {
            var cls = _module.GetClasses().FirstOrDefault(c => c.IsAudioModule && c.ClassId.ToString() == args.ClassId)
                      ?? throw new InvalidOperationException($"No plug-in {args.ClassId} in {Path.GetFileName(args.Path)}.");
            Plugin = _module.CreatePlugin(cls, 44100, 512, HostOptions.Offline);
            FreshValues.Note(Plugin, args.Path, args.ClassId);
            if (args.State.Length > 0) Plugin.LoadState(Convert.FromBase64String(args.State));
        }
        catch
        {
            _module.Dispose();
            throw;
        }
        Text = args.Title;
        ShowInTaskbar = false;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        Controls.Add(_host);
    }

    /// <summary>Shows the window with the plug-in's view attached at its own size; false if it has no editor.</summary>
    public bool Open()
    {
        _view = Plugin.CreateView();
        if (_view is null) return false;
        CreateControl();
        if (Hidden)
        {
            StartPosition = FormStartPosition.Manual;
            Location = Screen.PrimaryScreen!.WorkingArea.Location;
            int on = 1;
            // DWMWA_CLOAK
            if (DwmSetWindowAttribute(Handle, 13, ref on, sizeof(int)) != 0) throw new InvalidOperationException("The window cannot be hidden.");
        }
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
        HostLog.Line($"editor '{Text}': after attach getSize {ViewSize.Width}x{ViewSize.Height}, client {ClientSize.Width}x{ClientSize.Height}");
        Show();
        // Under every other window as well, so it takes no click.
        if (Hidden) SetWindowPos(Handle, 1, 0, 0, 0, 0, 0x0013); else Activate();
        // Some plug-ins settle their size a moment after they are shown: once more when the window has run.
        BeginInvoke(() => { if (IsDisposed || _view is null) return; FitToView(); HostLog.Line($"editor '{Text}': settled getSize {ViewSize.Width}x{ViewSize.Height}, client {ClientSize.Width}x{ClientSize.Height}"); });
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

    /// <summary>
    /// The plug-in's state now. Edits reach the processor with a process call, so a few short blocks
    /// of silence go through first and the state has them.
    /// </summary>
    public string StateNow()
    {
        // A live instance is the live engine's to run.
        if (Shared)
        {
            Settle?.Invoke();
            return Convert.ToBase64String(Plugin.SaveState());
        }
        HostOptions.TakeValues(Plugin);
        return Convert.ToBase64String(Plugin.SaveState());
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        Knobs?.Dispose();
        Knobs = null;
        string state = "";
        if (ReportState)
            try { state = StateNow(); }
            catch (Exception) { state = ""; }
        base.OnFormClosing(e);
        ClosedWithState?.Invoke(this, state);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        _view?.Detach();
        _view?.Dispose();
        _view = null;
        if (Shared) { Plugin.Watched = false; return; }
        Plugin.Dispose();
        _module?.Dispose();
    }

    private System.Windows.Forms.Timer? _float;

    private void StartFloating()
    {
        _float = new System.Windows.Forms.Timer { Interval = 200 };
        _float.Tick += (_, _) =>
        {
            IntPtr front = GetForegroundWindow();
            GetWindowThreadProcessId(front, out uint pid);
            bool ours = front == (IntPtr)_owner || pid == (uint)Environment.ProcessId;
            if (TopMost != ours) TopMost = ours;
        };
        _float.Start();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _float?.Dispose();
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}
