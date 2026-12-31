using AHS.Core.Audio;

namespace AHS.Tests.Audio;

/// <summary>Where a project's song starts: where osu! starts it. Samples, and the songs of projects from before, start as they always did.</summary>
public sealed class SongStartTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ahs-start-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>An MP3 without a note of its encoder, as older ones are.</summary>
    internal static byte[] Bare(string at, int rate = 44100)
    {
        var random = new Random(1);
        var left = new float[rate * 2];
        for (int i = 0; i < left.Length; i++) left[i] = (float)(random.NextDouble() - 0.5) * (i / 5000 % 2 == 0 ? 0.6f : 0.1f);
        Mp3Writer.Write(at, new AudioBuffer(rate, [left, [.. left.Select(x => x / 2)]]), 192_000);
        var bytes = File.ReadAllBytes(at);
        File.Delete(at);
        // Windows puts a tag in front.
        return bytes[Enumerable.Range(0, bytes.Length).First(i => bytes[i] == 0xFF && bytes[i + 1] == 0xFB)..];
    }

    /// <summary>The same with a note in front, in a piece of its own.</summary>
    /// <param name="flags">What the note has before the name: 1 a count, 2 the size, 4 a table, 8 the quality.</param>
    internal static byte[] Noted(byte[] mp3, string name, int before, int after, string kind = "Info", int flags = 15)
    {
        int size = 144 * 192_000 / 44100;
        var note = new byte[size];
        mp3.AsSpan(0, 4).CopyTo(note);
        note[2] &= 0xFD;                                             // not a byte longer
        int at = 4 + 32;
        void Put(ReadOnlySpan<byte> bytes) { bytes.CopyTo(note.AsSpan(at)); at += bytes.Length; }
        void Number(int n) => Put([(byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n]);
        Put(System.Text.Encoding.ASCII.GetBytes(kind));
        int count = (int)Math.Round(mp3.Length / (192_000 / 8.0) * 44100 / 1152);
        if (kind == "VBRI")
        {
            Put([0, 1, (byte)(before >> 8), (byte)before, 0, 100]);
            Number(mp3.Length + size);
            Number(count + 1);
        }
        else
        {
            Number(flags);
            if ((flags & 1) != 0) Number(count);
            if ((flags & 2) != 0) Number(mp3.Length);
            if ((flags & 4) != 0) at += 100;
            if ((flags & 8) != 0) at += 4;
            Put(System.Text.Encoding.Latin1.GetBytes(name.PadRight(21, '\0')));
            Put([(byte)(before >> 4), (byte)(before << 4 | after >> 8), (byte)after]);
        }
        return [.. note, .. mp3];
    }

    private string File_(string name, byte[] bytes)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>How many samples later a song starts than another, by the sound in them.</summary>
    internal static int Later(AudioBuffer song, AudioBuffer than) =>
        Enumerable.Range(-6000, 12001).Single(by => Enumerable.Range(30000, 200).All(i => song.Channels[0][i + by] == than.Channels[0][i]));

    [Fact]
    public void Without_a_note_it_starts_529_samples_later_than_a_sample_does()
    {
        string file = File_("a.mp3", Bare(Path.Combine(_root, "x.mp3")));
        var (song, moved) = AudioFile.ReadSong(file);
        var sample = AudioFile.Read(file);
        Assert.True(moved);
        Assert.Equal((529, sample.Length + 529), (Later(song, sample), song.Length));
    }

    // What osu!'s own decoder does with each, measured. The bare file has nothing left out: every start is counted from there.
    [Theory]
    [InlineData("LAME3.100", 576, 1000, 1105)]
    [InlineData("LAME3.100", 0, 1000, 529)]
    [InlineData("LAME3.100", 0, 0, 0)]
    [InlineData("LAME3.100", 3567, 0, 4096)]
    [InlineData("Lavc60.31", 1105, 1000, 1634)]
    [InlineData("SIT4.50.0", 576, 1000, 1105)]
    [InlineData("", 0, 0, 0)]
    [InlineData("\0\0\0\0\0\0\0d", 512, 0, 0)]
    [InlineData("VBRI", 2428, 0, 1276)]
    public void It_goes_by_the_note_as_osu_does(string name, int before, int after, int leftOut)
    {
        var mp3 = Bare(Path.Combine(_root, "x.mp3"));
        var whole = AudioFile.ReadSong(File_("bare.mp3", mp3)).Audio;
        foreach (int flags in name == "VBRI" ? [0] : new[] { 15, 7, 3, 1 })
        {
            string file = File_($"{flags}.mp3", Noted(mp3, name, before, after, name == "VBRI" ? name : "Xing", flags));
            var (song, moved) = AudioFile.ReadSong(file);
            Assert.Equal(-leftOut, Later(song, whole));
            var sample = AudioFile.Read(file);
            Assert.Equal(Later(sample, whole) != -leftOut, moved);
            if (!moved) Assert.Equal(sample.Channels, song.Channels);
        }
    }

    [Fact]
    public void A_file_that_started_right_stays_the_same_to_the_last_sample()
    {
        string file = File_("a.mp3", Noted(Bare(Path.Combine(_root, "x.mp3")), "LAME3.100", 576, 1000));
        var (song, moved) = AudioFile.ReadSong(file);
        Assert.False(moved);
        Assert.Equal(AudioFile.Read(file).Channels, song.Channels);
        foreach (string kind in new[] { SoundFiles.Wav, SoundFiles.Ogg, SoundFiles.Flac, SoundFiles.Mp3InWav })
        {
            SoundFiles.Write(file, kind);
            (song, moved) = AudioFile.ReadSong(file);
            Assert.False(moved);
            Assert.Equal(AudioFile.Read(file).Channels, song.Channels);
        }
    }

    [Fact]
    public void Tags_in_front_change_nothing()
    {
        // The second has a cover with something in it that looks like the start of a piece.
        var mp3 = Bare(Path.Combine(_root, "x.mp3"));
        var whole = AudioFile.ReadSong(File_("bare.mp3", mp3)).Audio;
        byte[] tag = [.. "ID3"u8, 3, 0, 0, 0, 0, 2, 0, .. new byte[256]];
        foreach (var noted in new[] { mp3, Noted(mp3, "", 0, 0) })
            Assert.Equal(0, Later(AudioFile.ReadSong(File_("tag.mp3", [.. tag, .. tag, .. noted])).Audio, whole));
    }

    /// <summary>A piece needs bytes of those before it, as a rule. The decoder gives nothing for the first ones then.</summary>
    [Fact]
    public void What_was_cut_out_of_a_longer_file_starts_with_silence_as_in_osu()
    {
        var mp3 = Bare(Path.Combine(_root, "x.mp3"));
        var whole = AudioFile.ReadSong(File_("whole.mp3", mp3)).Audio;
        int cut = 0, pieces = 0;
        // Behind some pieces, before one that needs bytes of the last.
        while (pieces < 5 || (mp3[cut + 4] << 1 | mp3[cut + 5] >> 7) == 0) { cut += 144 * 192_000 / 44100 + (mp3[cut + 2] >> 1 & 1); pieces++; }
        var rest = AudioFile.ReadSong(File_("cut.mp3", mp3[cut..])).Audio;
        Assert.Equal(-1152 * pieces, Later(rest, whole));
        Assert.All(rest.Channels[0][..1152], x => Assert.Equal(0, x));
    }

    [Fact]
    public void A_cut_off_file_is_read_or_refused_as_ever()
    {
        var mp3 = Noted(Bare(Path.Combine(_root, "x.mp3")), "LAME3.100", 576, 1000);
        foreach (int length in Enumerable.Range(0, 220).Concat([400, 626, 627, 1000, 1300, 5000]))
        {
            string file = File_("cut.mp3", mp3[..length]);
            AudioBuffer? sample = null, song = null;
            try { sample = AudioFile.Read(file); } catch (InvalidDataException) { }
            try { song = AudioFile.ReadSong(file).Audio; } catch (InvalidDataException) { }
            Assert.Equal(sample is null, song is null);
            _ = Mp3GaplessInfo.Read(file);
        }
    }
}
