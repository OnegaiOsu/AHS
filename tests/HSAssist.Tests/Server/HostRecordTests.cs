using HSAssist.Plugins;

namespace HSAssist.Tests.Server;

/// <summary>What the plug-in host keeps about itself for the case that it goes down: read here while it still writes, as after a crash.</summary>
public sealed class HostRecordTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"hsassist-record-{Guid.NewGuid():N}{HostRecord.Extension}");
    private readonly HostRecord _record;

    public HostRecordTests() => _record = HostRecord.Create(_file);

    public void Dispose()
    {
        _record.Close();
        File.Delete(_file);
    }

    private HostSnapshot Read() => HostRecord.Read(_file) ?? throw new InvalidOperationException("no record");

    [Fact]
    public void What_is_loaded_and_which_windows_are_open_is_in_the_file_at_once()
    {
        int lead = _record.Add("Serum2", @"C:\VST3\Serum2.vst3", "midi:m1", "synth");
        _record.Name(lead, "Serum 2");
        int eq = _record.Add("FabFilter Pro-Q 3", @"C:\VST3\FabFilter Pro-Q 3.vst3", "main", "eq");
        _record.Window(lead, true);

        var now = Read();
        Assert.Equal(Environment.ProcessId, now.Process);
        Assert.False(now.Ended);
        Assert.Equal(["Serum 2", "FabFilter Pro-Q 3"], now.Plugins.Select(p => p.Name));
        Assert.Equal(("midi:m1", "synth", true, true), (now.Plugins[0].Lane, now.Plugins[0].Device, now.Plugins[0].Loaded, now.Plugins[0].Window));
        Assert.False(now.Plugins[1].Window);

        _record.Window(lead, false);
        _record.Gone(eq);
        now = Read();
        Assert.False(now.Plugins[0].Window);
        Assert.False(now.Plugins[1].Loaded);

        _record.Dispose();
        Assert.True(Read().Ended);
    }

    [Fact]
    public void The_plugin_a_step_is_in_is_marked_until_the_step_ends_and_then_the_one_around_it_again()
    {
        int synth = _record.Add("Synth", "synth.vst3", "a", "1"), eq = _record.Add("Eq", "eq.vst3", "b", "2");
        Assert.Null(Read().Ui.Plugin);
        _record.Message(0x0113, synth);
        Assert.Equal((HostStep.Message, "Synth", 0x0113), (Read().Ui.Step, Read().Ui.Plugin!.Name, Read().Ui.Message));
        using (_record.Do("openEditor"))
        {
            Assert.Null(Read().Ui.Plugin);
            using (var opening = _record.Do(HostStep.Load, eq))
            {
                Assert.Equal((HostStep.Load, "Eq"), (Read().Ui.Step, Read().Ui.Plugin!.Name));
                opening.Now(HostStep.SettingsIn);
                Assert.Equal((HostStep.SettingsIn, "Eq"), (Read().Ui.Step, Read().Ui.Plugin!.Name));
            }
            Assert.Null(Read().Ui.Plugin);
        }
        Assert.Equal((HostStep.Message, "Synth", 0x0113), (Read().Ui.Step, Read().Ui.Plugin!.Name, Read().Ui.Message));
        _record.Message(0, -1);
        Assert.Equal((HostStep.None, null), (Read().Ui.Step, Read().Ui.Plugin));

        _record.Playing(synth);
        _record.Rendering(eq);
        Assert.Equal(("Synth", "Eq"), (Read().Playing!.Name, Read().Rendering!.Name));
        _record.Playing(-1);
        _record.Rendering(-1);
        Assert.Equal((null, null), (Read().Playing, Read().Rendering));
    }

    [Fact]
    public void The_last_steps_are_kept_in_order_with_how_long_they_took()
    {
        int synth = _record.Add("Synth", "synth.vst3", "lead", "1");
        using (_record.Do(HostStep.Load, synth)) { _record.Line("Files in: a.dll"); Thread.Sleep(30); }
        var running = _record.Do("liveLoad");
        var lines = Read().Lines;
        Assert.Equal([(HostStep.Load, "lead", "Synth"), (HostStep.None, "", "Files in: a.dll"), (HostStep.None, "", "liveLoad")], lines.Select(l => (l.Step, l.Lane, l.Text)));
        Assert.InRange(lines[0].Ms!.Value, 25, 5000);
        Assert.Null(lines[2].Ms);                     // the one it is in
        Assert.True(lines[0].Megabytes > 0);
        running.Dispose();
        Assert.NotNull(Read().Lines[2].Ms);
    }

    [Fact]
    public void The_same_step_again_and_again_is_one_line()
    {
        for (int i = 0; i < 500; i++) using (_record.Do("liveLoad")) { }
        var line = Assert.Single(Read().Lines);
        Assert.Equal(500, line.Times);
    }

    [Fact]
    public void Only_the_newest_lines_are_kept()
    {
        for (int i = 0; i < 1000; i++) _record.Line($"line {i}");
        var lines = Read().Lines;
        Assert.Equal(HostRecord.MostLines, lines.Count);
        Assert.Equal("line 999", lines[^1].Text);
        Assert.Equal($"line {1000 - HostRecord.MostLines}", lines[0].Text);
    }

    [Fact]
    public void A_step_that_outlives_its_line_writes_over_no_other()
    {
        var old = _record.Do("a long one");
        for (int i = 0; i < HostRecord.MostLines + 5; i++) _record.Line($"line {i}");
        old.Dispose();
        Assert.All(Read().Lines, l => Assert.Equal(0, l.Ms));
        Assert.StartsWith("line", Read().Lines[0].Text);
    }

    [Fact]
    public void With_every_place_taken_the_plugin_gone_longest_gives_way()
    {
        var numbers = Enumerable.Range(0, HostRecord.MostPlugins).Select(i => _record.Add($"p{i}", $"p{i}.vst3", "", "")).ToList();
        Assert.Equal(-1, _record.Add("one too many", "x.vst3", "", ""));
        using (_record.Do(HostStep.Load, -1)) { }      // which is no trouble
        _record.Gone(numbers[7]);
        Thread.Sleep(20);
        _record.Gone(numbers[3]);
        Assert.Equal(numbers[7], _record.Add("new", "new.vst3", "", ""));
        Assert.Contains(Read().Plugins, p => p.Name == "new" && p.Loaded);
        Assert.DoesNotContain(Read().Plugins, p => p.Name == "p7");
    }

    [Fact]
    public void Text_too_long_for_its_place_is_cut_between_two_letters()
    {
        string name = string.Concat(Enumerable.Repeat("ひ", 60));       // three bytes each
        _record.Add(name, new string('x', 900), "", "");
        _record.Line(new string('y', 900));
        var now = Read();
        Assert.StartsWith(now.Plugins[0].Name, name);
        Assert.InRange(now.Plugins[0].Name.Length, 20, 24);
        Assert.Equal(new string('x', 311), now.Plugins[0].Path);
        Assert.Equal(new string('y', 167), now.Lines[0].Text);
    }

    [Fact]
    public void Files_a_plugin_brought_with_it_are_known_by_their_names()
    {
        _record.Add("Strum", @"C:\VST3\Strum.vst3", "a", "1");
        _record.CameWith(@"c:\vst3\strum.VST3", [@"C:\Program Files\Strum\Strum Shared.bin"]);
        Assert.Equal([("Strum Shared.bin", @"C:\VST3\Strum.vst3")], Read().CameWith);
    }

    [Fact]
    public void What_is_no_record_is_none()
    {
        string other = Path.Combine(Path.GetTempPath(), $"hsassist-record-{Guid.NewGuid():N}.txt");
        Assert.Null(HostRecord.Read(other));
        File.WriteAllText(other, "not one");
        Assert.Null(HostRecord.Read(other));
        File.WriteAllBytes(other, new byte[new FileInfo(_file).Length]);
        Assert.Null(HostRecord.Read(other));
        File.Delete(other);
    }

    [Fact]
    public void One_that_nobody_reads_works_the_same()
    {
        var own = HostRecord.InMemory();
        int number = own.Add("Synth", "synth.vst3", "a", "1");
        using (own.Do(HostStep.Load, number)) Assert.Equal("Synth", own.Now()!.Ui.Plugin!.Name);
        own.Dispose();
        own.Playing(number);                // the audio thread may still be at it
        Assert.Equal("Synth", own.Now()!.Playing!.Name);
    }
}
