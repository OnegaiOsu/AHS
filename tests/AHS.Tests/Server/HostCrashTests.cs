using AHS.Plugins;
using AHS.Server;

namespace AHS.Tests.Server;

/// <summary>Which plug-in a crash of the plug-in host is put down to, and what the user reads about it.</summary>
public sealed class HostCrashTests : IDisposable
{
    private static readonly DateTime At = new(2026, 12, 24, 17, 3, 44, DateTimeKind.Utc);

    private static RecordedPlugin Plugin(string name, string lane, bool loaded = true, bool window = false, int changed = 600, int windowChanged = 600) =>
        new(name, lane, "d", $@"C:\VST3\{name}.vst3", loaded, window, At.AddSeconds(-changed), At.AddSeconds(-windowChanged));

    private static HostSnapshot Record(RecordedPlugin[] plugins, HostStep step = HostStep.None, RecordedPlugin? ui = null, int message = 0, RecordedPlugin? playing = null,
                                       RecordedPlugin? rendering = null, RecordedLine[]? lines = null, params (string, string)[] cameWith) =>
        new(1234, At.AddMinutes(-20), false, plugins, new(step, ui, message), playing, rendering, lines ?? [], cameWith);

    private static HostCrash Crash(HostSnapshot? record, string errors = "", string? module = null, string? noAnswer = null, PluginStuck? stuck = null) =>
        new(At, unchecked((int)0xC0000005), noAnswer, errors, module is null ? null : new(module, $@"C:\x\{module}", 0xC0000005, 0x35948f), record, stuck);

    private static string[] Likely(HostCrash crash) => [.. crash.Likely.Select(p => p.Name)];

    // The runtime's own words about crashes there have been.
    private const string Loop = """
           at System.Windows.Forms.Application+LightThreadContext.FPushMessageLoop(Microsoft.Office.msoloop)
           at System.Windows.Forms.Application+LightThreadContext.RunMessageLoop(Microsoft.Office.msoloop, Boolean)
           at System.Windows.Forms.Application.Run()
           at AHS.PluginHost.Program.Main(System.String[])
        """;
    private const string InMessage = $"""
        UI thread: System.InvalidOperationException: One that did not end it.
           at NAudio.Vst3.Interop.IPlugView.OnSize(NAudio.Vst3.Interop.ViewRect ByRef)
        Fatal error.
        0xC0000005
           at Windows.Win32.PInvoke.DispatchMessage(Windows.Win32.UI.WindowsAndMessaging.MSG*)
        {Loop}
        """;
    private const string BetweenMessages = $"""
        Fatal error.
        0xC0000005
           at Windows.Win32.PInvokeCore.PeekMessage(Windows.Win32.UI.WindowsAndMessaging.MSG*, Windows.Win32.Foundation.HWND, UInt32, UInt32, Windows.Win32.UI.WindowsAndMessaging.PEEK_MESSAGE_REMOVE_TYPE)
        {Loop}
        """;
    private const string ClosingWindow = $"""
        Fatal error.
        0xC0000005
           at <NAudio_Vst3_Interop_IPlugView>F03DBB59__InterfaceImplementation.global::NAudio.Vst3.Interop.IPlugView.Removed()
           at NAudio.Vst3.Vst3PluginView.Detach()
           at AHS.PluginHost.EditorWindow.OnFormClosed(System.Windows.Forms.FormClosedEventArgs)
           at Windows.Win32.PInvoke.DispatchMessage(Windows.Win32.UI.WindowsAndMessaging.MSG*)
        {Loop}
        """;
    private const string InAudio = """
        Fatal error.
        0xC0000005
           at NAudio.Vst3.Vst3Plugin.RunBlock(Int32)
           at NAudio.Vst3.Vst3Plugin.ProcessStereo(System.Span`1<Single>, System.Span`1<Single>, Int32, Boolean)
           at AHS.PluginHost.Live.LiveMixer.RunDevice(AHS.PluginHost.Live.LiveChainDevice, Single[], Single[], Int32, Boolean)
        """;
    /// <summary>In our own part of the audio thread, right after a plug-in, whose types its calls name.</summary>
    private const string BesideAudio = """
        Fatal error.
        0xC0000005
           at AHS.PluginHost.Live.LiveMixer.Levels(NAudio.Vst3.Vst3Plugin, Single[], Single[])
           at AHS.PluginHost.Live.LiveMixer.RunDevice(AHS.PluginHost.Live.LiveChainDevice, Single[], Single[], Int32, Boolean)
        """;

    [Fact]
    public void A_crash_in_a_plugins_own_file_is_that_plugins()
    {
        var chroma = Plugin("Chroma", "a");
        var crash = Crash(Record([Plugin("Serum2", "b"), chroma], HostStep.Message, Plugin("Serum2", "b")), InMessage, "Chroma.vst3");
        Assert.Equal(["Chroma"], Likely(crash));
        Assert.True(crash.Sure);
        Assert.Equal("Chroma (Lead) crashed.", crash.Say(_ => "Lead"));
    }

    [Fact]
    public void So_is_one_in_a_file_it_brought_also_when_that_was_gone_already()
    {
        var strum = Plugin("Strum", "a", loaded: false, changed: 2);
        var record = Record([Plugin("Serum2", "b"), strum], cameWith: [("Strum Shared.bin", strum.Path)]);
        Assert.Equal(["Strum"], Likely(Crash(record, module: "Strum Shared.bin")));
        Assert.Equal(["Strum"], Likely(Crash(record, module: "Strum Shared.bin_unloaded")));
        Assert.True(Crash(record, module: "Strum Shared.bin_unloaded").Sure);
    }

    [Fact]
    public void With_the_same_plugin_on_two_tracks_the_one_that_ran_is_meant()
    {
        RecordedPlugin one = Plugin("Serum2", "a"), two = Plugin("Serum2", "b");
        Assert.Equal([two], Crash(Record([one, two], playing: two), InAudio, "Serum2.vst3").Likely);
        Assert.Equal([one, two], Crash(Record([one, two]), InAudio, "Serum2.vst3").Likely);
    }

    [Fact]
    public void A_crash_somewhere_else_goes_to_the_plugin_the_thread_was_in()
    {
        RecordedPlugin synth = Plugin("Serum2", "a", window: true), eq = Plugin("Pro-Q 3", "b");
        var record = Record([synth, eq], HostStep.Message, synth, 0x0113, playing: eq);
        Assert.Equal(["Serum2"], Likely(Crash(record, InMessage, "coreclr.dll")));
        Assert.Equal(["Pro-Q 3"], Likely(Crash(record, InAudio, "coreclr.dll")));
        // On a thread of a plug-in's own nothing says which: whatever ran is named.
        Assert.Equal(["Serum2", "Pro-Q 3"], Likely(Crash(record, "", "ntdll.dll")));
        Assert.False(Crash(record, InMessage, "coreclr.dll").Sure);
        Assert.Equal("A plug-in crashed, most likely Serum2 (a) or Pro-Q 3 (b).", Crash(record, "", "ntdll.dll").Say(lane => lane));
    }

    [Fact]
    public void In_a_call_into_a_plugin_it_is_that_one_whatever_Windows_says()
    {
        RecordedPlugin synth = Plugin("Serum2", "a", window: true), eq = Plugin("Pro-Q 3", "b");
        var closing = Crash(Record([synth, eq], HostStep.CloseWindow, synth, playing: eq), ClosingWindow, "coreclr.dll");
        Assert.Equal("Serum2 (a) crashed.", closing.Say(lane => lane));
        Assert.Equal("Pro-Q 3 (b) crashed.", Crash(Record([synth, eq], HostStep.Message, synth, playing: eq), InAudio, "coreclr.dll").Say(lane => lane));
        Assert.Equal("A plug-in crashed, most likely Pro-Q 3 (b).", Crash(Record([synth, eq], playing: eq), BesideAudio, "coreclr.dll").Say(lane => lane));
        // Ended by the app while it was in one: that is no crash of it.
        Assert.False(Crash(Record([synth, eq], HostStep.CloseWindow, synth), ClosingWindow, noAnswer: "liveState went unanswered for 10 s").Sure);
    }

    [Fact]
    public void Between_two_messages_the_last_one_says_nothing_but_the_windows_do()
    {
        RecordedPlugin eq = Plugin("Pro-Q 3", "b", window: true), closed = Plugin("Saturn 2", "c", windowChanged: 3), quiet = Plugin("Serum2", "a");
        var record = Record([quiet, eq, closed], HostStep.Message, eq, 0x0113);
        Assert.Equal(["Pro-Q 3", "Saturn 2"], Likely(Crash(record, BetweenMessages, "dxgi.dll_unloaded")));
    }

    [Fact]
    public void A_plugin_just_removed_counts_and_one_removed_long_ago_does_not()
    {
        var record = Record([Plugin("Serum2", "a"), Plugin("Gone now", "b", loaded: false, changed: 4), Plugin("Gone before", "c", loaded: false, changed: 40)]);
        Assert.Equal(["Gone now"], Likely(Crash(record, BetweenMessages, "ntdll.dll")));
    }

    [Fact]
    public void Without_any_sign_it_was_one_of_those_loaded()
    {
        var few = Record([Plugin("Serum2", "a"), Plugin("Pro-Q 3", "b")]);
        Assert.Equal("A plug-in crashed, most likely Serum2 (a) or Pro-Q 3 (b).", Crash(few).Say(lane => lane));
        var many = Record([.. Enumerable.Range(0, 9).Select(i => Plugin($"p{i}", "a"))]);
        Assert.Equal("A plug-in crashed, one of 9.", Crash(many).Say(lane => lane));
        Assert.Equal("The plug-in process crashed with no plug-in loaded.", Crash(Record([])).Say(lane => lane));
        Assert.Equal("The plug-in process crashed.", Crash(null).Say(lane => lane));
    }

    [Fact]
    public void A_host_that_was_ended_because_it_hung_names_what_its_window_thread_was_in()
    {
        RecordedPlugin synth = Plugin("Serum2", "a"), eq = Plugin("Pro-Q 3", "b");
        var crash = Crash(Record([synth, eq], HostStep.SettingsOut, synth, playing: eq), noAnswer: "editorState went unanswered for 10 s");
        Assert.Equal("A plug-in stopped responding and was ended, most likely Serum2 (Lead).", crash.Say(_ => "Lead"));
        Assert.Contains("editorState went unanswered for 10 s", crash.Report("1.0", _ => "Lead"));
    }

    [Theory]
    [InlineData(StuckIn.Playback, "Pro-Q 3 (Lead) stopped responding and was ended.")]
    [InlineData(StuckIn.Render, "Saturn 2 (Lead) stopped responding and was ended.")]
    [InlineData(StuckIn.Window, "Serum2 (Lead) stopped responding and was ended.")]
    public void One_that_hangs_is_named_whatever_the_others_were_doing(StuckIn where, string said)
    {
        RecordedPlugin synth = Plugin("Serum2", "a", window: true), eq = Plugin("Pro-Q 3", "b"), drive = Plugin("Saturn 2", "c");
        var crash = Crash(Record([synth, eq, drive], HostStep.SettingsOut, synth, playing: eq, rendering: drive), noAnswer: "a block of sound had not ended after 5 s", stuck: new(where, 5));
        Assert.Equal((said, true), (crash.Say(_ => "Lead"), crash.Sure));
    }

    [Fact]
    public void A_render_beside_playback_names_the_plugin_it_was_in()
    {
        RecordedPlugin synth = Plugin("Serum2", "a"), eq = Plugin("Pro-Q 3", "b");
        Assert.Equal(["Pro-Q 3"], Likely(Crash(Record([synth, eq], playing: synth, rendering: eq), "Fatal error.\n0xC0000005\n   at AHS.PluginHost.Live.LiveMixer.RunDevice()\n   at AHS.PluginHost.Program.Main(System.String[])")));
    }

    [Fact]
    public void A_plugin_on_several_tracks_is_named_once()
    {
        RecordedPlugin[] all = [Plugin("Serum2", "Lead"), Plugin("Serum2", "Bass"), Plugin("Pro-Q 3", "Main"), Plugin("Saturn 2", "")];
        Assert.Equal("Serum2 (Lead, Bass), Pro-Q 3 (Main) or Saturn 2", HostCrash.Names(all, lane => lane));
    }

    [Fact]
    public void The_report_says_what_ran_what_was_open_and_what_came_last()
    {
        RecordedPlugin synth = Plugin("Serum2", "midi:m1", window: true, windowChanged: 5), eq = Plugin("Pro-Q 3", "main");
        var record = Record([synth, eq], HostStep.Message, synth, 0x000F, playing: eq,
                            lines: [new(At.AddSeconds(-6), 812, 1, HostStep.Load, "midi:m1", "Serum2", 900), new(At.AddSeconds(-5), 40, 3, HostStep.None, "", "liveLoad", 1200), new(At.AddSeconds(-1), null, 1, HostStep.OpenWindow, "midi:m1", "Serum2", 1210)]);
        string report = Crash(record, InMessage, "coreclr.dll").Report("0.2.1-alpha", lane => lane == "main" ? "Main" : "Lead");
        foreach (string part in new[]
        {
            "AHS 0.2.1-alpha", "A plug-in crashed, most likely Serum2 (Lead).", "exit code 0xC0000005 (it used memory that is not its own)", "coreclr.dll at 0x35948F", "does not say which",
            "windows and requests: Serum2 (Lead), message 0x000F for its window", "playback: in Pro-Q 3 (Main)", @"Pro-Q 3 (Main), C:\VST3\Pro-Q 3.vst3",
            "Serum2 (Lead): loading, 812 ms", "liveLoad, 3 times, 40 ms", "Serum2 (Lead): window opening, not finished", "DispatchMessage",
        }) Assert.Contains(part, report);
    }

    [Fact]
    public void Windows_own_entry_is_found_by_its_process()
    {
        const string events = """
            <Events>
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Application Error'/><EventID>1000</EventID></System><EventData><Data Name='AppName'>Other.exe</Data><Data Name='AppVersion'>1.0.0.0</Data><Data Name='AppTimeStamp'>6aff0000</Data><Data Name='ModuleName'>KERNELBASE.dll</Data><Data Name='ModuleVersion'>1</Data><Data Name='ModuleTimeStamp'>eaf98532</Data><Data Name='ExceptionCode'>e0434352</Data><Data Name='FaultingOffset'>00000000000c56ca</Data><Data Name='ProcessId'>0x2450</Data><Data Name='ProcessCreationTime'>0x1dd93c538d6b1e9</Data><Data Name='AppPath'>X:\Other.exe</Data><Data Name='ModulePath'>C:\WINDOWS\System32\KERNELBASE.dll</Data><Data Name='IntegratorReportId'>e8ba</Data></EventData></Event>
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Application Error'/><EventID>1000</EventID></System><EventData><Data>AHS.PluginHost.exe</Data><Data>0.2.0.0</Data><Data>6aff0000</Data><Data>dxgi.dll_unloaded</Data><Data>10.0</Data><Data>8bbaf764</Data><Data>c0000005</Data><Data>000000000003fcb0</Data><Data>0x3b44</Data><Data>0x1dd938b4d41fe49</Data><Data>D:\AHS.PluginHost.exe</Data><Data>dxgi.dll</Data></EventData></Event>
            </Events>
            """;
        Assert.Equal(new WindowsCrash("dxgi.dll_unloaded", "dxgi.dll", 0xC0000005, 0x3fcb0), WindowsCrash.Find(events, 0x3b44));
        Assert.Equal("KERNELBASE.dll", WindowsCrash.Find(events, 0x2450)!.Module);
        Assert.Null(WindowsCrash.Find(events, 1));
        Assert.Null(WindowsCrash.Find("", 1));
        Assert.Null(WindowsCrash.Find("<Events>\n</Events>", 1));
    }

    // ---- A host of its own that goes down ---------------------------------------------------------

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"ahs-crash-{Guid.NewGuid():N}");
    private string Records => Path.Combine(_folder, "records");
    private static string StandIn => Path.Combine(AppContext.BaseDirectory, "AHS.StandInHost.exe");

    public void Dispose() { try { Directory.Delete(_folder, recursive: true); } catch (DirectoryNotFoundException) { } }

    private LiveArrangement With(params (string Lane, string Plugin)[] plugins)
    {
        Directory.CreateDirectory(_folder);
        return new(null, [], [.. plugins.Select(p => new LiveLane(p.Lane, [new LiveDevice("d", Path.Combine(_folder, p.Plugin + ".vst3"), "id", "", false)]))], [], [], 4, 10);
    }

    [Fact]
    public async Task A_host_that_goes_down_is_told_about_once_with_what_it_had_loaded()
    {
        using var host = new PluginHostClient(StandIn, Records);
        var crashes = new System.Collections.Concurrent.BlockingCollection<HostCrash>();
        int stops = 0;
        host.HostStopped += () => Interlocked.Increment(ref stops);
        host.HostCrashed += crashes.Add;
        await host.CallAsync(Ops.LiveLoad, With(("kick", "Saturn"), ("main", "Limiter")), TimeSpan.FromSeconds(10));
        Assert.Single(Directory.GetFiles(Records));
        await Assert.ThrowsAsync<PluginHostCrashedException>(() => host.CallAsync(Ops.DebugCrash, null, TimeSpan.FromSeconds(10)));
        Assert.True(crashes.TryTake(out var crash, TimeSpan.FromSeconds(10)));
        Assert.Equal((3, null), (crash.ExitCode, crash.NoAnswer));
        Assert.Equal(["Saturn", "Limiter"], Likely(crash));

        // The next request has a new host, with a record of its own; the old one is cleared away.
        await host.CallAsync(Ops.LiveState, null, TimeSpan.FromSeconds(10));
        Assert.True(host.Running);
        SpinWait.SpinUntil(() => Directory.GetFiles(Records).Length == 1, 5000);
        Assert.Single(Directory.GetFiles(Records));
        host.Dispose();
        Assert.False(crashes.TryTake(out _, 1500));          // closing is no crash
        Assert.Equal(2, stops);
        Assert.Empty(Directory.GetFiles(Records));
    }

    [Theory]
    [InlineData("sound", "a block of sound had not ended after 5 s", "playback: in Limiter (main)")]
    [InlineData("remove", "a plug-in had not come back from a call after 10 s", "windows and requests: Limiter (main), being removed")]
    public async Task One_that_hangs_is_ended_and_the_next_request_has_another(string where, string why, string doing)
    {
        using var host = new PluginHostClient(StandIn, Records);
        var crashes = new System.Collections.Concurrent.BlockingCollection<HostCrash>();
        host.HostCrashed += crashes.Add;
        await host.CallAsync(Ops.LiveLoad, With(("kick", "Saturn"), ("main", "Limiter")), TimeSpan.FromSeconds(10));
        // A request that waits for the plug-in ends with it, long before its own time is up. The host answers all the others.
        var waiting = host.CallAsync("hang", new { key = "main/d", @in = where }, TimeSpan.FromSeconds(60));
        await Assert.ThrowsAsync<PluginHostCrashedException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(crashes.TryTake(out var crash, TimeSpan.FromSeconds(10)));
        Assert.Equal(("Limiter (main) stopped responding and was ended.", true), (crash.Say(lane => lane), crash.Sure));
        string report = crash.Report("1.0", lane => lane);
        Assert.Contains(why, report);
        Assert.Contains(doing, report);
        await host.CallAsync(Ops.LiveState, null, TimeSpan.FromSeconds(10));
        Assert.Equal((true, 2), (host.Running, host.Generation));
    }

    [Fact]
    public async Task One_that_is_stopped_on_purpose_is_no_crash()
    {
        using var host = new PluginHostClient(StandIn, Records);
        bool crashed = false;
        host.HostCrashed += _ => crashed = true;
        await host.CallAsync(Ops.LiveLoad, With(("kick", "Saturn")), TimeSpan.FromSeconds(10));
        host.Terminate();
        await Task.Delay(1000);
        Assert.False(crashed);
    }

    [Fact]
    public async Task Nothing_starts_a_host_after_the_end()
    {
        var plugins = new PluginService { HostExe = StandIn };
        await plugins.Host.CallAsync(Ops.LiveState, null, TimeSpan.FromSeconds(10));
        plugins.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => plugins.Host.CallAsync(Ops.LiveState, null, TimeSpan.FromSeconds(10)));
        Assert.Equal((false, 1), (plugins.Host.Running, plugins.Host.Generation));

        // Closed just as one starts: whichever comes first, none is left running. Under a name of its own, as other tests have theirs.
        string name = $"StandIn-{Guid.NewGuid():N}", exe = Path.Combine(AppContext.BaseDirectory, name + ".exe");
        File.Copy(StandIn, exe);
        try
        {
            for (int i = 0; i < 8; i++)
            {
                var host = new PluginHostClient(exe);
                var call = Task.Run(() => host.CallAsync(Ops.LiveState, null, TimeSpan.FromSeconds(10)));
                await Task.Delay(i * 12);
                host.Dispose();
                await Task.WhenAny(call);
                Assert.False(host.Running);
                Assert.True(SpinWait.SpinUntil(() => System.Diagnostics.Process.GetProcessesByName(name).Length == 0, 3000), $"One was left after {i * 12} ms.");
            }
        }
        finally { File.Delete(exe); }
    }

    [Fact]
    public async Task Records_of_hosts_whose_app_is_gone_are_cleared_away()
    {
        Directory.CreateDirectory(Records);
        // No process has this number: they are multiples of four.
        string left = Path.Combine(Records, $"ahs-plugins-4001-x{HostRecord.Extension}"), old = Path.Combine(Records, $"hsassist-plugins-4001-x{HostRecord.Extension}"), other = Path.Combine(Records, "notes.txt");
        File.WriteAllText(left, "");
        File.WriteAllText(old, "");        // of 0.2.3
        File.WriteAllText(other, "");
        using var host = new PluginHostClient(StandIn, Records);
        await host.CallAsync(Ops.LiveState, null, TimeSpan.FromSeconds(10));
        if (Environment.GetEnvironmentVariable("AHS_MEASURED") is { Length: > 0 } file)
        {
            string who = "nobody";
            try { using var it = System.Diagnostics.Process.GetProcessById(4001); who = $"{it.ProcessName}, id 4000 is there: {System.Diagnostics.Process.GetProcesses().Any(x => x.Id == 4000)}"; } catch (ArgumentException) { }
            File.AppendAllText(file + ".records.txt", $"left there {File.Exists(left)}, old there {File.Exists(old)}, 4001 is {who}\n");
        }
        Assert.False(File.Exists(left));
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(other));
    }
}
