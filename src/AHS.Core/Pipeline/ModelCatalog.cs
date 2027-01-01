using AHS.Core.Beats;
using AHS.Core.Inference;
using AHS.Core.Models;
using AHS.Core.Separation;

namespace AHS.Core.Pipeline;

/// <summary>
/// Knows every model AHS can use, where its files live and how to build it.
/// Pipelines ask for models by id, so swapping or ensembling models is a configuration change.
/// </summary>
public sealed class ModelCatalog
{
    public const string BeatThis = "beat_this";
    public const string HtDemucsDrums = "htdemucs_ft_drums";
    public const string BsRoformerSw = "bs_roformer_sw";
    public const string DrumSep6 = "drumsep6";

    private readonly IReadOnlyList<string> _roots;
    private readonly OnnxSessionFactory _sessions;

    public ModelCatalog(string modelsDirectory, OnnxSessionFactory sessions) : this([modelsDirectory], sessions) { }

    /// <param name="modelsDirectories">Folders searched in order: the installed models, then the downloaded packs.</param>
    public ModelCatalog(IReadOnlyList<string> modelsDirectories, OnnxSessionFactory sessions)
    {
        _roots = modelsDirectories;
        _sessions = sessions;
    }

    /// <summary>Whether a model's files are all there (the pipeline would not fail for it).</summary>
    public bool Has(string id) => id switch
    {
        BeatThis => Exists(BeatThis, "beat_this_final0.onnx") && Exists(BeatThis, "mel-filterbank.bin"),
        HtDemucsDrums => Exists(id, "htdemucs_ft_drums.onnx"),
        BsRoformerSw => Exists(id, "bs_roformer_sw_fp32.onnx"),
        DrumSep6 => Exists(id, "drumsep_mdx23c_6stem.onnx"),
        _ => false,
    };

    /// <summary>
    /// Creates the beat tracker's session once, so a machine with no usable GPU has fallen back to the CPU
    /// (see <see cref="OnnxSessionFactory.Device"/>) before the pipeline is chosen. Does nothing when the model is missing.
    /// </summary>
    public void ProbeDevice()
    {
        if (!Has(BeatThis)) return;
        try { _sessions.Create(File(BeatThis, "beat_this_final0.onnx")).Dispose(); }
        catch (Exception e) when (e is Microsoft.ML.OnnxRuntime.OnnxRuntimeException or DllNotFoundException) { /* the real run reports it */ }
    }

    private bool Exists(string id, string name) => _roots.Any(r => System.IO.File.Exists(Path.Combine(r, id, name)));

    public IBeatTracker CreateBeatTracker() => new BeatThisTracker(
        _sessions,
        File(BeatThis, "beat_this_final0.onnx"),
        File(BeatThis, "mel-filterbank.bin"));

    /// <param name="shifts">Random-shift passes (Demucs "shifts"); more passes are slower and cleaner.</param>
    public IStemSeparator CreateSeparator(string id, int shifts = 1, double overlap = 0.25) => Create(id, shifts, overlap, null);

    /// <param name="keepStems">The stems BS-RoFormer works out; null: all six.</param>
    private ChunkedSeparator Create(string id, int shifts, double overlap, string[]? keepStems) => id switch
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
            new SpectrogramSegmentModel(_sessions, File(id, "bs_roformer_sw_fp32.onnx"), keepStems),
            new ChunkingOptions(overlap, shifts)),

        DrumSep6 => new ChunkedSeparator(
            new ModelInfo(id, "DrumSep MDX23C (6 stems: kick, snare, toms, hh, ride, crash)",
                "Not stated by the authors (non-commercial use)", "https://github.com/openmirlab/mdxnet-infer"),
            new Mdx23cSegmentModel(_sessions, File(id, "drumsep_mdx23c_6stem.onnx")),
            // The authors' inference covers every sample with 4 overlapping chunks; 0.75 overlap matches that.
            new ChunkingOptions(Math.Max(overlap, 0.75), shifts)),

        _ => throw new ArgumentException($"Unknown separator '{id}'.", nameof(id)),
    };

    /// <summary>The drum-stem ensemble: each member's drums, averaged with the given weights.</summary>
    public EnsembleSeparator CreateDrumEnsemble(IReadOnlyDictionary<string, double> weights, int shifts = 1, double overlap = 0.25) => new(
        new ModelInfo("drums_ensemble", $"Drum ensemble ({string.Join(" + ", weights.Keys)})", "mixed", "AHS"),
        stems: ["drums"],
        weights.Select(w => new EnsembleMember(Create(w.Key, shifts, overlap, ["drums"]), w.Value)));

    private string File(string id, string name)
    {
        foreach (string root in _roots)
        {
            string path = Path.Combine(root, id, name);
            if (System.IO.File.Exists(path)) return path;
        }
        string first = Path.Combine(_roots.FirstOrDefault() ?? "models", id, name);
        throw new ModelMissingException(id, first);
    }
}

/// <summary>A model's file is not installed (a pack that was not downloaded, or deleted).</summary>
public sealed class ModelMissingException(string modelId, string path)
    : FileNotFoundException($"Model file for '{modelId}' is missing: {path}", path)
{
    public string ModelId { get; } = modelId;
}
