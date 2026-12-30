using HSAssist.Core.Audio;
using HSAssist.Core.Beats;

namespace HSAssist.Core.Pipeline;

public sealed record BeatAnalysis(BeatActivations Activations, DetectedBeats Detected, BeatGrid Grid);

/// <summary>Step 1 of the pipeline: the beat grid, found on the full mix before anything else.</summary>
public static class BeatStage
{
    public static BeatAnalysis Run(IBeatTracker tracker, AudioBuffer audio, BeatGridOptions? options = null, CancellationToken cancellationToken = default)
    {
        var activations = tracker.Analyze(audio, cancellationToken);
        var detected = BeatPicker.Pick(activations);
        var grid = BeatGridBuilder.Build(detected, audio.DurationSeconds, options);
        return new BeatAnalysis(activations, detected, grid);
    }

    /// <summary>The mix with a click on every grid beat (higher click on bar lines).</summary>
    public static AudioBuffer RenderClicks(AudioBuffer mix, BeatGrid grid) =>
        ClickTrack.Overlay(mix, grid.BeatTimes.Select((t, i) => (t, i % grid.BeatsPerBar == 0)));
}
