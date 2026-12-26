using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace HSAssist.Plugins;

/// <summary>What Windows wrote down about a crash: the file it happened in ("…_unloaded": one that was not loaded any more).</summary>
public sealed record WindowsCrash(string Module, string Path, uint Code, ulong Offset)
{
    /// <summary>Windows' entry about a process, waited for a moment (it comes about when the process is gone). Null: there is none.</summary>
    public static WindowsCrash? Of(int process, TimeSpan wait)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var tool = Process.Start(new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "wevtutil.exe"))
                {
                    ArgumentList = { "qe", "Application", "/q:*[System[Provider[@Name='Application Error'] and TimeCreated[timediff(@SystemTime) <= 60000]]]", "/f:XML", "/rd:true", "/c:10", "/e:Events" },
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8,
                });
                if (tool is null) return null;
                var reading = tool.StandardOutput.ReadToEndAsync();
                if (!reading.Wait(TimeSpan.FromSeconds(5))) { tool.Kill(); return null; }
                if (Find(reading.Result, process) is { } found) return found;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or AggregateException) { return null; }
            if (clock.Elapsed >= wait) return null;
            Thread.Sleep(250);
        }
    }

    /// <summary>The newest entry about a process among some of Windows' (their data come in a fixed order; only newer versions name them).</summary>
    internal static WindowsCrash? Find(string events, int process)
    {
        try
        {
            foreach (var data in XDocument.Parse(events).Descendants().Where(x => x.Name.LocalName == "EventData"))
            {
                string[] value = [.. data.Elements().Where(x => x.Name.LocalName == "Data").Select(x => x.Value.Trim())];
                if (value.Length < 12 || Hex(value[8]) != (ulong)process) continue;
                return new(value[3], value[11], (uint)(Hex(value[6]) ?? 0), Hex(value[7]) ?? 0);
            }
        }
        catch (XmlException) { /* none there, or not as expected */ }
        return null;

        static ulong? Hex(string text) =>
            ulong.TryParse(text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong number) ? number : null;
    }
}

/// <summary>What is known of a plug-in host that went down by itself, or was ended because it did not answer.</summary>
/// <param name="ExitCode">Null when it is not known.</param>
/// <param name="NoAnswer">What it did not answer, when that is why the app ended it.</param>
/// <param name="Errors">What the host wrote about itself: after most crashes, the calls of the thread it happened on.</param>
/// <param name="Stuck">It was ended because a plug-in did not come back from a call.</param>
public sealed record HostCrash(DateTime At, int? ExitCode, string? NoAnswer, string Errors, WindowsCrash? Windows, HostSnapshot? Record, PluginStuck? Stuck = null)
{
    /// <summary>It asked for more memory than this, which is all it may have, bytes (0: it did not).</summary>
    public long MemoryLimit { get; init; }

    /// <summary>A plug-in whose window closed, or that was removed, so short before counts among the likely ones.</summary>
    private static readonly TimeSpan Shortly = TimeSpan.FromSeconds(10);

    /// <summary>It happened in the plug-in's own file, or in a call into it.</summary>
    public bool Sure => Found.Sure;
    /// <summary>The plug-ins it probably was, the ones most is said for only.</summary>
    public IReadOnlyList<RecordedPlugin> Likely => Found.Likely;

    private (IReadOnlyList<RecordedPlugin> Likely, bool Sure)? _found;
    private (IReadOnlyList<RecordedPlugin> Likely, bool Sure) Found => _found ??= Find();

    private enum Place { Unknown, Ui, BetweenMessages, Audio }

    /// <summary>How the .NET runtime begins what it writes as it ends the process.</summary>
    private static readonly string[] Ends = ["Fatal error", "Unhandled exception", "Process terminated", "Stack overflow"];
    internal static bool IsEnd(string line) => Ends.Any(x => line.StartsWith(x, StringComparison.Ordinal));

    /// <summary>
    /// Where it happened, by the calls the .NET runtime wrote down as it ended the process (errors that did not end it may come before
    /// them), and whether that was in a plug-in, called by the host: the last call it knows is in the layer around the plug-in then.
    /// </summary>
    private (Place Place, bool InPlugin) Where
    {
        get
        {
            int end = Ends.Max(x => Errors.LastIndexOf(x, StringComparison.Ordinal));
            if (end < 0) return default;
            // Without what each call was given, which names other types.
            string[] calls = [.. Errors[end..].Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("at ", StringComparison.Ordinal)).Select(l => l.Split('(')[0])];
            bool Has(string call) => calls.Any(c => c.Contains(call, StringComparison.Ordinal));
            bool inside = calls is [var last, ..] && last.Contains("NAudio.Vst3.", StringComparison.Ordinal);
            if (Has("Program.Main")) return (calls[0].EndsWith(".PeekMessage", StringComparison.Ordinal) || calls[0].EndsWith(".GetMessage", StringComparison.Ordinal) ? Place.BetweenMessages : Place.Ui, inside);
            return (Has("LiveMixer.") ? Place.Audio : Place.Unknown, inside);
        }
    }

    private (IReadOnlyList<RecordedPlugin>, bool) Find()
    {
        if (Record is not { } record) return ([], false);
        if (Stuck?.In switch { StuckIn.Playback => record.Playing, StuckIn.Render => record.Rendering, StuckIn.Window => record.Ui.Plugin, _ => null } is { } hangs) return ([hangs], true);
        // What the thread it happened on was in; without knowing the thread, what either was in.
        var ui = record.Rendering ?? record.Ui.Plugin;
        var (place, called) = Where;
        RecordedPlugin?[] marks = NoAnswer is not null ? [ui]
            : place switch { Place.Ui => [ui], Place.BetweenMessages => [], Place.Audio => [record.Playing], _ => [ui, record.Playing] };
        var inside = marks.OfType<RecordedPlugin>().Distinct().ToList();
        if (Windows is { } crash)
        {
            string file = crash.Module.EndsWith("_unloaded", StringComparison.OrdinalIgnoreCase) ? crash.Module[..^9] : crash.Module;
            var own = record.Plugins.Where(p => Path.GetFileName(p.Path).Equals(file, StringComparison.OrdinalIgnoreCase)
                || record.CameWith.Any(c => c.Plugin.Equals(p.Path, StringComparison.OrdinalIgnoreCase) && c.File.Equals(file, StringComparison.OrdinalIgnoreCase))).ToList();
            if (own.Count > 0)
                return (inside.Where(own.Contains).ToList() is { Count: > 0 } both ? both : own.Where(p => p.Loaded).ToList() is { Count: > 0 } loaded ? loaded : [own.MaxBy(p => p.Changed)!], true);
        }
        if (inside.Count > 0) return (inside, called && NoAnswer is null && inside.Count == 1);
        // In none: a window's own doing, or what a closed one left behind.
        var recent = record.Plugins.Where(p => p.Window || At - p.WindowChanged < Shortly || !p.Loaded && At - p.Changed < Shortly).ToList();
        return (recent.Count > 0 ? recent : [.. record.Plugins.Where(p => p.Loaded)], false);
    }

    /// <summary>Plug-ins by name with their tracks: "Serum 2 (Lead, Bass) or Pro-Q 3 (Main)".</summary>
    /// <param name="nameOf">What a track is called.</param>
    public static string Names(IEnumerable<RecordedPlugin> plugins, Func<string, string> nameOf, string last = "or")
    {
        var names = plugins.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(g =>
        {
            string tracks = string.Join(", ", g.Where(p => p.Lane.Length > 0).Select(p => nameOf(p.Lane)).Distinct());
            return tracks.Length > 0 ? $"{g.Key} ({tracks})" : g.Key;
        }).ToList();
        return names.Count < 2 ? string.Concat(names) : $"{string.Join(", ", names.SkipLast(1))} {last} {names[^1]}";
    }

    /// <summary>More plug-ins than this are not named one by one in a message.</summary>
    private const int MostNamed = 3;

    /// <summary>What happened, in one sentence for the user.</summary>
    public string Say(Func<string, string> nameOf)
    {
        if (Stuck is { ByUser: true })
            return $"{(Likely.Count > 0 ? Names(Likely, nameOf) : "The plug-in")} was stopped after {Stuck.Seconds} s of {PluginSlow.Doing(Record?.Ui.Step ?? HostStep.None)}.";
        string what = NoAnswer is not null ? "stopped responding and was ended" : "crashed";
        int count = Likely.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (MemoryLimit > 0)
            return FormattableString.Invariant($"The plug-ins used all the memory AHS lets them have ({MemoryLimit / (double)(1L << 30):0.#} GB) and were ended.")
                + (count is > 0 and <= MostNamed ? $" Most likely it was {Names(Likely, nameOf)}." : "");
        if (Sure) return $"{Names(Likely, nameOf, "and")} {what}.";
        if (count is > 0 and <= MostNamed) return $"A plug-in {what}, most likely {Names(Likely, nameOf)}.";
        if (count > 0) return $"A plug-in {what}: one of the {count} that were loaded.";
        return Record is null ? $"The plug-in process {what}." : $"The plug-in process {what} with no plug-in loaded.";
    }

    private static string StepText(HostStep step, int message = 0) => step switch
    {
        HostStep.None => "",
        HostStep.Load => "loading",
        HostStep.SettingsIn => "taking its settings",
        HostStep.SettingsOut => "handing over its settings",
        HostStep.WarmUp => "warming up",
        HostStep.OpenWindow => "window opening",
        HostStep.CloseWindow => "window closing",
        HostStep.Remove => "being removed",
        HostStep.Message => $"message 0x{message:X4} for its window",
        HostStep.Knobs => "its window following automation",
        HostStep.Values => "its knobs being read or set",
        HostStep.Render => "rendering",
        HostStep.Scan => "being looked at",
        _ => $"step {(int)step}",
    };

    /// <summary>Everything known, as a text file.</summary>
    /// <param name="version">The app's.</param>
    public string Report(string version, Func<string, string> nameOf)
    {
        var text = new StringBuilder();
        text.AppendLine(FormattableString.Invariant($"AHS {version}, {At.ToLocalTime():yyyy-MM-dd HH:mm:ss}")).AppendLine(Say(nameOf)).AppendLine();
        if (NoAnswer is not null) text.AppendLine($"The plug-in process was ended by AHS: {NoAnswer}.");
        else text.AppendLine($"The plug-in process ended{(ExitCode is { } code ? $" with exit code 0x{code:X8}{Meaning(code)}" : "")}.");
        if (Windows is { } w) text.AppendLine($"Windows says it happened in {w.Module} at 0x{w.Offset:X} (0x{w.Code:X8}), {w.Path}");
        // .NET takes most errors in other code over and ends the process itself: always at the same address.
        if (Windows?.Module.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase) == true) text.AppendLine("  (that is where .NET ends the process after an error in any plug-in, so it does not say which)");
        string Of(RecordedPlugin p) => p.Lane.Length > 0 ? $"{p.Name} ({nameOf(p.Lane)})" : p.Name;
        string Time(DateTime at) => at.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        if (Record is { } r)
        {
            text.AppendLine($"It had run for {(At - r.Started).ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)}.").AppendLine();
            text.AppendLine("What it was doing");
            text.AppendLine($"  windows and requests: {(r.Ui.Plugin is { } p ? $"{Of(p)}, {StepText(r.Ui.Step, r.Ui.Message)}" : r.Ui.Step == HostStep.Message ? $"message 0x{r.Ui.Message:X4} for a window" : r.Lines.LastOrDefault(l => l.Ms is null) is { } open ? Line(open) : "nothing")}");
            text.AppendLine($"  playback: {(r.Playing is { } playing ? $"in {Of(playing)}" : "in no plug-in")}");
            if (r.Rendering is { } rendering) text.AppendLine($"  render: in {Of(rendering)}");
            text.AppendLine().AppendLine("Open plug-in windows");
            List(r.Plugins.Where(x => x.Window).Select(x => $"{Of(x)}, since {Time(x.WindowChanged)}"));
            text.AppendLine().AppendLine("Loaded plug-ins");
            List(r.Plugins.Where(x => x.Loaded).Select(x => $"{Of(x)}, {x.Path}"));
            text.AppendLine().AppendLine("What it did last");
            List(r.Lines.Select(l => $"{Time(l.At)}  {l.Megabytes,6:N0} MB  {Line(l)}"));
        }
        if (Errors.Trim() is { Length: > 0 } errors) text.AppendLine().AppendLine("What it wrote").AppendLine(errors);
        return text.ToString();

        void List(IEnumerable<string> lines)
        {
            bool any = false;
            foreach (string line in lines) { text.Append("  ").AppendLine(line); any = true; }
            if (!any) text.AppendLine("  none");
        }
        string Line(RecordedLine l)
        {
            string what = l.Step == HostStep.None ? l.Text : $"{l.Text}{(l.Lane.Length > 0 ? $" ({nameOf(l.Lane)})" : "")}: {StepText(l.Step)}";
            return $"{what}{(l.Times > 1 ? $", {l.Times} times" : "")}{(l.Ms is null ? ", not finished" : l.Ms > 0 ? $", {l.Ms:N0} ms" : "")}";
        }
    }

    /// <summary>The exit codes crashes have.</summary>
    private static string Meaning(int code) => unchecked((uint)code) switch
    {
        0xC0000005 => " (it used memory that is not its own)",
        0xC000041D => " (an error in a window)",
        0xC0000374 => " (its memory was damaged)",
        0xC0000409 => " (it stopped itself after damage to its memory)",
        0xC00000FD => " (calls without end)",
        0xC0000017 => " (no memory left)",
        0xE0434352 => " (an error in AHS's own part)",
        _ => "",
    };
}
