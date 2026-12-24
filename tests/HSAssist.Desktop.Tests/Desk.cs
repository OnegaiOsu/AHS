using Avalonia.Controls;
using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Platform;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Desktop.Timeline;
using HSAssist.Plugins;
using HSAssist.Server;

namespace HSAssist.Desktop.Tests;

/// <summary>
/// The main window with a made-up project open: 64 seconds at 120 BPM, a kick, a snare and a closed hat with hits on them, and
/// MIDI tracks where a test wants some.
/// </summary>
internal sealed class Desk : Hand, IDisposable
{
    private static int _made;

    /// <param name="host">The program plug-ins run in; null: the one for the tests, which loads none.</param>
    public Desk(double width = 1500, double height = 900, int midiTracks = 0, Action<RefineFile>? project = null, string? host = null)
    {
        string home = Path.Combine(Ui.Root, $"desk{++_made}");
        Folder = Path.Combine(home, "projects", "Song");
        Studio = new Studio(AppPaths.ForInstall(Path.Combine(home, "program"), Path.Combine(home, "local"), Path.Combine(home, "documents")) with { ProjectsDir = Path.Combine(home, "projects") },
                            new PluginService { HostExe = host ?? Path.Combine(AppContext.BaseDirectory, "HSAssist.StandInHost.exe") });
        Studio.Message += (text, _, _) => Said.Add(text);
        base.Window = new MainWindow(Studio) { Width = width, Height = height };
        Window.Show();
        Ui.Pump();
        Studio.State.Session = Session(Folder, project);
        Studio.Show(new OpenJob(Project.AudioPath) { Finished = true });
        for (int i = 0; i < midiTracks; i++) Studio.Midi.Add();
        if (midiTracks > 0) Timeline.Rebuild();
        Ui.Pump(50);
    }

    public Studio Studio { get; }
    public new MainWindow Window => (MainWindow)base.Window;
    public string Folder { get; }
    public ProjectSession Project => Studio.Project!;
    public TimelinePanel Timeline => Window.ProjectView!.Timeline;
    public Editing Editing => Timeline.Editing;
    /// <summary>What the status bar has said, from the first.</summary>
    public List<string> Said { get; } = [];

    private static ProjectSession Session(string folder, Action<RefineFile>? more)
    {
        Directory.CreateDirectory(folder);
        const int rate = 8000;
        var song = new AudioBuffer(rate, [new float[rate * 64], new float[rate * 64]]);
        for (int i = 0; i < rate * 64; i++) song.Channels[0][i] = song.Channels[1][i] = (float)(0.4 * Math.Sin(i * 0.2) * Math.Exp(-(i % 4000) / 900.0));
        string file = Path.Combine(folder, "song.wav");
        AudioFile.WriteWav(file, song);
        var refine = new RefineFile
        {
            InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "snare", Type = "snare" }, new() { Id = "hat", Type = "hat", Name = "Closed hat" }],
            PlacedOnly = true, AudioHash = "test", SongPath = file,
        };
        refine.Corrections["kick"] = new LaneCorrections { Hits = [.. Enumerable.Range(0, 60).Select(i => new PlacedHit(i, 0.8))] };
        refine.Corrections["snare"] = new LaneCorrections { Hits = [.. Enumerable.Range(0, 60).Select(i => new PlacedHit(i + 0.5, 0.3))] };
        refine.Corrections["hat"] = new LaneCorrections { Hits = [.. Enumerable.Range(0, 240).Select(i => new PlacedHit(i * 0.25, i % 2 == 0 ? 0.9 : 0.2))] };
        foreach (string lane in new[] { "kick", "snare", "hat" })
        {
            string wav = Path.Combine(folder, lane + ".wav");
            float[] x = [.. Enumerable.Range(0, 2000).Select(i => (float)(0.6 * Math.Sin(i * (lane == "kick" ? 0.05 : 0.9)) * Math.Exp(-i / 300.0)))];
            AudioFile.WriteWav(wav, new AudioBuffer(44100, [x, x]));
            refine.LaneSamples[lane] = [wav];
        }
        more?.Invoke(refine);
        var grid = new BeatGrid([.. Enumerable.Range(0, 129).Select(i => i * 0.5)], 4, [new TempoSegment(0, 128, 0.5, true, 0)], 64);
        var result = new DrumPipelineResult
        {
            Mix = song, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = song, Kit = new StemSet([new("kick", song), new("snare", song)]),
            Alignment = new GridAlignment(grid, 0, 0, "test"), SuggestedSections = new(() => new SongSections([new Section(1, 32, "Song")])), TranscribedHits = [], Timings = [],
        };
        return ProjectSession.FromResult(file, folder, result, refine, new StemCache(Path.Combine(folder, "stems")));
    }

    // ---- Plug-ins (the stand-in's: there is none) ----------------------------------------------------

    /// <summary>Puts an effect on a lane, as its device "d1".</summary>
    public void AddEffect(string lane, string name, string state = "")
    {
        string file = Path.Combine(Folder, name + ".vst3");
        File.WriteAllText(file, "");
        var chains = Chains.Load(Project);
        chains.Lanes[lane] = new LaneChain([new ChainDevice("d1", file, "c", name, "", state)]);
        chains.Save(ChainEndpoints.PathOf(Project));
        Studio.Changed();
    }

    public void OpenWindow(string lane) => Done(Task.Run(() => Chains.OpenEditor(Project, Studio.Plugins, Studio.Engine, lane, "d1")), "the plug-in's window");

    /// <summary>A hand in a plug-in's window: it has these settings now (null: it does not hand them over).</summary>
    /// <param name="asked">They are told only when it is asked for them, and how (the stand-in host's Turn).</param>
    public void Turn(string lane, string? state, string? asked = null, int[]? at = null) =>
        Done(Studio.Plugins.Host.CallAsync("turn", new { key = PluginService.EditorKey(Folder, lane, "d1"), state, asked, at }, TimeSpan.FromSeconds(10)), "the turned knob");

    public static void Done(Task work, string what)
    {
        Ui.Until(() => work.IsCompleted, what, 30);
        work.GetAwaiter().GetResult();
    }

    /// <summary>A lane's effect's settings as the project's file has them.</summary>
    public string Saved(string lane) => ChainFile.Load(Path.Combine(Folder, ChainFile.DefaultName)).Of(lane).Devices[0].State;

    /// <summary>What the stand-in wrote down.</summary>
    public List<string> HostLog() => File.Exists(Path.Combine(Folder, "standin.log")) ? [.. File.ReadAllLines(Path.Combine(Folder, "standin.log"))] : [];

    /// <summary>A track's head and its track, by its key.</summary>
    public (Control Head, Border Track) Row(string key) => Timeline.RowOf(key) ?? throw new KeyNotFoundException(key);
    public double Height(string key) => Row(key).Head.Bounds.Height;

    public void Dispose()
    {
        Ui.Pump();
        Window.Close();
        Ui.Pump();
        Studio.Dispose();
    }
}
