namespace HSAssist.PluginHost.Tests;

/// <summary>The host's thread: one thing after the other, whatever the plug-ins let in, and nothing taken from under one.</summary>
[Collection("NativeSeams")]
public sealed class HostThreadTests : IDisposable
{
    private readonly Rig _rig = new();
    private readonly List<string> _did = [];
    public void Dispose() => _rig.Dispose();

    private void Do(string what) { lock (_did) _did.Add(what); }
    private string Did { get { lock (_did) return string.Join(' ', _did); } }

    /// <summary>Something a plug-in does in its own window, outside of any request, for as long as it is told to.</summary>
    private ManualResetEventSlim MenuOpens()
    {
        var (open, close) = (new ManualResetEventSlim(), new ManualResetEventSlim());
        _rig.Thread.Post(() => new Menu(open, close).Open());
        Assert.True(open.Wait(5000));
        return close;
    }

    /// <summary>A window whose one message opens a menu.</summary>
    private sealed class Menu : NativeWindow
    {
        private readonly ManualResetEventSlim _open, _close;
        public Menu(ManualResetEventSlim open, ManualResetEventSlim close)
        {
            (_open, _close) = (open, close);
            CreateHandle(new CreateParams { Parent = -3 });
        }
        public void Open() => Rig.Message(Handle, 0x8005);
        protected override void WndProc(ref Message m)
        {
            if (m.Msg != 0x8005) { base.WndProc(ref m); return; }
            _open.Set();
            StandIn.Loop(() => _close.IsSet);
        }
    }

    [Fact]
    public void Work_that_comes_in_while_a_plug_in_lets_messages_in_waits_for_it()
    {
        using var inside = new ManualResetEventSlim();
        _rig.Thread.Post(() => { Do("a"); inside.Set(); StandIn.Loop(300); Do("a-ends"); });
        Assert.True(inside.Wait(5000));
        foreach (string next in (string[])["b", "c", "d"]) _rig.Thread.Post(() => Do(next));
        Rig.Until(() => Did.EndsWith('d'), "all of it");
        Assert.Equal("a a-ends b c d", Did);
    }

    [Fact]
    public void A_dialog_does_not_keep_the_app_waiting()
    {
        using var inside = new ManualResetEventSlim();
        using var answered = new ManualResetEventSlim();
        _rig.Thread.Post(() => { inside.Set(); StandIn.Loop(() => answered.IsSet); Do("dialog-ends"); });
        Assert.True(inside.Wait(5000));
        long from = Environment.TickCount64;
        // The first of what waits lets messages in itself: the next does not come into the middle of that.
        _rig.Thread.Post(() => { Do("b"); StandIn.Loop(300); Do("b-ends"); });
        _rig.Thread.Post(() => Do("c"));
        _rig.Thread.Post(() => _rig.Thread.WhenFree(() => Do("taken")));
        Rig.Until(() => Did.EndsWith('c'), "what waits, while the dialog is open");
        Assert.InRange(Environment.TickCount64 - from, 900, 8000);
        System.Threading.Thread.Sleep(200);
        Assert.Equal("b b-ends c", Did);                // nothing is taken away while it is open
        answered.Set();
        Rig.Until(() => Did.EndsWith("taken"), "the end");
        Assert.Equal("b b-ends c dialog-ends taken", Did);
    }

    [Fact]
    public void With_a_plug_ins_menu_open_the_app_goes_on_but_nothing_is_taken_away()
    {
        var close = MenuOpens();
        long from = Environment.TickCount64;
        _rig.Thread.Post(() => { Do("a"); _rig.Thread.WhenFree(() => Do("taken")); });
        _rig.Thread.Post(() => Do("b"));
        Rig.Until(() => Did.EndsWith('b'), "the work");
        Assert.InRange(Environment.TickCount64 - from, 0, 800);         // at once
        System.Threading.Thread.Sleep(300);
        Assert.Equal("a b", Did);
        close.Set();
        Rig.Until(() => Did.EndsWith("taken"), "the end");
    }

    [Fact]
    public void Nothing_comes_into_the_middle_of_taking_something_away()
    {
        _rig.Thread.Post(() => _rig.Thread.WhenFree(() => { Do("take"); StandIn.Loop(200); Do("taken"); }));
        _rig.Thread.Post(() => Do("b"));
        Rig.Until(() => Did.EndsWith('b'), "all of it");
        Assert.Equal("take taken b", Did);
    }

    [Fact]
    public void Work_that_fails_does_not_stop_the_rest()
    {
        _rig.Thread.Post(() => throw new InvalidOperationException("on purpose"));
        _rig.Thread.Post(() => Do("b"));
        Rig.Until(() => Did == "b", "the next");
    }
}
