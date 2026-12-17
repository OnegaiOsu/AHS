using System.Diagnostics;
using HSAssist.Core.Audio;
using HSAssist.Core.Platform;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>
/// Opt-in (HSASSIST_REAL_SONG = an audio file, HSASSIST_REPO = the repository with the real models): imports a
/// 20 s clip of the song through the real models on the CPU, once with every model and once with only the
/// installed pair (HTDemucs and Beat This!), and writes the stage timings to HSASSIST_REPORT.
/// </summary>
public sealed class RealSeparationTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "hsassist-real-" + Guid.NewGuid().ToString("N"));

    public RealSeparationTests() => Directory.CreateDirectory(_work);

    public void Dispose() { try { Directory.Delete(_work, true); } catch (IOException) { } }

    private static string? Opt(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    private (string Line, ProjectSession Session) Import(AppPaths paths, string clip, string label)
    {
        var state = new AppState(paths, []);
        var clock = Stopwatch.StartNew();
        var job = state.NewProject(clip);
        while (!job.Finished) Thread.Sleep(200);
        Assert.True(job.Error is null, job.Error + " | " + string.Join(", ", job.Stages.Select(s => $"{s.Name} {s.Fraction:0.00} {s.Seconds:0.0}s {s.Detail}")));
        var stages = string.Join(", ", job.Stages.Select(s => $"{s.Name} {s.Seconds:0.0} s"));
        Assert.True(job.RanOnCpu, "the models should have run on the CPU");
        return ($"{label}: {clock.Elapsed.TotalSeconds:0.0} s total on the CPU ({stages}); kit stems: {state.Session!.Kit.Names.Count}", state.Session);
    }

    [Fact]
    public void A_real_short_song_separates_on_the_cpu_with_all_models_and_with_the_installed_pair_only()
    {
        if (Opt("HSASSIST_REAL_SONG") is not { } song || Opt("HSASSIST_REPO") is not { } repo) return;
        Assert.NotNull(Opt("HSASSIST_CPU"));
        Environment.SetEnvironmentVariable("HSASSIST_SETTINGS_DIR", Path.Combine(_work, "settings"));      // the user's own settings (separation may be off there) are not read
        var full = AudioFile.Read(song);
        int rate = full.SampleRate, start = Math.Min(30 * rate, Math.Max(0, full.Length - 20 * rate)), length = Math.Min(20 * rate, full.Length - start);
        var clip = new AudioBuffer(rate, full.Channels.Select(c => c[start..(start + length)]).ToArray());
        string clipFile = Path.Combine(_work, "clip.wav");
        AudioFile.WriteWav(clipFile, clip);
        var report = new List<string> { $"clip: {length / (double)rate:0.0} s from {Path.GetFileName(song)}" };

        string models = Path.Combine(repo, "models");
        var allModels = AppPaths.ForRepository(repo) with { CacheDir = Path.Combine(_work, "cache-all"), ProjectsDir = Path.Combine(_work, "projects-all") };
        var (allLine, all) = Import(allModels, clipFile, "every model present (on the CPU the drum stem is HTDemucs alone: BS-RoFormer runs out of memory there; DrumSep kit split)");
        report.Add(allLine);
        Assert.True(all.Kit.Names.Count > 0);

        // Only what the installer ships: the kit-split pack is absent.
        string shipped = Path.Combine(_work, "shipped-models");
        foreach (string id in new[] { "htdemucs_ft_drums", "beat_this" })
            foreach (string file in Directory.GetFiles(Path.Combine(models, id)))
            {
                Directory.CreateDirectory(Path.Combine(shipped, id));
                File.Copy(file, Path.Combine(shipped, id, Path.GetFileName(file)));
            }
        var installed = AppPaths.ForRepository(repo) with { ModelDirs = [shipped], CacheDir = Path.Combine(_work, "cache-installed"), ProjectsDir = Path.Combine(_work, "projects-installed") };
        var (pairLine, pair) = Import(installed, clipFile, "installed pair only (HTDemucs, no kit split)");
        report.Add(pairLine);
        Assert.Empty(pair.Kit.Names);
        Assert.True(pair.Drums.Length > rate);
        Assert.NotNull(pair.StemFile("drums"));      // the drum stem is cached for the overlay behind every lane

        if (Opt("HSASSIST_REPORT") is { } path) File.WriteAllLines(path, report);
        foreach (string line in report) Console.WriteLine(line);
    }
}
