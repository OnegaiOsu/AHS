using System.Diagnostics;
using AHS.Core.Audio;
using AHS.Core.Beats;
using AHS.Core.Drums;
using AHS.Core.Pipeline;
using AHS.Core.Refinement;
using AHS.Core.Separation;
using AHS.Plugins;
using AHS.Server;

namespace AHS.Tests.Server;

/// <summary>One plug-in host after another: what is done about one is never done to the next, and none is left behind or started for nothing. The host is the stand-in.</summary>
public sealed class HostRunsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ahs-runs-" + Guid.NewGuid().ToString("N"));
    private static string StandIn => Path.Combine(AppContext.BaseDirectory, "AHS.StandInHost.exe");
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    public HostRunsTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task A_request_that_is_late_in_one_host_does_not_end_the_next()
    {
        using var host = new PluginHostClient(StandIn);
        using var held = new ManualResetEventSlim();
        using var holds = new ManualResetEventSlim();
        // The first host's reader is held up, so what waits for that host does not hear that it went.
        host.HostEvent += (name, _) => { if (name == Ops.EditorMoved) { holds.Set(); held.Wait(TimeSpan.FromSeconds(30)); } };
        try
        {
            await host.CallAsync(Ops.LiveState, null, Soon);
            var late = host.CallAsync("turn", new { key = "k", state = (string?)null, at = new[] { 1, 2 } }, TimeSpan.FromSeconds(4));
            Assert.True(holds.Wait(Soon));
            host.Terminate();
            await host.CallAsync(Ops.LiveState, null, Soon);
            Assert.Equal((true, 2), (host.Running, host.Generation));
            await Assert.ThrowsAsync<PluginHostCrashedException>(() => late.WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Equal((true, 2), (host.Running, host.Generation));
            await host.CallAsync(Ops.LiveState, null, Soon);
            Assert.Equal(2, host.Generation);
        }
        finally { held.Set(); }
        // Nor does the end of the first one's reader.
        await Task.Delay(300);
        await host.CallAsync(Ops.LiveState, null, Soon);
        Assert.Equal((true, 2), (host.Running, host.Generation));
    }

    [Theory]
    [InlineData("silent")]          // the caller gives up while it waits for the first answer
    [InlineData("refuses")]
    public async Task A_start_that_fails_leaves_no_process(string how)
    {
        // Under a name of its own, as other tests have theirs.
        string name = $"StandIn-{how}-{Guid.NewGuid():N}", exe = Path.Combine(AppContext.BaseDirectory, name + ".exe");
        File.Copy(StandIn, exe);
        try
        {
            using var host = new PluginHostClient(exe, Path.Combine(_folder, "records"));
            using var cancel = new CancellationTokenSource();
            int stops = 0;
            host.HostStopped += () => Interlocked.Increment(ref stops);
            host.HostEvent += (what, _) => { if (what == "asked") cancel.Cancel(); };
            var failed = await Record.ExceptionAsync(() => host.CallAsync(Ops.LiveState, null, Soon, cancel.Token));
            if (how == "silent") Assert.IsAssignableFrom<OperationCanceledException>(failed);
            else Assert.Equal("The plug-ins could not be started.", Assert.IsType<PluginHostCrashedException>(failed).Message);
            Assert.False(host.Running);
            Assert.True(SpinWait.SpinUntil(() => Process.GetProcessesByName(name).Length == 0, 3000), "One was left.");
            Assert.True(SpinWait.SpinUntil(() => Directory.GetFiles(Path.Combine(_folder, "records")).Length == 0, 5000), "Its record was left.");
            Assert.Equal(1, stops);
        }
        finally { Delete(exe); }
    }

    /// <summary>Windows holds a program's file for a moment after its end.</summary>
    private static void Delete(string exe)
    {
        for (int i = 0; ; i++)
            try { File.Delete(exe); return; }
            catch (Exception e) when (i < 100 && e is IOException or UnauthorizedAccessException) { Thread.Sleep(20); }
    }

    private ProjectSession Open()
    {
        const int rate = 8000;
        var silence = new AudioBuffer(rate, [new float[rate * 4], new float[rate * 4]]);
        var grid = new BeatGrid([.. Enumerable.Range(0, 9).Select(i => i * 0.5)], 4, [new TempoSegment(0, 8, 0.5, true, 0)], 4);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            TranscribedHits = [], Timings = [],
        };
        var refine = new RefineFile { InstrumentLanes = [new() { Id = "kick", Type = "kick" }], PlacedOnly = true, AudioHash = "test", FormatVersion = ProjectFormat.Current };
        return ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), _folder, result, refine, new StemCache(Path.Combine(_folder, "stems")));
    }

    private string Plugin(string name)
    {
        string file = Path.Combine(_folder, name + ".vst3");
        File.WriteAllText(file, "");
        return file;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_crash_while_a_plugin_is_added_starts_no_other_host(bool instrument)
    {
        var p = Open();
        using var plugins = new PluginService { HostExe = StandIn };
        string file = Plugin(instrument ? "Synth Fleeting" : "Fleeting");
        var crash = await Assert.ThrowsAsync<PluginHostCrashedException>(() =>
            instrument ? Chains.SetInstrument(p, plugins, "kick", file, "c") : Chains.AddDevice(p, plugins, "kick", file, "c", null));
        Assert.Contains("Exit code 0x00000003", crash.Message);
        Assert.Equal((false, 1), (plugins.Host.Running, plugins.Host.Generation));
        Assert.Empty(Chains.Read(p).Of("kick").Devices);
        Assert.Null(Chains.Read(p).Of("kick").Instrument);
    }

    [Fact]
    public async Task A_plugin_is_added_with_its_settings_and_unloaded_again()
    {
        var p = Open();
        using var plugins = new PluginService { HostExe = StandIn };
        string effect = Plugin("Echo"), synth = Plugin("Synth");
        await Chains.AddDevice(p, plugins, "kick", effect, "c", null);
        await Chains.SetInstrument(p, plugins, "kick", synth, "c");
        // One of the wrong kind is unloaded too.
        Assert.Contains("is an instrument", (await Assert.ThrowsAsync<InvalidOperationException>(() => Chains.AddDevice(p, plugins, "kick", synth, "c", null))).Message);
        Assert.Contains("is an effect", (await Assert.ThrowsAsync<InvalidOperationException>(() => Chains.SetInstrument(p, plugins, "kick", effect, "c"))).Message);
        var chain = Chains.Read(p).Of("kick");
        Assert.Equal(("Echo", "Sw=="), (Assert.Single(chain.Devices).Name, chain.Devices[0].State));
        Assert.Equal(("Synth", "Sw=="), (chain.Instrument!.Name, chain.Instrument.State));
        Assert.Equal(["loaded Echo", "unloaded Echo", "loaded Synth", "unloaded Synth", "loaded Synth", "unloaded Synth", "loaded Echo", "unloaded Echo"],
            File.ReadAllLines(Path.Combine(_folder, "standin.log")));
        Assert.Equal((true, 1), (plugins.Host.Running, plugins.Host.Generation));
    }

    // ---- How many inputs the effects have ----

    private string Log => string.Join("; ", File.Exists(Path.Combine(_folder, "standin.log")) ? File.ReadAllLines(Path.Combine(_folder, "standin.log")) : []);
    private static string Name(ProjectSession p, string lane) => Chains.Read(p).Of(lane).Key(new RenderRules())!;

    /// <summary>A project with an effect on two tracks and one with a single input on a third, and no log of how they got there.</summary>
    private async Task<(ProjectSession Project, string Echo, string Mono)> WithEffects()
    {
        var p = Open();
        string echo = Plugin("Echo"), mono = Plugin("Mono");
        using var plugins = new PluginService { HostExe = StandIn };
        await Chains.AddDevice(p, plugins, "kick", echo, "c1", null);
        await Chains.AddDevice(p, plugins, "snare", echo, "c1", null);
        await Chains.AddDevice(p, plugins, "hat", mono, "c2", null);
        plugins.Host.Dispose();
        File.Delete(Path.Combine(_folder, "standin.log"));
        return (p, echo, mono);
    }

    [Fact]
    public async Task Only_what_went_through_a_plugin_with_one_input_is_rendered_again()
    {
        var (p, _, mono) = await WithEffects();
        using var plugins = new PluginService { HostExe = StandIn };
        var before = (Name(p, "kick"), Name(p, "snare"), Name(p, "hat"));
        plugins.LearnInputs(p);
        Assert.Equal("loaded Echo; unloaded Echo; loaded Mono; unloaded Mono", Log);
        Assert.Equal((before.Item1, before.Item2), (Name(p, "kick"), Name(p, "snare")));
        Assert.NotEqual(before.Item3, Name(p, "hat"));
        Assert.False(plugins.Host.Running);                       // playback's host has nothing to do with it
        string known = Name(p, "hat");
        plugins.LearnInputs(p);                                   // each is asked once
        Assert.Equal("loaded Echo; unloaded Echo; loaded Mono; unloaded Mono", Log);
        File.SetLastWriteTimeUtc(mono, DateTime.UtcNow.AddMinutes(1));        // and once more after an update of its own
        Assert.Equal(before.Item3, Name(p, "hat"));
        plugins.LearnInputs(p);
        Assert.EndsWith("unloaded Mono; loaded Mono; unloaded Mono", Log);
        Assert.Equal(known, Name(p, "hat"));
    }

    [Theory]
    [InlineData(".falls")]
    [InlineData(".hangs")]
    public async Task A_plugin_that_does_not_say_its_inputs_keeps_the_names_and_is_asked_again(string does)
    {
        var (p, echo, _) = await WithEffects();
        using var plugins = new PluginService { HostExe = StandIn, InputsLimit = TimeSpan.FromSeconds(4) };
        await plugins.Host.CallAsync(Ops.LiveState, null, Soon);
        string before = Name(p, "kick"), hat = Name(p, "hat");
        File.WriteAllText(echo + does, "");
        plugins.LearnInputs(p);
        Assert.Equal("loaded Mono; unloaded Mono", Log);          // the others are asked all the same
        Assert.Equal(before, Name(p, "kick"));
        Assert.Null(PluginInputs.Of(echo, "c1"));
        Assert.NotEqual(hat, Name(p, "hat"));
        Assert.Equal((true, 1), (plugins.Host.Running, plugins.Host.Generation));
        File.Delete(echo + does);
        plugins.LearnInputs(p);
        Assert.Equal("loaded Mono; unloaded Mono; loaded Echo; unloaded Echo", Log);
        Assert.Equal(2, PluginInputs.Of(echo, "c1"));
    }

    [Fact]
    public async Task One_that_playback_has_is_not_loaded_again_for_it()
    {
        var (p, _, mono) = await WithEffects();
        using var plugins = new PluginService { HostExe = StandIn };
        var device = Chains.Read(p).Of("hat").Devices[0];
        await plugins.Host.CallAsync(Ops.LiveLoad, new LiveArrangement(null, [], [new LiveLane("hat", [new LiveDevice(device.Id, mono, "c2", "", false)])], [], [], 4, 10), Soon);
        string before = Name(p, "hat");
        plugins.LearnInputs(p);
        Assert.Contains("asked Mono", Log);
        Assert.DoesNotContain("loaded Mono", Log);
        Assert.Contains("loaded Echo; unloaded Echo", Log);
        Assert.NotEqual(before, Name(p, "hat"));
    }

    [Fact]
    public async Task A_cancel_ends_the_asking()
    {
        var (p, echo, _) = await WithEffects();
        using var plugins = new PluginService { HostExe = StandIn };
        File.WriteAllText(echo + ".hangs", "");
        using var cancel = new CancellationTokenSource(500);
        var took = Stopwatch.StartNew();
        Assert.ThrowsAny<OperationCanceledException>(() => plugins.LearnInputs(p, cancel.Token));
        Assert.True(took.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Null(PluginInputs.Of(echo, "c1"));
    }
}
