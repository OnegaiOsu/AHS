using HSAssist.Plugins;
using HSAssist.PluginHost;
using NAudio.Vst3;
using Xunit;
using Xunit.Abstractions;

namespace HSAssist.PluginHost.Tests;

public sealed class SerumProbe(ITestOutputHelper output)
{
    private const string Path = @"C:\Program Files\Common Files\VST3\Serum2.vst3";
    private const string ClassId = "58455356736673506572756D20320000";

    [Fact]
    public void Probe()
    {
        if (Environment.GetEnvironmentVariable("HSASSIST_SERUMPROBE") is not { Length: > 0 } folder) return;
        uint vol;
        string state;
        using (var module = Vst3Module.Load(PluginScanner.Binary(Path)))
        {
            var cls = module.GetClasses().First(c => c.IsAudioModule && c.ClassId.ToString() == ClassId);
            using var plugin = module.CreatePlugin(cls, 44100, 512);
            var p = plugin.Parameters.First(x => (x.Title ?? "").Contains("Vol", StringComparison.OrdinalIgnoreCase) && x.CanAutomate);
            vol = p.Id;
            output.WriteLine($"param {p.Id} '{p.Title}' default {p.DefaultNormalizedValue:0.###} value {p.NormalizedValue:0.###} display '{p.DisplayValue}' units '{p.Units}'");
            foreach (double v in new[] { 0.0, 0.25, 0.5, 0.75 }) { p.NormalizedValue = v; output.WriteLine($"  {v} -> '{p.DisplayValue}'"); }
            p.NormalizedValue = 0.5;
            state = Convert.ToBase64String(plugin.SaveState());
        }
        bool withState = false;
        double Peak(Dictionary<uint, double>? pars, string name)
        {
            string file = System.IO.Path.Combine(folder, name + ".wav");
            var r = ChainRenderer.RenderNote(new RenderNoteArgs(new RenderDevice(Path, ClassId, withState ? state : "", pars), 60, 0.8, 0.3, file, new RenderRules(), WarmupMs: 10));
            return r.PeakDb;
        }
        foreach (double settle in new[] { 0.0, 0.05, 0.1, 0.2, 0.3, 0.5 })
        {
            HSAssist.Plugins.RenderSettle.Seconds = settle;
            output.WriteLine($"settle {settle * 1000:0} ms: vol 0 {Peak(new() { [vol] = 0 }, $"s{settle}"):0.0} dB, vol 0.25 {Peak(new() { [vol] = 0.25 }, $"t{settle}"):0.0} dB");
        }
        HSAssist.Plugins.RenderSettle.Seconds = 0.5;
        output.WriteLine($"plain {Peak(null, "plain"):0.0} dB");
        foreach (double v in new[] { 0.0, 0.25, 0.5 }) output.WriteLine($"vol {v}: {Peak(new() { [vol] = v }, $"v{v}"):0.0} dB");
        // A second instance alive in the process (as live playback's is), processing.
        using (var liveModule = Vst3Module.Load(PluginScanner.Binary(Path)))
        {
            var liveCls = liveModule.GetClasses().First(c => c.IsAudioModule && c.ClassId.ToString() == ClassId);
            using var live = liveModule.CreatePlugin(liveCls, 48000, 256);
            var inb = new float[256 * Math.Max(1, live.InputChannelCount)]; var outb = new float[256 * Math.Max(1, live.OutputChannelCount)];
            for (int i = 0; i < 50; i++) live.Process(inb, outb, 256);
            output.WriteLine($"with a live instance: plain {Peak(null, "lplain"):0.0} dB, vol 0 {Peak(new() { [vol] = 0 }, "lv0"):0.0} dB, vol 0.25 {Peak(new() { [vol] = 0.25 }, "lv25"):0.0} dB");
        }
        withState = true;
        output.WriteLine($"with a saved state: plain {Peak(null, "splain"):0.0} dB");
        foreach (double v in new[] { 0.0, 0.25 }) output.WriteLine($"with a saved state: vol {v}: {Peak(new() { [vol] = v }, $"sv{v}"):0.0} dB");
    }
}
