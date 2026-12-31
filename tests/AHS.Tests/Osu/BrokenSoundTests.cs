using AHS.Core.Audio;
using AHS.Osu;
using AHS.Osu.Effects;
using Mapping_Tools.Core.HitsoundStuff;

namespace AHS.Tests.Osu;

/// <summary>A sound with something in it that is no number, in the files of the export: silence there, and the export says which file it is.</summary>
public sealed class BrokenSoundTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ahs-broken-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Sound(string name, float? with)
    {
        float[] x = [.. Enumerable.Range(0, 22050).Select(i => (float)(0.4 * Math.Sin(i * 0.03)))];
        if (with is { } broken) x[9000] = broken;
        string path = Path.Combine(_root, name);
        AudioFile.WriteWav(path, new AudioBuffer(44100, [x, (float[])x.Clone()]));
        return path;
    }

    [Theory]
    [InlineData("wav", 0, float.NaN), InlineData("wav", 48000, float.PositiveInfinity), InlineData("ogg", 0, float.NaN), InlineData("ogg", 32000, float.NegativeInfinity), InlineData("wav", 0, 1e20f)]
    public void The_rest_of_the_file_is_whole_and_it_is_named(string kind, int rate, float with)
    {
        string broken = Sound("bad snare.wav", with), whole = Sound("kick.wav", null);
        (AudioBuffer Sound, List<string> Warnings) Write(string first)
        {
            string folder = Directory.CreateDirectory(Path.Combine(_root, "out-" + Path.GetRandomFileName())).FullName;
            var warnings = new List<string>();
            var schema = new Dictionary<string, List<SampleGeneratingArgs>> { ["soft-hitclap"] = [new(first), new(whole) { Volume = 0.5 }] };
            string file = Assert.Single(SampleWriter.WriteSchema(schema, folder, new SampleGeneratingArgsComparer(), warnings, format: new SampleFormat(kind, rate)));
            return (AudioFile.Read(Path.Combine(folder, file)), warnings);
        }
        var (sound, warnings) = Write(broken);
        var (right, none) = Write(Sound("snare.wav", null));
        Assert.Empty(none);
        Assert.Equal("bad snare.wav is broken in places. Those are silent.", Assert.Single(warnings));
        Assert.All(sound.Channels, c => Assert.All(c, x => Assert.InRange(x, -0.9f, 0.9f)));
        // An encoder makes a little of the edges; otherwise it is as it would be.
        double at = 9000.0 * sound.SampleRate / 44100;
        for (int i = 0; i < sound.Length; i++)
            if (Math.Abs(i - at) > 5000) Assert.Equal(right.Channels[0][i], sound.Channels[0][i], kind == "wav" ? 1e-3f : 0.03f);
    }

    [Fact]
    public void An_encoder_never_gets_one()
    {
        float[] x = [.. Enumerable.Range(0, 22050).Select(i => i == 9000 ? float.NaN : (float)(0.4 * Math.Sin(i * 0.03)))];
        string ogg = Path.Combine(_root, "a.ogg"), wav = Path.Combine(_root, "a.wav");
        OggWriter.Write(ogg, new AudioBuffer(44100, [x]));
        SampleWriter.WritePcm16(wav, new AudioBuffer(44100, [x]));
        foreach (string file in new[] { ogg, wav }) Assert.True(AudioFile.Read(file).Channels[0][12000..].Max() > 0.35);
        Assert.Equal(0, AudioFile.Read(wav).Channels[0][9000]);
    }

    [Fact]
    public void A_built_in_device_that_gives_it_is_silenced_and_says_so()
    {
        float[] x = [.. Enumerable.Range(0, 4096).Select(i => i < 2048 ? 0 : 0.4f)];
        bool told = false;
        AudioBuffer Through(double db) => NativeDevices.Process(NativeDevices.UtilityPath, FormattableString.Invariant($"{{\"gainDb\":{db}}}"), new Dictionary<uint, double>(), [], new AudioBuffer(44100, [x, x]), broken: () => told = true);
        Assert.Equal(4f, Through(20).Channels[0][^1], 3);
        Assert.False(told);
        Assert.All(Through(200).Channels, c => Assert.All(c, v => Assert.Equal(0, v)));
        Assert.True(told);
    }
}
