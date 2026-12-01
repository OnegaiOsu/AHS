using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Inference;
using HSAssist.Core.Models;
using HSAssist.Core.Separation;

namespace HSAssist.Core.Pipeline;

/// <summary>
/// Knows every model HSAssist can use, where its files live and how to build it.
/// Pipelines ask for models by id, so swapping or ensembling models is a configuration change.
/// </summary>
public sealed class ModelCatalog
{
    public const string BeatThis = "beat_this";
    public const string HtDemucsDrums = "htdemucs_ft_drums";
    public const string BsRoformerSw = "bs_roformer_sw";
    public const string DrumSep4 = "drumsep";
    public const string DrumSep6 = "drumsep6";
    public const string Adtof = "adtof";
    public const string KitOnsetsTranscriber = "kit_onsets";
    public const string AdtofKitTranscriber = "adtof_kit";

    private readonly string _root;
    private readonly OnnxSessionFactory _sessions;

    public ModelCatalog(string modelsDirectory, OnnxSessionFactory sessions)
    {
        _root = modelsDirectory;
        _sessions = sessions;
    }

    public IBeatTracker CreateBeatTracker() => new BeatThisTracker(
        _sessions,
        File(BeatThis, "beat_this_final0.onnx"),
        File(BeatThis, "mel-filterbank.bin"));

    /// <param name="shifts">Random-shift passes (Demucs "shifts"); more passes are slower and cleaner.</param>
    public IStemSeparator CreateSeparator(string id, int shifts = 1, double overlap = 0.25) => id switch
    {
        HtDemucsDrums => new ChunkedSeparator(
            new ModelInfo(id, "HTDemucs FT, drums specialist", "MIT (export); weights from Meta's demucs",
                "https://huggingface.co/StemSplitio/htdemucs-ft-drums-onnx"),
            new HtDemucsSegmentModel(_sessions, File(id, "htdemucs_ft_drums.onnx"),
                allStems: ["drums", "bass", "other", "vocals"], keepStems: ["drums"]),
            new ChunkingOptions(overlap, shifts, NormalizeTrack: true)),

        BsRoformerSw => new ChunkedSeparator(
            new ModelInfo(id, "BS-RoFormer SW (6 stems)", "No stated license (personal use)",
                "https://huggingface.co/Ryan5453/unblend"),
            new SpectrogramSegmentModel(_sessions, File(id, "bs_roformer_sw_fp32.onnx")),
            new ChunkingOptions(overlap, shifts)),

        DrumSep6 => new ChunkedSeparator(
            new ModelInfo(id, "DrumSep MDX23C (6 stems: kick, snare, toms, hh, ride, crash)",
                "Not stated by the authors (non-commercial use)", "https://github.com/openmirlab/mdxnet-infer"),
            new Mdx23cSegmentModel(_sessions, File(id, "drumsep_mdx23c_6stem.onnx")),
            // The authors' inference covers every sample with 4 overlapping chunks; 0.75 overlap matches that.
            new ChunkingOptions(Math.Max(overlap, 0.75), shifts)),

        _ => throw new ArgumentException($"Unknown separator '{id}'.", nameof(id)),
    };

    /// <summary>Drum transcribers: "adtof_kit" (ADTOF confirmed by kit onsets) or "kit_onsets" (rules only).</summary>
    public IDrumTranscriber CreateTranscriber(string id) => id switch
    {
        AdtofKitTranscriber => new Drums.AdtofKitTranscriber(new AdtofModel(_sessions, File(Adtof, "adtof_frame_rnn.onnx"))),
        KitOnsetsTranscriber => new KitOnsetTranscriber(),
        _ => throw new ArgumentException($"Unknown transcriber '{id}'.", nameof(id)),
    };

    /// <summary>The drum-stem ensemble: each member's drums, averaged with the given weights.</summary>
    public EnsembleSeparator CreateDrumEnsemble(IReadOnlyDictionary<string, double> weights, int shifts = 1, double overlap = 0.25) => new(
        new ModelInfo("drums_ensemble", $"Drum ensemble ({string.Join(" + ", weights.Keys)})", "mixed", "HSAssist"),
        stems: ["drums"],
        weights.Select(w => new EnsembleMember(CreateSeparator(w.Key, shifts, overlap), w.Value)));

    private string File(string id, string name)
    {
        string path = Path.Combine(_root, id, name);
        if (!System.IO.File.Exists(path))
            throw new FileNotFoundException($"Model file for '{id}' is missing: {path}", path);
        return path;
    }
}
