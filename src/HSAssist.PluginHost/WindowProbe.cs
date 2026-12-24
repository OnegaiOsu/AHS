using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using HSAssist.PluginHost.Live;
using HSAssist.Plugins;
using NAudio.Vst3;
using NAudio.Wave;

namespace HSAssist.PluginHost;

/// <summary>
/// HSAssist.PluginHost --probe &lt;vst3 path&gt; --window &lt;job.json&gt;: a lane with one sample and one automated parameter, played
/// by the live engine without an audio device, with the plug-in's window open but hidden (drawn by Windows, shown to nobody).
/// Writes what goes into the plug-in and what comes out (dry.wav, wet.wav), pictures of the window as it plays and, once it has
/// stopped, with the playhead put at each place in "stand", and every edit the plug-in reports.
/// </summary>
internal static class WindowProbe
{
    private sealed record Job(string Sample, double Gain, double[] Times, string State, uint Parameter, double[][] Curve, double Step, double From, double Seconds,
                              double[] Shots, string Out, int Rate = 48000, int[][]? Touch = null, double TouchAt = -1, Stand[]? Stand = null);

    /// <summary>A place of the stopped playhead: a curve edited there (null: as it is), and what the mouse does.</summary>
    private sealed record Stand(double At, double[][]? Curve = null, int[][]? Touch = null);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    public static void Run(string plugin, Vst3ClassInfo cls, string file)
    {
        var job = JsonSerializer.Deserialize<Job>(File.ReadAllText(file), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Directory.CreateDirectory(job.Out);
        string sample = Path.Combine(job.Out, "sample.wav");
        Resample(job.Sample, sample, job.Rate);
        using var thread = new HostThread();
        BlocksNeeded(plugin, cls, job.Parameter);
        LiveEngine.OptionsOverride = _ => HostOptions.Live;
        try
        {
            var dry = Play(plugin, cls, job, sample, thread, device: false, window: false);
            Save(Path.Combine(job.Out, "dry.wav"), job.Rate, dry);
            var wet = Play(plugin, cls, job, sample, thread, device: true, window: false);
            Save(Path.Combine(job.Out, "wet.wav"), job.Rate, wet);
            var seen = Play(plugin, cls, job, sample, thread, device: true, window: true);
            Save(Path.Combine(job.Out, "wet-window.wav"), job.Rate, seen);
        }
        finally { LiveEngine.OptionsOverride = null; }
    }

    private static float[] Play(string path, Vst3ClassInfo cls, Job job, string sample, HostThread thread, bool device, bool window)
    {
        using var engine = new LiveEngine(thread);
        engine.Open(new LiveOutput("offline", SampleRate: job.Rate));
        LiveCurve Curve(double[][] points) => new("eq", job.Parameter, [.. points.Select(c => c[0])], [.. points.Select(c => c[1])],
                                                  [.. points.Select((c, i) => (c, i)).Where(x => x.c.Length > 2 && x.c[2] > 0).Select(x => x.i)], job.Step);
        LiveLane Lane(double[][] points) => new("lane", device ? [new LiveDevice("eq", path, cls.ClassId.ToString() ?? "", job.State, false)] : [], Curves: device && points.Length > 0 ? [Curve(points)] : null);
        int length = ChainRenderer.Read(sample).Audio[0].Length;
        var hits = job.Times.Select(t => new LiveHit(t, 0, sample, 0, length, (float)job.Gain, (float)job.Gain, 1, 1)).ToList();
        void Load(double[][] points) => engine.Load(new LiveArrangement(null, [], [Lane(points)], hits, [], 4, job.From + job.Seconds + 2));
        Load(job.Curve);
        engine.SetMix(new LiveMix(1, 1, 1, [], [], [], null, false, Limit: false));
        var mixer = engine.MixerForProbe;
        var loaded = device ? engine.InstanceOf("lane", "eq") : null;
        var plugin = loaded?.Plugin;
        EditorWindow? editor = null;
        EditorKnobs? knobs = null;
        if (window)
        {
            IntPtr front = GetForegroundWindow();
            plugin!.ControlHeld += (id, held) => HostLog.Line($"  plug-in: {(held ? "beginEdit" : "endEdit")} {id} at {engine.Heard:0.00}");
            plugin.ControlMoved += (id, value) => HostLog.Line($"  plug-in: performEdit {id} = {value:0.0000} at {engine.Heard:0.00}");
            editor = new EditorWindow(new OpenEditorArgs("probe", "", "", "", cls.Name ?? "probe", 0), loaded) { Hidden = true };
            HostLog.Line($"window open: {editor.Open()}, {editor.Describe()}, focus kept: {GetForegroundWindow() == front}");
            knobs = new EditorKnobs(engine, loaded!, "lane", "eq", move => HostLog.Line($"  told: {move.Title} began={move.Began} ended={move.Ended} byHand={move.ByHand} from={move.From:0.000} points={move.Points.Count}"),
                                     set => HostLog.Line($"  told: several set at once, shown: {set.Shown?.Title ?? "none"} = {set.Shown?.Points[0].Value:0.000}"));
        }
        long total = (long)(job.Seconds * job.Rate);
        const int callback = 256;
        var output = new float[(total + callback) * 2];
        long done = 0;
        var worker = new Thread(() =>
        {
            var buffer = new float[callback * 2];
            mixer.Play(job.From);
            var wall = Stopwatch.StartNew();
            while (done < total)
            {
                mixer.Read(buffer);
                buffer.CopyTo(output, done * 2);
                done += callback;
                if (window) while (wall.Elapsed.TotalSeconds * job.Rate < done) Thread.Sleep(1);
            }
            mixer.Stop();
        }) { Name = "probe audio", IsBackground = true };
        worker.Start();
        var shots = new Queue<double>(window ? job.Shots : []);
        bool touched = !window || job.TouchAt < 0;
        double said = -1;
        while (worker.IsAlive)
        {
            Application.DoEvents();
            Thread.Sleep(2);
            double at = job.From + done / (double)job.Rate;
            if (window && plugin!.Parameters.TryGetById(job.Parameter, out var p) && at - said >= 1)
            {
                said = at;
                var c = engine.CurvesOf("lane", "eq").FirstOrDefault();
                HostLog.Line($"  {at:0.0} s: curve {c?.Now:0.0000}, shown {c?.Shown:0.0000}, held {c?.Held}, the window's own value {p.NormalizedValue:0.0000} ({p.DisplayValue})");
            }
            if (!touched && at >= job.TouchAt) { touched = true; Touch(editor!, job.Touch ?? []); }
            if (shots.Count > 0 && at >= shots.Peek()) Picture(editor!, Path.Combine(job.Out, $"at-{shots.Dequeue():00.0}.png"));
        }
        if (window)
        {
            void Settle(int ms) { var wait = Stopwatch.StartNew(); while (wait.ElapsedMilliseconds < ms) { Application.DoEvents(); Thread.Sleep(2); } }
            void Say(string what)
            {
                var c = engine.CurvesOf("lane", "eq").FirstOrDefault();
                plugin!.Parameters.TryGetById(job.Parameter, out var p);
                engine.Settle(plugin, wait: true);
                HostLog.Line($"  {what}: curve {c?.Now:0.0000}, held {c?.Held}, the window's own value {p?.NormalizedValue:0.0000} ({p?.DisplayValue}), the sound's {InState(path, cls, plugin.SaveState(), job.Parameter):0.0000}");
            }
            int index = 0;
            foreach (var stand in job.Stand ?? [])
            {
                index++;
                engine.RestAt(stand.At);
                if (stand.Curve is { } edited) Load(edited);
                Settle(900);
                Say($"stopped at {stand.At:0.0} s{(stand.Curve is null ? "" : ", its curve edited")}");
                Picture(editor!, Path.Combine(job.Out, $"stand-{index}-at-{stand.At:00.0}.png"));
                if (stand.Touch is null) continue;
                Touch(editor!, stand.Touch);
                Settle(2500);
                Say("turned by hand there");
                Picture(editor!, Path.Combine(job.Out, $"stand-{index}-turned.png"));
            }
        }
        knobs?.Dispose();
        if (editor is not null) { HostLog.Line($"state at the end: {editor.StateNow()}"); editor.Close(); editor.Dispose(); }
        return output[..(int)(total * 2)];
    }

    /// <summary>How many blocks after a change the plug-in's state has it.</summary>
    private static void BlocksNeeded(string path, Vst3ClassInfo cls, uint parameter)
    {
        using var module = Vst3Module.Load(PluginScanner.Binary(path));
        using var one = module.CreatePlugin(module.GetClasses().First(c => c.ClassId.ToString() == cls.ClassId.ToString() && c.IsAudioModule), 48000, 512, HostOptions.Offline);
        foreach (int frames in new[] { 32, 256 })
        {
            if (!one.Parameters.TryGetById(parameter, out var p)) return;
            for (int i = 0; i < 8; i++) Block();
            double before = p!.NormalizedValue, set = before > 0.5 ? 0.3 : 0.7;
            p.NormalizedValue = set;
            var seen = new List<string>();
            for (int i = 0; i < 5; i++) { seen.Add($"{InState(path, cls, one.SaveState(), parameter):0.000}"); Block(); }
            HostLog.Line($"{p.Title} from {before:0.000} to {set:0.000}, in the state after 0, 1, 2... blocks of {frames}: {string.Join(" ", seen)}");
            void Block() => one.Process(new float[frames * Math.Max(1, one.InputChannelCount)], new float[frames * Math.Max(1, one.OutputChannelCount)], frames);
        }
    }

    /// <summary>A parameter's value in a saved state, as another instance of the plug-in reads it.</summary>
    private static double InState(string path, Vst3ClassInfo cls, byte[] state, uint parameter)
    {
        using var module = Vst3Module.Load(PluginScanner.Binary(path));
        using var other = module.CreatePlugin(module.GetClasses().First(c => c.ClassId.ToString() == cls.ClassId.ToString() && c.IsAudioModule), 48000, 512, HostOptions.Offline);
        other.LoadState(state);
        return other.Parameters.TryGetById(parameter, out var p) ? p!.NormalizedValue : double.NaN;
    }

    /// <summary>Mouse messages to the plug-in's own window: message, x, y (client), and a pause after each, ms.</summary>
    private static void Touch(EditorWindow editor, int[][] steps)
    {
        IntPtr target = editor.PluginHandle;
        foreach (var s in steps)
        {
            HostLog.Line($"  mouse 0x{s[0]:X} at {s[1]},{s[2]}");
            PostMessage(target, s[0], s[0] is 0x0201 or 0x0203 || s.Length > 4 && s[4] > 0 ? 1 : 0, (IntPtr)((s[2] << 16) | (s[1] & 0xFFFF)));
            var wait = Stopwatch.StartNew();
            do { Application.DoEvents(); Thread.Sleep(2); } while (wait.ElapsedMilliseconds < s[3]);
        }
    }

    private static void Picture(EditorWindow editor, string file)
    {
        using var bitmap = new Bitmap(editor.Width, editor.Height);
        bool ok;
        using (var g = Graphics.FromImage(bitmap))
        {
            IntPtr dc = g.GetHdc();
            ok = PrintWindow(editor.Handle, dc, 2);
            g.ReleaseHdc(dc);
        }
        bitmap.Save(file, ImageFormat.Png);
        HostLog.Line($"  picture {Path.GetFileName(file)} {bitmap.Width}x{bitmap.Height} ok={ok}");
    }

    private static void Resample(string from, string to, int rate)
    {
        using var file = new WaveFileReader(from);
        HostLog.Line($"sample {Path.GetFileName(from)}: {file.WaveFormat}, {file.SampleCount} frames");
        ISampleProvider source = file.ToSampleProvider();
        if (source.WaveFormat.Channels == 1) source = new NAudio.Wave.SampleProviders.MonoToStereoSampleProvider(source);
        if (source.WaveFormat.SampleRate != rate) source = new NAudio.Wave.SampleProviders.WdlResamplingSampleProvider(source, rate);
        using var writer = new WaveFileWriter(to, WaveFormat.CreateIeeeFloatWaveFormat(rate, 2));
        var buffer = new float[8192];
        int read;
        while ((read = source.Read(buffer)) > 0) writer.Write(MemoryMarshal.AsBytes(buffer.AsSpan(0, read)));
    }

    private static void Save(string file, int rate, float[] audio)
    {
        using var writer = new WaveFileWriter(file, WaveFormat.CreateIeeeFloatWaveFormat(rate, 2));
        writer.Write(MemoryMarshal.AsBytes(audio.AsSpan()));
    }
}
