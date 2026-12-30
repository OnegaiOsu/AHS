using HSAssist.Core.Audio;

namespace HSAssist.Tests.Audio;

/// <summary>Rendered sounds are kept as FLAC and come back as they were, to 24 bits.</summary>
public sealed class PackedSoundTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-packed-" + Guid.NewGuid().ToString("N"));
    public PackedSoundTests() => Directory.CreateDirectory(_folder);
    public void Dispose() => Directory.Delete(_folder, recursive: true);
    private string At(string name) => Path.Combine(_folder, name);
    private string Sound => At("a.wav");
    private string Packed => At("a.wav.flac");

    private static AudioBuffer Louder(AudioBuffer audio, double peak)
    {
        double now = audio.Channels.Max(c => c.Max(Math.Abs));
        return new(audio.SampleRate, [.. audio.Channels.Select(c => c.Select(x => (float)(x * peak / now)).ToArray())]);
    }

    private static double Off(AudioBuffer a, AudioBuffer b)
    {
        Assert.Equal((a.SampleRate, a.ChannelCount, a.Length), (b.SampleRate, b.ChannelCount, b.Length));
        return a.Channels.Zip(b.Channels).Max(c => c.First.Zip(c.Second).Max(x => Math.Abs((double)x.First - x.Second)));
    }

    /// <summary>What another program sees, which knows nothing of the level inside.</summary>
    private float PeakInTheFile() => LibSndFile.Read(Packed).Channels.Max(c => c.Max(Math.Abs));

    [Theory]
    [InlineData(1, 44100, 0.25)]
    [InlineData(2, 48000, 1)]
    [InlineData(2, 96000, 0.1)]
    [InlineData(6, 22050, 0.01)]
    public void A_sound_comes_back_as_it_was(int channels, int rate, double seconds)
    {
        var hit = SoundFiles.Hit(seconds, rate);
        var sound = new AudioBuffer(rate, [.. Enumerable.Range(0, channels).Select(c => hit.Channels[c % 2])]);
        Assert.True(PackedSound.Write(Sound, sound));
        Assert.False(File.Exists(Sound));
        Assert.True(PackedSound.Exists(Sound));
        Assert.Equal(Packed, PackedSound.FileOf(Sound));
        Assert.Equal(Sound, PackedSound.NameOf(Packed));
        var back = AudioFile.Read(Sound);
        Assert.True(Off(sound, back) <= Math.Pow(2, -24));
        var header = SoundHeader.Of(Sound)!;
        Assert.Equal((back.DurationSeconds, rate, channels), (header.Seconds, header.Rate, header.Channels));
        // What was packed once stays as it is, however often it is packed.
        byte[] first = File.ReadAllBytes(Packed);
        Assert.True(PackedSound.Write(Sound, back));
        Assert.Equal(first, File.ReadAllBytes(Packed));
    }

    [Fact]
    public void It_takes_less_than_half_the_space_of_a_WAV()
    {
        var sound = SoundFiles.Hit(2, 48000);
        PackedSound.Write(Sound, sound);
        AudioFile.WriteWav(At("b.wav"), sound);
        Assert.InRange(new FileInfo(Packed).Length, 1, new FileInfo(At("b.wav")).Length / 2);
    }

    [Theory]
    [InlineData(0.5, 1)]
    [InlineData(0.999999, 1)]
    [InlineData(1, 2)]
    [InlineData(1.7, 2)]
    [InlineData(2.29, 4)]           // +7.2 dBFS, the loudest measured
    [InlineData(40, 64)]
    public void A_sound_over_full_scale_keeps_its_level(double peak, int gain)
    {
        var sound = Louder(SoundFiles.Hit(), peak);
        Assert.True(PackedSound.Write(Sound, sound));
        Assert.Equal(peak / gain, PeakInTheFile(), 1e-6);
        // The level is in the file: it goes wherever the file goes.
        File.Move(Packed, At("elsewhere.wav.flac"));
        Assert.True(Off(sound, AudioFile.Read(At("elsewhere.wav"))) <= gain * Math.Pow(2, -24));
    }

    [Fact]
    public void What_FLAC_cannot_hold_is_not_packed()
    {
        var hit = SoundFiles.Hit(0.01);
        AudioBuffer With(float x) { var copy = new AudioBuffer(44100, [[.. hit.Channels[0]], [.. hit.Channels[1]]]); copy.Channels[1][7] = x; return copy; }
        foreach (var no in new[]
        {
            With(float.NaN), With(float.PositiveInfinity), With(float.NegativeInfinity), new AudioBuffer(44100, [[], []]),
            new AudioBuffer(500, hit.Channels), new AudioBuffer(96001, hit.Channels), new AudioBuffer(384000, hit.Channels), new AudioBuffer(44100, [.. Enumerable.Repeat(hit.Channels[0], 9)]),
        })
        {
            Assert.False(PackedSound.Write(Sound, no));
            Assert.Empty(Directory.GetFiles(_folder));
        }
        // One sample is a sound, silence too.
        Assert.True(PackedSound.Write(Sound, new AudioBuffer(44100, [[0.5f]])));
        Assert.Equal([0.5f], AudioFile.Read(Sound).Channels[0]);
        Assert.True(PackedSound.Write(Sound, AudioBuffer.Silence(48000, 2, 480000)));
        Assert.Equal(480000, AudioFile.Read(Sound).Length);
    }

    [Fact]
    public void A_damaged_one_says_so_and_never_plays_as_something_else()
    {
        var sound = SoundFiles.Hit(0.5);
        PackedSound.Write(Sound, sound);
        byte[] whole = File.ReadAllBytes(Packed);
        void Damaged(byte[] bytes)
        {
            File.WriteAllBytes(Packed, bytes);
            var e = Assert.Throws<InvalidDataException>(() => AudioFile.Read(Sound));
            Assert.Equal(("a.wav can't be read.", Sound), (e.Message, AudioFile.Unreadable(e)));
        }
        foreach (double part in new[] { 0, 0.001, 0.1, 0.5, 0.9, 0.999 }) Damaged(whole[..(int)(whole.Length * part)]);
        Damaged(whole[..^1]);
        Damaged(new byte[whole.Length]);                                    // written while the computer went off
        Damaged([.. whole[..(whole.Length / 2)], .. new byte[whole.Length - whole.Length / 2]]);
        // One wrong byte anywhere in the sound.
        var random = new Random(1);
        for (int i = 0; i < 50; i++)
        {
            var one = (byte[])whole.Clone();
            one[random.Next(whole.Length / 4, whole.Length)] ^= (byte)(1 << random.Next(8));
            Damaged(one);
        }
        File.WriteAllBytes(Packed, whole);
        Assert.True(Off(sound, AudioFile.Read(Sound)) <= Math.Pow(2, -24));
    }

    [Fact]
    public void A_FLAC_that_is_not_one_of_these_is_not_taken_for_one()
    {
        PackedSound.Write(Sound, SoundFiles.Hit());
        byte[] whole = File.ReadAllBytes(Packed);
        int at = System.Text.Encoding.ASCII.GetString(whole).IndexOf("AHS sound", StringComparison.Ordinal);
        Assert.True(at > 0);
        whole[at] = (byte)'O';
        File.WriteAllBytes(Packed, whole);
        Assert.Throws<InvalidDataException>(() => AudioFile.Read(Sound));
    }

    [Fact]
    public void The_folder_may_have_a_long_path()
    {
        string folder = Path.Combine([_folder, .. Enumerable.Repeat(new string('n', 60), 5)]), sound = Path.Combine(folder, "a.wav");
        Assert.True(PackedSound.Write(sound, SoundFiles.Hit()));
        Assert.Equal(SoundFiles.Hit().Length, AudioFile.Read(sound).Length);
        Assert.Equal(44100, SoundHeader.Of(sound)!.Rate);
        string some = new('a', 250);
        Assert.Equal([@"\\?\C:\" + some, @"\\?\UNC\pc\" + some, @"\\?\C:\" + some, @"C:\a"], new[] { @"C:\" + some, @"\\pc\" + some, @"\\?\C:\" + some, @"C:\a" }.Select(LibSndFile.Whole));
    }

    [Fact]
    public void A_missing_one_is_missing()
    {
        Assert.False(PackedSound.Exists(Sound));
        Assert.Null(PackedSound.FileOf(Sound));
        Assert.Null(SoundHeader.Of(Sound));
        Assert.Equal(Sound, Assert.Throws<FileNotFoundException>(() => AudioFile.Read(Sound)).FileName);
    }

    [Fact]
    public void A_WAV_from_an_earlier_version_is_packed_and_goes_once_that_was_checked()
    {
        var sound = Louder(SoundFiles.Hit(0.5, 48000), 1.5);
        AudioFile.WriteWav(Sound, sound);
        Assert.Equal(Sound, PackedSound.FileOf(Sound));
        Assert.True(PackedSound.Pack(Sound));
        Assert.Equal([Packed], Directory.GetFiles(_folder));
        Assert.True(Off(sound, AudioFile.Read(Sound)) <= Math.Pow(2, -23));

        // One that can't be packed, or is no sound, stays.
        sound.Channels[0][3] = float.NaN;
        AudioFile.WriteWav(At("b.wav"), sound);
        File.WriteAllText(At("c.wav"), "no sound");
        Assert.False(PackedSound.Pack(At("b.wav")));
        Assert.False(PackedSound.Pack(At("c.wav")));
        Assert.Equal([Packed, At("b.wav"), At("c.wav")], Directory.GetFiles(_folder).Order());
    }

    [Fact]
    public void Two_sounds_are_compared_without_reading_on_after_a_difference()
    {
        var sound = SoundFiles.Hit(1);
        PackedSound.Write(Sound, sound);
        Assert.True(PackedSound.Same(Sound, sound, 1e-6f));
        var other = Louder(sound, 0.5);
        Assert.False(PackedSound.Same(Sound, other, 1e-6f));
        Assert.False(PackedSound.Same(Sound, new AudioBuffer(48000, sound.Channels), 1));
        Assert.False(PackedSound.Same(Sound, new AudioBuffer(44100, [sound.Channels[0]]), 1));
        // The end is damaged: a sound that begins differently is another one all the same.
        byte[] whole = File.ReadAllBytes(Packed);
        File.WriteAllBytes(Packed, whole[..(whole.Length / 2)]);
        Assert.False(PackedSound.Same(Sound, other, 1e-6f));
        Assert.Throws<InvalidDataException>(() => PackedSound.Same(Sound, sound, 1e-6f));
    }
}
