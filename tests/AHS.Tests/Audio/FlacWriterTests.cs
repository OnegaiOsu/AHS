using AHS.Core.Audio;

namespace AHS.Tests.Audio;

public sealed class FlacWriterTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ahs-flac-").FullName;
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string At(string name) => Path.Combine(_folder, name);

    /// <summary>Two channels that differ.</summary>
    private static AudioBuffer Sound(int length, float peak = 0.5f, int rate = 44100)
    {
        var x = Enumerable.Range(0, length).Select(i => peak * (float)Math.Sin(1.5 + i * 0.05)).ToArray();
        return new(rate, [x, [.. x.Select(v => -v / 2)]]);
    }

    /// <summary>What comes back is no more than a step of 24 bits off, by all ways stems are read: whole, and for their waveforms.</summary>
    [Theory]
    [InlineData(1, 44100, 0.5f)]
    [InlineData(100, 44100, 1.2f)]
    [InlineData(4096, 44100, 1f)]
    [InlineData(4097, 48000, 2f)]
    [InlineData(100_001, 44100, 1.5f)]
    [InlineData(44100, 96000, 0.999f)]
    [InlineData(44100, 22050, 1.1f)]
    public void A_sound_comes_back_as_it_was(int length, int rate, float peak)
    {
        var sound = Sound(length, peak, rate);
        double gain = FlacWriter.Write(At("a.flac"), sound);
        float most = sound.Channels[0].Max(Math.Abs);
        Assert.Equal(most > 0.999f ? most / 0.999 : 1, gain);
        var back = FlacWriter.Read(At("a.flac"), gain);
        Assert.Equal((length, 2, rate), (back.Length, back.ChannelCount, back.SampleRate));
        double step = gain / (1 << 23);
        for (int c = 0; c < 2; c++) Assert.All(back.Channels[c].Zip(sound.Channels[c]), x => Assert.InRange(Math.Abs((double)x.First - x.Second), 0, step));
        PeakPyramid.BuildFromFile(At("a.flac"), gain);
        Assert.Equal(SoundKind.Flac, SoundHeader.Of(At("a.flac"))!.Kind);
        Assert.Equal([At("a.flac")], Directory.GetFiles(_folder));
    }

    [Fact]
    public void More_than_two_channels_become_two_and_one_stays_one()
    {
        var x = Sound(100).Channels[0];
        FlacWriter.Write(At("six.flac"), new(44100, [x, x, x, x, x, x]));
        FlacWriter.Write(At("one.flac"), new(44100, [x]));
        Assert.Equal((2, 1), (AudioFile.Read(At("six.flac")).ChannelCount, AudioFile.Read(At("one.flac")).ChannelCount));
    }

    /// <summary>A disk that is full after so many bytes: in the middle, or only when the last piece or the header is written.</summary>
    private sealed class Full(string path, long room) : FileStream(path, FileMode.Create, FileAccess.ReadWrite)
    {
        private long _written;
        public override void Write(ReadOnlySpan<byte> bytes) { Count(bytes.Length); base.Write(bytes); }
        public override void Write(byte[] bytes, int offset, int count) { Count(count); base.Write(bytes, offset, count); }
        private void Count(int bytes) { if ((_written += bytes) > room) throw new IOException("There is not enough space on the disk."); }
    }

    [Theory]
    [InlineData(100)]
    [InlineData(200_000)]
    public void A_file_that_can_not_be_written_whole_says_why_and_leaves_what_was_there(int length)
    {
        FlacWriter.Write(At("a.flac"), Sound(50));
        byte[] before = File.ReadAllBytes(At("a.flac"));
        long size = 0;
        FlacWriter.Write(At("b.flac"), Sound(length), path => new Counting(path, n => size += n));
        File.Delete(At("b.flac"));
        foreach (long room in new[] { 0, size / 2, size - 1 })
        {
            var e = Assert.Throws<IOException>(() => FlacWriter.Write(At("a.flac"), Sound(length), path => new Full(path, room)));
            Assert.Equal("There is not enough space on the disk.", e.Message);
            Assert.Equal(before, File.ReadAllBytes(At("a.flac")));
            Assert.Equal([At("a.flac")], Directory.GetFiles(_folder));
        }
        FlacWriter.Write(At("a.flac"), Sound(length), path => new Full(path, size));
        Assert.Equal(length, AudioFile.Read(At("a.flac")).Length);
    }

    private sealed class Counting(string path, Action<int> count) : FileStream(path, FileMode.Create, FileAccess.ReadWrite)
    {
        public override void Write(ReadOnlySpan<byte> bytes) { count(bytes.Length); base.Write(bytes); }
        public override void Write(byte[] bytes, int offset, int length) { count(length); base.Write(bytes, offset, length); }
    }

    [Fact]
    public async Task Many_are_written_side_by_side()
    {
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() => FlacWriter.Write(At($"{i}.flac"), Sound(3000 + i)))));
        for (int i = 0; i < 40; i++) Assert.Equal(3000 + i, AudioFile.Read(At($"{i}.flac")).Length);
    }
}
