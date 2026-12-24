using HSAssist.Plugins;

namespace HSAssist.PluginHost;

/// <summary>
/// Notices a plug-in that does not come back from a block of sound. Nothing is heard from then on, and whatever needs that block to
/// end (its settings, another arrangement, the output let go) waits with it, while the rest of this process goes on as if nothing were
/// wrong. No thread can be taken out of a plug-in, so the app is told, and ends the process.
/// </summary>
internal sealed class SoundWatch : IDisposable
{
    /// <summary>The longest one block may take, seconds: while it is played, and in a render, where a plug-in may read its samples first.</summary>
    internal const int Playing = 5, Rendering = 60;
    private const int LooksPerSecond = 4;

    private readonly System.Threading.Timer _timer;

    public SoundWatch(HostRecord record, Action<SoundStuck> stuck, int everyMs = 1000 / LooksPerSecond)
    {
        Block playing = new(Playing * LooksPerSecond), rendering = new(Rendering * LooksPerSecond);
        _timer = new(_ =>
        {
            if (playing.Look(record.InPlayback)) stuck(new(false, Playing));
            if (rendering.Look(record.InRender)) stuck(new(true, Rendering));
        }, null, everyMs, everyMs);
    }

    public void Dispose() => _timer.Dispose();

    /// <summary>
    /// The block a thread is in, looked at again and again. The looks are counted, not the time: a computer that was asleep in the middle
    /// of a block had nothing hanging.
    /// </summary>
    internal sealed class Block(int most)
    {
        private int _call, _looks;

        /// <summary>True once, when the same block is still there after so many looks.</summary>
        public bool Look((int Plugin, int Call) now)
        {
            if (now.Plugin < 0 || now.Call != _call) { (_call, _looks) = (now.Call, 0); return false; }
            return ++_looks == most;
        }
    }
}
