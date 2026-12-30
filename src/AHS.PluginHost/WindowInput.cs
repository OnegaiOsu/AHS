using System.Runtime.InteropServices;

namespace HSAssist.PluginHost;

/// <summary>
/// What is done in the plug-ins' windows, seen as the messages go by. Most plug-ins have their windows on this thread; for one that has
/// them on another thread or in another program, and for a file dropped into its window, the mouse is looked at (<see cref="LookAtMouse"/>).
/// </summary>
internal static class WindowInput
{
    private static readonly List<EditorWindow> Open = [];
    private static EditorWindow? _last;
    private static (nint Window, int Message) _now;
    [ThreadStatic] private static bool _listening;          // a thread has its own filters

    public static void Add(EditorWindow window)
    {
        if (!_listening) Application.AddMessageFilter(new Filter());
        _listening = true;
        Buttons();                  // a click from before is not one in this window
        Open.Add(_last = window);
    }

    public static void Remove(EditorWindow window)
    {
        Open.Remove(window);
        if (_last == window) _last = null;
    }

    /// <summary>
    /// Whether what runs now came from this message through our own message loop. A plug-in's menu or dialog has a loop of its own, and
    /// what comes through that comes in the middle of something the plug-in does.
    /// </summary>
    public static bool Ours(nint window, int message) => _now == (window, message);

    private sealed class Filter : IMessageFilter
    {
        public bool PreFilterMessage(ref Message m)
        {
            _now = (m.HWnd, m.Msg);
            if (IsInput(m.Msg, m.WParam) && Of(m.HWnd) is { } window)
            {
                _last = window;
                window.Settings?.Done(before: true);
                _now = (m.HWnd, m.Msg);
            }
            return false;
        }
    }

    /// <summary>A button, the wheel, a key, a pen or a finger; the mouse moving counts with a button down.</summary>
    internal static bool IsInput(int message, nint with) => message switch
    {
        0x0200 => (with & 0x73) != 0,                                    // WM_MOUSEMOVE
        >= 0x0201 and <= 0x020E => true,                                 // the buttons and both wheels
        0x0100 or 0x0101 or 0x0102 or 0x0104 or 0x0105 => true,          // the keys
        0x0119 or 0x0240 or 0x0246 or 0x0247 or 0x024E or 0x024F => true,    // gestures, touch and the pen
        _ => false,
    };

    /// <summary>The plug-in window a message is for: its own, or a menu or list it opened beside it.</summary>
    private static EditorWindow? Of(nint window)
    {
        if (Open.Count == 0) return null;
        nint root = GetAncestor(window, 2);
        if (Open.Find(e => e.IsHandleCreated && e.Handle == root) is { } own) return own;
        nint owner = GetAncestor(window, 3);
        return Open.Find(e => e.IsHandleCreated && e.Handle == owner) ?? _last;
    }

    /// <summary>A mouse button is down (in any program), as it was at the last look.</summary>
    public static bool Pressed { get; private set; }

    /// <summary>Several times a second: a button that is down over a plug-in, or was since the last look, does something in it.</summary>
    public static void LookAtMouse()
    {
        int buttons = Buttons();
        Pressed = (buttons & 0x8000) != 0;
        if (buttons == 0 || !GetCursorPos(out var at) || WindowFromPoint(at) is not (not 0 and var there)) return;
        if (Open.Find(e => e.Area is not 0 and var area && (there == area || IsChild(area, there))) is { } window) window.Settings?.Done(before: false);
    }

    /// <summary>The mouse buttons together: down now (0x8000), pressed since they were asked last (1).</summary>
    private static int Buttons() => ((ushort)GetAsyncKeyState(1) | (ushort)GetAsyncKeyState(2) | (ushort)GetAsyncKeyState(4)) & 0x8001;

    /// <summary>A menu is open on this thread, or a window is being moved.</summary>
    public static bool InMenu
    {
        get
        {
            var info = new ThreadInfo { Size = Marshal.SizeOf<ThreadInfo>() };
            return GetGUIThreadInfo(GetCurrentThreadId(), ref info) && (info.Flags & 0x1E) != 0;
        }
    }

    /// <summary>Whether a window in this one belongs to another thread or program: what is done there does not come by here.</summary>
    public static bool Elsewhere(nint window)
    {
        bool other = false;
        uint here = GetCurrentThreadId();
        EnumChildWindows(window, (child, data) => { other |= GetWindowThreadProcessId(child, out _) != here; return !other; }, 0);
        return other;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    private delegate bool EachWindow(nint window, nint data);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint which);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point at);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(Point at);

    [DllImport("user32.dll")]
    private static extern bool IsChild(nint parent, nint window);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref ThreadInfo info);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(nint parent, EachWindow each, nint data);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
