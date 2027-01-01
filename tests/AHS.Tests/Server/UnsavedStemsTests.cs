using AHS.Core.Audio;
using AHS.Core.Beats;
using AHS.Core.Drums;
using AHS.Core.Pipeline;
using AHS.Core.Separation;
using AHS.Server;

namespace AHS.Tests.Server;

/// <summary>A new song opens when its stems can't be saved, and is separated again the next time.</summary>
public sealed class UnsavedStemsTests : IDisposable
{
    private static readonly string[] Names = ["kick", "snare", "toms", "hh", "ride", "crash"];
    private readonly string _root = Directory.CreateTempSubdirectory("ahs-unsaved-").FullName;
    private int _separated;

    public UnsavedStemsTests() => SoundFiles.Write(Song, SoundFiles.Sixteen, Sine(0.5f));
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Song => Path.Combine(_root, "song.wav");

    private static AudioBuffer Sine(float peak)
    {
        var x = Enumerable.Range(0, 44100).Select(i => peak * (float)Math.Sin(i * 0.05)).ToArray();
        return new AudioBuffer(44100, [x, [.. x]]);
    }

    private StemCache Cache(Exception? fails = null, string at = "kit_hh") => new(Path.Combine(_root, "stems"))
    {
        Pack = (path, audio) => fails is not null && Path.GetFileName(path).StartsWith(at, StringComparison.Ordinal) ? throw fails : FlacWriter.Write(path, audio),
    };

    private ProjectSession Open(StemCache cache, bool kit = true) =>
        ProjectSession.Open(Song, Path.Combine(_root, "project"), kit, (mix, stems, separate, grid) =>
        {
            Assert.True(separate);
            if (stems is null) _separated++;
            return new DrumPipelineResult
            {
                Mix = mix, Beats = null, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = stems?.Drums ?? Sine(0.3f),
                Kit = stems?.Kit ?? new StemSet(kit ? Names.ToDictionary(n => n, _ => Sine(0.1f)) : []),
                Alignment = new GridAlignment(stems?.Grid ?? grid ?? new BeatGrid([0, 0.5, 1], 4, [new TempoSegment(0, 2, 0.5, true, 0)], 1), 0, 0, "test"),
                TranscribedHits = stems?.TranscribedHits ?? [], Timings = [],
            };
        }, new Progress<PipelineProgress>(), cache);

    public static TheoryData<Exception, string> Failures => new()
    {
        { new ArgumentException("Value does not fall within the expected range."), "Stems not saved. The song is separated again next time." },
        { new IOException("There is not enough space on the disk."), "Stems not saved (There is not enough space on the disk). The song is separated again next time." },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void A_song_opens_without_saved_stems_and_is_separated_again(Exception fails, string note)
    {
        var cache = Cache(fails);
        var p = Open(cache);
        Assert.Equal([note], p.OpenNotes);
        Assert.False(cache.Has(p.Hash));
        Assert.Null(p.StemFile("drums"));
        Assert.Empty(Directory.GetFiles(p.StemFolder, "*.flac"));

        // They are there until it is closed, also once memory was needed for something else.
        GC.Collect();
        Assert.True(p.HasDrums);
        Assert.Equal(0.3, p.Drums.Channels[0].Max(), 0.001);
        Assert.Equal(0.1, p.Kit["snare"].Channels[0].Max(), 0.001);
        Assert.Equal(0.2, p.SongAudio("nodrums").Make().Channels[0].Max(), 0.001);

        var again = Open(Cache());
        Assert.Equal(2, _separated);
        Assert.Empty(again.OpenNotes);
        Assert.NotNull(again.StemFile("kit_hh"));
        Open(Cache());
        Assert.Equal(2, _separated);
    }

    /// <summary>Playing writes the stems one by one: they don't count as saved for that.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Stems_that_were_only_played_are_not_saved_ones(bool drumsFromBefore)
    {
        if (drumsFromBefore) Assert.Empty(Open(Cache(), kit: false).OpenNotes);
        int before = _separated;
        Thread.Sleep(50);
        var p = Open(Cache(new IOException("full")));
        Assert.Single(p.OpenNotes);
        Assert.Equal(0.1, p.Kit["hh"].Channels[0].Max(), 0.001);
        foreach (string name in Names.Select(n => "kit_" + n).Prepend("drums")) Assert.NotNull(p.PlaybackAudio(name));
        Assert.Empty(Open(Cache()).OpenNotes);
        Assert.Equal(before + 2, _separated);
    }

    [Fact]
    public void A_drum_stem_without_a_kit_is_kept_too()
    {
        var p = Open(Cache(new IOException("full"), at: "drums"), kit: false);
        GC.Collect();
        Assert.True(p.HasDrums);
        Assert.Equal(0.3, p.Drums.Channels[0].Max(), 0.001);
    }
}
