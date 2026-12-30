using HSAssist.Core.Audio;
using HSAssist.Core.Sounds;

namespace HSAssist.Tests.Audio;

/// <summary>Samples of every kind are known by what is in them, and read.</summary>
public sealed class SoundFilesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-kinds-" + Guid.NewGuid().ToString("N"));
    public SoundFilesTests() => Directory.CreateDirectory(_folder);
    public void Dispose() => Directory.Delete(_folder, recursive: true);
    private string At(string name) => Path.Combine(_folder, name);

    [Theory]
    [InlineData(SoundFiles.Wav, SoundKind.Wav)]
    [InlineData(SoundFiles.LongForm, SoundKind.OtherWav)]
    [InlineData(SoundFiles.MuLaw, SoundKind.OtherWav)]
    [InlineData(SoundFiles.OggInWav, SoundKind.Ogg)]
    [InlineData(SoundFiles.Mp3InWav, SoundKind.Mp3)]
    [InlineData(SoundFiles.Ogg, SoundKind.Ogg)]
    [InlineData(SoundFiles.Mp3, SoundKind.Mp3)]
    [InlineData(SoundFiles.Flac, SoundKind.Flac)]
    public void Every_kind_says_what_it_is_and_is_read(string kind, SoundKind expected)
    {
        var sound = SoundFiles.Hit(0.5, 48000);
        // Under every name a sample may have: some packs have an MP3 called .wav.
        foreach (string extension in SampleFiles.Extensions)
        {
            string file = SoundFiles.Write(At("a" + extension), kind, sound);
            var header = SoundHeader.Of(file)!;
            Assert.Equal((expected, 48000, 2), (header.Kind, header.Rate, header.Channels));
            var read = AudioFile.Read(file);
            Assert.Equal((48000, 2), (read.SampleRate, read.ChannelCount));
            Assert.Equal(read.DurationSeconds, header.Seconds, expected == SoundKind.Mp3 ? 0.06 : 0.0001);
            if (expected == SoundKind.Mp3)
            {
                // The encoder puts silence around it, so it is only as long and as loud.
                Assert.InRange(read.DurationSeconds, 0.49, 0.6);
                Assert.Equal(0.6, read.Channels[0].Max(), 0.05);
                Assert.Equal(0.3, read.Channels[1].Max(), 0.05);
                continue;
            }
            Assert.Equal(sound.Length, read.Length);
            double off = kind is SoundFiles.Ogg or SoundFiles.OggInWav or SoundFiles.MuLaw ? 0.03 : 0.00001;
            for (int c = 0; c < 2; c++)
                for (int i = 0; i < sound.Length; i++)
                    Assert.True(Math.Abs(sound.Channels[c][i] - read.Channels[c][i]) <= off, $"{file}: {i} on {c} is {read.Channels[c][i]}, not {sound.Channels[c][i]}");
        }
    }

    [Theory]
    [InlineData("a.wav")]
    [InlineData("a.ogg")]
    [InlineData("a.mp3")]
    [InlineData("a.flac")]
    public void What_is_no_sound_says_so(string name)
    {
        File.WriteAllText(At(name), "This is a text file that somebody has given the wrong name, long enough for any header.");
        Assert.Null(SoundHeader.Of(At(name)));
        Assert.False(SampleFiles.Readable(At(name)));
        Assert.Contains(name, Assert.Throws<InvalidDataException>(() => AudioFile.Read(At(name))).Message);
        File.WriteAllBytes(At(name), []);
        Assert.False(SampleFiles.Readable(At(name)));
        Assert.Throws<InvalidDataException>(() => AudioFile.Read(At(name)));
    }

    [Theory]
    [InlineData(SoundFiles.Wav)]
    [InlineData(SoundFiles.LongForm)]
    [InlineData(SoundFiles.OggInWav)]
    [InlineData(SoundFiles.Ogg)]
    [InlineData(SoundFiles.Mp3)]
    [InlineData(SoundFiles.Flac)]
    public void A_file_that_was_cut_off_is_read_as_far_as_it_goes_or_says_so(string kind)
    {
        byte[] whole = File.ReadAllBytes(SoundFiles.Write(At("whole.wav"), kind));
        for (int part = 1; part < 16; part++)
        {
            File.WriteAllBytes(At("cut.wav"), whole[..(whole.Length * part / 16)]);
            _ = SoundHeader.Of(At("cut.wav"));
            try { Assert.InRange(AudioFile.Read(At("cut.wav")).DurationSeconds, 0, 0.35); }
            catch (InvalidDataException) { }
        }
    }

    [Fact]
    public void A_file_that_is_gone_or_in_use_is_not_called_a_bad_sound()
    {
        Assert.Throws<FileNotFoundException>(() => AudioFile.Read(At("none.ogg")));
        Assert.False(SampleFiles.Readable(At("none.ogg")));
        string file = SoundFiles.Write(At("a.ogg"), SoundFiles.Ogg);
        using var held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => AudioFile.Read(file));
    }

    [Fact]
    public void Only_a_wav_goes_without_its_ending()
    {
        Assert.Equal("kick", SampleFiles.NameOf(@"C:\x\kick.wav"));
        Assert.Equal("kick 2.5", SampleFiles.NameOf(@"C:\x\kick 2.5.WAV"));
        Assert.Equal("kick.ogg", SampleFiles.NameOf(@"C:\x\kick.ogg"));
        Assert.Equal("kick", SampleFiles.NameOf(@"C:\x\kick.txt"));
        Assert.True(SampleFiles.Is("a.FLAC"));
        Assert.False(SampleFiles.Is("a.osu"));
    }

    /// <summary>The closest sounds: the same hit is as close whatever it was saved as, and a long one is left out.</summary>
    [Fact]
    public void Samples_of_every_kind_are_described_for_the_closest_sounds()
    {
        string[] files = [SoundFiles.Write(At("a.wav"), SoundFiles.Wav), SoundFiles.Write(At("b.ogg"), SoundFiles.Ogg), SoundFiles.Write(At("c.mp3"), SoundFiles.Mp3), SoundFiles.Write(At("d.flac"), SoundFiles.Flac),
                          SoundFiles.Write(At("e.wav"), SoundFiles.LongForm), SoundFiles.Write(At("long.ogg"), SoundFiles.Ogg, SoundFiles.Hit(1.5)), SoundFiles.Write(At("other.ogg"), SoundFiles.Ogg, SoundFiles.Hit(hz: 5000))];
        File.WriteAllText(At("no sound.ogg"), "text");
        string cache = At("shapes.json");
        List<SampleShape> Index() => SampleShapes.Index([.. files, At("no sound.ogg"), At("map.osu")], cachePath: cache);
        var found = Index();
        Assert.Equal(["a", "b", "c", "d", "e", "other"], found.Select(s => Path.GetFileNameWithoutExtension(s.Path)));
        Assert.Equal("other.ogg", Path.GetFileName(SampleShapes.Rank(found[0].Shape, found)[^1].Sample.Path));
        Assert.All(SampleShapes.Rank(found[0].Shape, found).Take(5), x => Assert.True(x.Distance < 0.1, $"{x.Sample.Path} is {x.Distance} away"));
        // One that could not be read before is looked at again, though nothing about the file has changed.
        var stamp = File.GetLastWriteTimeUtc(files[0]);
        string json = File.ReadAllText(cache);
        File.WriteAllText(cache, System.Text.RegularExpressions.Regex.Replace(json, @"""Seconds"":[0-9.]+,""Shape"":\[[^\]]*\]", @"""Seconds"":-1,""Shape"":null"));
        Assert.Equal(6, Index().Count);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(files[0]));
    }
}
