using AHS.Core.Audio;
using AHS.Osu;
using AHS.Server.Playback;
using Mapping_Tools.Core.HitsoundStuff;

namespace AHS.Tests.Osu;

/// <summary>Loud sounds stay under full scale in the file that is written: after its rate and channels changed, and once an OGG or MP3 is decoded.</summary>
public sealed class HeadroomTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ahs-headroom-").FullName;
    private static readonly double Ceiling = Math.Pow(10, -0.3 / 20);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Sound(string name, AudioBuffer sound)
    {
        string path = Path.Combine(_root, name);
        AudioFile.WriteWav(path, sound);
        return path;
    }

    /// <summary>Hard-clipped noise that dies away: as loud as a sample gets, and what a filter or an encoder makes peaks of.</summary>
    private static AudioBuffer Loud(int seed, double peak = 1, int rate = 44100, double seconds = 0.4)
    {
        var random = new Random(seed);
        float[] Side() => [.. Enumerable.Range(0, (int)(rate * seconds)).Select(i => (float)(peak * Math.Clamp((random.NextDouble() * 2 - 1) * 4 * Math.Exp(-5.0 * i / rate), -1, 1)))];
        return new AudioBuffer(rate, [Side(), Side()]);
    }

    private (AudioBuffer Sound, string File, List<string> Warnings, double LimitedDb) Write(SampleFormat format, params (string Path, double Volume)[] sources)
    {
        var (warnings, limited) = (new List<string>(), new List<LimitedFile>());
        string folder = Directory.CreateDirectory(Path.Combine(_root, "out-" + Path.GetRandomFileName())).FullName;
        var schema = new Dictionary<string, List<SampleGeneratingArgs>> { ["soft-hitnormal"] = [.. sources.Select(s => new SampleGeneratingArgs(s.Path) { Volume = s.Volume })] };
        string file = Path.Combine(folder, Assert.Single(SampleWriter.WriteSchema(schema, folder, new SampleGeneratingArgsComparer(), warnings, format: format, limited: limited)));
        return (AudioFile.Read(file), file, warnings, limited.SingleOrDefault()?.Db ?? 0);
    }

    private static double Peak(AudioBuffer sound) => sound.Channels.Max(c => c.Max(x => (double)Math.Abs(x)));

    [Theory]
    [InlineData(22050, false)]
    [InlineData(48000, false)]
    [InlineData(32000, true)]
    public void A_WAV_at_another_rate_stays_under_the_ceiling(int rate, bool mono)
    {
        var (sound, _, warnings, limitedDb) = Write(new SampleFormat("wav", rate, mono), (Sound("a.wav", Loud(1)), 1), (Sound("b.wav", Loud(2)), 1));
        Assert.Equal((rate, mono ? 1 : 2), (sound.SampleRate, sound.ChannelCount));
        Assert.InRange(Peak(sound), 0.5, Ceiling + 1e-4);
        Assert.Empty(warnings);
        Assert.True(limitedDb > 0);
        // Alone in its file too.
        (sound, _, warnings, _) = Write(new SampleFormat("wav", rate, mono), (Sound("a.wav", Loud(1)), 1));
        Assert.InRange(Peak(sound), 0.4, 1);
        Assert.Empty(warnings);
    }

    [Fact]
    public void What_mono_leaves_out_does_not_turn_the_rest_down()
    {
        // The sides are loud and cancel out: only the quiet middle is in the file.
        int n = 22050;
        float Middle(int i) => (float)(0.2 * Math.Sin(i * 0.05));
        float Side(int i) => (float)(0.75 * Math.Sin(i * 0.31));
        string path = Sound("wide.wav", new AudioBuffer(44100, [[.. Enumerable.Range(0, n).Select(i => Middle(i) + Side(i))], [.. Enumerable.Range(0, n).Select(i => Middle(i) - Side(i))]]));
        var (sound, _, _, limitedDb) = Write(new SampleFormat("wav", 0, Mono: true), (path, 1.5));
        Assert.Equal(0, limitedDb);
        Assert.All(Enumerable.Range(0, n), i => Assert.Equal(1.5f * Middle(i), sound.Channels[0][i], 1e-3f));
    }

    /// <summary>A low tone as loud as it can be, flat at the top.</summary>
    private static AudioBuffer Kick(double hz, int rate) =>
        new(rate, [.. Enumerable.Range(0, 2).Select(_ => Enumerable.Range(0, rate / 2).Select(i => (float)Math.Clamp(3 * Math.Sin(2 * Math.PI * hz * i / rate) * Math.Exp(-6.0 * i / rate), -1, 1)).ToArray())]);

    [Theory]
    [InlineData(0, 44100, false, 0.4)]
    [InlineData(0, 44100, false, 0.6)]
    [InlineData(32000, 44100, true, 0.4)]
    [InlineData(0, 384000, false, 0.4)]
    public void An_OGG_is_not_over_full_scale_once_it_is_decoded(int rate, int own, bool mono, double quality)
    {
        // What an encoder makes of a sound goes over its peaks: a loud hit, with a low tone as in a kick.
        var format = new SampleFormat("ogg", rate, mono, quality);
        string a = Sound("a.wav", Kick(60, own)), b = Sound("b.wav", Kick(90, own));
        foreach (var sources in new[] { new[] { (a, 1.0) }, [(a, 1.0), (b, 1.0)] })
        {
            var (_, file, warnings, _) = Write(format, sources);
            // The app's own reading cuts what goes over; osu! need not.
            using var decoder = new NVorbis.VorbisReader(file) { ClipSamples = false };
            var samples = new float[decoder.TotalSamples * decoder.Channels];
            Assert.True(decoder.ReadSamples(samples, 0, samples.Length) > 0);
            Assert.InRange(samples.Max(Math.Abs), 0.7, 1);
            Assert.Empty(warnings);
        }
    }

    [Theory]
    [InlineData("wav")]
    [InlineData("ogg")]
    public void Quiet_sounds_are_written_as_loud_as_they_are(string kind)
    {
        string a = Sound("a.wav", Loud(1, 0.2)), b = Sound("b.wav", Loud(2, 0.2));
        var (sound, _, _, limitedDb) = Write(new SampleFormat(kind, 48000), (a, 1), (b, 0.9));
        var (first, second) = (AudioFile.Read(a), AudioFile.Read(b));
        var sum = Resampler.Resample(new AudioBuffer(44100, [.. first.Channels.Zip(second.Channels, (x, y) => x.Zip(y, (p, q) => p + q * 0.9f).ToArray())]), 48000);
        Assert.Equal(0, limitedDb);
        string plain = Path.Combine(_root, "plain." + kind);
        if (kind == "ogg") OggWriter.Write(plain, sum); else SampleWriter.WritePcm16(plain, sum);
        var expected = AudioFile.Read(plain);
        for (int c = 0; c < 2; c++) Assert.Equal(expected.Channels[c], sound.Channels[c]);
    }

    [Fact]
    public void The_room_an_OGG_needs_is_not_told_as_limited()
    {
        // Under full scale alone, and at the ceiling of a WAV with two: nothing was too loud.
        string tone = Sound("tone.wav", new AudioBuffer(44100, [[.. Enumerable.Range(0, 22050).Select(i => (float)(Ceiling * 0.999 * Math.Sin(i * 0.05)))]]));
        Assert.Equal(0, Write(new SampleFormat("ogg"), (tone, 1)).LimitedDb);
        Assert.Equal(0, Write(new SampleFormat("ogg"), (tone, 0.4), (Sound("again.wav", AudioFile.Read(tone)), 0.6)).LimitedDb);
        // Too loud by 3 dB, it is told as in a WAV.
        double wav = Write(new SampleFormat("wav"), (tone, 1.4125)).LimitedDb, ogg = Write(new SampleFormat("ogg"), (tone, 1.4125)).LimitedDb;
        Assert.InRange(wav, 2.8, 3.1);
        Assert.Equal(wav, ogg, 2);
    }

    [Fact]
    public void A_file_that_goes_in_as_it_is_stays_as_it_is()
    {
        string wav = SoundFiles.Write(Path.Combine(_root, "loud.wav"), SoundFiles.Sixteen, Loud(1)), ogg = Path.Combine(_root, "loud.ogg");
        OggWriter.Write(ogg, Loud(1));
        foreach (string path in new[] { wav, ogg })
            Assert.Equal(File.ReadAllBytes(path), File.ReadAllBytes(Write(SampleFormat.Default, (path, 1)).File));
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(96000)]
    public void An_MP3_is_not_cut_off_at_full_scale(int rate)
    {
        string mp3 = Path.Combine(_root, "song.mp3");
        double db = SongExport.WriteMp3(mp3, wav => AudioFile.WriteWav(wav, Kick(60, rate)), CancellationToken.None);
        Assert.True(db > 0);
        Assert.InRange(Peak(AudioFile.Read(mp3)), 0.7, 0.95);
        // A quiet one is not turned down.
        Assert.Equal(0, SongExport.WriteMp3(mp3, wav => AudioFile.WriteWav(wav, Loud(3, 0.5, rate)), CancellationToken.None));
    }
}
