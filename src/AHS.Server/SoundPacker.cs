using HSAssist.Core.Audio;
using HSAssist.Osu;

namespace HSAssist.Server;

/// <summary>
/// Packs the rendered sounds an earlier version left in a project as WAVs (<see cref="PackedSound"/>), one after another while the
/// app has nothing else to do. The notes of instruments stay as they are: the sounds made from them are named by their files' size
/// and time, so they would all be rendered again.
/// </summary>
public static class SoundPacker
{
    /// <summary>What it waits after each sound, as a multiple of the time that one took: it uses a quarter of one core.</summary>
    private const int Rest = 3;

    /// <summary>Packs until there is none left, or <paramref name="goOn"/> says no. Returns whether it is through, how many it packed, and the bytes that saved.</summary>
    /// <param name="goOn">Asked before each sound: nothing plays, is exported or rendered, and the project is still open.</param>
    public static (bool Through, int Count, long Saved) Pack(ProjectSession p, Func<bool> goOn, CancellationToken stop)
    {
        string folder = Path.Combine(OsuEndpoints.WorkFolder(p), SampleBouncer.Folder);
        int count = 0; long saved = 0;
        if (!Directory.Exists(folder)) return (true, 0, 0);
        foreach (string file in Directory.GetFiles(folder, "*.wav").Where(f => f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)))
        {
            if (stop.IsCancellationRequested || !goOn()) return (false, count, saved);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            // A dry run goes first: it looks for each sound, and reads it a moment later.
            if (!OsuEndpoints.Rendered.TryEnter()) return (false, count, saved);
            try
            {
                long size = new FileInfo(file).Length;
                if (PackedSound.Pack(file) && PackedSound.FileOf(file) is { } packed) { count++; saved += size - new FileInfo(packed).Length; }
            }
            // Being read, gone meanwhile, or no room: it stays as it is.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            finally { OsuEndpoints.Rendered.Exit(); }
            stop.WaitHandle.WaitOne(clock.Elapsed * Rest);
        }
        return (true, count, saved);
    }
}
