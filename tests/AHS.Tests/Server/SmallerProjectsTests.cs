using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Osu;
using HSAssist.Server;
using HSAssist.Tests.Osu;

namespace HSAssist.Tests.Server;

/// <summary>A project's rendered sounds are kept packed: the mapset gets what it always got, and what an earlier version rendered counts.</summary>
public sealed class SmallerProjectsTests : IDisposable
{
    private const string Difficulty = "A - T (c) [Normal].osu";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hsassist-smaller-" + Guid.NewGuid().ToString("N"));
    private readonly PluginService _plugins = new();
    private string Mapset => Path.Combine(_root, "Songs", "1 Made up");
    private string SampleOf(string lane) => Path.Combine(_root, "samples", lane + ".wav");
    private static readonly (string Lane, double Gain)[] Lanes = [("kick", 9), ("snare", -3), ("perc", 4)];      // the first over full scale

    public SmallerProjectsTests()
    {
        Directory.CreateDirectory(Mapset);
        File.WriteAllText(Path.Combine(Mapset, Difficulty), $$"""
            osu file format v14

            [General]
            AudioFilename: audio.mp3
            Mode: 0

            [Metadata]
            Title:T
            Artist:A
            Creator:c
            Version:Normal

            [Difficulty]
            HPDrainRate:5
            CircleSize:4
            OverallDifficulty:8
            ApproachRate:9
            SliderMultiplier:1.4
            SliderTickRate:1

            [TimingPoints]
            0,500,4,2,1,100,1,0

            [HitObjects]
            {{string.Join("\r\n", Enumerable.Range(1, 9).Select(i => $"256,192,{i * 1000},1,0,0:0:0:0:"))}}

            """.ReplaceLineEndings("\r\n"));
        for (int i = 0; i < Lanes.Length; i++) SoundFiles.Write(SampleOf(Lanes[i].Lane), SoundFiles.Wav, SoundFiles.Hit(0.3 + 0.1 * i, 48000, 100 * Math.Pow(4, i)));
    }

    public void Dispose() { _plugins.Dispose(); Directory.Delete(_root, recursive: true); }

    private ProjectSession Open()
    {
        var silence = new AudioBuffer(8000, [new float[8000 * 16], new float[8000 * 16]]);
        var grid = new BeatGrid(Enumerable.Range(0, 33).Select(i => i * 0.5).ToList(), 4, [new TempoSegment(0, 32, 0.5, true, 0)], 16);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            TranscribedHits = [], Timings = [],
        };
        var refine = new RefineFile { InstrumentLanes = [.. Lanes.Select(l => new InstrumentEntry { Id = l.Lane, Type = l.Lane })], PlacedOnly = true, AudioHash = "test" };
        foreach (var (lane, _) in Lanes) refine.LaneSamples[lane] = [SampleOf(lane)];
        string folder = Path.Combine(_root, "project");
        Directory.CreateDirectory(folder);
        var p = ProjectSession.FromResult(Path.Combine(_root, "song.wav"), folder, result, refine, new StemCache(Path.Combine(_root, "stems")));
        for (int i = 0; i < Lanes.Length; i++)
        {
            p.AddHits(Lanes[i].Lane, [1 + i, 4 + i, 7]);                                    // all together at 7 s
            ClipEndpoints.Save(p, Lanes[i].Lane, new SampleTrim(0, 0, Lanes[i].Gain));
        }
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { MapsetFolder = Mapset, Difficulties = [Difficulty] });
        return p;
    }

    private static string Bounces(ProjectSession p) => Path.Combine(OsuEndpoints.WorkFolder(p), SampleBouncer.Folder);
    private static List<string> Lies(ProjectSession p) => [.. Directory.EnumerateFiles(Bounces(p), "*", SearchOption.AllDirectories).Select(f => $"{Path.GetRelativePath(Bounces(p), f)} {File.GetLastWriteTimeUtc(f).Ticks}").Order(StringComparer.Ordinal)];

    /// <summary>The files a dry run would write, by name.</summary>
    private Dictionary<string, byte[]> Files(ProjectSession p) => OsuEndpoints.DryRun(p, _plugins).Plan.Files.Where(f => f.Source is not null).ToDictionary(f => f.Name, f => File.ReadAllBytes(f.Source!));

    /// <summary>The project as 0.2.2 left it: the same sounds under the same names, as float WAVs with all they had.</summary>
    private void AsBefore(ProjectSession p)
    {
        foreach (var layer in OsuEndpoints.Layers(p, OsuEndpoints.SettingsOf(p), render: false))
        {
            var (lane, gain) = Lanes.First(l => Path.GetFileName(layer.SamplePath).StartsWith(l.Lane, StringComparison.Ordinal));
            AudioFile.WriteWav(layer.SamplePath, SampleBouncer.Trim(AudioFile.Read(SampleOf(lane)), new SampleTrim(0, 0, gain)));
        }
        foreach (string packed in Directory.GetFiles(Bounces(p), "*.flac")) File.Delete(packed);
    }

    /// <summary>The same files, and in the sounds no sample further off than one step of 16 bits.</summary>
    private void Same(Dictionary<string, byte[]> expected, Dictionary<string, byte[]> actual)
    {
        Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        foreach (var (name, bytes) in expected)
        {
            if (!name.EndsWith(".wav", StringComparison.Ordinal)) { Assert.Equal(bytes, actual[name]); continue; }
            AudioBuffer Read(byte[] file) { string path = Path.Combine(_root, "read.wav"); File.WriteAllBytes(path, file); return AudioFile.Read(path); }
            Assert.True(PackedSound.Same(Read(bytes), Read(actual[name]), 1.01f / 32768), name);
        }
    }

    [Fact]
    public void The_mapset_gets_the_same_from_packed_sounds_as_from_the_WAVs_of_an_earlier_version()
    {
        var p = Open();
        var packed = Files(p);
        Assert.Equal(3, Directory.GetFiles(Bounces(p)).Length);
        Assert.All(Directory.GetFiles(Bounces(p)), f => Assert.EndsWith(".wav.flac", f));
        Assert.True(packed.Count(f => f.Key.EndsWith(".wav", StringComparison.Ordinal)) >= 3);

        // What an earlier version rendered is used as it is: nothing is made again.
        AsBefore(p);
        var before = Lies(p);
        Assert.All(before, f => Assert.Contains(".wav ", f));
        Same(Files(p), packed);
        Assert.Equal(before, Lies(p));
    }

    /// <summary>Packs up to so many. Other tests' dry runs come first here, as the app's own do: it goes on after them.</summary>
    private static (bool Through, int Count, long Saved) Pack(ProjectSession p, int most)
    {
        int count = 0; long saved = 0;
        while (true)
        {
            int asked = count;
            var (through, more, bytes) = SoundPacker.Pack(p, () => asked++ < most, default);
            (count, saved) = (count + more, saved + bytes);
            if (through || count >= most) return (through, count, saved);
            Thread.Sleep(5);
        }
    }

    [Fact]
    public void Old_sounds_are_packed_when_nothing_else_goes_on()
    {
        var p = Open();
        Files(p);
        AsBefore(p);
        var expected = Files(p);
        string note = Path.Combine(Bounces(p), "notes", "Synth-n60.wav"), broken = Path.Combine(Bounces(p), "broken.wav");
        Directory.CreateDirectory(Path.GetDirectoryName(note)!);
        AudioFile.WriteWav(note, SoundFiles.Hit());

        // Something plays, a dry run goes on, the app closes: nothing happens.
        var before = Lies(p);
        Assert.Equal((false, 0, 0L), SoundPacker.Pack(p, () => false, default));
        using (var held = new ManualResetEventSlim())
        using (var over = new ManualResetEventSlim())
        {
            var export = new Thread(() => { lock (OsuEndpoints.Rendered) { held.Set(); over.Wait(); } });
            export.Start();
            held.Wait();
            Assert.Equal((false, 0, 0L), SoundPacker.Pack(p, () => true, default));
            over.Set();
            export.Join();
        }
        Assert.Equal((false, 0, 0L), SoundPacker.Pack(p, () => true, new CancellationToken(true)));
        Assert.Equal(before, Lies(p));

        // It stops between two sounds, and goes on the next time.
        Assert.Equal((false, 1), Pack(p, 1) is var first ? (first.Through, first.Count) : default);
        File.WriteAllText(broken, "no sound");
        var (through, count, saved) = Pack(p, 100);
        Assert.Equal((true, 2), (through, count));
        Assert.True(saved > 0);
        Assert.Equal([broken], Directory.GetFiles(Bounces(p), "*.wav"));
        Assert.Equal([note], Directory.GetFiles(Path.GetDirectoryName(note)!));       // the sounds made from it are named by its size and time
        var after = Lies(p);
        Same(expected, Files(p));
        Assert.Equal(after, Lies(p));                                                 // all of them are found
        Assert.Equal((true, 0, 0L), Pack(p, 100));
    }

    [Fact]
    public void Damaged_sounds_are_rendered_again()
    {
        var p = Open();
        var expected = Files(p);
        string[] sounds = [.. Directory.GetFiles(Bounces(p)).Order()];
        byte[] first = File.ReadAllBytes(sounds[0]), last = File.ReadAllBytes(sounds[2]);
        File.WriteAllBytes(sounds[0], first[..(first.Length / 2)]);
        File.WriteAllBytes(sounds[2], new byte[last.Length]);
        Same(expected, Files(p));
        Assert.Equal(first, File.ReadAllBytes(sounds[0]));
        Assert.Equal(last, File.ReadAllBytes(sounds[2]));

        // A sample of the user's that is damaged is his: it is said, and nothing goes.
        Lanes.ToList().ForEach(l => ClipEndpoints.Save(p, l.Lane, new SampleTrim()));
        File.WriteAllBytes(SampleOf("kick"), [.. File.ReadAllBytes(SampleOf("kick"))[..20], 1, 2, 3, 4, 5]);
        Assert.Equal("kick.wav can't be read.", Assert.Throws<InvalidDataException>(() => Files(p)).Message);
        Assert.True(File.Exists(SampleOf("kick")));
    }

    [Fact]
    public void A_sound_made_from_a_rendered_note_has_one_name_whenever_it_is_asked_for()
    {
        string cache = Path.Combine(_root, "cache"), note = Path.Combine(cache, "notes", "Synth-n60.wav");
        string Name() => SampleBouncer.PathFor(note, 0.5, 0, cache);
        string before = Name();
        SampleBouncer.Save(note, SoundFiles.Hit());
        Assert.Equal(before, Name());
        Assert.Equal(before, SampleBouncer.Bounce(note, 0.5, 0, cache));
        // A note of an earlier version counts by its file, so the sounds that version made from it are found.
        File.Delete(PackedSound.FileOf(note)!);
        AudioFile.WriteWav(note, SoundFiles.Hit());
        Assert.NotEqual(before, Name());
    }
}
