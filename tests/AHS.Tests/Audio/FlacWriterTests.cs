using AHS.Core.Audio;

namespace AHS.Tests.Audio;

/// <summary>FLACs written side by side: what the writer does around Windows' encoder, which fails here on purpose.</summary>
public sealed class FlacWriterTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ahs-flac-").FullName;
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string At(string name) => Path.Combine(_folder, name);
    private static AudioBuffer Sound(float peak = 0.5f) => new(44100, [[peak, 0, -peak], [peak, 0, -peak]]);

    private bool Mine(string path) => path.StartsWith(_folder, StringComparison.OrdinalIgnoreCase);

    [Fact]
    public async Task The_first_file_is_written_alone_and_only_once()
    {
        int tiny = 0, begun = 0;
        bool over = false;
        var early = new List<string>();
        var encoding = new FlacWriter.Encoding((path, _, _) =>
        {
            if (Mine(path))
            {
                Interlocked.Increment(ref begun);
                if (!Volatile.Read(ref over)) lock (early) early.Add(path);
            }
            else
            {
                Interlocked.Increment(ref tiny);
                Thread.Sleep(100);
                Volatile.Write(ref over, true);
            }
            File.WriteAllText(path, "");
        });
        await Task.WhenAll(Enumerable.Range(0, 7).Select(i => Task.Run(() => FlacWriter.Write(At($"{i}.flac"), Sound(), encoding))));
        Assert.Empty(early);
        Assert.Equal((1, 7), (tiny, begun));
        Assert.Equal(7, Directory.GetFiles(_folder).Length);
    }

    [Fact]
    public void When_the_first_one_fails_the_next_file_tries_it_again()
    {
        int tiny = 0;
        var encoding = new FlacWriter.Encoding((path, _, _) =>
        {
            if (!Mine(path) && ++tiny == 1) throw new ArgumentException("refused");
            File.WriteAllText(path, "");
        });
        for (int i = 0; i < 3; i++) FlacWriter.Write(At($"{i}.flac"), Sound(), encoding);
        Assert.Equal(2, tiny);
        Assert.Equal(3, Directory.GetFiles(_folder).Length);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void A_file_that_fails_gets_one_more_try(int failures, bool written)
    {
        int tries = 0;
        var encoding = new FlacWriter.Encoding((path, audio, gain) =>
        {
            File.WriteAllText(path, $"{audio.Length} {gain:0.000}");
            if (Mine(path) && ++tries <= failures) throw new ArgumentException("refused");
        });
        if (written) Assert.Equal(2 / 0.999, FlacWriter.Write(At("a.flac"), Sound(2), encoding), 6);
        else Assert.Throws<ArgumentException>(() => FlacWriter.Write(At("a.flac"), Sound(2), encoding));
        Assert.Equal(2, tries);
        // Nothing half-written is left.
        Assert.Equal(written ? [At("a.flac")] : [], Directory.GetFiles(_folder));
    }
}
