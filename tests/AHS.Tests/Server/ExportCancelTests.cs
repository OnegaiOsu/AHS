using HSAssist.Core.Audio;
using HSAssist.Plugins;
using HSAssist.Server.Playback;

namespace HSAssist.Tests.Server;

/// <summary>
/// Cancel during an export, whenever it comes. Regression: the MP3 export's Cancel was one message to the plug-in host, lost
/// while the host was starting, before the render began there, and after it, so the export ran to its end.
/// </summary>
public sealed class ExportCancelTests : IDisposable
{
    private const int Rate = 44100;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-cancel-" + Guid.NewGuid().ToString("N"));
    private readonly string _mp3;

    public ExportCancelTests()
    {
        Directory.CreateDirectory(_folder);
        _mp3 = Path.Combine(_folder, "song - replaced.mp3");
        File.WriteAllText(_mp3, "the MP3 from before");
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private void OnlyTheOldMp3IsThere()
    {
        Assert.Equal([_mp3], Directory.GetFiles(_folder));
        Assert.Equal("the MP3 from before", File.ReadAllText(_mp3));
    }

    private static AudioBuffer Tone(double seconds) =>
        new(Rate, [.. Enumerable.Range(0, 2).Select(_ => Enumerable.Range(0, (int)(seconds * Rate)).Select(i => (float)(0.5 * Math.Sin(i * 0.05))).ToArray())]);

    /// <summary>The plug-in host as an export sees it: it renders until it is told to stop that very render, and can be told only once it is up.</summary>
    private sealed class FakeHost
    {
        private readonly TaskCompletionSource<bool> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _name;
        public int Refusals { get; init; }
        public int Asked { get; private set; }
        public string? Stopped { get; private set; }
        public bool Rendering => _name is not null;

        public Task<bool> Render(string name) { _name = name; return _answer.Task; }

        public bool Stop(string name)
        {
            if (++Asked <= Refusals) return false;           // still starting
            Stopped = name;
            if (name == _name) _answer.TrySetException(new PluginHostException("Stopped."));
            return true;
        }
    }

    private static bool Run(Func<string, Task<bool>> render, Func<string, bool> stop, CancellationToken cancel, Func<string, bool>? end = null, double patience = 30) =>
        StoppableRender.Run(render, stop, end ?? (_ => throw new InvalidOperationException("the host was ended")), TimeSpan.FromSeconds(patience), cancel);

    [Fact]
    public void A_cancel_before_the_export_starts_renders_nothing()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        bool rendered = false;
        Assert.ThrowsAny<OperationCanceledException>(() => SongExport.WriteMp3(_mp3, wav => { rendered = true; AudioFile.WriteWav(wav, Tone(0.5)); }, cancel.Token));
        Assert.False(rendered);
        var host = new FakeHost();
        Assert.ThrowsAny<OperationCanceledException>(() => Run(host.Render, host.Stop, cancel.Token));
        Assert.False(host.Rendering);
        OnlyTheOldMp3IsThere();
    }

    [Fact]
    public async Task A_cancel_while_the_host_is_still_starting_stops_the_render_once_it_can_be_told()
    {
        using var cancel = new CancellationTokenSource();
        var host = new FakeHost { Refusals = 3 };
        string? wav = null;
        var export = Task.Run(() => SongExport.WriteMp3(_mp3, file =>
        {
            wav = file;
            File.WriteAllText(file, "half a render");
            Run(name => { var answer = host.Render(name); cancel.Cancel(); return answer; }, host.Stop, cancel.Token);
        }, cancel.Token));
        // The wait only bounds a failure: a cancel that is lost leaves the render running for good.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => export.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(4, host.Asked);
        Assert.NotNull(host.Stopped);
        Assert.False(File.Exists(wav));
        OnlyTheOldMp3IsThere();
    }

    [Fact]
    public void A_host_that_fails_or_finishes_after_the_cancel_still_counts_as_cancelled()
    {
        using var cancel = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => Run(
            _ => { cancel.Cancel(); return Task.FromException<bool>(new PluginHostCrashedException("gone")); }, _ => false, cancel.Token));
        using var late = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => Run(_ => { late.Cancel(); return Task.FromResult(true); }, _ => false, late.Token));
        // Without a cancel a failure stays what it is.
        Assert.Throws<PluginHostException>(() => Run(_ => Task.FromException<bool>(new PluginHostException("no")), _ => true, CancellationToken.None));
    }

    /// <summary>A plug-in that hangs hears no cancel: the host gets a moment, then it is ended, and the export with it.</summary>
    [Fact]
    public void A_host_that_does_not_come_back_from_the_render_is_ended()
    {
        using var cancel = new CancellationTokenSource();
        var answer = new TaskCompletionSource<bool>();
        int told = 0;
        string? ended = null, asked = null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.ThrowsAny<OperationCanceledException>(() => Run(name => { asked = name; cancel.Cancel(); return answer.Task; }, _ => { told++; return true; }, cancel.Token,
            name => { ended = name; answer.SetException(new PluginHostCrashedException("ended")); return true; }, patience: 0.3));
        Assert.Equal((asked, 1), (ended, told));
        Assert.InRange(clock.Elapsed.TotalSeconds, 0.29, 10);
    }

    [Fact]
    public void A_render_the_host_has_not_begun_is_not_waited_for()
    {
        using var cancel = new CancellationTokenSource();
        var never = new TaskCompletionSource<bool>();
        Assert.ThrowsAny<OperationCanceledException>(() => Run(_ => { cancel.Cancel(); return never.Task; }, _ => true, cancel.Token, _ => false, patience: 0.1));
        Assert.False(never.Task.IsCompleted);
    }

    [Fact]
    public void A_cancel_after_the_render_stops_before_the_old_MP3_is_replaced()
    {
        using var cancel = new CancellationTokenSource();
        string? wav = null;
        Assert.ThrowsAny<OperationCanceledException>(() => SongExport.WriteMp3(_mp3, file => { wav = file; AudioFile.WriteWav(file, Tone(0.5)); cancel.Cancel(); }, cancel.Token));
        Assert.False(File.Exists(wav));
        OnlyTheOldMp3IsThere();
    }

    [Fact]
    public void A_cancel_while_the_encoder_runs_leaves_no_part_file()
    {
        using var cancel = new CancellationTokenSource();
        int reads = 0;
        bool partSeen = false;
        Assert.ThrowsAny<OperationCanceledException>(() => Mp3Writer.Write(_mp3, Tone(5), Mp3Writer.DefaultBitRate, () =>
        {
            if (++reads != 3) return;
            partSeen = File.Exists(_mp3 + ".part.mp3");
            cancel.Cancel();
        }, cancel.Token));
        Assert.Equal(3, reads);           // it stopped there, not at the end of the sound
        Assert.True(partSeen);
        OnlyTheOldMp3IsThere();
    }

    [Fact]
    public void An_export_that_is_not_cancelled_replaces_the_old_MP3()
    {
        SongExport.WriteMp3(_mp3, wav => AudioFile.WriteWav(wav, Tone(0.5)), CancellationToken.None);
        Assert.Equal([_mp3], Directory.GetFiles(_folder));
        Assert.Equal(0.5, AudioFile.Read(_mp3).Length / (double)Rate, 1);
    }
}
