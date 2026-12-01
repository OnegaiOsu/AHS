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


public sealed record StageTiming(string Stage, double Seconds);

/// <summary>Drum and kit stems from an earlier run of the same song, to skip separation.</summary>
/// <param name="TranscribedHits">The transcriber's hits from that run too, if saved; then transcription is skipped as well.</param>
public sealed record PrecomputedStems(AudioBuffer Drums, StemSet Kit, IReadOnlyList<DrumHit>? TranscribedHits = null);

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

    /// <summary>What sample refinement did per section and lane (empty when no samples were given).</summary>
    public required IReadOnlyList<LaneRefinementReport> Refinement { get; init; }

    /// <summary>Where the drum sounds seem to change: a starting point for the user's sections.</summary>
    public required SongSections SuggestedSections { get; init; }
    public required IReadOnlyList<DrumHit> Hits { get; init; }

    /// <summary>The transcriber's hits before sample refinement and snapping (what refinement starts from).</summary>
    public required IReadOnlyList<DrumHit> TranscribedHits { get; init; }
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
    /// <param name="refinement">The song's sections, samples and fixes (refine.json); null keeps v1's hits.</param>
    /// <param name="stems">Stems saved by an earlier run of this song; when given, both separation stages are skipped.</param>
    public DrumPipelineResult Run(AudioBuffer mix, IProgress<PipelineProgress>? progress = null,
                                  RefineFile? refinement = null, PrecomputedStems? stems = null,
                                  CancellationToken cancellationToken = default)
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
            if (stems is not null) return stems.Drums;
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

        var kit = Stage(Stages[2], stageProgress => stems?.Kit
            ?? (_kitSeparator ??= _catalog.CreateSeparator(_options.KitSeparator, _options.Shifts))
                .Separate(drums, stageProgress, cancellationToken));
        if (stems is not null)
        {
            progress?.Report(new PipelineProgress(Stages[1], 1, "reused from the last run"));
            progress?.Report(new PipelineProgress(Stages[2], 1, "reused from the last run"));
        }

        var transcriptionInput = new DrumTranscriptionInput(drums, kit);
        var v1Hits = Stage(Stages[3], _ => stems?.TranscribedHits ?? _transcriber.Transcribe(transcriptionInput, cancellationToken));
        if (stems?.TranscribedHits is not null)
            progress?.Report(new PipelineProgress(Stages[3], 1, "reused from the last run"));

        var refinementReport = new List<LaneRefinementReport>();
        SongSections? suggested = null;
        var hits = Stage(Stages[4], _ =>
        {
            suggested = SectionSuggester.Suggest(beats.Grid, kit, v1Hits, mix.DurationSeconds);
            if (refinement is not { HasSamples: true }) return v1Hits;
            var (refined, report) = SampleRefinement.Refine(transcriptionInput, v1Hits,
                refinement.ToPlan(beats.Grid, mix.DurationSeconds), refinement.Corrections,
                refinement.KickPitchBank, cancellationToken: cancellationToken);
            refinementReport = report;
            return refined;
        });
        progress?.Report(new PipelineProgress(Stages[4], 1, refinementReport.Count == 0 ? "no samples given: v1 hits kept"
            : string.Join(", ", refinementReport.Select(r => $"{r.Lane} {r.V1Hits}->{r.RefinedHits}"))));

        var (alignment, snapped) = Stage(Stages[5], _ =>
        {
            // The grid check uses v1's hits: their attacks were found by the same onset rules on every song.
            var aligned = GridAligner.AlignToHits(beats.Grid, v1Hits);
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
            SuggestedSections = suggested!,
            Hits = snapped,
            TranscribedHits = v1Hits,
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
