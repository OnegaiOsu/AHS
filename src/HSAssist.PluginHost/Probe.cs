using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using HSAssist.Plugins;
using HSAssist.PluginHost.Live;
using NAudio.Vst3;

namespace HSAssist.PluginHost;

/// <summary>
/// A headless probe for a VST3 plug-in, run from the host's own exe:
///   HSAssist.PluginHost --probe &lt;vst3 path&gt; [--class &lt;classId&gt;] [--matrix [filter]] [--rate 48000]
/// It prints (console and %LOCALAPPDATA%\HSAssist\logs\probe-*.log) the plug-in's buses, what the host activated,
/// its view size, parameter count, latency and whether it is an instrument; then renders a held note (60) and a
/// short drum-like note (36, 100 ms) and prints the peak level over time. With --matrix it repeats that for a set of
/// variants (process mode, note ids, event channel, event flags, warm-up, transport state, block size).
/// Plug-ins are created on the main thread (STA, with a message pump, as in the host); processing runs on a worker
/// thread, as the audio callback does.
/// </summary>
internal static class Probe
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);

    private sealed record Variant(string Name, Vst3PluginOptions Options, int Block = 512, double Warm = 0, int[]? Channels = null, bool Quick16 = true);

    private sealed record Outcome(string Name, double HeldDb, double ReleaseDb, double DrumDb, double HeldLatencyMs, double DrumLatencyMs,
                                  double AvgBlockUs, double MaxBlockUs, double BudgetUs, string Windows, string? Error);

    public static int Run(string[] args)
    {
        AttachConsole(-1);
        HostLog.Enabled = true;
        HostLog.Console = true;
        HostLog.Open("probe");
        string? path = Arg(args, "--probe");
        if (path is null || !(File.Exists(path) || Directory.Exists(path)))
        {
            HostLog.Line("Usage: HSAssist.PluginHost --probe <vst3 path> [--class <classId>] [--matrix [filter]] [--rate 48000] [--live <arrangement.json>] [--editor]");
            return 2;
        }
        ApplicationConfiguration.Initialize();
        int rate = int.TryParse(Arg(args, "--rate"), out int r) ? r : 48000;
        HostLog.Line($"probe {path}  (log: {HostLog.Path})");
        try
        {
            using var module = Vst3Module.Load(PluginScanner.Binary(path));
            var classes = module.GetClasses();
            foreach (var c in classes)
                HostLog.Line($"class: {c.Name} | {c.Category} | {c.SubCategories} | {c.ClassId} | instrument={c.IsInstrument} effect={c.IsEffect}");
            string? wanted = Arg(args, "--class");
            var cls = classes.FirstOrDefault(c => c.IsAudioModule && (wanted is null || string.Equals(c.ClassId.ToString(), wanted, StringComparison.OrdinalIgnoreCase)))
                      ?? throw new InvalidOperationException("No audio module class found.");
            HostLog.Line($"using {cls.Name} ({cls.ClassId})");
            Describe(module, cls, rate, !args.Contains("--noview"));
            if (args.Contains("--editor")) EditorProbe(module, cls, rate);
            if (Arg(args, "--live") is { } midi)
                LiveProbe(path, cls, midi, Arg(args, "--track") ?? "m2", double.TryParse(Arg(args, "--seconds"), out double sec) ? sec : 20, Arg(args, "--variant"), args.Contains("--trace"));
            int at = Array.IndexOf(args, "--matrix");
            if (at >= 0)
            {
                string? filter = at + 1 < args.Length && !args[at + 1].StartsWith("--") ? args[at + 1] : null;
                Matrix(module, cls, rate, filter);
            }
            else if (!args.Contains("--info") && !args.Contains("--editor") && !cls.IsInstrument)
            {
                RenderEffect(module, cls, rate, "default", new Vst3PluginOptions());
                RenderEffect(module, cls, rate, "live-options", Vst3PluginOptions.Live);
            }
            else if (!args.Contains("--info") && !args.Contains("--editor") && cls.IsInstrument)
            {
                var baseline = Render(module, cls, rate, new Variant("default", new Vst3PluginOptions()));
                Print(baseline);
                var live = Render(module, cls, rate, new Variant("live-options", Vst3PluginOptions.Live));
                Print(live);
            }
        }
        catch (Exception e)
        {
            HostLog.Line($"probe failed: {e}");
            return 1;
        }
        HostLog.Line($"done. log: {HostLog.Path}");
        return 0;
    }

    private static string? Arg(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static void Describe(Vst3Module module, Vst3ClassInfo cls, int rate, bool view)
    {
        var watch = Stopwatch.StartNew();
        var restarts = new List<string>();
        using var plugin = module.CreatePlugin(cls, rate, 512, new Vst3PluginOptions());
        plugin.RestartRequested += (_, flags) => { lock (restarts) restarts.Add($"0x{flags:X}"); };
        HostLog.Line($"created in {watch.ElapsedMilliseconds} ms");
        BusPatch.Apply(plugin);
        HostLog.Line($"instrument={plugin.IsInstrument}  in={plugin.InputChannelCount}ch out={plugin.OutputChannelCount}ch  latency={plugin.LatencySamples} tail={plugin.TailSamples}");
        HostLog.Line($"parameters={plugin.Parameters.Count}  separateController={plugin.HasSeparateController}  programLists={plugin.ProgramLists.Count} units={plugin.Units.Count}  programChange={plugin.SupportsProgramChange}  midiCC={plugin.SupportsMidiControllers}");
        HostLog.Line($"processContextRequirements=0x{plugin.ProcessContextRequirements:X}");
        foreach (var bus in plugin.DescribeBuses())
            HostLog.Line($"bus: {bus.Media,-5} {bus.Direction,-6} #{bus.Index} '{bus.Name}' {bus.Channels}ch {(bus.Main ? "main" : "aux")} defaultActive={bus.DefaultActive} hostActivated={bus.HostActivated}");
        // Some plug-ins ask for restarts while they settle (after loading a patch, a moment after start-up).
        var settle = Stopwatch.StartNew();
        var input = new float[512 * Math.Max(1, plugin.InputChannelCount)];
        var output = new float[512 * Math.Max(1, plugin.OutputChannelCount)];
        while (settle.ElapsedMilliseconds < 1500) { plugin.Process(input, output, 512); Application.DoEvents(); Thread.Sleep(10); }
        lock (restarts) HostLog.Line($"restartComponent requests so far (RestartFlags): {(restarts.Count == 0 ? "none" : string.Join(", ", restarts))}");
        if (!view) return;
        using var editor = plugin.CreateView();
        if (editor is null) { HostLog.Line("view: none"); return; }
        var size = editor.GetSize();
        HostLog.Line($"view (not attached): getSize={size.Width}x{size.Height} canResize={editor.CanResize()}");
    }

    /// <summary>Opens the plug-in's editor in a real window and logs every size it asks for (see EditorWindow).</summary>
    private static void EditorProbe(Vst3Module module, Vst3ClassInfo cls, int rate)
    {
        using var plugin = module.CreatePlugin(cls, rate, 512, new Vst3PluginOptions());
        BusPatch.Apply(plugin);
        using var window = new EditorWindow(new OpenEditorArgs("probe", "", cls.ClassId.ToString() ?? "", "", cls.Name ?? "probe", 0), plugin);
        bool ok = window.Open();
        HostLog.Line($"editor opened={ok}");
        var end = Stopwatch.StartNew();
        int next = 500;
        while (end.ElapsedMilliseconds < 6000)
        {
            Application.DoEvents(); Thread.Sleep(10);
            if (end.ElapsedMilliseconds >= next) { HostLog.Line($"editor at {next} ms: {window.Describe()}"); next *= 2; }
        }
        // A click on the plug-in's own tabs (Zenology's EDIT and BROWSE pages are bigger than BASIC): it asks the host for a new size.
        foreach (var (label, x, y) in new[] { ("EDIT", 262, 21), ("BROWSE", 140, 21), ("FX", 330, 21), ("BASIC", 200, 21) })
        {
            window.ClickPlugin(x, y);
            var settle = Stopwatch.StartNew();
            while (settle.ElapsedMilliseconds < 1500) { Application.DoEvents(); Thread.Sleep(10); }
            HostLog.Line($"editor after clicking {label} at ({x},{y}): {window.Describe()}");
        }
        foreach (int dpi in new[] { 120, 144, 96 })
        {
            window.ApplyDpi(dpi);
            var settle = Stopwatch.StartNew();
            while (settle.ElapsedMilliseconds < 1000) { Application.DoEvents(); Thread.Sleep(10); }
            HostLog.Line($"editor after SetContentScaleFactor({dpi / 96.0:0.00}): {window.Describe()}");
        }
        string png = Path.Combine(Path.GetDirectoryName(HostLog.Path!)!, $"editor-{Path.GetFileNameWithoutExtension(HostLog.Path!)}-{cls.Name}.png");
        window.Snapshot(png);
        HostLog.Line($"editor after 6 s: {window.Describe()}; screenshot {png}");
        window.Close();
    }

    /// <summary>
    /// The live path as the app uses it: an arrangement of hits (a MIDI track's notes from a project's midi.json, read only)
    /// on a lane whose instrument is this plug-in, played through <see cref="LiveMixer"/> in 480-frame callbacks paced in
    /// real time. Logs what the plug-in was given per block and what came out.
    /// </summary>
    private static void LiveProbe(string pluginPath, Vst3ClassInfo cls, string midiFile, string trackId, double seconds, string? only, bool trace)
    {
        var doc = JsonNode.Parse(File.ReadAllText(midiFile))!;
        var track = doc["tracks"]!.AsArray().First(t => (string?)t!["id"] == trackId)!;
        var hits = new List<LiveHit>();
        foreach (var clip in track["clips"]!.AsArray())
        {
            double start = (double)clip!["start"]!;
            foreach (var n in clip["notes"]!.AsArray())
                hits.Add(new LiveHit(start + (double)n!["time"]!, 0, null, 0, 0, 1, 1, 1, (float)(double)n["velocity"]!, null, (int)n["pitch"]!, (double)n["length"]!));
        }
        hits = [.. hits.OrderBy(h => h.Time)];
        const double from = 1.9;
        HostLog.Line($"live probe: track {trackId}, {hits.Count} notes, playing {from}..{from + seconds} s ({hits.Count(h => h.Time >= from && h.Time < from + seconds)} in range)");
        var variants = new (string Name, Func<bool, Vst3PluginOptions>? Options)[]
        {
            ("baseline: 3.3.0 scheduling, offline mode", _ => new Vst3PluginOptions { LegacyScheduleReplay = true }),
            ("fixed scheduling, offline mode", _ => new Vst3PluginOptions()),
            ("fixed scheduling, realtime mode", _ => new Vst3PluginOptions { ProcessMode = Vst3ProcessMode.Realtime }),
            ("live options (realtime, ids, playing, output lists)", _ => Vst3PluginOptions.Live),
            ("host default (what the app's engine does)", null),
        };
        using var ui = new Control();
        ui.CreateControl();
        foreach (var (name, options) in variants)
        {
            if (only is not null && !name.Contains(only, StringComparison.OrdinalIgnoreCase)) continue;
            LiveEngine.OptionsOverride = options;
            using var engine = new LiveEngine(ui);
            engine.Open(new LiveOutput("offline"));
            var lane = new LiveLane("lane0", [], new LiveDevice("instrument", pluginPath, cls.ClassId.ToString() ?? "", "", false), 60, 0.25);
            var load = Stopwatch.StartNew();
            engine.Load(new LiveArrangement(null, [], [lane], hits, [], 4, from + seconds + 2));
            HostLog.Line($"[{name}] loaded in {load.ElapsedMilliseconds} ms");
            var plugin = engine.InstanceOf("lane0", "instrument")!;
            var mixer = engine.MixerForProbe;
            int rate = mixer.Rate, callback = 480;
            var delivered = new List<(long At, int Type, int Pitch, int Channel, int NoteId, int Offset, int Flags)>();
            int blocksWithEvents = 0, maxPerBlock = 0, over16 = 0;
            var perBlock = new List<int>();
            plugin.BlockObserver = (start, n, events, count) =>
            {
                for (int i = 0; i < count; i++) delivered.Add((start + events[i].SampleOffset, events[i].Type, events[i].Pitch, events[i].Channel, events[i].NoteId, events[i].SampleOffset, events[i].Flags));
                if (count > 0) { blocksWithEvents++; maxPerBlock = Math.Max(maxPerBlock, count); if (count > 16) over16++; perBlock.Add(count); }
            };
            long total = (long)(seconds * rate);
            var output = new float[total * 2 + callback * 2];
            long processed = 0;
            var worker = new Thread(() =>
            {
                var buffer = new float[callback * 2];
                mixer.Play(from);
                var wall = Stopwatch.StartNew();
                while (processed < total)
                {
                    mixer.Read(buffer);
                    Array.Copy(buffer, 0, output, processed * 2, Math.Min(buffer.Length, output.Length - processed * 2));
                    processed += callback;
                    while (wall.Elapsed.TotalSeconds * rate < processed) Thread.Sleep(1);
                }
                mixer.Stop();
            }) { Name = "probe audio" };
            worker.Start();
            while (worker.IsAlive) { Application.DoEvents(); Thread.Sleep(2); }
            plugin.BlockObserver = null;
            var (cpu, peakCpu) = mixer.TakeCpu();
            int expected = hits.Count(h => h.Time >= from && h.Time < from + seconds - 0.3);
            var ons = delivered.Where(d => d.Type == 0).ToList();
            var offs = delivered.Where(d => d.Type == 1).ToList();
            // A note-on whose sound is not heard: no sample above -80 dB within its first 80 ms.
            int silent = 0, early = 0;
            foreach (var on in ons)
            {
                int from0 = (int)Math.Min(on.At, total - 1), to0 = (int)Math.Min(on.At + rate * 8 / 100, total);
                float level = 0;
                for (int i = from0; i < to0; i++) level = Math.Max(level, Math.Max(Math.Abs(output[2 * i]), Math.Abs(output[2 * i + 1])));
                if (level < 1e-4f) silent++;
            }
            // note-ons delivered at offset 0 of a block together with many others (a replay shows up as a burst)
            early = ons.GroupBy(o => o.At - o.Offset).Count(g => g.Count() > 4);
            var blocks = Enumerable.Range(0, (int)(total / rate)).Select(sec => output.Skip(sec * rate * 2).Take(rate * 2).Select(Math.Abs).DefaultIfEmpty(0).Max()).Select(Db);
            HostLog.Line($"[{name}] hits expected {expected}; note-ons delivered {ons.Count} (distinct pitch/time {ons.Select(o => (o.At, o.Pitch)).Distinct().Count()}), note-offs delivered {offs.Count}; blocks with events {blocksWithEvents}, max events in one block {maxPerBlock}, blocks with >16 events {over16}, blocks with >4 note-ons at once {early}");
            HostLog.Line($"[{name}] note ids on: {string.Join(",", ons.Take(6).Select(o => o.NoteId))}; flags {string.Join(",", ons.Take(3).Select(o => o.Flags))}; first 6 note-ons at sample {string.Join(",", ons.Take(6).Select(o => o.At))}");
            HostLog.Line($"[{name}] note-ons with no sound in their first 80 ms: {silent}; output peak per second (dB): {string.Join(" ", blocks.Select(b => Math.Round(b)))}");
            if (trace)
                foreach (var g in delivered.GroupBy(d => d.At - d.Offset).Take(14))
                    HostLog.Line($"[{name}] block at sample {g.Key}: {string.Join(" | ", g.Take(8).Select(d => $"{(d.Type == 0 ? "on" : d.Type == 1 ? "off" : "type" + d.Type)} pitch {d.Pitch} ch {d.Channel} id {d.NoteId} offset {d.Offset}"))}{(g.Count() > 8 ? $" | ... {g.Count()} events" : "")}");
            HostLog.Line($"[{name}] mixer CPU {cpu:0.0}% (peak {peakCpu:0.0}%), late callbacks {mixer.Late}, overruns {mixer.Overrun}");
        }
        LiveEngine.OptionsOverride = null;
    }

    /// <summary>An effect: a sine through it for 1.5 s in real time; logs the level in and out and the cost of process().</summary>
    private static void RenderEffect(Vst3Module module, Vst3ClassInfo cls, int rate, string name, Vst3PluginOptions options)
    {
        using var plugin = module.CreatePlugin(cls, rate, 512, options);
        BusPatch.Apply(plugin);
        int inCh = Math.Max(1, plugin.InputChannelCount), outCh = Math.Max(1, plugin.OutputChannelCount);
        var input = new float[512 * inCh];
        var output = new float[512 * outCh];
        float peakIn = 0, peakOut = 0;
        double sumIn = 0, sumOut = 0;
        long ticks = 0, max = 0, blocks = 0, phase = 0;
        var wall = Stopwatch.StartNew();
        for (int block = 0; block < (int)(1.5 * rate / 512); block++)
        {
            for (int i = 0; i < 512; i++)
            {
                float v = (float)(0.25 * Math.Sin(2 * Math.PI * 1000 * phase++ / rate));
                for (int c = 0; c < inCh; c++) input[i * inCh + c] = v;
            }
            long t0 = Stopwatch.GetTimestamp();
            plugin.Process(input, output, 512);
            long spent = Stopwatch.GetTimestamp() - t0;
            ticks += spent; max = Math.Max(max, spent); blocks++;
            if (block >= 20)
                for (int i = 0; i < 512; i++)
                {
                    peakIn = Math.Max(peakIn, Math.Abs(input[i * inCh])); peakOut = Math.Max(peakOut, Math.Abs(output[i * outCh]));
                    sumIn += input[i * inCh] * input[i * inCh]; sumOut += output[i * outCh] * output[i * outCh];
                }
            while (wall.Elapsed.TotalSeconds * rate < (block + 1) * 512) { Application.DoEvents(); Thread.Sleep(1); }
        }
        double toUs = 1e6 / Stopwatch.Frequency;
        HostLog.Line($"[effect {cls.Name} / {name}] in {inCh}ch out {outCh}ch latency {plugin.LatencySamples}; in peak {Db(peakIn):0.0} dB, out peak {Db(peakOut):0.0} dB; process() avg {ticks * toUs / blocks:0} us, max {max * toUs:0} us, budget {512 * 1e6 / rate:0} us");
    }

    private static void Matrix(Vst3Module module, Vst3ClassInfo cls, int rate, string? filter)
    {
        var live = Vst3PluginOptions.Live;
        var variants = new List<Variant>
        {
            new("baseline (3.3.0 as is: offline, id -1, ch0, flags1, stopped, 512, warm 0)", new Vst3PluginOptions { LegacyScheduleReplay = true }),
            new("baseline, fixed schedule (no replay)", new Vst3PluginOptions()),
            new("a: realtime", new Vst3PluginOptions { ProcessMode = Vst3ProcessMode.Realtime }),
            new("b: unique note ids", new Vst3PluginOptions { UniqueNoteIds = true }),
            new("c1: channel 1", new Vst3PluginOptions(), Channels: [1]),
            new("c2: channels 0..15 at once", new Vst3PluginOptions(), Channels: [.. Enumerable.Range(0, 16)]),
            new("d: event flags 0", new Vst3PluginOptions { EventFlags = 0 }),
            new("e1: warm-up 1 s real time", new Vst3PluginOptions(), Warm: 1),
            new("e2: warm-up 5 s real time", new Vst3PluginOptions(), Warm: 5),
            new("e0: no 16 silent blocks, no warm-up", new Vst3PluginOptions(), Quick16: false),
            new("f: transport playing", new Vst3PluginOptions { DefaultContextPlaying = true }),
            new("h: output lists", new Vst3PluginOptions { OutputLists = true }),
            new("g1: block 128", new Vst3PluginOptions(), Block: 128),
            new("g2: block 1024", new Vst3PluginOptions(), Block: 1024),
            new("realtime + warm-up 1 s", new Vst3PluginOptions { ProcessMode = Vst3ProcessMode.Realtime }, Warm: 1),
            new("realtime + ids + playing", new Vst3PluginOptions { ProcessMode = Vst3ProcessMode.Realtime, UniqueNoteIds = true, DefaultContextPlaying = true }),
            new("realtime + ids + playing + warm 1 s", new Vst3PluginOptions { ProcessMode = Vst3ProcessMode.Realtime, UniqueNoteIds = true, DefaultContextPlaying = true }, Warm: 1),
            new("Live options (realtime, ids, playing, effect ctx, output lists)", live),
            new("Live options, warm-up 5 s", live, Warm: 5),
        };
        foreach (var v in variants)
        {
            if (filter is not null && !v.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            Print(Render(module, cls, rate, v));
        }
    }

    private static void Print(Outcome o)
    {
        if (o.Error is not null) { HostLog.Line($"[{o.Name}] FAILED: {o.Error}"); return; }
        HostLog.Line($"[{o.Name}]");
        HostLog.Line($"    held 60: peak {o.HeldDb:0.0} dB, first sound {Fmt(o.HeldLatencyMs)} ms | release 1.0-1.5 s: {o.ReleaseDb:0.0} dB | drum 36 (100 ms): peak {o.DrumDb:0.0} dB, first sound {Fmt(o.DrumLatencyMs)} ms");
        HostLog.Line($"    process() per block: avg {o.AvgBlockUs:0} us, max {o.MaxBlockUs:0} us, budget {o.BudgetUs:0} us");
        HostLog.Line($"    dB per 100 ms: {o.Windows}");
    }

    private static string Fmt(double ms) => double.IsNaN(ms) ? "none" : ms.ToString("0.0");

    private static double Db(float peak) => peak > 1e-7f ? 20 * Math.Log10(peak) : -140;

    /// <summary>One run: a fresh instance, a held note at 0 s (off at 1 s) and a 100 ms drum note at 1.5 s, 3 s captured, paced in real time.</summary>
    private static Outcome Render(Vst3Module module, Vst3ClassInfo cls, int rate, Variant v)
    {
        Vst3Plugin? plugin = null;
        try
        {
            plugin = module.CreatePlugin(cls, rate, v.Block, v.Options);
            BusPatch.Apply(plugin);
            var p = plugin;
            int inCh = Math.Max(1, p.InputChannelCount), outCh = Math.Max(1, p.OutputChannelCount), keep = Math.Min(2, outCh);
            int[] channels = v.Channels ?? [0];
            int windows = 30, per = rate / 10;
            var peaks = new float[windows];
            double heldLatency = double.NaN, drumLatency = double.NaN;
            long processTicks = 0, maxTicks = 0, blocks = 0;
            Exception? failure = null;
            var worker = new Thread(() =>
            {
                try
                {
                    var input = new float[v.Block * inCh];
                    var output = new float[v.Block * outCh];
                    long clock = 0;
                    var wall = Stopwatch.StartNew();
                    void Pace() { while (wall.Elapsed.TotalSeconds * rate < clock) Thread.Sleep(1); }
                    if (v.Quick16) for (int i = 0; i < 16; i++) { p.Process(input, output, v.Block); clock += v.Block; }
                    wall.Restart(); clock = 0;
                    while (clock < v.Warm * rate) { p.Process(input, output, v.Block); clock += v.Block; Pace(); }
                    p.ResetEventSchedule();
                    foreach (int ch in channels)
                    {
                        p.ScheduleNoteOn(0, 60, 0.8f, ch);
                        p.ScheduleNoteOff(rate, 60, 0f, ch);
                        p.ScheduleNoteOn((long)(1.5 * rate), 36, 0.9f, ch);
                        p.ScheduleNoteOff((long)(1.6 * rate), 36, 0f, ch);
                    }
                    wall.Restart();
                    long done = 0;
                    clock = 0;
                    long total = 3L * rate;
                    while (done < total)
                    {
                        long t0 = Stopwatch.GetTimestamp();
                        p.Process(input, output, v.Block);
                        long spent = Stopwatch.GetTimestamp() - t0;
                        processTicks += spent; maxTicks = Math.Max(maxTicks, spent); blocks++;
                        for (int i = 0; i < v.Block; i++)
                        {
                            long at = done + i;
                            float level = 0;
                            for (int c = 0; c < keep; c++) level = Math.Max(level, Math.Abs(output[i * outCh + c]));
                            int w = (int)(at / per);
                            if (w < windows && level > peaks[w]) peaks[w] = level;
                            if (level > 1e-4f)
                            {
                                if (at < 1.5 * rate && double.IsNaN(heldLatency)) heldLatency = at * 1000.0 / rate;
                                else if (at >= 1.5 * rate && double.IsNaN(drumLatency)) drumLatency = (at - 1.5 * rate) * 1000.0 / rate;
                            }
                        }
                        done += v.Block; clock += v.Block;
                        Pace();
                    }
                }
                catch (Exception e) { failure = e; }
            }) { Name = "probe audio" };
            worker.Start();
            while (worker.IsAlive) { Application.DoEvents(); Thread.Sleep(2); }
            if (failure is not null) throw failure;
            double Peak(int from, int to) => Db(peaks.Skip(from).Take(to - from).DefaultIfEmpty(0).Max());
            var sb = new StringBuilder();
            foreach (float pk in peaks) sb.Append(pk > 1e-5f ? $"{Math.Round(Db(pk)),4}" : "   -");
            double toUs = 1e6 / Stopwatch.Frequency;
            return new(v.Name, Peak(0, 10), Peak(10, 15), Peak(15, 22), heldLatency, drumLatency, processTicks * toUs / Math.Max(1, blocks), maxTicks * toUs,
                       v.Block * 1e6 / rate, sb.ToString(), null);
        }
        catch (Exception e)
        {
            return new(v.Name, 0, 0, 0, 0, 0, 0, 0, 0, "", e.Message);
        }
        finally
        {
            plugin?.Dispose();
        }
    }
}
