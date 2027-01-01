using AHS.Core.Audio;
using AHS.Core.Beats;
using AHS.Core.Drums;
using AHS.Core.IO;
using AHS.Core.Pipeline;
using AHS.Core.Separation;
using AHS.Plugins;
using AHS.Server;
using AHS.Server.Playback;

namespace AHS.Tests.Server;

/// <summary>Files written whole or not at all, and read again only when they changed.</summary>
public sealed class SafeFilesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ahs-files-" + Guid.NewGuid().ToString("N"));

    public SafeFilesTests() => Directory.CreateDirectory(_folder);
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void A_write_that_fails_keeps_the_old_file_and_leaves_nothing_behind()
    {
        string file = Path.Combine(_folder, "a.json");
        AtomicFile.WriteAllText(file, "old");
        Assert.Throws<InvalidOperationException>(() => AtomicFile.Write(file, temp => { File.WriteAllText(temp, "ha"); throw new InvalidOperationException(); }));
        Assert.Equal("old", File.ReadAllText(file));
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Fact]
    public void A_write_of_a_read_only_copy_that_fails_leaves_nothing_behind()
    {
        string file = Path.Combine(_folder, "a.json");
        Assert.Throws<InvalidOperationException>(() => AtomicFile.Write(file, temp => { File.WriteAllText(temp, "ha"); File.SetAttributes(temp, FileAttributes.ReadOnly); throw new InvalidOperationException(); }));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Theory]
    [InlineData("x", ".osu", 255)]
    [InlineData("x", "", 255)]
    [InlineData("\U0001F941", ".osu", 254)]                 // two characters each: none is cut in half
    [InlineData("\U0001F941", ".wav", 252)]
    public void The_longest_names_can_be_written(string of, string ending, int length)
    {
        string name = string.Concat(Enumerable.Repeat(of, (length - ending.Length) / of.Length)) + ending, half = "";
        Assert.Equal(length, name.Length);
        AtomicFile.Write(Path.Combine(_folder, name), temp => { half = Path.GetFileName(temp); File.WriteAllText(temp, "text"); });
        Assert.Equal([name], Directory.GetFiles(_folder).Select(Path.GetFileName));
        Assert.InRange(half.Length, 37, 255);
        Assert.Equal(ending, Path.GetExtension(half[..^37]));
        Assert.False(char.IsHighSurrogate(half[..^(37 + ending.Length)][^1]));
    }

    [Fact]
    public async Task Readers_never_see_half_a_file_while_writers_race()
    {
        string file = Path.Combine(_folder, "b.json");
        string[] texts = [new('a', 200_000), new('b', 150_000), new('c', 250_000)];
        AtomicFile.WriteAllText(file, texts[0]);
        var writers = texts.Select(t => Task.Run(() => { for (int i = 0; i < 40; i++) AtomicFile.WriteAllText(file, t); })).ToArray();
        while (!writers.All(w => w.IsCompleted))
        {
            string seen;
            try { seen = File.ReadAllText(file); }
            catch (IOException) { continue; }        // being replaced this very moment (Windows)
            catch (UnauthorizedAccessException) { continue; }
            Assert.Contains(seen, texts);
        }
        await Task.WhenAll(writers);
    }

    [Fact]
    public async Task A_file_that_is_being_replaced_is_not_taken_for_a_missing_one()
    {
        // Windows takes the old one away and puts the new one there: for an instant there is none. Here it lasts.
        string file = Path.Combine(_folder, "a.json"), made = Path.Combine(_folder, "made");
        foreach (Func<string> look in new Func<string>[] { () => AtomicFile.Exists(file) ? "there" : "missing", () => AtomicFile.ReadAllText(file) })
        {
            File.WriteAllText(file, "old");
            File.WriteAllText(made, "there");
            using var gone = new ManualResetEventSlim();
            var save = Task.Run(() => AtomicFile.Replace(made, file, (from, to) => { File.Delete(to); gone.Set(); Thread.Sleep(150); File.Move(from, to); }));
            gone.Wait();
            Assert.False(File.Exists(file));
            Assert.Equal("there", look());
            await save;
        }
        Assert.False(AtomicFile.Exists(Path.Combine(_folder, "never.json")));
        Assert.Throws<FileNotFoundException>(() => AtomicFile.ReadAllText(Path.Combine(_folder, "never.json")));
    }

    [Fact]
    public async Task Its_stamp_does_not_say_it_is_missing()
    {
        string file = Path.Combine(_folder, "a.json"), made = Path.Combine(_folder, "made");
        File.WriteAllText(file, "old");
        File.WriteAllText(made, "newer");
        using var gone = new ManualResetEventSlim();
        var save = Task.Run(() => AtomicFile.Replace(made, file, (from, to) => { File.Delete(to); gone.Set(); Thread.Sleep(150); File.Move(from, to); }));
        gone.Wait();
        Assert.Equal(5, FileStamp.Of(file, 0).Length);
        await save;
        Assert.Equal(new FileStamp(0, -1, 7), FileStamp.Of(Path.Combine(_folder, "never.json"), 7));
        Assert.Null(AtomicFile.ReadIfThere(Path.Combine(_folder, "never.json")));
    }

    /// <summary>chains.json has saves of its own.</summary>
    [Fact]
    public async Task Nor_do_the_chains_look_missing_while_they_are_replaced()
    {
        string file = Path.Combine(_folder, ChainFile.DefaultName);
        Assert.Null(ChainFile.ReadIfThere(file));
        var chains = ChainFile.Empty();
        chains.Save(file);
        byte[] whole = File.ReadAllBytes(file);
        foreach (Func<bool> there in new Func<bool>[] { () => ChainEndpoints.Stamp(file).Length == whole.Length, () => ChainFile.ReadIfThere(file)?.SequenceEqual(whole) == true })
        {
            using var gone = new ManualResetEventSlim();
            var save = Task.Run(() => chains.SaveLate(file, wanted: () => { File.Delete(file); gone.Set(); Thread.Sleep(150); return true; }, done: () => { }));
            gone.Wait();
            Assert.False(File.Exists(file));
            Assert.True(there());
            await save;
        }
    }

    /// <summary>A save may wait seconds for its file: whoever looks for others, as the undo watch does on the UI thread, does not wait with it.</summary>
    [Fact]
    public void A_save_that_takes_long_holds_up_nobody_who_looks_for_other_files()
    {
        string made = Path.Combine(_folder, "made");
        File.WriteAllText(made, "new");
        bool looked = false;
        AtomicFile.Replace(made, Path.Combine(_folder, "a.json"), (from, to) =>
        {
            var others = new Thread(() => { for (int i = 0; i < 500; i++) AtomicFile.Exists(Path.Combine(_folder, $"none{i}.json")); }) { IsBackground = true };
            others.Start();
            looked = others.Join(TimeSpan.FromSeconds(5));
            File.Move(from, to);
        });
        Assert.True(looked);
    }

    [Fact]
    public void A_read_only_file_is_refused_at_once()
    {
        string made = Path.Combine(_folder, "made.tmp"), file = Path.Combine(_folder, "fixed.json");
        File.WriteAllText(made, "new");
        File.WriteAllText(file, "old");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        int tries = 0;
        try { Assert.Throws<UnauthorizedAccessException>(() => AtomicFile.Replace(made, file, (_, _) => { tries++; throw new UnauthorizedAccessException(); })); }
        finally { File.SetAttributes(file, FileAttributes.Normal); }
        Assert.Equal(1, tries);
        Assert.Equal("old", File.ReadAllText(file));
    }

    [Fact]
    public void A_shared_file_is_parsed_again_only_after_a_write_even_of_the_same_size_and_time()
    {
        string file = Path.Combine(_folder, "c.json");
        int reads = 0;
        var files = new FileCache<string>(path => { reads++; return File.ReadAllText(path); });
        AtomicFile.WriteAllText(file, "one");
        var at = File.GetLastWriteTimeUtc(file);
        Assert.Equal("one", files.Get(file));
        Assert.Same(files.Get(file), files.Get(file));
        Assert.Equal(1, reads);
        AtomicFile.WriteAllText(file, "two");
        File.SetLastWriteTimeUtc(file, at);
        Assert.Equal("two", files.Get(file));
    }

    [Fact]
    public void The_song_without_drums_is_silent_where_only_drums_play_also_at_48_kHz()
    {
        const int stem = 44100;
        var drums = new float[stem * 2];
        for (int hit = 0; hit < 8; hit++)
            for (int i = 0; i < 4000; i++) drums[hit * 11025 + i] += (float)(0.7 * Math.Sin(i * 0.05) * Math.Exp(-i / 900.0));
        var stems = new AudioBuffer(stem, [drums, (float[])drums.Clone()]);
        var song = Resampler.Resample(stems, 48000);          // a song of drums only, at 48 kHz
        var rest = ProjectSession.Subtract(song, stems);
        static double Level(AudioBuffer a) => 10 * Math.Log10(a.Channels[0].Sum(x => (double)x * x) + 1e-12);
        Assert.True(Level(rest) < Level(song) - 60, $"{Level(rest) - Level(song):0.0} dB left");
    }

    [Fact]
    public void Drums_without_a_kit_split_count_as_separated_when_no_kit_is_asked_for()
    {
        var cache = new StemCache(_folder);
        string folder = cache.Folder("song");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "drums.flac"), "");
        TranscribedHitsFile.Write(Path.Combine(folder, TranscribedHitsFile.Name), []);
        File.WriteAllText(Path.Combine(folder, "stems.json"), "{\"Gains\":{\"drums\":1}}");
        cache.SaveGrid("song", new BeatGrid([0, 0.5, 1], 4, [new TempoSegment(0, 2, 0.5, true, 0)], 1));
        Assert.NotNull(cache.TryLoadNames("song", needKit: false));
        Assert.Null(cache.TryLoadNames("song", needKit: true));
    }

    [Fact]
    public void A_Play_pressed_before_a_Stop_or_a_newer_Play_never_starts()
    {
        using var plugins = new PluginService();
        if (plugins.HostExe is null) return;
        using var engine = new NativeEngine(plugins);
        var mix = new MixState("pattern", null, false, 1, 0, 1, [], [], [], null);
        var before = engine.Ask();
        engine.MarkStopped();
        engine.Play(null!, 0, mix, before);                    // would fail on the missing project if it went ahead
        var first = engine.Ask();
        engine.Ask();
        engine.Play(null!, 0, mix, first);
        Assert.Equal(0, plugins.Host.Generation);
    }

    [Fact]
    public void Of_two_mixes_the_later_has_the_higher_stamp_and_a_change_to_one_keeps_it()
    {
        var a = new MixState("pattern", null, false, 1, 0, 1, [], [], [], null);
        var b = new MixState("pattern", null, false, 1, 0, 1, [], [], [], null);
        Assert.True(b.Stamp > a.Stamp);
        Assert.Equal(a.Stamp, (a with { Loop = [0, 1] }).Stamp);
    }
}

/// <summary>A file that is read nearly all the time is so only while the reader gets to run: nothing else runs meanwhile.</summary>
[Collection("Alone")]
public sealed class BusyFileTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ahs-files-" + Guid.NewGuid().ToString("N"));

    public BusyFileTests() => Directory.CreateDirectory(_folder);
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>Windows' rule, wherever the tests run: a file open for reading is not replaced. Someone reads it nearly all the time.</summary>
    [Fact]
    public async Task Saves_get_through_while_the_file_is_read_nearly_all_the_time()
    {
        string file = Path.Combine(_folder, "busy.json");
        var open = new object();
        using var stop = new CancellationTokenSource();
        var reader = Task.Factory.StartNew(() =>
        {
            var clock = new System.Diagnostics.Stopwatch();
            while (!stop.IsCancellationRequested)
            {
                clock.Restart();
                lock (open) while (clock.Elapsed.TotalMilliseconds < 0.9) { }
                while (clock.Elapsed.TotalMilliseconds < 1) { }
            }
        }, TaskCreationOptions.LongRunning);
        int refused = 0;
        var writers = Enumerable.Range(0, 3).Select(w => Task.Run(() =>
        {
            for (int i = 0; i < 20; i++)
            {
                string made = Path.Combine(_folder, $"{w}-{i}.tmp");
                File.WriteAllText(made, "whole");
                AtomicFile.Replace(made, file, (from, to) =>
                {
                    if (!Monitor.TryEnter(open)) { Interlocked.Increment(ref refused); throw new UnauthorizedAccessException(); }
                    try { File.Move(from, to, overwrite: true); }
                    finally { Monitor.Exit(open); }
                });
            }
        })).ToArray();
        await Task.WhenAll(writers);
        await stop.CancelAsync();
        await reader;
        Assert.True(refused > 60, $"only {refused} refusals: the file was not busy");
        Assert.Equal("whole", File.ReadAllText(file));
        Assert.Single(Directory.GetFiles(_folder));
    }
}
