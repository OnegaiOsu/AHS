using HSAssist.PluginHost.Live;

namespace HSAssist.PluginHost.Tests;

/// <summary>The built-in devices as live playback runs them.</summary>
public sealed class NativeProcessorTests
{
    [Fact]
    public void The_live_limiter_holds_its_ceiling_and_reports_its_look_ahead()
    {
        var limiter = NativeProcessor.Create("native:limiter", "{\"ceilingDb\":-6,\"releaseMs\":60,\"lookaheadMs\":1.5}", 48000)!;
        Assert.Equal(72, limiter.Latency);                               // 1.5 ms at 48 kHz
        var l = new float[4800]; var r = new float[4800];
        for (int i = 0; i < l.Length; i++) { l[i] = (float)Math.Sin(i * 0.05) * 1.5f; r[i] = l[i] * 0.5f; }
        float peakIn = l.Max(Math.Abs);
        for (int at = 0; at < l.Length; at += 256)
        {
            int n = Math.Min(256, l.Length - at);
            var bl = l.AsSpan(at, n).ToArray(); var br = r.AsSpan(at, n).ToArray();
            limiter.Process(bl, br, n);
            bl.CopyTo(l, at); br.CopyTo(r, at);
        }
        Assert.True(l.Max(Math.Abs) <= 0.5012f, $"peak {l.Max(Math.Abs)} from {peakIn}");
        Assert.True(l.Max(Math.Abs) > 0.49f);
    }

    [Fact]
    public void The_live_utility_applies_gain_and_mono()
    {
        var utility = NativeProcessor.Create("native:utility", "{\"gainDb\":-6.0206,\"mono\":true}", 48000)!;
        float[] l = [1, 0.5f], r = [0, 0.5f];
        utility.Process(l, r, 2);
        Assert.Equal(0.25f, l[0], 4); Assert.Equal(0.25f, r[0], 4);
        Assert.Equal(0.25f, l[1], 4);
        Assert.Equal(0, utility.Latency);
    }
}
