using HSAssist.Core.Audio;
using HSAssist.Osu;
using HSAssist.Server;

namespace HSAssist.Desktop.Tests;

/// <summary>A project an earlier version rendered sounds for gets smaller by itself, but never in the way of something else.</summary>
public sealed class SoundPackingTests
{
    [Fact]
    public void An_earlier_versions_sounds_are_packed_once_nothing_else_goes_on() => Ui.Run(() =>
    {
        var every = Studio.PackEvery;
        Studio.PackEvery = TimeSpan.FromMilliseconds(20);
        try
        {
            using var desk = new Desk();
            string folder = Path.Combine(OsuEndpoints.WorkFolder(desk.Project), SampleBouncer.Folder);
            string[] sounds = [.. Enumerable.Range(0, 3).Select(i => Path.Combine(folder, $"kick-{i}.wav"))];
            using var over = new ManualResetEventSlim();
            var job = desk.Studio.RunJob("Export", (_, _) => { over.Wait(TimeSpan.FromSeconds(30)); return true; });
            Directory.CreateDirectory(folder);
            foreach (string sound in sounds) AudioFile.WriteWav(sound, AudioBuffer.Silence(48000, 2, 4800));
            desk.Reopen();
            Ui.Pump(400);
            Assert.Equal(sounds, Directory.GetFiles(folder).Order());
            over.Set();
            Ui.Until(() => job.IsCompleted && Directory.GetFiles(folder).All(f => f.EndsWith(".flac", StringComparison.Ordinal)), "the packed sounds");
            Assert.Equal(sounds.Select(s => s + ".flac"), Directory.GetFiles(folder).Order());
            Assert.All(sounds, s => Assert.Equal(4800, AudioFile.Read(s).Length));
        }
        finally { Studio.PackEvery = every; }
    });
}
