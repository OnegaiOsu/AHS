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
    /// <summary>Set when the window closes, with the state at that moment.</summary>
    public event Action<EditorWindow, string>? ClosedWithState;

    public EditorWindow(OpenEditorArgs args, Vst3Plugin? live = null)
    {
        Key = args.Key;
        _owner = args.Owner;
        if (live is not null)
        {
            Plugin = live;
            Shared = true;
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
            Plugin = _module.CreatePlugin(cls, 44100, 512);
            BusPatch.Apply(Plugin);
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
        // Not owned by the app's window: an owner in another process ties the two windows' input
        // together, so the plug-in's window stuttered whenever the app's (a busy web view) was busy.
        // Instead it stays on top while the app or one of the plug-in windows is in front.
        if (_owner != 0) StartFloating();
        _view.AttachTo(_host.Handle, DeviceDpi / 96f);
        if (_view.CanResize()) { FormBorderStyle = FormBorderStyle.Sizable; MaximizeBox = true; }
        FitToView();
        Show();
        Activate();
        return true;
    }

    public (int Width, int Height) ViewSize => _view?.GetSize() is { } s ? (s.Width, s.Height) : (ClientSize.Width, ClientSize.Height);

    private void FitToView()
    {
        if (_view is null) return;
        var size = _view.GetSize();
        _resizing = true;
        ClientSize = new Size(Math.Max(120, size.Width), Math.Max(60, size.Height));
        _resizing = false;
    }

    protected override void OnClientSizeChanged(EventArgs e)
    {
        base.OnClientSizeChanged(e);
        if (_resizing || _view is null || !IsHandleCreated || !_view.CanResize()) return;
        _view.SetSize(_host.ClientSize.Width, _host.ClientSize.Height);
    }

    /// <summary>
    /// The plug-in's state now. Edits reach the processor with a process call, so one short block
    /// of silence goes through first and the state has them.
    /// </summary>
    public string StateNow()
    {
        // A live instance is processed by the audio thread all the time (never from here too).
        if (Shared) return Convert.ToBase64String(Plugin.SaveState());
        const int frames = 32;
        Plugin.Process(new float[frames * Math.Max(1, Plugin.InputChannelCount)], new float[frames * Math.Max(1, Plugin.OutputChannelCount)], frames);
        return Convert.ToBase64String(Plugin.SaveState());
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        string state;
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
        if (Shared) return;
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
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}
