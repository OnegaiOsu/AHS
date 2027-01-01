using AHS.Core.Audio;
using AHS.Core.Dsp;
using AHS.Core.Inference;
using AHS.Core.Models;
using AHS.Core.Pipeline;
using AHS.Core.Separation;

namespace AHS.Tests.Separation;

/// <summary>The steps around the networks: which stems come out, and that they are the same to the last bit as worked out the plain way.</summary>
public sealed class SeparationTests : IDisposable
{
    // Stand-ins for the three models, with the same inputs, outputs and settings but small: stem number n is the sound times (n + 1) / 8.
    private const string Roformer =
        "CAg66QIKHQoJc3BlY19yZWFsCgJheBIBciIJVW5zcXVlZXplCh0KCXNwZWNfaW1hZwoCYXgSAWkiCVVuc3F1ZWV6ZQodCgFyCgRlYWNoEg1vdXRfc3BlY19yZWFsIgNNdWwKHQoBaQoEZWFjaBINb3" +
        "V0X3NwZWNfaW1hZyIDTXVsEgFnKhIIARAHQgJheEoIAQAAAAAAAAAqLAgBCAYIAQgBCAEQAUIEZWFjaEoYAAAAPgAAgD4AAMA+AAAAPwAAID8AAEA/WiQKCXNwZWNfcmVhbBIXChUIARIRCgIIAQoC" +
        "CAIKAwiBAQoCCEFaJAoJc3BlY19pbWFnEhcKFQgBEhEKAggBCgIIAgoDCIEBCgIIQWIsCg1vdXRfc3BlY19yZWFsEhsKGQgBEhUKAggBCgIIBgoCCAIKAwiBAQoCCEFiLAoNb3V0X3NwZWNfaW1hZx" +
        "IbChkIARIVCgIIAQoCCAYKAggCCgMIgQEKAghBQgQKABANchQKC3NhbXBsZV9yYXRlEgU0NDEwMHITCg5hdWRpb19jaGFubmVscxIBMnIXCg9zZWdtZW50X3NhbXBsZXMSBDQwOTZyFQoPc3RmdF9o" +
        "b3BfbGVuZ3RoEgI2NHIRCgpzdGZ0X25fZmZ0EgMyNTZyGAoMbW9kZWxfZmFtaWx5Eghyb2Zvcm1lcnIOCgludW1fc3RlbXMSATZyPQoHc291cmNlcxIyWyJiYXNzIiwiZHJ1bXMiLCJvdGhlciIsIn" +
        "ZvY2FscyIsImd1aXRhciIsInBpYW5vIl1yFgoPc3RmdF93aW5fbGVuZ3RoEgMyNTZyGAoPc3RmdF9ub3JtYWxpemVkEgVmYWxzZQ==";
    private const string Kit =
        "CAg6wQEKGAoEc3BlYwoCYXgSAXIiCVVuc3F1ZWV6ZQoYCgFyCgRlYWNoEghvdXRfc3BlYyIDTXVsEgFnKhIIARAHQgJheEoIAQAAAAAAAAAqLAgBCAYIAQgBCAEQAUIEZWFjaEoYAAAAPgAAgD4AAM" +
        "A+AAAAPwAAID8AAEA/Wh4KBHNwZWMSFgoUCAESEAoCCAEKAggECgIIZAoCCEFiJgoIb3V0X3NwZWMSGgoYCAESFAoCCAEKAggGCgIIBAoCCGQKAghBQgQKABANchQKC3NhbXBsZV9yYXRlEgU0NDEw" +
        "MHITCg5hdWRpb19jaGFubmVscxIBMnIXCg9zZWdtZW50X3NhbXBsZXMSBDQwOTZyFQoPc3RmdF9ob3BfbGVuZ3RoEgI2NHIRCgpzdGZ0X25fZmZ0EgMyNTZyFgoMbW9kZWxfZmFtaWx5EgZtZHgyM2" +
        "NyDAoFZGltX2YSAzEwMHI2Cgdzb3VyY2VzEitbImtpY2siLCJzbmFyZSIsInRvbXMiLCJoaCIsInJpZGUiLCJjcmFzaCJd";
    private const string Demucs =
        "CAg6qQEKFwoDbWl4CgJheBIBciIJVW5zcXVlZXplChUKAXIKBGVhY2gSBXN0ZW1zIgNNdWwSAWcqEggBEAdCAmF4SggBAAAAAAAAACoiCAEIBAgBCAEQAUIEZWFjaEoQAAAAPgAAgD4AAMA+AAAAP1" +
        "oaCgNtaXgSEwoRCAESDQoCCAEKAggCCgMIgCBiIAoFc3RlbXMSFwoVCAESEQoCCAEKAggECgIIAgoDCIAgQgQKABAN";

    private readonly string _models = Path.Combine(Path.GetTempPath(), "ahs-separation-" + Guid.NewGuid().ToString("N"));
    private readonly ModelCatalog _catalog;

    public SeparationTests()
    {
        foreach (var (id, file, model) in new[]
        {
            (ModelCatalog.BsRoformerSw, "bs_roformer_sw_fp32.onnx", Roformer),
            (ModelCatalog.DrumSep6, "drumsep_mdx23c_6stem.onnx", Kit),
            (ModelCatalog.HtDemucsDrums, "htdemucs_ft_drums.onnx", Demucs),
        })
        {
            Directory.CreateDirectory(Path.Combine(_models, id));
            File.WriteAllBytes(Path.Combine(_models, id, file), Convert.FromBase64String(model));
        }
        _catalog = new ModelCatalog(_models, new OnnxSessionFactory(InferenceDevice.Cpu));
    }

    public void Dispose() => Directory.Delete(_models, recursive: true);

    [Fact]
    public void The_drum_ensemble_gives_the_drums_of_both_models_as_each_model_alone_does()
    {
        var mix = Noise(15000);
        using var alone = _catalog.CreateSeparator(ModelCatalog.BsRoformerSw);
        using var demucs = _catalog.CreateSeparator(ModelCatalog.HtDemucsDrums);
        var all = alone.Separate(mix);
        Assert.Equal(["bass", "drums", "other", "vocals", "guitar", "piano"], alone.Stems);

        using var ensemble = _catalog.CreateDrumEnsemble(new Dictionary<string, double> { [ModelCatalog.HtDemucsDrums] = 1, [ModelCatalog.BsRoformerSw] = 1 });
        var members = new Dictionary<string, StemSet>();
        ensemble.MemberSeparated += (member, stems) => members[member.Info.Id] = stems;
        var drums = ensemble.Separate(mix)["drums"];

        Same(all["drums"], members[ModelCatalog.BsRoformerSw]["drums"]);
        Same(demucs.Separate(mix)["drums"], members[ModelCatalog.HtDemucsDrums]["drums"]);
        for (int i = 0; i < mix.Length; i++)   // the stand-ins' drums: 2/8 and 1/8 of the sound
        {
            Assert.Equal(mix.Channels[1][i] * 0.25f, all["drums"].Channels[1][i], 1e-5f);
            Assert.Equal(mix.Channels[1][i] * 0.1875f, drums.Channels[1][i], 1e-5f);
        }
    }

    [Fact]
    public void The_kit_has_all_its_six_stems()
    {
        var mix = Low(15000);   // the kit model leaves the highest bins out
        using var kit = _catalog.CreateSeparator(ModelCatalog.DrumSep6);
        var stems = kit.Separate(mix);
        Assert.Equal(["kick", "snare", "toms", "hh", "ride", "crash"], stems.Names);
        for (int s = 0; s < 6; s++)
            for (int c = 0; c < 2; c++)
                for (int i = 300; i < mix.Length - 300; i++)
                    Assert.Equal(mix.Channels[c][i] * (s + 1) / 8, stems[kit.Stems[s]].Channels[c][i], 1e-3f);
    }

    [Fact]
    public void Stems_to_keep_are_found_by_name()
    {
        Assert.Equal([0, 1, 2], SpectrogramSegmentModel.KeptOf(["a", "b", "c"], null));
        Assert.Equal([2, 0], SpectrogramSegmentModel.KeptOf(["a", "b", "c"], ["C", "a"]));
        Assert.Throws<ArgumentException>(() => SpectrogramSegmentModel.KeptOf(["a", "b", "c"], ["d"]));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    public void Joined_chunks_give_the_whole_sound(int shifts, bool normalize)
    {
        var mix = Noise(30011);
        var stems = new ChunkedSeparator(new ModelInfo("s", "s", "", ""), new Halves(), new ChunkingOptions(0.25, shifts, normalize)).Separate(mix);
        for (int c = 0; c < 2; c++)
            for (int i = 0; i < mix.Length; i++)
                Assert.Equal(mix.Channels[c][i] / 2, stems["f"].Channels[c][i], 1e-4f);   // the normalizing itself is off by 0.00001
    }

    [Fact]
    public void One_pass_keeps_one_output_as_long_as_the_song()
    {
        var mix = Noise(2_000_000);
        var separator = new ChunkedSeparator(new ModelInfo("s", "s", "", ""), new Halves());
        separator.Separate(Noise(5000));
        long before = GC.GetAllocatedBytesForCurrentThread();
        separator.Separate(mix);
        // Six stereo stems are 48 bytes a sample. The rest is the chunks' input and weights; a second output would make it over 100.
        Assert.InRange((GC.GetAllocatedBytesForCurrentThread() - before) / mix.Length, 48, 80);
    }

    [Theory]
    [InlineData(1024, 256, false)]
    [InlineData(512, 200, true)]
    public void Spectrograms_are_the_same_to_the_last_bit_as_one_frame_after_another(int nFft, int hop, bool normalized)
    {
        var stft = new Stft(new StftSettings(nFft, hop, Normalized: normalized));
        foreach (int length in new[] { 20000, 300 })
        {
            float[] sound = Noise(length).Channels[0];
            var (real, imag) = PlainForward(stft, sound);
            var spec = stft.Forward(sound);
            Assert.Equal(real, spec.Real);
            Assert.Equal(imag, spec.Imag);
            Assert.Equal(PlainInverse(stft, real, imag, spec.Frames, length + 50), stft.Inverse(spec, length + 50));

            // Only the lowest bins: the others count as zero.
            int bins = nFft / 4;
            float[] low = new float[bins * spec.Frames], lowImag = new float[bins * spec.Frames];
            stft.Forward(sound, low, lowImag, bins);
            Assert.Equal(real.AsSpan(0, low.Length).ToArray(), low);
            Array.Clear(real, low.Length, real.Length - low.Length);
            Array.Clear(imag, low.Length, imag.Length - low.Length);
            Assert.Equal(PlainInverse(stft, real, imag, spec.Frames, length), stft.Inverse(low, lowImag, bins, spec.Frames, length));
        }
    }

    private static double Window(int i, int nFft) => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / nFft);

    private static (float[] Real, float[] Imag) PlainForward(Stft stft, float[] sound)
    {
        int nFft = stft.Settings.NFft, frames = stft.FrameCount(sound.Length), bins = stft.Settings.Bins;
        double norm = stft.Settings.Normalized ? 1.0 / Math.Sqrt(nFft) : 1.0;
        float[] real = new float[bins * frames], imag = new float[bins * frames];
        for (int t = 0; t < frames; t++)
        {
            double[] re = new double[nFft], im = new double[nFft];
            for (int i = 0; i < nFft; i++)
                re[i] = sound[Stft.Reflect(t * stft.Settings.HopLength - nFft / 2 + i, sound.Length)] * Window(i, nFft);
            Fft.ForSize(nFft).Forward(re, im);
            for (int k = 0; k < bins; k++)
                (real[k * frames + t], imag[k * frames + t]) = ((float)(re[k] * norm), (float)(im[k] * norm));
        }
        return (real, imag);
    }

    private static float[] PlainInverse(Stft stft, float[] real, float[] imag, int frames, int length)
    {
        int nFft = stft.Settings.NFft, hop = stft.Settings.HopLength, full = nFft + hop * (frames - 1);
        double norm = stft.Settings.Normalized ? Math.Sqrt(nFft) : 1.0;
        double[] sum = new double[full], weight = new double[full];
        for (int t = 0; t < frames; t++)
        {
            double[] re = new double[nFft], im = new double[nFft];
            for (int k = 0; k < nFft; k++)
            {
                int from = k <= nFft / 2 ? k : nFft - k;
                re[k] = real[from * frames + t] * norm;
                im[k] = imag[from * frames + t] * norm * (k <= nFft / 2 ? 1 : -1);
            }
            Fft.ForSize(nFft).Inverse(re, im);
            for (int i = 0; i < nFft; i++)
            {
                sum[t * hop + i] += re[i] * Window(i, nFft);
                weight[t * hop + i] += Window(i, nFft) * Window(i, nFft);
            }
        }
        var output = new float[length];
        for (int i = 0; i < length && nFft / 2 + i < full; i++)
            output[i] = weight[nFft / 2 + i] > 1e-11 ? (float)(sum[nFft / 2 + i] / weight[nFft / 2 + i]) : 0f;
        return output;
    }

    /// <summary>Noise whose second half is the first one backwards and upside down, so that its mean is zero.</summary>
    private static AudioBuffer Noise(int length)
    {
        var random = new Random(5);
        var channels = new[] { new float[length], new float[length] };
        foreach (float[] channel in channels)
            for (int i = 0; i < length / 2; i++)
                channel[length - 1 - i] = -(channel[i] = (float)(random.NextDouble() - 0.5));
        return new AudioBuffer(44100, channels);
    }

    private static AudioBuffer Low(int length) =>
        new(44100, [.. Enumerable.Range(1, 2).Select(c => Enumerable.Range(0, length).Select(i => (float)Math.Sin(2 * Math.PI * 440 * c * i / 44100)).ToArray())]);

    private static void Same(AudioBuffer expected, AudioBuffer actual)
    {
        for (int c = 0; c < 2; c++) Assert.Equal(expected.Channels[c], actual.Channels[c]);
    }

    /// <summary>Six stems, each half of the sound.</summary>
    private sealed class Halves : ISegmentModel
    {
        private readonly float[][][] _out = [.. Enumerable.Range(0, 6).Select(_ => new[] { new float[4096], new float[4096] })];
        public int SampleRate => 44100;
        public int Channels => 2;
        public int SegmentLength => 4096;
        public IReadOnlyList<string> Stems { get; } = ["a", "b", "c", "d", "e", "f"];
        public void Dispose() { }
        public float[][][] Run(float[][] segment)
        {
            foreach (var stem in _out)
                for (int c = 0; c < 2; c++)
                    for (int i = 0; i < 4096; i++) stem[c][i] = segment[c][i] / 2;
            return _out;
        }
    }
}
