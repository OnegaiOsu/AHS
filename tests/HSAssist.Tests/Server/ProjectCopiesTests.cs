using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>
/// Opt-in (HSASSIST_PROJECT_COPIES = a folder holding copies of projects, JSON files only): every project is
/// opened over a silent stand-in for its song, which runs the format check, the backup, the migrations and the
/// project's real files through the same code a full open does. Never point it at the originals.
/// </summary>
public sealed class ProjectCopiesTests
{
    [Fact]
    public void Every_copied_project_opens_migrates_and_saves_with_the_current_version()
    {
        if (Environment.GetEnvironmentVariable("HSASSIST_PROJECT_COPIES") is not { Length: > 0 } root) return;
        var report = new List<string>();
        int opened = 0, migrated = 0, withNotes = 0;
        foreach (string folder in Directory.GetDirectories(root).Order())
        {
            string refinePath = Path.Combine(folder, "refine.json");
            if (!File.Exists(refinePath)) { report.Add($"SKIP {Path.GetFileName(folder)}: no refine.json"); continue; }
            var refine = RefineFile.Load(refinePath);
            int before = refine.FormatVersion;
            string? backup = ProjectFormat.Prepare(folder, refine);
            var notes = ProjectFormat.MissingThings(folder, refine);
            const int rate = 4000;
            var silence = new AudioBuffer(rate, [new float[rate * 1200], new float[rate * 1200]]);
            var grid = new BeatGrid(Enumerable.Range(0, 2401).Select(i => i * 0.5).ToList(), 4, [new TempoSegment(0, 1200, 0.5, true, 0)], 1200);
            var result = new DrumPipelineResult
            {
                Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
                Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
                SuggestedSections = new(() => new SongSections([new Section(1, 8, "Song")])), TranscribedHits = [], Timings = [],
            };
            refine.AudioHash ??= "test";
            var p = ProjectSession.FromResult(Path.Combine(folder, "audio.mp3"), folder, result, refine, new StemCache(Path.Combine(folder, "stems-test")));
            Assert.Equal(ProjectFormat.Current, p.Refine.FormatVersion);
            Assert.Equal(ProjectFormat.Current, RefineFile.Load(refinePath).FormatVersion);      // saved back
            Assert.False(File.Exists(Path.Combine(folder, "ghosts.json")));
            if (before < ProjectFormat.Current) { Assert.NotNull(backup); migrated++; }
            if (notes.Count > 0) withNotes++;
            opened++;
            report.Add($"OK   {Path.GetFileName(folder),-60} v{before} -> v{p.Refine.FormatVersion}, {p.Lanes.Count} lanes, {p.Hits.Count} hits, backup {(backup is null ? "none" : Path.GetFileName(backup))}, {notes.Count} missing-file note(s)");
        }
        report.Add($"TOTAL opened {opened}, migrated with backup {migrated}, with missing-file notes {withNotes}");
        File.WriteAllLines(Path.Combine(root, "..", "project-copies-report.txt"), report);
        Assert.True(opened > 0);
    }
}

/// <summary>Opt-in (HSASSIST_FULL_OPEN = a copy of a project folder, HSASSIST_REPO = the repository whose stem cache holds its song): a real open, stems and all.</summary>
public sealed class FullOpenTests
{
    [Fact]
    public void A_copied_project_opens_through_the_app_state_with_its_real_song_and_stems()
    {
        if (Environment.GetEnvironmentVariable("HSASSIST_FULL_OPEN") is not { Length: > 0 } folder || Environment.GetEnvironmentVariable("HSASSIST_REPO") is not { Length: > 0 } repo) return;
        var state = new AppState(HSAssist.Core.Platform.AppPaths.ForRepository(repo), []);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var job = state.OpenProject(folder);
        while (!job.Finished) Thread.Sleep(100);
        Assert.True(job.Error is null, job.Error);
        var p = state.Session!;
        string line = $"full open of {Path.GetFileName(folder)}: {clock.Elapsed.TotalSeconds:0.0} s, formatVersion {p.Refine.FormatVersion}, {p.Lanes.Count} lanes, {p.Hits.Count} hits, {p.Mix.DurationSeconds:0.0} s song, {p.Kit.Names.Count} kit stems, {p.OpenNotes.Count} notes, backups: {string.Join(",", Directory.GetDirectories(Path.Combine(folder, ProjectFormat.BackupsFolder)).Select(Path.GetFileName))}";
        Assert.Equal(ProjectFormat.Current, p.Refine.FormatVersion);
        File.WriteAllText(Path.Combine(folder, "..", "..", "full-open-report.txt"), line);
    }
}
