using System.Runtime.InteropServices;

namespace HSAssist.PluginHost;

/// <summary>
/// The thread the plug-ins live on. What the app asks for, and what the host does there by itself, is done in order and one thing at a time.
/// A plug-in may let messages in at any point of a call (a menu, a dialog, a window it waits for). What came with them used to run in the
/// middle of that call: an arrangement inside another one, or a plug-in taken away while its own menu was open.
/// </summary>
internal sealed class HostThread : NativeWindow, IMessageFilter, IDisposable
{
    private const int Work = 0x8001, Timer = 0x0113;        // WM_APP + 1, WM_TIMER
    private const uint Every = 50;
    /// <summary>
    /// So many looks at something that lets messages in all the while, and it is a dialog: what waits is done inside it then, or the app
    /// would stand still until it is answered.
    /// </summary>
    internal const int Patience = 20;

    /// <summary>What is to be done here (it comes from every thread), and what is to be taken away once nothing is under way.</summary>
    private readonly Queue<Action> _waiting = [], _taking = [];
    private int _running, _looks;
    private bool _follows, _ours, _free, _looking;

    public HostThread() => CreateHandle(new CreateParams { Parent = -3 });      // HWND_MESSAGE: a window that only gets messages

    /// <summary>Tells the messages of our own loop from those a plug-in lets in. Before that loop runs.</summary>
    public void Follow()
    {
        Application.AddMessageFilter(this);
        _follows = true;
    }

    /// <summary>Does this on the thread, after what was given before it. From any thread.</summary>
    public void Post(Action work)
    {
        lock (_waiting) _waiting.Enqueue(work);
        PostMessage(Handle, Work, 0, 0);
    }

    /// <summary>
    /// Takes a plug-in or its window away: now when nothing of a plug-in is under way, else as soon as that is so (its menu closed, its
    /// dialog answered). Only from what was given to <see cref="Post"/>.
    /// </summary>
    public void WhenFree(Action take)
    {
        if (_free || !_follows) { take(); return; }
        _taking.Enqueue(take);
        Look();
    }

    /// <summary>Whether messages are let in now, by us or by a plug-in with a menu or a dialog open. Not from this thread; it may take two seconds.</summary>
    public bool Answers() => SendMessageTimeout(Handle, 0, 0, 0, 0, 2000, out _) != 0;

    bool IMessageFilter.PreFilterMessage(ref Message m)
    {
        // Handled right after this, so nothing comes between.
        _ours = m.HWnd == Handle;
        return false;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg is not (Work or Timer)) { base.WndProc(ref m); return; }
        // Through our own loop, and with nothing of ours under way: nothing of a plug-in is either.
        bool free = (_ours || !_follows) && _running == 0;
        _ours = false;
        if (m.Msg == Timer && _running > 0) _looks++;
        if (free) while (_taking.TryDequeue(out var take)) Run(take, free);
        Action? work = null;
        lock (_waiting)
            if (_running == 0 || _looks >= Patience) _waiting.TryDequeue(out work);
        if (work is not null) Run(work, free);
        if (m.Msg == Timer && _running == 0 && _taking.Count == 0) { KillTimer(Handle, 1); _looking = false; }
        else if (_running > 0) Look();
    }

    private void Run(Action work, bool free)
    {
        var before = (_free, _looks);
        (_free, _looks) = (free, 0);
        _running++;
        try { work(); }
        catch (Exception e) { Console.Error.WriteLine($"UI thread: {e}"); }
        _running--;
        (_free, _looks) = before;
        // What came meanwhile was held back.
        bool more;
        lock (_waiting) more = _waiting.Count > 0;
        if (more) PostMessage(Handle, Work, 0, 0);
    }

    private void Look()
    {
        if (!_looking) _looking = SetTimer(Handle, 1, Every, 0) != 0;
    }

    public void Dispose()
    {
        if (_follows) Application.RemoveMessageFilter(this);
        _follows = false;
        DestroyHandle();
    }

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(nint window, int message, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern nint SendMessageTimeout(nint window, int message, nint wParam, nint lParam, uint how, uint ms, out nint result);

    [DllImport("user32.dll")]
    private static extern nint SetTimer(nint window, nint id, uint interval, nint call);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(nint window, nint id);
}
