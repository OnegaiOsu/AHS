using System.Diagnostics;
using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;

namespace HSAssist.Core.Pipeline;

/// <param name="DrumEnsemble">Separator id to weight for the drum stem; one entry means no ensemble.</param>
/// <param name="KitSeparator">Separator id that splits the drum stem into kit pieces; null: not installed, the drum stem stands in for every lane.</param>
/// <param name="Shifts">Random-shift passes per separator (quality over speed when above 1).</param>
public sealed record DrumPipelineOptions(
    IReadOnlyDictionary<string, double> DrumEnsemble,
    string? KitSeparator = ModelCatalog.DrumSep6,
    int Shifts = 1,
    QuantizeOptions? Quantize = null);


public sealed record StageTiming(string Stage, double Seconds);

/// <summary>Drum and kit stems from an earlier run of the same song, to skip separation.</summary>
/// <param name="TranscribedHits">The kit stems' onsets from that run too, if saved; then that stage is skipped as well.</param>
/// <param name="Grid">The checked beat grid from that run, if saved; then the beat tracker and the grid check are skipped too.</param>
public sealed record PrecomputedStems(AudioBuffer Drums, StemSet Kit, IReadOnlyList<DrumHit>? TranscribedHits = null, BeatGrid? Grid = null);

/// <summary>How far a pipeline stage is, from 0 to 1, with an optional detail line.</summary>
public sealed record PipelineProgress(string Stage, double Fraction, string? Detail = null);

public sealed class DrumPipelineResult
{
    public required AudioBuffer Mix { get; init; }
    /// <summary>The beat tracker's analysis; null when the grid came from the stem cache.</summary>
    public required BeatAnalysis? Beats { get; init; }
    public required IReadOnlyDictionary<string, AudioBuffer> MemberDrumStems { get; init; }
    public required AudioBuffer DrumStem { get; init; }
    public required StemSet Kit { get; init; }

    /// <summary>The beat grid after it was cross-checked against the drum attacks; the MIDI uses this one.</summary>
    public required GridAlignment Alignment { get; init; }

    /// <summary>Where the drum sounds seem to change: a starting point for the user's sections.</summary>
    /// <remarks>Worked out on first use (about 10 s for a 2-minute song): only a project without sections asks.</remarks>
    public required Lazy<SongSections> SuggestedSections { get; init; }

    /// <summary>
    /// The kit stems' onsets, as hits per drum lane. Not shown as hits: they check the beat grid and
    /// suggest sections. (For projects from before placed-only hits, the saved file holds the old
    /// transcription, which their one-time upgrade reads.)
    /// </summary>
    public required IReadOnlyList<DrumHit> TranscribedHits { get; init; }
    public required IReadOnlyList<StageTiming> Timings { get; init; }
}

/// <summary>
/// What opening a song runs, in order: beat grid on the full mix, drum stem (ensemble), kit split,
/// the kit stems' onsets, and the grid check against them. Hits are placed by the user, not
/// transcribed. Models are created on first use and kept for the next song.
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

    /// <summary>The kit split's model is installed: a separated song has kit stems.</summary>
    public bool SplitsKit => _options.KitSeparator is not null;

    /// <summary>The stages <see cref="Run"/> reports, in order.</summary>
    public static readonly IReadOnlyList<string> Stages =
        ["Beat grid", "Drum stem", "Kit split", "Kit onsets", "Grid check"];

    /// <param name="progress">Receives each stage's progress from 0 to 1, with a detail line
    /// (such as which ensemble member is running or a finished stage's outcome).</param>
    /// <param name="stems">Stems saved by an earlier run of this song; when given, both separation stages are skipped.</param>
    public DrumPipelineResult Run(AudioBuffer mix, IProgress<PipelineProgress>? progress = null,
                                  PrecomputedStems? stems = null,
                                  CancellationToken cancellationToken = default, bool separate = true, BeatGrid? knownGrid = null)
    {
        // Without separation (a project imported without stems): no drum or kit stems; the grid
        // check listens to the whole song's onsets instead.
        bool skip = stems is null && !separate;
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

        // A song opened before has its checked grid saved with its stems: no beat tracker (and no GPU model) needed.
        var known = stems?.Grid ?? knownGrid;
        var beats = known is null
            ? Stage(Stages[0], _ => BeatStage.Run(_beatTracker ??= _catalog.CreateBeatTracker(), mix, cancellationToken: cancellationToken))
            : null;
        if (beats is null) progress?.Report(new PipelineProgress(Stages[0], 1, "reused from the last run"));
        var trackerGrid = beats?.Grid ?? known!;

        var members = new Dictionary<string, AudioBuffer>();
        var drums = Stage(Stages[1], stageProgress =>
        {
            if (stems is not null) return stems.Drums;
            if (skip) return mix;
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

        bool noKitModel = _options.KitSeparator is null;
        var kit = Stage(Stages[2], stageProgress => stems?.Kit
            ?? (skip || noKitModel ? new StemSet([]) : (_kitSeparator ??= _catalog.CreateSeparator(_options.KitSeparator!, _options.Shifts))
                .Separate(drums, stageProgress, cancellationToken)));
        if (noKitModel && !skip && stems is null)
            progress?.Report(new PipelineProgress(Stages[2], 1, "skipped: the DrumSep model is not installed"));
        if (skip)
        {
            progress?.Report(new PipelineProgress(Stages[1], 1, "skipped: imported without stems"));
            progress?.Report(new PipelineProgress(Stages[2], 1, "skipped: imported without stems"));
        }
        if (stems is not null)
        {
            progress?.Report(new PipelineProgress(Stages[1], 1, "reused from the last run"));
            progress?.Report(new PipelineProgress(Stages[2], 1, "reused from the last run"));
        }

        var transcriptionInput = new DrumTranscriptionInput(drums, kit);
        var v1Hits = Stage(Stages[3], _ => stems?.TranscribedHits ?? _transcriber.Transcribe(transcriptionInput, cancellationToken));
        if (stems?.TranscribedHits is not null)
            progress?.Report(new PipelineProgress(Stages[3], 1, "reused from the last run"));

        var suggested = new Lazy<SongSections>(() => SectionSuggester.Suggest(trackerGrid, kit, v1Hits, mix.DurationSeconds));

        // The grid check uses the onsets: their attacks were found by the same rules on every song.
        var alignment = known is { } saved
            ? new GridAlignment(saved, 0, 0, "reused from the last run")
            : Stage(Stages[4], _ => GridAligner.AlignToHits(trackerGrid, v1Hits));
        progress?.Report(new PipelineProgress(Stages[4], 1, alignment.Note));

        return new DrumPipelineResult
        {
            Mix = mix,
            Beats = beats,
            MemberDrumStems = members,
            DrumStem = drums,
            Kit = kit,
            Alignment = alignment,
            SuggestedSections = suggested,
            TranscribedHits = v1Hits,
            Timings = timings,
        };
    }

    /// <summary>Lets go of the models (and their GPU memory) until the next song needs them.</summary>
    public void ReleaseModels()
    {
        _beatTracker?.Dispose();
        _drumSeparator?.Dispose();
        _kitSeparator?.Dispose();
        _beatTracker = null;
        _drumSeparator = null;
        _kitSeparator = null;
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
