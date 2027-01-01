using System.Runtime.InteropServices;

namespace AHS.PluginHost.Tests;

/// <summary>
/// How big plug-in windows are: one that fits on the screen has the plug-in's size and nothing else; of one that does not, every corner
/// can be reached. The plug-in is told the size its place really has, on the windows' thread.
/// </summary>
[Collection("NativeSeams")]
public sealed class WindowSizeTests : IDisposable
{
    private readonly Rig _rig = new();
    private readonly Func<EditorWindow, Rectangle> _screens = EditorWindow.WorkAreaOf;

    public void Dispose()
    {
        try { _rig.Dispose(); }
        finally { EditorWindow.WorkAreaOf = _screens; }
    }

    /// <summary>A small screen, with a taskbar on its left and one on top. Small enough for the machines of GitHub.</summary>
    private static readonly Rectangle Small = new(60, 40, 700, 500);

    private StandInView Window(Size size, bool resizes = false, Func<Size, Size>? allows = null, Rectangle? screen = null)
    {
        (StandIn.WindowSize, StandIn.Resizes, StandIn.Allows) = (size, resizes, allows);
        var area = screen ?? Small;
        EditorWindow.WorkAreaOf = _ => area;
        Rig.Done(_rig.Open("a", live: false), "the window");
        Settle();
        return StandIn.All[1].View!;
    }

    /// <summary>On the windows' thread.</summary>
    private T On<T>(Func<T> look)
    {
        var seen = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _rig.Thread.Post(() => { try { seen.SetResult(look()); } catch (Exception e) { seen.SetException(e); } });
        Assert.True(seen.Task.Wait(10_000), "the windows' thread does not answer");
        return seen.Task.Result;
    }

    /// <summary>What it put off is done.</summary>
    private void Settle() { for (int i = 0; i < 6; i++) On(() => { Application.DoEvents(); return 0; }); }

    /// <summary>On a thread of the plug-in's own; whether it was through within some seconds.</summary>
    private static bool Elsewhere(Action work)
    {
        var thread = new Thread(() => work()) { IsBackground = true };
        thread.Start();
        return thread.Join(4000);
    }

    private static EditorWindow Form => Application.OpenForms.OfType<EditorWindow>().Single();

    /// <summary>The window as it is: its place on the screen, the room in it, the plug-in's own window as seen from that room, and its scroll bars.</summary>
    private sealed record Look(Rectangle Window, Size Room, Rectangle Plugin, bool Across, bool Down)
    {
        public bool Bars => Across || Down;
        public bool Whole => new Rectangle(Point.Empty, Room).Contains(Plugin);
    }

    private Look Now() => On(() =>
    {
        var form = Form;
        GetWindowRect(StandIn.All[1].View!.Handle, out var r);
        long style = GetWindowLongPtr(form.Handle, -16);
        return new Look(form.Bounds, form.ClientSize, form.RectangleToClient(Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom)), (style & 0x100000) != 0, (style & 0x200000) != 0);
    });

    private const int Across = 0x0114, Down = 0x0115;       // WM_HSCROLL, WM_VSCROLL
    private const int First = 6, Last = 7;                  // SB_TOP, SB_BOTTOM

    private void Scroll(int bar, int how)
    {
        On(() => SendMessage(Form.Handle, bar, how, 0));
        Settle();
    }

    /// <summary>The window is on the screen, and with its scroll bars each corner of the plug-in comes into it.</summary>
    private void Reaches(Size plugin, Rectangle screen)
    {
        var look = Now();
        Assert.True(screen.Contains(look.Window), $"{look.Window} is not in {screen}");
        Assert.Equal(plugin, look.Plugin.Size);
        Scroll(Across, First); Scroll(Down, First);
        Assert.Equal(Point.Empty, Now().Plugin.Location);
        Scroll(Across, Last); Scroll(Down, Last);
        look = Now();
        Assert.True(look.Plugin.Right <= look.Room.Width && look.Plugin.Bottom <= look.Room.Height, $"{look.Plugin} ends beyond {look.Room}");
        Scroll(Across, First); Scroll(Down, First);
    }

    // ---- One that fits -----------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void One_that_fits_has_the_plug_ins_size_and_no_scroll_bars(bool resizes)
    {
        var view = Window(new(400, 300), resizes);
        var look = Now();
        Assert.Equal((new Size(400, 300), new Rectangle(0, 0, 400, 300), false), (look.Room, look.Plugin, look.Bars));
        Assert.Equal(Small.Left + (Small.Width - look.Window.Width) / 2, look.Window.Left);
        Assert.Equal(Small.Top + (Small.Height - look.Window.Height) / 2, look.Window.Top);
        Assert.Empty(view.Sized);                       // it has its own size: it is told of none
        On(() => view.Ask(500, 350));
        Assert.Equal((new Size(500, 350), new Rectangle(0, 0, 500, 350), false), (Now().Room, Now().Plugin, Now().Bars));
        Assert.Equal([new Size(500, 350)], view.Sized.Select(s => s.Told));
    }

    [Fact]
    public void One_of_just_the_screens_size_has_no_scroll_bars()
    {
        Window(new(300, 200));
        var frame = Now().Window.Size - Now().Room;
        var most = Small.Size - frame;
        On(() => StandIn.All[1].View!.Ask(most.Width, most.Height));
        Assert.Equal((most, false, Small), (Now().Room, Now().Bars, Now().Window));
        On(() => StandIn.All[1].View!.Ask(most.Width, most.Height + 1));
        Assert.True(Now() is { Down: true, Across: true });          // the bar takes from the width, which was just enough
        Reaches(new(most.Width, most.Height + 1), Small);
    }

    // ---- One that is too big -----------------------------------------------------------------------

    /// <summary>The taskbar at each side of a screen of 900 by 600.</summary>
    [Theory]
    [InlineData(0, 0, 900, 560)]
    [InlineData(0, 40, 900, 560)]
    [InlineData(60, 0, 840, 600)]
    [InlineData(0, 0, 840, 600)]
    public void Every_corner_of_one_that_is_too_big_can_be_reached(int x, int y, int width, int height)
    {
        var screen = new Rectangle(x, y, width, height);
        Window(new(1500, 1100), screen: screen);
        Assert.True(Now() is { Across: true, Down: true });
        Reaches(new(1500, 1100), screen);
    }

    [Theory]
    [InlineData(1500, 300, true, false)]
    [InlineData(400, 1100, false, true)]
    public void One_that_is_too_big_one_way_has_one_scroll_bar(int width, int height, bool across, bool down)
    {
        Window(new(width, height));
        Assert.Equal((across, down), (Now().Across, Now().Down));
        Reaches(new(width, height), Small);
    }

    [Fact]
    public void The_scroll_bars_go_when_the_plug_in_gets_smaller_and_come_when_it_grows()
    {
        var view = Window(new(400, 300));
        On(() => view.Ask(1500, 1100));
        Reaches(new(1500, 1100), Small);
        Scroll(Down, Last);
        On(() => view.Ask(500, 350));
        Assert.Equal((new Size(500, 350), new Rectangle(0, 0, 500, 350), false), (Now().Room, Now().Plugin, Now().Bars));
        Assert.All(view.Sized, s => Assert.True(s.Room.Width >= s.Told.Width && s.Room.Height >= s.Told.Height, $"told {s.Told} in {s.Room}"));
    }

    [Fact]
    public void One_that_can_be_smaller_is_made_to_fit_instead()
    {
        // Always three to two.
        var view = Window(new(300, 200), resizes: true, allows: s => { int unit = Math.Min(s.Width / 3, s.Height / 2); return new(unit * 3, unit * 2); });
        On(() => view.Ask(1500, 1000));
        Settle();
        var look = Now();
        Assert.True(look is { Bars: false, Whole: true } && Small.Contains(look.Window), $"{look}");
        Assert.Equal((look.Room, look.Room.Width * 2), (look.Plugin.Size, look.Room.Height * 3));
        Assert.True(look.Room.Height > 400, $"{look}");
        Assert.All(view.Sized, s => Assert.Equal(s.Room, s.Told));
    }

    [Fact]
    public void One_that_can_be_smaller_and_is_too_big_one_way_changes_that_way_only()
    {
        Window(new(1500, 300), resizes: true);
        var look = Now();
        Assert.True(look is { Bars: false, Whole: true } && look.Plugin.Height == 300 && look.Window.Width == Small.Width, $"{look}");
    }

    [Fact]
    public void One_that_can_not_be_small_enough_is_as_small_as_it_can_be_and_has_scroll_bars()
    {
        var view = Window(new(1500, 1100), resizes: true, allows: s => new(Math.Max(s.Width, 1000), Math.Max(s.Height, 300)));
        Assert.True(Now() is { Across: true, Down: false }, $"{Now()}");
        Reaches(new(1000, view.Size.Height), Small);
    }

    [Fact]
    public void One_that_says_it_can_be_smaller_and_is_not_has_scroll_bars()
    {
        StandIn.OnAttach = p => p.View!.Stubborn = true;
        Window(new(1500, 1100), resizes: true);
        Rig.Until(() => Now().Bars, "the scroll bars");
        Reaches(new(1500, 1100), Small);
    }

    // ---- Plug-ins that go on asking -----------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void One_that_goes_on_asking_for_the_same_size_gets_it(bool atOnce)
    {
        var view = Window(new(300, 200), resizes: true);
        int asked = 0;
        StandIn.OnSized = (v, told) =>
        {
            if (told.Width == 1500 || ++asked > 50) return;
            if (atOnce) v.Ask(1500, 1100); else _rig.Thread.Post(() => v.Ask(1500, 1100));
        };
        On(() => view.Ask(1500, 1100));
        Rig.Until(() => view.Size.Width == 1500, "its size");
        Assert.InRange(asked, 1, 5);
        Reaches(new(1500, 1100), Small);
    }

    [Fact]
    public void One_that_never_agrees_with_itself_ends()
    {
        var view = Window(new(300, 200), resizes: true);
        int asked = 0;
        StandIn.OnSized = (v, _) => { if (++asked < 5000) v.Ask(asked % 2 == 0 ? 300 : 310, 200); };
        On(() => view.Ask(310, 200));
        Assert.InRange(asked, 1, 50);
        StandIn.OnSized = null;
        On(() => view.Ask(320, 200));
        Assert.Equal(new Size(320, 200), Now().Room);
    }

    /// <summary>One that takes another size, too big each time, whenever it is told one, or asks for another a moment later.</summary>
    [Theory]
    [InlineData("alternates")]
    [InlineData("grows")]
    [InlineData("asks")]
    public void One_that_is_never_content_is_left_with_its_size_after_a_few_tries(string how)
    {
        var view = Window(new(300, 200), resizes: true);
        int told = 0;
        StandIn.OnSized = (v, _) =>
        {
            int n = Interlocked.Increment(ref told);
            if (how == "alternates") v.Size = new(n % 2 == 0 ? 1500 : 1600, 1100);
            else if (how == "grows") v.Size = new(1500 + n, 1100);
            else if (n < 200) _rig.Thread.Post(() => v.Ask(1500 + n % 7, 1100));
        };
        On(() => view.Ask(1500, 1100));
        if (how == "asks") Rig.Until(() => Volatile.Read(ref told) >= 200, "all it asks for");
        else Thread.Sleep(300);
        Settle();
        if (how != "asks") Assert.InRange(Volatile.Read(ref told), 1, 10);
        else Assert.InRange(view.Sized.Count(s => s.Told.Width < 1500), 1, 20);
        Assert.True(Now() is { Bars: true } look && Small.Contains(look.Window), $"{Now()}");
        StandIn.OnSized = null;
        // It is not held against it: made smaller by hand, it is as big as that again.
        On(() => { Form.Size = new(400, 300); return 0; });
        Settle();
        Assert.True(Now() is { Bars: false, Whole: true }, $"{Now()}");
    }

    // ---- From another thread -----------------------------------------------------------------------

    [Fact]
    public void A_size_asked_for_from_another_thread_is_told_on_the_windows_thread_once_the_window_has_it()
    {
        var view = Window(new(300, 200));
        int ui = On(() => Environment.CurrentManagedThreadId);
        Assert.Equal(0, view.Ask(500, 350));
        Rig.Until(() => !view.Sized.IsEmpty, "it is told");
        Assert.Equal([(new Size(500, 350), ui, new Size(500, 350))], view.Sized);
    }

    [Fact]
    public void Asking_from_another_thread_waits_for_nothing_and_the_last_size_counts()
    {
        var view = Window(new(300, 200));
        object held = new();
        bool got = false;
        using var clicked = new ManualResetEventSlim();
        lock (held)
        {
            view.Clicked = () => { clicked.Set(); got = Monitor.TryEnter(held, 8000); if (got) Monitor.Exit(held); };
            Rig.Message(view.Handle, StandInView.Click, 1);
            Assert.True(clicked.Wait(5000));
            // The windows' thread waits for what this one holds.
            Assert.True(Elsewhere(() => { for (int i = 1; i <= 100; i++) view.Ask(300 + i, 200 + i); }), "asking waits for the windows' thread");
            Assert.Empty(view.Sized);
        }
        Rig.Until(() => !view.Sized.IsEmpty, "it is told");
        Settle();
        Assert.True(got);
        Assert.Equal((new Size(400, 300), new Size(400, 300)), (view.Size, Now().Room));
        Assert.Single(view.Sized);
    }

    [Fact]
    public void A_size_asked_for_from_another_thread_as_the_window_closes_is_nobodys()
    {
        var view = Window(new(300, 200));
        On(() => { bool asked = Elsewhere(() => view.Ask(500, 350)); Form.Shut(); return asked; });
        Settle();
        Assert.Empty(view.Sized);
    }

    [Fact]
    public void A_plug_ins_view_is_used_on_its_own_thread_only()
    {
        Window(new(300, 200));
        var form = On(() => Form);
        Assert.Throws<InvalidOperationException>(() => form.ViewSize);
        Assert.Equal((300, 200), On(() => form.ViewSize));
    }

    // ---- Sizes by hand ------------------------------------------------------------------------------

    [Fact]
    public void Resized_by_hand_the_plug_in_is_told_what_the_window_really_has()
    {
        // As wide as it is asked, and three quarters of that in height: more than the screen has.
        var view = Window(new(400, 300), resizes: true, allows: s => new(s.Width, s.Width * 3 / 4));
        On(() => { Form.Size = new(690, 400); return 0; });
        Settle();
        var look = Now();
        Assert.Equal(look.Plugin.Size, view.Size);
        Assert.All(view.Sized, s => Assert.Equal(s.Room, s.Told));
        Assert.True(look.Whole || look.Bars, $"{look}");
        Reaches(view.Size, Small);
    }

    /// <summary>On the screen there is. One of a fixed ratio does not fill it.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Maximised_and_back_it_is_as_it_was(bool ratio, bool asks)
    {
        var view = Window(new(300, 200), resizes: true, allows: ratio ? s => { int unit = Math.Max(1, Math.Min(s.Width / 3, s.Height / 2)); return new(unit * 3, unit * 2); } : null);
        EditorWindow.WorkAreaOf = _screens;
        On(() => { Form.Location = new(40, 30); return 0; });
        Settle();
        var before = Now();
        for (int round = 0; round < 2; round++)
        {
            On(() => { Form.WindowState = FormWindowState.Maximized; return 0; });
            Settle();
            Assert.True(view.Size.Width > 300 && Now().Plugin.Size == view.Size && Now() is { Whole: true, Bars: false }, $"{Now()}");
            if (asks) { On(() => view.Ask(4000, 3000)); Settle(); }
            On(() => { Form.WindowState = FormWindowState.Normal; return 0; });
            Settle();
            Assert.Equal((before, new Size(300, 200)), (Now(), view.Size));
        }
    }

    [Fact]
    public void Minimised_and_back_it_is_as_it_was()
    {
        var view = Window(new(400, 300), resizes: true, allows: s => new(Math.Max(s.Width, 200), Math.Max(s.Height, 150)));
        var before = Now();
        On(() => { Form.WindowState = FormWindowState.Minimized; return 0; });
        Settle();
        Assert.DoesNotContain(view.Sized, s => s.Told != new Size(400, 300));
        On(() => { Form.WindowState = FormWindowState.Normal; return 0; });
        Settle();
        Assert.Equal((before.Window, before.Plugin), (Now().Window, Now().Plugin));
    }

    [Fact]
    public void One_with_scroll_bars_is_the_same_after_being_minimised()
    {
        Window(new(1500, 1100));
        Scroll(Down, Last);
        var before = Now();
        On(() => { Form.WindowState = FormWindowState.Minimized; return 0; });
        Settle();
        On(() => { Form.WindowState = FormWindowState.Normal; return 0; });
        Settle();
        Assert.Equal((before.Window, before.Plugin.Size, true), (Now().Window, Now().Plugin.Size, Now().Bars));
        Reaches(new(1500, 1100), Small);
    }

    [Fact]
    public void One_that_gets_too_big_while_it_is_minimised_can_be_reached_afterwards()
    {
        var view = Window(new(300, 200));
        On(() => { Form.WindowState = FormWindowState.Minimized; return 0; });
        On(() => view.Ask(1500, 1100));
        On(() => { Form.WindowState = FormWindowState.Normal; return 0; });
        Settle();
        Assert.Equal(Small, Now().Window);
        Reaches(new(1500, 1100), Small);
    }

    // ---- Scaling and screens ------------------------------------------------------------------------

    [Theory]
    [InlineData(100, false)]
    [InlineData(125, false)]
    [InlineData(150, true)]
    [InlineData(200, true)]
    public void At_each_scaling_it_fits_or_scrolls(int percent, bool bars)
    {
        Window(new(480, 320));
        On(() => { Form.ApplyDpi(96 * percent / 100); return 0; });
        Settle();
        Assert.Equal(bars, Now().Bars);
        Reaches(new(480 * percent / 100, 320 * percent / 100), Small);
        On(() => { Form.ApplyDpi(96); return 0; });
        Settle();
        Assert.Equal((new Size(480, 320), false), (Now().Room, Now().Bars));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void On_a_screen_with_another_scaling_it_is_scaled_once(bool resizes)
    {
        Window(new(400, 300), resizes);
        // What WinForms makes of WM_DPICHANGED, which this process does not get: 125%, and the window that much bigger.
        On(() =>
        {
            var form = Form;
            nint to = Marshal.AllocHGlobal(Marshal.SizeOf<Rect>());
            try
            {
                Marshal.StructureToPtr(new Rect { Left = 70, Top = 50, Right = 70 + form.Width * 5 / 4, Bottom = 50 + form.Height * 5 / 4 }, to, false);
                const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var said = Activator.CreateInstance(typeof(DpiChangedEventArgs), any, null, [96, Message.Create(form.Handle, 0x02E0, 120 << 16 | 120, to)], null);
                typeof(EditorWindow).GetMethod("OnDpiChanged", any)!.Invoke(form, [said]);
            }
            finally { Marshal.FreeHGlobal(to); }
            return 0;
        });
        Settle();
        Assert.Equal((new Size(500, 375), new Size(500, 375)), (Now().Room, Now().Plugin.Size));
    }

    /// <summary>Moved by hand, by its title bar.</summary>
    private void Move(int x, int y)
    {
        On(() =>
        {
            var form = Form;
            SendMessage(form.Handle, 0x0231, 0, 0);         // WM_ENTERSIZEMOVE
            form.Location = new(x, y);
            SendMessage(form.Handle, 0x0232, 0, 0);         // WM_EXITSIZEMOVE
            return 0;
        });
        Settle();
    }

    [Fact]
    public void Moved_to_a_smaller_screen_and_back_it_can_be_reached_on_both()
    {
        Window(new(500, 400));
        var (big, small) = (new Rectangle(0, 0, 600, 600), new Rectangle(600, 0, 300, 250));
        EditorWindow.WorkAreaOf = w => w.Left >= 600 ? small : big;
        Move(620, 10);
        Assert.True(Now().Bars);
        Reaches(new(500, 400), small);
        Move(10, 10);
        Assert.Equal((new Size(500, 400), false), (Now().Room, Now().Bars));
    }

    [Fact]
    public void Moved_on_its_screen_it_stays_where_it_was_put()
    {
        Window(new(400, 300));
        Move(Small.Right - 50, Small.Bottom - 50);
        Assert.Equal(new Point(Small.Right - 50, Small.Bottom - 50), Now().Window.Location);
    }

    [Fact]
    public void When_the_screen_gets_smaller_it_can_still_be_reached()
    {
        Window(new(600, 400));
        var less = new Rectangle(0, 0, 400, 300);
        EditorWindow.WorkAreaOf = _ => less;
        On(() => SendMessage(Form.Handle, 0x007E, 32, 0));          // WM_DISPLAYCHANGE
        Settle();
        Assert.True(Now().Bars);
        Reaches(new(600, 400), less);
    }

    // ---- The mouse wheel ----------------------------------------------------------------------------

    [Fact]
    public void The_wheel_scrolls_over_a_scroll_bar_only()
    {
        Window(new(1500, 1100));
        nint At(Point on) => (nint)((on.Y << 16) | (on.X & 0xFFFF));
        nint down = -120 << 16;
        // Passed on by the plug-in, which had no use for it: nothing moves under the mouse.
        On(() => SendMessage(Form.Handle, 0x020A, down, At(Form.PointToScreen(new(50, 50)))));
        Assert.Equal(Point.Empty, Now().Plugin.Location);
        On(() => SendMessage(Form.Handle, 0x020A, down, At(Form.PointToScreen(new(Form.ClientSize.Width + 5, 50)))));
        Assert.True(Now().Plugin is { X: 0, Y: < 0 }, $"{Now().Plugin}");
        On(() => SendMessage(Form.Handle, 0x020A, down, At(Form.PointToScreen(new(50, Form.ClientSize.Height + 5)))));
        Assert.True(Now().Plugin is { X: < 0 }, $"{Now().Plugin}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern long GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, int message, nint w, nint l);
}
