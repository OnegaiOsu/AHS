using System.Diagnostics;
using System.Drawing;
using System.Text;
using System.Windows.Forms;

// VST3 host spike (V0): runs the same checks against each host library with the user's plug-ins.
//   Vst3Spike run <out folder> <report.md> <plugin.vst3>...   every library x plug-in, each in its own process
//   Vst3Spike check <library> <plugin.vst3> <out folder>       the checks for one pair (a child of run)
//   Vst3Spike render-state <library> <plugin.vst3> <state> <out.wav>   a fresh process renders with a saved state
//   Vst3Spike api [dll]                                         prints a library's public API
string[] libraries = ["naudio", "vst3hostsharp"];

switch (args.FirstOrDefault())
{
    case "api":
        Api.Print(System.Reflection.Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, args.Length > 1 ? args[1] : "Vst3HostSharp.dll")));
        return 0;
    case "check":
        return OnSta(() => Check(args[1], args[2], args[3]));
    case "render-state":
        return OnSta(() => RenderState(args[1], args[2], args[3], args[4]));
    case "buses":
        // The plug-in's audio buses as Vst3HostSharp reports them.
        using (var probe = new Vst3HostSharp.Vst3Plugin(Hosts.InnerBinary(args[1])))
        {
            probe.InitializePlugin(Signal.Block, Signal.Rate, IntPtr.Zero);
            foreach (var direction in new[] { Vst3HostSharp.BusDirection.kInput, Vst3HostSharp.BusDirection.kOutput })
                for (int i = 0; i < probe.GetBusCount(Vst3HostSharp.MediaType.kAudio, direction); i++)
                {
                    Vst3HostSharp.ManagedBusInfo info = null!;
                    probe.GetBusInfo(Vst3HostSharp.MediaType.kAudio, direction, i, ref info);
                    Console.WriteLine($"{direction} {i}: {info.Name}, {info.ChannelCount} channels, type {info.BusType}, flags {info.Flags}");
                }
        }
        return 0;
    case "run":
        return Run(args[1], args[2], args[3..]);
    default:
        Console.WriteLine("usage: run <out> <report.md> <plugin.vst3>... | check <library> <plugin> <out> | render-state <library> <plugin> <state> <out.wav> | api [dll]");
        return 2;
}

// Plug-in editors are Win32 windows: they need a single-threaded apartment with a message loop.
static int OnSta(Func<int> body)
{
    int code = 1;
    var thread = new Thread(() =>
    {
        try { code = body(); }
        catch (Exception ex) { Console.Error.WriteLine(ex); code = 3; }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();
    return code;
}

static string Key(string library, string plugin) => $"{library}-{Path.GetFileNameWithoutExtension(plugin).Replace(' ', '_')}";

static int Check(string library, string plugin, string outDir)
{
    Directory.CreateDirectory(outDir);
    string key = Key(library, plugin);
    var r = new CheckResult { Library = library, Plugin = Path.GetFileNameWithoutExtension(plugin) };
    string resultPath = Path.Combine(outDir, key + ".json");
    void Save() => r.Save(resultPath);
    var input = Signal.OneShot();

    // 1. Load
    var timer = Stopwatch.StartNew();
    ISpikeHost a;
    try { a = Hosts.Create(library, plugin); }
    catch (Exception ex) { r.Fail("1 load", $"{ex.GetType().Name}: {ex.Message}"); Save(); return 1; }
    double loadMs = timer.Elapsed.TotalMilliseconds;
    r.Name = a.Name;
    r.Instrument = a.IsInstrument;
    var parameters = a.Parameters();
    r.Pass("1 load", $"{loadMs:F0} ms, {parameters.Count} parameters, latency {(a.Latency < 0 ? "not exposed" : a.Latency + " samples")}{(a.IsInstrument ? ", instrument" : "")}");
    Save();

    // 2. Offline render, twice, on two fresh instances.
    float[] first, second, again;
    ISpikeHost b;
    try
    {
        timer.Restart();
        first = a.Render(input);
        double renderMs = timer.Elapsed.TotalMilliseconds;
        again = a.Render(input);
        b = Hosts.Create(library, plugin);
        second = b.Render(input);
        Signal.WriteWav(Path.Combine(outDir, key + "-render.wav"), first);
        double peak = Signal.Peak(first), diff = Signal.MaxDiff(first, second);
        string detail = $"2 s in {renderMs:F0} ms, peak {peak:F3}, two fresh instances: hash {Signal.Hash(first)} vs {Signal.Hash(second)}, max diff {diff:E1}; " +
                        $"same instance again: max diff {Signal.MaxDiff(first, again):E1}";
        if (peak < 1e-6) r.Fail("2 render", "silent output; " + detail);
        else if (diff <= 1e-6) r.Pass("2 render", detail);
        else r.Fail("2 render", "fresh instances differ (randomising?); " + detail);
    }
    catch (Exception ex) { r.Fail("2 render", $"{ex.GetType().Name}: {ex.Message}"); Save(); return 1; }
    Save();

    // 3. Editor window; a parameter change stands in for moving a knob; the state must follow.
    var p = parameters.Where(x => x.Automatable).OrderByDescending(x => Score(x.Title)).FirstOrDefault();
    double target = p.Default < 0.5 ? p.Default + 0.35 : p.Default - 0.35;
    byte[] stateBefore = b.SaveState();
    try
    {
        using var form = new Form { Text = $"{r.Name} - {library}", StartPosition = FormStartPosition.Manual, Location = new Point(80, 80), ClientSize = new Size(400, 300) };
        form.Show();
        Application.DoEvents();
        var size = b.OpenEditor(form.Handle);
        if (size is null) r.Fail("3 editor", "no editor view");
        else
        {
            form.ClientSize = new Size(Math.Max(100, size.Value.Width), Math.Max(100, size.Value.Height));
            Pump(1200);
            string shot = Path.Combine(outDir, key + "-editor.png");
            Screenshot(form, shot);
            if (p.Title is not null) b.SetParameter(p.Id, target);
            Pump(300);
            b.CloseEditor();
            byte[] stateAfter = b.SaveState();
            bool changed = !stateBefore.AsSpan().SequenceEqual(stateAfter);
            string detail = $"opened at {size.Value.Width}x{size.Value.Height}, screenshot {Path.GetFileName(shot)}; state after a change to \"{p.Title}\" {(changed ? "differs" : "is the same")} ({stateBefore.Length} -> {stateAfter.Length} bytes)";
            if (changed) r.Pass("3 editor", detail); else r.Fail("3 editor", detail);
        }
        form.Close();
        Pump(100);
    }
    catch (Exception ex) { r.Fail("3 editor", $"{ex.GetType().Name}: {ex.Message}"); }
    Save();

    // 4. Parameters: a value set before processing reads back and changes the output.
    try
    {
        if (p.Title is null) r.Fail("4 parameters", "no automatable parameter");
        else
        {
            b.SetParameter(p.Id, target);
            double read = b.GetParameter(p.Id);
            var changed = b.Render(input);
            Signal.WriteWav(Path.Combine(outDir, key + "-param.wav"), changed);
            double diff = Signal.MaxDiff(changed, second);
            string detail = $"\"{p.Title}\" {p.Default:F3} -> {target:F3}, reads back {read:F3}, output max diff {diff:E1} from the default render; " +
                            "a change at a sample offset inside a block: " + (library == "naudio" ? "not public (block start only)" : "no offset in AddParameterData (block start only)");
            if (Math.Abs(read - target) < 1e-3 && diff > 1e-6) r.Pass("4 parameters", detail); else r.Fail("4 parameters", detail);
        }
    }
    catch (Exception ex) { r.Fail("4 parameters", $"{ex.GetType().Name}: {ex.Message}"); }
    Save();

    // 5. State: saved, loaded into a fresh instance here and in a fresh process, rendered: all must match.
    try
    {
        byte[] state = b.SaveState();
        string statePath = Path.Combine(outDir, key + ".state");
        File.WriteAllBytes(statePath, state);
        using var c = Hosts.Create(library, plugin);
        c.LoadState(state);
        double read = p.Title is null ? double.NaN : c.GetParameter(p.Id);
        var here = c.Render(input);
        string wav = Path.Combine(outDir, key + "-state-child.wav");
        var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["render-state", library, plugin, statePath, wav]) { UseShellExecute = false })!;
        bool exited = child.WaitForExit(60000);
        if (!exited || child.ExitCode != 0 || !File.Exists(wav))
            r.Fail("5 state", $"the child process failed (exit {(exited ? child.ExitCode : "timeout")})");
        else
        {
            var there = Signal.ReadWav(wav);
            double diff = Signal.MaxDiff(here, there);
            string detail = $"{state.Length} bytes; restored \"{p.Title}\" reads {read:F3}; fresh instance vs fresh process max diff {diff:E1}";
            if (diff <= 1e-5 && (p.Title is null || Math.Abs(read - target) < 1e-3)) r.Pass("5 state", detail); else r.Fail("5 state", detail);
        }
    }
    catch (Exception ex) { r.Fail("5 state", $"{ex.GetType().Name}: {ex.Message}"); }
    Save();

    a.Dispose();
    b.Dispose();
    return 0;
}

// Parameters whose change is audible on a plain one-shot first.
static int Score(string title)
{
    string t = title.ToLowerInvariant();
    if (t.Contains("scale") || t.Contains("band")) return 0;
    if (t.Contains("drive")) return 6;
    if (t.Contains("output")) return 5;
    if (t.Contains("gain")) return 4;
    if (t.Contains("mix") || t.Contains("cutoff") || t.Contains("volume")) return 3;
    return 0;
}

static int RenderState(string library, string plugin, string statePath, string wav)
{
    using var host = Hosts.Create(library, plugin);
    host.LoadState(File.ReadAllBytes(statePath));
    Signal.WriteWav(wav, host.Render(Signal.OneShot()));
    return 0;
}

static void Pump(int ms)
{
    var until = DateTime.UtcNow.AddMilliseconds(ms);
    while (DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(15); }
}

static void Screenshot(Form form, string path)
{
    var bounds = form.RectangleToScreen(form.ClientRectangle);
    using var bitmap = new Bitmap(bounds.Width, bounds.Height);
    using (var g = Graphics.FromImage(bitmap)) g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
    bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
}

int Run(string outDir, string reportPath, string[] plugins)
{
    Directory.CreateDirectory(outDir);
    var results = new List<CheckResult>();
    foreach (string plugin in plugins)
        foreach (string library in libraries)
        {
            string key = Key(library, plugin);
            string json = Path.Combine(outDir, key + ".json");
            File.Delete(json);
            Console.WriteLine($"{library} / {Path.GetFileNameWithoutExtension(plugin)} ...");
            var timer = Stopwatch.StartNew();
            var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["check", library, plugin, outDir])
            { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true })!;
            string err = "";
            var errTask = child.StandardError.ReadToEndAsync();
            bool exited = child.WaitForExit(120000);
            if (!exited) { child.Kill(true); }
            err = errTask.Wait(2000) ? errTask.Result : "";
            var r = File.Exists(json) ? CheckResult.Load(json) : new CheckResult { Library = library, Plugin = Path.GetFileNameWithoutExtension(plugin) };
            if (!exited) r.Notes.Add("timed out after 120 s");
            else if (child.ExitCode != 0)
                r.Notes.Add($"process exit code {child.ExitCode} (0x{child.ExitCode:X8}){(err.Length > 0 ? ": " + err.Split('\n')[0].Trim() : "")}");
            r.Notes.Add($"{timer.Elapsed.TotalSeconds:F1} s in all");
            r.Save(json);
            results.Add(r);
            foreach (var (check, detail) in r.Checks) Console.WriteLine($"  {(r.Passed[check] ? "pass" : "FAIL")} {check}: {detail}");
            foreach (var note in r.Notes) Console.WriteLine($"  note: {note}");
        }

    string[] checks = ["1 load", "2 render", "3 editor", "4 parameters", "5 state"];
    var md = new StringBuilder();
    md.AppendLine("# VST3 host spike (V0)");
    md.AppendLine();
    md.AppendLine($"Run on {DateTime.Now:yyyy-MM-dd HH:mm} with `tools\\vst3-spike` (net10.0-windows). Each library and plug-in pair ran in its own process.");
    md.AppendLine("Libraries: NAudio.Vst3 3.3.0, Vst3HostSharp 1.0.568-r. Signal: a 0.5 s stereo one-shot at 44.1 kHz rendered to 2 s in 512-sample blocks; an instrument plays C4 for 0.4 s.");
    md.AppendLine();
    md.AppendLine("| Library | Plug-in | " + string.Join(" | ", checks) + " |");
    md.AppendLine("| --- | --- |" + string.Concat(checks.Select(_ => " --- |")));
    foreach (var r in results)
        md.AppendLine($"| {r.Library} | {r.Plugin} | " + string.Join(" | ", checks.Select(c => r.Passed.TryGetValue(c, out bool ok) ? (ok ? "pass" : "FAIL") : "not reached")) + " |");
    md.AppendLine();
    md.AppendLine("## Details");
    foreach (var r in results)
    {
        md.AppendLine();
        md.AppendLine($"### {r.Library} / {r.Plugin}{(r.Name is null ? "" : $" ({r.Name})")}");
        foreach (var (check, detail) in r.Checks) md.AppendLine($"- {check}: {(r.Passed[check] ? "pass" : "FAIL")}. {detail}");
        foreach (var note in r.Notes) md.AppendLine($"- Note: {note}");
    }
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
    File.WriteAllText(reportPath, md.ToString());
    Console.WriteLine($"Report: {reportPath}");
    return 0;
}
