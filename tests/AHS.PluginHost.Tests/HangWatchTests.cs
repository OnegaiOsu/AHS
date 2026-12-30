using System.Collections.Concurrent;
using HSAssist.Plugins;

namespace HSAssist.PluginHost.Tests;

/// <summary>A plug-in that hangs in a call is told about; one that only works hard, or waits for an answer, is not.</summary>
public sealed class HangWatchTests : IDisposable
{
    private readonly HostRecord _record = HostRecord.InMemory();
    private readonly ConcurrentQueue<PluginStuck> _told = new();
    private readonly ConcurrentQueue<PluginSlow> _slow = new();
    private readonly List<IDisposable> _open = [];
    public void Dispose() => _open.ForEach(x => x.Dispose());

    /// <summary>A look every millisecond at least; a limit of a second takes that many of them.</summary>
    private HangWatch Watch(Func<bool>? answers = null, int looksPerSecond = 1)
    {
        var watch = new HangWatch(_record, answers ?? (() => false), _told.Enqueue, _slow.Enqueue, looksPerSecond, everyMs: 1);
        _open.Add(watch);
        return watch;
    }

    /// <summary>Calls that do end, one after the other: nothing is told. Half a second at least for each, as a busy computer may hold this thread up.</summary>
    private void NothingIsToldOf(Action call)
    {
        using (Watch(looksPerSecond: 100)) for (int i = 0; i < 100; i++) call();
        Assert.Empty(_told);
    }

    [Fact]
    public void The_looks_that_find_the_same_call_are_counted()
    {
        var same = new HangWatch.Same();
        Assert.Equal([0, 1, 2, 3, 4], Enumerable.Range(0, 5).Select(_ => same.Looks((4, 11))));
        Assert.Equal([0, 1, 2], Enumerable.Range(0, 3).Select(_ => same.Looks((4, 13))));       // it came back, and is in the next
        same.Again();
        Assert.Equal([1, 2], Enumerable.Range(0, 2).Select(_ => same.Looks((4, 13))));
        Assert.All(Enumerable.Range(0, 50).Select(i => same.Looks((4, 2 * i + 1))), looks => Assert.Equal(0, looks));
        Assert.All(Enumerable.Range(0, 50).Select(_ => same.Looks((-1, 100))), looks => Assert.Equal(0, looks));
    }

    [Theory]
    [InlineData(StuckIn.Playback, 5)]
    [InlineData(StuckIn.Render, 60)]
    public void A_block_of_sound_that_does_not_end_is_told_once(StuckIn where, int seconds)
    {
        void Run(int plugin) { if (where == StuckIn.Render) _record.Rendering(plugin); else _record.Playing(plugin); }
        NothingIsToldOf(() => { Run(2); Thread.Sleep(1); Run(-1); });
        Watch();
        Run(2);
        Assert.True(SpinWait.SpinUntil(() => !_told.IsEmpty, 20_000));
        Thread.Sleep(200);
        Assert.Equal([new(where, seconds)], _told);
    }

    [Theory]
    [InlineData(HostStep.Remove, 10)]
    [InlineData(HostStep.SettingsOut, 10)]
    [InlineData(HostStep.CloseWindow, 10)]
    public void One_that_does_not_come_back_from_what_the_host_does_with_it_is_told_once(HostStep step, int seconds)
    {
        int plugin = _record.Add("Synth", "Synth.vst3", "lead", "d");
        int asked = 0;
        NothingIsToldOf(() => { using (_record.Do(step, plugin)) Thread.Sleep(1); });
        Watch(() => { asked++; return false; });
        using var hangs = _record.Do(step, plugin);
        Assert.True(SpinWait.SpinUntil(() => !_told.IsEmpty, 20_000));
        Thread.Sleep(200);
        Assert.Equal([new(StuckIn.Window, seconds)], _told);
        Assert.Equal(1, asked);
    }

    [Fact]
    public void A_click_has_longer_and_a_dialog_all_the_time_it_needs()
    {
        int plugin = _record.Add("Synth", "Synth.vst3", "lead", "d"), asked = 0;
        bool dialog = true;
        Watch(() => { Interlocked.Increment(ref asked); return Volatile.Read(ref dialog); });
        _record.Message(0x0202, plugin);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref asked) >= 3, 60_000));
        Assert.Empty(_told);
        Volatile.Write(ref dialog, false);
        Assert.True(SpinWait.SpinUntil(() => !_told.IsEmpty, 20_000));
        Assert.Equal([new(StuckIn.Window, 60)], _told);
    }

    [Theory]
    [InlineData(HostStep.Load)]
    [InlineData(HostStep.SettingsIn)]
    [InlineData(HostStep.WarmUp)]
    [InlineData(HostStep.OpenWindow)]
    public void Loading_takes_as_long_as_it_takes(HostStep step)
    {
        int plugin = _record.Add("Sampler", "Sampler.vst3", "lead", "d");
        Watch();
        using var loading = _record.Do(step, plugin);
        Thread.Sleep(1500);                                     // more looks than any other step has
        Assert.Empty(_told);
    }

    [Theory]
    [InlineData(HostStep.Load)]
    [InlineData(HostStep.SettingsIn)]
    [InlineData(HostStep.WarmUp)]
    [InlineData(HostStep.OpenWindow)]
    public void How_long_it_takes_is_told_from_half_a_minute_on_and_its_end(HostStep step)
    {
        int plugin = _record.Add("Sampler", "Sampler.vst3", "lead", "d");
        for (int i = 0; i < 100; i++) using (_record.Do(step, plugin)) { }
        bool asks = false;
        Watch(() => Volatile.Read(ref asks));
        using (_record.Do(step, plugin))
        {
            Assert.True(SpinWait.SpinUntil(() => _slow.Count >= 3, 20_000));
            Volatile.Write(ref asks, true);
            Assert.True(SpinWait.SpinUntil(() => _slow.Last().Answers, 20_000));
        }
        Assert.True(SpinWait.SpinUntil(() => _slow.Last().Seconds == 0, 20_000));
        var told = _slow.ToList();
        Assert.Equal([new(step, "Sampler", "lead", "d", 30), new(step, "Sampler", "lead", "d", 40), new(step, "Sampler", "lead", "d", 50)], told.Take(3));
        Assert.Equal(1, told.Count(x => x.Seconds == 0));
        Thread.Sleep(200);
        Assert.Equal(told.Count, _slow.Count);
    }

    [Fact]
    public void A_click_that_hangs_is_told_before_it_is_ended_and_an_open_dialog_is_not()
    {
        int plugin = _record.Add("Synth", "Synth.vst3", "lead", "d"), asked = 0;
        bool dialog = true;
        Watch(() => { Interlocked.Increment(ref asked); return Volatile.Read(ref dialog); });
        _record.Message(0x0202, plugin);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref asked) >= 8, 60_000));
        Assert.Empty(_slow);
        Volatile.Write(ref dialog, false);
        Assert.True(SpinWait.SpinUntil(() => !_told.IsEmpty, 20_000));
        Assert.All(_slow, x => Assert.Equal((HostStep.Message, "Synth", false), (x.Step, x.Name, x.Answers)));
        Assert.NotEmpty(_slow);
    }

    [Fact]
    public void The_windows_thread_waiting_for_its_next_message_is_in_nothing()
    {
        int plugin = _record.Add("Synth", "Synth.vst3", "lead", "d");
        Watch();
        _record.Message(0x0202, plugin);
        _record.Message(0, -1);
        Thread.Sleep(1000);
        Assert.Empty(_told);
    }
}

/// <summary>The windows' thread says whether it lets messages in.</summary>
[Collection("NativeSeams")]
public sealed class AnsweringThreadTests : IDisposable
{
    private readonly Rig _rig = new();
    public void Dispose() => _rig.Dispose();

    [Fact]
    public void In_a_dialog_it_answers_and_in_a_call_that_hangs_it_does_not()
    {
        Assert.True(_rig.Thread.Answers());
        using var inside = new ManualResetEventSlim();
        using var answered = new ManualResetEventSlim();
        _rig.Thread.Post(() => { inside.Set(); StandIn.Loop(() => answered.IsSet); });
        Assert.True(inside.Wait(5000));
        Assert.True(_rig.Thread.Answers());
        answered.Set();
        inside.Reset();
        using var goes = new ManualResetEventSlim();
        _rig.Thread.Post(() => { inside.Set(); SpinWait.SpinUntil(() => goes.IsSet); });       // a wait of .NET's own would let messages in
        Assert.True(inside.Wait(5000));
        Assert.False(_rig.Thread.Answers());
        goes.Set();
        Assert.True(_rig.Thread.Answers());
    }

    [Fact]
    public void An_export_marks_each_block_a_plugin_is_in()
    {
        string wav = Path.Combine(Path.GetDirectoryName(_rig.File("fx"))!, "in.wav"), to = Path.ChangeExtension(wav, ".out.wav");
        using (var writer = new NAudio.Wave.WaveFileWriter(wav, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(44100, 2))) writer.WriteSamples(new float[2000], 0, 2000);
        var calls = new HashSet<int>();
        int unmarked = 0;
        StandIn.OnProcess = _ => { var (plugin, call) = Trail.Record.InRender; if (plugin < 0) unmarked++; calls.Add(call); };
        _rig.Get(Ops.Render, new RenderArgs([new(_rig.File("fx"), StandIn.ClassId, "")], wav, to, new RenderRules()));
        int blocks = StandIn.All.Values.Sum(p => p.Blocks);
        Assert.True(blocks > 10);
        Assert.Equal((0, blocks), (unmarked, calls.Count));
        Assert.Equal(-1, Trail.Record.InRender.Plugin);
    }
}
