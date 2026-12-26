using System.Text.Json;
using HSAssist.Core.Beats;
using HSAssist.Core.Refinement;
using HSAssist.Osu;

namespace HSAssist.Server;

/// <summary>The project's timing (osu! red lines, or the detected beats).</summary>
public sealed partial class ProjectSession
{
    // ---- Timing ---------------------------------------------------------------------------

    private static readonly JsonSerializerOptions TimingJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>
    /// Takes a planned timing with everything it moves (<see cref="TimingUpdate"/>): the files first, then what is in memory
    /// from them. When one cannot be written, those before it get their old text back and the project stays as it was.
    /// </summary>
    internal void Retime(TimingPlan plan)
    {
        BeforeEdit?.Invoke();
        lock (_gate)
        {
            string[] files = [RefinePath, MidiTracks.PathOf(this), AutomationEndpoints.PathOf(this), TimingPath];
            var before = files.ToDictionary(f => f, f => HSAssist.Core.IO.AtomicFile.Exists(f) ? HSAssist.Core.IO.AtomicFile.ReadAllText(f) : null);
            try
            {
                var refine = HSAssist.Core.Refinement.RefineFile.Parse(Refine.ToJson());
                refine.Corrections = plan.Corrections;
                refine.Sections = plan.Sections;
                refine.Save(RefinePath);
                if (before[files[1]] is not null) MidiTracks.SaveAll(this, plan.Tracks);
                if (before[files[2]] is not null) AutomationEndpoints.Change(this, file => { (file.Lanes, file.Devices) = (plan.Automation.Lanes, plan.Automation.Devices); return true; });
                HSAssist.Core.IO.AtomicFile.WriteAllText(TimingPath, JsonSerializer.Serialize(plan.Next, TimingJson));
                ReloadFromDisk();
                LastEdit = "Update the timing";
            }
            catch
            {
                foreach (var (file, text) in before)
                {
                    // Only those that were written: the one that could not be is as it was.
                    if (text == (HSAssist.Core.IO.AtomicFile.Exists(file) ? HSAssist.Core.IO.AtomicFile.ReadAllText(file) : null)) continue;
                    if (text is not null) HSAssist.Core.IO.AtomicFile.WriteAllText(file, text);
                    else File.Delete(file);
                }
                ReloadFromDisk();
                throw;
            }
        }
    }

    /// <summary>The same red lines, from another difficulty from now on.</summary>
    internal void Follow(TimingMap timing)
    {
        BeforeEdit?.Invoke();
        lock (_gate) { Timing = timing; SaveTiming(); }
    }

    /// <summary>A timing with the audio offset that puts its beats on the detected ones (as it is when that is unclear).</summary>
    internal TimingMap Estimated(TimingMap lifted) =>
        TimingScores.Fit(lifted, DetectedGrid, Mix.DurationSeconds).SuggestedOffsetMs is { } offset && Math.Abs(offset) <= 60 ? lifted with { AudioOffsetMs = offset } : lifted;

    /// <summary>osu! difficulties of the song's own mapset (matched by AudioFilename), most objects first.</summary>
    public IReadOnlyList<OsuTimingCandidate> OsuTimingCandidates() =>
        SourcePath is { } source && File.Exists(source) ? OsuTimingSource.Find(source) : [];

    private TimingMap? LoadTiming() => HSAssist.Core.IO.DamagedFile.Read(TimingPath, ParseTiming);

    /// <summary>The file's timing, null without one; a damaged file throws a <see cref="JsonException"/>, as does one without a red line.</summary>
    internal static TimingMap? ParseTiming(string path) =>
        HSAssist.Core.IO.DamagedFile.Parse<TimingMap>(path, TimingJson) is { } timing
            ? timing.RedLines is { Count: > 0 } ? timing.OsuFile is { } map ? timing with { OsuFile = HSAssist.Core.IO.PathRule.Look(map, Path.GetDirectoryName(path)!) } : timing : throw new JsonException("The timing has no red line.")
            : null;

    private void SaveTiming() => HSAssist.Core.IO.AtomicFile.WriteAllText(TimingPath, JsonSerializer.Serialize(Timing, TimingJson));

    /// <summary>
    /// A song imported from an osu! mapset takes the timing of its difficulty with the most objects,
    /// with the audio offset estimated from the detected beats (0 when the estimate is unclear).
    /// </summary>
    private TimingMap? LiftOsuTiming()
    {
        var best = OsuTimingCandidates().FirstOrDefault();
        return best is null ? null : Estimated(OsuTimingSource.Lift(best.Path));
    }

    /// <summary>A new project's sections: cut at the bookmarks of the difficulty its timing comes from, else one for the whole song.</summary>
    private List<SectionEntry> SectionsOfTheMap()
    {
        var bookmarks = Timing is { OsuFile: { } map } && File.Exists(map) ? OsuTimingSource.Bookmarks(map).Select(Timing.ToAudioSeconds) : [];
        return [.. SongSections.CutAt(bookmarks, Grid, Mix.DurationSeconds).Items.Select(s => new SectionEntry { Name = s.Name, FirstBar = s.FirstBar, LastBar = s.LastBar })];
    }
}
