using System.Diagnostics;
using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;

namespace HSAssist.Core.Pipeline;

/// <param name="DrumEnsemble">Separator id to weight for the drum stem; one entry means no ensemble.</param>
/// <param name="KitSeparator">Separator id that splits the drum stem into kit pieces.</param>
/// <param name="Shifts">Random-shift passes per separator (quality over speed when above 1).</param>
public sealed record DrumPipelineOptions(
    IReadOnlyDictionary<string, double> DrumEnsemble,
    string KitSeparator = ModelCatalog.DrumSep6,
    int Shifts = 1,
    QuantizeOptions? Quantize = null);

/// <summary>v2 sample-guided refinement for one song: samples per lane and the user's fixes.</summary>
/// <param name="Samples">Lane name (kick, snare, clap, hat, openhat, crash, ride, tom) to sample files.</param>
/// <param name="PitchBankSemitones">Extra pitch-shifted kick templates (for 808s), e.g. -4, -2, 2, 4.</param>
public sealed record SongRefinement(
    IReadOnlyDictionary<string, IReadOnlyList<string>> Samples,
    SongCorrections? Corrections = null,
    IReadOnlyList<double>? PitchBankSemitones = null);

public sealed record StageTiming(string Stage, double Seconds);

/// <summary>How far a pipeline stage is, from 0 to 1, with an optional detail line.</summary>
public sealed record PipelineProgress(string Stage, double Fraction, string? Detail = null);

public sealed class DrumPipelineResult
{
    public required AudioBuffer Mix { get; init; }
    public required BeatAnalysis Beats { get; init; }
    public required IReadOnlyDictionary<string, AudioBuffer> MemberDrumStems { get; init; }
    public required AudioBuffer DrumStem { get; init; }
    public required StemSet Kit { get; init; }

    /// <summary>The beat grid after it was cross-checked against the drum attacks; the MIDI uses this one.</summary>
    public required GridAlignment Alignment { get; init; }

    /// <summary>What sample refinement did per lane (empty when no samples were given).</summary>
    public required IReadOnlyList<LaneRefinementReport> Refinement { get; init; }
    public required IReadOnlyList<DrumHit> Hits { get; init; }
    public required IReadOnlyList<StageTiming> Timings { get; init; }
}

/// <summary>
/// The M0 pipeline, in order: beat grid on the full mix, drum stem (ensemble), kit split,
/// transcription, grid snapping. Models are created on first use and kept for the next song.
/// </summary>
public sealed class DrumPipeline : IDisposable
{
    private readonly ModelCatalog _catalog;
    private readonly DrumPipelineOptions _options;
    private readonly IDrumTranscriber _transcriber;
    private IBeatTracker? _beatTracker;
    private EnsembleSeparator? _drumSeparator;
    private IStemSeparator? _kitSeparator;

    public DrumPipeline(ModelCatalog catalog, DrumPipelineOptions options, IDrumTranscriber? transcriber = null)
    {
        _catalog = catalog;
        _options = options;
        _transcriber = transcriber ?? new KitOnsetTranscriber();
    }

    /// <summary>The stages <see cref="Run"/> reports, in order.</summary>
    public static readonly IReadOnlyList<string> Stages =
        ["Beat grid", "Drum stem", "Kit split", "Transcription", "Sample refinement", "Grid check and snapping"];

    /// <param name="progress">Receives each stage's progress from 0 to 1, with a detail line
    /// (such as which ensemble member is running or a finished stage's outcome).</param>
    /// <param name="refinement">Samples and fixes for this song; null keeps v1's hits.</param>
    public DrumPipelineResult Run(AudioBuffer mix, IProgress<PipelineProgress>? progress = null,
                                  SongRefinement? refinement = null, CancellationToken cancellationToken = default)
    {
        var timings = new List<StageTiming>();
        T Stage<T>(string name, Func<IProgress<double>, T> work)
        {
            progress?.Report(new PipelineProgress(name, 0));
            var timer = Stopwatch.StartNew();
            var result = work(new SyncProgress<double>(f => progress?.Report(new PipelineProgress(name, f))));
            timings.Add(new StageTiming(name, timer.Elapsed.TotalSeconds));
            progress?.Report(new PipelineProgress(name, 1));
            return result;
        }

        var beats = Stage(Stages[0], _ =>
            BeatStage.Run(_beatTracker ??= _catalog.CreateBeatTracker(), mix, cancellationToken: cancellationToken));

        var members = new Dictionary<string, AudioBuffer>();
        var drums = Stage(Stages[1], stageProgress =>
        {
            _drumSeparator ??= CreateDrumEnsemble();
            var names = _drumSeparator.Members.Select(m => m.Separator.Info.Name).ToArray();
            var detailed = new SyncProgress<double>(f =>
            {
                int member = Math.Min(names.Length - 1, (int)(f * names.Length));
                progress?.Report(new PipelineProgress(Stages[1], f, $"{names[member]} ({member + 1}/{names.Length})"));
            });
            void Keep(IStemSeparator member, StemSet stems) => members[member.Info.Id] = stems["drums"];
            _drumSeparator.MemberSeparated += Keep;
            try { return _drumSeparator.Separate(mix, detailed, cancellationToken)["drums"]; }
            finally { _drumSeparator.MemberSeparated -= Keep; }
        });

        var kit = Stage(Stages[2], stageProgress =>
            (_kitSeparator ??= _catalog.CreateSeparator(_options.KitSeparator, _options.Shifts))
                .Separate(drums, stageProgress, cancellationToken));

        var transcriptionInput = new DrumTranscriptionInput(drums, kit);
        var v1Hits = Stage(Stages[3], _ => _transcriber.Transcribe(transcriptionInput, cancellationToken));

        var refinementReport = new List<LaneRefinementReport>();
        var hits = Stage(Stages[4], _ =>
        {
            if (refinement is not { Samples.Count: > 0 }) return v1Hits;
            var (refined, report) = SampleRefinement.Refine(transcriptionInput, v1Hits, refinement.Samples, refinement.Corrections,
                refinement.PitchBankSemitones, cancellationToken: cancellationToken);
            refinementReport = report;
            return refined;
        });
        progress?.Report(new PipelineProgress(Stages[4], 1, refinementReport.Count == 0 ? "no samples given: v1 hits kept"
            : string.Join(", ", refinementReport.Select(r => $"{r.Lane} {r.V1Hits}->{r.RefinedHits}"))));

        var (alignment, snapped) = Stage(Stages[5], _ =>
        {
            var aligned = GridAligner.AlignToHits(beats.Grid, hits);
            return (aligned, GridQuantizer.Snap(hits, aligned.Grid, _options.Quantize));
        });
        progress?.Report(new PipelineProgress(Stages[5], 1, alignment.Note));

        return new DrumPipelineResult
        {
            Mix = mix,
            Beats = beats,
            MemberDrumStems = members,
            DrumStem = drums,
            Kit = kit,
            Alignment = alignment,
            Refinement = refinementReport,
            Hits = snapped,
            Timings = timings,
        };
    }

    public void Dispose()
    {
        _beatTracker?.Dispose();
        _drumSeparator?.Dispose();
        _kitSeparator?.Dispose();
        _transcriber.Dispose();
    }

    private EnsembleSeparator CreateDrumEnsemble() => _catalog.CreateDrumEnsemble(_options.DrumEnsemble, _options.Shifts);
}
