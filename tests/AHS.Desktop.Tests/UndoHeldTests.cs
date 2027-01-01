using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AHS.Core.IO;
using AHS.Plugins;
using AHS.Server;

namespace AHS.Desktop.Tests;

/// <summary>Edits, Ctrl+Z and Ctrl+Y in any order while another program holds one file after the other for a moment.</summary>
public sealed class UndoHeldTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static string In(Desk d, string name) => Path.Combine(d.Folder, name);

    private static byte[] Read(string path)
    {
        for (int i = 0; ; i++)
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var all = new byte[file.Length];
                file.ReadExactly(all);
                return all;
            }
            catch (IOException) when (i < 400) { Thread.Sleep(5); }
    }

    /// <summary>What is in each of the project's files that undo looks after.</summary>
    private static string Now(Desk d)
    {
        ChainEndpoints.Written(d.Folder);
        return string.Join(" ", ProjectHistory.Files.Select(name => !File.Exists(In(d, name)) ? "-" : name switch
        {
            "chains.json" => ChainFile.Load(In(d, name)).Of("kick").Devices[0].State,
            "refine.json" => Regex.Match(JsonNode.Parse(Read(In(d, name)))!.ToJsonString(), @"0\.5\d{6}").Value,
            _ => Convert.ToHexString(SHA1.HashData(Read(In(d, name))))[..8],
        }));
    }

    private static void Edit(Desk d, Random random, Dictionary<string, string> texts, int number)
    {
        foreach (string name in texts.Keys.Append("chains.json").OrderBy(_ => random.Next()).Take(random.Next(1, 7)).ToList())
            if (name == "chains.json")
            {
                var chains = Chains.Load(d.Project);
                chains.Lanes["kick"] = new LaneChain([d.Plugin("d1", "Pro-Q 3", Convert.ToBase64String(BitConverter.GetBytes(number)))]);
                chains.Save(ChainEndpoints.PathOf(d.Project));
            }
            else AtomicFile.WriteAllText(In(d, name), name == "refine.json" ? new Regex(@"0\.8\b").Replace(texts[name], $"0.5{number:00000}1", 1) : texts[name].TrimEnd() + new string(' ', number));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void An_undo_or_redo_always_gives_a_whole_state_and_no_step_is_lost(int seed, bool held) => Ui.Run(() =>
    {
        using var d = new Desk(midiTracks: 1);
        d.AddEffect("kick", "Pro-Q 3", "AAAA");
        ChainEndpoints.Written(d.Folder);
        var texts = ProjectHistory.Files.Where(n => n != "chains.json" && (File.Exists(In(d, n)) || n is not ("order.json" or "timing.json")))
            .ToDictionary(n => n, n => File.Exists(In(d, n)) ? File.ReadAllText(In(d, n)) : "{}");
        var history = d.Studio.History;
        history.Reset();
        Ui.Pump(50);
        var random = new Random(seed);
        var states = new List<string> { Now(d) };
        int at = 0, number = 0, undos = 0, refused = 0, joined = 0;
        using var stop = new CancellationTokenSource();
        var holder = new Thread(() =>
        {
            var q = new Random(seed + 1);
            while (held && !stop.IsCancellationRequested)
            {
                try { using var file = new FileStream(In(d, ProjectHistory.Files[q.Next(8)]), FileMode.Open, FileAccess.Read, (FileShare)q.Next(0, 8)); Thread.Sleep(q.Next(800)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* it is being written */ }
                Thread.Sleep(q.Next(300));
            }
        });
        holder.Start();
        try
        {
            for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < 25;)
            {
                int what = random.Next(10);
                if (what < 6)
                {
                    history.Commit();
                    Edit(d, random, texts, ++number);
                    string now = Now(d);
                    if (now != states[at]) { states.RemoveRange(at + 1, states.Count - at - 1); states.Add(now); at++; }
                }
                else
                {
                    bool undo = what < 9, did = undo ? history.Undo() : history.Redo();
                    string now = Now(d);
                    if (did)
                    {
                        // Two edits can be one step when the first could not be read in between.
                        int to = undo ? at == 0 ? -1 : states.FindLastIndex(at - 1, s => s == now) : states.FindIndex(at + 1, s => s == now);
                        Assert.True(to >= 0, $"{(undo ? "undo" : "redo")} from {at} of {states.Count} gave a mix:\n{now}\nfrom\n{states[at]}");
                        joined += Math.Abs(at - to) - 1;
                        at = to;
                        undos++;
                    }
                    else
                    {
                        Assert.True(now == states[at], $"it was refused, and the files are others: {string.Join("; ", d.Said.TakeLast(3))}\n{now}\nfrom\n{states[at]}");
                        if (!held) Assert.Equal(undo ? 0 : states.Count - 1, at);
                        refused++;
                    }
                }
                Ui.Pump(random.Next(3) switch { 0 => 0, 1 => random.Next(100), _ => random.Next(700) });
            }
        }
        finally { stop.Cancel(); holder.Join(); }
        // Nobody holds anything any more: every step there is can be undone.
        while (history.Undo()) at = at > 0 ? states.FindLastIndex(at - 1, s => s == Now(d)) : -1;
        Assert.Equal(0, at);
        output.WriteLine($"{number} edits, {undos} undone or redone, {refused} refused, {joined} joined");
    });
}
