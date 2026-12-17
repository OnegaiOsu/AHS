using HSAssist.Core.Audio;

namespace HSAssist.Tests.Dsp;

public sealed class PeakPyramidTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-peaks-" + Guid.NewGuid().ToString("N"));

    public PeakPyramidTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static AudioBuffer Tone(int seconds = 20, int rate = 8000)
    {
        var left = new float[rate * seconds];
        var right = new float[rate * seconds];
        for (int i = 0; i < left.Length; i++) { left[i] = 0.5f * MathF.Sin(i * 0.05f); right[i] = left[i]; }
        left[rate] = right[rate] = 0.9f;        // one loud sample
        return new AudioBuffer(rate, [left, right]);
    }

    [Fact]
    public void Levels_halve_up_to_the_top_and_keep_the_peak()
    {
        var p = PeakPyramid.Build(Tone());
        Assert.Equal(0.9f, p.Peak, 3);
        for (int i = 1; i < p.Levels.Count; i++)
            Assert.Equal((p.Levels[i - 1].Min.Length + 1) / 2, p.Levels[i].Min.Length);
        Assert.True(p.Levels[^1].Min.Length <= PeakPyramid.TopBins);
        Assert.Equal(0.9f, p.Levels[^1].Max.Max(), 3);        // the top level still holds the loudest sample
    }

    [Fact]
    public void A_saved_file_loads_back_with_the_same_peaks_and_a_changed_stamp_is_visible()
    {
        var built = PeakPyramid.Build(Tone(), null, stamp: 42);
        string path = Path.Combine(_folder, "peaks", "a.hspk");
        built.Save(path);
        var loaded = PeakPyramid.TryLoad(path)!;
        Assert.Equal(42, loaded.Stamp);
        Assert.Equal(built.Levels.Count, loaded.Levels.Count);
        Assert.Equal(built.Levels[0].Max[100], loaded.Levels[0].Max[100], 3);
        Assert.False(File.Exists(path + ".tmp"));
        Assert.True(new FileInfo(path).Length < Tone().Length * 8 / 20);      // a small fraction of the audio
    }

    [Fact]
    public void A_damaged_or_missing_file_is_none()
    {
        Assert.Null(PeakPyramid.TryLoad(Path.Combine(_folder, "missing.hspk")));
        string bad = Path.Combine(_folder, "bad.hspk");
        File.WriteAllBytes(bad, [1, 2, 3, 4, 5]);
        Assert.Null(PeakPyramid.TryLoad(bad));
    }

    [Fact]
    public void Taking_a_stem_off_the_song_leaves_what_is_left()
    {
        var song = Tone();
        var p = PeakPyramid.Build(song, song);
        Assert.Equal(0f, p.Peak, 4);
    }

    [Fact]
    public void Reading_a_file_gives_the_same_peaks_as_the_buffer()
    {
        var audio = Tone();
        string wav = Path.Combine(_folder, "t.wav");
        AudioFile.WriteWav(wav, audio);
        var fromBuffer = PeakPyramid.Build(audio);
        var fromFile = PeakPyramid.BuildFromFile(wav, 1);
        Assert.Equal(fromBuffer.Levels[0].Min.Length, fromFile.Levels[0].Min.Length);
        Assert.Equal(fromBuffer.Peak, fromFile.Peak, 3);
        Assert.Equal(fromBuffer.Levels[0].Max[50], fromFile.Levels[0].Max[50], 3);
    }
}
