using System.Buffers.Binary;
using HSAssist.Core.Audio;
using HSAssist.Core.Sounds;

namespace HSAssist.Tests.Audio;

/// <summary>WAVs in the long form and compressed ones, whole and broken.</summary>
public sealed class OtherWavTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-wavs-" + Guid.NewGuid().ToString("N"));
    public OtherWavTests() => Directory.CreateDirectory(_folder);
    public void Dispose() => Directory.Delete(_folder, recursive: true);
    private string At(string name) => Path.Combine(_folder, name);

    private static AudioBuffer Hit(int channels, double seconds = 0.25) => new(44100, SoundFiles.Hit(seconds).Channels[..channels]);

    [Theory]
    [InlineData(Long | Bits8, 0.01)]
    [InlineData(Long | Bits16, 0.0001)]
    [InlineData(Long | Bits24, 0.000001)]
    [InlineData(Long | Bits32, 0.000001)]
    [InlineData(Long | Float32, 0)]
    [InlineData(Long | Float64, 0)]
    [InlineData(Long | InMuLaw, 0.03)]
    [InlineData(Long | InALaw, 0.03)]
    [InlineData(Short | InMuLaw, 0.03)]
    [InlineData(Short | InALaw, 0.03)]
    [InlineData(Short | ImaAdpcm, 0.03)]
    [InlineData(Short | MsAdpcm, 0.03)]
    public void Every_kind_sample_packs_have_is_read(int format, double off)
    {
        foreach (int channels in new[] { 1, 2 })
        {
            var sound = Hit(channels);
            string file = WriteWav(At("a.wav"), format, sound);
            Assert.Equal((SoundKind.OtherWav, 44100, channels), (SoundHeader.Of(file)!.Kind, SoundHeader.Of(file)!.Rate, SoundHeader.Of(file)!.Channels));
            Assert.True(SampleFiles.Readable(file));
            var read = AudioFile.Read(file);
            Assert.Equal((44100, channels), (read.SampleRate, read.ChannelCount));
            // A compressed one is filled up to a whole block.
            Assert.InRange(read.Length, sound.Length, sound.Length + (off == 0.03 ? 4100 : 0));
            for (int c = 0; c < channels; c++)
                // The ADPCM of IMA needs a few samples to get as fast as the sound is.
                for (int i = format == (Short | ImaAdpcm) ? 32 : 0; i < sound.Length; i++)
                    Assert.True(Math.Abs(sound.Channels[c][i] - read.Channels[c][i]) <= off, $"{i} on {c} is {read.Channels[c][i]}, not {sound.Channels[c][i]}");
        }
    }

    /// <summary>Two blocks of ADPCM, every sample as libsndfile 1.2.2 makes them.</summary>
    [Theory]
    [InlineData(0x11, 1, "44F35800B70EEE7F1A5039BEF4291E00C2347F066ED08F5D", "-3260 32767 4098 -32768 -28673 -32768 -32768 -32768 28668 8190 19362 22747 32767 20481 32767 -11247 -32768 10740 10821 10689 10849 10999 10706 11337 12513 12673 10779 14136 14593 10020 889 -416 -13468 5642")]
    [InlineData(0x11, 2, "92151E004AC41E00E3404300026B6E545594A065685D64C45DFE1E00560E4600544A8721A99A01AD219EB59CF6A15EF6", "5522 -15286 5635 -15205 5444 -15191 5470 -15283 5683 -15126 5883 -15406 6118 -14908 6149 -14296 6177 -13392 6464 -13512 6885 -12089 7390 -14223 7186 -11099 7247 -7357 6967 -815 7528 7208 8499 -2500 -419 3670 -273 1461 -58 -1887 -201 -4930 34 -6590 507 -5081 439 -4624 623 -9197 903 -12240 1056 -5045 1287 -19753 740 -13447 517 -23002 1265 -32768 569 1087 -245 32767 -573 -28669")]
    [InlineData(2, 1, "03E102F6DE77C0830BB7CE09D6BBC0046D0332B4CC25175C643C7DECB0B5", "-16265 -8458 -16306 -7711 -9860 -18243 -30398 4511 -32768 -32768 -32768 -32768 -32768 32767 16303 20294 19140 19428 9676 -19406 -17317 -10726 -621 -12639 9834 32767 32767 -425 32767 -32768 -32768 -32768 -32768 -30720 -28880 -26950")]
    [InlineData(2, 2, "04022A03E90189CDDA48E70F9DFD12DD2E6AAEB94BAE8D2F9FA29C5A284C05054C01FF0139DB4DBE99C6A44BCF1079B080E9D74A1C10FCAB6A4243D3", "4071 -611 -12919 18650 -11302 978 -12777 -1317 -10673 -788 -6490 -2118 -13117 -1412 -24018 -4438 -7541 -7600 -32768 -4856 -32768 -6543 23148 -1959 -32768 -1760 -30816 3162 -29114 -5680 -26915 -10212 -24991 -27232 -22998 -32768 -14695 19364 -9415 -16819 -6306 -32768 -3284 -32768 1721 -32768 1480 -32256 -9675 -31336 -26790 -32768 -32768 -20057 -23878 -32768 -12314 -32768 839 -32256 8310 -32768 -3006 -32768 22358 -32768 32767 -32224 32767 -31231 -17374 -29889")]
    public void Adpcm_is_decoded_to_the_last_bit(int tag, int channels, string data, string expected)
    {
        byte[] bytes = Convert.FromHexString(data);
        int block = bytes.Length / 2;
        // Without its table of weights, which are always the same.
        File.WriteAllBytes(At("a.wav"), Wav(tag, channels, block, 4, [], bytes));
        var read = AudioFile.Read(At("a.wav"));
        Assert.Equal(expected.Split(' ').Select(x => int.Parse(x) / 32768f), Enumerable.Range(0, read.Length).SelectMany(i => read.Channels.Select(c => c[i])));
        // One that says a block holds more than it can, and one that ends in the middle of the second.
        File.WriteAllBytes(At("more.wav"), Wav(tag, channels, block, 4, Two(50000), bytes));
        Assert.Equal(read.Channels[0], AudioFile.Read(At("more.wav")).Channels[0]);
        File.WriteAllBytes(At("cut.wav"), Wav(tag, channels, block, 4, [], bytes)[..^4]);
        Assert.InRange(AudioFile.Read(At("cut.wav")).Length, read.Length / 2, read.Length - 1);
    }

    /// <summary>The header of a compressed one may give any number of bits for a sample: it is a byte.</summary>
    [Theory]
    [InlineData(6, 0)]
    [InlineData(6, 16)]
    [InlineData(7, 0)]
    [InlineData(7, 16)]
    public void A_law_and_mu_law_have_a_byte_for_a_sample(int tag, int bits)
    {
        byte[] data = [.. Enumerable.Range(0, 512).Select(i => (byte)i)];
        foreach (int channels in new[] { 1, 2 })
        {
            File.WriteAllBytes(At("8.wav"), Wav(tag, channels, channels, 8, [], data));
            File.WriteAllBytes(At("other.wav"), Wav(tag, channels, channels, bits, [], data));
            Assert.True(SampleFiles.Readable(At("other.wav")));
            var read = AudioFile.Read(At("other.wav"));
            Assert.Equal((512 / channels, channels), (read.Length, read.ChannelCount));
            Assert.Equal(AudioFile.Read(At("8.wav")).Channels, read.Channels);
        }
    }

    /// <summary>The sound of old mobile phones, which a few mapsets have hitsounds in.</summary>
    [Fact]
    public void A_gsm_one_is_read()
    {
        var sound = new AudioBuffer(44100, [[.. Enumerable.Range(0, 22050).Select(i => (float)(0.5 * Math.Sin(i * 0.03) * Math.Exp(-i / 8000.0)))]]);
        string file = WriteWav(At("gsm.wav"), Short | Gsm, sound);
        Assert.True(SampleFiles.Readable(file));
        Assert.Equal((SoundKind.OtherWav, 44100, 1), (SoundHeader.Of(file)!.Kind, SoundHeader.Of(file)!.Rate, SoundHeader.Of(file)!.Channels));
        var read = AudioFile.Read(file);
        Assert.InRange(read.Length, sound.Length, sound.Length + 640);
        for (int i = 0; i < sound.Length; i++) Assert.Equal(sound.Channels[0][i], read.Channels[0][i], 0.1f);
    }

    [Fact]
    public void One_that_is_compressed_in_a_way_nothing_here_knows_says_so()
    {
        string file = WriteWav(At("phone.wav"), Short | G721, Hit(1));
        Assert.False(SampleFiles.Readable(file));
        string said = Assert.Throws<InvalidDataException>(() => AudioFile.Read(file)).Message;
        Assert.Contains("phone.wav can't be read", said);
        Assert.Contains("compressed in a way AHS does not know", said);
        // A kind that is only half there.
        File.WriteAllBytes(file, Wav(0x38, 1, 42, 4, [], new byte[30]));
        Assert.Contains("compressed in a way AHS does not know", Assert.Throws<InvalidDataException>(() => AudioFile.Read(file)).Message);
    }

    /// <summary>A list of texts in front of the samples, one of them with a length past the end of everything.</summary>
    [Fact]
    public async Task A_wrong_length_in_front_of_the_samples_holds_nothing_up()
    {
        byte[] list = [.. "LIST"u8, .. Four(32), .. "INFO"u8, .. "abcd"u8, .. Four(-8), .. new byte[20]];
        File.WriteAllBytes(At("list.wav"), Wav(7, 1, 1, 8, [], new byte[1000], list));
        var read = Task.Run(() => AudioFile.Read(At("list.wav")));
        Assert.True(await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(20))) == read, "it is still being read");
        Assert.Equal(1000, (await read).Length);
    }

    [Fact]
    public void A_packed_sound_is_a_flac()
    {
        // A rendered sound lies there as x.wav.flac. Another kind of file under that name is not read.
        foreach (int format in new[] { Short | ImaAdpcm, Short | Bits16 })
        {
            WriteWav(At("x.wav.flac"), format, Hit(1));
            var info = new LibSndFile.Info();
            Assert.Throws<InvalidDataException>(() => LibSndFile.Open(At("x.wav.flac"), LibSndFile.Reading, ref info));
            Assert.Throws<InvalidDataException>(() => AudioFile.Read(At("x.wav")));
        }
    }

    /// <summary>Tags in front of a FLAC, which Windows does not take.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void A_flac_behind_tags_is_read(int tags)
    {
        var sound = Hit(2);
        byte[] tag = [.. "ID3"u8, 3, 0, 0, 0, 0, 1, 0, .. new byte[128]];
        byte[] flac = File.ReadAllBytes(SoundFiles.Write(At("a.flac"), SoundFiles.Flac, sound));
        File.WriteAllBytes(At("tagged.flac"), [.. Enumerable.Repeat(tag, tags).SelectMany(t => t), .. flac]);
        var read = AudioFile.Read(At("tagged.flac"));
        Assert.Equal(sound.Length, read.Length);
        Assert.Equal(sound.Channels[0][1000], read.Channels[0][1000], 0.00001);
        Assert.Equal(0.25, SoundHeader.Of(At("tagged.flac"))!.Seconds, 0.0001);
    }

    /// <summary>A damaged file gives the samples that are in it, or a message that it can't be read.</summary>
    [Theory]
    [InlineData(Long | Bits24)]
    [InlineData(Short | InMuLaw)]
    [InlineData(Short | ImaAdpcm)]
    [InlineData(Short | MsAdpcm)]
    [InlineData(Short | Bits16)]
    [InlineData(Short | Gsm)]
    public void A_damaged_one_is_read_as_far_as_it_goes_or_refused(int format)
    {
        byte[] whole = File.ReadAllBytes(WriteWav(At("whole.wav"), format, Hit(format == (Short | Gsm) ? 1 : 2, 0.05)));
        int data = whole.AsSpan().IndexOf("data"u8);
        var random = new Random(24);
        for (int round = 0; round < 400; round++)
        {
            byte[] damaged = [.. whole];
            for (int n = random.Next(1, 4); n > 0; n--)
            {
                int at = random.Next(12, data + 12);
                byte[] with = random.Next(4) switch { 0 => [0xFF, 0xFF], 1 => [0], 2 => [0xFF, 0xFF, 0xFF, 0x7F], _ => [(byte)random.Next(256)] };
                with.AsSpan(0, Math.Min(with.Length, data + 12 - at)).CopyTo(damaged.AsSpan(at));
            }
            if (round % 3 == 0) damaged = damaged[..random.Next(12, damaged.Length)];
            File.WriteAllBytes(At("damaged.wav"), damaged);
            long before = GC.GetAllocatedBytesForCurrentThread();
            _ = SoundHeader.Of(At("damaged.wav"));
            try
            {
                var read = AudioFile.Read(At("damaged.wav"));
                Assert.True((long)read.Length * read.ChannelCount <= damaged.Length * (format == (Short | Gsm) ? 5L : 2L), $"round {round}: {read.ChannelCount} times {read.Length} samples from {damaged.Length} bytes");
            }
            catch (InvalidDataException) when (format == (Short | Gsm))
            {
                // Windows' decoder lets go of a file it gave up on when what is left of it is cleaned up.
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            catch (InvalidDataException) { }
            Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 150_000_000, $"round {round}: {GC.GetAllocatedBytesForCurrentThread() - before} bytes");
        }
    }

    /// <summary>Vorbis ends at 200 kHz: a WAV above that is brought down first.</summary>
    [Fact]
    public void A_sound_at_a_very_high_rate_becomes_an_ogg()
    {
        var sound = SoundFiles.Hit(0.25, 384000);
        OggWriter.Write(At("high.ogg"), sound, 0.6);
        var read = AudioFile.Read(At("high.ogg"));
        Assert.InRange(read.SampleRate, 44100, 192000);
        Assert.Equal(0.25, read.DurationSeconds, 0.001);
        Assert.Equal(sound.Channels[0].Max(), read.Channels[0].Max(), 0.05);
    }

    /// <summary>What <see cref="WriteWav"/> can make, by libsndfile's numbers: the short form of a WAV, the long one, and what is in it.</summary>
    private const int Short = 0x010000, Long = 0x130000, Bits8 = 5, Bits16 = 2, Bits24 = 3, Bits32 = 4, Float32 = 6, Float64 = 7, InMuLaw = 0x10, InALaw = 0x11, ImaAdpcm = 0x12, MsAdpcm = 0x13, Gsm = 0x20, G721 = 0x30;

    /// <summary>A WAV as another program writes it.</summary>
    private static string WriteWav(string path, int format, AudioBuffer sound)
    {
        var info = new LibSndFile.Info { SampleRate = sound.SampleRate, Channels = sound.ChannelCount, Format = format };
        IntPtr file = LibSndFile.Open(path, LibSndFile.Writing, ref info);
        if (file == IntPtr.Zero) throw new InvalidOperationException(LibSndFile.Error(file));
        float[] samples = [.. Enumerable.Range(0, sound.Length).SelectMany(i => sound.Channels.Select(c => c[i]))];
        LibSndFile.sf_writef_float(file, samples, sound.Length);
        LibSndFile.sf_close(file);
        return path;
    }

    private static byte[] Two(int v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)v); return b; }
    private static byte[] Four(int v) { var b = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); return b; }

    private static byte[] Wav(int tag, int channels, int block, int bits, byte[] more, byte[] data, byte[]? between = null)
    {
        byte[] format = [.. Two(tag), .. Two(channels), .. Four(8000), .. Four(8000 * block), .. Two(block), .. Two(bits), .. Two(more.Length), .. more];
        byte[] body = [.. "WAVEfmt "u8, .. Four(format.Length), .. format, .. between ?? [], .. "data"u8, .. Four(data.Length), .. data];
        return [.. "RIFF"u8, .. Four(body.Length), .. body];
    }
}
