using System.Net;
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using HSAssist.Core.Inference;
using HSAssist.Core.Packs;
using HSAssist.Server;
using HSAssist.Tests;

namespace HSAssist.Desktop.Tests;

/// <summary>The window of the first start, sample folders without a restart, and downloads that go on in the background and after a break.</summary>
public sealed class FirstStartTests
{
    /// <summary>A server on this computer with one file, whose line can be cut: after a share of a file, or altogether.</summary>
    private sealed class FileServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly byte[] _file;
        public string Url { get; }
        /// <summary>What is sent of a file before the line is cut (1: all of it), or nothing at all.</summary>
        public double Share = 1;
        public bool Down;
        /// <summary>From which byte on the file was asked for, each time.</summary>
        public List<long> From { get; } = [];

        public FileServer(byte[] file)
        {
            _file = file;
            int port;
            using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; }
            Url = $"http://127.0.0.1:{port}/";
            _listener.Prefixes.Add(Url);
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    try { Answer(await _listener.GetContextAsync()); }
                    catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException or IOException) { }
                }
            });
        }

        private void Answer(HttpListenerContext to)
        {
            if (Down) { to.Response.Abort(); return; }
            long from = to.Request.Headers["Range"] is { } range ? long.Parse(range["bytes=".Length..].TrimEnd('-'), System.Globalization.CultureInfo.InvariantCulture) : 0;
            lock (From) From.Add(from);
            if (from > 0) { to.Response.StatusCode = 206; to.Response.Headers["Content-Range"] = $"bytes {from}-{_file.Length - 1}/{_file.Length}"; }
            to.Response.ContentLength64 = _file.Length - from;
            long until = (long)(_file.Length * Share);
            to.Response.OutputStream.Write(_file, (int)from, (int)Math.Max(0, until - from));
            to.Response.OutputStream.Flush();
            if (until < _file.Length) to.Response.Abort(); else to.Response.Close();
        }

        public void Dispose() => _listener.Close();
    }

    private static readonly byte[] Model = Bytes(1), Dll = Bytes(2);
    private static byte[] Bytes(int seed) { var data = new byte[2_000_000]; new Random(seed).NextBytes(data); return data; }
    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static PackManifest Components(FileServer model, FileServer dll) => new(2,
    [
        new("stem-cleaning", "Stem cleaning (a model)", "Cleaner drum stems.", PackInfo.Models, [new("m/model.onnx", Model.Length, Sha(Model), [model.Url + "model"])]),
        new("gpu", "GPU pack (CUDA)", "Separation on the card.", PackInfo.Gpu, [new("a.dll", Dll.Length, Sha(Dll), [dll.Url + "dll"])]),
    ]);

    private static void Clean() { if (Directory.Exists(AppSettings.Folder)) File.Delete(AppSettings.FilePath); }

    private static Hand Open(Desk d, Gpu.Fit card, string? songs)
    {
        var window = new FirstStart(d.Studio, card, songs);
        window.Show(d.Window);
        Ui.Pump(100);
        return new Hand(window);
    }

    private static Button Button(Hand h, string text) => h.Seen<Button>().Single(b => b is not ToggleButton && b.Content as string == text);
    private static void Press(Hand h, string text) { Ui.Pump(50); h.Click(Button(h, text), 10, 10); }
    private static void Picture(Hand h, string name)
    {
        if (Environment.GetEnvironmentVariable("HSASSIST_PICTURES") is { Length: > 0 } pictures) h.Picture(Path.Combine(pictures, name + ".png"));
    }
    private static void Quick(Studio studio, params int[] waits)
    {
        studio.Downloads.Downloader = new(options: new PackDownloadOptions { Attempts = 1, RetryDelay = TimeSpan.FromMilliseconds(5) });
        studio.Downloads.Waits = [.. waits.Select(ms => TimeSpan.FromMilliseconds(ms))];
    }

    /// <summary>What the browser lists under "Samples".</summary>
    private static List<string> Listed(Desk d) => [.. d.Seen<BrowserPanel>().Single().Rows.Select(r => r.Sample?.Name ?? r.Folder?.Name ?? r.Note!)];

    private static string Samples(string name, params string[] files)
    {
        string folder = Path.Combine(Ui.Root, "samples", name);
        Directory.CreateDirectory(folder);
        foreach (string file in files)
        {
            // Each another sound: the same one twice is listed once among the closest.
            float[] x = [.. Enumerable.Range(0, 4000).Select(i => (float)(0.5 * Math.Sin(i * 0.01 * file[0]) * Math.Exp(-i / 500.0)))];
            HSAssist.Core.Audio.AudioFile.WriteWav(Path.Combine(folder, file), new HSAssist.Core.Audio.AudioBuffer(44100, [x]));
        }
        return folder;
    }

    [Fact]
    public void The_folders_of_the_first_start_are_used_at_once() => Ui.Run(() =>
    {
        Clean();
        using var d = new Desk();
        d.Click(d.Seen<ToggleButton>().Single(b => b.Content as string == "Samples"), 20, 10);
        Ui.Until(() => Listed(d) is ["No sample folder yet. Pick one in Settings."], "the empty browser");
        string songs = Directory.CreateDirectory(Path.Combine(Ui.Root, "osu", "Songs")).FullName, mine = Samples("mine", "boom.wav", "tick.wav");

        var h = Open(d, Gpu.Fit.NoCard, songs);
        Picture(h, "first start 1 no card");
        Assert.Empty(h.Seen<CheckBox>());
        var fields = h.Seen<TextBox>().ToList();
        Assert.Equal(songs, fields[0].Text);
        // A folder that is not there keeps the window open.
        fields[1].Text = mine + "\r\n" + Path.Combine(Ui.Root, "gone");
        Press(h, "Done");
        Assert.True(h.Window.IsVisible);
        Assert.Contains(h.Seen<TextBlock>(), t => t.Text == $"No such folder: {Path.Combine(Ui.Root, "gone")}");
        Assert.False(File.Exists(AppSettings.FilePath));
        fields[1].Text = mine;
        Press(h, "Done");
        Assert.False(h.Window.IsVisible);
        Assert.Equal(songs, AppSettings.Load().OsuSongsFolder);
        Assert.Equal([mine], AppSettings.Load().SampleFolders);
        Ui.Until(() => Listed(d) is ["boom", "tick"], "the new folder's samples");
        Clean();
    });

    [Fact]
    public void A_sample_folder_added_in_Settings_shows_up_without_a_restart() => Ui.Run(() =>
    {
        Clean();
        using var d = new Desk();
        d.Click(d.Seen<ToggleButton>().Single(b => b.Content as string == "Samples"), 20, 10);
        string one = Samples("one", "boom.wav"), two = Samples("two", "tick.wav");
        void Save(string folders)
        {
            var settings = new SettingsDialog(d.Studio);
            settings.ShowPage("Folders");
            settings.Show(d.Window);
            Ui.Pump(100);
            var h = new Hand(settings);
            h.Seen<TextBox>().Single(t => t.AcceptsReturn).Text = folders;
            Press(h, "Save");
            Assert.False(settings.IsVisible);
        }
        Save(one);
        Assert.Equal("Saved.", d.Said[^1]);
        Ui.Until(() => Listed(d) is ["boom"], "the first folder");
        Save(one + "\r\n" + two);
        Ui.Until(() => Listed(d) is ["one", "two"], "both folders");
        // The closest sounds are looked for in them too.
        Assert.Equal(["boom", "tick"], SoundProximity.Library(d.Studio.State).Select(s => Path.GetFileNameWithoutExtension(s.Path)).Order());
        Save("");
        Ui.Until(() => Listed(d) is ["No sample folder yet. Pick one in Settings."], "no folder");
        Assert.Empty(SoundProximity.Library(d.Studio.State));
        Clean();
    });

    [Fact]
    public void Closing_the_window_is_the_end_of_the_first_start() => Ui.Run(() =>
    {
        Clean();
        using var d = new Desk();
        foreach (bool key in new[] { false, true })
        {
            Clean();
            var h = Open(d, Gpu.Fit.Fits, null);
            Assert.Contains(h.Seen<TextBlock>(), t => t.Text?.StartsWith("osu! was not found.", StringComparison.Ordinal) == true);
            if (key) h.Press(Key.Escape); else Press(h, "Skip");
            Assert.False(h.Window.IsVisible);
            Assert.True(File.Exists(AppSettings.FilePath));
            Assert.Null(AppSettings.Load().OsuSongsFolder);
        }
        Clean();
    });

    [Fact]
    public void Ticked_downloads_run_in_the_background_and_outlive_a_lost_connection() => Ui.Run(() =>
    {
        Clean();
        using var model = new FileServer(Model);
        using var dll = new FileServer(Dll) { Share = 0.4 };
        using var d = new Desk(components: Components(model, dll));
        Quick(d.Studio, 300);
        var h = Open(d, Gpu.Fit.OldDriver, null);
        Picture(h, "first start 2 downloads");
        var boxes = h.Seen<CheckBox>().ToList();
        Assert.Equal(["GPU pack (CUDA) · 2 MB", "Stem cleaning (a model) · 2 MB"], boxes.Select(b => b.Content as string));
        Assert.All(boxes, b => Assert.False(b.IsChecked));
        Assert.Contains(h.Seen<TextBlock>(), t => t.Text?.Contains("needs NVIDIA driver 580 or newer", StringComparison.Ordinal) == true);
        // The model runs on the GPU pack.
        h.Click(boxes[1], 8, 10);
        Assert.Equal([true, true], boxes.Select(b => b.IsChecked));
        h.Click(boxes[0], 8, 10);
        Assert.Equal([false, false], boxes.Select(b => b.IsChecked));
        h.Click(boxes[1], 8, 10);
        Press(h, "Done");
        Assert.False(h.Window.IsVisible);
        Assert.Equal(["gpu", "stem-cleaning"], AppSettings.Load().Downloads);

        string? Bar() => d.Seen<Button>().Select(b => b.Content as string).SingleOrDefault(t => t?.StartsWith("GPU pack", StringComparison.Ordinal) == true);
        Ui.Until(() => Bar() == "GPU pack: no connection", "the lost connection");
        dll.Down = true;
        int tries; lock (dll.From) tries = dll.From.Count;
        Ui.Pump(700);                       // nothing answers: it keeps waiting
        Assert.Equal("GPU pack: no connection", Bar());
        dll.Down = false;
        dll.Share = 1;
        Ui.Until(() => d.Studio.Downloads.Current is null && AppSettings.Load().Downloads.Count == 0, "both downloads");
        var paths = d.Studio.State.Paths;
        Assert.Equal(Dll, File.ReadAllBytes(Path.Combine(paths.DownloadedGpuDir, "a.dll")));
        Assert.Equal(Model, File.ReadAllBytes(Path.Combine(paths.DownloadedModelsDir, "m", "model.onnx")));
        lock (dll.From) { Assert.Equal(0, dll.From[0]); Assert.InRange(dll.From[^1], 1, Dll.Length * 4 / 10); Assert.Equal(tries + 1, dll.From.Count); }       // from where it stopped
        Assert.Contains("GPU pack (CUDA) installed. Restart AHS to use it.", d.Said);
        Assert.Contains("Stem cleaning (a model) installed.", d.Said);
        Assert.Null(Bar());
        // What is there is not offered again.
        Assert.Empty(Open(d, Gpu.Fit.Fits, null).Seen<CheckBox>());
        Clean();
    });

    [Fact]
    public void A_download_goes_on_after_AHS_was_closed_and_a_cancelled_one_does_not() => Ui.Run(() =>
    {
        Clean();
        using var model = new FileServer(Model) { Share = 0.5 };
        using var dll = new FileServer(Dll);
        var components = Components(model, dll);
        string local;
        using (var d = new Desk(components: components))
        {
            Quick(d.Studio, 60_000);
            local = d.Studio.State.Paths.DownloadedModelsDir;
            d.Studio.Downloads.Start(d.Studio.State.Packs.Find("stem-cleaning")!);
            Ui.Until(() => d.Studio.Downloads.Lost is not null, "half of it");
        }
        Assert.Equal(["stem-cleaning"], AppSettings.Load().Downloads);
        string part = Path.Combine(local, "m", "model.onnx.part");
        Assert.InRange(new FileInfo(part).Length, 1, Model.Length / 2);

        using (var d = new Desk(components: components))
        {
            // The same computer: what was there is there.
            string there = Path.Combine(d.Studio.State.Paths.DownloadedModelsDir, "m", "model.onnx.part");
            Directory.CreateDirectory(Path.GetDirectoryName(there)!);
            File.Copy(part, there);
            Quick(d.Studio, 60_000);
            d.Studio.Downloads.AtStart();
            var settings = new SettingsDialog(d.Studio);
            settings.ShowPage("Components");
            d.Studio.GraphicsCard = () => Gpu.Fit.OldCard;
            settings.Show(d.Window);
            var h = new Hand(settings);
            Ui.Until(() => d.Studio.Downloads.Lost is not null && h.Seen<TextBlock>().Any(t => t.Text == "Needs a GTX 16 or RTX card. This PC's is older."), "the page");
            Picture(h, "first start 3 components");
            Assert.Contains(h.Seen<TextBlock>(), t => t.Text?.StartsWith("No connection. It goes on by itself; the next try is at ", StringComparison.Ordinal) == true);
            // Settings that are saved now do not lose it.
            Press(h, "Save");
            Assert.Equal(["stem-cleaning"], AppSettings.Load().Downloads);

            settings = new SettingsDialog(d.Studio);
            settings.ShowPage("Components");
            settings.Show(d.Window);
            Ui.Pump(100);
            h = new Hand(settings);
            h.Click(h.Seen<Button>().Last(b => b.Content as string == "Cancel"), 10, 10);          // the first is the window's own
            Ui.Until(() => d.Studio.Downloads.Current is null, "the end of it");
            Assert.Empty(AppSettings.Load().Downloads);
            Assert.True(File.Exists(there));
            // Asked for again it goes on from there.
            long had = new FileInfo(there).Length;
            model.Share = 1;
            d.Studio.Downloads.Start(d.Studio.State.Packs.Find("stem-cleaning")!);
            Ui.Until(() => d.Studio.Downloads.Current is null && File.Exists(Path.ChangeExtension(there, null)), "the whole of it");
            lock (model.From) Assert.Equal((had, true), (model.From[^1], model.From[1] > 0));
        }
        Clean();
    });

    /// <summary>What does not pass is said, and not asked for again at the next start.</summary>
    [Fact]
    public void A_download_that_cannot_work_ends_with_its_reason() => Ui.Run(() =>
    {
        Clean();
        using var wrong = new FileServer(Bytes(3));
        using var dll = new FileServer(Dll);
        using var d = new Desk(components: Components(wrong, dll));
        Quick(d.Studio, 60_000);
        var pack = d.Studio.State.Packs.Find("stem-cleaning")!;
        d.Studio.Downloads.Start(pack, d.Studio.State.Packs.Find("gpu")!);
        Ui.Until(() => d.Studio.Downloads.Current is null, "the end of both");
        Assert.Contains("checksum", d.Studio.Downloads.ErrorOf(pack));
        Assert.Contains(d.Said, s => s.Contains("checksum", StringComparison.Ordinal));
        Assert.Empty(AppSettings.Load().Downloads);
        Assert.True(File.Exists(Path.Combine(d.Studio.State.Paths.DownloadedGpuDir, "a.dll")));        // the other one came all the same
        Clean();
    });
}
