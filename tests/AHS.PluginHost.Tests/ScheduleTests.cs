using HSAssist.Plugins;
using NAudio.Vst3;

namespace HSAssist.PluginHost.Tests;

/// <summary>
/// Notes scheduled one after another while processing (as live playback does, a note per hit) reach the plug-in
/// once each. Needs an instrument plug-in on the machine (Serum 2); without one the test has nothing to do.
/// </summary>
[Collection("NativeSeams")]      // never beside the tests that put a pretend loader in the place of the real one
public sealed class ScheduleTests
{
    private const string Path = @"C:\Program Files\Common Files\VST3\Serum2.vst3";
    private const string ClassId = "58455356736673506572756D20320000";

    private static (int Ons, int Offs, int MostInABlock) Run(Vst3PluginOptions options)
    {
        using var module = Vst3Module.Load(PluginScanner.Binary(Path));
        var cls = module.GetClasses().First(c => c.IsAudioModule && c.ClassId.ToString() == ClassId);
        using var plugin = module.CreatePlugin(cls, 48000, 256, options);
        int ons = 0, offs = 0, most = 0;
        plugin.BlockObserver = (_, _, events, count) =>
        {
            most = Math.Max(most, count);
            for (int i = 0; i < count; i++) { if (events[i].Type == 0) ons++; else if (events[i].Type == 1) offs++; }
        };
        var input = new float[256 * Math.Max(1, plugin.InputChannelCount)];
        var output = new float[256 * Math.Max(1, plugin.OutputChannelCount)];
        long clock = 0;
        // A hit every 4th block, scheduled in the block it plays in, with its note-off 2 blocks later.
        for (int block = 0; block < 60; block++)
        {
            if (block % 4 == 0)
            {
                plugin.ScheduleNoteOn(clock + 10, 48 + block % 12, 0.8f, 0);
                plugin.ScheduleNoteOff(clock + 10 + 512, 48 + block % 12, 0f, 0);
            }
            plugin.Process(input, output, 256);
            clock += 256;
        }
        return (ons, offs, most);
    }

    [Fact]
    public void EachScheduledNoteIsDeliveredOnce()
    {
        if (!Directory.Exists(Path) && !File.Exists(Path)) return;
        var (ons, offs, most) = Run(new Vst3PluginOptions());
        Assert.Equal(15, ons);
        Assert.Equal(15, offs);
        Assert.True(most <= 3, $"{most} events in one block");
    }

    [Fact]
    public void TheOldSchedulingSentEveryEarlierNoteAgain()
    {
        if (!Directory.Exists(Path) && !File.Exists(Path)) return;
        var (ons, _, most) = Run(new Vst3PluginOptions { LegacyScheduleReplay = true });
        Assert.True(ons > 15 && most > 3, $"{ons} note-ons, {most} events in the busiest block");
    }

    [Fact]
    public void NoteIdsPairANoteOnWithItsNoteOff()
    {
        if (!Directory.Exists(Path) && !File.Exists(Path)) return;
        using var module = Vst3Module.Load(PluginScanner.Binary(Path));
        var cls = module.GetClasses().First(c => c.IsAudioModule && c.ClassId.ToString() == ClassId);
        using var plugin = module.CreatePlugin(cls, 48000, 256, new Vst3PluginOptions { UniqueNoteIds = true });
        var seen = new List<Vst3EventInfo>();
        plugin.BlockObserver = (_, _, events, count) => { for (int i = 0; i < count; i++) seen.Add(events[i]); };
        // The same pitch twice, overlapping: each note-off carries the id of the note-on it ends, oldest first.
        plugin.ScheduleNoteOn(0, 60, 0.8f, 0);
        plugin.ScheduleNoteOn(100, 60, 0.8f, 0);
        plugin.ScheduleNoteOff(200, 60, 0f, 0);
        plugin.ScheduleNoteOff(300, 60, 0f, 0);
        var input = new float[256 * Math.Max(1, plugin.InputChannelCount)];
        var output = new float[256 * Math.Max(1, plugin.OutputChannelCount)];
        for (int block = 0; block < 2; block++) plugin.Process(input, output, 256);
        var ids = seen.Select(e => (e.Type, e.NoteId)).ToArray();
        Assert.Equal([(0, 1), (0, 2), (1, 1), (1, 2)], ids);
    }
}
