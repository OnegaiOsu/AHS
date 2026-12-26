using HSAssist.Plugins;

namespace HSAssist.PluginHost;

/// <summary>
/// Notices a plug-in that does not come back from a call. After a block of sound nothing is heard any more, after a call on the windows'
/// thread (it is taken away, hands over its settings, handles a click) every plug-in window stands still, and whatever needs that call
/// to end waits with it, while the rest of this process goes on as if nothing were wrong. No thread can be taken out of a plug-in, so
/// the app is told, and ends the process. Where a plug-in may take its time (it is loaded) the app is told too, after half a minute:
/// it says so, and the user may stop it.
/// </summary>
internal sealed class HangWatch : IDisposable
{
    /// <summary>The longest one block may take, seconds: while it is played, and in a render, where a plug-in may read its samples first.</summary>
    internal const int Playing = 5, Rendering = 60;
    /// <summary>From here on the app says that a plug-in takes long, and how long that is by now every so many seconds.</summary>
    internal const int Slow = 30, SlowAgain = 10;
    private const int LooksPerSecond = 4;

    /// <summary>
    /// The longest a plug-in may be in a step on the windows' thread, seconds (0: as long as it takes). Only where it has nothing to load:
    /// samples can take minutes, and a click in its window may load a preset.
    /// </summary>
    internal static int Longest(HostStep step) => step switch
    {
        HostStep.SettingsOut or HostStep.Values or HostStep.Knobs or HostStep.CloseWindow or HostStep.Remove => 10,
        HostStep.Message => 60,
        _ => 0,
    };

    /// <summary>The steps a plug-in may take its time in.</summary>
    private static bool MayTakeLong(HostStep step) => step is HostStep.Load or HostStep.SettingsIn or HostStep.WarmUp or HostStep.OpenWindow or HostStep.Message;

    private readonly System.Threading.Timer _timer;
    private readonly int _everyMs;
    private volatile bool _over;

    /// <param name="answers">Whether the windows' thread lets messages in: it does in a menu or a dialog of the plug-in's, however long that is open.</param>
    /// <param name="slow">A plug-in takes long over a step that may take long; with 0 seconds: it is out of it.</param>
    public HangWatch(HostRecord record, Func<bool> answers, Action<PluginStuck> stuck, Action<PluginSlow>? slow = null, int looksPerSecond = LooksPerSecond, int everyMs = 1000 / LooksPerSecond)
    {
        _everyMs = everyMs;
        Same playing = new(), rendering = new(), window = new();
        PluginSlow? told = null;
        _timer = new(_ =>
        {
            if (playing.Looks(record.InPlayback) == Playing * looksPerSecond) stuck(new(StuckIn.Playback, Playing));
            if (rendering.Looks(record.InRender) == Rendering * looksPerSecond) stuck(new(StuckIn.Render, Rendering));
            var (step, plugin, call) = record.InWindow;
            int looks = window.Looks((plugin, call)), most = Longest(step), over = looks - Slow * looksPerSecond;
            if (told is not null && over < 0) { slow?.Invoke(told with { Seconds = 0 }); told = null; }
            if (slow is not null && over >= 0 && over % (SlowAgain * looksPerSecond) == 0 && MayTakeLong(step) && record.Of(plugin) is { } of)
            {
                // A dialog opened from its window is the user's own doing; while it loads it may be one behind the others.
                bool asks = answers();
                if (step != HostStep.Message || !asks) slow(told = new(step, of.Name, of.Lane, of.Device, looks / looksPerSecond, asks));
            }
            if (most > 0 && looks == most * looksPerSecond)
            {
                if (answers()) window.Again(); else stuck(new(StuckIn.Window, most));
            }
            Next();
        });
        Next();
    }

    /// <summary>One look after the other: asking the windows' thread may take a while.</summary>
    private void Next()
    {
        try { if (!_over) _timer.Change(_everyMs, Timeout.Infinite); }
        catch (ObjectDisposedException) { /* it ends */ }
    }

    public void Dispose()
    {
        _over = true;
        _timer.Dispose();
    }

    /// <summary>
    /// The call a thread is in, looked at again and again. The looks are counted, not the time: a computer that was asleep in the middle
    /// of a call had nothing hanging.
    /// </summary>
    internal sealed class Same
    {
        private int _call, _looks;

        /// <summary>How many looks in a row found the same call before this one (0: it is in none, or in another).</summary>
        public int Looks((int Plugin, int Call) now)
        {
            if (now.Plugin < 0 || now.Call != _call) { (_call, _looks) = (now.Call, 0); return 0; }
            return ++_looks;
        }

        public void Again() => _looks = 0;
    }
}
